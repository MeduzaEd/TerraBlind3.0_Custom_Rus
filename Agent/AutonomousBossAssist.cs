using System;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

/// <summary>
/// Автономный PvE-контур босса.
/// Сначала включает штатную локальную атаку/уклонение. Если за отведённое время
/// нет подтверждённого урона боссу или игрок быстро теряет здоровье, вызывает
/// основной Agent backend (Ollama/Codex) без запроса игроку.
/// </summary>
internal static class AutonomousBossAssist
{
    private const int DetectionRangeCells = 200;
    private const ulong ScanIntervalTicks = 15;
    private const ulong SampleIntervalTicks = 30;
    private const ulong NoProgressTicks = 8 * 60;
    private const ulong SevereDamageGraceTicks = 2 * 60;
    // Один системный вызов основной модели на встречу. Она сама может продолжать
    // план боя; повторные внешние пробуждения каждые 20 секунд только сбивали бы её.
    private const int MaximumEscalationsPerEncounter = 1;

    private static bool active;
    private static bool suppressedUntilBossLeaves;
    private static string bossKey = string.Empty;
    private static ulong nextScanTick;
    private static ulong startedTick;
    private static ulong lastSampleTick;
    private static ulong lastBossDamageTick;
    private static int lastBossHealth;
    private static int startPlayerHealth;
    private static int lowestPlayerHealth;
    private static int escalationCount;
    private static string lastReason = string.Empty;
    private static string lastBossNames = string.Empty;

    internal static bool Active => active && !suppressedUntilBossLeaves;
    internal static bool EncounterActive => active;
    internal static bool ManualTakeover => suppressedUntilBossLeaves;

    // Этот флаг — фактическое право автономного PvE-контроллера на весь ввод игрока.
    // Raw Manual.On сохраняется как настройка/сигнал, но не может блокировать активный бой.
    internal static bool OverridesManualControl
        => Active && !Main.gameMenu && !PvpDuel.Active && !PlayerCombat.Active
            && Main.LocalPlayer != null && Main.LocalPlayer.active && !Main.LocalPlayer.dead;

    internal static bool CanIssueModelBossControl
        => OverridesManualControl && BossPresentNearPlayer();

    internal static bool BossPresentNearPlayer()
    {
        var player = Main.LocalPlayer;
        if (player == null || !player.active || player.dead) return false;
        float maxDistanceSquared = DetectionRangeCells * DetectionRangeCells * 256f;
        foreach (var npc in Main.npc)
            if (npc is { active: true, boss: true, life: > 0, friendly: false }
                && Vector2.DistanceSquared(npc.Center, player.Center) <= maxDistanceSquared)
                return true;
        return false;
    }

    internal static void Update()
    {
        if (Main.dedServ) return;

        Config config = Config.I;
        if (config == null || !config.AgentEnabled || !config.AutoBossAssist)
        {
            EndEncounter("автобой отключён в настройках");
            return;
        }

        if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active)
            return;

        Player player = Main.LocalPlayer;
        if (PvpDuel.Active || PlayerCombat.Active)
        {
            if (AgentTools.AutonomousBossControlActive)
                AgentTools.EndAutonomousBossControl();
            return;
        }

        ulong tick = Main.GameUpdateCount;
        if (tick < nextScanTick) return;
        nextScanTick = tick + ScanIntervalTicks;

        var bosses = Main.npc
            .Where(npc => npc is { active: true, boss: true, life: > 0, friendly: false })
            .Where(npc => Vector2.DistanceSquared(npc.Center, player.Center)
                <= DetectionRangeCells * DetectionRangeCells * 256f)
            .OrderBy(npc => Vector2.DistanceSquared(npc.Center, player.Center))
            .ToArray();

        if (bosses.Length == 0)
        {
            if (active) EndEncounter("босс побеждён или покинул радиус обнаружения");
            suppressedUntilBossLeaves = false;
            return;
        }

        if (suppressedUntilBossLeaves) return;

        string currentKey = string.Join("|", bosses.Select(npc => npc.whoAmI + ":" + npc.type).OrderBy(x => x));
        int bossHealth = bosses.Sum(npc => Math.Max(0, npc.life));
        string names = string.Join(", ", bosses.Select(npc => Terraria.Lang.GetNPCNameValue(npc.type)).Distinct());

        if (!active || !string.Equals(currentKey, bossKey, StringComparison.Ordinal))
            StartEncounter(currentKey, names, bossHealth, player, tick);

        // Ручное управление не имеет приоритета над автоматически обнаруженным PvE-боссом.
        // Ручной takeover возможен отдельным нажатием клавиши и устанавливает suppression.
        if (player.dead)
        {
            if (AgentTools.AutonomousBossControlActive)
                AgentTools.EndAutonomousBossControl();
            return;
        }

        // AgentTools.Stop() может быть вызван обработчиком ошибки или отменой старого скрипта.
        // Пока босс остаётся активным, локальный PvE-контур восстанавливается.
        if (!AgentTools.AutonomousBossControlActive)
            AgentTools.BeginAutonomousBossControl();

        if (tick - lastSampleTick < SampleIntervalTicks) return;
        lastSampleTick = tick;

        if (bossHealth < lastBossHealth)
            lastBossDamageTick = tick;
        lastBossHealth = bossHealth;

        if (player.statLife < lowestPlayerHealth)
            lowestPlayerHealth = player.statLife;

        if (escalationCount >= MaximumEscalationsPerEncounter) return;

        ulong elapsed = tick - startedTick;
        int healthLost = Math.Max(0, startPlayerHealth - lowestPlayerHealth);
        int dangerThreshold = Math.Max(20, (int)Math.Ceiling(player.statLifeMax2 * 0.25));

        bool noBossProgress = elapsed >= NoProgressTicks
            && tick - lastBossDamageTick >= NoProgressTicks;
        bool severePlayerDamage = elapsed >= SevereDamageGraceTicks && healthLost >= dangerThreshold;
        bool criticalHealth = elapsed >= SevereDamageGraceTicks
            && player.statLife <= Math.Max(1, (int)Math.Ceiling(player.statLifeMax2 * 0.20));

        if (!noBossProgress && !severePlayerDamage && !criticalHealth) return;

        string reason = criticalHealth ? "здоровье игрока опустилось до критического уровня"
            : severePlayerDamage ? "игрок получил значительный урон за время боя"
            : "базовый контроллер не нанёс подтверждённого урона боссу в течение восьми секунд";

        escalationCount++;
        lastReason = reason;
        var evidence = BuildEvidence(bosses, player, bossHealth, elapsed, healthLost, reason);

        DiagLog.Write($"[автобой-босс] Эскалация {escalationCount}/{MaximumEscalationsPerEncounter}: {reason}. Вызов основного ИИ.");
        NativeAgent.RequestAutonomousBossAssistance(evidence);
    }

    private static void StartEncounter(string key, string names, int health, Player player, ulong tick)
    {
        bool wasActive = active;
        if (wasActive)
            AgentTools.EndAutonomousBossControl();

        active = true;
        bossKey = key;
        lastBossNames = names;
        startedTick = tick;
        lastSampleTick = tick;
        lastBossDamageTick = tick;
        lastBossHealth = health;
        startPlayerHealth = player.statLife;
        lowestPlayerHealth = player.statLife;
        escalationCount = 0;
        lastReason = "базовый контроллер";

        AgentTools.PauseActionsForBoss();
        AgentTools.BeginAutonomousBossControl();
        DiagLog.Write($"[автобой-босс] Обнаружен босс: {names}. Текущая задача поставлена на паузу; полный ввод передан PvE-контроллеру. При отсутствии прогресса будет вызван основной ИИ.");
        AgentChat.Say($"Обнаружен босс: {names}. Начинаю бой автоматически; если базовая тактика не справится, подключу основной ИИ.");
    }

    private static JsonObject BuildEvidence(NPC[] bosses, Player player, int bossHealth,
        ulong elapsedTicks, int healthLost, string reason)
    {
        return new JsonObject
        {
            ["event"] = "autonomous_boss_escalation",
            ["reason"] = reason,
            ["baseline_controller"] = new JsonObject
            {
                ["attack_enabled"] = Combat.Enabled,
                ["dodge_enabled"] = Dodge.Enabled,
                ["attack_state"] = Combat.Last,
                ["movement_state"] = Dodge.Last,
                ["typesafe_key_present"] = JevCombat.HasKey,
                ["damage_last_60_frames"] = Dodge.BossDps,
                ["typical_damage_last_second"] = Dodge.DpsTypical
            },
            ["encounter"] = new JsonObject
            {
                ["boss_names"] = lastBossNames,
                ["elapsed_seconds"] = elapsedTicks / 60.0,
                ["boss_health_sum"] = bossHealth,
                ["player_health_lost_since_start"] = healthLost,
                ["escalation_number"] = escalationCount,
                ["bosses"] = new JsonArray(bosses.Select(npc => (JsonNode)new JsonObject
                {
                    ["who"] = npc.whoAmI,
                    ["type"] = npc.type,
                    ["name"] = Terraria.Lang.GetNPCNameValue(npc.type),
                    ["hp"] = npc.life,
                    ["max_hp"] = npc.lifeMax,
                    ["distance_tiles"] = Vector2.Distance(npc.Center, player.Center) / 16f,
                    ["x_tiles"] = npc.Center.X / 16f,
                    ["y_tiles"] = npc.Center.Y / 16f
                }).ToArray())
            },
            ["player"] = new JsonObject
            {
                ["hp"] = player.statLife,
                ["max_hp"] = player.statLifeMax2,
                ["mana"] = player.statMana,
                ["max_mana"] = player.statManaMax2,
                ["position_pixels"] = new JsonObject { ["x"] = player.Center.X, ["y"] = player.Center.Y },
                ["dead"] = player.dead
            }
        };
    }

    internal static JsonObject Snapshot()
        => new()
        {
            ["enabled"] = Config.I?.AgentEnabled == true && Config.I?.AutoBossAssist == true,
            ["active"] = Active,
            ["phase"] = !active ? "inactive" : suppressedUntilBossLeaves ? "suppressed_by_player"
                : escalationCount == 0 ? "baseline_controller" : "main_ai_escalated",
            ["bosses"] = lastBossNames,
            ["boss_key"] = bossKey,
            ["escalations"] = escalationCount,
            ["last_reason"] = lastReason
        };

    internal static void ResumeAfterManualTakeover()
    {
        if (!active || !suppressedUntilBossLeaves) return;
        suppressedUntilBossLeaves = false;
        var player = Main.LocalPlayer;
        if (player != null && player.active && !player.dead && BossPresentNearPlayer())
            AgentTools.BeginAutonomousBossControl();
        DiagLog.Write("[автобой-босс] Игрок вернул управление автономному PvE-контроллеру.");
    }

    internal static void SuppressUntilEncounterEnds()
    {
        if (!active) return;
        suppressedUntilBossLeaves = true;
        AgentTools.EndAutonomousBossControl();
        DiagLog.Write("[автобой-босс] Автоматический бой приостановлен командой игрока до завершения встречи с боссом.");
    }

    internal static void Reset()
    {
        EndEncounter("сброс состояния встречи");
        suppressedUntilBossLeaves = false;
        nextScanTick = 0;
    }

    private static void EndEncounter(string reason)
    {
        if (!active) return;
        string endedBosses = lastBossNames;
        bool mainAiWasCalled = escalationCount > 0;
        bool naturalEnd = reason.Contains("босс побеждён", StringComparison.Ordinal);
        active = false;
        suppressedUntilBossLeaves = false;
        AgentTools.EndAutonomousBossControl();
        AgentTools.ResumePausedActionsAfterBoss();
        DiagLog.Write($"[автобой-босс] Завершение встречи: {reason}.");
        if (mainAiWasCalled && naturalEnd)
            NativeAgent.NotifyAutonomousBossEncounterEnded(endedBosses, reason);
        bossKey = string.Empty;
        lastBossNames = string.Empty;
        escalationCount = 0;
        lastReason = reason;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind
{
    public enum ExecutorMode
    {
        Idle,
        GatherWood,
        GatherStone,
        GatherOre,
        Explore
    }

    /// <summary>
    /// Прямой честный исполнитель игровых действий (Fair Play) на C#.
    /// Управляет персонажем обычными клавишами Terraria (controlLeft/Right/Jump/UseItem, selectedItem, курсор)
    /// без телепортации, ускорения копания или выдачи предметов.
    /// Не зависит от того, справится ли qwen2.5:3b с вызовом JS-скриптов.
    /// </summary>
    public static class CompanionExecutor
    {
        public static ExecutorMode Mode { get; private set; } = ExecutorMode.Idle;
        public static bool IsActive => Mode != ExecutorMode.Idle;
        public static int TargetAmount { get; private set; }
        public static int StartAmount { get; private set; }
        public static int CurrentAmount { get; private set; }
        public static string StatusNote { get; private set; } = "ожидание";

        private static int _targetTileX = -1;
        private static int _targetTileY = -1;
        private static int _exploreDir = 1;
        private static int _stuckTicks;
        private static float _lastPlayerX;
        private static int _miningTicks;
        private static int _lastScanTick;
        private static int _lastReportTick;
        private static int _exploreTicks;
        private static readonly HashSet<(int, int)> BlacklistTiles = new();
        private static int _blacklistResetTick;

        public static bool StartGatherWood(int amount, out string message)
        {
            Player p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead)
            {
                message = "Персонаж не в игре или мёртв.";
                return false;
            }
            if (FindBestAxe(p) < 0)
            {
                message = "В инвентаре нет топора. Скрафти или возьми топор, чтобы я мог рубить деревья.";
                AiLog.Info(AiLogCategory.FairPlay, "GatherWood отменён: нет топора");
                return false;
            }

            ResetState();
            Mode = ExecutorMode.GatherWood;
            StartAmount = CountWood(p);
            CurrentAmount = StartAmount;
            TargetAmount = Math.Max(1, amount);
            StatusNote = $"Поиск дерева (0/{TargetAmount})";
            Manual.On = false;
            AiLog.Info(AiLogCategory.Task, $"Старт честной добычи дерева: цель +{TargetAmount} (было {StartAmount})");
            message = $"Начинаю честно добывать дерево (цель: +{TargetAmount}). Подхожу к ближайшему дереву с топором.";
            return true;
        }

        public static bool StartGatherStone(int amount, out string message)
        {
            Player p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead)
            {
                message = "Персонаж не в игре или мёртв.";
                return false;
            }
            if (FindBestPickaxe(p) < 0)
            {
                message = "В инвентаре нет кирки. Возьми кирку, чтобы я мог добывать камень.";
                AiLog.Info(AiLogCategory.FairPlay, "GatherStone отменён: нет кирки");
                return false;
            }

            ResetState();
            Mode = ExecutorMode.GatherStone;
            StartAmount = CountItem(p, ItemID.StoneBlock);
            CurrentAmount = StartAmount;
            TargetAmount = Math.Max(1, amount);
            StatusNote = $"Поиск камня (0/{TargetAmount})";
            Manual.On = false;
            AiLog.Info(AiLogCategory.Task, $"Старт честной добычи камня: цель +{TargetAmount} (было {StartAmount})");
            message = $"Начинаю честно добывать камень (цель: +{TargetAmount}). Ищу доступный камень.";
            return true;
        }

        public static bool StartExplore(out string message)
        {
            Player p = Main.LocalPlayer;
            if (p == null || !p.active || p.dead)
            {
                message = "Персонаж не в игре или мёртв.";
                return false;
            }

            ResetState();
            Mode = ExecutorMode.Explore;
            _exploreDir = p.direction != 0 ? p.direction : 1;
            _exploreTicks = 0;
            StatusNote = "Исследую местность";
            Manual.On = false;
            AiLog.Info(AiLogCategory.Task, $"Старт исследования мира, направление={_exploreDir}");
            message = "Начинаю исследовать окрестности (честная ходьба и прыжки).";
            return true;
        }

        public static void Stop(string reason = "Остановлено")
        {
            if (Mode != ExecutorMode.Idle)
                AiLog.Info(AiLogCategory.Task, $"CompanionExecutor остановлен ({Mode}): {reason}");
            ItemUseCoordinator.Stop();
            ResetState();
            Mode = ExecutorMode.Idle;
            StatusNote = reason;
        }

        private static void ResetState()
        {
            _targetTileX = -1;
            _targetTileY = -1;
            _stuckTicks = 0;
            _miningTicks = 0;
            _lastPlayerX = 0f;
            _lastScanTick = -9999;
            _exploreTicks = 0;
        }

        /// <summary>
        /// Перехватывает понятные команды из /tb и запускает реальное управление персонажем,
        /// чтобы qwen2.5:3b не уходила в текстовый монолог вместо действий.
        /// </summary>
        public static bool TryHandleNaturalCommand(string text, string issuedBy, out string reply)
        {
            reply = "";
            if (string.IsNullOrWhiteSpace(text)) return false;
            string low = text.Trim().ToLowerInvariant();

            if (low is "стоп" or "stop" or "хватит" or "остановись")
            {
                Stop($"Команда от {issuedBy}");
                CompanionFollow.Stop($"Команда от {issuedBy}");
                CompanionTasks.CancelAll($"Команда от {issuedBy}");
                NativeAgent.Stop();
                reply = "Остановил все текущие действия.";
                return true;
            }

            if (low is "стой" or "stay" or "жди")
            {
                Stop($"Команда stay от {issuedBy}");
                CompanionFollow.Stop($"Команда stay от {issuedBy}");
                RecedingNav.Stop();
                reply = "Стою на месте.";
                return true;
            }

            // Добыча дерева
            if (Regex.IsMatch(low, @"(добуд|наруб|сруб|собер|накопа|farm|chop|gather).*(дерев|wood|древес)"))
            {
                int amt = ParseAmount(low, 30);
                if (StartGatherWood(amt, out reply))
                    CompanionTasks.Enqueue(CompanionTaskType.GatherWood, text, "wood", amt, issuedBy);
                return true;
            }

            // Добыча камня
            if (Regex.IsMatch(low, @"(добуд|накопа|выкопа|собер|mine|gather).*(камн|камен|stone)"))
            {
                int amt = ParseAmount(low, 50);
                if (StartGatherStone(amt, out reply))
                    CompanionTasks.Enqueue(CompanionTaskType.GatherStone, text, "stone", amt, issuedBy);
                return true;
            }

            // Исследование
            if (Regex.IsMatch(low, @"^(исследуй|погуляй|разведай|осмотрись|explore|walk)"))
            {
                if (StartExplore(out reply))
                    CompanionTasks.Enqueue(CompanionTaskType.Explore, text, "explore", 0, issuedBy);
                return true;
            }

            // Следование за игроком
            var followMatch = Regex.Match(text.Trim(), @"^(следуй за|иди за|follow)\s+(.+)$", RegexOptions.IgnoreCase);
            if (followMatch.Success)
            {
                string target = followMatch.Groups[2].Value.Trim();
                Stop("Переключение на следование");
                if (CompanionFollow.StartFollow(target, assist: false, out reply))
                    CompanionTasks.Enqueue(CompanionTaskType.FollowPlayer, text, target, 0, issuedBy);
                return true;
            }

            return false;
        }

        private static int ParseAmount(string lowText, int defaultAmount)
        {
            var m = Regex.Match(lowText, @"\b(\d{1,4})\b");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed) && parsed > 0)
                return Math.Clamp(parsed, 1, 999);
            return defaultAmount;
        }

        public static void Tick(Player player)
        {
            if (Mode == ExecutorMode.Idle || player == null || !player.active || player.dead)
                return;

            // Уступаем ручному режиму и приоритетному бою с боссом.
            if (Manual.BlocksAutomation || AutonomousBossAssist.OverridesManualControl)
                return;

            if (Main.GameUpdateCount - _blacklistResetTick > 1800)
            {
                BlacklistTiles.Clear();
                _blacklistResetTick = (int)Main.GameUpdateCount;
            }

            switch (Mode)
            {
                case ExecutorMode.GatherWood:
                    TickGather(player, isWood: true);
                    break;
                case ExecutorMode.GatherStone:
                    TickGather(player, isWood: false);
                    break;
                case ExecutorMode.Explore:
                    TickExplore(player);
                    break;
            }
        }

        private static void TickGather(Player p, bool isWood)
        {
            CurrentAmount = isWood ? CountWood(p) : CountItem(p, ItemID.StoneBlock);
            int gained = Math.Max(0, CurrentAmount - StartAmount);
            CompanionTasks.UpdateCurrentProgress(gained, $"{gained}/{TargetAmount}");

            if (gained >= TargetAmount)
            {
                string what = isWood ? "дерева" : "камня";
                AgentChat.Say($"Готово! Честно добыто {gained} {what} (всего в инвентаре: {CurrentAmount}).", bot: true);
                CompanionTasks.CompleteCurrent($"Добыто {gained}/{TargetAmount}");
                Stop("Цель достигнута");
                return;
            }

            int toolSlot = isWood ? FindBestAxe(p) : FindBestPickaxe(p);
            if (toolSlot < 0)
            {
                string toolName = isWood ? "топора" : "кирки";
                AgentChat.Say($"Остановлено: в инвентаре больше нет {toolName}.", bot: true);
                CompanionTasks.FailCurrent($"Нет {toolName}");
                Stop($"Нет {toolName}");
                return;
            }

            // Проверяем, цел ли текущий целевой тайл
            bool validTarget = _targetTileX > 1 && _targetTileY > 1
                && _targetTileX < Main.maxTilesX - 1 && _targetTileY < Main.maxTilesY - 1
                && IsMatchingTile(Main.tile[_targetTileX, _targetTileY], isWood);

            if (!validTarget && (Main.GameUpdateCount - _lastScanTick >= 20))
            {
                _lastScanTick = (int)Main.GameUpdateCount;
                _miningTicks = 0;
                _stuckTicks = 0;
                if (!FindNearestTile(p, isWood, out _targetTileX, out _targetTileY))
                {
                    // Если рядом нет цели — немного проходим вперёд (обычное исследование)
                    StatusNote = isWood ? "Ищу деревья..." : "Ищу камень...";
                    MoveHorizontal(p, _exploreDir);
                    JumpIfBlocked(p);
                    if (Main.GameUpdateCount - _lastReportTick >= 300)
                    {
                        _lastReportTick = (int)Main.GameUpdateCount;
                        AgentChat.Say(isWood
                            ? $"Рядом нет деревьев, ищу дальше (добыто {gained}/{TargetAmount})."
                            : $"Рядом нет доступного камня, ищу дальше (добыто {gained}/{TargetAmount}).", bot: true);
                    }
                    return;
                }
                AiLog.InfoThrottled(AiLogCategory.Task, "target_tile",
                    $"Выбрана цель ({_targetTileX},{_targetTileY}) wood={isWood}", 2500);
            }

            if (_targetTileX <= 1 || _targetTileY <= 1)
                return;

            // Если в радиусе есть выпавший предмет — сначала подберём, проходя рядом, либо продолжаем добычу
            Item tool = p.inventory[toolSlot];
            bool inReach = Reach.CanMine(p, _targetTileX, _targetTileY, tool);

            if (inReach)
            {
                // Используем встроенный честный координатор ItemUseCoordinator,
                // который корректно перехватывает наведение тайла и не воюет с курсором мыши.
                if (!ItemUseCoordinator.IsActive)
                {
                    if (ItemUseCoordinator.Outcome is "no_progress" or "timeout")
                    {
                        BlacklistTiles.Add((_targetTileX, _targetTileY));
                        _targetTileX = -1;
                        _targetTileY = -1;
                        _miningTicks = 0;
                        AiLog.InfoThrottled(AiLogCategory.Task, "mine_blacklist",
                            $"Тайл недоступен ({ItemUseCoordinator.Outcome}/{ItemUseCoordinator.Reason}), ищу другой.", 2500);
                        return;
                    }
                    ItemUseCoordinator.Start(new ItemUseRequest
                    {
                        TargetWx = _targetTileX,
                        TargetWy = _targetTileY,
                        Slot = toolSlot,
                        DurationTicks = 0,
                        Strict = false
                    });
                }
                _miningTicks++;
                StatusNote = isWood
                    ? $"Рублю дерево ({gained}/{TargetAmount})"
                    : $"Добываю камень ({gained}/{TargetAmount})";

                if (_miningTicks > 480)
                {
                    ItemUseCoordinator.Stop();
                    BlacklistTiles.Add((_targetTileX, _targetTileY));
                    _targetTileX = -1;
                    _targetTileY = -1;
                    _miningTicks = 0;
                    AiLog.Info(AiLogCategory.Task, "Тайл не сломался за 8 сек, переключаюсь на другой.");
                }
                return;
            }
            if (ItemUseCoordinator.IsActive)
                ItemUseCoordinator.Stop();

            // Идём к выбранному тайлу обычной ходьбой и прыжками
            float targetWorldX = _targetTileX * 16f + 8f;
            float dx = targetWorldX - p.Center.X;
            int dir = dx >= 0f ? 1 : -1;
            MoveHorizontal(p, dir);
            JumpIfBlocked(p);
            if (_targetTileY * 16f < p.Center.Y - 36f)
                p.controlJump = true;

            if (Math.Abs(p.Center.X - _lastPlayerX) < 1.2f)
            {
                _stuckTicks++;
                if (_stuckTicks > 90)
                {
                    BlacklistTiles.Add((_targetTileX, _targetTileY));
                    _targetTileX = -1;
                    _targetTileY = -1;
                    _stuckTicks = 0;
                    _exploreDir = -dir;
                }
            }
            else
            {
                _stuckTicks = 0;
            }
            _lastPlayerX = p.Center.X;
            StatusNote = isWood
                ? $"Иду к дереву ({gained}/{TargetAmount})"
                : $"Иду к камню ({gained}/{TargetAmount})";
        }

        private static void TickExplore(Player p)
        {
            _exploreTicks++;
            int tx = (int)(p.Center.X / 16f);
            if (tx < 80) _exploreDir = 1;
            if (tx > Main.maxTilesX - 80) _exploreDir = -1;

            MoveHorizontal(p, _exploreDir);
            JumpIfBlocked(p);

            if (Math.Abs(p.Center.X - _lastPlayerX) < 0.8f)
            {
                _stuckTicks++;
                if (_stuckTicks > 100)
                {
                    _exploreDir = -_exploreDir;
                    _stuckTicks = 0;
                    AiLog.InfoThrottled(AiLogCategory.Task, "explore_turn",
                        $"Препятствие на пути, разворачиваюсь в сторону {(_exploreDir > 0 ? "востока" : "запада")}", 4000);
                }
            }
            else
            {
                _stuckTicks = 0;
            }
            _lastPlayerX = p.Center.X;

            if (_exploreTicks >= 1800)
            {
                AgentChat.Say("Исследование окрестностей завершено (30 секунд обхода). Жду следующую команду.", bot: true);
                CompanionTasks.CompleteCurrent("Исследование завершено");
                Stop("Завершено");
            }
        }

        private static void MoveHorizontal(Player p, int dir)
        {
            p.controlLeft = dir < 0;
            p.controlRight = dir > 0;
            p.direction = dir >= 0 ? 1 : -1;
        }

        private static void JumpIfBlocked(Player p)
        {
            int frontX = (int)((p.Center.X + (p.direction * (p.width * 0.5f + 12f))) / 16f);
            int feetY = (int)((p.Bottom.Y - 8f) / 16f);
            int midY = feetY - 1;
            if (frontX <= 1 || frontX >= Main.maxTilesX - 1 || midY <= 1 || feetY >= Main.maxTilesY - 1)
                return;

            Tile feetTile = Main.tile[frontX, feetY];
            Tile midTile = Main.tile[frontX, midY];
            if ((feetTile.HasTile && Main.tileSolid[feetTile.TileType]) || (midTile.HasTile && Main.tileSolid[midTile.TileType]))
                p.controlJump = true;
            else if (Math.Abs(p.velocity.X) < 0.25f && (p.controlLeft || p.controlRight))
                p.controlJump = true;
        }

        private static void AimAtTile(int tx, int ty)
        {
            Vector2 world = new Vector2(tx * 16f + 8f, ty * 16f + 8f);
            Vector2 screen = Vector2.Transform(world - Main.screenPosition, Main.GameViewMatrix.TransformationMatrix) / Main.UIScale;
            Main.mouseX = (int)Math.Clamp(screen.X, 0f, Math.Max(0, Main.screenWidth - 1));
            Main.mouseY = (int)Math.Clamp(screen.Y, 0f, Math.Max(0, Main.screenHeight - 1));
            Main.lastMouseX = Main.mouseX;
            Main.lastMouseY = Main.mouseY;
        }

        private static bool IsMatchingTile(Tile tile, bool isWood)
        {
            if (!tile.HasTile) return false;
            return isWood ? tile.TileType == TileID.Trees : tile.TileType == TileID.Stone;
        }

        private static bool FindNearestTile(Player p, bool isWood, out int bestX, out int bestY)
        {
            bestX = -1;
            bestY = -1;
            int cx = (int)(p.Center.X / 16f);
            int cy = (int)(p.Bottom.Y / 16f);
            int rangeX = isWood ? 65 : 40;
            int rangeY = isWood ? 24 : 20;
            int bestDist = int.MaxValue;

            for (int x = Math.Max(2, cx - rangeX); x <= Math.Min(Main.maxTilesX - 3, cx + rangeX); x++)
            {
                for (int y = Math.Max(2, cy - rangeY); y <= Math.Min(Main.maxTilesY - 3, cy + rangeY); y++)
                {
                    if (BlacklistTiles.Contains((x, y))) continue;
                    Tile tile = Main.tile[x, y];
                    if (!IsMatchingTile(tile, isWood)) continue;

                    // Для дерева стараемся выбрать основание ствола (нижнюю часть дерева)
                    if (isWood && y + 1 < Main.maxTilesY - 2 && Main.tile[x, y + 1].HasTile && Main.tile[x, y + 1].TileType == TileID.Trees)
                        continue;

                    int dist = Math.Abs(x - cx) + Math.Abs(y - cy) * 2;
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestX = x;
                        bestY = y;
                    }
                }
            }
            return bestX > 0;
        }

        private static int FindBestAxe(Player p)
        {
            int bestSlot = -1;
            int bestPower = 0;
            for (int i = 0; i < Math.Min(50, p.inventory.Length); i++)
            {
                Item it = p.inventory[i];
                if (it != null && !it.IsAir && it.axe > bestPower)
                {
                    bestPower = it.axe;
                    bestSlot = i;
                }
            }
            return bestSlot;
        }

        private static int FindBestPickaxe(Player p)
        {
            int bestSlot = -1;
            int bestPower = 0;
            for (int i = 0; i < Math.Min(50, p.inventory.Length); i++)
            {
                Item it = p.inventory[i];
                if (it != null && !it.IsAir && it.pick > bestPower)
                {
                    bestPower = it.pick;
                    bestSlot = i;
                }
            }
            return bestSlot;
        }

        private static int CountWood(Player p)
        {
            int total = 0;
            for (int i = 0; i < Math.Min(50, p.inventory.Length); i++)
            {
                Item it = p.inventory[i];
                if (it != null && !it.IsAir && (it.type == ItemID.Wood || it.type == ItemID.BorealWood || it.type == ItemID.RichMahogany || it.type == ItemID.PalmWood || it.type == ItemID.Ebonwood || it.type == ItemID.Shadewood))
                    total += it.stack;
            }
            return total;
        }

        private static int CountItem(Player p, int itemType)
        {
            int total = 0;
            for (int i = 0; i < Math.Min(50, p.inventory.Length); i++)
            {
                Item it = p.inventory[i];
                if (it != null && !it.IsAir && it.type == itemType)
                    total += it.stack;
            }
            return total;
        }

        public static string StatusText()
            => Mode == ExecutorMode.Idle ? "исполнитель=ожидание" : $"исполнитель={Mode} ({StatusNote})";
    }
}

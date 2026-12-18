using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public class NativeAgent : ModSystem
{
    static readonly ConcurrentQueue<Action> MainQueue = new();
    static readonly ConcurrentQueue<Action> FrameQueue = new();
    static NativeAgent _instance;
    HttpClient _http;
    AgentConversation _conversation;
    CodexAgent _codex;
    CancellationTokenSource _cancel;
    Task _running;
    TaskCompletionSource<string> _answer;
    string _pending;
    string _activeRequest;
    string _system;
    JsonObject _goalOptions;
    Task _goalStopping = Task.CompletedTask;
    Task _dangerDelivery = Task.CompletedTask;
    Task _idleReaction = Task.CompletedTask;
    int _lastDangerNotice;
    internal static JsonObject GoalState => _instance?._codex?.GoalState;
    DateTime _lastFeedback;
    DateTime _lastWatch;
    JsonArray _schemas;
    readonly ConcurrentQueue<string> _combatMessages = new();
    internal static bool CombatMessagesPending => _instance?._combatMessages.IsEmpty == false;
    internal static JsonArray TakeCombatMessages()
    {
        var messages = new JsonArray();
        if (_instance != null)
            while (_instance._combatMessages.TryDequeue(out string message)) messages.Add(message);
        return messages;
    }
    public static string Status { get; private set; } = "idle";

    // Боевой контроль разрешается по прямой просьбе игрока либо по узкому системному PvE-разрешению хоста.
    internal static bool CurrentRequestAuthorizesBossControl { get; set; }

    static bool ExplicitlyRequestsBossFight(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string value = text.ToLowerInvariant();
        bool hasTarget = System.Text.RegularExpressions.Regex.IsMatch(value,
            @"босс|boss|корол[ьяюе]\s+слизн|king\s+slime|глаз\s+ктулху|eye\s+of\s+cthulhu|пожирател|eater\s+of\s+worlds|мозг\s+ктулху|brain\s+of\s+cthulhu|королев[ауы]\s+пч[её]л|queen\s+bee|скелетрон|skeletron|стен[аыуе]\s+плоти|wall\s+of\s+flesh|близнец|twins|уничтожител|destroyer|плантер|plantera|голем|golem|культист|lunatic|мунлорд|moon\s+lord|герцог|fishron|императриц|empress");
        bool hasAction = System.Text.RegularExpressions.Regex.IsMatch(value,
            @"убей|убить|победи|победить|атакуй|атаковать|сразись|сразиться|дерись|начни\s+бой|начать\s+бой|fight|attack|kill|engage|start\s+(a\s+)?boss\s+fight");
        bool isNegated = System.Text.RegularExpressions.Regex.IsMatch(value,
            @"не\s+(атакуй|атаковать|трогай|начинай)|не\s+надо|без\s+боя|don't|do\s+not|avoid|stop\s+fighting");
        return hasTarget && hasAction && !isNegated;
    }
    internal static bool Processing => _instance?._running?.IsCompleted == false
        && _instance._cancel?.IsCancellationRequested == false && _instance._answer == null;

    internal static JsonArray ObserveTiles(Player player)
    {
        var result = new JsonArray();
        var watch = AgentTools.Watches;
        if (!watch.Subscribed("nearby_tile")) return result;
        int px = (int)(player.Center.X / 16), py = (int)(player.Center.Y / 16), radius = watch.Radius;
        for (int x = Math.Max(0, px - radius); x <= Math.Min(Main.maxTilesX - 1, px + radius); x++)
            for (int y = Math.Max(0, py - radius); y <= Math.Min(Main.maxTilesY - 1, py + radius); y++)
            {
                int distance = Math.Abs(x - px) + Math.Abs(y - py);
                if (distance > radius) continue;
                var tile = Main.tile[x, y];
                if (!tile.HasTile || !watch.WatchesTile(tile.TileType)) continue;
                result.Add(new JsonObject { ["tile_type"] = (int)tile.TileType, ["x"] = x, ["y"] = y,
                    ["frame_x"] = (int)tile.TileFrameX, ["frame_y"] = (int)tile.TileFrameY,
                    ["distance_tiles_manhattan"] = distance, ["liquid_amount"] = (int)tile.LiquidAmount,
                    ["liquid_type"] = tile.LiquidType, ["route_assessed"] = false,
                    ["unit"] = "tile_cell", ["collection_verified"] = false });
            }
        return result;
    }

    public override void Load()
    {
        if (Main.dedServ) return;
        _instance = this;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(300) };
        _conversation = new AgentConversation(_http);
        _system = Encoding.UTF8.GetString(Mod.GetFileBytes("Agent/System.txt"));
        _schemas = JsonNode.Parse(Encoding.UTF8.GetString(Mod.GetFileBytes("Agent/Tools.json"))).AsArray();
        AgentControlSession.DescribeClaims(_schemas);
        AgentScript.DescribePrograms(_schemas);
    }

    public static void Submit(string text)
    {
        if (!AgentNetwork.CanAutomate) { AgentChat.Say("Используй /ai <номер> task <команда>, чтобы обратиться к ИИ-игроку."); return; }
        if (!Config.I.AgentEnabled) { AgentChat.Say("Встроенный ИИ-агент выключен."); return; }
        var self = _instance;
        if (self == null) return;
        if (string.IsNullOrWhiteSpace(text)) { AgentChat.Say("Команда не должна быть пустой."); return; }
        if (text.Trim() is "stop" or "стоп") { self.Cancel("игрок ввёл команду остановки"); AgentChat.Say("Остановлено."); return; }
        if (text.Trim() == "status") { AgentChat.Say(Status); return; }
        bool goalCommand = text.StartsWith("/goal ", StringComparison.Ordinal) || text.StartsWith("goal ", StringComparison.Ordinal);
        if (goalCommand)
        {
            string objective = text[(text.IndexOf(' ') + 1)..].Trim();
            if (objective == "status") { AgentChat.Say(GoalState?.ToJsonString() ?? "Нет цели Codex."); return; }
            if (objective is "pause" or "stop") { self.Cancel("игрок приостановил долгосрочную цель"); AgentChat.Say("Выполнение цели остановлено, прогресс сохранён."); return; }
            if (!Config.I.AgentUseCodex) { AgentChat.Say("Для /goal необходимо включить backend Codex."); return; }
            if (objective == "resume")
            {
                if (self._goalOptions == null) { AgentChat.Say("Нет цели, которую можно продолжить."); return; }
                if (GoalState?["native"]?["status"]?.ToString() is "budgetLimited" or "usageLimited" or "complete")
                { AgentChat.Say("Текущая цель завершена или достигла лимита. Для новой цели явно укажи новую задачу и бюджет."); return; }
                self.Cancel("игрок запросил продолжение цели; предыдущий цикл заменяется");
                string savedObjective = self._goalOptions["objective"]?.ToString() ?? string.Empty;
                CurrentRequestAuthorizesBossControl = ExplicitlyRequestsBossFight(savedObjective);
                self._goalOptions["request"] = Guid.NewGuid().ToString("N");
                self._pending = savedObjective; Status = "queued"; return;
            }
            long? budget = null;
            if (objective.StartsWith("--tokens ", StringComparison.Ordinal))
            {
                var parts = objective.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3 || !long.TryParse(parts[1], out long amount) || amount <= 0)
                { AgentChat.Say("Использование: /tb /goal --tokens целое-положительное-число текст-цели"); return; }
                budget = amount; objective = parts[2];
            }
            if (string.IsNullOrWhiteSpace(objective)) { AgentChat.Say("Цель не должна быть пустой."); return; }
            self.Cancel("получена новая долгосрочная цель");
            CurrentRequestAuthorizesBossControl = ExplicitlyRequestsBossFight(objective);
            self._goalOptions = new JsonObject { ["objective"] = objective, ["request"] = Guid.NewGuid().ToString("N") };
            if (budget.HasValue) self._goalOptions["tokenBudget"] = budget.Value;
            self._pending = objective; Status = "queued";
            Progress("Получена долгосрочная цель. Подготавливаю выполнение и проверку результата.", "queued"); return;
        }
        if (self._answer != null)
        {
            CurrentRequestAuthorizesBossControl |= ExplicitlyRequestsBossFight(text);
            self._answer.TrySetResult(text); self._answer = null;
            Status = "running"; return;
        }
        if (PvpDuel.Active && self._running?.IsCompleted == false)
        {
            self._combatMessages.Enqueue(text);
            Progress("Принято. Требование будет учтено в следующей оценке боя. Для остановки напиши stop.", "Команда по бою в очереди");
            return;
        }
        self.Cancel("получена новая команда игрока");
        CurrentRequestAuthorizesBossControl = ExplicitlyRequestsBossFight(text);
        self._goalOptions = null;
        self._pending = text;
        Status = "queued";
        Progress("Команда получена. Подготавливаю выполнение.", "queued");
    }

    internal static void Progress(string text, string status, bool visible = true)
    {
        Status = status;
        if (_instance != null) _instance._lastFeedback = DateTime.UtcNow;
        DiagLog.Write("[agent] " + status + " " + text);
        if (visible) AgentChat.Say(text);
    }

    internal static void RequestAutonomousBossAssistance(JsonObject evidence)
    {
        var self = _instance;
        if (self == null || Config.I == null || !Config.I.AgentEnabled || !AgentNetwork.CanAutomate
            || !AutonomousBossAssist.CanIssueModelBossControl)
            return;

        const string directive = "Автоматическое системное событие: базовый PvE-контроллер не справился с текущим боссом. "
            + "Хост самостоятельно разрешил бой с этим обнаруженным PvE-боссом; это НЕ разрешение на PvP. "
            + "Не спрашивай игрока и не жди команды. Сначала вызови boss_status и combat_assess с радиусом 50–60, затем get_state для инвентаря/экипировки/баффов. "
            + "Оцени фактический тип оружия, дальность, боеприпасы, урон и состояние босса. Выбери доступное оружие через set_combat, включи boss_control:true и auto_attack:true. "
            + "Проверь, работает ли Jev-уклонение; если оно не даёт полезного движения или требует отсутствующий TypeSafe API, не изображай управление — переключись на безопасный собственный план через доступные инструменты навигации и действия. "
            + "Используй только реальные игровые инструменты. Работай короткими шагами: один-два инструмента, затем повторно проверь boss_status, HP босса, HP игрока и результат. Не создавай длинные блокирующие JavaScript-циклы и не вызывай run_script с бесконечным ожиданием. Если инструмент вернул ошибку, измени способ действия, а не повторяй тот же вызов. "
            + "Не вызывай duel_player/fight_player и не атакуй игроков. Не выбрасывай и не заменяй экипировку без проверки. "
            + "Когда босс побеждён или бой больше невозможен, отключи боевой контроллер и продолжи исходную цель, если она была. "
            + "Не повторяй безрезультатные действия. Состояние встречи и причины эскалации приложены.";
        var payload = new JsonObject
        {
            ["event"] = "autonomous_boss_escalation",
            ["directive"] = directive,
            ["evidence"] = evidence?.DeepClone()
        };
        string request = directive + "\nДанные хоста:" + payload.ToJsonString(AgentTools.ModelJson);

        bool running = self._running != null && !self._running.IsCompleted
            && self._cancel?.IsCancellationRequested == false;
        if (running)
        {
            // Если модель ожидает ask(), передаём эскалацию в ожидающее продолжение.
            if (self._answer != null)
            {
                self._answer.TrySetResult("Системное событие: " + request);
                self._answer = null;
                AgentTools.Watches.Request("Автономный PvE-бой: основная модель должна взять управление текущим боссом.", payload);
                Progress("Подключаю основную модель к бою с боссом.", "Автономный бой: основной ИИ получил событие");
                DiagLog.Write("[автобой-босс] Эскалация передана ожидающему вызова модели.");
                return;
            }

            // Длинный скрипт текущей цели иначе удерживал бы ход модели.
            // Сохраняем исходную задачу, отменяем только текущий ход ИИ и запускаем бой с высшим приоритетом.
            string interruptedGoal = self._activeRequest;
            if (!string.IsNullOrWhiteSpace(interruptedGoal))
                request += "\nИсходная пользовательская задача, которую нужно сохранить и продолжить после победы: " + interruptedGoal;
            DiagLog.Write("[автобой-босс] Прерываю текущий ход основной модели ради приоритетного боя. Исходная задача сохранена: "
                + (!string.IsNullOrWhiteSpace(interruptedGoal) ? "да" : "нет"));
            self.Cancel("автоматическая эскалация: приоритетный бой с PvE-боссом");
            self._activeRequest = null;
            self._pending = request;
            Progress("Босс получил высший приоритет. Приостанавливаю текущий ход и передаю бой основной модели.",
                "Автоматический приоритетный бой");
            return;
        }

        // Если задача игрока уже стоит в очереди, босс имеет приоритет, а исходная команда сохраняется следом.
        if (!string.IsNullOrWhiteSpace(self._pending))
            request += "\nПосле завершения встречи вернись к ранее ожидавшей команде игрока: " + self._pending;
        self._pending = request;
        Progress("Базовый боевой контроллер не справился. Запускаю основную модель ИИ для самостоятельного боя с боссом.",
            "Автоматический вызов основной модели");
        DiagLog.Write("[автобой-босс] Основной ИИ поставлен в очередь автоматически.");
    }

    internal static void NotifyAutonomousBossEncounterEnded(string bossNames, string reason)
    {
        var self = _instance;
        if (self == null) return;

        // Если босс умер до запуска поставленного в очередь запроса, не запускаем модель
        // уже после победы. Восстанавливаем ранее ожидавшую команду игрока, если она была.
        const string restoreMarker = "\nПосле завершения встречи вернись к ранее ожидавшей команде игрока: ";
        if ((self._running == null || self._running.IsCompleted) && self._pending != null
            && self._pending.StartsWith("Автоматическое системное событие: базовый PvE-контроллер", StringComparison.Ordinal))
        {
            int marker = self._pending.IndexOf(restoreMarker, StringComparison.Ordinal);
            self._pending = marker >= 0 ? self._pending[(marker + restoreMarker.Length)..] : null;
            DiagLog.Write("[автобой-босс] Босс побеждён до запуска основной модели; автоматический запрос снят.");
            return;
        }

        if (self._running == null || self._running.IsCompleted
            || self._cancel?.IsCancellationRequested != false) return;

        var evidence = new JsonObject
        {
            ["event"] = "autonomous_boss_ended",
            ["boss_names"] = bossNames ?? string.Empty,
            ["reason"] = reason ?? "встреча завершена"
        };
        if (self._answer != null)
        {
            self._answer.TrySetResult("Системное событие: бой с боссом завершён. Немедленно прекрати боевые действия, проверь состояние игрока и вернись к исходной задаче. " + evidence.ToJsonString(AgentTools.ModelJson));
            self._answer = null;
        }
        AgentTools.Watches.Request("Автономная встреча с боссом завершена; останови боевой план и вернись к исходной цели.", evidence);
        DiagLog.Write("[автобой-босс] Основной ИИ уведомлён о завершении встречи.");
    }

    void Cancel(string reason = "внешняя отмена")
    {
        if (reason == "игрок ввёл команду остановки")
            AutonomousBossAssist.SuppressUntilEncounterEnds();
        _pending = null;
        if (reason == "игрок ввёл команду остановки") _activeRequest = null;
        CurrentRequestAuthorizesBossControl = false;
        bool wasRunning = _running != null && !_running.IsCompleted && _cancel?.IsCancellationRequested == false;
        bool stopActions = wasRunning;
        if (wasRunning) DiagLog.Write("[агент] Скрипт отменён: " + reason);
        _cancel?.Cancel();
        if (_goalStopping.IsCompleted && _codex?.GoalState?["native"]?["status"]?.ToString() == "active")
        {
            var codex = _codex;
            _goalStopping = Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await codex.SuspendGoal("paused", timeout.Token); }
                catch (Exception error) { DiagLog.Write("[agent] goal pause failed: " + error.Message); }
            });
        }
        if (stopActions || PvpDuel.Active || AgentTools.Actions.HasActive || AgentTools.HasBossControlOverride) AgentTools.Stop();
        while (_combatMessages.TryDequeue(out _)) { }
        _answer?.TrySetCanceled(); _answer = null;
        Status = "idle";
    }

    public static void Stop() => _instance?.Cancel("игрок ввёл команду остановки");

    void CloseCodex()
    {
        var codex = _codex; _codex = null;
        if (codex == null) return;
        if (_goalStopping.IsCompleted) codex.Dispose();
        else _ = _goalStopping.ContinueWith(_ => codex.Dispose(), TaskScheduler.Default);
    }

    public override void PostUpdateEverything()
    {
        if (Main.dedServ) return;
        if (!Config.I.AgentEnabled || !AgentNetwork.CanAutomate)
        {
            AutonomousBossAssist.Reset();
            Cancel("агент выключен или автоматизация недоступна");
            CloseCodex();
            return;
        }
        int frameWaiters = FrameQueue.Count;
        for (int i = 0; i < frameWaiters && FrameQueue.TryDequeue(out var waiter); i++) waiter();
        while (MainQueue.TryDequeue(out var action)) action();
        AutonomousBossAssist.Update();
        CompanionDecisionLoop.EnsureStarted();
        if (!Main.gameMenu && _running?.IsCompleted == false && _cancel?.IsCancellationRequested == false)
        {
            AgentTools.ObserveBossControl(Processing);
            AgentTools.ContinuePreparedNode(_cancel.Token);
            AgentTools.ObserveContinuity();
            AgentTools.LootPassingChest();
        }
        if (!Main.gameMenu && (AgentTools.Watches.LocalDelivery || AgentTools.Watches.HasScriptHandlers
                || _running?.IsCompleted == false && _cancel?.IsCancellationRequested == false)
            && AgentTools.Watches.Armed && DateTime.UtcNow - _lastWatch >= TimeSpan.FromMilliseconds(250))
        {
            _lastWatch = DateTime.UtcNow;
            var p = Main.LocalPlayer;
            var chests = new JsonArray();
            foreach (var chest in Main.chest)
                if (chest != null && chest.item.Any(i => !i.IsAir)
                    && Math.Abs(chest.x - p.Center.X / 16) + Math.Abs(chest.y - p.Center.Y / 16) <= AgentTools.Watches.Radius)
                    chests.Add(new JsonObject { ["x"] = chest.x, ["y"] = chest.y });
            AgentTools.Watches.Observe(new JsonObject { ["hp"] = p.statLife, ["max_hp"] = p.statLifeMax2,
                ["dead"] = p.dead, ["suffocating"] = p.suffocating,
                ["tick"] = (long)Main.GameUpdateCount, ["honey_slowed"] = p.honeyWet && !p.ignoreWater,
                ["last_damage"] = AgentTools.LastDamage?.DeepClone(), ["last_death"] = AgentTools.LastDeath?.DeepClone(),
                ["item_counts"] = new JsonObject(p.inventory.Where(item => !item.IsAir).GroupBy(item => item.type)
                    .Select(group => new System.Collections.Generic.KeyValuePair<string, JsonNode>(group.Key.ToString(), JsonValue.Create(group.Sum(item => item.stack))))),
                ["pos"] = new JsonObject { ["x"] = p.position.X, ["y"] = p.position.Y },
                ["inventory_full"] = !p.inventory.Take(50).Any(i => i.IsAir), ["chests"] = chests,
                ["bosses"] = new JsonArray(Main.npc.Where(n => n != null && n.active && n.boss && n.life > 0
                    && Math.Abs(n.Center.X - p.Center.X) + Math.Abs(n.Center.Y - p.Center.Y) <= 200 * 16)
                    .Select(n => (JsonNode)new JsonObject { ["who"] = n.whoAmI, ["type"] = n.type,
                        ["name"] = Terraria.Lang.GetNPCNameValue(n.type), ["hp"] = n.life, ["max_hp"] = n.lifeMax,
                        ["x"] = n.Center.X / 16f, ["y"] = n.Center.Y / 16f, ["tick"] = Main.GameUpdateCount }).ToArray()),
                ["tiles"] = ObserveTiles(p),
                ["drops"] = AgentTools.Watches.Subscribed("nearby_drop") ? NearbyDrops.Read(AgentTools.Watches.Radius) : null,
                ["actions"] = AgentTools.Actions.Summary() });
            if (AgentTools.Watches.Samples % 20 == 0)
                DiagLog.Write("[agent_observe] " + AgentTools.Watches.LastObservation.ToJsonString());
            if (_running?.IsCompleted == false && _cancel?.IsCancellationRequested == false && _idleReaction.IsCompleted)
                _idleReaction = AgentTools.ReactWhileIdle(_cancel.Token);
            if (_codex != null && Processing && _dangerDelivery.IsCompleted)
            {
                var danger = AgentTools.Watches.Pending()["events"].AsArray().LastOrDefault(e =>
                    e["id"].GetValue<int>() > _lastDangerNotice
                    && (e["kind"].ToString() is "low_health" or "honey_slowdown" || !AgentTools.Watches.LocalDelivery
                        && e["kind"].ToString() is "suffocating" or "player_died"));
                if (danger != null)
                {
                    _lastDangerNotice = danger["id"].GetValue<int>();
                    var observation = new JsonObject { ["event_id"] = _lastDangerNotice, ["kind"] = danger["kind"].DeepClone(),
                        ["hp"] = p.statLife, ["max_hp"] = p.statLifeMax2, ["dead"] = p.dead,
                        ["potion_delay_ticks"] = p.potionDelay, ["active_handle"] = AgentTools.Actions.ActiveHandle,
                        ["last_damage"] = AgentTools.LastDamage?.DeepClone() };
                    if (danger["kind"].ToString() == "honey_slowdown") observation["honey_slowed"] = true;
                    string instruction = "Наблюдение опасности в реальном времени. Сохрани исходную цель и прогресс. "
                        + "Низкое здоровье или удушье требуют проверки состояния, лечения либо безопасного отступления; не жди ручного решения, если доступно безопасное действие. "
                        + "Бой с боссом управляется отдельным автономным PvE-контуром и будет передан основной модели только при подтверждённой неэффективности базового контроллера. Учитывай явные ограничения задачи: ";
                    _dangerDelivery = _codex.Steer(instruction + observation.ToJsonString(AgentTools.ModelJson), _cancel.Token);
                }
                else _dangerDelivery = AgentTools.NotifyExecution(_codex, _cancel.Token);
            }
        }
        if (Status == "Выполняется фоновое действие" && !AgentTools.Actions.HasActive) Status = "idle";
        if (PvpDuel.Active) PvpDuel.Update(Main.LocalPlayer);
        if (_running != null && !_running.IsCompleted && _cancel?.IsCancellationRequested == false
            && _answer == null && DateTime.UtcNow - _lastFeedback >= TimeSpan.FromSeconds(30))
            Progress("Задача ещё выполняется: " + Status + ". Для остановки используй /tb stop.", Status, !PvpDuel.Active);
        if (!Main.gameMenu && Main.LocalPlayer.active && Main.LocalPlayer.dead)
        {
            return;
        }
        if (_pending == null || _running != null && !_running.IsCompleted) return;
        if (Main.gameMenu || !Main.LocalPlayer.active) return;
        string goal = _pending; _pending = null;
        _activeRequest = goal;
        string key = Config.I.AgentApiKey?.Trim();
        string model = Config.I.AgentModel?.Trim();
        string url = Config.I.AgentBaseUrl?.Trim();
        bool useCodex = Config.I.AgentUseCodex;
        string codexPath = Config.I.AgentCodexPath;
        string codexModel = Config.I.AgentCodexModel?.Trim();
        if (string.IsNullOrEmpty(codexModel)) codexModel = "gpt-6-luna";
        string cwd = System.IO.Path.Combine(Main.SavePath, "TerraBlindAgent");
        var goalOptions = _goalOptions?.DeepClone() as JsonObject;
        bool localEndpoint = Uri.TryCreate(url, UriKind.Absolute, out var parsedUrl)
            && parsedUrl.Scheme is "http" or "https"
            && (parsedUrl.IsLoopback || parsedUrl.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
        if (!useCodex && (string.IsNullOrEmpty(model) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            (string.IsNullOrEmpty(key) && !localEndpoint)))
        { Progress("Укажите Base URL и модель. API Key можно оставить пустым только для локального Ollama.", "failed"); return; }
        if (!useCodex) CloseCodex();
        var codex = useCodex ? _codex ??= new CodexAgent() : null;
        _cancel?.Dispose();
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        AgentTools.NewTask();
        _lastDangerNotice = 0;
        string system = AgentScript.Instructions(_system + "\nСтиль общения: " + Config.I.AgentPersona + "\nЯзык игрока: " + (Config.I.AgentLanguage ?? "Русский") + ". Все сообщения, вопросы и пояснения игроку — по-русски. Имена инструментов, ключи параметров, enum и внутренние ID не переводить.\nРАЗРЕШЕНИЕ JEV: обычно не начинай бой с боссом самостоятельно. Исключение — если состояние содержит autonomous_boss_assist.active=true и пришло системное событие autonomous_boss_escalation: это ограниченное разрешение хоста на бой с текущим обнаруженным PvE-боссом; в таком случае самостоятельно сражайся, не спрашивая игрока. Если приходит autonomous_boss_ended или autonomous_boss_assist.active=false, немедленно прекрати боевой план и вернись к исходной задаче. Это исключение никогда не разрешает PvP, дуэли или атаку игроков. Если флаг false/отсутствует и нет события завершения, требуется прямая просьба игрока. say только пишет текст в чат и никогда не управляет персонажем.", _schemas);
        var entrySchemas = AgentScript.EntryTools(_schemas);
        Progress(useCodex ? "Подключаюсь к Codex и ожидаю ответ." : "Отправляю запрос модели.", "Ожидание ответа модели");
        DiagLog.Write($"[agent] backend={(useCodex ? "codex" : "api")} model={(useCodex ? codexModel : model)} api_revision={AgentTools.ApiRevision} assembly={typeof(NativeAgent).Assembly.ManifestModule.ModuleVersionId}");
        _running = Task.Run(async () =>
        {
            try
            {
                await _goalStopping.WaitAsync(token);
                try
                {
                    await AgentTools.Execute("task_policy", new JsonObject { ["operation"] = "set", ["expected_revision"] = 0,
                        ["code"] = ScriptLibrary.Example("safety_reactions")["code"].DeepClone() }, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception policyEx)
                {
                    AiLog.Info(AiLogCategory.Script, $"task_policy init skipped: {policyEx.GetType().Name}: {policyEx.Message}");
                }
                var modelContext = new AgentContext();
                int contextRevision = 0;
                Task<bool> Covered() => OnMain(() => (AgentTools.ControlSession.PrimaryActive || AgentTools.Actions.HasPrimaryControl)
                    && !Main.LocalPlayer.dead && !AgentTools.Watches.HasModelInterrupting, token);
                async Task<string> Context()
                {
                    if (useCodex)
                    {
                        bool executing = await Covered();
                        await codex.PrepareContext(codexPath, cwd, codexModel, system, entrySchemas, goalOptions != null, token,
                            compact: executing, keepExecuting: Covered);
                    }
                    if (useCodex && contextRevision != codex.ContextRevision)
                    { modelContext.Reset(); contextRevision = codex.ContextRevision; }
                    string result = modelContext.Capture(JsonNode.Parse(await AgentTools.State(token)).AsObject()).ToJsonString(AgentTools.ModelJson);
                    DiagLog.Write($"[agent-context] chars={result.Length} revision={contextRevision}");
                    return result;
                }
                string state = await Context();
                void Say(string text) => MainQueue.Enqueue(() => { if (!token.IsCancellationRequested) AgentChat.Say(text); });
                string input = goal + "\nТекущее состояние:" + state;
                long recoverySession = -1;
                int noProgressContinuations = 0;
                int preparationContinuations = 0;
                string preparedAttempt = null;
                bool preparedDuringRespawn = false;
                while (true)
                {
                    int progressBefore = await OnMain(() => AgentTools.Plan.Progress, token);
                    int arrivalsBefore = AgentTools.Actions.NavigationArrivals;
                    int discoveriesBefore = await OnMain(() => AgentTools.DiscoveryRevision, token);
                    var workflowBefore = await OnMain(() => AgentTools.Workflows.ToDictionary(w => w.Key, w => w.Value.Segment), token);
                    if (useCodex)
                        await codex.RunAsync(input, codexPath, cwd, codexModel, system, entrySchemas, AgentTools.Execute, Say, token, goalOptions, Context,
                            Covered);
                    else
                        await _conversation.RunAsync(input, url, key, model, system, entrySchemas, AgentTools.Execute, Say, token);
                    bool scriptYielded = await OnMain(() => AgentTools.Workflows.Any(w => w.Value.Yielded
                        && w.Value.Segment > (workflowBefore.TryGetValue(w.Key, out int previous) ? previous : 0)), token);
                    bool reviewRequested = await OnMain(() => AgentTools.Workflows.Any(w => w.Value.ReviewRequested
                        && w.Value.Segment > (workflowBefore.TryGetValue(w.Key, out int previous) ? previous : 0)), token);
                    var backgroundReview = System.Diagnostics.Stopwatch.StartNew();
                    bool historyChanged = useCodex && contextRevision != codex.ContextRevision;
                    string preparingAttempt = await OnMain(() => AgentTools.PreparationContext(
                        AgentTools.Actions.ActiveAttempt, AgentTools.Actions.ActiveNode), token);
                    var preparation = await OnMain(() => (Delay: AgentTools.Plan.RequiresNodeExecution ? 0 : 15,
                        Nodes: AgentTools.Plan.PreparationNodes(AgentTools.Actions.ActiveNode, AgentTaskEvidence.Measure)), token);
                    bool prepareNext = historyChanged || preparingAttempt != null && preparingAttempt != preparedAttempt
                        && (preparingAttempt != AgentTools.PreparationNotifiedContext || preparation.Nodes.Count > 0);
                    double reviewDelay = preparation.Delay;
                    while (!reviewRequested && (!prepareNext || backgroundReview.Elapsed.TotalSeconds < reviewDelay)
                        && await OnMain(() => AgentTools.Actions.HasActive && (goalOptions != null || AgentTools.Watches.Armed)
                        && !AgentTools.Watches.HasModelInterrupting && !AgentTools.Watches.HasHealthNotice && !AgentTools.Watches.HasAdvisories, token))
                    {
                        await Task.Delay(100, token);
                        preparingAttempt = await OnMain(() => AgentTools.PreparationContext(
                            AgentTools.Actions.ActiveAttempt, AgentTools.Actions.ActiveNode), token);
                        prepareNext = historyChanged || preparingAttempt != null && preparingAttempt != preparedAttempt
                            && (preparingAttempt != AgentTools.PreparationNotifiedContext || preparation.Nodes.Count > 0);
                    }
                    if (!reviewRequested && (prepareNext
                        || await OnMain(() => AgentTools.Watches.HasHealthNotice || AgentTools.Watches.HasAdvisories, token))
                        && await OnMain(() => AgentTools.Actions.HasActive && !AgentTools.Watches.HasModelInterrupting, token))
                    {
                        preparedAttempt = preparingAttempt;
                        var healthNotices = await OnMain(AgentTools.Watches.TakeHealthNotices, token);
                        var opportunities = await OnMain(AgentTools.Watches.Advisories, token);
                        input = "Параллельное наблюдение: фоновое действие продолжается. Подготовь on_failure текущего узла и скрипт следующего узла; если родительский скрипт независимого действия завершился, свяжи продолжение через action_queue."
                            + "\nУзлы, требующие подготовки: " + preparation.Nodes.ToJsonString()
                            + "\nУведомления о здоровье:" + healthNotices.ToJsonString()
                            + "\nВозможности по пути:" + opportunities.ToJsonString(AgentTools.ModelJson)
                            + "\nТекущее состояние:" + await Context();
                        await OnMain(() => { DiagLog.Write("[agent] background_review active_handle=" + AgentTools.Actions.ActiveHandle
                            + " prepare=" + prepareNext + " health=" + healthNotices.Count
                            + " opportunities=" + string.Join(",", opportunities.Select(e => e["kind"]?.ToString()))); return true; }, token);
                        continue;
                    }
                    if (await OnMain(() => AgentTools.Watches.HasModelInterrupting, token))
                    {
                        if (AgentTools.Actions.NavigationArrivals > arrivalsBefore) noProgressContinuations = 0;
                        string handle = AgentTools.Actions.ActiveHandle;
                        if (handle != null) await AgentTools.Actions.Control(handle, "pause", null, token);
                        if (goalOptions == null && await OnMain(() => AgentTools.Recovery.Exhausted, token)) break;
                        var events = await OnMain(() => AgentTools.Watches.TakeModelInterrupts(8), token);
                        input = "Событие приостановило фоновое действие и освободило ввод. Скорректируй оставшийся код; завершённые step сохранены, uncertain сначала проверь."
                            + "Временные параметры относятся только к этому действию и не расширяют разрешения игрока. При продолжении используй тот же handle.\nСобытие:" + events.ToJsonString()
                            + "\nТекущее состояние:" + await Context();
                        continue;
                    }
                    bool died = await OnMain(() => Main.LocalPlayer.dead, token);
                    if (died && !await OnMain(() => PvpDuel.Active, token))
                    {
                        if (preparedDuringRespawn)
                            while (await OnMain(() => Main.LocalPlayer.dead, token)) await Task.Delay(250, token);
                        preparedDuringRespawn = await OnMain(() => Main.LocalPlayer.dead, token);
                        input = preparedDuringRespawn
                            ? "Продолжай исходную цель. Персонаж ожидает возрождения. Проверь ресурсы, рецепты и обстановку, обнови скрипты незавершённых узлов и подготовь восстановление. После возрождения сверь новую позицию перед действиями.\nТекущее состояние:" + await Context()
                            : "Продолжай исходную цель. Персонаж погиб и уже возродился. Выполняй подготовленный план восстановления с учётом текущего состояния.\nТекущее состояние:" + await Context();
                        continue;
                    }
                    preparedDuringRespawn = false;
                    bool canContinue = await OnMain(() => AgentTools.Plan.Incomplete
                        && AgentTools.Plan.Snapshot()["status"]?.ToString() != "blocked"
                        && !PvpDuel.Active, token);
                    if (goalOptions != null && !await OnMain(() => AgentTools.Plan.VerifyFinal(AgentTaskEvidence.Measure)["verified"].GetValue<bool>(), token))
                        canContinue = await OnMain(() => AgentTools.Plan.Snapshot()["status"]?.ToString() != "blocked", token);
                    bool progressed = await OnMain(() => AgentTools.Plan.Progress > progressBefore, token)
                        || AgentTools.Actions.NavigationArrivals > arrivalsBefore;
                    if (AgentTools.Actions.NavigationArrivals > arrivalsBefore)
                        await OnMain(() => { DiagLog.Write("[agent_progress] navigation_arrivals=" + AgentTools.Actions.NavigationArrivals); return true; }, token);
                    if (scriptYielded)
                    {
                        canContinue = true;
                    }
                    if (progressed) { noProgressContinuations = 0; preparationContinuations = 0; }
                    if (await OnMain(() => AgentTools.Recovery.Exhausted, token)) canContinue = false;
                    if (canContinue && await OnMain(() => AgentTools.Recovery.Offer(), token))
                    {
                        input = "Ошибка инструмента: исправь параметры, источник или локальный план по фактическим данным и продолжай исходную задачу."
                            + "Не более трёх раундов исправления и не более трёх попыток с одинаковыми неудачными параметрами.\nДанные об ошибке:"
                            + (await OnMain(() => AgentTools.Recovery.Snapshot(), token)).ToJsonString(AgentTools.ModelJson) + "\nТекущее состояние:" + await Context();
                        continue;
                    }
                    bool discovered = await OnMain(() => AgentTools.DiscoveryRevision > discoveriesBefore, token);
                    if (canContinue && (progressed || discovered && preparationContinuations++ < 4 || noProgressContinuations++ < 1))
                    {
                        input = "План не завершён или скрипт вернул yield: продолжай текущий workflow и выполняй оставшиеся шаги; uncertain сначала проверь."
                            + "Для подготовки продолжения допускается не более четырёх раундов новых проверок; повторные запросы не увеличивают лимит. Без новых данных или фактического прогресса допускается только одно дополнительное продолжение. Выполняй сбор, перемещение или изготовление; если способа нет, сообщи о блокировке и не делай пустой yield.\nТекущее состояние:"
                            + await Context();
                        continue;
                    }
                    if (goalOptions != null && !await OnMain(() => AgentTools.Plan.VerifyFinal(AgentTaskEvidence.Measure)["verified"].GetValue<bool>(), token))
                    {
                        await OnMain(() => { Progress("Цель ещё не достигнута, корректирую план.", "Продолжение цели", false); return true; }, token);
                        input = "Цель ещё не прошла проверку хоста. Устрани текущую блокировку и продолжай исходный план."
                            + "Активные фоновые действия продолжаются; при ошибке выбери новый способ по свежим данным."
                            + "Исправь заблокированные узлы, сохранив достигнутый прогресс."
                            + "\nТекущее состояние:" + await Context();
                        continue;
                    }
                    JsonObject report;
                    while (true)
                    {
                        report = await OnMain(() =>
                        {
                            if (!PvpDuel.Active) return new JsonObject { ["ended"] = true };
                            Status = "Ожидание команды по бою (модель не вызывается)";
                            bool requested = CombatMessagesPending;
                            if (!requested && (!PvpDuel.RecoveryRequired || recoverySession == PvpDuel.Session)) return null;
                            if (!requested) recoverySession = PvpDuel.Session;
                            var current = PvpDuel.Report();
                            current["player_messages"] = TakeCombatMessages();
                            return current;
                        }, token);
                        if (report != null) break;
                        await Task.Delay(250, token);
                    }
                    if (report["ended"] != null) break;
                    input = "Новое требование по PvP или разовый запрос помощи при блокировке: обработай его и заверши текущий цикл; Jev продолжит управление активной PvP-сессией.\nТекущая ситуация в PvP: " + report.ToJsonString();
                }
                if (goalOptions != null)
                {
                    var final = await codex.CompleteGoal(ct => OnMain(() =>
                    {
                        var verified = AgentTools.Plan.VerifyFinal(AgentTaskEvidence.Measure);
                        if (AgentTools.Actions.HasActive) verified["verified"] = false;
                        return verified;
                    }, ct), token);
                    if (final?["verified"]?.GetValue<bool>() != true)
                    {
                        string handle = AgentTools.Actions.ActiveHandle;
                        if (handle != null) await AgentTools.Actions.Control(handle, "pause", null, token);
                        if (await OnMain(() => AgentTools.Recovery.Exhausted || AgentTools.Plan.Snapshot()["status"]?.ToString() == "blocked", token))
                            await codex.SuspendGoal("blocked", token);
                    }
                    await OnMain(() => { DiagLog.Write("[agent] goal result " + final?.ToJsonString()); return true; }, token);
                }
                await OnMain(() =>
                {
                    if (AgentTools.Plan.Incomplete || AgentTools.Workflows.Values.Any(w => w.Yielded)
                        || goalOptions != null && codex.GoalState?["native"]?["status"]?.ToString() != "complete")
                    {
                        if (goalOptions != null)
                            Progress("Текущий цикл не завершён; пустые повторы остановлены. Цель и прогресс сохранены. Ожидаю исправления или /tb /goal resume.", "needs_repair");
                        else Progress("Текущий цикл завершён, но долгосрочная задача ещё не прошла проверку. Прогресс сохранён; отправь команду для продолжения.", "paused");
                    }
                    else Status = AgentTools.Actions.HasActive ? "Выполняется фоновое действие" : "idle";
                    if (!AgentTools.Actions.HasActive && !AgentTools.Plan.Incomplete)
                    { AgentTools.ClearTaskPolicy(reason: "agent_idle_no_pending_work"); AgentTools.Watches.End(); }
                    return true;
                }, token);
            }
            catch (OperationCanceledException) { }
            catch (GoalBudgetExceededException error)
            {
                await OnMain(() => { AgentTools.Stop(); Progress(error.Message, "budgetLimited"); return true; }, default);
            }
            catch (Exception ex)
            {
                string error = string.IsNullOrEmpty(key) ? ex.Message : ex.Message.Replace(key, "[redacted]");
                MainQueue.Enqueue(() =>
                {
                    if (token.IsCancellationRequested) return;
                    AgentTools.Plan.Record("host_failure", error);
                    AgentTools.Stop(); Status = "failed";
                    DiagLog.Write("[agent] " + error);
                    AgentChat.Say("Не удалось завершить выполнение: " + error);
                });
            }
        });
    }

    internal static Task<T> OnMain<T>(Func<T> action, CancellationToken token)
    {
        var result = new TaskCompletionSource<T>();
        var registration = token.Register(() => result.TrySetCanceled(token));
        MainQueue.Enqueue(() =>
        {
            try
            {
                if (!token.IsCancellationRequested) result.TrySetResult(action());
            }
            catch (Exception ex) { result.TrySetException(ex); }
            finally { registration.Dispose(); }
        });
        return result.Task;
    }

    internal static Task NextUpdate(CancellationToken token)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = token.Register(() => result.TrySetCanceled(token));
        FrameQueue.Enqueue(() => { result.TrySetResult(true); registration.Dispose(); });
        return result.Task;
    }

    internal static void ValidateTool(string name, JsonObject args)
    {
        var schema = _instance?._schemas?.FirstOrDefault(t => t["function"]?["name"]?.ToString() == name);
        if (schema == null) throw new ArgumentException("Неизвестный игровой инструмент: " + name);
        foreach (var field in schema["function"]?["parameters"]?["required"]?.AsArray() ?? new JsonArray())
            if (args[field.ToString()] == null)
            {
                var error = new ArgumentException("У инструмента отсутствует обязательный параметр: " + field);
                error.Data["tool_schema"] = schema["function"].DeepClone();
                throw error;
            }
    }

    internal static JsonObject DescribeApi(JsonObject args) => AgentScript.DescribeApi(_instance._schemas, args);

    internal static async Task<string> Ask(string question, CancellationToken token)
    {
        Task<string> answer = await OnMain(() =>
        {
            _instance._answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Status = "waiting for answer";
            AgentChat.Say(question);
            return _instance._answer.Task;
        }, token);
        return await answer.WaitAsync(token);
    }

    public override void OnWorldUnload()
    {
        CompanionExecutor.Stop("выход из игрового мира");
        CompanionDecisionLoop.Stop("выход из игрового мира");
        CompanionFollow.Stop("выход из игрового мира");
        CompanionTasks.CancelAll("выход из игрового мира");
        CompanionPermissions.ResetForWorldUnload();
        AutonomousBossAssist.Reset();
        Cancel("выход из игрового мира");
        AgentTools.ClearTaskPolicy(true, "world_unload");
        AgentTools.Plan.Reset();
        AgentTools.Workflows.Clear();
        AgentTools.Actions.Reset();
        AgentTools.Control.Reset();
        AgentTools.ControlSession.Reset();
        AgentTools.LastDamage = AgentTools.LastDeath = AgentTools.LastContactEscape = AgentTools.LastAutomaticHeal = null;
        AgentTools.ContactEscapeActive = false;
        CombatLoadout.PreferredType = 0;
        AgentTaskEvidence.Reset();
        PlayerCombat.Stop();
        PvpDuel.Stop();
        CloseCodex();
        _goalOptions = null;
        if (_http != null) _conversation = new AgentConversation(_http);
        AgentPermissions.Reset();
    }

    public override void Unload()
    {
        CompanionExecutor.Stop("выгрузка мода");
        CompanionDecisionLoop.Stop("выгрузка мода");
        CompanionFollow.Stop("выгрузка мода");
        Cancel("выгрузка мода");
        CloseCodex();
        _http?.Dispose();
        _instance = null;
        while (MainQueue.TryDequeue(out _)) { }
    }
}

public static class AgentPermissions
{
    static bool dodge = true, attack = true;
    public static bool CanDodge(bool delegated = false) => dodge
        && (AutonomousBossAssist.OverridesManualControl || AgentTools.ControlAllows(ControlBehavior.Dodge, ControlChannels.Movement, delegated));
    public static bool CanAttack(bool delegated = false) => attack
        && (AutonomousBossAssist.OverridesManualControl || AgentTools.ControlAllows(ControlBehavior.Attack, ControlChannels.ItemUse, delegated));
    public static bool Dodge { get => CanDodge(); set => dodge = value; }
    public static bool Attack { get => CanAttack(); set => attack = value; }
    internal static (bool Attack, bool Dodge) RawSnapshot() => (attack, dodge);
    internal static void RestoreRaw(bool attackValue, bool dodgeValue) { attack = attackValue; dodge = dodgeValue; }
    public static void Reset() { dodge = attack = true; }
}

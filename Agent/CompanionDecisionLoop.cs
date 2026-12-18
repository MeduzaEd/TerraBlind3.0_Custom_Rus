using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.ID;

namespace TerraBlind
{
    /// <summary>
    /// Непрерывный асинхронный цикл принятия решений автономного ИИ-напарника через локальную Ollama (qwen2.5:3b).
    /// Архитектура: World State -> Observation -> Task Manager -> Ollama Decision Engine -> Action Validator -> Executor -> Verification.
    /// Не блокирует главный поток, не создаёт дублирующихся циклов и строго соблюдает Fair Play.
    /// </summary>
    public static class CompanionDecisionLoop
    {
        private static readonly object Sync = new();
        private static readonly HttpClient SharedHttp = new();
        private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
        {
            "wait",
            "follow_player",
            "assist_player",
            "gather_wood",
            "gather_stone",
            "gather_ore",
            "explore",
            "stay",
            "defend_self",
            "stop",
            "report"
        };

        private static CancellationTokenSource? _cts;
        private static Task? _loopTask;
        private static readonly SemaphoreSlim WakeSignal = new(0, 1);
        private static volatile string _lastUrgentReason = "";
        private static volatile string _lastDecisionSummary = "ожидание";
        private static long _lastDecisionAtUtcMs;
        private static int _consecutiveFailures;

        public static bool IsRunning
        {
            get { lock (Sync) return _loopTask != null && !_loopTask.IsCompleted; }
        }

        public static string LastDecisionSummary => _lastDecisionSummary;

        public static void SignalUrgentEvent(string reason)
        {
            _lastUrgentReason = reason ?? "urgent_event";
            try
            {
                if (WakeSignal.CurrentCount == 0)
                    WakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Сигнал уже ожидает обработки.
            }
        }

        public static void EnsureStarted()
        {
            if (Main.dedServ || Main.gameMenu || !AgentNetwork.CanAutomate)
                return;
            if (Config.I == null || !Config.I.EnableAutonomousAI || !Config.I.EnableContinuousDecisionLoop)
                return;

            lock (Sync)
            {
                if (_loopTask != null && !_loopTask.IsCompleted)
                    return;

                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _consecutiveFailures = 0;
                _loopTask = Task.Run(() => RunLoopAsync(token), token);
                AiLog.Info(AiLogCategory.Decision, $"Запущен непрерывный цикл решений (interval={Config.I.DecisionIntervalMs} мс, model={ResolveModel()})");
            }
        }

        public static void Stop(string reason = "stop")
        {
            CancellationTokenSource? ctsToCancel;
            lock (Sync)
            {
                ctsToCancel = _cts;
                _cts = null;
                _loopTask = null;
            }

            if (ctsToCancel != null)
            {
                try
                {
                    AiLog.Info(AiLogCategory.Decision, $"Остановка цикла решений: {reason}");
                    ctsToCancel.Cancel();
                    ctsToCancel.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Уже освобождён.
                }
            }
            _lastDecisionSummary = "остановлен";
        }

        private static string ResolveChatCompletionsUrl()
        {
            string raw = Config.I?.OllamaEndpoint?.Trim() ?? "";
            if (string.IsNullOrEmpty(raw))
                raw = Config.I?.AgentBaseUrl?.Trim() ?? "http://127.0.0.1:11434/v1";

            raw = raw.TrimEnd('/');
            if (raw.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return raw;
            if (raw.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return raw + "/chat/completions";
            return raw + "/v1/chat/completions";
        }

        private static string ResolveModel()
        {
            string model = Config.I?.OllamaModel?.Trim() ?? "";
            if (string.IsNullOrEmpty(model))
                model = Config.I?.AgentModel?.Trim() ?? "qwen2.5:3b";
            return model;
        }

        private static async Task RunLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                int intervalMs = Math.Clamp(Config.I?.DecisionIntervalMs ?? 1500, 500, 30000);
                try
                {
                    await WakeSignal.WaitAsync(intervalMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (token.IsCancellationRequested)
                    break;

                if (Config.I == null || !Config.I.EnableAutonomousAI || !Config.I.EnableContinuousDecisionLoop)
                {
                    _lastDecisionSummary = "пауза (выключен в конфиге)";
                    continue;
                }

                // Не мешаем активной сессии Codex / NativeAgent или прямому управлению игрока.
                if (NativeAgent.Processing || Manual.BlocksAutomation || Main.gameMenu)
                    continue;

                try
                {
                    var snapshot = await NativeAgent.OnMain(CaptureObservation, token).ConfigureAwait(false);
                    if (snapshot == null)
                        continue;

                    string urgent = _lastUrgentReason;
                    _lastUrgentReason = "";

                    // Если нет активных задач, нет сопровождения и нет срочной опасности — не перегружаем Ollama.
                    bool hasTask = CompanionTasks.Current != null;
                    bool hasFollow = CompanionFollow.Enabled;
                    bool hasDanger = snapshot["nearby_hostiles"]?.GetValue<int>() > 0 || snapshot["low_hp"]?.GetValue<bool>() == true;
                    if (!hasTask && !hasFollow && !hasDanger && string.IsNullOrEmpty(urgent))
                    {
                        var activated = CompanionTasks.ActivateNext();
                        if (activated == null)
                            continue;
                        hasTask = true;
                    }

                    // Между запросами к модели сохраняем минимальную паузу.
                    long now = Environment.TickCount64;
                    if (string.IsNullOrEmpty(urgent) && now - _lastDecisionAtUtcMs < intervalMs)
                        continue;
                    _lastDecisionAtUtcMs = now;

                    AiLog.InfoThrottled(AiLogCategory.World, "obs",
                        $"hp={snapshot["hp"]}/{snapshot["max_hp"]} hostiles={snapshot["nearby_hostiles"]} follow={CompanionFollow.State} task={CompanionTasks.Current?.Type.ToString() ?? "none"}",
                        5000);

                    JsonObject? decision = await RequestOllamaDecisionAsync(snapshot, urgent, token).ConfigureAwait(false);
                    if (decision == null)
                    {
                        _consecutiveFailures++;
                        continue;
                    }

                    _consecutiveFailures = 0;
                    await ValidateAndExecuteAsync(decision, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _consecutiveFailures++;
                    AiLog.InfoThrottled(AiLogCategory.Decision, "loop_err",
                        $"Ошибка в цикле решений ({_consecutiveFailures}): {ex.Message}", 5000);

                    if (_consecutiveFailures >= 5)
                    {
                        await Task.Delay(5000, token).ConfigureAwait(false);
                        _consecutiveFailures = 0;
                    }
                }
            }
        }

        private static JsonObject? CaptureObservation()
        {
            Player p = Main.LocalPlayer;
            if (p == null || !p.active) return null;

            int hostiles = 0;
            bool bossNear = false;
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC n = Main.npc[i];
                if (n == null || !n.active || n.friendly || n.life <= 0 || n.townNPC || n.CountsAsACritter)
                    continue;
                if (n.damage <= 0) continue;
                float dist = Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center);
                if (dist <= 32f * 16f) hostiles++;
                if (n.boss && dist <= 120f * 16f) bossNear = true;
            }

            int woodCount = 0;
            bool hasAxe = false;
            bool hasPick = false;
            for (int i = 0; i < Math.Min(50, p.inventory.Length); i++)
            {
                Item it = p.inventory[i];
                if (it == null || it.IsAir) continue;
                if (it.type == ItemID.Wood) woodCount += it.stack;
                if (it.axe > 0) hasAxe = true;
                if (it.pick > 0) hasPick = true;
            }

            var current = CompanionTasks.Current ?? CompanionTasks.ActivateNext();
            return new JsonObject
            {
                ["hp"] = p.statLife,
                ["max_hp"] = p.statLifeMax2,
                ["low_hp"] = p.statLife < p.statLifeMax2 * 0.35f,
                ["dead"] = p.dead,
                ["tile_x"] = (int)(p.Center.X / 16f),
                ["tile_y"] = (int)(p.Bottom.Y / 16f),
                ["nearby_hostiles"] = hostiles,
                ["boss_near"] = bossNear,
                ["fair_play"] = Config.I?.EnableFairPlay != false,
                ["inventory"] = new JsonObject
                {
                    ["wood"] = woodCount,
                    ["has_axe"] = hasAxe,
                    ["has_pick"] = hasPick
                },
                ["follow"] = new JsonObject
                {
                    ["enabled"] = CompanionFollow.Enabled,
                    ["target"] = CompanionFollow.TargetPlayerName,
                    ["state"] = CompanionFollow.State.ToString(),
                    ["assist"] = CompanionFollow.AssistMode
                },
                ["current_task"] = current?.ToJson()
            };
        }

        private static async Task<JsonObject?> RequestOllamaDecisionAsync(JsonObject snapshot, string urgentReason, CancellationToken token)
        {
            string url = ResolveChatCompletionsUrl();
            string model = ResolveModel();
            int timeoutSeconds = Math.Clamp(Config.I?.RequestTimeout ?? 120, 10, 300);
            int maxRetries = Math.Clamp(Config.I?.MaxRetries ?? 2, 0, 5);

            const string systemPrompt =
                "Ты модуль принятия решений честного ИИ-напарника в Terraria (Fair Play). " +
                "Верни СТРОГО один JSON-объект без markdown и пояснений вне JSON. " +
                "Формат: {\"action\":\"wait|follow_player|assist_player|gather_wood|gather_stone|gather_ore|explore|stay|defend_self|stop|report\",\"target\":\"\",\"amount\":0,\"reason\":\"кратко на русском\",\"message\":\"\"}. " +
                "Запрещены читы, телепортация, мгновенное получение ресурсов и обход инструментов.";

            string userPrompt = (string.IsNullOrEmpty(urgentReason) ? "" : $"Срочное событие: {urgentReason}\n")
                + "Состояние мира:\n" + snapshot.ToJsonString();

            var payload = new JsonObject
            {
                ["model"] = model,
                ["stream"] = false,
                ["temperature"] = 0.2,
                ["response_format"] = new JsonObject { ["type"] = "json_object" },
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                    new JsonObject { ["role"] = "user", ["content"] = userPrompt }
                }
            };

            string body = payload.ToJsonString();
            string apiKey = Config.I?.AgentApiKey?.Trim() ?? "";

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                token.ThrowIfCancellationRequested();
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                reqCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrEmpty(apiKey))
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                    using var response = await SharedHttp.SendAsync(request, reqCts.Token).ConfigureAwait(false);
                    string raw = await response.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        AiLog.InfoThrottled(AiLogCategory.Ollama, "http_err",
                            $"HTTP {(int)response.StatusCode} (попытка {attempt + 1}/{maxRetries + 1}): {raw[..Math.Min(raw.Length, 240)]}", 5000);
                        continue;
                    }

                    var parsedRoot = JsonNode.Parse(raw);
                    string? content = parsedRoot?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(content))
                        continue;

                    var decision = TryParseActionJson(content);
                    if (decision != null)
                        return decision;

                    AiLog.InfoThrottled(AiLogCategory.Ollama, "bad_json",
                        $"Не удалось разобрать JSON-действие модели qwen2.5:3b (попытка {attempt + 1})", 5000);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    AiLog.InfoThrottled(AiLogCategory.Ollama, "timeout",
                        $"Таймаут запроса к Ollama ({timeoutSeconds}с, попытка {attempt + 1}/{maxRetries + 1})", 5000);
                }
                catch (HttpRequestException ex)
                {
                    AiLog.InfoThrottled(AiLogCategory.Ollama, "conn_err",
                        $"Ollama недоступна по {url}: {ex.Message}", 10000);
                    return null;
                }
            }

            return null;
        }

        public static JsonObject? TryParseActionJson(string content)
        {
            string trimmed = content.Trim();
            int start = trimmed.IndexOf('{');
            int end = trimmed.LastIndexOf('}');
            if (start < 0 || end <= start)
                return null;

            string json = trimmed.Substring(start, end - start + 1);
            try
            {
                return JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static async Task ValidateAndExecuteAsync(JsonObject decision, CancellationToken token)
        {
            string action = (decision["action"]?.GetValue<string>() ?? "wait").Trim().ToLowerInvariant();
            string target = decision["target"]?.GetValue<string>() ?? "";
            int amount = 0;
            try { if (decision["amount"] != null) amount = decision["amount"].GetValue<int>(); }
            catch (FormatException) { amount = 0; }
            catch (InvalidOperationException) { amount = 0; }

            string reason = AgentConversation.VisibleText(decision["reason"]?.GetValue<string>() ?? "");
            string message = AgentConversation.VisibleText(decision["message"]?.GetValue<string>() ?? "");

            // Action Validator: строгий белый список действий.
            if (!AllowedActions.Contains(action))
            {
                AiLog.Info(AiLogCategory.FairPlay, $"Отклонено неразрешённое действие модели: {action}");
                return;
            }

            _lastDecisionSummary = $"{action}" + (string.IsNullOrEmpty(reason) ? "" : $": {reason}");
            AiLog.InfoThrottled(AiLogCategory.Decision, $"act_{action}", $"action={action} target={target} amount={amount} reason={reason}", 2000);

            await NativeAgent.OnMain(() =>
            {
                switch (action)
                {
                    case "wait":
                        break;
                    case "follow_player":
                        if (!string.IsNullOrWhiteSpace(target))
                            CompanionFollow.StartFollow(target, assist: false, out _);
                        break;
                    case "assist_player":
                        if (!string.IsNullOrWhiteSpace(target))
                            CompanionFollow.StartFollow(target, assist: true, out _);
                        break;
                    case "defend_self":
                        Combat.Enabled = true;
                        Dodge.Enabled = true;
                        break;
                    case "stay":
                        CompanionExecutor.Stop("Решение stay");
                        CompanionFollow.Stop("Команда stay");
                        RecedingNav.Stop();
                        break;
                    case "stop":
                        CompanionExecutor.Stop("Решение stop");
                        CompanionFollow.Stop("Решение stop");
                        CompanionTasks.CancelAll("Остановлено циклом решений");
                        RecedingNav.Stop();
                        Combat.Enabled = false;
                        break;
                    case "gather_wood":
                        if (!CompanionExecutor.IsActive)
                            CompanionExecutor.StartGatherWood(amount > 0 ? amount : 30, out _);
                        break;
                    case "gather_stone":
                    case "gather_ore":
                        if (!CompanionExecutor.IsActive)
                            CompanionExecutor.StartGatherStone(amount > 0 ? amount : 50, out _);
                        break;
                    case "explore":
                        if (!CompanionExecutor.IsActive)
                            CompanionExecutor.StartExplore(out _);
                        break;
                    case "report":
                        if (!string.IsNullOrWhiteSpace(message))
                            AgentChat.Say(message);
                        break;
                }
                if (action != "report" && !string.IsNullOrWhiteSpace(message))
                    AgentChat.Say(message);
                return true;
            }, token).ConfigureAwait(false);
        }
    }
}

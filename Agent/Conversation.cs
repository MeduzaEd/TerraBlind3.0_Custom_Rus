using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TerraBlind;

public sealed class AgentConversation
{
    readonly HttpClient _http;
    readonly List<JsonObject> _history = new();
    static readonly HashSet<string> Bulky = new() { "get_state", "terrain_map", "find_tiles", "wiki_page", "item_info", "combat_observe", "combat_start", "duel_player", "combat_update" };

    public AgentConversation(HttpClient http) => _http = http;

    public void Reset() => _history.Clear();

    public async Task RunAsync(string input, string baseUrl, string apiKey, string model,
        string system, JsonArray tools, Func<string, JsonObject, CancellationToken, Task<string>> execute,
        Action<string> say, CancellationToken token)
    {
        _history.Add(new JsonObject { ["role"] = "user", ["content"] = input });
        int languageCorrectionAttempts = 0;
        try
        {
            for (int turn = 0; turn < 40; turn++)
            {
                token.ThrowIfCancellationRequested();
                var messages = Compact(system);
                var payload = new JsonObject
                {
                    ["model"] = model, ["messages"] = messages, ["tools"] = tools.DeepClone()
                };
                string url = baseUrl.TrimEnd('/');
                if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                    url += "/chat/completions";
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrWhiteSpace(apiKey))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
                string text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string error = text.Replace(apiKey, "[redacted]");
                    throw new InvalidOperationException($"HTTP модели {(int)response.StatusCode}: " + error[..Math.Min(error.Length, 1200)]);
                }
                JsonNode root;
                try { root = JsonNode.Parse(text); }
                catch (System.Text.Json.JsonException ex)
                {
                    AiLog.Info(AiLogCategory.Ollama, $"Невалидный JSON от Ollama: {ex.Message}");
                    throw new InvalidOperationException("Ollama вернула некорректный JSON-ответ.");
                }
                var message = root?["choices"]?[0]?["message"] as JsonObject
                    ?? throw new InvalidOperationException("Ответ модели не содержит choices[0].message.");
                var calls = message["tool_calls"] as JsonArray;
                JsonNode assistantContent = message["content"]?.DeepClone();
                if (assistantContent is JsonValue assistantValue && assistantValue.TryGetValue<string>(out string assistantText))
                {
                    string visible = VisibleText(assistantText);
                    // Qwen can occasionally ignore the Russian system instruction and
                    // return a final answer entirely in CJK. Do not silently drop it:
                    // ask for a Russian retry while preserving the tool-call history.
                    bool echoedRetryPrompt = visible.Contains("Повтори предыдущий ответ строго на русском языке", StringComparison.OrdinalIgnoreCase)
                        || visible.Contains("Ответь кратко по-русски", StringComparison.OrdinalIgnoreCase);
                    if ((calls == null || calls.Count == 0) && echoedRetryPrompt)
                    {
                        AiLog.Info(AiLogCategory.Ollama, $"Модель {model} повторила служебную подсказку вместо ответа; вывод в чат подавлен.");
                        say("Модель не дала понятный ответ. Попробуй переформулировать команду короче.");
                        return;
                    }
                    if ((calls == null || calls.Count == 0)
                        && visible.StartsWith("Ответ скрыт:", StringComparison.Ordinal)
                        && languageCorrectionAttempts < 2)
                    {
                        languageCorrectionAttempts++;
                        _history.Add(new JsonObject { ["role"] = "assistant", ["content"] = "[Предыдущий ответ был на неподдерживаемом языке.]" });
                        _history.Add(new JsonObject { ["role"] = "user", ["content"] =
                            "Ответь кратко по-русски о текущем состоянии или результате действия." });
                        AiLog.Info(AiLogCategory.Ollama, $"rejected_cjk_final model={model} retry={languageCorrectionAttempts}/2");
                        continue;
                    }
                    if ((calls == null || calls.Count == 0)
                        && visible.StartsWith("Ответ скрыт:", StringComparison.Ordinal))
                    {
                        DiagLog.Write($"[agent-language] cjk_retry_exhausted model={model}");
                        say("Модель дважды ответила не на русском языке. Игровые действия не повторялись; попробуй сформулировать запрос ещё раз.");
                        return;
                    }
                    assistantContent = visible;
                }
                var entry = new JsonObject { ["role"] = "assistant", ["content"] = assistantContent };
                if (calls?.Count > 0) entry["tool_calls"] = calls.DeepClone();
                _history.Add(entry);
                bool spokeViaTool = calls?.Any(call => call?["function"]?["name"]?.GetValue<string>() is "say" or "ask") == true;
                if (!spokeViaTool && message["content"] is JsonValue content && content.TryGetValue<string>(out string spoken)
                    && !string.IsNullOrWhiteSpace(VisibleText(spoken))) say(VisibleText(spoken));
                if (calls == null || calls.Count == 0) return;
                var mapImages = new JsonArray();
                foreach (var call in calls)
                {
                    token.ThrowIfCancellationRequested();
                    string id = call?["id"]?.GetValue<string>()
                        ?? throw new InvalidOperationException("Вызову инструмента не хватает id.");
                    string result;
                    string name = null;
                    try
                    {
                        name = call["function"]?["name"]?.GetValue<string>();
                        var schema = tools.FirstOrDefault(tool => tool?["function"]?["name"]?.GetValue<string>() == name);
                        if (schema == null) throw new InvalidOperationException($"Неизвестный инструмент:  {name}");
                        var args = JsonNode.Parse(call["function"]?["arguments"]?.GetValue<string>() ?? "{}") as JsonObject
                            ?? throw new InvalidOperationException("Параметры инструмента должны быть объектом.");
                        foreach (var field in schema["function"]?["parameters"]?["required"]?.AsArray() ?? new JsonArray())
                            if (args[field.GetValue<string>()] == null)
                                throw new InvalidOperationException($"Отсутствует обязательный параметр:  {field.GetValue<string>()}");
                        result = AgentModelOutput.Format(name, await execute(name, args, token).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        result = AgentModelOutput.Format(name ?? "unknown", new JsonObject { ["error"] = ex.Message }.ToJsonString());
                    }
                    _history.Add(ToolResult(id, result));
                    if (name == "terrain_map")
                    {
                        try
                        {
                            if (AgentImages.Take(JsonNode.Parse(result)) is string image)
                                mapImages.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = image } });
                        }
                        catch (System.Text.Json.JsonException ex)
                        {
                            AiLog.Info(AiLogCategory.Ollama, $"Невалидный JSON в ответе terrain_map: {ex.Message}");
                        }
                    }
                }
                if (mapImages.Count > 0)
                {
                    mapImages.Insert(0, new JsonObject { ["type"] = "text", ["text"] = "Изображение карты относится к текущему результату terrain_map; преобразование координат в клетки указано в ответе инструмента." });
                    _history.Add(new JsonObject { ["role"] = "user", ["content"] = mapImages });
                }
            }
            throw new AgentBudgetExceededException();
        }
        finally
        {
            CompleteInterruptedCalls();
        }
    }

    public static string VisibleText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        text = System.Text.RegularExpressions.Regex.Replace(text, "<think(?:ing)?>.*?</think(?:ing)?>", "",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (string tag in new[] { "</think>", "</thinking>" })
        {
            int end = text.LastIndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (end >= 0) text = text[(end + tag.Length)..];
        }
        text = System.Text.RegularExpressions.Regex.Replace(text, @"<\|[^|]*\|>", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"```[\s\S]*?```", " ");

        bool hadUnsupportedCjk = System.Text.RegularExpressions.Regex.IsMatch(text, @"[\u3400-\u4DBF\u4E00-\u9FFF]");
        var cleaned = new List<string>();
        foreach (string raw in text.Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            // Удаляем всю строку с китайским фрагментом, чтобы не оставлять после него звёздочки и обрывки Markdown.
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"[\u3400-\u4DBF\u4E00-\u9FFF]")) continue;
            line = System.Text.RegularExpressions.Regex.Replace(line, @"^\s{0,3}#{1,6}\s*", "");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"^\s*>\s?", "");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"^\s*[-*+]\s+", "• ");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\*\*(.+?)\*\*|__(.+?)__", "$1$2");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"(?<!\*)\*([^*\r\n]+)\*(?!\*)", "$1");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"(?<!_)_([^_\r\n]+)_(?!_)", "$1");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"~~(.+?)~~", "$1");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"`([^`]+)`", "$1");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\s{2,}", " ").Trim();
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^[\s|:+\-=*_`~.·•—–]+$")) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"[*#]{4,}")
                || System.Text.RegularExpressions.Regex.IsMatch(line, @"^[\p{P}\p{S}\s]{6,}$")) continue;
            int meaningful = line.Count(char.IsLetterOrDigit);
            if (meaningful == 0) continue;
            // Не показываем остатки Markdown/декоративных разделителей вроде "- ***********".
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"[*#]{3,}")) continue;
            int symbols = line.Count(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c));
            if (line.Length >= 8 && symbols > meaningful) continue;
            if (meaningful < 3 && symbols > meaningful) continue;
            if (line.Length > 260) line = line[..260] + "…";
            cleaned.Add(line);
        }
        string result = string.Join("\n", cleaned).Trim();
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\n{3,}", "\n\n");
        if (result.Length == 0 && hadUnsupportedCjk)
            return "Ответ скрыт: модель вернула текст на китайском. Проверь системную инструкцию и настройки языка агента.";
        return result.Length > 900 ? result[..900] + "…" : result;
    }

    static JsonObject ToolResult(string id, string result) => new()
    {
        ["role"] = "tool", ["tool_call_id"] = id, ["content"] = result
    };

    void CompleteInterruptedCalls()
    {
        var answered = _history.Where(m => m["role"]?.GetValue<string>() == "tool")
            .Select(m => m["tool_call_id"]?.GetValue<string>()).ToHashSet();
        var missing = _history.Where(m => m["tool_calls"] is JsonArray)
            .SelectMany(m => m["tool_calls"].AsArray())
            .Select(call => call?["id"]?.GetValue<string>())
            .Where(id => id != null && !answered.Contains(id)).ToArray();
        foreach (string id in missing)
            _history.Add(ToolResult(id, "{\"status\":\"interrupted\"}"));
    }

    JsonArray Compact(string system)
    {
        var messages = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system });
        var names = new Dictionary<string, string>();
        var latest = new Dictionary<string, int>();
        int latestImage = -1;
        for (int i = 0; i < _history.Count; i++)
        {
            var message = _history[i];
            if (message["role"]?.ToString() == "user" && message["content"] is JsonArray) latestImage = i;
            if (message["tool_calls"] is JsonArray calls)
                foreach (var call in calls)
                    names[call["id"].GetValue<string>()] = call["function"]["name"].GetValue<string>();
            if (message["role"]?.GetValue<string>() == "tool" &&
                names.TryGetValue(message["tool_call_id"].GetValue<string>(), out string name) && Bulky.Contains(name))
                latest[name] = i;
        }
        for (int i = 0; i < _history.Count; i++)
        {
            var message = (JsonObject)_history[i].DeepClone();
            if (message["role"]?.ToString() == "user" && message["content"] is JsonArray && i != latestImage)
                message["content"] = "Старое изображение карты заменено новым снимком; координаты сохранены в соответствующей записи инструмента.";
            if (message["role"]?.GetValue<string>() == "tool" &&
                names.TryGetValue(message["tool_call_id"].GetValue<string>(), out string name) &&
                latest.TryGetValue(name, out int last) && i != last)
                message["content"] = "[Старый результат опущен; при необходимости запроси его заново.]";
            messages.Add(message);
        }
        return messages;
    }
}

public sealed class AgentBudgetExceededException : InvalidOperationException
{
    public AgentBudgetExceededException() : base("Достигнут лимит в 40 циклов принятия решений; цель ещё не подтверждена. Проверь текущий прогресс перед продолжением.") { }
}

internal static class AgentModelOutput
{
    static readonly Dictionary<string, JsonNode> reports = new();
    static readonly Queue<string> order = new();
    static readonly object gate = new();

    internal static string Format(string tool, string text)
    {
        try
        {
            JsonNode projected = Project(tool, JsonNode.Parse(text));
            SanitizeModelText(projected);
            return projected?.ToJsonString(AgentTools.ModelJson) ?? "null";
        }
        catch (System.Text.Json.JsonException)
        {
            return System.Text.RegularExpressions.Regex.Replace(text ?? string.Empty,
                @"[\u3400-\u9fff]+", "[фрагмент исходного текста на китайском опущен]");
        }
    }

    static void SanitizeModelText(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToArray())
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out string text))
                    obj[pair.Key] = System.Text.RegularExpressions.Regex.Replace(text,
                        @"[\u3400-\u9fff]+", "[фрагмент исходного текста на китайском опущен]");
                else SanitizeModelText(pair.Value);
            }
        }
        else if (node is JsonArray array)
            foreach (var child in array) SanitizeModelText(child);
    }

    internal static JsonNode Project(string tool, JsonNode result)
    {
        if (tool != "run_script" || result is not JsonObject report
            || report["trace"] is not JsonArray && report["task_plan"] is not JsonObject) return result;
        string id = Guid.NewGuid().ToString("N");
        lock (gate)
        {
            reports[id] = report.DeepClone(); order.Enqueue(id);
            if (order.Count > 64) reports.Remove(order.Dequeue());
        }
        var brief = (JsonObject)report.DeepClone();
        brief.Remove("trace");
        FoldPlanSources(brief["task_plan"]);
        if (report["tool_counts"] is JsonObject counts && counts["get_state"] == null
            && (counts["task_plan"] != null || counts["task_plan_patch"] != null))
            FoldPlanSources(brief["value"]);
        brief["report_id"] = id;
        return brief;
    }

    static void FoldPlanSources(JsonNode value)
    {
        if (value is JsonObject obj)
        {
            if (obj["mode"]?.ToString() is "dag" or "sequential" && obj["revision"] != null
                && obj["steps"] is JsonArray steps)
                foreach (var step in steps.OfType<JsonObject>())
                    foreach (string field in new[] { "script", "on_failure" })
                        if (step[field] != null)
                        {
                            step[field + "_present"] = !string.IsNullOrWhiteSpace(step[field].ToString());
                            step.Remove(field);
                        }
            foreach (var field in obj) FoldPlanSources(field.Value);
        }
        else if (value is JsonArray array)
            foreach (var child in array) FoldPlanSources(child);
    }

    internal static JsonNode Read(string id)
    {
        lock (gate) return reports.TryGetValue(id, out var result) ? result.DeepClone()
            : new JsonObject { ["error"] = "script_report_unavailable", ["id"] = id };
    }

    internal static void Clear() { lock (gate) { reports.Clear(); order.Clear(); } }
}

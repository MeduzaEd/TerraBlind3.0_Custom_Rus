using System;
using System.Collections.Concurrent;

namespace TerraBlind
{
    public enum AiLogCategory
    {
        World,
        Decision,
        Task,
        Follow,
        Combat,
        Network,
        Permission,
        Ollama,
        Script,
        FairPlay
    }

    /// <summary>
    /// Структурированный журнал подсистем автономного ИИ с ограничением частоты одинаковых сообщений.
    /// </summary>
    public static class AiLog
    {
        private static readonly ConcurrentDictionary<string, long> LastLogTickMs = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, int> SuppressedCounts = new(StringComparer.Ordinal);

        public static string Prefix(AiLogCategory category) => category switch
        {
            AiLogCategory.World => "[AI:WORLD]",
            AiLogCategory.Decision => "[AI:DECISION]",
            AiLogCategory.Task => "[AI:TASK]",
            AiLogCategory.Follow => "[AI:FOLLOW]",
            AiLogCategory.Combat => "[AI:COMBAT]",
            AiLogCategory.Network => "[AI:NETWORK]",
            AiLogCategory.Permission => "[AI:PERMISSION]",
            AiLogCategory.Ollama => "[AI:OLLAMA]",
            AiLogCategory.Script => "[AI:SCRIPT]",
            AiLogCategory.FairPlay => "[AI:FAIRPLAY]",
            _ => "[AI:GENERAL]"
        };

        public static void Info(AiLogCategory category, string message)
        {
            DiagLog.Write($"{Prefix(category)} {message}");
        }

        public static void InfoThrottled(AiLogCategory category, string key, string message, int minIntervalMs = 2500)
        {
            if (minIntervalMs <= 0)
            {
                Info(category, message);
                return;
            }

            string fullKey = $"{category}:{key}";
            long now = Environment.TickCount64;

            if (LastLogTickMs.TryGetValue(fullKey, out long last) && now - last < minIntervalMs)
            {
                SuppressedCounts.AddOrUpdate(fullKey, 1, (_, count) => count + 1);
                return;
            }

            LastLogTickMs[fullKey] = now;
            int suppressed = SuppressedCounts.TryRemove(fullKey, out int s) ? s : 0;
            if (suppressed > 0)
                DiagLog.Write($"{Prefix(category)} {message} (подавлено повторов: {suppressed})");
            else
                DiagLog.Write($"{Prefix(category)} {message}");
        }

        public static void ResetRateLimits()
        {
            LastLogTickMs.Clear();
            SuppressedCounts.Clear();
        }
    }
}

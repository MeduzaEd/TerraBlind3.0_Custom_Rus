using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace TerraBlind
{
    public enum CompanionTaskType
    {
        FollowPlayer,
        GatherWood,
        GatherStone,
        GatherOre,
        GatherResources,
        Build,
        Explore,
        AssistPlayer,
        DefendPlayer,
        ReturnToPlayer,
        Stay,
        Stop,
        CustomTask
    }

    public enum CompanionTaskState
    {
        Queued,
        Running,
        Paused,
        Completed,
        Failed,
        Cancelled
    }

    public sealed class CompanionTask
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public CompanionTaskType Type { get; init; }
        public string RawCommand { get; init; } = "";
        public string TargetName { get; set; } = "";
        public int TargetAmount { get; set; }
        public int CurrentAmount { get; set; }
        public int Priority { get; init; }
        public string IssuedBy { get; init; } = "local";
        public CompanionTaskState State { get; set; } = CompanionTaskState.Queued;
        public string StatusNote { get; set; } = "";
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public int RecoveryAttempts { get; set; }

        public string Summary()
        {
            string qty = TargetAmount > 0 ? $" {CurrentAmount}/{TargetAmount}" : "";
            string target = string.IsNullOrWhiteSpace(TargetName) ? "" : $" ({TargetName})";
            return $"#{Id} [{Type}{target}{qty}] p={Priority} {State} от {IssuedBy}"
                + (string.IsNullOrWhiteSpace(StatusNote) ? "" : $" — {StatusNote}");
        }

        public JsonObject ToJson() => new()
        {
            ["id"] = Id,
            ["type"] = Type.ToString(),
            ["command"] = RawCommand,
            ["target"] = TargetName,
            ["target_amount"] = TargetAmount,
            ["current_amount"] = CurrentAmount,
            ["priority"] = Priority,
            ["issued_by"] = IssuedBy,
            ["state"] = State.ToString(),
            ["note"] = StatusNote,
            ["recovery_attempts"] = RecoveryAttempts
        };
    }

    /// <summary>
    /// Менеджер задач автономного ИИ-напарника: очередь, приоритеты, пауза/возобновление/отмена и история.
    /// </summary>
    public static class CompanionTasks
    {
        private const int MaxHistory = 30;
        private static readonly object Sync = new();
        private static readonly List<CompanionTask> Queue = new();
        private static readonly List<CompanionTask> History = new();
        private static CompanionTask? _current;

        public static CompanionTask? Current
        {
            get { lock (Sync) return _current; }
        }

        public static int DefaultPriority(CompanionTaskType type) => type switch
        {
            CompanionTaskType.Stop => 100,
            CompanionTaskType.DefendPlayer => 90,
            CompanionTaskType.AssistPlayer => 80,
            CompanionTaskType.ReturnToPlayer => 75,
            CompanionTaskType.Stay => 70,
            CompanionTaskType.FollowPlayer => 50,
            CompanionTaskType.GatherWood or CompanionTaskType.GatherStone or CompanionTaskType.GatherOre or CompanionTaskType.GatherResources => 40,
            CompanionTaskType.Build => 35,
            CompanionTaskType.Explore => 30,
            _ => 25
        };

        public static CompanionTask Enqueue(CompanionTaskType type, string rawCommand, string targetName = "", int amount = 0, string issuedBy = "local", int? priority = null)
        {
            bool queueEnabled = Config.I?.TaskQueueEnabled != false;
            int resolvedPriority = priority ?? DefaultPriority(type);

            var task = new CompanionTask
            {
                Type = type,
                RawCommand = rawCommand ?? "",
                TargetName = targetName ?? "",
                TargetAmount = Math.Max(0, amount),
                Priority = resolvedPriority,
                IssuedBy = string.IsNullOrWhiteSpace(issuedBy) ? "local" : issuedBy,
                State = CompanionTaskState.Queued
            };

            lock (Sync)
            {
                if (!queueEnabled && _current != null && _current.State == CompanionTaskState.Running)
                {
                    FinishLocked(_current, CompanionTaskState.Cancelled, "Заменена новой задачей (очередь выключена)");
                }
                else if (type == CompanionTaskType.Stop)
                {
                    CancelAllLocked($"Команда stop от {task.IssuedBy}");
                    ArchiveLocked(task, CompanionTaskState.Completed, "Все задачи остановлены");
                    return task;
                }
                else if (_current != null && _current.State == CompanionTaskState.Running && resolvedPriority > _current.Priority)
                {
                    _current.State = CompanionTaskState.Paused;
                    _current.StatusNote = $"Приостановлена более приоритетной задачей {type}";
                    Queue.Add(_current);
                    AiLog.Info(AiLogCategory.Task, $"Пауза задачи #{_current.Id} ({_current.Type}) ради {type}");
                    _current = null;
                }

                Queue.Add(task);
                Queue.Sort((a, b) =>
                {
                    int cmp = b.Priority.CompareTo(a.Priority);
                    return cmp != 0 ? cmp : a.CreatedUtc.CompareTo(b.CreatedUtc);
                });

                AiLog.Info(AiLogCategory.Task, $"В очередь добавлена задача {task.Summary()}");
            }

            CompanionDecisionLoop.SignalUrgentEvent($"new_task:{type}");
            return task;
        }

        public static CompanionTask? ActivateNext()
        {
            lock (Sync)
            {
                if (_current != null && _current.State == CompanionTaskState.Running)
                    return _current;

                var next = Queue.FirstOrDefault(t => t.State is CompanionTaskState.Queued or CompanionTaskState.Paused);
                if (next == null)
                    return null;

                Queue.Remove(next);
                next.State = CompanionTaskState.Running;
                next.StartedUtc ??= DateTime.UtcNow;
                _current = next;
                AiLog.Info(AiLogCategory.Task, $"Запущена задача {next.Summary()}");
                return next;
            }
        }

        public static bool PauseCurrent(string reason = "Пауза по команде")
        {
            lock (Sync)
            {
                if (_current == null || _current.State != CompanionTaskState.Running)
                    return false;
                _current.State = CompanionTaskState.Paused;
                _current.StatusNote = reason;
                Queue.Add(_current);
                Queue.Sort((a, b) => b.Priority.CompareTo(a.Priority));
                AiLog.Info(AiLogCategory.Task, $"Задача #{_current.Id} приостановлена: {reason}");
                _current = null;
                return true;
            }
        }

        public static bool ResumeNext(out CompanionTask? resumed)
        {
            lock (Sync)
            {
                resumed = null;
                if (_current != null && _current.State == CompanionTaskState.Running)
                {
                    resumed = _current;
                    return false;
                }

                var paused = Queue.FirstOrDefault(t => t.State == CompanionTaskState.Paused)
                             ?? Queue.FirstOrDefault(t => t.State == CompanionTaskState.Queued);
                if (paused == null)
                    return false;

                Queue.Remove(paused);
                paused.State = CompanionTaskState.Running;
                paused.StartedUtc ??= DateTime.UtcNow;
                paused.StatusNote = "Возобновлена";
                _current = paused;
                resumed = paused;
                AiLog.Info(AiLogCategory.Task, $"Возобновлена задача {paused.Summary()}");
                return true;
            }
        }

        public static void CompleteCurrent(string note = "Выполнено")
        {
            lock (Sync)
            {
                if (_current == null) return;
                FinishLocked(_current, CompanionTaskState.Completed, note);
            }
        }

        public static void FailCurrent(string reason)
        {
            lock (Sync)
            {
                if (_current == null) return;
                if (Config.I?.TaskRecoveryEnabled == true && _current.RecoveryAttempts < 2)
                {
                    _current.RecoveryAttempts++;
                    _current.State = CompanionTaskState.Queued;
                    _current.StatusNote = $"Повторная попытка {_current.RecoveryAttempts}/2: {reason}";
                    Queue.Add(_current);
                    AiLog.Info(AiLogCategory.Task, $"Восстановление задачи #{_current.Id}: {_current.StatusNote}");
                    _current = null;
                    return;
                }
                FinishLocked(_current, CompanionTaskState.Failed, reason);
            }
        }

        public static void CancelAll(string reason = "Отменено")
        {
            lock (Sync)
            {
                CancelAllLocked(reason);
            }
        }

        public static void UpdateCurrentProgress(int amount, string note = "")
        {
            lock (Sync)
            {
                if (_current == null) return;
                _current.CurrentAmount = Math.Max(0, amount);
                if (!string.IsNullOrWhiteSpace(note))
                    _current.StatusNote = note;
            }
        }

        public static CompanionTask? ParseResourceTask(string resourceArg, int amount, string issuedBy)
        {
            string res = (resourceArg ?? "").Trim().ToLowerInvariant();
            CompanionTaskType type = res switch
            {
                "wood" or "дерево" or "древесина" => CompanionTaskType.GatherWood,
                "stone" or "камень" => CompanionTaskType.GatherStone,
                "ore" or "руда" or "iron" or "железо" or "copper" or "медь" or "lead" or "свинец" or "gold" or "золото" or "silver" or "серебро" => CompanionTaskType.GatherOre,
                "explore" or "исследовать" => CompanionTaskType.Explore,
                "build" or "строить" => CompanionTaskType.Build,
                _ => CompanionTaskType.GatherResources
            };
            string cmd = type switch
            {
                CompanionTaskType.GatherWood => $"Добудь {amount} дерева честным способом: найди топор в инвентаре, подойди к дереву, сруби, подбери дроп и проверь инвентарь.",
                CompanionTaskType.GatherStone => $"Добудь {amount} камня честным способом: проверь кирку, подойди к камню, выкопай, подбери дроп и проверь инвентарь.",
                CompanionTaskType.GatherOre => $"Добудь {amount} руды ({resourceArg}) честным способом: проверь кирку, найди жилу, добудь и проверь инвентарь.",
                CompanionTaskType.Explore => "Осторожно исследуй ближайшую территорию, избегая смертельных опасностей и отмечая интересные места.",
                CompanionTaskType.Build => $"Выполни строительную задачу: {resourceArg}",
                _ => $"Добудь ресурс {resourceArg} в количестве {(amount > 0 ? amount : 1)} честным способом и проверь инвентарь."
            };
            return Enqueue(type, cmd, resourceArg, amount, issuedBy);
        }

        public static string FormatSummary()
        {
            lock (Sync)
            {
                var lines = new List<string>();
                if (_current != null)
                    lines.Add("Текущая: " + _current.Summary());
                else
                    lines.Add("Текущая: нет");

                if (Queue.Count > 0)
                    lines.Add("Очередь: " + string.Join(" | ", Queue.Take(5).Select(t => t.Summary())));
                else
                    lines.Add("Очередь: пусто");

                if (History.Count > 0)
                    lines.Add("История: " + string.Join(" | ", History.TakeLast(3).Select(t => t.Summary())));

                return string.Join(" || ", lines);
            }
        }

        public static JsonObject SnapshotJson()
        {
            lock (Sync)
            {
                return new JsonObject
                {
                    ["current"] = _current?.ToJson(),
                    ["queue"] = new JsonArray(Queue.Select(t => (JsonNode)t.ToJson()).ToArray()),
                    ["history"] = new JsonArray(History.TakeLast(5).Select(t => (JsonNode)t.ToJson()).ToArray())
                };
            }
        }

        private static void CancelAllLocked(string reason)
        {
            if (_current != null)
                FinishLocked(_current, CompanionTaskState.Cancelled, reason);
            foreach (var queued in Queue.ToList())
                ArchiveLocked(queued, CompanionTaskState.Cancelled, reason);
            Queue.Clear();
        }

        private static void FinishLocked(CompanionTask task, CompanionTaskState state, string note)
        {
            ArchiveLocked(task, state, note);
            if (ReferenceEquals(_current, task))
                _current = null;
        }

        private static void ArchiveLocked(CompanionTask task, CompanionTaskState state, string note)
        {
            task.State = state;
            task.StatusNote = note;
            task.FinishedUtc = DateTime.UtcNow;
            History.Add(task);
            if (History.Count > MaxHistory)
                History.RemoveAt(0);
            AiLog.Info(AiLogCategory.Task, $"Завершена задача {task.Summary()}");
        }
    }
}

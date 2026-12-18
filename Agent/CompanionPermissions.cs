using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;

namespace TerraBlind
{
    public enum CompanionRole
    {
        Denied = 0,
        Trusted = 1,
        Owner = 2
    }

    [Flags]
    public enum CompanionPermissionFlag
    {
        None = 0,
        FollowPlayer = 1 << 0,
        GatherResources = 1 << 1,
        Build = 1 << 2,
        CombatAssist = 1 << 3,
        CancelTasks = 1 << 4,
        AssignTasks = 1 << 5,
        Explore = 1 << 6,
        ChangeTargetPlayer = 1 << 7,
        DefaultTrusted = FollowPlayer | GatherResources | CombatAssist | AssignTasks | Explore,
        All = FollowPlayer | GatherResources | Build | CombatAssist | CancelTasks | AssignTasks | Explore | ChangeTargetPlayer
    }

    public sealed class PlayerPermissionEntry
    {
        public string PlayerKey { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public CompanionRole Role { get; set; } = CompanionRole.Denied;
        public CompanionPermissionFlag Flags { get; set; } = CompanionPermissionFlag.None;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class BotPermissionProfile
    {
        public string BotKey { get; set; } = "";
        public string OwnerKey { get; set; } = "";
        public string OwnerName { get; set; } = "";
        public List<PlayerPermissionEntry> Entries { get; set; } = new();
    }

    /// <summary>
    /// Серверно-авторитетная система прав доступа для управления ИИ-напарниками в мультиплеере.
    /// Хранит права по стабильному ключу игрока (имя + профиль) и сохраняет их между перезапусками.
    /// </summary>
    public static class CompanionPermissions
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<string, BotPermissionProfile> Profiles = new(StringComparer.OrdinalIgnoreCase);
        private static string _storePath = "";
        private static bool _loaded;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string NormalizePlayerName(string name)
            => string.IsNullOrWhiteSpace(name) ? "" : name.Trim();

        public static string MakePlayerKey(Player player)
        {
            if (player == null) return "";
            string name = NormalizePlayerName(player.name);
            if (string.IsNullOrEmpty(name)) return $"slot:{player.whoAmI}";
            // В Terraria на dedicated server без Steam стабильный идентификатор — нормализованное имя персонажа.
            return $"name:{name.ToLowerInvariant()}";
        }

        public static string MakePlayerKey(string playerName)
        {
            string name = NormalizePlayerName(playerName);
            return string.IsNullOrEmpty(name) ? "" : $"name:{name.ToLowerInvariant()}";
        }

        public static string MakeBotKey(int botSlot)
        {
            if (botSlot >= 0 && botSlot < Main.maxPlayers && Main.player[botSlot] != null && !string.IsNullOrWhiteSpace(Main.player[botSlot].name))
                return MakePlayerKey(Main.player[botSlot]);
            return $"bot_slot:{botSlot}";
        }

        public static void EnsureLoaded()
        {
            lock (Sync)
            {
                if (_loaded) return;
                _loaded = true;
                try
                {
                    string dir = string.IsNullOrWhiteSpace(Main.SavePath) ? "" : Main.SavePath;
                    if (string.IsNullOrEmpty(dir)) return;
                    _storePath = Path.Combine(dir, "TerraBlindPermissions.json");
                    if (!File.Exists(_storePath)) return;

                    string json = File.ReadAllText(_storePath);
                    var list = JsonSerializer.Deserialize<List<BotPermissionProfile>>(json, JsonOptions);
                    Profiles.Clear();
                    if (list != null)
                    {
                        foreach (var profile in list)
                        {
                            if (!string.IsNullOrWhiteSpace(profile.BotKey))
                                Profiles[profile.BotKey] = profile;
                        }
                    }
                    AiLog.Info(AiLogCategory.Permission, $"Загружено профилей прав: {Profiles.Count} ({_storePath})");
                }
                catch (Exception ex)
                {
                    AiLog.Info(AiLogCategory.Permission, $"Ошибка загрузки прав доступа: {ex.Message}");
                }
            }
        }

        public static void Save()
        {
            lock (Sync)
            {
                try
                {
                    if (string.IsNullOrEmpty(_storePath))
                    {
                        string dir = string.IsNullOrWhiteSpace(Main.SavePath) ? "" : Main.SavePath;
                        if (string.IsNullOrEmpty(dir)) return;
                        _storePath = Path.Combine(dir, "TerraBlindPermissions.json");
                    }

                    string? parent = Path.GetDirectoryName(_storePath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    string tmp = _storePath + ".tmp";
                    string json = JsonSerializer.Serialize(Profiles.Values.ToList(), JsonOptions);
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, _storePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    AiLog.Info(AiLogCategory.Permission, $"Ошибка сохранения прав доступа: {ex.Message}");
                }
            }
        }

        public static void ResetForWorldUnload()
        {
            lock (Sync)
            {
                Save();
                _loaded = false;
                Profiles.Clear();
            }
        }

        private static BotPermissionProfile GetOrCreateProfile(string botKey)
        {
            if (!Profiles.TryGetValue(botKey, out var profile))
            {
                profile = new BotPermissionProfile { BotKey = botKey };
                Profiles[botKey] = profile;
            }
            return profile;
        }

        public static void SetOwner(int botSlot, int ownerSlot)
        {
            EnsureLoaded();
            string botKey = MakeBotKey(botSlot);
            lock (Sync)
            {
                var profile = GetOrCreateProfile(botKey);
                if (ownerSlot >= 0 && ownerSlot < Main.maxPlayers && Main.player[ownerSlot] != null)
                {
                    string ownerKey = MakePlayerKey(Main.player[ownerSlot]);
                    string ownerName = NormalizePlayerName(Main.player[ownerSlot].name);
                    profile.OwnerKey = ownerKey;
                    profile.OwnerName = ownerName;
                    var entry = profile.Entries.FirstOrDefault(e => string.Equals(e.PlayerKey, ownerKey, StringComparison.OrdinalIgnoreCase));
                    if (entry == null)
                    {
                        profile.Entries.Add(new PlayerPermissionEntry
                        {
                            PlayerKey = ownerKey,
                            PlayerName = ownerName,
                            Role = CompanionRole.Owner,
                            Flags = CompanionPermissionFlag.All,
                            UpdatedUtc = DateTime.UtcNow
                        });
                    }
                    else
                    {
                        entry.PlayerName = ownerName;
                        entry.Role = CompanionRole.Owner;
                        entry.Flags = CompanionPermissionFlag.All;
                        entry.UpdatedUtc = DateTime.UtcNow;
                    }
                    Save();
                    AiLog.Info(AiLogCategory.Permission, $"Назначен владелец бота {botSlot}: {ownerName} ({ownerKey})");
                }
            }
        }

        public static void ClearOwner(int botSlot)
        {
            EnsureLoaded();
            string botKey = MakeBotKey(botSlot);
            lock (Sync)
            {
                if (Profiles.TryGetValue(botKey, out var profile))
                {
                    profile.OwnerKey = "";
                    profile.OwnerName = "";
                    Save();
                    AiLog.Info(AiLogCategory.Permission, $"Владелец бота {botSlot} сброшен");
                }
            }
        }

        public static CompanionRole GetRole(int botSlot, int playerSlot, int activeOwnerSlot)
        {
            if (Main.netMode == NetmodeID.SinglePlayer)
                return CompanionRole.Owner;
            if (playerSlot < 0 || playerSlot >= Main.maxPlayers || !Main.player[playerSlot].active)
                return CompanionRole.Denied;
            if (playerSlot == activeOwnerSlot)
                return CompanionRole.Owner;

            EnsureLoaded();
            string botKey = MakeBotKey(botSlot);
            string playerKey = MakePlayerKey(Main.player[playerSlot]);
            lock (Sync)
            {
                if (!Profiles.TryGetValue(botKey, out var profile))
                    return CompanionRole.Denied;
                if (!string.IsNullOrEmpty(profile.OwnerKey) && string.Equals(profile.OwnerKey, playerKey, StringComparison.OrdinalIgnoreCase))
                    return CompanionRole.Owner;
                var entry = profile.Entries.FirstOrDefault(e => string.Equals(e.PlayerKey, playerKey, StringComparison.OrdinalIgnoreCase));
                return entry?.Role ?? CompanionRole.Denied;
            }
        }

        public static bool HasPermission(int botSlot, int playerSlot, int activeOwnerSlot, CompanionPermissionFlag required, out string denyReason)
        {
            denyReason = "";
            if (Main.netMode == NetmodeID.SinglePlayer)
                return true;

            if (playerSlot < 0 || playerSlot >= Main.maxPlayers || !Main.player[playerSlot].active)
            {
                denyReason = "Игрок не в сети.";
                return false;
            }

            if (playerSlot == activeOwnerSlot)
                return true;

            EnsureLoaded();
            string botKey = MakeBotKey(botSlot);
            string playerKey = MakePlayerKey(Main.player[playerSlot]);
            string playerName = NormalizePlayerName(Main.player[playerSlot].name);

            lock (Sync)
            {
                if (Profiles.TryGetValue(botKey, out var profile))
                {
                    if (!string.IsNullOrEmpty(profile.OwnerKey) && string.Equals(profile.OwnerKey, playerKey, StringComparison.OrdinalIgnoreCase))
                        return true;

                    var entry = profile.Entries.FirstOrDefault(e => string.Equals(e.PlayerKey, playerKey, StringComparison.OrdinalIgnoreCase));
                    if (entry != null)
                    {
                        if (entry.Role == CompanionRole.Denied)
                        {
                            denyReason = $"Игроку {playerName} запрещено управлять этим ИИ.";
                            AiLog.Info(AiLogCategory.Permission, $"Отказ DENIED: player={playerName} bot={botSlot} perm={required}");
                            return false;
                        }
                        if (entry.Role == CompanionRole.Owner)
                            return true;
                        if (entry.Role == CompanionRole.Trusted && (entry.Flags & required) == required)
                            return true;

                        denyReason = $"У игрока {playerName} нет права {required} для этого ИИ.";
                        AiLog.Info(AiLogCategory.Permission, $"Отказ TRUSTED_MISSING_FLAG: player={playerName} bot={botSlot} perm={required}");
                        return false;
                    }
                }
            }

            if (Config.I?.AllowOtherPlayersControl == true && required != CompanionPermissionFlag.CancelTasks && required != CompanionPermissionFlag.ChangeTargetPlayer)
                return true;

            denyReason = $"У тебя нет прав на управление этим ИИ (роль: DENIED). Попроси владельца выполнить /ai {botSlot} allow {playerName}.";
            AiLog.Info(AiLogCategory.Permission, $"Отказ DEFAULT_DENY: player={playerName} bot={botSlot} perm={required}");
            return false;
        }

        public static bool SetPlayerRole(int botSlot, string targetPlayerName, CompanionRole role, CompanionPermissionFlag? customFlags, out string message)
        {
            EnsureLoaded();
            string cleanName = NormalizePlayerName(targetPlayerName);
            if (string.IsNullOrEmpty(cleanName))
            {
                message = "Не указано имя игрока.";
                return false;
            }

            string botKey = MakeBotKey(botSlot);
            string playerKey = MakePlayerKey(cleanName);
            CompanionPermissionFlag flags = customFlags ?? role switch
            {
                CompanionRole.Owner => CompanionPermissionFlag.All,
                CompanionRole.Trusted => CompanionPermissionFlag.DefaultTrusted,
                _ => CompanionPermissionFlag.None
            };

            lock (Sync)
            {
                var profile = GetOrCreateProfile(botKey);
                var entry = profile.Entries.FirstOrDefault(e => string.Equals(e.PlayerKey, playerKey, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    entry = new PlayerPermissionEntry
                    {
                        PlayerKey = playerKey,
                        PlayerName = cleanName,
                        Role = role,
                        Flags = flags,
                        UpdatedUtc = DateTime.UtcNow
                    };
                    profile.Entries.Add(entry);
                }
                else
                {
                    entry.PlayerName = cleanName;
                    entry.Role = role;
                    entry.Flags = flags;
                    entry.UpdatedUtc = DateTime.UtcNow;
                }
                Save();
            }

            string roleLabel = role switch
            {
                CompanionRole.Owner => "OWNER",
                CompanionRole.Trusted => "TRUSTED",
                _ => "DENIED"
            };
            AiLog.Info(AiLogCategory.Permission, $"Обновлены права bot={botSlot} player={cleanName} role={roleLabel} flags={flags}");
            message = $"Права игрока {cleanName} для ИИ[{botSlot}]: {roleLabel} ({flags}).";
            return true;
        }

        public static string FormatPermissions(int botSlot, int activeOwnerSlot)
        {
            EnsureLoaded();
            string botKey = MakeBotKey(botSlot);
            string allowOther = (Config.I?.AllowOtherPlayersControl == true) ? "вкл" : "выкл";
            lock (Sync)
            {
                if (!Profiles.TryGetValue(botKey, out var profile) || profile.Entries.Count == 0)
                {
                    string ownerInfo = activeOwnerSlot >= 0 && activeOwnerSlot < Main.maxPlayers && Main.player[activeOwnerSlot].active
                        ? Main.player[activeOwnerSlot].name
                        : "не назначен";
                    return $"Права ИИ[{botSlot}]: владелец={ownerInfo}; AllowOtherPlayersControl={allowOther}; дополнительных записей нет.";
                }

                var parts = profile.Entries
                    .OrderByDescending(e => e.Role)
                    .ThenBy(e => e.PlayerName)
                    .Select(e => $"{e.PlayerName}: {e.Role.ToString().ToUpperInvariant()} [{e.Flags}]");
                return $"Права ИИ[{botSlot}] (AllowOtherPlayersControl={allowOther}): " + string.Join("; ", parts);
            }
        }

        public static CompanionPermissionFlag RequiredFlagForCommand(string subCommand) => subCommand.ToLowerInvariant() switch
        {
            "follow" => CompanionPermissionFlag.FollowPlayer,
            "assist" => CompanionPermissionFlag.CombatAssist,
            "defend" => CompanionPermissionFlag.CombatAssist,
            "stay" => CompanionPermissionFlag.CancelTasks,
            "stop" => CompanionPermissionFlag.CancelTasks,
            "pause" => CompanionPermissionFlag.CancelTasks,
            "resume" => CompanionPermissionFlag.AssignTasks,
            "goto" => CompanionPermissionFlag.Explore,
            "explore" => CompanionPermissionFlag.Explore,
            "build" => CompanionPermissionFlag.Build,
            "task" => CompanionPermissionFlag.AssignTasks,
            "fight" => CompanionPermissionFlag.CombatAssist,
            "allow" or "deny" or "permissions" or "unbind" or "rules" or "start" => CompanionPermissionFlag.ChangeTargetPlayer,
            _ => CompanionPermissionFlag.AssignTasks
        };
    }
}

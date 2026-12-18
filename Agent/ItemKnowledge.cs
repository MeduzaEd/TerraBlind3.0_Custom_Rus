using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.ModLoader;
using Terraria.ID;

namespace TerraBlind;

/// <summary>
/// Local persistent item knowledge. Live Terraria values are factual; model-authored notes and weights
/// are explicitly marked as learned estimates and never replace the game's actual item properties.
/// </summary>
public sealed class ItemKnowledge : ModSystem
{
    static readonly Dictionary<string, JsonObject> records = new(StringComparer.OrdinalIgnoreCase);
    static readonly object gate = new();
    static bool dirty;
    static DateTime nextFlushUtc = DateTime.MinValue;
    static string FilePath => Path.Combine(Main.SavePath, "ModConfigs", "TerraBlind_ItemKnowledge.json");

    public override void PostSetupContent()
    {
        LoadStore();
    }

    public override void OnWorldUnload()
    {
        SaveStore(force: true);
    }

    // Inventory observation can happen during repeated forecast snapshots. Batch writes so
    // learning does not turn every snapshot into a synchronous disk operation.
    public override void PostUpdateEverything()
    {
        lock (gate)
        {
            if (!dirty || DateTime.UtcNow < nextFlushUtc) return;
            nextFlushUtc = DateTime.UtcNow.AddSeconds(5);
        }
        SaveStore();
    }

    public override void Unload()
    {
        SaveStore(force: true);
        lock (gate)
        {
            records.Clear();
            dirty = false;
            nextFlushUtc = DateTime.MinValue;
        }
    }

    static string Key(string mod, string name) => (mod ?? "Terraria") + ":" + (name ?? "");

    static void LoadStore()
    {
        lock (gate)
        {
            records.Clear();
            dirty = false;
            nextFlushUtc = DateTime.MinValue;
            try
            {
                if (!File.Exists(FilePath)) return;
                var root = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
                if (root?["items"] is not JsonObject items) return;
                foreach (var pair in items)
                    if (pair.Value is JsonObject value) records[pair.Key] = (JsonObject)value.DeepClone();
            }
            catch (Exception ex)
            {
                DiagLog.Write("[знания предметов] Не удалось загрузить локальную базу: " + ex.Message);
            }
        }
    }

    static void SaveStore(bool force = false)
    {
        lock (gate)
        {
            if (!force && !dirty) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                var root = new JsonObject
                {
                    ["schema"] = 1,
                    ["updated_utc"] = DateTime.UtcNow.ToString("O"),
                    ["items"] = new JsonObject(records.Select(pair =>
                        KeyValuePair.Create<string, JsonNode>(pair.Key, pair.Value.DeepClone())).ToArray())
                };
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
                else File.Move(temp, FilePath);
                dirty = false;
            }
            catch (Exception ex)
            {
                DiagLog.Write("[знания предметов] Не удалось сохранить локальную базу: " + ex.Message);
            }
        }
    }

    static string Category(Item item)
    {
        if (item.damage > 0)
        {
            // tModLoader 1.4 uses DamageClass instead of the removed Item.melee/ranged/etc. flags.
            if (item.CountsAsClass(DamageClass.Melee)) return "melee";
            if (item.CountsAsClass(DamageClass.Ranged)) return "ranged";
            if (item.CountsAsClass(DamageClass.Magic)) return "magic";
            if (item.CountsAsClass(DamageClass.Summon)) return "summon";
            return "damage";
        }
        if (item.accessory) return "accessory";
        if (item.headSlot >= 0 || item.bodySlot >= 0 || item.legSlot >= 0 || item.defense > 0) return "armor";
        if (item.pick > 0 || item.axe > 0 || item.hammer > 0) return "tool";
        if (item.healLife > 0 || item.healMana > 0) return "consumable";
        if (item.createTile >= 0 || item.createWall >= 0) return "placeable";
        if (item.material) return "material";
        return item.consumable ? "consumable" : "misc";
    }

    static string TooltipText(Item item)
    {
        try
        {
            var tooltip = item.ToolTip ?? Terraria.Lang.GetTooltip(item.type);
            if (tooltip == null || tooltip.Lines <= 0) return "";
            var lines = new List<string>();
            for (int i = 0; i < tooltip.Lines; i++)
            {
                string line = tooltip.GetLine(i);
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);
            }
            return string.Join(" | ", lines);
        }
        catch { return ""; }
    }

    static JsonObject Facts(Item item)
    {
        string mod = item.ModItem?.Mod?.Name ?? "Terraria";
        string internalName = item.ModItem?.Name ?? item.Name;
        return new JsonObject
        {
            ["mod"] = mod,
            ["internal_name"] = internalName,
            ["display_name"] = item.Name,
            ["type_id_runtime"] = item.type,
            ["category"] = Category(item),
            ["damage"] = item.damage,
            ["damage_class"] = item.DamageType?.ToString() ?? "unknown",
            ["crit"] = item.crit,
            ["mana_cost"] = item.mana,
            ["armor_penetration"] = item.ArmorPenetration,
            ["defense"] = item.defense,
            ["knockback"] = item.knockBack,
            ["use_time"] = item.useTime,
            ["use_animation"] = item.useAnimation,
            ["use_style"] = item.useStyle,
            ["auto_reuse"] = item.autoReuse,
            ["no_melee_hitbox"] = item.noMelee,
            ["no_use_graphic"] = item.noUseGraphic,
            ["width"] = item.width,
            ["height"] = item.height,
            ["shoot_type"] = item.shoot,
            ["shoot_speed"] = item.shootSpeed,
            ["ammo_type"] = item.useAmmo,
            ["pick_power"] = item.pick,
            ["axe_power"] = item.axe,
            ["hammer_power"] = item.hammer,
            ["rarity_id"] = item.rare,
            ["value_copper"] = item.value,
            ["accessory"] = item.accessory,
            ["material"] = item.material,
            ["consumable"] = item.consumable,
            ["heal_life"] = item.healLife,
            ["heal_mana"] = item.healMana,
            ["create_tile"] = item.createTile,
            ["create_wall"] = item.createWall,
            ["buff_type"] = item.buffType,
            ["mount_type"] = item.mountType,
            ["tooltip"] = TooltipText(item),
            ["facts_source"] = "live_tmodloader_item",
            ["facts_verified"] = true
        };
    }

    static JsonObject InitialWeights(Item item)
    {
        // Heuristic starter weights, not game-measured DPS or a claim about special mod hooks.
        string category = Category(item);
        return new JsonObject
        {
            ["boss_combat"] = item.damage > 0 ? Math.Clamp(item.damage / 250.0, 0.05, 1.0) : 0.0,
            ["exploration"] = item.pick > 0 || item.axe > 0 || item.hammer > 0 ? 0.65 : 0.1,
            ["survivability"] = item.defense > 0 || item.healLife > 0 || item.accessory ? 0.35 : 0.05,
            ["utility"] = item.createTile >= 0 || item.createWall >= 0 || item.material ? 0.45 : 0.1,
            ["category_basis"] = category,
            ["weight_source"] = "heuristic_initial_estimate"
        };
    }

    static JsonObject Ensure(Item item, bool persist)
    {
        if (item == null || item.IsAir) return new JsonObject { ["found"] = false };

        string mod = item.ModItem?.Mod?.Name ?? "Terraria";
        string name = item.ModItem?.Name ?? item.Name;
        string key = Key(mod, name);
        JsonObject snapshot;

        lock (gate)
        {
            if (!records.TryGetValue(key, out JsonObject record))
            {
                record = new JsonObject
                {
                    ["facts"] = Facts(item),
                    ["weights"] = InitialWeights(item),
                    ["learned_notes"] = "",
                    ["wiki_sources"] = new JsonArray(),
                    ["confidence"] = 0.25,
                    ["learning_status"] = "observed_only",
                    ["created_utc"] = DateTime.UtcNow.ToString("O")
                };
                records[key] = record;
                dirty = true;
            }
            else
            {
                // Refresh facts from the currently loaded game/mod version, but only mark
                // the database dirty when the actual facts have changed.
                JsonObject liveFacts = Facts(item);
                if (!JsonNode.DeepEquals(record["facts"], liveFacts))
                {
                    record["facts"] = liveFacts;
                    dirty = true;
                }
                if (record["weights"] == null)
                {
                    record["weights"] = InitialWeights(item);
                    dirty = true;
                }
            }

            if (persist)
            {
                records[key]["last_observed_utc"] = DateTime.UtcNow.ToString("O");
                dirty = true;
            }
            snapshot = (JsonObject)records[key].DeepClone();
        }

        if (persist) SaveStore(force: true);
        return snapshot;
    }

    public static JsonObject Observe(Item item, bool persist = true) => Ensure(item, persist);
    public static void SaveNow() => SaveStore();

    // Returns a model-learned role weight only when a knowledge note was saved.
    // Baseline heuristic weights do not override the existing combat selector.
    public static double? LearnedWeight(Item item, string role)
    {
        if (item == null || item.IsAir || item.ModItem == null) return null;
        string key = Key(item.ModItem.Mod?.Name, item.ModItem.Name);
        lock (gate)
        {
            if (!records.TryGetValue(key, out JsonObject record)
                || record["learning_status"]?.ToString() != "wiki_or_model_notes_added"
                || record["weights"] is not JsonObject weights
                || weights[role] is not JsonValue value
                || !value.TryGetValue<double>(out double score)
                || !double.IsFinite(score)) return null;
            double confidence = record["confidence"]?.GetValue<double>() ?? 0.0;
            confidence = double.IsFinite(confidence) ? Math.Clamp(confidence, 0.0, 1.0) : 0.0;
            // Confidence blends the model estimate back toward neutral 0.5.
            return Math.Clamp(0.5 + (score - 0.5) * confidence, 0.0, 1.0);
        }
    }

    static Item FindLoaded(string modName, string internalName)
    {
        if (string.IsNullOrWhiteSpace(modName) || string.IsNullOrWhiteSpace(internalName)) return null;
        for (int type = 1; type < ItemLoader.ItemCount; type++)
        {
            if (!ContentSamples.ItemsByType.TryGetValue(type, out Item item) || item == null || item.IsAir) continue;
            string mod = item.ModItem?.Mod?.Name ?? "Terraria";
            string name = item.ModItem?.Name ?? item.Name;
            if (mod.Equals(modName, StringComparison.OrdinalIgnoreCase)
                && name.Equals(internalName, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    public static JsonObject Execute(JsonObject args)
    {
        string mode = args["mode"]?.GetValue<string>() ?? "inspect";
        string modName = args["mod"]?.GetValue<string>() ?? "";
        string itemName = args["name"]?.GetValue<string>() ?? "";

        if (mode == "inspect")
        {
            int slot = args["slot"]?.GetValue<int>() ?? -1;
            string slotGroup = args["slot_group"]?.GetValue<string>() ?? "inventory";
            Item item = null;
            if (slot >= 0)
            {
                if (Main.gameMenu || Main.LocalPlayer == null || !Main.LocalPlayer.active)
                    return new JsonObject { ["error"] = "player_not_in_world" };

                Item[] slots = slotGroup switch
                {
                    "inventory" => Main.LocalPlayer.inventory,
                    "armor" => Main.LocalPlayer.armor,
                    "dye" => Main.LocalPlayer.dye,
                    "misc_equips" => Main.LocalPlayer.miscEquips,
                    _ => Array.Empty<Item>()
                };
                if (slot < slots.Length) item = slots[slot];
            }
            else item = FindLoaded(modName, itemName);
            if (item == null || item.IsAir) return new JsonObject { ["found"] = false, ["reason"] = "item_not_found_in_loaded_content_or_inventory" };
            var result = Ensure(item, true);
            result["found"] = true;
            result["runtime_slot"] = slot >= 0 ? JsonValue.Create(slot) : null;
            result["runtime_slot_group"] = slot >= 0 ? slotGroup : null;
            result["note"] = "Фактические базовые поля получены из текущей загруженной игры. Особые эффекты модовых хуков могут не отражаться в базовых числах.";
            return result;
        }

        if (mode == "learn")
        {
            if (string.IsNullOrWhiteSpace(modName) || string.IsNullOrWhiteSpace(itemName))
                return new JsonObject { ["error"] = "learn_requires_mod_and_internal_name" };
            Item item = FindLoaded(modName, itemName);
            if (item == null) return new JsonObject { ["error"] = "item_not_found_in_loaded_mod_content" };
            var record = Ensure(item, false);
            string notes = args["notes"]?.GetValue<string>() ?? "";
            string source = args["source"]?.GetValue<string>()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(notes) || string.IsNullOrWhiteSpace(source))
                return new JsonObject { ["error"] = "learn_requires_nonempty_notes_and_wiki_source" };
            if (notes.Length > 6000) notes = notes[..6000];
            if (source.Length > 512) source = source[..512];

            record["learned_notes"] = notes;
            record["learning_status"] = "wiki_or_model_notes_added";
            record["learning_method"] = "wiki_reference_plus_model_analysis";
            record["learned_utc"] = DateTime.UtcNow.ToString("O");
            double confidence = args["confidence"]?.GetValue<double>() ?? 0.5;
            record["confidence"] = double.IsFinite(confidence) ? Math.Clamp(confidence, 0.0, 1.0) : 0.25;

            var list = record["wiki_sources"] as JsonArray ?? new JsonArray();
            if (!list.Any(n => n?.ToString() == source)) list.Add(source);
            record["wiki_sources"] = list;

            if (args["weights"] is JsonObject incoming)
            {
                var weights = record["weights"] as JsonObject ?? InitialWeights(item);
                foreach (string key in new[] { "boss_combat", "exploration", "survivability", "utility" })
                    if (incoming[key] is JsonValue value && value.TryGetValue<double>(out double w) && double.IsFinite(w))
                        weights[key] = Math.Clamp(w, 0.0, 1.0);
                weights["weight_source"] = "model_estimate_based_on_notes; not game-measured";
                record["weights"] = weights;
            }
            record["updated_utc"] = DateTime.UtcNow.ToString("O");
            lock (gate)
            {
                records[Key(modName, itemName)] = (JsonObject)record.DeepClone();
                dirty = true;
            }
            SaveStore(force: true);
            return new JsonObject { ["ok"] = true, ["key"] = Key(modName, itemName),
                ["learning_status"] = record["learning_status"]?.DeepClone(), ["confidence"] = record["confidence"]?.DeepClone(),
                ["facts"] = record["facts"]?.DeepClone(), ["weights"] = record["weights"]?.DeepClone(),
                ["note"] = "Сохранены заметки/оценки модели; игровые факты остаются источником истины." };
        }

        if (mode == "lookup")
        {
            lock (gate)
                return records.TryGetValue(Key(modName, itemName), out var record)
                    ? new JsonObject { ["found"] = true, ["record"] = record.DeepClone() }
                    : new JsonObject { ["found"] = false, ["key"] = Key(modName, itemName) };
        }

        return new JsonObject { ["error"] = "mode_must_be_inspect_learn_or_lookup" };
    }
}

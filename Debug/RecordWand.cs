using System.Collections.Generic;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind
{
    public class RecordWand : ModItem
    {
        public override string Texture => "Terraria/Images/Item_" + ItemID.RodofDiscord;

        public override void SetDefaults()
        {
            Item.width = 28;
            Item.height = 28;
            Item.useStyle = ItemUseStyleID.Swing;
            Item.useTime = 20;
            Item.useAnimation = 20;
            Item.rare = ItemRarityID.Yellow;
            Item.maxStack = 1;
            Item.noMelee = true;
        }

        public override bool AltFunctionUse(Player player) => true;

        public override bool? UseItem(Player player)
        {
            if (player != Main.LocalPlayer) return null;

            // RIGHT-click → raw frame recording (human_rec.json). LEFT-click → semantic BUILD recording
            // (build_rec.json): place/mine intents for house construction, diff-friendly and editable.
            if (player.altFunctionUse == 2)
            {
                if (RecordSystem.IsRecording)
                {
                    RecordSystem.Stop();
                    Chatter.Say($"■ Запись кадров остановлена ({RecordSystem.LastFrameCount} кадров)", 255, 120, 120);
                }
                else
                {
                    RecordSystem.Start();
                    Chatter.Say("● Запись кадров начата", 120, 255, 120);
                }
                return true;
            }

            if (BuildRecorder.IsRecording)
            {
                BuildRecorder.Stop();
                Chatter.Say($"■ Запись строительства остановлена ({BuildRecorder.LastEventCount} событий) → build_rec.json", 255, 120, 120);
            }
            else
            {
                BuildRecorder.Start();
                Chatter.Say("● Запись строительства начата (намерения размещения/добычи)", 120, 255, 120);
            }
            return true;
        }

        public override void ModifyTooltips(List<TooltipLine> tooltips)
        {
            tooltips.Add(new TooltipLine(Mod, "tip0", "ЛКМ: начать/остановить запись строительства → build_rec.json (намерения размещения/добычи, можно редактировать и повторно использовать)"));
            tooltips.Add(new TooltipLine(Mod, "tip1", "ПКМ: начать/остановить покадровую запись → human_rec.json (исходные данные каждого кадра)"));
        }

        public override void AddRecipes()
        {
            CreateRecipe().AddIngredient(ItemID.DirtBlock, 1).AddTile(TileID.WorkBenches).Register();
        }
    }
}

using Terraria;

namespace TerraBlind;

public static class CombatLoadout
{
    public static int PreferredType;
    public static bool Usable(Item item) => item != null && !item.IsAir && item.damage > 0 && item.ammo == 0
        && item.pick == 0 && item.axe == 0 && item.hammer == 0;

    static double Score(Player player, Item item, string role)
    {
        double score = player.GetWeaponDamage(item);
        if (item.ModItem != null && ItemKnowledge.LearnedWeight(item, role) is double learned)
            score *= 0.75 + learned * 0.5; // 0.75..1.25; model weights are estimates, not measured DPS.
        return score;
    }

    public static int Select(Player player, NPC target = null)
    {
        int best = -1;
        for (int slot = 0; slot < 10; slot++)
        {
            var item = player.inventory[slot];
            if (!Usable(item) || item.useAmmo > 0 && !player.HasAmmo(item)
                || item.mana * player.manaCost > player.statMana) continue;
            if (target != null && !FightCoordinator.CanHitTarget(player, item, target.Center, target.width / 2f)) continue;
            if (PreferredType > 0)
            {
                if (item.type == PreferredType) return slot;
                continue;
            }
            if (best < 0) best = slot;
            else
            {
                var previous = player.inventory[best];
                if (previous.consumable && !item.consumable || previous.consumable == item.consumable
                    && Score(player, item, "boss_combat") > Score(player, previous, "boss_combat")) best = slot;
            }
        }
        return best;
    }
}

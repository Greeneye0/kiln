// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Named perk choices on one existing item. A change preserves the item's rarity, level and unlock count.</summary>
public static class ItemPerksApi
{
    extension(PerkSlot slot)
    {
        /// <summary>The perk this copy uses, including the item type's default. An explicitly suppressed
        /// slot reads as <c>none</c>. Null means an empty inherited slot or no perk read on this build.</summary>
        public PerkRef? Perk => slot.PerkName is { } name ? new PerkRef(name) : (PerkRef?)null;

        /// <summary>The numeric value set by <see cref="Items.SetPerkValue"/> in game units,
        /// or null for a normal, suppressed or inherited perk. A share of 0.20 means 20%.</summary>
        public float? ValueOverride => slot.IsOverridden ? PerkValues.Parse(slot.PerkName)?.Value : null;

        /// <summary>The original game perk of a numeric override by GUID. Null for other slots.</summary>
        public PerkRef? ValueSource => slot.IsOverridden && PerkValues.Parse(slot.PerkName) is { } roll
            ? new PerkRef(roll.Source.ToString()) : (PerkRef?)null;
    }

    extension(Items)
    {
        /// <summary>Give one copy a game perk with its own numeric effect and game tooltip value.
        /// Supports one unscaled numeric config with its matching row, or one damage or armour share.
        /// Equal rolls reuse a definition. The slot's ordinary unlock and activation rules still apply.</summary>
        /// <param name="item">A stamped reference to one gear copy.</param>
        /// <param name="slot">An enhancement slot from 0 through 4.</param>
        /// <param name="perk">A game perk name, stable key or GUID. To clear the override use <c>Items.SetPerk(item, slot, null)</c>.</param>
        /// <param name="value">An absolute value in game units. Whole numbers for integer rows, milliseconds
        /// for a duration in milliseconds, fractions for percentages (0.20 for 20%) and damage or armour shares.</param>
        /// <returns>A completed result. If registration is waiting for room, retry on a later tick.
        /// A refusal leaves the previous choice in place. Inspect <see cref="GearResult.After"/> for confirmation.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The slot is outside 0 through 4.</exception>
        /// <exception cref="ArgumentException">The item is not a stamped item entity.</exception>
        /// <exception cref="InvalidOperationException">The caller is off the tick thread or unloading.</exception>
        [ServerOnly]
        [TickThreadOnly]
        public static Task<GearResult> SetPerkValue(ItemInstanceRef item, int slot, PerkRef perk, double value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(slot);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, Items.MaxEnhancements);
            var names = new string?[Items.MaxEnhancements];
            return Items.WritePerks(item, 1u << slot, names, () => PerkValues.Prepare(perk, value, out names[slot]));
        }

        /// <summary>Change one perk of this gear copy and keep it through saves. The effect acts only while
        /// the game's ordinary rules activate this slot. Use null to restore the item type's perk.</summary>
        /// <param name="item">A stamped reference from a give result, drop, chest, inventory or equipped slot.</param>
        /// <param name="slot">A slot from 0 through 4.</param>
        /// <param name="perk">A game perk name, a named perk block or its handle, <c>none</c> to suppress, or null to inherit.</param>
        /// <returns>A completed result. Check <see cref="GearResult.Reason"/> if the write failed.
        /// <see cref="GearResult.After"/> is null when the server cannot confirm the item's state.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The slot is outside 0 through 4.</exception>
        /// <exception cref="ArgumentException">The item is not a stamped item entity.</exception>
        /// <exception cref="InvalidOperationException">The caller is off the tick thread or unloading.</exception>
        [ServerOnly]
        [TickThreadOnly]
        public static Task<GearResult> SetPerk(ItemInstanceRef item, int slot, PerkRef? perk)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(slot);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, Items.MaxEnhancements);
            var names = new string?[Items.MaxEnhancements];
            names[slot] = perk?.Value;
            return Items.WritePerks(item, 1u << slot, names);
        }

        /// <summary>Change several perks on one gear copy in a single write. Every name must resolve.
        /// A null entry keeps both the live slot and any saved choice awaiting restoration. Use <c>none</c>
        /// to suppress a perk. To restore a type default, pass null to the single-slot setter.</summary>
        /// <param name="item">A stamped reference to one gear copy.</param>
        /// <param name="perks">Exactly five entries, starting with slot zero.</param>
        /// <returns>A completed result. Check <see cref="GearResult.Reason"/> if the write failed.
        /// <see cref="GearResult.After"/> is null when the server cannot confirm the item's state.</returns>
        /// <exception cref="ArgumentException">The list has a different size or the item is not a stamped item entity.</exception>
        /// <exception cref="InvalidOperationException">The caller is off the tick thread or unloading.</exception>
        [ServerOnly]
        [TickThreadOnly]
        public static Task<GearResult> SetPerks(ItemInstanceRef item, IReadOnlyList<PerkRef?> perks)
        {
            ArgumentNullException.ThrowIfNull(perks);
            if (perks.Count != Items.MaxEnhancements)
                throw new ArgumentException("Supply exactly five perk slots. Use null to leave a slot unchanged.", nameof(perks));
            uint mask = 0;
            var names = new string?[Items.MaxEnhancements];
            for (int i = 0; i < names.Length; ++i)
            {
                if (perks[i]?.Value is not { } name) continue;
                mask |= 1u << i;
                names[i] = name;
            }
            return Items.WritePerks(item, mask, names);
        }
    }
}

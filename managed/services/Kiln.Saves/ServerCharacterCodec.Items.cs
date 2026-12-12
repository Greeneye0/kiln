// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using static Kiln.ServerCharacterWire;

namespace Kiln;

internal sealed partial class ServerCharacterCodec
{
    private sealed record SocketValue(string Name, byte Level);
    private sealed record ItemValue(string Name, ushort Count = 1, byte? Slot = null, byte? Level = null,
        uint? Durability = null, uint? MaxDurability = null, uint? Liquid = null, uint? MaxLiquid = null,
        string? Appearance = null, byte? MaxUpgrades = null, byte? Upgrades = null,
        SocketValue? Socket = null, string[]? Perks = null);
    private sealed record InventoryValue(ItemValue[] Main, ItemValue[]? Extra = null, byte MainPages = 5,
        byte BackpackPages = 0, Dictionary<string, ushort>? References = null, int[]? Actionbar = null,
        byte Flag = 0, string?[]? Materials = null);
    private sealed record EquipmentValue(Dictionary<string, ItemValue> Slots);

    // Owned equipment is packed densely in the save. References are indices into the concatenated
    // inventory arrays and are intentionally kept with the inventory, not the equipment.
    private static readonly string[] Owned =
    [
        "VanityHead", "VanityUpperBody", "VanityArms", "VanityLowerBody", "VanityFeet",
        "ArmourHead", "ArmourUpperBody", "ArmourArms", "ArmourLowerBody", "ArmourFeet",
        "Ring0", "Ring1", "Shield", "HookShot", "Glider", "Backpack",
    ];
    private static readonly string[] References = ["rangedWeapon", "arrow", "spell", "fishingBait"];
    private static readonly string[] ReferenceTypes = ["RangeWeapon", "Arrow", "Spell", "FishingBait"];
    private static string SlotType(string slot) => slot switch
    {
        "Ring0" or "Ring1" => "Armour_Ring",
        _ when slot.StartsWith("Vanity", StringComparison.Ordinal) || slot.StartsWith("Armour", StringComparison.Ordinal) =>
            "Armour_" + slot[6..],
        _ => slot,
    };

    internal Func<byte, string?> SlotName { get; init; } = slot =>
        GameTypes.Find("keen::EquipmentSlotType")?.EnumValues.FirstOrDefault(v => v.Value == slot).Name;

    private sealed class ItemNames(IReadOnlyList<ItemInfo> catalog)
    {
        private readonly ILookup<string, ItemInfo> _names = catalog.ToLookup(i => i.Name, StringComparer.Ordinal);
        private readonly ILookup<uint, ItemInfo> _ids = catalog.ToLookup(i => i.Id.Value);

        internal ItemInfo Resolve(string name)
        {
            var matches = _names[name];
            if (matches.Count() != 1) throw new NotSupportedException($"Unknown or ambiguous item name '{name}'.");
            return matches.First();
        }

        internal string Name(uint id)
        {
            var info = _ids[id].FirstOrDefault() ?? throw new NotSupportedException("An item is absent from this server's catalog.");
            if (Resolve(info.Name).Id.Value != id) throw new NotSupportedException($"Ambiguous item name '{info.Name}'.");
            return info.Name;
        }
    }

    internal Func<ItemInfo, string?[]?> PerkNames { get; init; } = info =>
    {
        var key = "game:" + info.Name.ToLowerInvariant();
        return RegistryReads.Stable("items", key, "perks", out var value, out _) == RegistryReads.Ok && value is JsonArray perks
            ? perks.Select(p => p?.GetValue<string>()).ToArray() : null;
    };

    // The game rebalances every piece at load (docs/re/items.md, "Levels the game keeps").
    // A type with no first perk gets no bonus even when the record carries an upgrade field.
    private void CheckLevel(ItemInfo info, byte? level, byte? upgrades)
    {
        if (level is not { } wanted || info.LevelMin < 1 || info.LevelMax < info.LevelMin) return;
        bool Fits(int bonus) => wanted >= info.LevelMin + bonus && wanted <= info.LevelMax + bonus;
        var extra = (int)(upgrades ?? 0);
        if (extra > 0 && Fits(0) != Fits(extra))
        {
            var names = PerkNames(info) ?? throw new NotSupportedException($"Can't verify the perk bonus for '{info.Name}'.");
            if (string.IsNullOrEmpty(names.FirstOrDefault())) extra = 0;
        }
        Require(Fits(extra), $"The game would change the level of '{info.Name}'. Choose {info.LevelMin + extra} to {info.LevelMax + extra}.");
    }

    private Item ItemOf(ItemValue? value, byte slot, ItemNames? names)
    {
        if (value == null) throw new InvalidDataException("Missing item.");
        CheckName(value.Name);
        Require(value.Durability.HasValue == value.MaxDurability.HasValue && value.Liquid.HasValue == value.MaxLiquid.HasValue &&
            value.MaxUpgrades.HasValue == value.Upgrades.HasValue, $"Incomplete item option on '{value.Name}'.");
        Require(!(value.Durability > value.MaxDurability) && !(value.Liquid > value.MaxLiquid),
            $"Durability or liquid exceeds the maximum for '{value.Name}'.");
        var max = value.MaxUpgrades;
        var upgrades = value.Upgrades;
        if (value.Perks is { } requested)
        {
            Require(requested.Length <= 5, "An item supports at most five perks.");
            foreach (var perk in requested) CheckName(perk);
            if (requested.Length > 0)
            {
                upgrades ??= (byte)requested.Length;
                max ??= upgrades;
            }
            Require((upgrades ?? 0) == requested.Length, "The number of named perks must match the unlocked upgrades.");
        }
        Require(!(upgrades > max) && max is null or <= 5, $"Too many perk upgrades on '{value.Name}'.");
        var appearance = value.Appearance == null ? null : Convert.FromHexString(value.Appearance);
        Require(appearance == null || appearance.Length == 4, "An item appearance must be four bytes in hex.");
        uint? socket = null;
        if (value.Socket != null)
        {
            if (value.Socket.Name == "" && value.Socket.Level == 0) socket = 0; // open gem socket
            else
            {
                CheckName(value.Socket.Name);
                var gem = names?.Resolve(value.Socket.Name);
                if (gem != null)
                {
                    Require(gem.Category == ItemCategory.WeaponGem, $"'{gem.Name}' is not a weapon gem.");
                    CheckLevel(gem, value.Socket.Level, null);
                }
                socket = gem?.Id.Value ?? 0;
            }
        }
        var info = names?.Resolve(value.Name);
        if (info != null)
        {
            Require(info.MaxStack <= 0 || value.Count <= info.MaxStack, $"'{value.Name}' exceeds its stack limit.");
            Require(!info.IsGear || value.Count == 1, $"Gear '{value.Name}' needs a count of one.");
            CheckLevel(info, value.Level, upgrades);
            if (value.Perks is { Length: > 0 } perks)
            {
                // Slots belong to the item definition. The save selects a prefix, not new definitions.
                var available = PerkNames(info);
                if (available == null || !available.Take(perks.Length).SequenceEqual(perks, StringComparer.OrdinalIgnoreCase))
                    throw new NotSupportedException($"'{info.Name}' can only unlock its own perks in slot order.");
            }
        }
        return new(slot, info?.Id.Value ?? 0, value.Count, value.Level, value.Durability, value.MaxDurability, value.Liquid,
            value.MaxLiquid, appearance, max, upgrades, socket, value.Socket?.Level);
    }

    private void CheckSlot(ItemNames names, string name, string expected)
    {
        var actual = SlotName(names.Resolve(name).EquipSlot) ??
            throw new NotSupportedException($"No equipment type for '{name}' on this build.");
        Require(actual == expected, $"'{name}' fits {actual}, expected {expected}.");
    }

    private Item?[] EquipmentOf(EquipmentValue value, ItemNames? names)
    {
        var result = new Item?[Owned.Length];
        byte slot = 0;
        foreach (var key in value.Slots.Keys) Require(Owned.Contains(key), $"Unknown equipment slot '{key}'.");
        for (var i = 0; i < result.Length; i++)
        {
            if (!value.Slots.TryGetValue(Owned[i], out var item)) continue;
            result[i] = ItemOf(item, slot, names);
            Require(item.Slot == null || item.Slot == slot, $"Equipment slot '{Owned[i]}' uses a dense record index.");
            if (names != null) CheckSlot(names, item.Name, SlotType(Owned[i]));
            slot++;
        }
        return result;
    }

    private Bag InventoryOf(InventoryValue value, ItemNames? names)
    {
        var extra = value.Extra ?? [];
        Require(value.Main.Length + extra.Length <= 248, "At most 248 inventory records are allowed.");
        Item[] Records(ItemValue[] entries) => entries.Select((v, i) => ItemOf(v, v?.Slot ?? (byte)i, names)).ToArray();
        var refs = new ushort?[References.Length];
        foreach (var (name, index) in value.References ?? [])
        {
            var i = Array.IndexOf(References, name);
            Require(i >= 0, $"Unknown inventory reference '{name}'.");
            refs[i] = index;
        }
        var pages = value.Actionbar ?? [2, 3, 0];
        Require(pages.Length == 3 && pages[0] >= 0 && pages[0] < value.MainPages &&
            pages[1] >= 0 && pages[1] < value.MainPages && pages[2] is >= 0 and <= 15, "Invalid action bar.");
        var materials = value.Materials ?? new string?[4];
        Require(materials.Length == 4 && value.Flag <= 1, "Invalid material selections.");
        uint Material(string? name)
        {
            if (name == null) return 0;
            CheckName(name);
            return names?.Resolve(name).Id.Value ?? 0;
        }
        var bag = new Bag(value.MainPages, Records(value.Main), value.BackpackPages, Records(extra), refs,
            (ushort)pages[0], (ushort)pages[1], (byte)pages[2], value.Flag, materials.Select(Material).ToArray());
        CheckBag(bag);
        if (names != null)
        {
            for (var i = 0; i < refs.Length; i++)
            {
                if (refs[i] is not { } index) continue;
                var entry = index < value.Main.Length ? value.Main[index] : extra[index - value.Main.Length];
                CheckSlot(names, entry.Name, ReferenceTypes[i]);
            }
        }
        return bag;
    }

    private static ItemValue CaptureItem(Item item, ItemNames names, bool owned) => new(
        names.Name(item.Id), item.Count, owned ? null : item.Slot, item.Level, item.Durability, item.MaxDurability,
        item.Liquid, item.MaxLiquid, item.Appearance == null ? null : Convert.ToHexStringLower(item.Appearance),
        item.MaxUpgrades, item.Upgrades, item.SocketId is { } socket ?
            new SocketValue(socket == 0 ? "" : names.Name(socket), item.SocketLevel!.Value) : null);

    private static EquipmentValue CaptureEquipment(Item?[] equipment, ItemNames names)
    {
        var slots = new Dictionary<string, ItemValue>();
        for (var i = 0; i < equipment.Length; i++)
        {
            if (equipment[i] is not { } item) continue;
            Require(item.Slot == slots.Count, $"Equipment slot '{Owned[i]}' does not use a dense record index.");
            slots.Add(Owned[i], CaptureItem(item, names, true));
        }
        return new(slots);
    }

    private static InventoryValue CaptureInventory(Bag bag, ItemNames names)
    {
        var refs = new Dictionary<string, ushort>();
        for (var i = 0; i < bag.References.Length; i++)
            if (bag.References[i] is { } index) refs.Add(References[i], index);
        ItemValue[] Values(Item[] records) => records.Select(item => CaptureItem(item, names, false)).ToArray();
        return new(Values(bag.Main), Values(bag.Extra), bag.MainPages, bag.BackpackPages, refs,
            [bag.FirstPage, bag.SecondPage, bag.Selected], bag.Flag,
            bag.Materials.Select(id => id == 0 ? null : names.Name(id)).ToArray());
    }
}

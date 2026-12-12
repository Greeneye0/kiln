// SPDX-License-Identifier: MIT
namespace Kiln;

// Blocks owns the named catalog and the item data key. The native table holds the effective game ids
// for the duration of the server world. Only the five stable names are persisted, never registry indices.
internal interface IPerkKeeper
{
    string?[]? Of(ItemInstanceRef item);
    bool Store(ItemInstanceRef item, string?[]? overrides);
}

internal readonly record struct PerkIdentity(string Name, string DisplayName, uint Id);

internal interface IPerkCatalog
{
    PerkIdentity? Find(string name);
    PerkIdentity? Find(uint id);
}

public static unsafe partial class Items
{
    internal static IPerkCatalog? PerkCatalog { get; set; }
    internal static IPerkKeeper? PerkKeeper { get; private set; }

    internal static void RegisterPerkKeeper(IPerkKeeper keeper) => PerkKeeper = keeper;

    internal static ItemsNative.TableWithPerkSlots* PerkTable(ItemsNative.Table* table)
    {
        if (table == null || table->Header.Size < sizeof(ItemsNative.TableWithPerkSlots)) return null;
        var t = (ItemsNative.TableWithPerkSlots*)table;
        return t->ReadPerkSlots == null || t->WritePerkSlots == null ? null : t;
    }

    private static bool SameOverrides(ItemsNative.PerkSlots a, ItemsNative.PerkSlots b)
    {
        if (a.Mask != b.Mask) return false;
        for (int i = 0; i < MaxEnhancements; i++)
            if ((a.Mask & (1u << i)) != 0 && a.Ids[i] != b.Ids[i]) return false;
        return true;
    }

    internal static bool ReadPerks(ItemsNative.TableWithPerkSlots* t, ItemInstanceRef item, uint stamp, out ItemsNative.PerkSlots result)
    {
        ItemsNative.PerkSlots current = new() { Size = (uint)sizeof(ItemsNative.PerkSlots) };
        var entity = item.Entity.Id.Value;
        bool valid = t != null && t->ReadPerkSlots(entity, stamp, &current) == ItemsNative.Ok &&
            current.Stamp == stamp && current.Entity == entity && current.Item != 0 && (item.Item.IsNone || current.Item == item.Item.Value)
            && current.Mask < (1u << MaxEnhancements);
        result = current;
        return valid;
    }

    private static bool PlanPerks(IPerkCatalog catalog, string?[] names, ref ItemsNative.PerkSlots slots, out string? missing)
    {
        missing = null;
        slots.Mask = 0;
        for (int i = 0; i < MaxEnhancements; ++i)
        {
            if (names[i] is not { } name) continue;
            var perk = catalog.Find(name);
            if (perk is not { } resolved) { missing = name; return false; }
            names[i] = resolved.Name;
            slots.Mask |= 1u << i;
            slots.Ids[i] = resolved.Id;
        }
        return true;
    }

    // The keeper retries if the registry or world is not ready yet. Reapplication never writes item data
    // recursively, and does not disturb active perks when the reattached copy is already current.
    internal static bool ReapplyPerks(ItemInstanceRef item, string?[] overrides)
    {
        var t = PerkTable(T);
        if (t == null || overrides.Length != MaxEnhancements || PerkCatalog is not { } catalog ||
            !ReadPerks(t, item, StampOf(item, nameof(item)), out var current)) return false;
        var next = current;
        if (!PlanPerks(catalog, (string?[])overrides.Clone(), ref next, out _)) return false;
        return SameOverrides(current, next) || t->WritePerkSlots(0, &next) == ItemsNative.Ok;
    }
}

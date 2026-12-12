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

// Registering the catalog when Blocks loads must not start the item service before the host is ready.
internal static class GearPerkBindings
{
    internal static IPerkCatalog? Catalog { get; set; }
}

public static unsafe partial class Items
{
    private static IPerkCatalog? PerkCatalog => GearPerkBindings.Catalog;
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

    internal static GearState WithPerks(GearState gear, ItemsNative.PerkSlots slots, IPerkCatalog catalog)
    {
        var result = new PerkSlot[MaxEnhancements];
        for (int i = 0; i < result.Length; ++i)
        {
            var changed = (slots.Mask & (1u << i)) != 0;
            var id = slots.Ids[i];
            result[i] = gear.Perks[i] with
            {
                PerkName = id != 0 ? catalog.Find(id)?.Name : changed ? "none" : null,
                IsOverridden = changed,
            };
        }
        return gear with { Perks = result };
    }

    /// <summary>True when this dedicated server supports individual perk overrides. The item must also
    /// accept per-instance data so the choice can follow it across saves.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static bool PerkWriteAvailable
    {
        get
        {
            Services.RequireTickThread("Items.PerkWriteAvailable");
            var t = PerkTable(T);
            return t != null && GearReadAvailable && PerkKeeper != null && PerkCatalog != null &&
                t->WritePerkSlots(0, null) == ItemsNative.Ok;
        }
    }

    internal static Task<GearResult> WritePerks(ItemInstanceRef item, uint changes, string?[] names)
    {
        Services.RequireTickThread("Items.SetPerks");
        var stamp = StampOf(item, nameof(item));
        var mod = ModContext.CurrentMod;
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        var t = PerkTable(T);
        if (t == null || PerkCatalog is not { } catalog || PerkKeeper is not { } keeper ||
            t->WritePerkSlots(0, null) != ItemsNative.Ok)
            return Task.FromResult(GearResult.Fail(GearStatus.Unavailable, item,
                "Individual perk overrides need a supported dedicated server, the perk catalog and item data.", false));
        GearState? gear;
        try { gear = ReadGear(RequireGearRead("Items.SetPerks"), item, stamp, "Items.SetPerks"); }
        catch (KilnUnavailableException e) { return Task.FromResult(GearResult.Fail(GearStatus.Unavailable, item, e.Message, false)); }
        if (gear == null) return Task.FromResult(GearResult.Fail(GearStatus.Stale, item, "The gear item has gone or changed.", false));
        if (!gear.HasEnhancementSlots)
            return Task.FromResult(GearResult.Fail(GearStatus.NotGear, item, "This item has no enhancement slots.", false));
        var result = ApplyPerks(t, gear, stamp, changes, names, catalog, keeper, Services.CallerOwner);
        if (result is { Ok: true, Changed: GearChanges.Perks, Before: { } before, After: { } after })
            GearEvents.Changed(gear.Item, before, after, GearChangeSource.Code, mod?.Info.Id ?? "kiln");
        return Task.FromResult(result);
    }

    // One read-modify-write on the server tick. Capture all names before the native write, then confirm
    // its live state. If persistence refuses, restore the previous override mask and ids immediately.
    internal static GearResult ApplyPerks(ItemsNative.TableWithPerkSlots* t, GearState gear, uint stamp,
        uint changes, string?[] names, IPerkCatalog catalog, IPerkKeeper keeper, ulong owner)
    {
        var item = gear.Item;
        if (names.Length != MaxEnhancements || changes >= (1u << MaxEnhancements))
            throw new ArgumentException("Expected exactly five perk slots.", nameof(names));
        if (!ReadPerks(t, item, stamp, out var current))
            return GearResult.Fail(GearStatus.Stale, item, "The gear item has gone or changed.", false);
        var before = WithPerks(gear, current, catalog);
        GearResult Failed(string why, GearStatus status = GearStatus.Refused) =>
            new(status, item, before, before, GearChanges.None, why, 0, false);
        var next = current;
        string?[] desired;
        try
        {
            var have = keeper.Of(item);
            if (have != null && have.Length != MaxEnhancements) return Failed("The saved perk choices cannot be read.");
            // Even if a saved assignment is awaiting restoration, a five-null request leaves the copy alone.
            if (changes == 0)
                return new(GearStatus.Done, item, before, before, GearChanges.None, "", 0, false)
                    { Kept = have != null && Array.Exists(have, static name => name != null) };
            desired = have == null ? new string?[MaxEnhancements] : (string?[])have.Clone();
            for (int i = 0; i < desired.Length; ++i)
            {
                if ((changes & (1u << i)) != 0) desired[i] = names[i];
                else if (before.Perks[i].IsOverridden)
                {
                    if (before.Perks[i].PerkName is not { } oldName) return Failed($"Cannot identify the current perk in slot {i}.");
                    desired[i] = oldName;
                }
            }
            if (!PlanPerks(catalog, desired, ref next, out var missing)) return Failed($"Unknown perk '{missing}'.");
            if (SameOverrides(current, next) && (have ?? new string?[MaxEnhancements]).SequenceEqual(desired))
                return new(GearStatus.Done, item, before, before, GearChanges.None, "", 0, false) { Kept = next.Mask != 0 };
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            return Failed(e.Message, GearStatus.Unavailable);
        }
        var rc = t->WritePerkSlots(owner, &next);
        if (rc != ItemsNative.Ok) return rc switch
        {
            ItemsNative.NotFound => Failed("The item changed before the write.", GearStatus.Stale),
            ItemsNative.Unavailable => Failed("Individual perk effects are unavailable on this server.", GearStatus.Unavailable),
            _ => Failed($"The game refused the perk selection ({rc})."),
        };
        string reason;
        try
        {
            if (!ReadPerks(t, item, stamp, out var actual) || !SameOverrides(next, actual))
                reason = "The server did not confirm its perk changes.";
            else
            {
                var after = WithPerks(gear, actual, catalog);
                if (keeper.Store(item, next.Mask == 0 ? null : desired))
                    return new(GearStatus.Done, item, before, after, GearChanges.Perks, "", 0, false) { Kept = next.Mask != 0 };
                reason = "The item cannot keep its perk choices through saves.";
            }
        }
        catch (Exception e) { reason = $"Cannot keep the perk choices. {e.Message}"; }
        if (t->WritePerkSlots(owner, &current) != ItemsNative.Ok)
        {
            var message = reason + " The game could not restore the previous choices. Check this item.";
            Backend.Current.Log(0, LogLevel.Error, message);
            return new(GearStatus.Unavailable, item, before, null, GearChanges.None, message, 0, false);
        }
        return Failed(reason);
    }
}

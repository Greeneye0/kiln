// SPDX-License-Identifier: MIT
namespace Kiln;

// Blocks owns the named catalog and the item data key. The native table holds the effective game ids
// for the duration of the server world. Only the five stable names are persisted, never registry indices.
internal interface IPerkKeeper
{
    bool Available { get; }
    string?[]? Of(ItemInstanceRef item);
    bool Store(ItemInstanceRef item, string?[]? overrides);
}

internal readonly record struct PerkIdentity(string Name, string DisplayName, uint Id);

internal interface IPerkCatalog
{
    bool Available { get; }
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
        if (table == null || table->Header.Version < 9 || table->Header.Size < sizeof(ItemsNative.TableWithPerkSlots)) return null;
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

    internal static bool ReadPerks(ItemsNative.TableWithPerkSlots* t, ItemInstanceRef item, uint stamp, out ItemsNative.PerkSlots result) =>
        ReadPerkState(t, item, stamp, out result) == GearStatus.Done;

    private static GearStatus ReadPerkState(ItemsNative.TableWithPerkSlots* t, ItemInstanceRef item, uint stamp,
        out ItemsNative.PerkSlots result)
    {
        result = default;
        if (t == null || t->ReadPerkSlots == null) return GearStatus.Unavailable;
        if (item.IsNone || stamp == 0 || EquipmentSetRules.StampOf(item) != stamp) return GearStatus.Stale;
        ItemsNative.PerkSlots current = new() { Size = (uint)sizeof(ItemsNative.PerkSlots) };
        var entity = item.Entity.Id.Value;
        var rc = t->ReadPerkSlots(entity, stamp, &current);
        if (rc == ItemsNative.NotFound) return GearStatus.Stale;
        if (rc != ItemsNative.Ok || current.Size != sizeof(ItemsNative.PerkSlots) || current.Mask >= (1u << MaxEnhancements))
            return GearStatus.Unavailable;
        if (current.Stamp != stamp || current.Entity != entity || current.Item == 0 || current.Item != item.Item.Value)
            return GearStatus.Stale;
        result = current;
        return GearStatus.Done;
    }

    // Both the live mask and the saved names are patched only at requested indices. A saved choice
    // may still be waiting for its mod to load and so need not agree with the live slot.
    private static bool PlanPerks(IPerkCatalog catalog, uint changes, string?[] names, ref ItemsNative.PerkSlots slots, out string? missing)
    {
        missing = null;
        for (int i = 0; i < MaxEnhancements; ++i)
        {
            var bit = 1u << i;
            if ((changes & bit) == 0) continue;
            if (names[i] is not { } name)
            {
                slots.Mask &= ~bit;
                continue;
            }
            if (catalog.Find(name) is not { } resolved) { missing = name; return false; }
            names[i] = resolved.Name;
            slots.Mask |= bit;
            slots.Ids[i] = resolved.Id;
        }
        return true;
    }

    private static bool CanApplyPerks(ItemsNative.TableWithPerkSlots* t, IPerkCatalog catalog) =>
        t != null && t->WritePerkSlots(0, null) == ItemsNative.Ok && catalog.Available;

    // The keeper retries if the registry or world is not ready yet. Reapplication never writes item data
    // recursively, and does not disturb active perks when the reattached copy is already current.
    internal static bool ReapplyPerks(ItemInstanceRef item, string?[] overrides, Func<string?[], bool>? prepare = null)
    {
        var t = PerkTable(T);
        var stamp = EquipmentSetRules.StampOf(item);
        if (overrides.Length != MaxEnhancements || PerkCatalog is not { } catalog || !CanApplyPerks(t, catalog) ||
            !ReadPerks(t, item, stamp, out var current)) return false;
        var next = current;
        var planned = PlanPerks(catalog, (1u << MaxEnhancements) - 1, (string?[])overrides.Clone(), ref next, out _);
        if (planned && SameOverrides(current, next)) return true;
        // A new world can have no variant yet or only an inert placeholder with its ID.
        // Avoid reading every perk's configs on every pass once the item is current.
        if (prepare != null)
        {
            if (!prepare(overrides)) return false;
            next = current;
            planned = PlanPerks(catalog, (1u << MaxEnhancements) - 1, (string?[])overrides.Clone(), ref next, out _);
        }
        return planned && t->WritePerkSlots(0, &next) == ItemsNative.Ok &&
            ReadPerks(t, item, stamp, out var actual) && SameOverrides(next, actual);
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

    /// <summary>True when gear reads, the server world's perk effects, the perk registry and item data
    /// are ready. An individual item must also accept per-instance data so the choice can follow it across saves.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static bool PerkWriteAvailable
    {
        get
        {
            Services.RequireTickThread("Items.PerkWriteAvailable");
            var t = PerkTable(T);
            return t != null && ((ItemsNative.TableV8*)t)->GearRead != null && Can(Caps.Gear) && GearReadAvailable &&
                PerkKeeper is { Available: true } && PerkCatalog is { } catalog && CanApplyPerks(t, catalog);
        }
    }

    internal static Task<GearResult> WritePerks(ItemInstanceRef item, uint changes, string?[] names, Func<string?>? prepare = null)
    {
        Services.RequireTickThread("Items.SetPerks");
        var stamp = StampOf(item, nameof(item));
        var mod = ModContext.CurrentMod;
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        var t = PerkTable(T);
        if (t == null || ((ItemsNative.TableV8*)t)->GearRead == null || PerkCatalog is not { } catalog || PerkKeeper is not { } keeper)
            return Task.FromResult(GearResult.Fail(GearStatus.Unavailable, item,
                "Individual perk overrides need a supported server world, the perk catalog and item data.", false));
        GearState? gear;
        try { gear = ReadGear(RequireGearRead("Items.SetPerks"), item, stamp, "Items.SetPerks"); }
        catch (KilnUnavailableException e) { return Task.FromResult(GearResult.Fail(GearStatus.Unavailable, item, e.Message, false)); }
        if (gear == null) return Task.FromResult(GearResult.Fail(GearStatus.Stale, item, "The gear item has gone or changed.", false));
        if (!gear.HasEnhancementSlots)
            return Task.FromResult(GearResult.Fail(GearStatus.NotGear, item, "This item has no enhancement slots.", false));
        var result = ApplyPerks(t, gear, stamp, changes, names, catalog, keeper, Services.CallerOwner, prepare);
        if (result is { Ok: true, Changed: GearChanges.Perks, Before: { } before, After: { } after })
        {
            var origin = mod?.Info.Id ?? "kiln";
            // The server's record of the change. The game's own enhancement rows read the item type: a vanilla client never
            // shows a per-copy perk. A Kiln client on a measured build shows it in those rows (ui.tooltip.perks); elsewhere
            // the tooltip's "This item · Perk N replaced by ..." line names it.
            if (PerkChangeLine(before, after, origin) is { } line)
                Backend.Current.Log(0, LogLevel.Info, line);
            GearEvents.Changed(gear.Item, before, after, GearChangeSource.Code, origin);
        }
        return Task.FromResult(result);
    }

    /// <summary>The one kiln.log line of a confirmed perk change: the item copy (type id and entity), then each slot that
    /// differs (its index as <c>Items.SetPerk</c> counts, 0 through 4) with the perk it has now (<c>none</c> when
    /// suppressed; a slot given back to its type says so). Null when no slot differs. Pure.</summary>
    internal static string? PerkChangeLine(GearState before, GearState after, string origin)
    {
        var slots = new List<string>();
        for (int i = 0; i < Math.Min(before.Perks.Count, after.Perks.Count); ++i)
        {
            var was = before.Perks[i];
            var now = after.Perks[i];
            if (was.PerkName == now.PerkName && was.IsOverridden == now.IsOverridden) continue;
            var perk = now.PerkName ?? "unknown";
            slots.Add(now.IsOverridden ? $"slot {i} -> {perk}" : $"slot {i} -> {perk} (the item type's own)");
        }
        if (slots.Count == 0) return null;
        return $"kiln.items: perk change on item {after.Item} by {origin}: {string.Join(", ", slots)}";
    }

    // One read-modify-write on the server tick. Capture all names before the native write, then confirm
    // its live state. If persistence refuses, restore the previous override mask and ids immediately.
    internal static GearResult ApplyPerks(ItemsNative.TableWithPerkSlots* t, GearState gear, uint stamp,
        uint changes, string?[] names, IPerkCatalog catalog, IPerkKeeper keeper, ulong owner, Func<string?>? prepare = null)
    {
        var item = gear.Item;
        if (names.Length != MaxEnhancements || changes >= (1u << MaxEnhancements))
            throw new ArgumentException("Expected exactly five perk slots.", nameof(names));
        if (!keeper.Available || !CanApplyPerks(t, catalog))
            return GearResult.Fail(GearStatus.Unavailable, item,
                "Individual perk overrides need the server's perk effects, the perk catalog and item data.", false);
        var read = ReadPerkState(t, item, stamp, out var current);
        if (read != GearStatus.Done)
            return GearResult.Fail(read, item, read == GearStatus.Stale
                ? "The gear item has gone or changed." : "The server cannot read this item's perks.", false);
        var before = WithPerks(gear, current, catalog);
        GearResult Failed(string why, GearStatus status = GearStatus.Refused) =>
            new(status, item, before, status == GearStatus.Stale ? null : before, GearChanges.None, why, 0, false);
        var next = current;
        string?[] desired;
        bool kept;
        try
        {
            var have = keeper.Of(item);
            if (have != null && have.Length != MaxEnhancements) return Failed("The saved perk choices cannot be read.");
            // Register a numeric perk variant only for a live, stamped copy with usable storage.
            // A deferred definition must leave both the native mask and the saved choices alone.
            if (prepare?.Invoke() is { } error) return Failed(error);
            desired = have == null ? new string?[MaxEnhancements] : (string?[])have.Clone();
            for (int i = 0; changes != 0 && i < desired.Length; ++i)
            {
                if ((changes & (1u << i)) != 0) desired[i] = names[i];
                else if (desired[i] == null && before.Perks[i].IsOverridden)
                {
                    if (before.Perks[i].PerkName is not { } oldName) return Failed($"Cannot identify the current perk in slot {i}.");
                    desired[i] = oldName;
                }
            }
            if (!PlanPerks(catalog, changes, desired, ref next, out var missing)) return Failed($"Unknown perk '{missing}'.");
            kept = Array.Exists(desired, static name => name != null);
            if (SameOverrides(current, next))
            {
                // A persistence-only repair is not another live change and must not post an event.
                if ((have == null ? kept : !have.SequenceEqual(desired)) && !keeper.Store(item, kept ? desired : null))
                    return Failed("The item cannot keep its perk choices through saves.");
                return new(GearStatus.Done, item, before, before, GearChanges.None, "", 0, false) { Kept = kept };
            }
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
            var confirmation = ReadPerkState(t, item, stamp, out var actual);
            if (confirmation == GearStatus.Stale) return Failed("The item changed during the write.", GearStatus.Stale);
            if (confirmation != GearStatus.Done || !SameOverrides(next, actual))
                reason = "The server did not confirm its perk changes.";
            else
            {
                var after = WithPerks(gear, actual, catalog);
                if (keeper.Store(item, kept ? desired : null))
                    return new(GearStatus.Done, item, before, after, GearChanges.Perks, "", 0, false) { Kept = kept };
                reason = "The item cannot keep its perk choices through saves.";
            }
        }
        catch (Exception e) { reason = $"Cannot keep the perk choices. {e.Message}"; }
        if (t->WritePerkSlots(owner, &current) != ItemsNative.Ok ||
            !ReadPerks(t, item, stamp, out var restored) || !SameOverrides(current, restored))
        {
            var message = reason + " The game could not restore the previous choices. Check this item.";
            Backend.Current.Log(0, LogLevel.Error, message);
            return new(GearStatus.Unavailable, item, before, null, GearChanges.None, message, 0, false);
        }
        return Failed(reason);
    }
}

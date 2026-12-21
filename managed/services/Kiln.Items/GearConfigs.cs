// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

// The item-data key lives in Blocks, beside the keeper for the five enhancement choices.
internal interface IConfigKeeper
{
    bool Available { get; }
    IReadOnlyDictionary<uint, double>? Of(ItemInstanceRef item);
    bool Store(ItemInstanceRef item, IReadOnlyDictionary<uint, double> values);
}

internal static unsafe class ConfigNative
{
    internal const int Capacity = 128;
    internal const uint BuffDuration = 0xbee6d4a9;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Entry
    {
        internal uint Id, Kind; // little endian: kind byte and three zero reserved bytes
        internal long Raw;
    }

    [InlineArray(Capacity)]
    internal struct Entries { private Entry _first; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        internal uint Size, Entity, Stamp, Item, Count, Revision;
        internal Entries Values;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal ItemsNative.TableWithPerkSlots Prefix;
        internal delegate* unmanaged[Cdecl]<uint, uint, State*, int> Read;
        internal delegate* unmanaged[Cdecl]<ulong, State*, int> Write;
    }

    internal static Table* Get(ItemsNative.Table* t)
    {
        if (t == null || t->Header.Version < 9 || t->Header.Size < sizeof(Table)) return null;
        var table = (Table*)t;
        return table->Read != null && table->Write != null ? table : null;
    }

    internal static bool Valid(uint id, double value) => id != 0 && double.IsFinite(value) &&
        (id == BuffDuration ? value >= 0 && value * 1e9 < 9223372036854775808d : Math.Abs(value) <= float.MaxValue);

    internal static bool Valid(IReadOnlyDictionary<uint, double>? values) =>
        values is { Count: <= Capacity } && values.All(pair => Valid(pair.Key, pair.Value));

    internal static bool Same(IReadOnlyDictionary<uint, double>? a, IReadOnlyDictionary<uint, double> b) =>
        (a?.Count ?? 0) == b.Count && (a == null || a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value));

    internal static GearStatus Snapshot(Table* table, ItemInstanceRef item, uint stamp, out State state,
        out IReadOnlyDictionary<uint, double> values)
    {
        values = ReadOnlyDictionary<uint, double>.Empty;
        state = default;
        if (table == null) return GearStatus.Unavailable;
        if (item.IsNone || stamp == 0 || EquipmentSetRules.StampOf(item) != stamp) return GearStatus.Stale;
        State current = new() { Size = (uint)sizeof(State) };
        var result = table->Read(item.Entity.Id.Value, stamp, &current);
        if (result == ItemsNative.NotFound) return GearStatus.Stale;
        if (result != ItemsNative.Ok || current.Size != sizeof(State) || current.Count > Capacity) return GearStatus.Unavailable;
        if (current.Entity != item.Entity.Id.Value || current.Stamp != stamp || current.Item == 0 ||
            current.Item != item.Item.Value) return GearStatus.Stale;
        if (current.Count != 0)
        {
            var map = new Dictionary<uint, double>();
            for (var i = 0; i < current.Count; i++)
            {
                var e = current.Values[i];
                // Never replace typed overrides written by a different native provider with inferred types.
                var value = BitConverter.Int64BitsToDouble(e.Raw);
                if (e.Kind != 6 || !Valid(e.Id, value) || !map.TryAdd(e.Id, value)) return GearStatus.Unavailable;
            }
            values = new ReadOnlyDictionary<uint, double>(map);
        }
        state = current;
        return GearStatus.Done;
    }

    private static State Plan(State current, IReadOnlyDictionary<uint, double> values)
    {
        current.Count = 0;
        current.Values = default;
        foreach (var (key, value) in values)
            current.Values[(int)current.Count++] = new Entry { Id = key, Kind = 6, Raw = BitConverter.DoubleToInt64Bits(value) };
        return current;
    }

    internal static bool Restore(Table* table, ItemInstanceRef item, IReadOnlyDictionary<uint, double> saved)
    {
        var stamp = EquipmentSetRules.StampOf(item);
        if (!Valid(saved) || saved.Count == 0 ||
            Snapshot(table, item, stamp, out var current, out var live) != GearStatus.Done) return false;
        if (Same(saved, live)) return true;
        var next = Plan(current, saved);
        return table->Write(0, &next) == ItemsNative.Ok &&
            Snapshot(table, item, stamp, out _, out var actual) == GearStatus.Done && Same(saved, actual);
    }

    internal static GearResult Apply(Table* table, GearState gear, uint stamp, IReadOnlyDictionary<uint, double?> changes,
        IConfigKeeper keeper, ulong owner)
    {
        var item = gear.Item;
        if (table == null || !keeper.Available || table->Write(0, null) != ItemsNative.Ok)
            return GearResult.Fail(GearStatus.Unavailable, item, "Item config effects or item data are unavailable.", false);
        var read = Snapshot(table, item, stamp, out var current, out var live);
        if (read != GearStatus.Done) return GearResult.Fail(read, item, "Cannot confirm this item's configs.", false);
        var before = gear with { ConfigOverrides = live };
        GearResult Fail(string why, GearStatus status = GearStatus.Refused) =>
            new(status, item, before, status == GearStatus.Stale ? null : before, GearChanges.None, why, 0, false);
        IReadOnlyDictionary<uint, double> desired;
        try
        {
            var saved = keeper.Of(item);
            if (saved != null && !Valid(saved)) return Fail("Cannot read the saved item configs.");
            // A reattached item can be edited before its first restore pass. Keep the other saved choices.
            var patch = new Dictionary<uint, double>(saved ?? live);
            foreach (var (id, value) in changes)
            {
                if (id == 0 || value is double n && !Valid(id, n)) return Fail("Invalid item config or value.", GearStatus.OutOfRange);
                if (value.HasValue) patch[id] = value.Value;
                else patch.Remove(id);
            }
            if (patch.Count > Capacity) return Fail($"One item can hold {Capacity} config overrides.", GearStatus.OutOfRange);
            desired = new ReadOnlyDictionary<uint, double>(patch);
            if (Same(live, desired))
            {
                if (!Same(saved, desired) && !keeper.Store(item, desired)) return Fail("Cannot keep the item configs through saves.");
                return new(GearStatus.Done, item, before, before, GearChanges.None, "", 0, false) { Kept = desired.Count != 0 };
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            return Fail(e.Message, GearStatus.Unavailable);
        }
        var next = Plan(current, desired);
        var rc = table->Write(owner, &next);
        if (rc != ItemsNative.Ok) return Fail($"The server refused the item configs ({rc}).", rc switch
        {
            ItemsNative.NotFound => GearStatus.Stale,
            ItemsNative.Unavailable => GearStatus.Unavailable,
            _ => GearStatus.Refused,
        });
        string reason;
        try
        {
            var check = Snapshot(table, item, stamp, out _, out var actual);
            if (check == GearStatus.Stale) return Fail("The item changed during the write.", GearStatus.Stale);
            if (check != GearStatus.Done || !Same(desired, actual)) reason = "The server did not confirm its config changes.";
            else if (!keeper.Store(item, desired)) reason = "Cannot keep the item configs through saves.";
            else return new(GearStatus.Done, item, before, before with { ConfigOverrides = actual }, GearChanges.Configs, "", 0, false)
                { Kept = desired.Count != 0 };
        }
        catch (Exception e) { reason = $"Cannot keep the item configs. {e.Message}"; }
        if (table->Write(owner, &current) == ItemsNative.Ok &&
            Snapshot(table, item, stamp, out _, out var restored) == GearStatus.Done && Same(live, restored)) return Fail(reason);
        var error = reason + " Cannot confirm rollback. Check this item.";
        Backend.Current.Log(0, LogLevel.Error, error);
        return new(GearStatus.Unavailable, item, before, null, GearChanges.None, error, 0, false);
    }
}

public static unsafe partial class Items
{
    internal static IConfigKeeper? ConfigKeeper { get; set; }

    /// <summary>True when the server can keep per-copy numeric impact configs. Each copy needs a current stamp.</summary>
    [ServerOnly, TickThreadOnly]
    public static bool ConfigWriteAvailable
    {
        get
        {
            Services.RequireTickThread("Items.ConfigWriteAvailable");
            var table = ConfigNative.Get(T);
            return table != null && ((ItemsNative.TableV8*)table)->GearRead != null && Can(Caps.Gear) &&
                GearReadAvailable && ConfigKeeper is { Available: true } &&
                table->Write(0, null) == ItemsNative.Ok;
        }
    }

    internal static bool RestoreConfigs(ItemInstanceRef item, IReadOnlyDictionary<uint, double> values) =>
        ConfigNative.Restore(ConfigNative.Get(T), item, values);

    /// <summary>Set or remove one numeric game impact config on a stamped copy. Use game units
    /// (seconds for time, a fraction for shares). Null restores the type default. See <see cref="SetItemConfigs"/>.</summary>
    [ServerOnly, TickThreadOnly]
    public static Task<GearResult> SetItemConfig(ItemInstanceRef item, uint configId, double? value) =>
        SetItemConfigs(item, new Dictionary<uint, double?> { [configId] = value });

    /// <summary>Patch one stamped item's impact configs together. The keys are game config IDs. Null removes
    /// a choice and zero supplies zero. Only matching numeric variables of a program the game actually starts
    /// consume these settings. A successful write confirms the overrides and storage, independent of activation.</summary>
    [ServerOnly, TickThreadOnly]
    public static Task<GearResult> SetItemConfigs(ItemInstanceRef item, IReadOnlyDictionary<uint, double?> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Services.RequireTickThread("Items.SetItemConfigs");
        var stamp = StampOf(item, nameof(item));
        var mod = ModContext.CurrentMod;
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        // A mod's dictionary can run arbitrary code during enumeration, including
        // another edit. Resolve it before reading the copy or its saved choices.
        var patch = new Dictionary<uint, double?>(changes);
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        var table = ConfigNative.Get(T);
        if (table == null || ((ItemsNative.TableV8*)table)->GearRead == null || ConfigKeeper is not { } keeper)
            return Task.FromResult(GearResult.Fail(GearStatus.Unavailable, item, "Item configs require gear reads and item data.", false));
        GearState? gear;
        try { gear = GearOf(item); }
        catch (KilnUnavailableException e) { return Task.FromResult(GearResult.Fail(GearStatus.Unavailable, item, e.Message, false)); }
        if (gear == null) return Task.FromResult(GearResult.Fail(GearStatus.Stale, item, "The item has gone or changed.", false));
        var result = ConfigNative.Apply(table, gear, stamp, patch, keeper, Services.CallerOwner);
        if (result is { Ok: true, Changed: GearChanges.Configs, Before: { } before, After: { } after })
            GearEvents.Changed(gear.Item, before, after, GearChangeSource.Code, mod?.Info.Id ?? "kiln");
        return Task.FromResult(result);
    }

    /// <summary>Set the base buff duration in seconds for subsequent uses of a stamped item: a copy with an item entity (gear, an
    /// eternal spell). The game still applies its own modifiers. Null restores the default. This does not change an already
    /// running buff. An ordinary food stack has no item entity, so its portions cannot get a time of their own: a food's time
    /// changes per kind, with the items registry's <c>buff.duration</c>.</summary>
    /// <seealso cref="GearState.BuffDuration"/>
    [ServerOnly, TickThreadOnly]
    public static Task<GearResult> SetBuffDuration(ItemInstanceRef item, double? seconds) =>
        SetItemConfig(item, ConfigNative.BuffDuration, seconds);
}

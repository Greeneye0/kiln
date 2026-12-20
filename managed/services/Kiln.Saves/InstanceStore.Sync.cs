// SPDX-License-Identifier: MIT
// What the sync of instance data (InstanceSync.cs) reads from the store: which declared keys travel, and what an item's
// values of those keys are as JSON now; and the door through which the client side's events enter the store's event queue.
// Nothing here changes a record or a place.
namespace Kiln;

internal sealed partial class InstanceStore
{
    private readonly Dictionary<(string, string), InstanceKeyInfo?> _syncKeyCache = new();

    /// <summary>One value that may travel: the item, whose key it is, and its JSON now.</summary>
    internal readonly record struct SyncedValue(LiveItem Item, InstanceKeyInfo Key, string Json);

    /// <summary>True when a loaded mod has declared a key that travels (the sync has nothing to do otherwise).</summary>
    internal bool HasSyncedKeys
    {
        get
        {
            foreach (var (context, map) in _keys)
            {
                if (!context.Alive) continue;
                foreach (var k in map.Values)
                    if (k.Sync != InstanceSync.None) return true;
            }
            return false;
        }
    }

    /// <summary>The declared key <paramref name="name"/> of the loaded mod <paramref name="mod"/>; null when that mod is
    /// not loaded or has not declared it (its values then travel to nobody).</summary>
    internal InstanceKeyInfo? KeyOf(string mod, string name)
    {
        foreach (var (context, map) in _keys)
            if (context.Alive && context.Info.Id == mod && map.TryGetValue(name, out var info)) return info;
        return null;
    }

    /// <summary>A copy in this game changed (the client side of the sync): its event goes out through the store's own queue,
    /// as the store's events do. While a pass or a delivery runs it waits behind the events already waiting; otherwise it
    /// is delivered now. Tick thread.</summary>
    internal void PostSynced(InstanceDataSyncedEvent ev) => Post(ev);

    private InstanceKeyInfo? SyncKey(LiveItem live, string mod, string name, InstanceSlot slot)
    {
        if (!_syncKeyCache.TryGetValue((mod, name), out var info)) _syncKeyCache[(mod, name)] = info = KeyOf(mod, name);
        if (info is null || info.Sync == InstanceSync.None || !slot.ScopeOf(info) ||
            (info.Items is { } allowed && !allowed.Contains(live.Fields.Item)) ||
            (slot.Carried && CarriedSync.PendingReason(live.Place.Holder, this) is not null)) return null;
        return info;
    }

    private string? SyncJson(LiveItem live, InstanceKeyInfo info, string mod, string name, InstanceSlot slot, long pass)
    {
        var dueSafety = slot.Value is not null && slot.ExternallyExposed && pass - slot.LastSyncPass >= ExposedSafetySweepPasses;
        if (!slot.NeedsSerialize && !dueSafety) return slot.Json;
        var json = Serialize(slot, _owner.JsonFor(info.Mod), mod, name, live.RecordId, force: dueSafety);
        slot.LastSyncPass = pass;
        return json;
    }

    /// <summary>Every value of a key that travels, on the items of this session, with its cached JSON (re-serializing only
    /// slots whose live object was dirtied since the last serialization, or externally-exposed slots due for their periodic
    /// safety re-check). Tick thread.</summary>
    internal List<SyncedValue> SyncedValues()
    {
        var list = new List<SyncedValue>();
        if (_live.Count == 0 || !HasSyncedKeys) return list;
        var pass = ++_syncPass;
        _syncKeyCache.Clear();
        try
        {
            foreach (var live in _live.Values)
                foreach (var (mod, slots) in live.Values.ByMod)
                    foreach (var (name, slot) in slots)
                    {
                        if (SyncKey(live, mod, name, slot) is not { } info) continue;
                        var json = SyncJson(live, info, mod, name, slot, pass);
                        if (json is null or "null") continue;
                        list.Add(new SyncedValue(live, info, json));
                    }
        }
        finally
        {
            _syncKeyCache.Clear();
        }
        return list;
    }

    /// <summary>Populates <paramref name="byItem"/> using pooled lists so unchanged sync passes allocate nothing. Tick thread.</summary>
    internal void FillSyncedValues(Dictionary<LiveItem, List<SyncedValue>> byItem, Stack<List<SyncedValue>> listPool)
    {
        if (_live.Count == 0 || !HasSyncedKeys) return;
        var pass = ++_syncPass;
        _syncKeyCache.Clear();
        try
        {
            foreach (var live in _live.Values)
            {
                List<SyncedValue>? list = null;
                foreach (var (mod, slots) in live.Values.ByMod)
                    foreach (var (name, slot) in slots)
                    {
                        if (SyncKey(live, mod, name, slot) is not { } info) continue;
                        var json = SyncJson(live, info, mod, name, slot, pass);
                        if (json is null or "null") continue;
                        if (list is null)
                        {
                            list = listPool.Count > 0 ? listPool.Pop() : [];
                            byItem[live] = list;
                        }
                        list.Add(new SyncedValue(live, info, json));
                    }
            }
        }
        finally
        {
            _syncKeyCache.Clear();
        }
    }
}

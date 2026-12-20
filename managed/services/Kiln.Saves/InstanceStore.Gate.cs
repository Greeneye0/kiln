// SPDX-License-Identifier: MIT
// The Gate's item keys (G8p; GateKeys.cs, docs/kiln/services/saves.md "The Gate's records"): a saved itemState record names
// its item by the item's instance record, "i:<record id>", the identity InstanceData already gives an item and finds again
// after a load (holder, flat slot, the fingerprint of its save record; never a guess). The Gate's mark on the item is one
// value of Kiln's own owner kiln:gate, key "key" (a synthetic context: no mod id has a ':'), declared by Kiln.Saves when the
// Gate first names an item and at a load whose data has marks. So the mark rides the bundles instances/kiln:gate and
// character-instances/<character>/kiln:gate of the same generation as every mod's item data, beside it, never inside it,
// and is kept, matched, set aside and dropped by the same rules. InstanceData's events never name it (no mod's handler sees
// Kiln's mark). Tick thread.
namespace Kiln;

internal sealed partial class InstanceStore
{
    /// <summary>The mark's value: no members (its JSON is <c>{}</c>); the record id is what the Gate keeps.</summary>
    internal sealed class GateMark;

    private static ModContext? _gateContext;
    private InstanceKeyInfo? _gateKey;

    private static ModContext GateContext => _gateContext ??= HostAccess.CreateContext(
        new ModInfo(GateOwner, "Kiln Gate", "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);

    /// <summary>The mark's key, declared once per store session (a test kit's next session declares it again).</summary>
    internal InstanceKeyInfo GateKey
    {
        get
        {
            if (_gateKey is null || !IsDeclared(_gateKey)) _gateKey = Declare<GateMark>(GateContext, GateKeyName, new InstanceKeyOptions()).Info;
            return _gateKey;
        }
    }

    /// <summary>InstanceData's events go to mods only for mods' values, never for Kiln's own owners: the Gate's mark
    /// (kiln:gate), Kiln.Visuals' item colours (kiln:visuals, since 0.2.0-dev.32.35), Kiln's item ids (kiln:uid,
    /// InstanceStore.Uid.cs), and a paid change's intent (kiln:paid, InstanceStore.Paid.cs). Their names have a ':',
    /// which no mod id has (Manifest.IdPattern).</summary>
    internal static bool Told(string mod) =>
        !mod.Contains(':') && !KilnOwned(mod) && !string.Equals(mod, PaidOwner, StringComparison.Ordinal);

    /// <summary>The instance record id of a live item, its mark made (the Gate stages a record of it); null when it has no
    /// saved identity now: a stale ref, no item instances in this process, an item in no holder a save keeps (the record
    /// stays the session's).</summary>
    internal string? GateRecordOf(ItemInstanceRef item)
    {
        if (item.IsNone || !item.Entity.HasSerial || _world is null) return null;
        LiveItem? live;
        try
        {
            live = Lookup(item, null, create: true);
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException)
        {
            return null;
        }
        if (live is null) return null;
        var h = live.Holder;
        if (h.Kind == HolderKind.World || (h.Kind == HolderKind.Player && !h.Character.IsNone && !h.Character.IsAccountOnly))
        {
            SlotOf(live, GateKey, create: true)!.Json ??= "{}";
            return live.RecordId;
        }
        if (live.Values.IsEmpty)  // made for the mark alone: nothing to keep
        {
            _live.Remove(live.Ref.Entity.Id.Value);
            Unfollow(live);
        }
        return null;
    }

    /// <summary>Where a record id is now (GateKeys.Match).</summary>
    internal enum GateFound
    {
        /// <summary>A live item carries it.</summary>
        Live,
        /// <summary>Its item went from a player's inventory this step: destroyed or the player leaving, not decided yet.</summary>
        Deciding,
        /// <summary>A saved record that waits for its item (its holder not found yet, or its player not in game).</summary>
        Waiting,
        /// <summary>A saved record set aside: which item it is was not certain.</summary>
        Aside,
    }

    /// <summary>One record id's place: its item now (Live), and a waiting record's holder.</summary>
    internal readonly record struct GatePlace(GateFound Found, ItemInstanceRef Item, HolderKey Holder, bool CannotLook);

    /// <summary>Every record id of this store, where it is now (by id, any case): one pass over the live items, the items
    /// being decided and the holders' records. GateKeys keeps it until the next pump, load or staging.</summary>
    internal Dictionary<string, GatePlace> GateIndex()
    {
        var map = new Dictionary<string, GatePlace>(StringComparer.OrdinalIgnoreCase);
        var cannot = _world is not { } w || !Looks(w);
        foreach (var h in _holders)
            foreach (var r in h.Records)
                map[r.Id] = new GatePlace(r.Aside ? GateFound.Aside : GateFound.Waiting, ItemInstanceRef.None, h.Key, cannot || h.FindUnavailable);
        foreach (var p in _pending) map[p.Item.RecordId] = new GatePlace(GateFound.Deciding, p.Item.Ref, HolderKey.OfCharacter(p.Character), cannot);
        foreach (var l in _live.Values) map[l.RecordId] = new GatePlace(GateFound.Live, l.Ref, default, false);
        return map;
    }

    private static bool Looks(IInstanceWorld w)
    {
        try
        {
            w.Require();
            return true;
        }
        catch (KilnUnavailableException)
        {
            return false;
        }
    }

    // ---- items a player carried away, or a holder's area unload took (review of G8p) ----
    // A player's leave takes the item entities with it (the item binder answers GONE for their keys), as an area's unload
    // takes a chest's; the store keeps their records waiting for the character or the holder, and the Gate asks it about
    // such keys (gate_host.h set_away): while a record waits,
    // the key is away, its holds stay armed and are saved under the record. When the record attaches to the item's new
    // entity (the player is back), the Gate's cells of the old key move to the new one at once (GateRecords.Retarget: the
    // Gate's next turn moves them before it checks a hold, so the old key is never taken for gone in between).
    private readonly Dictionary<EntityRef, string> _departed = new();        // a ref the item had -> its record id
    private readonly Dictionary<string, EntityRef> _departedRefs = new(StringComparer.OrdinalIgnoreCase);  // and back
    private readonly HashSet<string> _departedMarked = new(StringComparer.OrdinalIgnoreCase);  // its record has Kiln's mark: asked
                                                                                                // again per check, O(1)

    /// <summary>The item's going is not decided, or its record waits for its player: remembered under the ref it had.</summary>
    private void Departed(LiveItem live)
    {
        _departedMarked.Remove(live.RecordId);
        if (_departedRefs.Remove(live.RecordId, out var was)) _departed.Remove(was);
        _departed[live.Ref.Entity] = live.RecordId;
        _departedRefs[live.RecordId] = live.Ref.Entity;
    }

    /// <summary>A record came back onto a live item (its holder matched it, or a claim): the Gate's cells of the ref it had
    /// move to the item's ref now, when the record carries Kiln's mark (the Gate saved or asked about it).</summary>
    private void Returned(string record, InstanceValues values, ItemInstanceRef now)
    {
        _departedMarked.Remove(record);
        if (!_departedRefs.Remove(record, out var was)) return;
        _departed.Remove(was);
        if (was != now.Entity && values.ByMod.ContainsKey(GateOwner)) GateRecords.Retarget(new ItemInstanceRef(was, now.Item), now);
    }

    /// <summary>A record's item is gone for good (destroyed, dropped): its old ref names nothing any more.</summary>
    private void Forgotten(string record)
    {
        _departedMarked.Remove(record);
        if (_departedRefs.Remove(record, out var was)) _departed.Remove(was);
    }

    /// <summary>Asked by the Gate about an item key its binder says names nothing now: true while the store keeps the item
    /// waiting (its going not decided yet: destroyed, its player leaving, its holder's area unloading; or its record waits for
    /// its player or its holder), then its values carry Kiln's mark; false for anything else (destroyed, unknown). Tick
    /// thread; it calls nothing of the Gate.</summary>
    internal bool GateAway(ItemInstanceRef item)
    {
        if (item.IsNone) return false;
        if (LiveOf(item) is { } live)  // gone from the game, not seen by the store yet: decided once its follower notices
        {
            var keeps = live.Holder.Kind == HolderKind.World ||
                        (live.Holder.Kind == HolderKind.Player && !live.Holder.Character.IsNone && !live.Holder.Character.IsAccountOnly);
            if (!keeps) return false;
            Mark(live.Values);
            return true;
        }
        if (!_departed.TryGetValue(item.Entity, out var record)) return false;
        if (_departedMarked.Contains(record)) return true;  // still waiting: a record that goes is forgotten at once or by the tick
        if (WaitingValues(record) is { } values)
        {
            Mark(values);
            _departedMarked.Add(record);
            return true;
        }
        Forgotten(record);
        return false;
    }

    /// <summary>The record id of an item key the store keeps waiting (<see cref="GateAway"/>), its mark made; null when it
    /// is not one.</summary>
    internal string? GateRecordAway(ItemInstanceRef item)
    {
        if (item.IsNone || !_departed.TryGetValue(item.Entity, out var record) || WaitingValues(record) is not { } values) return null;
        Mark(values);
        return record;
    }

    /// <summary>The values of a record that waits: an item being decided, or a holder's waiting or set-aside record.</summary>
    private InstanceValues? WaitingValues(string record)
    {
        foreach (var p in _pending)
            if (string.Equals(p.Item.RecordId, record, StringComparison.OrdinalIgnoreCase)) return p.Item.Values;
        return FindRecord(record) is { } at ? at.Record.Values : null;
    }

    private void Mark(InstanceValues values)
    {
        var key = GateKey;
        if (!values.ByMod.TryGetValue(key.ModId, out var keys))
            values.ByMod[key.ModId] = keys = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
        if (!keys.TryGetValue(key.Name, out var slot)) keys[key.Name] = slot = InstanceSlot.For(key);
        slot.Json ??= "{}";
    }

    /// <summary>The tick: refs whose record no longer waits anywhere (dropped, discarded) are forgotten.</summary>
    private void PruneDeparted()
    {
        if (_departedRefs.Count == 0) return;
        var waiting = new HashSet<string>(_pending.Select(p => p.Item.RecordId), StringComparer.OrdinalIgnoreCase);
        foreach (var h in _holders)
            foreach (var r in h.Records)
                waiting.Add(r.Id);
        foreach (var record in _departedRefs.Keys.Where(r => !waiting.Contains(r)).ToList()) Forgotten(record);
    }

    /// <summary>The Gate's staging runs as one of the store's passes: what an item read there finds out (a holder matched
    /// for the first time) is told to the mods after it, never inside the core's call.</summary>
    internal void BeginGateStage() => BeginPass();

    /// <summary>The Gate's staging is over: marks on live items whose record id is not in <paramref name="keep"/> go (the
    /// Gate has no record of them any more), with the item data made for the mark alone; then the pass's events.</summary>
    internal void EndGateStage(IReadOnlySet<string> keep)
    {
        try
        {
            if (_gateKey is { } key)
                foreach (var l in _live.Values.ToList())
                    if (!keep.Contains(l.RecordId) && SlotOf(l, key, create: false) is not null)
                        Remove(l, key);
        }
        finally
        {
            EndPass();
        }
    }
}

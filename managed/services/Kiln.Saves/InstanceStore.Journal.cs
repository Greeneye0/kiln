// SPDX-License-Identifier: MIT
// Build knows exactly which removed item a give recreates. Carry its values explicitly, never by relaxing save matching.
using System.Text.Json;

namespace Kiln;

internal sealed record JournalInstanceData(InstanceStore Store, int Session, ItemInstanceRef Source, string RecordId,
    IReadOnlyList<(string Mod, string Key, string? Json, bool Session, bool Carried)> Values, IReadOnlyList<string> Why);

internal sealed partial class InstanceStore
{
    // JSON only: history must not keep a mod's live objects or its load context alive after unload.
    internal JournalInstanceData? CaptureJournal(ItemInstanceRef item)
    {
        if (item.IsNone) return null;
        var live = LiveOf(item);
        // A removal may precede the matcher's first tick after a load or a holder streaming back in. Resolve its
        // waiting records by the usual strict rules, without requiring game reads for tracked data or an empty store.
        if (live is null && _world is not null && _holders.Any(h => h.Records.Count > 0))
            live = Lookup(item, null, create: false);
        if (live is null || live.Values.IsEmpty) return null;
        var values = new List<(string Mod, string Key, string? Json, bool Session, bool Carried)>();
        var why = new List<string>();
        foreach (var (mod, keys) in live.Values.ByMod)
        {
            var context = _keys.Keys.FirstOrDefault(m => m.Info.Id == mod);
            var options = context is null ? null : _owner.JsonFor(context);
            foreach (var (key, slot) in keys)
            {
                var json = slot.Json;
                try
                {
                    if (slot.Value is not null) json = JsonSerializer.Serialize(slot.Value, slot.Type ?? slot.Value.GetType(), options);
                    if (json is not null && System.Text.Encoding.UTF8.GetByteCount(json) > MaxValueBytes)
                        throw new InvalidOperationException("the value exceeds the instance-data size limit");
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    json = slot.Json;
                    why.Add($"instance data {mod}:{key} could not all be recorded ({e.Message}); its last saved value is kept");
                }
                values.Add((mod, key, json, slot.Session, slot.Carried));
            }
        }
        return new(this, _cleared, item, live.RecordId, values, why);
    }

    // Transfer only to the new stamped identity that Build's give returned. An existing item or newer data always wins.
    internal string? RestoreJournal(JournalInstanceData data, ItemInstanceRef item)
    {
        if (!ReferenceEquals(data.Store, this) || data.Session != _cleared) return "the instance-data world ended";
        if (item.IsNone || item.Item != data.Source.Item) return "the recreated item's stamped identity could not be read";
        var w = RequireWorld();
        if (w.Read(data.Source) is not null) return "the original item still exists";
        if (w.Read(item) is not { } now) return "the recreated item no longer exists";
        var target = LiveOf(item);
        if (target?.RecordId == data.RecordId) return null; // the strict matcher already returned the same record
        if (target is not null && !target.Values.IsEmpty) return "the recreated item already has newer instance data";
        if (_live.TryGetValue(item.Entity.Id.Value, out var stale) && stale != target && stale.RecordId != data.RecordId)
            return "the recreated item's entity still has another tracked record";
        if (_live.Values.Any(l => l.RecordId == data.RecordId && l.Ref != data.Source))
            return "the original instance data is already attached to another item";
        if (UidTakenBy(data.Values, data.Source) is { } uidTaken) return uidTaken;  // a claim put its item id on another item
        var live = new LiveItem
        {
            Ref = item, RecordId = data.RecordId, Place = now.Place, Fields = now.Fields,
            Holder = HolderOf(w, now.Place.Holder), Follow = w.Follow(item),
        };
        foreach (var (mod, key, json, session, carried) in data.Values)
        {
            if (!live.Values.ByMod.TryGetValue(mod, out var keys)) live.Values.ByMod[mod] = keys = new(StringComparer.Ordinal);
            keys[key] = new InstanceSlot { Json = json, Session = session, Carried = carried };
        }
        BeginPass();
        try
        {
            // The tracker may not have noticed destruction yet, or may already have parked the old holder's records.
            // Neither copy may remain available for a later save match after this explicit transfer.
            if (LiveOf(data.Source) is { } source)
            {
                _live.Remove(data.Source.Entity.Id.Value); Unfollow(source); Departed(source);
            }
            if (target is not null) Unfollow(target);
            foreach (var pending in _pending.Where(p => p.Item.RecordId == data.RecordId)) Unfollow(pending.Item);
            _pending.RemoveAll(p => p.Item.RecordId == data.RecordId);
            foreach (var holder in _holders) holder.Records.RemoveAll(r => r.Id == data.RecordId);
            _live[item.Entity.Id.Value] = live;
            if (live.Values.ByMod.ContainsKey(VisualsOwner)) BumpVisualsVersion();
            Returned(data.RecordId, live.Values, item);
            if (UidIn(live.Values) is { } uid)  // its item id is the recreated item's (InstanceStore.Uid.cs)
            {
                _byUid[uid] = item.Entity;
                PostUidRestored(uid, item, InstanceMatch.Claimed, "restored by Build history");
            }
            if (Events.HasSubscribers<InstanceDataRestoredEvent>())
                foreach (var (mod, keys) in live.Values.Parts.Where(p => Told(p.Mod)))
                    foreach (var key in keys)
                        Post(new InstanceDataRestoredEvent(item, mod, key, InstanceMatch.Claimed, "restored by Build history"));
        }
        finally { EndPass(); }
        return null;
    }
}

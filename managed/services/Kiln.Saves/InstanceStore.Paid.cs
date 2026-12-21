// SPDX-License-Identifier: MIT
// Paid changes' intents (kiln#248, since 0.2.0-dev.32.35; PaidChanges.cs): while a paid change's cost runs, its item's
// record carries one value of Kiln's own owner kiln:paid, key = the request id (32 hex digits), JSON = what the change will
// do. So the intent rides the bundles instances/kiln:paid and character-instances/<character>/kiln:paid of the same
// generation as the item's own data and the cost's receipt, is matched, set aside and dropped with the item's record by the
// same rules, and a load finds it again on the item that certainly is the target. InstanceData's events never name it.
// Tick thread.
namespace Kiln;

internal sealed partial class InstanceStore
{
    /// <summary>Kiln's own owner of paid changes' intents: no mod id has a ':'.</summary>
    internal const string PaidOwner = "kiln:paid";

    /// <summary>A save keeps this item's record: it is in a world holder, or in a player's inventory with a character.</summary>
    internal static bool Kept(LiveItem live) =>
        live.Holder.Kind == HolderKind.World || (live.Holder.Kind == HolderKind.Player && !live.Holder.Character.IsNone && !live.Holder.Character.IsAccountOnly);

    /// <summary>Where the values of record <paramref name="id"/> are now: on a live item (with it), on an item a leaving
    /// player took (not live), or in a holder's saved record (waiting or set aside). Null: no item and no record has it.</summary>
    internal (InstanceValues Values, LiveItem? Live)? ValuesOfRecord(string id)
    {
        foreach (var l in _live.Values)
            if (string.Equals(l.RecordId, id, StringComparison.Ordinal)) return (l.Values, l);
        foreach (var p in _pending)
            if (string.Equals(p.Item.RecordId, id, StringComparison.Ordinal)) return (p.Item.Values, null);
        foreach (var h in _holders)
            foreach (var r in h.Records)
                if (string.Equals(r.Id, id, StringComparison.Ordinal)) return (r.Values, null);
        return null;
    }

    /// <summary>Where the values of record <paramref name="id"/> belong to a character: the player holding its live item, the
    /// character a leaving player's item is decided for, or the character whose holder keeps the record. None otherwise.</summary>
    internal CharacterKey CharacterOfRecord(string id)
    {
        foreach (var l in _live.Values)
            if (string.Equals(l.RecordId, id, StringComparison.Ordinal))
                return l.Holder.Kind == HolderKind.Player ? l.Holder.Character : CharacterKey.None;
        foreach (var p in _pending)
            if (string.Equals(p.Item.RecordId, id, StringComparison.Ordinal)) return p.Character;
        foreach (var h in _holders)
            if (h.Key.Kind == HolderKind.Player && h.Records.Any(r => string.Equals(r.Id, id, StringComparison.Ordinal)))
                return h.Key.Character;
        return CharacterKey.None;
    }

    /// <summary>Sets one value's JSON (null: removes it), as the next save writes it, in the scope <paramref name="carried"/>
    /// says (a paid change keeps each key's scope in its intent; one of before 1.0.0 changes World values); a live object a
    /// mod held is let go, the next read makes it again from this JSON.</summary>
    internal static void PutJson(InstanceValues values, string mod, string key, string? json, bool carried = false)
    {
        if (json is null)
        {
            if (values.ByMod.TryGetValue(mod, out var had) && had.Remove(key) && had.Count == 0) values.ByMod.Remove(mod);
            return;
        }
        if (!values.ByMod.TryGetValue(mod, out var keys)) values.ByMod[mod] = keys = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
        if (!keys.TryGetValue(key, out var s)) keys[key] = s = new InstanceSlot();
        s.Json = json;
        s.Value = null;
        s.Type = null;
        s.TooBig = 0;
        s.SerializationFailed = false;
        s.Session = false;
        s.Carried = carried;
    }

    /// <summary>A live item left with no value (a paid change removed its last one, or it was made only for an intent or a
    /// claim that went again): nothing to follow or keep. Given a value again, the same item keeps its record
    /// (<see cref="DropEmptied"/>).</summary>
    internal void DropIfEmpty(LiveItem live)
    {
        if (!live.Values.IsEmpty) return;
        if (!_live.TryGetValue(live.Ref.Entity.Id.Value, out var l) || !ReferenceEquals(l, live)) return;
        DropEmptied(live);
    }
}

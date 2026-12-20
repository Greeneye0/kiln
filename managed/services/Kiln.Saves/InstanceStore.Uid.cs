// SPDX-License-Identifier: MIT
// Kiln's item ids (kiln#247; ItemUid.cs is the mod's face, docs/kiln/modding/inventory.md "An item's own id"): one random
// Guid per item, drawn by Kiln on the server the first time a mod asks for it, never derived from a slot, an entity id or
// a fingerprint. It is one value of Kiln's own owner kiln:uid, key "id" ({"id":"<guid>"}; a synthetic owner: no mod id has
// a ':'), on the item's instance record, as the Gate's mark is (InstanceStore.Gate.cs). So it rides the bundles
// instances/kiln:uid and character-instances/<character>/kiln:uid of the same generation as every mod's item data, beside
// them, and is kept, matched, set aside and dropped by the same rules (holder, flat slot, fingerprint; never a guess).
// Records are never copied, so an item gets an id only by being asked or by its own record. A load, a claim or a Build
// restore that would put an id a live item already carries on a second item leaves it on the first: the second copy is set
// aside (a load), stays in its record (a claim; also while another record waits with the id for its own item) or the
// restore is refused. InstanceData's events never name kiln:uid; the
// id's own events (ItemUidRestoredEvent, ItemUidParkedEvent, ItemUidLostEvent) follow the same moments. Tick thread.
using System.Text.Json;

namespace Kiln;

internal sealed partial class InstanceStore
{
    /// <summary>Kiln's own owner of the items' ids: no mod id has a ':'.</summary>
    internal const string UidOwner = "kiln:uid", UidKeyName = "id";

    /// <summary>The key's declared type; the store keeps the value as JSON only and never makes one.</summary>
    internal sealed class UidMark
    {
        public string? Id { get; set; }
    }

    private static ModContext? _uidContext;
    private InstanceKeyInfo? _uidKey;

    /// <summary>The session's index: an id to the item (entity and stamp) that carries it. Filled where a live item gets an id
    /// (drawn, a match, a claim, a Build restore); checked on every read, so an item that went or lost the id drops out
    /// there. It names the item, never its <see cref="LiveItem"/>: a destroyed item's values (a mod's live objects) are not
    /// kept by it.</summary>
    private readonly Dictionary<Guid, EntityRef> _byUid = new();

    private static ModContext UidContext => _uidContext ??= HostAccess.CreateContext(
        new ModInfo(UidOwner, "Kiln item ids", "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);

    /// <summary>The id's key, declared once per store session (a test kit's next session declares it again).</summary>
    internal InstanceKeyInfo UidKey
    {
        get
        {
            if (_uidKey is null || !IsDeclared(_uidKey)) _uidKey = Declare<UidMark>(UidContext, UidKeyName, new InstanceKeyOptions()).Info;
            return _uidKey;
        }
    }

    /// <summary>Kiln's own owners (the Gate's mark, the item ids): InstanceData's events never name them.</summary>
    internal static bool KilnOwned(string mod) =>
        string.Equals(mod, GateOwner, StringComparison.Ordinal) || string.Equals(mod, UidOwner, StringComparison.Ordinal);

    internal static string UidJson(Guid id) => $"{{\"id\":\"{id:D}\"}}";

    /// <summary>Reads a stored id value; false for none, an empty id or JSON that does not read as one.</summary>
    internal static bool TryReadUid(string? json, out Guid id)
    {
        id = Guid.Empty;
        if (json is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(UidKeyName, out var p) &&
                   p.ValueKind == JsonValueKind.String && Guid.TryParse(p.GetString(), out id) && id != Guid.Empty;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The id a set of values carries; null when it has none or its stored value does not read as one.</summary>
    internal static Guid? UidIn(InstanceValues values) =>
        values.ByMod.TryGetValue(UidOwner, out var keys) && keys.TryGetValue(UidKeyName, out var s) && TryReadUid(s.Json, out var id) ? id : null;

    private static bool HasUidSlot(InstanceValues values) => values.ByMod.TryGetValue(UidOwner, out var keys) && keys.Count > 0;

    /// <summary>The live item that carries <paramref name="id"/> now; null when none does (its item went, waits, is set
    /// aside, or never was).</summary>
    private LiveItem? LiveWithUid(Guid id)
    {
        if (!_byUid.TryGetValue(id, out var at)) return null;
        if (_live.TryGetValue(at.Id.Value, out var now) && now.Ref.Entity == at && UidIn(now.Values) == id) return now;
        _byUid.Remove(id);
        return null;
    }

    /// <summary>The id of a live item; with <paramref name="assign"/>, one drawn now when it has none (a stored value that
    /// does not read as an id is replaced, logged). Null without <paramref name="assign"/> when it has none, or the ref is
    /// stale.</summary>
    /// <exception cref="ArgumentException">A none or stamp-less ref; with <paramref name="assign"/>, a stale one.</exception>
    /// <exception cref="KilnUnavailableException">The item source is off.</exception>
    internal Guid? UidOf(ItemInstanceRef item, bool assign)
    {
        var live = Lookup(item, null, create: assign);
        if (live is null)
        {
            if (assign) throw new ArgumentException($"{item} is stale: the item is gone, or its id belongs to another item now", nameof(item));
            return null;
        }
        if (UidIn(live.Values) is { } have)
        {
            if (LiveWithUid(have) is null) _byUid[have] = live.Ref.Entity;
            return have;
        }
        if (!assign) return null;
        var slot = SlotOf(live, UidKey, create: true)!;
        if (slot.Json is not null)
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: the stored item id of {live.Ref} (record {live.RecordId}) does not read as an id ({slot.Json}); a new one is drawn");
        Guid id;
        do id = Guid.NewGuid();
        while (LiveWithUid(id) is not null);  // 122 random bits: never in practice; the session's live ids are checked anyway
        slot.Json = UidJson(id);
        slot.Value = null;
        slot.Type = null;
        slot.TooBig = 0;
        _byUid[id] = live.Ref.Entity;
        SavesRuntime.Log(LogLevel.Debug, $"Kiln.Saves: item id {id:D} given to {live.Ref} (record {live.RecordId})");
        return id;
    }

    /// <summary>The live item that carries <paramref name="id"/> now (InstanceData.FindUid).</summary>
    internal ItemInstanceRef? FindUid(Guid id) => LiveWithUid(id)?.Ref;

    /// <summary>A record came back onto a live item by a match: its id is that item's now, unless a live item carries that id
    /// already (two records of one id: a damaged or hand-edited save). Then it stays on that item, and this copy is set aside
    /// in the holder as a record of its own (reported <see cref="InstanceLossReason.Ambiguous"/>); the record's other
    /// values stay on the matched item.</summary>
    private void AdoptUid(HolderEntry h, SavedRecord r, LiveItem live, InstanceMatch match, string reason)
    {
        if (UidIn(live.Values) is not { } id) return;
        if (LiveWithUid(id) is { } other && !ReferenceEquals(other, live))
        {
            var keys = live.Values.ByMod[UidOwner];
            live.Values.ByMod.Remove(UidOwner);
            var aside = new SavedRecord
            {
                Id = NewRecordId(), Slot = r.Slot, Fields = r.Fields, Seen = r.Seen, Alt = [.. r.Alt], Aside = true, Since = _owner.Generation,
                Reason = $"its item id is on another item already ({other.Ref}): it stays there, this copy is set aside",
            };
            aside.Values.ByMod[UidOwner] = keys;
            h.Records.Add(aside);
            Lost(aside.Values, r.Fields.Item, ItemInstanceRef.None, InstanceLossReason.Ambiguous, $"{h.Describe} slot {r.Slot}: {aside.Reason}");
            return;
        }
        _byUid[id] = live.Ref.Entity;
        PostUidRestored(id, live.Ref, match, reason);
    }

    /// <summary>Why a claim cannot move the record's id onto the item; null when it can.</summary>
    private string? UidRefusal(SavedRecord r, LiveItem live)
    {
        if (UidIn(r.Values) is not { } id) return "the record's item id does not read as an id";
        if (HasUidSlot(live.Values)) return "the item has an item id of its own already";
        if (LiveWithUid(id) is { } other && !ReferenceEquals(other, live)) return $"the record's item id is on another item now ({other.Ref})";
        return UidWaiting(id, r) is { } waits ? $"the record's item id waits for its own item ({waits})" : null;
    }

    /// <summary>Where another copy of <paramref name="id"/> waits for its item, to come back by itself: an item being decided
    /// (its player leaving) or a waiting record (not set aside) other than <paramref name="except"/>; null when none does.
    /// Such a copy is the certain one (only a damaged save or a copy set aside at a load gives one id two records): a claim
    /// never takes the id from it.</summary>
    private string? UidWaiting(Guid id, SavedRecord except)
    {
        foreach (var p in _pending)
            if (UidIn(p.Item.Values) == id) return $"{p.Item.Ref}, gone from character {p.Character}'s inventory, not decided yet";
        foreach (var h in _holders)
            foreach (var o in h.Records)
                if (!o.Aside && !ReferenceEquals(o, except) && UidIn(o.Values) == id) return $"record {o.Id} in {h.Describe} slot {o.Slot}";
        return null;
    }

    /// <summary>What still holds <paramref name="id"/> once a record's copy of it is dropped (a discard): a live item, an item
    /// being decided, or another record, waiting or set aside; null when nothing does, so the id is gone for good. Only a
    /// damaged or edited save gives one id two records.</summary>
    private string? UidKeptBy(Guid id)
    {
        if (LiveWithUid(id) is { } live) return live.Ref.ToString();
        foreach (var p in _pending)
            if (UidIn(p.Item.Values) == id) return $"{p.Item.Ref}, not decided yet";
        foreach (var h in _holders)
            foreach (var o in h.Records)
                if (UidIn(o.Values) == id) return $"record {o.Id} in {h.Describe} slot {o.Slot}";
        return null;
    }

    /// <summary>A claim moved values of a parked record onto a live item: the record's id goes along when the item has no
    /// id of its own, no other live item carries it and no other record waits with it for its item. Otherwise the id stays
    /// in the record (never two ids on one item, never one id on two items).</summary>
    private bool MoveUid(SavedRecord r, LiveItem live, string detail)
    {
        if (UidRefusal(r, live) is not null) return false;
        var id = UidIn(r.Values)!.Value;
        live.Values.ByMod[UidOwner] = r.Values.ByMod[UidOwner];
        r.Values.ByMod.Remove(UidOwner);
        _byUid[id] = live.Ref.Entity;
        PostUidRestored(id, live.Ref, InstanceMatch.Claimed, detail);
        return true;
    }

    /// <summary>Why a Build restore of these values would give an id a live item already carries; null when it would not.</summary>
    private string? UidTakenBy(IReadOnlyList<(string Mod, string Key, string? Json, bool Session, bool Carried)> values, ItemInstanceRef source)
    {
        foreach (var (mod, key, json, _, _) in values)
            if (mod == UidOwner && key == UidKeyName && TryReadUid(json, out var id) && LiveWithUid(id) is { } other && other.Ref.Entity != source.Entity)
                return $"the item's id is already on another item ({other.Ref})";
        return null;
    }

    /// <summary>The records and items being decided that hold an id, and the id: what <see cref="InstanceData.ParkedUids"/>
    /// lists. A record whose stored id does not read as one is not listed (an admin's claim says so).</summary>
    internal IEnumerable<(HolderEntry? Holder, SavedRecord? Record, LiveItem? Pending, Guid Id)> ParkedUidsOf()
    {
        foreach (var h in _holders)
            foreach (var r in h.Records)
                if (UidIn(r.Values) is { } id) yield return (h, r, null, id);
        foreach (var p in _pending)
            if (UidIn(p.Item.Values) is { } id) yield return (null, null, p.Item, id);
    }

    /// <summary>Whether the record still waits in its holder and still holds <paramref name="id"/> (not claimed, discarded,
    /// matched or dropped since it was listed).</summary>
    internal bool IsUidParked(HolderEntry h, SavedRecord r, Guid id) => IsParked(h, r, UidOwner) && UidIn(r.Values) == id;

    private void PostUidRestored(Guid id, ItemInstanceRef item, InstanceMatch match, string detail)
    {
        if (Events.HasSubscribers<ItemUidRestoredEvent>()) Post(new ItemUidRestoredEvent(new ItemUid(id), item, match, detail));
    }

    private void PostUidParked(HolderEntry h, SavedRecord r, InstanceParkReason reason)
    {
        if (Events.HasSubscribers<ItemUidParkedEvent>() && UidIn(r.Values) is { } id)
            Post(new ItemUidParkedEvent(new ItemUid(id), h.Describe, h.Key.Kind == HolderKind.Player ? h.Key.Character : default, r.Slot, r.Fields.Item, reason, r.Reason));
    }

    private void PostUidLost(InstanceValues values, ItemId item, ItemInstanceRef last, InstanceLossReason reason, string detail)
    {
        if (Events.HasSubscribers<ItemUidLostEvent>() && UidIn(values) is { } id)
            Post(new ItemUidLostEvent(new ItemUid(id), item, last, reason, detail));
    }

    /// <summary>An owner's keys in the admin listing (with <paramref name="session"/>, a session value says so): the id's value
    /// is shown, so an admin can find the record of a mod's id.</summary>
    private static string KeysText(string mod, SortedDictionary<string, InstanceSlot> keys, bool session) =>
        string.Join(", ", keys.Select(k => k.Key + (mod == UidOwner && TryReadUid(k.Value.Json, out var id) ? $"={id:D}" : "") +
                                           (session && k.Value.Session ? " (session)" : "")));
}

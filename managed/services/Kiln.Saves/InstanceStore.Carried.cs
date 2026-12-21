// SPDX-License-Identifier: MIT
// The store's part of item data between worlds (Persist.Carried, CarriedStore.cs and CarriedSync.cs): the carried values of
// one live item entity as a save writes them, and the per-key projection of an accepted snapshot onto a proven live item.
// Only Carried slots are read or changed here: World and Session values on the same item stay as they are, and no
// whole-record attach (with its paid, UID and Gate callbacks) ever runs on travelled data.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal sealed partial class InstanceStore
{
    /// <summary>Only the slots actually frozen for this generation and the stamped item in this character's visit.
    /// A stale or unreadable value never becomes a deletion in a complete snapshot.</summary>
    internal List<(string Mod, string Key, string Json)> CarriedValuesOf(uint entity, CarriedMap map,
        CarriedSync.Visit visit, Dictionary<InstanceSlot, string> frozen)
    {
        var list = new List<(string, string, string)>();
        var live = _live.GetValueOrDefault(entity) ?? _pending.LastOrDefault(p => p.Item.Ref.Entity.Id.Value == entity)?.Item;
        if (live is null) return list;
        var item = map.Pairs.First(p => p.Entity == entity).Item;
        // StageSnapshot refreshes only items with persistent slots. A Session slot can outlive
        // the last carried value on this item, including when that removal needs to travel.
        if (live.Ref.Item.Value != item || live.Fields.Item.Value != item || !live.Ref.Entity.HasSerial ||
            live.Holder.Character != visit.Key || live.Place.Holder != visit.Entity || live.Holder.Visit != visit.Stamp ||
            live.Place.FlatSlot >= PlayerStorageStore.BandBase || (!live.Fresh && !visit.Closed && live.Values.HasPersistent))
            throw new InvalidDataException($"item {entity} no longer matches this character's captured inventory");
        foreach (var (mod, keys) in live.Values.ByMod)
            foreach (var (key, slot) in keys)
            {
                if (!slot.Carried || slot.Session) continue;
                if (mod.Contains(':') || !CharacterSync.ValidModId(mod) || !frozen.TryGetValue(slot, out var text) || text == "null")
                    throw new InvalidDataException($"item {entity}: {mod}:{key} could not be frozen for travel");
                var json = JsonNode.Parse(text)?.ToJsonString() ?? throw new InvalidDataException($"item {entity}: {mod}:{key} is null");
                if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxValueBytes)
                    throw new InvalidDataException($"item {entity}: {mod}:{key} exceeds the carried value size");
                list.Add((mod, key, json));
            }
        return list;
    }

    /// <summary>The Kiln record of the item entity <paramref name="entity"/> as <see cref="CarriedValuesOf"/> reads it (null:
    /// no item with data): which item a snapshot's values were made of, or a taken copy's values went onto.</summary>
    internal string? CarriedRecordOf(uint entity) =>
        (_live.GetValueOrDefault(entity) ?? _pending.LastOrDefault(p => p.Item.Ref.Entity.Id.Value == entity)?.Item)?.RecordId;

    /// <summary>What <paramref name="visit"/>'s items carry now, as this staging froze it, that <paramref name="last"/> does not
    /// hold on the same item, or the other way round (null: the same values on the same items, wherever they lie in the
    /// inventory). The same item is the one the last snapshot was made of (<paramref name="made"/>: its Kiln record by the
    /// snapshot's place), never another with the same value. A value whose record still waits for its item, or was set aside,
    /// is still here: it was not removed (<see cref="TakeRecords"/>).</summary>
    internal string? CarriedSince(CarriedSync.Visit visit, CarriedSnapshot? last, IReadOnlyDictionary<(CarriedPlace, uint), string>? made,
        Dictionary<InstanceSlot, string> frozen)
    {
        var owed = new Owed(last, made);
        foreach (var live in _live.Values.Concat(_pending.Select(p => p.Item)))
        {
            if (live.Holder.Character != visit.Key || live.Holder.Visit != visit.Stamp || live.Place.FlatSlot >= PlayerStorageStore.BandBase) continue;
            foreach (var (mod, key, slot) in CarriedSlots(live.Values))
                if (!frozen.TryGetValue(slot, out var text) || !owed.Take(live.RecordId, live.Fields.Item.Value, mod, key, text))
                    return $"{mod}:{key} on item {live.Fields.Item.Value} is not as that snapshot has it";
        }
        TakeRecords(owed, visit.Key, (_, _, _, slot) => frozen.GetValueOrDefault(slot) ?? slot.Json);
        return owed.Gone;
    }

    /// <summary>A value on the items of <paramref name="character"/>'s <paramref name="join"/> that <paramref name="last"/> does
    /// not hold, or one of <paramref name="last"/> this world no longer has (null: neither). Taking a copy replaces the values
    /// of exactly these items, so this is the last check before that: it needs no mark of a save (no record was kept while the
    /// account had no room for the character, or the save that wrote a change ran while no visit of the character was
    /// decided). A value of the last snapshot is still here only on the item it was made of (<paramref name="made"/>: its
    /// Kiln record by the snapshot's place): one of the join's items, wherever that is now (the player can have dropped it,
    /// or it waits after it was destroyed), or its record of the inventory that waits for it or was set aside. Nothing else
    /// counts: the same item with the same value is another item (extra storage, picked up since the join, a record of an
    /// item that came after the snapshot or one set aside when an earlier copy was taken), and it never hides a removal.
    /// A join item that is not one the snapshot was made of holds no value of it.</summary>
    internal string? CarriedPast(CarriedMap join, CharacterKey character, CarriedSnapshot? last, IReadOnlyDictionary<(CarriedPlace, uint), string>? made)
    {
        var owed = new Owed(last, made);
        var elsewhere = new HashSet<uint>();
        foreach (var pair in join.Pairs)
        {
            if (pair.Entity == 0) continue;
            if (pair.Ambiguous || _live.GetValueOrDefault(pair.Entity) is not { } live ||
                live.Holder.Character != character || live.Place.FlatSlot >= PlayerStorageStore.BandBase)
            {
                elsewhere.Add(pair.Entity);
                continue;
            }
            foreach (var (mod, key, slot) in CarriedSlots(live.Values))
                if (Text(live, mod, key, slot) is not { } text || !owed.Take(live.RecordId, live.Fields.Item.Value, mod, key, text))
                    return $"no snapshot of this world holds {mod}:{key} as it is on item {live.Fields.Item.Value} here";
        }
        foreach (var item in elsewhere.Select(e => _live.GetValueOrDefault(e)).Concat(_pending.Where(p => elsewhere.Contains(p.Item.Ref.Entity.Id.Value)).Select(p => p.Item)))
            if (item is not null)
                foreach (var (mod, key, slot) in CarriedSlots(item.Values))
                    if (Text(item, mod, key, slot) is { } text) owed.Take(item.RecordId, item.Fields.Item.Value, mod, key, text);
        TakeRecords(owed, character, (r, mod, key, slot) => Serialize(slot, KeyOf(mod, key) is { } info ? _owner.JsonFor(info.Mod) : null, mod, key, r.Id));
        return owed.Gone;

        string? Text(LiveItem live, string mod, string key, InstanceSlot slot) =>
            Serialize(slot, KeyOf(mod, key) is { } info ? _owner.JsonFor(info.Mod) : null, mod, key, live.RecordId);
    }

    /// <summary>Takes from <paramref name="owed"/> the carried values of <paramref name="character"/>'s records here that hold
    /// its inventory: those that wait for their item or were set aside. Each counts only for its own item (<see cref="Owed"/>).
    /// A kept offer's values are not this world's, and linked storage is never in a snapshot (a record in a band, or last
    /// placed in one, is not the inventory's).</summary>
    private void TakeRecords(Owed owed, CharacterKey character, Func<SavedRecord, string, string, InstanceSlot, string?> text)
    {
        foreach (var r in EntryOfCharacter(character, create: false)?.Records ?? [])
        {
            if (IsKeptOffer(r) || LoadOrder.IsStorageSlot(r.Slot) || r.LastSlot is { } placed && LoadOrder.IsStorageSlot(placed)) continue;
            foreach (var (mod, key, slot) in CarriedSlots(r.Values))
                if (text(r, mod, key, slot) is { } t) owed.Take(r.Id, r.Fields.Item.Value, mod, key, t);
        }
    }

    private static IEnumerable<(string Mod, string Key, InstanceSlot Slot)> CarriedSlots(InstanceValues values) =>
        values.ByMod.SelectMany(m => m.Value.Where(k => k.Value is { Carried: true, Session: false }).Select(k => (m.Key, k.Key, k.Value)));

    /// <summary>The values of a snapshot that were not found here yet, each on the item it was made of, wherever that item
    /// lies now. The item is its Kiln record (<paramref name="made"/>, by the snapshot's place): the same item type with the
    /// same value on another item never stands in for it. Without <paramref name="made"/> (a record kept by a build
    /// before this rule) no item is known to be the snapshot's: nothing is taken, so the next copy is kept, once.</summary>
    private sealed class Owed(CarriedSnapshot? snapshot, IReadOnlyDictionary<(CarriedPlace, uint), string>? made)
    {
        private readonly Dictionary<(string Record, uint Item, string Mod, string Key, string Json), int> _values =
            (snapshot?.Entries ?? []).GroupBy(e => (Record: made?.GetValueOrDefault((e.Place, e.Index))?.ToLowerInvariant() ?? "", e.Item, e.Mod, e.Key,
                Json: Canonical(e.Json))).ToDictionary(g => g.Key, g => g.Count());

        public string? Gone => _values.FirstOrDefault(o => o.Value > 0) is { Value: > 0 } gone
            ? $"{gone.Key.Mod}:{gone.Key.Key} on item {gone.Key.Item} is gone here" : null;

        public bool Take(string record, uint item, string mod, string key, string text)
        {
            if (string.IsNullOrEmpty(record)) return false;
            var value = (record.ToLowerInvariant(), item, mod, key, Canonical(text));
            if (!_values.TryGetValue(value, out var n) || n == 0) return false;
            _values[value] = n - 1;
            return true;
        }

        // This also runs after a value failed to read (CarriedStore.Degrade): it never stops the world's save.
        private static string Canonical(string text)
        {
            try { return JsonNode.Parse(text)?.ToJsonString() ?? "null"; }
            catch (JsonException) { return text; }
        }
    }

    /// <summary>Whether the store's join pass has run over <paramref name="character"/>'s records for its entity
    /// <paramref name="player"/>: a carried projection applies after it, never before (a later whole-record attach would
    /// find the item taken). True when the store follows no player inventories at all.</summary>
    internal bool JoinMatched(CharacterKey character, EntityId player, ulong visit) =>
        !TrackPlayerInventories || (EntryOfCharacter(character, create: false) is { } e && e.Bound == player && e.BoundVisit == visit && e.Matched);

    /// <summary>Puts a travelled value on a proven live item (<paramref name="json"/> null: removes the item's carried value
    /// of that key). Null when done, else why it was left: a World value of the same key is on the item, or the key is
    /// declared here as another Persist or for other item types. A key no loaded mod declares is kept unread, as the
    /// values of an absent mod are.</summary>
    internal string? PutCarried(ItemInstanceRef item, string mod, string key, string? json)
    {
        if (CarriedPutRefusal(item, mod, key, json) is { } refused) return refused;
        var live = Lookup(item, null, create: json is not null);
        if (live is null) return json is null ? null : "the item is gone";
        live.Values.ByMod.TryGetValue(mod, out var keys);
        var slot = keys?.GetValueOrDefault(key);
        if (slot is { Carried: false }) return $"a World value of {mod}:{key} is on the item: it stays, the travelled value is kept";
        if (json is null)
        {
            if (slot is null || keys is null) return null;
            keys.Remove(key);
            if (keys.Count == 0) live.Values.ByMod.Remove(mod);
            if (live.Values.IsEmpty)
            {
                _live.Remove(live.Ref.Entity.Id.Value);
                Unfollow(live);
            }
            return null;
        }
        if (keys is null) live.Values.ByMod[mod] = keys = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
        if (slot is { Value: null } && slot.Json == json) return null;  // already this value
        keys[key] = new InstanceSlot { Json = json, Carried = true, LastSyncPass = SyncPass };
        return null;
    }

    /// <summary>Why <see cref="PutCarried"/> would leave a travelled value (null: it would put it), changing nothing: the key
    /// is declared here as another Persist or for other item types, or a World value of the key is on the item.</summary>
    internal string? CarriedPutRefusal(ItemInstanceRef item, string mod, string key, string? json)
    {
        if (json is not null && KeyOf(mod, key) is { } info)
        {
            if (info.Persist != Persist.Carried) return $"{mod}:{key} is declared Persist.{info.Persist} here: the travelled value is kept, not read as it";
            if (info.Items is { } allowed && !allowed.Contains(item.Item)) return $"{mod}:{key} is not for item {item.Item} here";
        }
        return LiveOf(item) is { } live && live.Values.ByMod.TryGetValue(mod, out var keys) && keys.GetValueOrDefault(key) is { Carried: false }
            ? $"a World value of {mod}:{key} is on the item: it stays, the travelled value is kept"
            : null;
    }

    /// <summary>A kept carried offer's values (CarriedStore.Park): one set-aside record per item of the offer in
    /// <paramref name="character"/>'s holder, carried slots, with <paramref name="reason"/>. Never attached by the matcher
    /// (set aside), listed and claimed or discarded as any parked record (/instances, InstanceData.Parked, Claim, Discard),
    /// with the carried rules of <see cref="CarriedClaimRefusal"/>. Null with <paramref name="why"/> when the holder's record
    /// cap (<see cref="MaxRecordsPerHolderPerMod"/> per mod) would be passed: nothing is made, nothing kept is dropped.</summary>
    internal IReadOnlyList<string>? ParkCarried(CharacterKey character, IReadOnlyList<CarriedEntry> entries, string reason, out string why)
    {
        var h = EntryOfCharacter(character, create: true)!;
        var groups = entries.GroupBy(e => (e.Place, e.Index, e.Item)).ToList();
        foreach (var (mod, adding) in groups.SelectMany(g => g.Select(e => e.Mod).Distinct()).GroupBy(m => m).Select(g => (g.Key, g.Count())))
        {
            var have = h.Records.Count(r => IsKeptOffer(r) && r.Values.ByMod.TryGetValue(mod, out var k) && k.Count > 0);
            if (have + adding <= MaxRecordsPerHolderPerMod) continue;
            why = $"{h.Describe} holds {have} kept carried record(s) of {mod}; {adding} more would pass the {MaxRecordsPerHolderPerMod} a holder keeps " +
                  "per mod: the offer is not kept";
            return null;
        }
        var ids = new List<string>();
        foreach (var g in groups)
        {
            var r = new SavedRecord
            {
                Id = NewRecordId(), Slot = -1, Fields = default(InstanceFields) with { Item = new ItemId(g.Key.Item) }, Aside = true,
                Reason = $"{reason} ({CarriedCodec.PlaceName(g.Key.Place)} {g.Key.Index})", Since = _owner.Generation,
            };
            foreach (var e in g)
            {
                if (!r.Values.ByMod.TryGetValue(e.Mod, out var keys))
                    r.Values.ByMod[e.Mod] = keys = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
                keys[e.Key] = new InstanceSlot { Json = e.Json, Carried = true };
            }
            h.Records.Add(r);
            ids.Add(r.Id);
        }
        why = "";
        return ids;
    }

    // Kept records have no game slot and a Kiln-written reason. Even if the offer index is unreadable, they
    // must never become ordinary claimable records or displace the holder's own records.
    internal static bool IsKeptOffer(SavedRecord r) =>
        r.Aside && r.Slot == -1 && r.Reason.StartsWith("carried offer ", StringComparison.Ordinal);

    internal void NotifyKept(CharacterKey character, IReadOnlyList<string> records)
    {
        if (records.Count == 0 || !Events.HasSubscribers<InstanceDataParkedEvent>() ||
            EntryOfCharacter(character, create: false) is not { } h) return;
        var ids = records.ToHashSet(StringComparer.Ordinal);
        BeginPass();
        try
        {
            foreach (var r in h.Records.Where(r => ids.Contains(r.Id)))
                Parked(h, r, InstanceParkReason.NoCandidate);
        }
        finally { EndPass(); }
    }

    internal bool KeptIndexed(CharacterKey character, IReadOnlyList<CarriedParked> offers)
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var offer in offers)
            foreach (var id in offer.Records)
                if (!expected.TryAdd(id, offer.Id)) return false;
        if (EntryOfCharacter(character, create: false) is { } h)
            foreach (var r in h.Records.Where(IsKeptOffer))
                if (!expected.Remove(r.Id, out var id) || !r.Reason.StartsWith($"carried offer {id} ", StringComparison.Ordinal) ||
                    r.Values.IsEmpty || r.Values.ByMod.Values.Any(keys => keys.Values.Any(slot => !slot.Carried || slot.Session)))
                    return false;
        return expected.Count == 0;
    }

    /// <summary>Whether <paramref name="character"/>'s holder has record <paramref name="id"/> now.</summary>
    internal bool HasRecord(CharacterKey character, string id) =>
        EntryOfCharacter(character, create: false)?.Records.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The kept carried offer a record of <paramref name="h"/> holds values of (null: an ordinary record).</summary>
    private CarriedParked? CarriedOfferOf(HolderEntry h, SavedRecord r) =>
        h.Key.Kind == HolderKind.Player && !h.Key.Character.IsNone ? _owner.Carried.OfferOfRecord(h.Key.Character, r.Id) : null;

    private readonly HashSet<SavedRecord> _claiming = new(ReferenceEqualityComparer.Instance);

    /// <summary>Why the values of a kept carried offer's record cannot go onto <paramref name="live"/> (null: they can). They
    /// came from a player's machine, so a claim is an import: this world must take carried data (importProgress), the item
    /// must be the record's own item type in the inventory of the record's character, whose visit is decided and whose
    /// progress import no mod refused, every key must still be declared Carried and allow the item, and no
    /// <see cref="CarriedItemsImportingEvent"/> handler may refuse it. The values stay Carried: they never become proof.</summary>
    private string? CarriedClaimRefusal(HolderEntry h, SavedRecord r, CarriedParked offer, LiveItem live,
        IReadOnlyList<KeyValuePair<string, SortedDictionary<string, InstanceSlot>>> parts)
    {
        var character = h.Key.Character;
        if (!IsKeptOffer(r) || !_owner.Carried.OffersIntact(character, _owner.Carried.RecordOf(character)))
            return "the kept offer and its records do not agree";
        if (ServerCharacters.Enabled) return "server-held characters keep carried values on this server: a kept offer is not claimed";
        if (!CharacterSettings.Load().ImportProgress)
            return "this world takes no carried data from players (importProgress in kiln/config/characters.json): the kept offer stays";
        if (live.Ref.Item != r.Fields.Item)
            return $"the item is {ItemText(live.Ref.Item)}, the kept values are of {ItemText(r.Fields.Item)}: they go only onto that item type";
        if (live.Holder.Kind != HolderKind.Player || live.Holder.Character != character)
            return $"kept carried values of character {character} go only onto an item in that character's inventory";
        if (CarriedSync.PendingReason(live.Place.Holder, this) is { } pending) return pending;
        if (CarriedSync.VisitOf(live.Place.Holder) is not { Decided: true, Imports: true, TimedOut: false, ServerHeld: false } visit ||
            visit.Key != character || visit.Join is not { Complete: true } || !CarriedSync.Current(visit))
            return "no current visit with a confirmed character and import decision";
        if (CharacterSync.ProgressGate(live.Place.Holder, character, out var vetoed) != CharacterSync.Progress.Open)
            return $"a mod refused this visit's progress import ({vetoed}): no carried values are taken in it";
        var declarations = new List<InstanceKeyInfo>();
        foreach (var (mod, keys) in parts)
        {
            if (mod.Contains(':')) return $"owner {mod} is Kiln's own: it never travels";
            if (keys.Values.Any(slot => !slot.Carried || slot.Session))
                return $"the record of {mod} is missing its carried scope: it stays set aside";
            foreach (var key in keys.Keys)
            {
                if (KeyOf(mod, key) is not { } info) return $"{mod}:{key} has no current declaration: the kept value stays set aside";
                if (info.Persist != Persist.Carried) return $"{mod}:{key} is declared Persist.{info.Persist} here: the kept value is not read as it";
                if (info.Items is { } allowed && !allowed.Contains(live.Ref.Item)) return $"{mod}:{key} is not for item {ItemText(live.Ref.Item)} here";
                declarations.Add(info);
            }
        }
        if (live.Holder.Visit != visit.Stamp || World?.Read(live.Ref) is not { } target ||
            target.Place.Holder != visit.Entity || target.Fields.Item != r.Fields.Item || target.Place.FlatSlot >= PlayerStorageStore.BandBase)
            return "the item is no longer in this visit's inventory";
        if (!Events.HasSubscribers<CarriedItemsImportingEvent>()) return null;
        var candidates = parts.SelectMany(p => p.Value.Select(k => new CarriedCandidate(live.Ref, p.Key, k.Key, k.Value.Json ?? "null"))).ToList();
        var ev = new CarriedItemsImportingEvent(character, live.Place.Holder, $"Carried item data of character {character.Text}", DisplayNameSource.Derived,
            offer.Revision, _owner.Carried.RecordOf(character).Ledger.LastRevision, candidates);
        if (!_claiming.Add(r)) return "this record already has a claim in progress";
        try { Events.Post(ev); }
        finally { _claiming.Remove(r); }
        if (ev.Canceled) return $"a mod refused the claim: {ev.Reason}";
        if (!declarations.All(IsDeclared)) return "a declaration changed during the claim";
        if (!ReferenceEquals(CarriedOfferOf(h, r), offer)) return "the kept offer changed during the claim";
        if (!CarriedSync.Current(visit) || !IsParked(h, r, null) || LiveOf(live.Ref) != live ||
            World?.Read(live.Ref) is not { } now || now.Place.Holder != visit.Entity || now.Fields.Item != r.Fields.Item || now.Place.FlatSlot >= PlayerStorageStore.BandBase ||
            parts.Any(p => !r.Values.ByMod.TryGetValue(p.Key, out var keys) || !ReferenceEquals(keys, p.Value) ||
                (live.Values.ByMod.TryGetValue(p.Key, out var existing) && p.Value.Keys.Any(existing.ContainsKey))))
            return "the visit, record or destination changed during the claim";
        return null;
    }

    // A complete accepted snapshot supersedes the previous physical inventory. A value left
    // waiting by the ordinary join pass must never attach automatically to a later look-alike.
    // Keep it inspectable and leave other scopes and linked storage on their existing records.
    internal void SetAsideSupersededCarried(CharacterKey character, string snapshot)
    {
        if (EntryOfCharacter(character, create: false) is not { } h) return;
        foreach (var r in h.Records.ToArray())
        {
            if (r.Aside || LoadOrder.IsStorageSlot(r.Slot) || r.Alt.Any(a => LoadOrder.IsStorageSlot(a.Slot))) continue;
            SavedRecord? aside = null;
            foreach (var (mod, keys) in r.Values.ByMod.ToArray())
            {
                foreach (var (key, slot) in keys.Where(k => k.Value.Carried).ToArray())
                {
                    aside ??= new SavedRecord
                    {
                        Id = NewRecordId(), Slot = r.Slot, Fields = r.Fields, Seen = r.Seen, Aside = true, Since = _owner.Generation,
                        Reason = $"no matching item when character {character} took carried snapshot {snapshot[..12]}",
                    };
                    if (!aside.Values.ByMod.TryGetValue(mod, out var kept))
                        aside.Values.ByMod[mod] = kept = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
                    kept[key] = slot;
                    keys.Remove(key);
                }
                if (keys.Count == 0) r.Values.ByMod.Remove(mod);
            }
            if (aside is null) continue;
            if (r.Values.IsEmpty)
            {
                aside.Id = r.Id;
                h.Records.Remove(r);
            }
            h.Records.Add(aside);
            Parked(h, aside, InstanceParkReason.NoCandidate);
        }
    }

    /// <summary>The carried (mod, key) pairs on a live item now.</summary>
    internal IReadOnlyList<(string Mod, string Key)> CarriedKeysOf(ItemInstanceRef item) =>
        LiveOf(item) is { } live
            ? live.Values.ByMod.SelectMany(m => m.Value.Where(k => k.Value.Carried).Select(k => (m.Key, k.Key))).ToList()
            : [];
}

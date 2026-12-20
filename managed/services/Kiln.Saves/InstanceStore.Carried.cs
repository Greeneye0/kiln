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
    /// <summary>The carried values of item entity <paramref name="entity"/> (one of the capture's <paramref name="pairs"/>),
    /// serialized now as the save's staging does, in canonical JSON. A leave save's item already gone from the player is
    /// read where the store keeps it while that is decided. None when the store has no item of that id, or it is another
    /// item type than the pair's record (the id was reused).</summary>
    internal List<(string Mod, string Key, string Json)> CarriedValuesOf(uint entity, IReadOnlyList<CarriedPair> pairs,
        Dictionary<string, JsonSerializerOptions> json)
    {
        var list = new List<(string, string, string)>();
        var live = _live.GetValueOrDefault(entity) ?? _pending.LastOrDefault(p => p.Item.Ref.Entity.Id.Value == entity)?.Item;
        if (live is null) return list;
        var item = pairs.FirstOrDefault(p => p.Entity == entity).Item;
        if (live.Ref.Item.Value != item && live.Fields.Item.Value != item) return list;
        foreach (var (mod, keys) in live.Values.ByMod)
            foreach (var (key, slot) in keys)
            {
                if (!slot.Carried || slot.Session) continue;
                if (Serialize(slot, json.GetValueOrDefault(mod), mod, key, live.RecordId, force: true) is not { } text) continue;
                list.Add((mod, key, JsonNode.Parse(text)?.ToJsonString() ?? "null"));
            }
        return list;
    }

    /// <summary>Whether the store's join pass has run over <paramref name="character"/>'s records for its entity
    /// <paramref name="player"/>: a carried projection applies after it, never before (a later whole-record attach would
    /// find the item taken). True when the store follows no player inventories at all.</summary>
    internal bool JoinMatched(CharacterKey character, EntityId player) =>
        !TrackPlayerInventories || (EntryOfCharacter(character, create: false) is { } e && e.Bound == player && e.Matched);

    /// <summary>The live key declared as <paramref name="mod"/>:<paramref name="key"/> now (null: the mod is not loaded or
    /// did not declare it).</summary>
    internal InstanceKeyInfo? Declared(string mod, string key)
    {
        foreach (var (context, map) in _keys)
            if (context.Alive && context.Info.Id == mod && map.TryGetValue(key, out var info)) return info;
        return null;
    }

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
        if (json is not null && Declared(mod, key) is { } info)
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
            var have = h.Records.Count(r => r.Values.ByMod.TryGetValue(mod, out var k) && k.Count > 0);
            if (have + adding <= MaxRecordsPerHolderPerMod) continue;
            why = $"{h.Describe} holds {have} waiting or set-aside record(s) of {mod}; {adding} more would pass the {MaxRecordsPerHolderPerMod} a holder keeps " +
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

    /// <summary>Whether <paramref name="character"/>'s holder has record <paramref name="id"/> now.</summary>
    internal bool HasRecord(CharacterKey character, string id) =>
        EntryOfCharacter(character, create: false)?.Records.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The kept carried offer a record of <paramref name="h"/> holds values of (null: an ordinary record).</summary>
    private CarriedParked? CarriedOfferOf(HolderEntry h, SavedRecord r) =>
        h.Key.Kind == HolderKind.Player && !h.Key.Character.IsNone ? _owner.Carried.OfferOfRecord(h.Key.Character, r.Id) : null;

    /// <summary>Why the values of a kept carried offer's record cannot go onto <paramref name="live"/> (null: they can). They
    /// came from a player's machine, so a claim is an import: this world must take carried data (importProgress), the item
    /// must be the record's own item type in the inventory of the record's character, whose visit is decided and whose
    /// progress import no mod refused, every key a loaded mod declares must be Carried and allow the item, and no
    /// <see cref="CarriedItemsImportingEvent"/> handler may refuse it. The values stay Carried: they never become proof.</summary>
    private string? CarriedClaimRefusal(HolderEntry h, SavedRecord r, CarriedParked offer, LiveItem live,
        IReadOnlyList<KeyValuePair<string, SortedDictionary<string, InstanceSlot>>> parts)
    {
        var character = h.Key.Character;
        if (ServerCharacters.Enabled) return "server-held characters keep carried values on this server: a kept offer is not claimed";
        if (!CharacterSettings.Load().ImportProgress)
            return "this world takes no carried data from players (importProgress in kiln/config/characters.json): the kept offer stays";
        if (live.Ref.Item != r.Fields.Item)
            return $"the item is {ItemText(live.Ref.Item)}, the kept values are of {ItemText(r.Fields.Item)}: they go only onto that item type";
        if (live.Holder.Kind != HolderKind.Player || live.Holder.Character != character)
            return $"kept carried values of character {character} go only onto an item in that character's inventory";
        if (CarriedSync.PendingReason(live.Place.Holder, this) is { } pending) return pending;
        if (CharacterSync.ProgressGate(live.Place.Holder, character, out var vetoed) == CharacterSync.Progress.Vetoed)
            return $"a mod refused this visit's progress import ({vetoed}): no carried values are taken in it";
        foreach (var (mod, keys) in parts)
        {
            if (mod.Contains(':')) return $"owner {mod} is Kiln's own: it never travels";
            foreach (var key in keys.Keys)
                if (Declared(mod, key) is { } info)
                {
                    if (info.Persist != Persist.Carried) return $"{mod}:{key} is declared Persist.{info.Persist} here: the kept value is not read as it";
                    if (info.Items is { } allowed && !allowed.Contains(live.Ref.Item)) return $"{mod}:{key} is not for item {ItemText(live.Ref.Item)} here";
                }
        }
        if (!Events.HasSubscribers<CarriedItemsImportingEvent>()) return null;
        var candidates = parts.SelectMany(p => p.Value.Select(k => new CarriedCandidate(live.Ref, p.Key, k.Key, k.Value.Json ?? "null"))).ToList();
        var ev = new CarriedItemsImportingEvent(character, live.Place.Holder, $"Carried item data of character {character.Text}", DisplayNameSource.Derived,
            offer.Revision, _owner.Carried.RecordOf(character).Ledger.LastRevision, candidates);
        Events.Post(ev);
        return ev.Canceled ? $"a mod refused the claim: {ev.Reason}" : null;
    }

    /// <summary>The carried (mod, key) pairs on a live item now.</summary>
    internal IReadOnlyList<(string Mod, string Key)> CarriedKeysOf(ItemInstanceRef item) =>
        LiveOf(item) is { } live
            ? live.Values.ByMod.SelectMany(m => m.Value.Where(k => k.Value.Carried).Select(k => (m.Key, k.Key))).ToList()
            : [];
}

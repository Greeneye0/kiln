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
        var info = Declared(mod, key);
        if (json is not null && info is not null)
        {
            if (info.Persist != Persist.Carried) return $"{mod}:{key} is declared Persist.{info.Persist} here: the travelled value is kept, not read as it";
            if (info.Items is { } allowed && !allowed.Contains(item.Item)) return $"{mod}:{key} is not for item {item.Item} here";
        }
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

    /// <summary>The carried (mod, key) pairs on a live item now.</summary>
    internal IReadOnlyList<(string Mod, string Key)> CarriedKeysOf(ItemInstanceRef item) =>
        LiveOf(item) is { } live
            ? live.Values.ByMod.SelectMany(m => m.Value.Where(k => k.Value.Carried).Select(k => (m.Key, k.Key))).ToList()
            : [];
}

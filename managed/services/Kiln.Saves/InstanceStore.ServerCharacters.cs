// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

// Resetting a part replaces its items, even when a new item has exactly the same type, slot and
// fingerprint. The upload and world snapshot are separate atomic saves, so compare their origins
// on every join. The all-zero pair is the default for old character headers.
internal readonly record struct ItemOrigins(Guid Inventory, Guid Equipment);

internal sealed partial class SavedRecord
{
    // Server characters can replace one part between visits. A move after the last witness
    // changes which part owns the item, but it cannot change that witness's slot.
    public int? LastSlot;
    public bool PartOnly;
    public int PlacedSlot => LastSlot ?? Slot;
}

internal sealed partial class InstanceStore
{
    private const string ServerPrefix = CharacterPrefix + "server/";
    private readonly Dictionary<CharacterKey, ItemOrigins> _origins = [];
    private readonly Dictionary<string, byte[]> _inactiveCharacters = new(StringComparer.Ordinal);

    private static string CharacterScope(CharacterKey actual, string mod) =>
        ServerCharacters.Enabled ? $"{ServerPrefix}{ServerCharacters.DataKey(actual).Text}/{mod}" : $"{CharacterPrefix}{actual.Text}/{mod}";

    // Keep inactive bundles opaque. A server can turn the feature back off, or change from
    // per-character to per-account and back. None of those switches should delete another set.
    private bool ActiveCharacterScope(string scope, JsonObject doc, out CharacterKey key, out string mod)
    {
        key = default;
        mod = "";
        var server = scope.StartsWith(ServerPrefix, StringComparison.Ordinal);
        var rest = scope[(server ? ServerPrefix : CharacterPrefix).Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || !CharacterKey.TryParse(rest[..slash], out key)) return false;
        mod = rest[(slash + 1)..];
        if (server != ServerCharacters.Enabled || (server && key.IsAccountOnly != ServerCharacters.ByAccount))
        {
            _inactiveCharacters[scope] = Encoding.UTF8.GetBytes(doc.ToJsonString());
            return false;
        }
        if (!server) return true;
        if (!Guid.TryParse(doc["inventory"]?.ToString(), out var bag) || !Guid.TryParse(doc["equipment"]?.ToString(), out var worn))
            return false;
        var origins = new ItemOrigins(bag, worn);
        return _origins.TryAdd(key, origins) || _origins[key] == origins;
    }

    // The player list can still show the retired visit for a step. A slot can already have
    // another visit by the time the tracker reports the old items gone.
    private readonly Dictionary<EntityId, ulong> _retiredVisits = [];

    private bool RetiredVisit(EntityId player, ulong visit) =>
        visit != 0 && _retiredVisits.GetValueOrDefault(player) == visit;

    private void RetireVisit(EntityId player, ulong visit)
    {
        if (!player.IsNone && visit != 0) _retiredVisits[player] = visit;
    }

    private static bool Equipped(int slot) =>
        slot is >= LoadOrder.UnsavedSlotBase and < PlayerStorageStore.BandBase;

    // Called while the account has no other visit, before the game creates the new inventory.
    // The live matcher continues to see real CharacterIds. Only the durable key is account-only.
    internal void EnterServerCharacter(CharacterKey actual, ItemOrigins? next)
    {
        if (!ServerCharacters.Enabled) return;
        BeginPass();
        try
        {
            SwitchVisit(actual, next);
        }
        finally
        {
            EndPass();
        }
    }

    private void SwitchVisit(CharacterKey actual, ItemOrigins? next)
    {
        var key = ServerCharacters.DataKey(actual);
        var previous = _origins.GetValueOrDefault(key);
        bool inventory = next?.Inventory != previous.Inventory;
        bool equipment = next?.Equipment != previous.Equipment;
        if (next is { } current) _origins[key] = current;
        else _origins.Remove(key);

        bool Same(CharacterKey c) => ServerCharacters.DataKey(c) == key;
        bool Replaced(int slot) => Equipped(slot) ? equipment : inventory;
        bool Belongs(LiveItem item) => item.Holder.Kind == HolderKind.Player && Same(item.Holder.Character);

        // A disconnect can leave item entities alive for a step. Retire the old followers now,
        // while their observations still belong to the old visit. A last move to a chest or
        // another player before the tracker's next scan is a transfer, not a disconnect.
        foreach (var item in _live.Values.Where(Belongs).ToArray())
        {
            try
            {
                if (_world?.Read(item.Ref) is { } now && !now.Place.Holder.IsNone && now.Place != item.Place)
                    OnMoved(item.Ref, item.Place, now.Place);
            }
            catch (KilnUnavailableException)
            {
                // Keep the last known place.
            }
            if (LiveOf(item.Ref) != item || !Belongs(item)) continue;
            _live.Remove(item.Ref.Entity.Id.Value);
            Unfollow(item);
            RetireVisit(item.Place.Holder, item.Holder.Visit);
            if (Replaced(item.Place.FlatSlot))
            {
                Forgotten(item.RecordId);
                continue;
            }
            Departed(item);
            ParkLeft(item.Holder.Character, item);
        }
        foreach (var pending in _pending.Where(p => Same(p.Character)).ToArray())
        {
            _pending.Remove(pending);
            RetireVisit(pending.Player, pending.Visit);
            if (pending.InventoryAlive || Replaced(pending.Item.Place.FlatSlot)) Forgotten(pending.Item.RecordId);
            else ParkLeft(pending.Character, pending.Item);
        }
        foreach (var h in _holders.Where(h => h.Key.Kind == HolderKind.Player && Same(h.Key.Character)).ToArray())
        {
            RetireVisit(h.Bound, h.BoundVisit);
            Unbind(h);
            h.States.Clear();
            h.Key = HolderKey.OfCharacter(actual);
            if (!inventory && !equipment) continue;
            foreach (var record in h.Records.ToArray())
            {
                if (Replaced(record.PlacedSlot))
                {
                    Forgotten(record.Id);
                    h.Records.Remove(record);
                }
                else record.PartOnly = true;
            }
            if (inventory && equipment) _holders.Remove(h);
        }
    }

    // A selective reset changes one part of an otherwise exact inventory. Compare surviving
    // records to just the retained part of each witness. Never use the new items as candidates,
    // and retain the full load-order check: twins across the two parts can still have swapped.
    private static void MatchRetainedPart(SavedRecord[] records, MatchRecord[] input, Dictionary<uint, Witness> witnesses,
        MatchItem[] items, bool asMade, MatchOutcome[] outcomes, IReadOnlySet<int>? activeStorageGroups = null,
        IReadOnlySet<StableFingerprint>? crossGroupLookAlikes = null)
    {
        MatchOutcome NotCertain(int recIdx, string why) => input[recIdx].Retry
            ? new MatchOutcome(recIdx, MatchKind.AlreadyAside, -1, InstanceMatcher.RetriedPrefix + why)
            : new MatchOutcome(recIdx, MatchKind.SetAside, -1, why);
        foreach (var part in records.Where(r => r.PartOnly).Select(r => Equipped(r.PlacedSlot)).Distinct())
        {
            bool Kept(int slot) => Equipped(slot) == part;
            int At(int slot) => slot < 0 || Kept(slot) ? slot : -1;
            var projected = input.Select(r => r with
            {
                Slot = At(r.Slot),
                Alt = r.Alt?.Select(a => (a.Seen, At(a.Slot))).ToArray(),
            }).ToArray();
            var history = witnesses.ToDictionary(p => p.Key,
                p => new Witness(p.Value.Entries.Where(e => Kept(e.Slot)).ToArray(), p.Value.Settled, p.Value.Order));
            var indices = Enumerable.Range(0, items.Length).Where(i => Kept(items[i].Slot)).ToArray();
            var retained = indices.Select(i => items[i]).ToArray();
            var replacements = items.Where(i => !Kept(i.Slot)).Select(i => i.Fields.Stable).ToHashSet();
            foreach (var match in InstanceMatcher.Match(projected, history, retained, null, asMade, world: false,
                activeStorageGroups: activeStorageGroups, crossGroupLookAlikes: crossGroupLookAlikes))
            {
                var r = records[match.Record];
                if (!r.PartOnly || !Kept(r.PlacedSlot)) continue;
                // Even if currently absent, it cannot be retried after a replacement has had
                // a chance to move into the retained part on a subsequent visit.
                if (match.Kind != MatchKind.AlreadyAside && replacements.Contains(input[match.Record].Stable))
                    outcomes[match.Record] = NotCertain(match.Record,
                        "a look-alike in a replaced part could have changed links");
                // Projecting out the replaced part must not erase ambiguity from an earlier observation:
                // (1) a blind save whose inventory list was not read cannot prove no look-alike stood in the
                //     replaced part,
                // (2) any witness where this fingerprint had a copy in the replaced part (whether this item
                //     or a look-alike) alongside at least one other copy (in either part) could have swapped
                //     or dropped this item across the part boundary (this also covers join witnesses where
                //     this fingerprint spanned two or more link groups with at least one copy in the replaced part).
                else if (match.Kind is not (MatchKind.AlreadyAside or MatchKind.SetAside) &&
                         input[match.Record].Observations.Any(o => !witnesses.ContainsKey(o.Seen)))
                    outcomes[match.Record] = NotCertain(match.Record,
                        "a save could not read the inventory, so whether a look-alike stood in a replaced part is not known");
                else if (match.Kind is not (MatchKind.AlreadyAside or MatchKind.SetAside) &&
                         input[match.Record].Observations.Any(o => witnesses.TryGetValue(o.Seen, out var full) &&
                             ((o.Slot >= 0 && !Kept(o.Slot)) ||
                              full.Entries.Any(e => !Kept(e.Slot) && e.Fields.Stable == input[match.Record].Stable)) &&
                             full.Entries.Any(e => e.Slot != o.Slot && e.Fields.Stable == input[match.Record].Stable)))
                    outcomes[match.Record] = NotCertain(match.Record,
                        "a look-alike in a replaced part at an earlier save or join could have changed links");
                else outcomes[match.Record] = match.Attached ? match with { Item = indices[match.Item] } : match;
            }
        }
        // A record created after the reset was matched against the full inventory. The two
        // views must never award the same item to different records.
        foreach (var group in outcomes.Where(o => o.Attached).GroupBy(o => o.Item).Where(g => g.Count() > 1))
            foreach (var o in group)
                outcomes[o.Record] = NotCertain(o.Record, "two records want the same item after a selective reset");
    }
}

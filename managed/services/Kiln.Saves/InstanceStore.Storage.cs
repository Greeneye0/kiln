// SPDX-License-Identifier: MIT
namespace Kiln;

internal sealed partial class InstanceStore
{
    // These callbacks run inside Native's quiescent housekeeping point. They only touch memory and readable item
    // entities. In particular, neither user event handlers nor the save writer may run before Native regains control.
    internal void StorageParked(CharacterKey character, EntityId player, EntityId holder, int offset, string key)
    {
        if (_world is not { } w || character.IsNone || character.IsAccountOnly) return;
        _housekeeping++;
        try
        {
            IReadOnlyList<InstanceItem> part = [], whole = [];
            var partReady = false;
            var wholeReady = false;
            ulong visit = 0;
            var playerMatches = false;
            try
            {
                w.Require();
                // Event.Target, not the list, owns this lifetime. An unregister may already have removed its row.
                var raw = w is StorageInstanceWorld storage ? storage.ReadPhysical(holder, out partReady) : w.ReadHolder(holder, out partReady);
                part = raw.Select(i => i with { Place = new InstancePlace(player, offset + i.Place.FlatSlot) }).ToArray();
                whole = w.ReadHolder(player, out wholeReady).Concat(part).DistinctBy(i => i.Ref.Entity.Id.Value).OrderBy(i => i.Place.FlatSlot).ToArray();
                if (w.Holder(player) is { Kind: HolderKind.Player } identity && identity.Character == character)
                {
                    playerMatches = true;
                    visit = identity.Visit;
                }
            }
            catch (KilnUnavailableException)
            {
                // An unavailable read never authorizes deletion or a guessed certain witness.
            }
            if (RetiredVisit(player, visit)) return;
            var entry = EntryOfCharacter(character, create: false);
            if (visit == 0)
            {
                visit = entry is not null
                    ? ResolveVisitFromItems(entry, player, whole)
                    : whole.Select(i => LiveOf(i.Ref) is { Place.Holder: var ph } l && ph == player &&
                        l.Holder.Kind == HolderKind.Player && l.Holder.Character == character &&
                        !RetiredVisit(player, l.Holder.Visit) ? l.Holder.Visit : 0).FirstOrDefault(v => v != 0);
            }
            if (RetiredVisit(player, visit)) return;
            var validVisit = visit != 0;
            var ids = part.Select(i => i.Ref.Entity.Id.Value).ToHashSet();
            var parkedLive = _live.Values.Where(l => ids.Contains(l.Ref.Entity.Id.Value) ||
                (!partReady && l.Place.Holder == player && l.Place.FlatSlot >= offset && l.Place.FlatSlot < offset + 64)).ToArray();
            if (entry is null && !validVisit && parkedLive.Length == 0) return;
            entry ??= EntryOfCharacter(character, create: true)!;
            var wasMatchedForVisit = validVisit && entry.Bound == player && entry.BoundVisit == visit && entry.Matched;
            var hadPriorRecords = entry.Records.Count > 0;
            var hadPending = _pending.Any(p => p.Character == character);
            if (playerMatches && validVisit && (entry.Bound != player || entry.BoundVisit != visit))
            {
                if (entry.IsBound) Unbind(entry);
                if (_byEntity.TryGetValue(player.Value, out var other)) Unbind(other);
                Bind(entry, player, visit);
            }
            var certain = partReady && wholeReady && whole.Select(i => i.Place.FlatSlot).Distinct().Count() == whole.Count;
            if (certain && (validVisit || parkedLive.Length > 0))
            {
                var id = JoinIdBase | (++entry.Joins & ~JoinIdBase);
                entry.Witness[id] = new Witness(whole.Select(i => new WitnessEntry(i.Place.FlatSlot, i.Fields)).ToList(), true, ++entry.WitnessOrder);
                if (validVisit)
                {
                    entry.States.RemoveAll(st => st.PreInit && st.Entity == player && st.Visit == visit);
                    AddState(entry, id, player, whole, visit: visit);
                }
                foreach (var item in whole)
                    if ((validVisit || ids.Contains(item.Ref.Entity.Id.Value)) && LiveOf(item.Ref) is { } observed)
                    {
                        observed.Seen = id;
                        observed.SeenSlot = item.Place.FlatSlot;
                        observed.SeenEntry = entry;
                        if (validVisit && observed.Holder.Kind == HolderKind.Player && observed.Holder.Character == character &&
                            observed.Place.Holder == player && observed.Holder.Visit == 0)
                            observed.Holder = observed.Holder with { Visit = visit };
                    }
            }
            foreach (var live in parkedLive)
            {
                if (part.FirstOrDefault(i => i.Ref == live.Ref) is { Ref.IsNone: false } fresh)
                {
                    live.Fields = fresh.Fields;
                    live.Place = fresh.Place;
                }
                if (validVisit && live.Holder.Kind == HolderKind.Player && live.Holder.Character == character &&
                    live.Place.Holder == player && live.Holder.Visit == 0)
                    live.Holder = live.Holder with { Visit = visit };
                _live.Remove(live.Ref.Entity.Id.Value);
                Unfollow(live); // Later tracker Gone belongs to the frozen record, not an item destruction.
                var (seen, slot, alt) = Observe(live, entry);
                var record = new SavedRecord
                {
                    Id = live.RecordId, Slot = slot, LastSlot = live.Place.FlatSlot, Fields = live.Fields, Seen = seen, Alt = alt,
                    OnlyTrusted = !certain || !validVisit, Since = _owner.Generation,
                    Reason = $"storage {key} parked before its holder was destroyed",
                };
                record.Values.Take(live.Values);
                entry.Records.Add(record);
                Parked(entry, record, InstanceParkReason.NoCandidate);
            }
            if (validVisit && entry.Bound == player && entry.BoundVisit == visit &&
                (wasMatchedForVisit || (certain && !hadPriorRecords && !hadPending)))
                entry.Matched = true; // Rebuilt invalidates this; ordinary ticks must not retry the deleted holder.
        }
        finally { _housekeeping--; }
    }

    internal void StorageRestored(CharacterKey character, EntityId player)
    {
        if (_world is not { } w || EntryOfCharacter(character, create: false) is not { } entry) return;
        _housekeeping++;
        try
        {
            entry.Matched = false;
            if (w.Holder(player) is { Kind: HolderKind.Player } identity && identity.Character == character)
                TryBindPlayer(w, entry, player, identity.Visit);
        }
        catch (KilnUnavailableException)
        {
            // Matched stays invalidated: a normal tick retries once reads are available.
        }
        finally { _housekeeping--; }
    }
}

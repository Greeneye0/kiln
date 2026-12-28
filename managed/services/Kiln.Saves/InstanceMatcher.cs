// SPDX-License-Identifier: MIT
// The rule that decides, after a load or a join, which saved record belongs to which item (PLAN D6 rules 1 to 4). A pure
// function: the records of one holder, the witnesses they were saved with, the holder's item entities now, which generation
// the world file vouches for, and whether the holder's items are as the loader made them. The one failure it may never have
// is an item getting another item's data, so where it is not certain it sets the record aside or leaves it parked; it never
// guesses and never takes "the first".
namespace Kiln;

/// <summary>One entry of a witness: what one slot of the holder held at a save (flat slot, item id, full fingerprint).</summary>
internal readonly record struct WitnessEntry(int Slot, InstanceFields Fields);

/// <summary>A holder's whole list of item entities at one save.</summary>
/// <param name="Entries">Every item entity of the holder then, with or without data.</param>
/// <param name="Settled">Read where no simulation step could follow before the game's snapshot (the snapshot staging, or
/// a shutdown save). Only a settled observation can vouch that the holder was saved as Kiln read it.</param>
internal sealed record Witness(IReadOnlyList<WitnessEntry> Entries, bool Settled, ulong Order = 0);

/// <summary>A saved record as the matcher sees it.</summary>
/// <param name="Slot">The flat slot it was saved at.</param>
/// <param name="Stable">Item id and the stable part of its fingerprint.</param>
/// <param name="Seen">The observation it was saved with (the generation whose save read it fresh), the key of its witness.</param>
/// <param name="Aside">Set aside in an earlier session: never attached again.</param>
/// <param name="OnlyTrusted">May attach only through a trusted holder state, never by rule 2 (a record of an item that
/// was gone from a player's inventory at the save: destroyed, or the player leaving, not known yet).</param>
/// <param name="Alt">A player's record: its slot (-1: not in the inventory then) at every other state the client may bring
/// back as its character file (the join of that visit and the saves after it). A client brings back the file of the last
/// save it received, which need not be the last save Kiln read. A state with no witness is one whose list a save could not
/// read: its slot when the save read the item there and no look-alike, <see cref="InstanceMatcher.NothingLikeItSlot"/> when it read the player's
/// own inventory whole and nothing like the item was in it, else <see cref="InstanceMatcher.NotReadSlot"/>
/// (<see cref="InstanceMatcher.LegacyNotReadSlot"/> as a Kiln before 0.2.0-dev.32.18 wrote it).</param>
/// <param name="Retry">Set aside by Kiln before 0.2.0-dev.32.18 only because a state had not been read
/// (<see cref="InstanceMatcher.LegacyUnreadReason"/>), which a leave's teardown made at every quit of a hosted world: checked
/// once more by rule 2 (<see cref="InstanceMatcher.Match"/>).</param>
/// <param name="SatOut">A player's record that waited through an earlier visit. Nobody followed its item there, and the
/// character file is of that visit or later, so an inventory that looks like one of its states may hold a look-alike in
/// its slot: it comes back only where no look-alike can be meant.</param>
internal readonly record struct MatchRecord(int Slot, StableFingerprint Stable, uint Seen, bool Aside = false, bool OnlyTrusted = false,
    IReadOnlyList<(uint Seen, int Slot)>? Alt = null, bool Retry = false, bool SatOut = false)
{
    /// <summary>Every observation: the main one (when it has one) and the alternates.</summary>
    public IEnumerable<(uint Seen, int Slot)> Observations => (Seen != 0 ? [(Seen, Slot)] : Array.Empty<(uint, int)>()).Concat(Alt ?? []);
}

/// <summary>What a record's states say about the holder now.</summary>
internal enum Vouch
{
    /// <summary>Not vouched for: the holder changed since (rule 2 decides).</summary>
    No,
    /// <summary>The holder is as one of its states, and those agree on the item's slot.</summary>
    Slot,
    /// <summary>The holder is as states in which the item was not there: it is not in the holder.</summary>
    Absent,
    /// <summary>The holder is as several states that put the item in different places: not certain.</summary>
    Ambiguous,
}

/// <summary>An item entity of the holder now.</summary>
/// <param name="Slot">Its flat slot.</param>
/// <param name="Fields">Its save-record fields now.</param>
/// <param name="HasLiveData">It already carries instance data of this session (it can not take a saved record too).</param>
internal readonly record struct MatchItem(int Slot, InstanceFields Fields, bool HasLiveData = false);

internal enum MatchKind
{
    /// <summary>Attach to the item in the record's own slot.</summary>
    AttachExact,
    /// <summary>Attach to the one item that fits, in another slot.</summary>
    AttachMoved,
    /// <summary>Not certain: never attached, reported (rule 3).</summary>
    SetAside,
    /// <summary>No candidate: waits (rule 4).</summary>
    Parked,
    /// <summary>Set aside in an earlier session; stays so.</summary>
    AlreadyAside,
}

/// <summary>The decision for one record.</summary>
/// <param name="Record">Index into the records given.</param>
/// <param name="Kind">What happens to it.</param>
/// <param name="Item">Index into the items given; -1 unless attached.</param>
/// <param name="Reason">Why, in words.</param>
internal readonly record struct MatchOutcome(int Record, MatchKind Kind, int Item, string Reason)
{
    public bool Attached => Kind is MatchKind.AttachExact or MatchKind.AttachMoved;
}

/// <summary>Whether a holder's item entities are still as the loader made them in this session: the evidence rule 1 needs
/// for the time between the holder's load and the match, when nothing follows its items yet.</summary>
/// <remarks>The fact behind it: within one server world every non-player entity id comes from one counter that only
/// grows, and no id is used twice. If the loader makes a holder's item entities in one go, in flat-slot order, right after
/// the holder (the lab has to show this; one data point so far: chest 1042, its can in slot 3 entity 1043, its pouch in slot
/// 8 entity 1044), then a swap of two items breaks the ascending order, and an item made later or brought in from elsewhere
/// falls outside the loader's run of ids. The lab measurement decides the slack constants; it must never turn the
/// predicate into "always true": if the loader does not work that way, rule 1 stays off. A player's character loader does
/// not work that way (worn gear first): <see cref="AsMadeByLinks"/>.</remarks>
internal static class LoadOrder
{
    /// <summary>Condition 2: the ids span at most (made - 1 + this): a gapless run, today.</summary>
    internal const int SpanSlack = 0;

    /// <summary>Condition 3, for a holder whose own id comes from the same counter (a world holder): the items follow it,
    /// within (made + this) ids. Today: right after it.</summary>
    internal const int AnchorSlack = 0;

    /// <summary>Decides it for one holder.</summary>
    /// <param name="holder">The holder entity.</param>
    /// <param name="anchored">The holder's own id comes from the entity counter (world holders; a player's entity id is a
    /// session slot, so it is not).</param>
    /// <param name="items">The holder's item entities now: flat slot and entity id.</param>
    /// <param name="made">How many item entities the loader made for it: the item count of the generation's witness when
    /// the world file is that generation, else the count now.</param>
    /// <param name="loadSlots">The slots the loader filled, when known: the settled witness of the generation the world file
    /// vouches for. Then every one of those items must still be there, each in its slot.</param>
    /// <param name="why">The reason, in words.</param>
    /// <remarks>Ascending ids prove that no two items changed places, not that none moved: an item moved to an empty
    /// slot, or several shifted in order, keep the order. With the loader's slots known, the same slots filled by the same
    /// run of ids in order means every item is where it was made. Without them (a player's join, an older generation) a
    /// shift in order into the witness's slots after the load is not seen; it needs look-alikes with equal wear and a
    /// deliberate pattern of moves within the match delay.</remarks>
    public static bool AsMade(EntityId holder, bool anchored, IReadOnlyList<(int Slot, uint Id)> items, int made, IReadOnlyList<int>? loadSlots,
        out string why)
    {
        if (items.Count == 0)
        {
            why = "no items";
            return true;
        }
        if (items.Count > made)
        {
            why = $"{items.Count} items where the loader made {made}: one came in since";
            return false;
        }
        var sorted = items.OrderBy(i => i.Slot).ToArray();
        // 1. ids strictly ascending in flat-slot order: the identity is the only permutation that keeps a sorted list sorted
        for (var i = 1; i < sorted.Length; i++)
            if (sorted[i].Id <= sorted[i - 1].Id)
            {
                why = $"the item in slot {sorted[i].Slot} (entity {sorted[i].Id}) is older than the one in slot {sorted[i - 1].Slot} " +
                      $"(entity {sorted[i - 1].Id}): items changed places since they were made";
                return false;
            }
        // 2. one run: an item made after the load, or brought in from another holder, lies outside it
        var span = (long)sorted[^1].Id - sorted[0].Id;
        if (span > made - 1 + SpanSlack)
        {
            why = $"entity ids {sorted[0].Id} to {sorted[^1].Id} for {made} item(s) made by the loader: an item came in since";
            return false;
        }
        // 3. that run follows the holder
        if (anchored && (sorted[0].Id <= holder.Value || (long)sorted[^1].Id - holder.Value > made + AnchorSlack))
        {
            why = $"entity ids {sorted[0].Id} to {sorted[^1].Id} were not made with holder {holder}";
            return false;
        }
        // 4. the loader's own slots, each still holding its item
        if (loadSlots is not null && (items.Count != made || !sorted.Select(i => i.Slot).SequenceEqual(loadSlots.Order())))
        {
            why = items.Count != made
                ? $"{made - items.Count} of the {made} items the loader made are gone or elsewhere"
                : "an item moved to another slot since the load";
            return false;
        }
        why = $"entity ids ascend in slot order in one run after the holder";
        return true;
    }

    /// <summary>Flat slots from here on are not the save's own numbers: worn gear, currency, nested links (256 + the
    /// link's position in the holder's link tree x 8 + index).</summary>
    internal const int UnsavedSlotBase = 256;

    /// <summary>Flat slots from here on belong to Kiln player storage (normalized onto the player entity by
    /// <see cref="StorageInstanceWorld"/>: 64 slots per physical storage holder, ordinary then temporary per band).</summary>
    internal const int StorageSlotBase = PlayerStorageStore.BandBase;
    internal const int StorageSlotStep = 64;
    internal const int StorageGroupBase = (StorageSlotBase - UnsavedSlotBase) / 8;

    /// <summary>A player's run: at most this many ids that are not the inventory's items may lie among them (the link
    /// inventories, anything the loader makes for an item). Not measured yet; the join's log line lists the runs.</summary>
    internal const int PlayerSpanSlack = 64;

    internal static bool IsStorageSlot(int flatSlot) => flatSlot >= StorageSlotBase;
    internal static bool IsStorageGroup(int group) => group >= StorageGroupBase;
    internal static int StorageBandPartner(int group) => StorageGroupBase + ((group - StorageGroupBase) ^ 1);

    /// <summary>A player's link group of a flat slot: -1 for the backpack (the saved slots 0-255, which the character
    /// saver numbers in one sequence), 0..95 for the game's unsaved links (256-1023, 8 slots per link), and 96+ for
    /// Kiln player-storage holders (1024+, 64 slots per physical storage holder).</summary>
    internal static int LinkGroup(int flatSlot) =>
        flatSlot < UnsavedSlotBase ? -1
        : flatSlot < StorageSlotBase ? (flatSlot - UnsavedSlotBase) / 8
        : StorageGroupBase + (flatSlot - StorageSlotBase) / StorageSlotStep;

    private static string GroupName(int group)
    {
        if (group < 0) return "the backpack";
        if (group < StorageGroupBase)
            return $"link {group} (slots {UnsavedSlotBase + group * 8}-{UnsavedSlotBase + group * 8 + 7})";
        var block = group - StorageGroupBase;
        var band = block / 2;
        var temp = (block & 1) != 0;
        var lo = StorageSlotBase + block * StorageSlotStep;
        return $"storage {band}{(temp ? " temp" : "")} (slots {lo}-{lo + StorageSlotStep - 1})";
    }

    private static readonly IReadOnlySet<StableFingerprint> EmptyCrossGroup = new HashSet<StableFingerprint>();
    private const int MaxCrossNotes = 4;
    private const int MaxGroupsInNote = 4;
    private const int MaxSlotsInNote = 8;

    private static string FormatSlots(IEnumerable<int> slots)
    {
        var ordered = slots.Order().ToArray();
        return ordered.Length <= MaxSlotsInNote
            ? string.Join(", ", ordered)
            : $"{string.Join(", ", ordered.Take(MaxSlotsInNote))}, ... (+{ordered.Length - MaxSlotsInNote} more)";
    }

    private static string FormatGroups(int[] groups) =>
        groups.Length <= MaxGroupsInNote
            ? string.Join(", ", groups.Select(GroupName))
            : $"{string.Join(", ", groups.Take(MaxGroupsInNote).Select(GroupName))}, ... (+{groups.Length - MaxGroupsInNote} more)";

    /// <summary>Whether the character's items were made in the character loader's link order, as every real join log has
    /// shown it (2026-11-12 to 12-21): links 0 and 1 (worn), then the backpack, then links 6 and up in rising order. Links 2
    /// to 5 have never been seen with items, so their place is not known. Kiln player storage is left out
    /// (<see cref="CheckLinkOrder"/> anchors it). Then the ids rise along that one order, and no items of the character
    /// can have traded places since they were made, whole links included: any such trade breaks it.</summary>
    internal static bool InLoaderOrder(IEnumerable<(int Slot, uint Id)> items)
    {
        uint last = 0;
        foreach (var (slot, id) in items.Where(i => !IsStorageSlot(i.Slot))
                     .OrderBy(i => i.Slot < UnsavedSlotBase ? 2 : LinkGroup(i.Slot)).ThenBy(i => i.Slot))
        {
            if (LinkGroup(slot) is >= 2 and <= 5 || id <= last) return false;
            last = id;
        }
        return true;
    }

    /// <summary>Whether a join state's list has look-alikes in two of the character's links and its links were made in the
    /// loader's order (<see cref="InLoaderOrder"/>), so the look-alikes cannot have traded places before the list was read.
    /// Its witness id says so (<see cref="InstanceMatcher.OrderedJoinMark"/>).</summary>
    internal static bool HasOrderedLookAlikes(IReadOnlyList<InstanceItem> items, int highest) =>
        items.Where(i => !IsStorageSlot(i.Place.FlatSlot)).GroupBy(i => i.Fields.Stable.AtMost(highest))
            .Any(g => g.Select(i => LinkGroup(i.Place.FlatSlot)).Distinct().Skip(1).Any()) &&
        InLoaderOrder(items.Select(i => (i.Place.FlatSlot, i.Ref.Entity.Id.Value)));

    /// <summary>The same question for a player's inventory just after its join, where the character loader's order is not
    /// the flat-slot order: a real join (dev26-playtest, 2026-11-12) made the item in flat slot 256 (worn) before the
    /// backpack's, and Kiln player storage restores each storage holder asynchronously after the character load. So the
    /// order is checked per link group (the backpack's saved slots as one group, each other vanilla link as its own, and
    /// each 64-slot Kiln player-storage holder as its own): within each group the ids ascend with the slot, and no two
    /// groups' id ranges overlap. Vanilla character items must lie within one run (<see cref="PlayerSpanSlack"/>), and
    /// each Kiln storage holder's items must be newer than the vanilla items and lie within their own run (anchored to
    /// their storage holder entity when <paramref name="storageHolders"/> is given), so an item from elsewhere shows.</summary>
    /// <param name="items">The inventory now: flat slot, entity id, stable fingerprint.</param>
    /// <param name="why">The reason in words; it lists each group's id range, so a join's log line shows the loader's
    /// order.</param>
    /// <param name="storageHolders">Optional map from storage link group (>= <see cref="StorageGroupBase"/>) to the
    /// physical storage holder entity that owns those normalized slots.</param>
    /// <remarks>What the ids cannot show is a swap between two groups when nothing else breaks: two one-item groups trading
    /// their items, or equal groups trading all of them. That needs look-alikes in two groups (a move of one item to another
    /// group, with every slot's fingerprint as before, leaves a look-alike of it behind). Without full
    /// <see cref="InstanceFields"/> (to prove witness invariance) and an out-set of cross-group fingerprints (to keep rule 1
    /// off for them), any look-alike in two groups fails the whole holder; see the <see cref="InstanceFields"/> overload
    /// for per-fingerprint scoping. Like <see cref="AsMade"/>, ascending ids prove that nothing changed places, not that
    /// nothing moved to an empty slot.</remarks>
    public static bool AsMadeByLinks(IReadOnlyList<(int Slot, uint Id, StableFingerprint Stable)> items, out string why,
        IReadOnlyDictionary<int, EntityId>? storageHolders = null)
    {
        if (items.Count == 0)
        {
            why = "no items";
            return true;
        }
        if (!CheckLinkOrder(items.Select(i => (i.Slot, i.Id)).ToArray(), storageHolders, out var runs, out why))
            return false;
        // 4. look-alikes in two groups: without full InstanceFields and per-fingerprint exclusion, fail the whole holder
        foreach (var same in items.GroupBy(i => i.Stable))
        {
            var where = same.Select(i => LinkGroup(i.Slot)).Distinct().ToArray();
            if (where.Length > 1)
            {
                why = $"look-alikes {same.Key} in {GroupName(where[0])} and {GroupName(where[1])} (slots " +
                      $"{FormatSlots(same.Select(i => i.Slot))}): a swap between links would not show in the ids; ids by link: {runs}";
                return false;
            }
        }
        why = $"entity ids ascend in slot order within each link, one link after the other: {runs}";
        return true;
    }

    /// <summary>Checks player join load order per link group with per-<see cref="StableFingerprint"/> scoping for
    /// cross-group look-alikes. When checks 1–3 pass, an unseen reordering that still passes them can only move whole runs
    /// of ids between the links of one zone (<see cref="LinkZone"/>). Where the character's links were also made in the
    /// loader's order (<see cref="InLoaderOrder"/>), no reordering of the character's items passes, so look-alikes in two
    /// of its links keep rule 1 like any others (0.2.0-dev.33.25). What follows is for the rest: a character whose links
    /// are not in that order, and look-alikes that also sit in Kiln player storage. Where, in every zone, a cross-group
    /// look-alike fingerprint's live items all have exactly identical <c>(Durability, DurabilityMax, Fuel, FuelMax)</c> or sit in one
    /// link, such a reordering cannot change <see cref="InstanceMatcher.SameAsWitness"/> for any witness and cannot affect
    /// unrelated fingerprints; returns <c>true</c> and reports the cross-group fingerprints in
    /// <paramref name="crossGroupLookAlikes"/> so <see cref="InstanceMatcher.Match"/> keeps rule 1 and
    /// <see cref="InstanceMatcher.PossibleFiles"/> narrowing off for them. If look-alikes with differing durability or
    /// fuel sit in two links of one zone, fails the whole holder (<c>false</c>) to prevent witness-aliasing swaps; in the
    /// character's own zone only when <paramref name="saved"/> is not given or one of its states could alias
    /// (<see cref="SavedStateCouldAlias"/>). (Before 0.2.0-dev.33.16 any differing durability or fuel failed it: two lamps
    /// with different fuel in the backpack and in Kiln player storage, or a lit torch in a worn link and a spare one in the
    /// backpack, turned rule 1 off for unrelated twin rings.)</summary>
    /// <param name="saved">The lists of the holder's saved states (its witnesses, settled or not). Given, look-alikes with
    /// differing durability or fuel in two of the character's links fail the holder only when one of these states could be
    /// what the inventory looks like after an unseen reordering of them; null: they always fail it.</param>
    /// <param name="byPart">The holder has records of one part only (a selective character reset,
    /// <c>MatchRetainedPart</c>): its states are also compared by the backpack alone and by the links alone.</param>
    public static bool AsMadeByLinks(IReadOnlyList<(int Slot, uint Id, InstanceFields Fields)> items, out string why,
        out IReadOnlySet<StableFingerprint> crossGroupLookAlikes,
        IReadOnlyDictionary<int, EntityId>? storageHolders = null,
        IEnumerable<IReadOnlyList<WitnessEntry>>? saved = null, bool byPart = false)
    {
        if (items.Count == 0)
        {
            why = "no items";
            crossGroupLookAlikes = EmptyCrossGroup;
            return true;
        }
        if (!CheckLinkOrder(items.Select(i => (i.Slot, i.Id)).ToArray(), storageHolders, out var runs, out why))
        {
            crossGroupLookAlikes = EmptyCrossGroup;
            return false;
        }
        // 4. cross-group look-alikes, per StableFingerprint. An unseen reordering that still passes checks 1-3 moves items
        // only between the links of one zone (LinkZone). In each zone the fingerprint's items must either sit in one link
        // or all have exactly identical (Durability, DurabilityMax, Fuel, FuelMax): exact integer equality, never the fuzzy
        // RatioTolerance, so no such reordering can change SameFull/SameAsWitness for any witness. Then the fingerprint is
        // only kept out of rule 1 for its own records. Otherwise (a worn sword in a worn link and a fresh one in the
        // backpack) a swap could make the inventory look like another saved state, and the whole holder fails, unless in
        // the character's zone no saved state holds those look-alikes in another arrangement of the durability and fuel
        // they have now (SavedStateCouldAlias): then no unseen swap of them can make the inventory look like a state it is
        // not, and again only their own records lose rule 1 (a lit torch in a worn link and a spare in the backpack).
        HashSet<StableFingerprint>? crossGroup = null;
        List<string>? crossNotes = null;
        List<IReadOnlyList<WitnessEntry>>? states = null;
        var ordered = InLoaderOrder(items.Select(i => (i.Slot, i.Id)));
        foreach (var same in items.GroupBy(i => i.Fields.Stable))
        {
            var where = same.Select(i => LinkGroup(i.Slot)).Distinct().ToArray();
            if (where.Length < 2) continue;
            var inStorage = where.Any(IsStorageGroup);
            if (ordered && !inStorage) continue;  // the ids rule out every trade of places between them
            var firstFields = same.First().Fields;
            var wearDiffers = same.Any(i => !SameWear(i.Fields, firstFields));
            var notAliasing = false;
            if (wearDiffers)
                foreach (var zone in same.GroupBy(i => LinkZone(LinkGroup(i.Slot), storageHolders)))
                {
                    var zoneGroups = zone.Select(i => LinkGroup(i.Slot)).Distinct().ToArray();
                    var zoneFirst = zone.First().Fields;
                    if (zoneGroups.Length < 2 || zone.All(i => SameWear(i.Fields, zoneFirst))) continue;
                    if (zone.Key == CharacterZone && ordered) continue;
                    var aliasing = -1;
                    if (zone.Key == CharacterZone && saved is not null)
                    {
                        states ??= saved.ToList();
                        aliasing = SavedStateCouldAlias(zone.Select(i => (i.Slot, i.Fields)).ToArray(), states, byPart);
                        if (aliasing < 0)
                        {
                            notAliasing = true;
                            continue;
                        }
                    }
                    why = $"look-alikes {same.Key} with differing durability/fuel in {GroupName(zoneGroups[0])} and {GroupName(zoneGroups[1])} " +
                          $"(slots {FormatSlots(same.Select(x => x.Slot))}): a swap between links could change which saved state matches" +
                          $"{(aliasing >= 0 ? $" (saved state {aliasing + 1} of {states!.Count} has them in another arrangement)" : "")}; ids by link: {runs}";
                    crossGroupLookAlikes = EmptyCrossGroup;
                    return false;
                }
            crossGroup ??= [];
            crossGroup.Add(same.Key);
            if ((crossNotes?.Count ?? 0) < MaxCrossNotes)
            {
                crossNotes ??= [];
                crossNotes.Add($"{same.Key} in {FormatGroups(where)} (slots {FormatSlots(same.Select(x => x.Slot))}" +
                               $"; {(inStorage ? "one of them is in Kiln player storage" : "the links were not made in the loader's known order, so whole links could have traded places")}" +
                               $"{(notAliasing ? "; durability/fuel differ between the character's links, in an arrangement no saved state has otherwise"
                                   : wearDiffers ? "; durability/fuel differ only where the ids rule out a swap" : "")})");
            }
        }
        crossGroupLookAlikes = crossGroup is null ? EmptyCrossGroup : crossGroup;
        if (crossNotes is null)
            why = $"entity ids ascend in slot order within each link, one link after the other: {runs}";
        else
        {
            var extra = crossGroup!.Count - crossNotes.Count;
            var detail = extra > 0 ? $"{string.Join("; ", crossNotes)}; and {extra} more" : string.Join("; ", crossNotes);
            why = $"entity ids ascend in slot order within each link, one link after the other (cross-link look-alikes excluded from slot match: {detail}): {runs}";
        }
        return true;
    }

    /// <summary>Exactly the same wear: durability and fuel, current and maximum (exact integer equality).</summary>
    private static bool SameWear(in InstanceFields a, in InstanceFields b) =>
        a.Durability == b.Durability && a.DurabilityMax == b.DurabilityMax && a.Fuel == b.Fuel && a.FuelMax == b.FuelMax;

    /// <summary>The zone of a player's link group: the links an unseen reordering that passes checks 1-3
    /// (<see cref="CheckLinkOrder"/>) may exchange items between. The character's own links (the backpack, worn and nested
    /// links) are one zone: for those checks their runs may come in any order (<see cref="InLoaderOrder"/> pins it). Kiln
    /// player storage is another, since every storage item's
    /// id must be above every character item's (3b), and the slots of each part are fixed, so the character's slots keep
    /// exactly the lowest ids. With the storage holders known, each holder's links are a zone of their own: their ids
    /// must lie after that holder and before the next one (3b), so no item passes from one holder's run to another's.</summary>
    internal static long LinkZone(int group, IReadOnlyDictionary<int, EntityId>? storageHolders) =>
        !IsStorageGroup(group) ? CharacterZone
        : storageHolders is not null && storageHolders.TryGetValue(group, out var holder) && !holder.IsNone ? holder.Value
        : -1;

    /// <summary>The <see cref="LinkZone"/> of the character's own links (the backpack, worn and nested links).</summary>
    internal const long CharacterZone = -2;

    /// <summary>Whether an unseen reordering of these look-alikes between the character's links could make the inventory
    /// look like one of the holder's saved states while the character came back as another, or as none Kiln saw
    /// (witness aliasing): the index of the first state that holds a look-alike in each of their slots with durability and
    /// fuel that the items now have in another arrangement (an injective pairing under
    /// <see cref="InstanceMatcher.SameFull"/>, not slot by slot), or -1 when none does.</summary>
    /// <remarks>Only such a reordering is in question here: the items keep their slots' stable fingerprints, so only their
    /// durability and fuel trade places, and only between these slots. Every comparison of a player's list with a state
    /// (<see cref="InstanceMatcher.Vouched"/>, <see cref="InstanceMatcher.PossibleFiles"/>: all of it, the character's part,
    /// the observable part) takes in all of the character's links, so a state these slots disagree with cannot match any
    /// reordering of them, and one they agree with slot by slot matches the inventory now as much as the reordering.
    /// <c>MatchRetainedPart</c> compares the backpack alone and the links alone (<paramref name="byPart"/>): then each part
    /// of these slots is paired on its own, with the durability and fuel of any of them. Kiln player storage is never in
    /// question: an unseen reordering cannot move an item between it and the character (<see cref="LinkZone"/>).</remarks>
    internal static int SavedStateCouldAlias((int Slot, InstanceFields Fields)[] now, IReadOnlyList<IReadOnlyList<WitnessEntry>> saved, bool byPart)
    {
        var parts = new List<int[]> { Enumerable.Range(0, now.Length).ToArray() };
        if (byPart)
        {
            var backpack = Enumerable.Range(0, now.Length).Where(i => LinkGroup(now[i].Slot) < 0).ToArray();
            if (backpack.Length > 0 && backpack.Length < now.Length)
            {
                parts.Add(backpack);
                parts.Add(Enumerable.Range(0, now.Length).Where(i => LinkGroup(now[i].Slot) >= 0).ToArray());
            }
        }
        for (var s = 0; s < saved.Count; s++)
        {
            Dictionary<int, InstanceFields>? at = null;
            foreach (var part in parts)
            {
                at ??= saved[s].GroupBy(e => e.Slot).ToDictionary(g => g.Key, g => g.First().Fields);
                var then = new InstanceFields[part.Length];
                var differs = false;
                var holds = true;
                for (var i = 0; i < part.Length; i++)
                {
                    var slot = now[part[i]];
                    if (!at.TryGetValue(slot.Slot, out var f) || f.Stable != slot.Fields.Stable)
                    {
                        holds = false;
                        break;
                    }
                    then[i] = f;
                    if (!InstanceMatcher.SameFull(f, slot.Fields)) differs = true;
                }
                if (holds && differs && PairsInto(then, now))
                    return s;
            }
        }
        return -1;
    }

    /// <summary>Whether each of <paramref name="then"/> pairs with its own item of <paramref name="now"/> of the same full
    /// fingerprint (<see cref="InstanceMatcher.SameFull"/>).</summary>
    private static bool PairsInto(InstanceFields[] then, (int Slot, InstanceFields Fields)[] now)
    {
        var owner = new int[now.Length];
        Array.Fill(owner, -1);
        bool Pair(int t, bool[] seen)
        {
            for (var n = 0; n < now.Length; n++)
            {
                if (seen[n] || !InstanceMatcher.SameFull(then[t], now[n].Fields)) continue;
                seen[n] = true;
                if (owner[n] < 0 || Pair(owner[n], seen))
                {
                    owner[n] = t;
                    return true;
                }
            }
            return false;
        }
        for (var t = 0; t < then.Length; t++)
            if (!Pair(t, new bool[now.Length]))
                return false;
        return true;
    }

    private static bool CheckLinkOrder((int Slot, uint Id)[] items, IReadOnlyDictionary<int, EntityId>? storageHolders,
        out string runs, out string why)
    {
        var groups = items.GroupBy(i => LinkGroup(i.Slot))
            .Select(g =>
            {
                var sorted = g.OrderBy(i => i.Slot).ToArray();
                uint lo = uint.MaxValue, hi = 0;
                foreach (var it in sorted)
                {
                    if (it.Id < lo) lo = it.Id;
                    if (it.Id > hi) hi = it.Id;
                }
                return (Group: g.Key, Items: sorted, Lo: lo, Hi: hi);
            })
            .OrderBy(g => g.Lo)
            .ToArray();
        runs = string.Join(", ", groups.Select(g =>
            $"{GroupName(g.Group)} {g.Lo}{(g.Hi != g.Lo ? $"-{g.Hi}" : "")} ({g.Items.Length})"));
        // 1. within a group, ids strictly ascending in slot order: no two of its items changed places
        foreach (var (group, sorted, _, _) in groups)
            for (var i = 1; i < sorted.Length; i++)
                if (sorted[i].Id <= sorted[i - 1].Id)
                {
                    why = $"in {GroupName(group)} the item in slot {sorted[i].Slot} (entity {sorted[i].Id}) is older than the one in slot " +
                          $"{sorted[i - 1].Slot} (entity {sorted[i - 1].Id}): items changed places since they were made; ids by link: {runs}";
                    return false;
                }
        // 2. the groups were made one after the other: an item moved between two groups of several items overlaps them
        for (var g = 1; g < groups.Length; g++)
        {
            var below = groups[g - 1];
            var above = groups[g];
            if (below.Hi >= above.Lo)
            {
                why = $"the ids of {GroupName(below.Group)} and {GroupName(above.Group)} overlap: items changed places between links since " +
                      $"they were made; ids by link: {runs}";
                return false;
            }
        }
        // 3a. vanilla character items form one run: an item brought into vanilla slots from elsewhere lies far outside it
        var vanilla = items.Where(i => !IsStorageSlot(i.Slot)).ToArray();
        uint vanillaMax = 0;
        if (vanilla.Length > 0)
        {
            var lo = vanilla.Min(i => i.Id);
            vanillaMax = vanilla.Max(i => i.Id);
            var span = (long)vanillaMax - lo;
            if (span > vanilla.Length - 1 + PlayerSpanSlack)
            {
                why = $"entity ids {lo} to {vanillaMax} for {vanilla.Length} item(s): an item came in from elsewhere since " +
                      $"the join; ids by link: {runs}";
                return false;
            }
            if (storageHolders is not null && storageHolders.Values.Any(h => !h.IsNone && h.Value <= vanillaMax))
            {
                why = $"character item entity ids up to {vanillaMax} are not older than a live storage holder: an item came in from " +
                      $"elsewhere since the join; ids by link: {runs}";
                return false;
            }
        }
        // 3b. each Kiln player-storage holder restores after the character load, right after its own holder entity
        foreach (var (group, sorted, lo, hi) in groups)
        {
            if (!IsStorageGroup(group)) continue;
            if (vanilla.Length > 0 && lo <= vanillaMax)
            {
                why = $"in {GroupName(group)} entity ids {lo} to {hi} are not newer than the character's loaded items " +
                      $"(up to {vanillaMax}): an item came in from elsewhere since the restore; ids by link: {runs}";
                return false;
            }
            if (storageHolders is not null)
            {
                if (!storageHolders.TryGetValue(group, out var holder) || holder.IsNone)
                {
                    why = $"{GroupName(group)} has no live storage holder for entity ids {lo} to {hi}; ids by link: {runs}";
                    return false;
                }
                if (lo <= holder.Value || (long)hi - holder.Value > (long)sorted.Length * 2 + PlayerSpanSlack ||
                    storageHolders.Any(kv => kv.Key != group && !kv.Value.IsNone && kv.Value.Value > holder.Value && kv.Value.Value <= hi))
                {
                    why = $"in {GroupName(group)} entity ids {lo} to {hi} were not made with storage holder {holder}: an item came in from elsewhere since " +
                          $"the restore; ids by link: {runs}";
                    return false;
                }
            }
            else
            {
                var span = (long)hi - lo;
                if (span > sorted.Length - 1 + PlayerSpanSlack)
                {
                    why = $"in {GroupName(group)} entity ids {lo} to {hi} for {sorted.Length} item(s): an item came in from elsewhere since " +
                          $"the restore; ids by link: {runs}";
                    return false;
                }
            }
        }
        why = "";
        return true;
    }
}

internal static class InstanceMatcher
{
    /// <summary>Durability and fuel ratios count as unchanged within this much (the loader rebuilds them from a ratio and
    /// may round by one unit).</summary>
    internal const double RatioTolerance = 0.002;

    /// <summary>The reason Kiln before 0.2.0-dev.32.18 gave a record it set aside because one of its states had not been
    /// read. Saved with the record ("why"); a record with exactly this reason is checked once more (<see cref="MatchRecord.Retry"/>).</summary>
    internal const string LegacyUnreadReason = "one of the states the character may come back as was not read (a save that could not read the inventory)";

    internal const string NoListReason = "it was saved without the holder's list of items, so whether a look-alike stood beside it is not known";

    internal const string UnreadReason = "a save could read neither the inventory nor this item in it, so the character may have come back " +
                                         "with a file Kiln never saw: which item is this one is not known";

    internal const string UnreadGoneReason = "it was gone from the player's inventory at the save, and a save could not read the inventory, so " +
                                             "the inventory can never be shown unchanged";

    /// <summary>The start of the reason a <see cref="MatchRecord.Retry"/> record keeps when this check does not bring it
    /// back (it is not checked again).</summary>
    internal const string RetriedPrefix = "set aside by an earlier Kiln because a save could not read the inventory; checked again: ";

    /// <summary>Reasons Kiln before 0.2.0-dev.33.11 gave a static world holder set aside solely because of the old
    /// 0.5 m static crowding/search radius (checked once more under <see cref="HolderKey.StaticRadius"/>).</summary>
    internal const string LegacyStaticCrowdedReason = "another entity of its template stood within 0.5 m of it at the save";
    private const string LegacyStaticCrowdedReasonComma = "another entity of its template stood within 0,5 m of it at the save";
    private const string LegacyStaticMultiSuffix = " entities of its template within 0.5 m: not certain which one it is";
    private const string LegacyStaticMultiSuffixComma = " entities of its template within 0,5 m: not certain which one it is";
    internal const string RetriedStaticPrefix = "set aside by an earlier Kiln because of the 0.5 m static holder radius; checked again: ";

    internal static bool IsLegacyStaticHolderReason(string? reason)
    {
        if (reason is null) return false;
        if (reason == LegacyStaticCrowdedReason || reason == LegacyStaticCrowdedReasonComma) return true;
        var suffix = reason.EndsWith(LegacyStaticMultiSuffix, StringComparison.Ordinal) ? LegacyStaticMultiSuffix
            : reason.EndsWith(LegacyStaticMultiSuffixComma, StringComparison.Ordinal) ? LegacyStaticMultiSuffixComma
            : null;
        if (suffix is null) return false;
        return int.TryParse(reason[..^suffix.Length], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 2;
    }

    internal static bool IsLegacyStaticRecordReason(string? reason) =>
        reason is not null && reason.StartsWith("holder: ", StringComparison.Ordinal) && IsLegacyStaticHolderReason(reason["holder: ".Length..]);

    /// <summary>The start of the reason of a record saved by a Kiln before 0.2.0-dev.32.18 with a state it did not read
    /// (<see cref="LegacyNotReadSlot"/>) that the same check sets aside at its first match.</summary>
    internal const string LegacyCheckedPrefix = "a save of an earlier Kiln could not read the inventory; checked by its one item: ";

    /// <summary>A record's slot at a player's state whose list a save could not read and in which it did not read the
    /// item either (since 0.2.0-dev.32.18).</summary>
    internal const int NotReadSlot = -3;

    /// <summary>A record's slot at a player's state whose save read their own inventory whole, but not their extra storage
    /// (not restored yet), when neither the item nor a look-alike of it was in that inventory (since 0.2.0-dev.33.29). The
    /// file of that state holds nothing the item could be mistaken for. An older Kiln takes it for
    /// <see cref="NotReadSlot"/>.</summary>
    internal const int NothingLikeItSlot = -4;

    /// <summary>The same, as a Kiln before 0.2.0-dev.32.18 wrote it: for every state it did not read, among them the one a
    /// leave's teardown left at every quit of a hosted world (a save after the player entity was gone, which sends
    /// nothing). A record with one gets one check by rule 2 (<see cref="Match"/>).</summary>
    internal const int LegacyNotReadSlot = -2;

    /// <summary>Whether the holder's list now equals a witness: the same slots, each with the same item id and full
    /// fingerprint (stable part equal, durability and fuel ratios within <see cref="RatioTolerance"/>).</summary>
    public static bool SameAsWitness(IReadOnlyList<WitnessEntry> witness, IReadOnlyList<MatchItem> items)
    {
        if (witness.Count != items.Count) return false;
        var a = witness.OrderBy(w => w.Slot).ToArray();
        var b = items.OrderBy(i => i.Slot).ToArray();
        for (var i = 0; i < a.Length; i++)
            if (a[i].Slot != b[i].Slot || !SameFull(a[i].Fields, b[i].Fields))
                return false;
        return true;
    }

    /// <summary>The full fingerprint: the stable part, and durability and fuel as ratios.</summary>
    public static bool SameFull(in InstanceFields a, in InstanceFields b) =>
        a.Stable == b.Stable && SameRatio(a.Durability, a.DurabilityMax, b.Durability, b.DurabilityMax) &&
        SameRatio(a.Fuel, a.FuelMax, b.Fuel, b.FuelMax);

    private static bool SameRatio(int cur1, int max1, int cur2, int max2)
    {
        if (max1 <= 0 || max2 <= 0) return max1 <= 0 && max2 <= 0 && cur1 == cur2;
        return Math.Abs((double)cur1 / max1 - (double)cur2 / max2) <= RatioTolerance;
    }

    /// <summary>Whether a record's holder state is vouched for between the save and the load (the first half of rule 1):
    /// its witness exists and is settled, and the holder's list now equals that witness; for a world holder also its
    /// observation is the generation the world file vouches for (<paramref name="trustedGeneration"/>: given only when the
    /// loaded generation is Exact or Staged), so an edit of the world file that keeps its header shows as a changed list.
    /// Rule 1 also needs the holder's items as the loader made them.</summary>
    /// <remarks><c>world</c>: a world holder (a chest, an NPC); false for a player, whose state is vouched for by its
    /// witnesses alone.</remarks>
    public static bool Trusted(in MatchRecord r, IReadOnlyDictionary<uint, Witness> witnesses, IReadOnlyList<MatchItem> items, uint? trustedGeneration,
        bool world) => Vouched(r, witnesses, items, trustedGeneration, world).Kind == Vouch.Slot;

    private static bool IsObservable(int slot, IReadOnlySet<int>? activeStorageGroups) =>
        activeStorageGroups is null || !LoadOrder.IsStorageSlot(slot) || activeStorageGroups.Contains(LoadOrder.LinkGroup(slot));

    /// <summary>Whether <paramref name="savedSlot"/> and <paramref name="liveSlot"/> are opposite half-bands
    /// (ordinary &lt;-&gt; temporary parked-return) of the same logical player-storage band and the live half-band is active.
    /// Used only in Rule 2 so a parked item returning via a temporary holder (or recovering into its ordinary holder)
    /// can reattach to its partner half-band without making the inactive half-band observable to unrelated slots.</summary>
    private static bool IsPartnerActiveSlot(int savedSlot, int liveSlot, IReadOnlySet<int> activeStorageGroups) =>
        LoadOrder.IsStorageSlot(savedSlot) && LoadOrder.IsStorageSlot(liveSlot) &&
        LoadOrder.LinkGroup(liveSlot) == LoadOrder.StorageBandPartner(LoadOrder.LinkGroup(savedSlot)) &&
        activeStorageGroups.Contains(LoadOrder.LinkGroup(liveSlot));

    internal const uint JoinIdBase = 0x80000000u;

    /// <summary>The join counter's part of a join witness id (the rest: <see cref="JoinIdBase"/> and, at times,
    /// <see cref="OrderedJoinMark"/>).</summary>
    internal const uint JoinCountMask = 0xFFFFu;

    /// <summary>What join <paramref name="count"/>'s witness id carries besides <see cref="JoinIdBase"/> and the counter
    /// when the character's links were made in the loader's order at that join (<see cref="LoadOrder.InLoaderOrder"/>), so
    /// look-alikes in two of them are read as they were loaded (0.2.0-dev.33.25; an earlier Kiln reads it as any join
    /// witness). It is tied to the counter: an earlier Kiln that loads such a store counts on from the whole id, and the
    /// ids it makes that way, with no such check, do not carry it (<see cref="IsOrderedJoin"/>).</summary>
    internal static uint OrderedJoinMark(uint count) => 0x40000000u | ((~count & 0x3FFFu) << 16);

    /// <summary>Whether <paramref name="id"/> is a join witness id with its <see cref="OrderedJoinMark"/>.</summary>
    internal static bool IsOrderedJoin(uint id) =>
        id >= JoinIdBase && (id & ~(JoinIdBase | JoinCountMask)) == OrderedJoinMark(id & JoinCountMask);

    /// <summary>Whether <paramref name="stable"/> appears in two or more distinct player link groups in
    /// <paramref name="entries"/>; with <paramref name="linksOrdered"/>, the character's own links count as one.</summary>
    internal static bool HasCrossGroup(IReadOnlyList<WitnessEntry> entries, StableFingerprint stable, bool linksOrdered = false)
    {
        var first = int.MinValue;
        foreach (var e in entries)
        {
            if (e.Fields.Stable != stable) continue;
            var g = LoadOrder.LinkGroup(e.Slot);
            if (linksOrdered && !LoadOrder.IsStorageGroup(g)) g = -1;
            if (first == int.MinValue) first = g;
            else if (g != first) return true;
        }
        return false;
    }

    /// <summary>Whether witness <paramref name="w"/> is settled for <paramref name="stable"/>: a join witness
    /// (<see cref="JoinIdBase"/>) may have recorded <c>Settled = true</c> while cross-group look-alikes with identical
    /// durability/fuel stood in two links, so it is settled for every single-group fingerprint and unsettled for any
    /// fingerprint that appeared across multiple link groups in that join. In an <see cref="IsOrderedJoin"/> witness only
    /// Kiln player storage against the rest counts.</summary>
    private static bool IsSettledFor(uint obsId, Witness w, StableFingerprint stable) =>
        w.Settled && (obsId < JoinIdBase || !HasCrossGroup(w.Entries, stable, IsOrderedJoin(obsId)));

    /// <summary>Whether <paramref name="candidate"/> may be strictly newer than <paramref name="baseline"/>.
    /// When both witnesses carry a monotonic per-holder <see cref="Witness.Order"/>, ordering is exact even across
    /// interleaved world saves (&lt; <see cref="JoinIdBase"/>) and join/storage witnesses (&gt;= <see cref="JoinIdBase"/>).
    /// In mixed legacy/ordered holders, an ordered candidate may always be newer than an unordered legacy baseline;
    /// otherwise same-domain ids compare numerically and cross-domain pairs return <c>true</c> because save generations
    /// and join/storage ids are independent counters and cannot prove one precedes the other.</summary>
    private static bool IsNewerObservation(uint candidate, uint baseline, IReadOnlyDictionary<uint, Witness> witnesses)
    {
        if (candidate == 0) return false;
        if (baseline == 0) return true;
        if (candidate == baseline) return false;
        var cOrder = witnesses.TryGetValue(candidate, out var cw) ? cw.Order : 0;
        var bOrder = witnesses.TryGetValue(baseline, out var bw) ? bw.Order : 0;
        if (cOrder > 0 && bOrder > 0) return cOrder > bOrder;
        if (cOrder > 0) return true;
        var candJoin = candidate >= JoinIdBase;
        var baseJoin = baseline >= JoinIdBase;
        return candJoin != baseJoin || candidate > baseline;
    }

    /// <summary>Whether the live items in storage link group <paramref name="group"/> could have materialized from
    /// <paramref name="witness"/>'s entries in that group (via exact restore, band shrink/overflow parking, per-slot
    /// filtering/quarantine, or parked-entry slot remapping into free lower slots).</summary>
    private static bool BandCouldMaterialize(IReadOnlyList<WitnessEntry> witness, IReadOnlyList<MatchItem> items, int group)
    {
        var live = items.Where(i => LoadOrder.LinkGroup(i.Slot) == group).ToArray();
        if (live.Length == 0) return true;
        var saved = witness.Where(w => LoadOrder.LinkGroup(w.Slot) == group).ToArray();
        if (saved.Length < live.Length) return false;
        var matchSaved = new int[saved.Length];
        Array.Fill(matchSaved, -1);
        bool TryMatch(int li, bool[] seen)
        {
            for (var si = 0; si < saved.Length; si++)
            {
                if (seen[si] || !SameFull(saved[si].Fields, live[li].Fields)) continue;
                seen[si] = true;
                if (matchSaved[si] < 0 || TryMatch(matchSaved[si], seen))
                {
                    matchSaved[si] = li;
                    return true;
                }
            }
            return false;
        }
        for (var li = 0; li < live.Length; li++)
            if (!TryMatch(li, new bool[saved.Length]))
                return false;
        return true;
    }

    private static bool SameFiltered(IReadOnlyList<WitnessEntry> witness, IReadOnlyList<MatchItem> items, Func<int, bool> include)
    {
        var a = witness.Where(w => include(w.Slot)).OrderBy(w => w.Slot).ToArray();
        var b = items.Where(i => include(i.Slot)).OrderBy(i => i.Slot).ToArray();
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i].Slot != b[i].Slot || !SameFull(a[i].Fields, b[i].Fields))
                return false;
        return true;
    }

    /// <summary>What the record's states say about the holder now. A world holder: its one observation, the world file's own
    /// generation, settled, with an equal list. A player: every state the client may have brought back as its file whose
    /// list equals the inventory now; all settled; they must agree on the item's slot (or all lack it).</summary>
    public static (Vouch Kind, int Slot, string Why) Vouched(in MatchRecord r, IReadOnlyDictionary<uint, Witness> witnesses, IReadOnlyList<MatchItem> items,
        uint? trustedGeneration, bool world, IReadOnlySet<int>? activeStorageGroups = null)
    {
        if (world)
            return r.Seen != 0 && witnesses.TryGetValue(r.Seen, out var w) && w.Settled && SameAsWitness(w.Entries, items) &&
                   trustedGeneration is { } g && r.Seen == g
                ? (Vouch.Slot, r.Slot, $"the holder is as it was saved: the item in its own slot {r.Slot}")
                : (Vouch.No, -1, "");
        var obs = r.Observations.ToList();
        if (obs.Count == 0 || obs.Any(o => !witnesses.ContainsKey(o.Seen))) return (Vouch.No, -1, "");
        var stable = r.Stable;
        // a state read one step early (or a join where this item's fingerprint appeared across two links) may differ
        // from the file the client got by a swap nobody saw
        if (obs.Any(o => !IsSettledFor(o.Seen, witnesses[o.Seen], stable))) return (Vouch.No, -1, "");

        bool Observable(int slot) => IsObservable(slot, activeStorageGroups);
        int ObservedSlot(int slot) => slot >= 0 && !Observable(slot) ? -1 : slot;
        static bool Vanilla(int slot) => !LoadOrder.IsStorageSlot(slot);

        var same = obs.Where(o => SameFiltered(witnesses[o.Seen].Entries, items, Observable)).ToList();
        var vanillaSame = obs.Where(o => SameFiltered(witnesses[o.Seen].Entries, items, Vanilla)).ToList();
        var seen = r.Seen;

        if (same.Count > 0)
        {
            var slots = same.Select(o => ObservedSlot(o.Slot)).Distinct().ToList();
            if (slots.Count > 1)
                return (Vouch.Ambiguous, -1, $"the inventory is as it was at {same.Count} saved states that put the item in different places " +
                                             $"(slots {string.Join(", ", slots.Select(x => x < 0 ? "none" : x.ToString()))}); which one the character came back as is not known");
            var target = slots[0];
            if (target < 0)
                return (Vouch.Absent, -1, "the inventory is as it was when the item was not in it");
            // If the record's latest saved slot (or a strictly newer observation in Alt) lives in an inactive/unloaded
            // storage band, we cannot inspect that band to prove the item is not still parked there.
            if (activeStorageGroups is not null &&
                ((r.Slot >= 0 && !Observable(r.Slot)) ||
                 obs.Any(o => o.Slot >= 0 && !Observable(o.Slot) && IsNewerObservation(o.Seen, seen, witnesses))))
                return (Vouch.No, -1, "");
            // An unwitnessed latest storage slot (Seen == 0) is absent from obs; matching an older witness cannot
            // prove the item did not stay in (or get lost from) storage while a look-alike took the older slot.
            if (seen == 0 && LoadOrder.IsStorageSlot(r.Slot))
                return (Vouch.No, -1, "");
            // A client's vanilla character file holds only slots < StorageSlotBase; Kiln player storage is paired by
            // its vanilla hash and restored separately, so a change in storage cannot rule out an earlier vanilla state
            // with identical vanilla items (e.g. swapped twins before a crash). Symmetrically, for a storage target,
            // a change in vanilla or another storage band cannot rule out another state with identical items in that band.
            if (!LoadOrder.IsStorageSlot(target))
            {
                var vanillaSlots = vanillaSame.Select(o => o.Slot).Distinct().ToList();
                if (vanillaSlots.Count > 1)
                    return (Vouch.Ambiguous, -1, $"the character inventory is as it was at {vanillaSame.Count} saved states that put the item in different places " +
                                                 $"(slots {string.Join(", ", vanillaSlots.Select(x => x < 0 ? "none" : x.ToString()))}); which one the character came back as is not known");
                // If the record's latest saved slot (or a strictly newer observation in Alt) moved into storage, an
                // older vanilla state matching now cannot rule out that the item remained parked/overflowed in storage
                // while a look-alike took the vanilla slot.
                if (LoadOrder.IsStorageSlot(r.Slot) ||
                    obs.Any(o => LoadOrder.IsStorageSlot(o.Slot) && IsNewerObservation(o.Seen, seen, witnesses)))
                    return (Vouch.No, -1, "");
                // An unloaded/parked storage band holding a look-alike at a matching state cannot be proved unswapped.
                if (activeStorageGroups is not null &&
                    vanillaSame.Any(o => witnesses[o.Seen].Entries.Any(e => !Observable(e.Slot) && e.Fields.Stable == stable)))
                    return (Vouch.No, -1, "");
            }
            else
            {
                var targetGroup = LoadOrder.LinkGroup(target);
                var partnerGroup = LoadOrder.StorageBandPartner(targetGroup);
                var storageSame = obs.Where(o => SameFiltered(witnesses[o.Seen].Entries, items,
                    s => LoadOrder.LinkGroup(s) == targetGroup)).ToList();
                var storageSlots = storageSame.Select(o => o.Slot).Distinct().ToList();
                if (storageSlots.Count > 1)
                    return (Vouch.Ambiguous, -1, $"the player storage is as it was at {storageSame.Count} saved states that put the item in different places " +
                                                 $"(slots {string.Join(", ", storageSlots.Select(x => x < 0 ? "none" : x.ToString()))}); which one the storage came back as is not known");
                // If the record's latest saved slot (or a strictly newer observation in Alt) differs from the vouched
                // storage slot, defer to Rule 2 rather than vouching an older storage slot that could now hold a
                // look-alike (e.g. after band shrink/overflow or storage rollback).
                if (r.Slot != target || obs.Any(o => o.Slot >= 0 && o.Slot != target && IsNewerObservation(o.Seen, seen, witnesses)))
                    return (Vouch.No, -1, "");
                if (activeStorageGroups is not null &&
                    (storageSame.Any(o => witnesses[o.Seen].Entries.Any(e => !Observable(e.Slot) && e.Fields.Stable == stable)) ||
                     vanillaSame.Any(o => witnesses[o.Seen].Entries.Any(e => !Observable(e.Slot) && e.Fields.Stable == stable))))
                    return (Vouch.No, -1, "");
                // Another state with the same vanilla inventory (which pairs player storage) placing this item elsewhere
                // or absent cannot be ruled out by storage-only agreement (e.g. band shrink/overflow or storage rollback).
                if (vanillaSame.Select(o => o.Slot).Distinct().Skip(1).Any())
                    return (Vouch.No, -1, "");
                // Another state whose targetGroup entries could materialize the live targetGroup entries (via band
                // shrink/overflow, per-slot filtering/quarantine, or parked-entry slot remapping) while placing this
                // item elsewhere or absent alongside a look-alike in targetGroup cannot be ruled out.
                if (obs.Any(o => o.Slot != target &&
                                 BandCouldMaterialize(witnesses[o.Seen].Entries, items, targetGroup) &&
                                 witnesses[o.Seen].Entries.Any(e => LoadOrder.LinkGroup(e.Slot) == targetGroup &&
                                                                    e.Slot != o.Slot && e.Fields.Stable == stable)))
                    return (Vouch.No, -1, "");
                // Ordinary and temporary parked-return half-bands share one logical storage band and can re-materialize
                // into each other across park/release/re-enable; if any saved state had this item or a look-alike in
                // the partner half-band, defer to Rule 2's look-alike doubt.
                if (obs.Any(o => (o.Slot >= 0 && LoadOrder.LinkGroup(o.Slot) == partnerGroup) ||
                                 witnesses[o.Seen].Entries.Any(e => LoadOrder.LinkGroup(e.Slot) == partnerGroup && e.Fields.Stable == stable)))
                    return (Vouch.No, -1, "");
            }
            return (Vouch.Slot, target, target == r.Slot
                ? $"the inventory is as it was saved: the item in its own slot {r.Slot}"
                : $"the inventory is as the character's file of an earlier save had it: the item in slot {target}");
        }

        // Player storage changed (e.g., emptied elsewhere or older copy restored on timeout) while the vanilla
        // character inventory matches saved state(s). Safe for a purely vanilla item only when no look-alike lived in
        // storage at any saved state or now.
        if (vanillaSame.Count > 0)
        {
            var vanillaSlots = vanillaSame.Select(o => o.Slot).Distinct().ToList();
            if (vanillaSlots.Count == 1 && vanillaSlots[0] >= 0 && !LoadOrder.IsStorageSlot(vanillaSlots[0]) &&
                !LoadOrder.IsStorageSlot(r.Slot) &&
                !obs.Any(o => LoadOrder.IsStorageSlot(o.Slot) ||
                              witnesses[o.Seen].Entries.Any(e => LoadOrder.IsStorageSlot(e.Slot) && e.Fields.Stable == stable)) &&
                !items.Any(i => LoadOrder.IsStorageSlot(i.Slot) && i.Fields.Stable == stable))
            {
                var target = vanillaSlots[0];
                return (Vouch.Slot, target, target == r.Slot
                    ? $"the character inventory is as it was saved: the item in its own slot {r.Slot}"
                    : $"the character inventory is as the character's file of an earlier save had it: the item in slot {target}");
            }
        }

        return (Vouch.No, -1, "");
    }

    private static bool InvolvesStorage(in MatchRecord r, IReadOnlyDictionary<uint, Witness> witnesses, IReadOnlyList<MatchItem> items)
    {
        var stable = r.Stable;
        return LoadOrder.IsStorageSlot(r.Slot)
            || r.Observations.Any(o => LoadOrder.IsStorageSlot(o.Slot)
                || (witnesses.TryGetValue(o.Seen, out var w) && w.Entries.Any(e => LoadOrder.IsStorageSlot(e.Slot) && e.Fields.Stable == stable)))
            || items.Any(i => LoadOrder.IsStorageSlot(i.Slot) && i.Fields.Stable == stable);
    }

    private static bool OnlyInInactiveStorage(in MatchRecord r, IReadOnlyList<MatchItem> items, IReadOnlySet<int>? activeStorageGroups)
    {
        if (activeStorageGroups is null || r.Slot < 0 || IsObservable(r.Slot, activeStorageGroups)) return false;
        if (r.Observations.Any(o => o.Slot >= 0 && IsObservable(o.Slot, activeStorageGroups))) return false;
        var stable = r.Stable;
        // If a candidate of this item's kind now stands in the active partner half-band (ordinary <-> temporary
        // parked-return of the same logical storage band), let Rule 2 evaluate it (reattach if sole, set aside if twins).
        foreach (var item in items)
        {
            if (item.Fields.Stable != stable) continue;
            if (IsPartnerActiveSlot(r.Slot, item.Slot, activeStorageGroups)) return false;
            foreach (var o in r.Observations)
                if (o.Slot >= 0 && IsPartnerActiveSlot(o.Slot, item.Slot, activeStorageGroups))
                    return false;
        }
        return true;
    }

    /// <summary>The record's states that rule 2's look-alike doubt has to consider: every one, except for a player whose
    /// inventory is as the loader made it from the client's file (<paramref name="asMade"/>, which for a player also means
    /// the loaded generation is the newest). Then the file is the inventory now, so it is not a settled state whose list
    /// differs from it; it is a state equal to it, or an unsettled one (read a step before the file was made). If no state
    /// is either, the file is none Kiln knows, and every state counts.</summary>
    /// <remarks>Without this, a look-alike that stood beside the item at an older save and left the inventory before the
    /// leave set the record aside, although no file the client can have holds it (the second real rejoin of
    /// 2026-11-12).</remarks>
    internal static IEnumerable<(uint Seen, int Slot)> PossibleFiles(in MatchRecord r, IReadOnlyDictionary<uint, Witness> witnesses,
        IReadOnlyList<MatchItem> items, bool asMade, bool world, IReadOnlySet<int>? activeStorageGroups = null)
    {
        // a state whose list was not read has nothing to doubt with: the save read the item in it (else no rule 2 at all)
        var all = r.Observations.Where(o => witnesses.ContainsKey(o.Seen)).ToList();
        if (world || !asMade) return all;
        var stable = r.Stable;
        if (InvolvesStorage(r, witnesses, items))
        {
            // An unwitnessed latest storage slot (Seen == 0) has no witness reflecting its storage state, so matching
            // an earlier state must never rule out other witnesses (e.g. an absent-record look-alike).
            if (r.Seen == 0 && LoadOrder.IsStorageSlot(r.Slot))
                return all;
            // When storage is involved (either the record or a look-alike lived in storage) and NO saved state matches
            // the observable inventory (including active storage bands), vanilla-only agreement must never rule out a
            // state whose storage had twins. Even when one state matches, keep any state whose vanilla, matching storage
            // band, latest saved state, partner half-band, or unobservable storage band could still account for the
            // item or a look-alike.
            if (!all.Any(o => SameFiltered(witnesses[o.Seen].Entries, items, s => IsObservable(s, activeStorageGroups))))
                return all;
            var itemGroups = items.Where(i => LoadOrder.IsStorageSlot(i.Slot) && i.Fields.Stable == stable)
                .Select(i => LoadOrder.LinkGroup(i.Slot)).Distinct().ToArray();
            if (r.Slot >= 0 && (LoadOrder.IsStorageSlot(r.Slot)
                ? !itemGroups.Contains(LoadOrder.LinkGroup(r.Slot))
                : !items.Any(i => !LoadOrder.IsStorageSlot(i.Slot) && i.Fields.Stable == stable)))
                return all;
            var partnerGroups = itemGroups.Select(LoadOrder.StorageBandPartner).ToHashSet();
            var latestSeen = r.Seen;
            var storagePossible = all.Where(o => !IsSettledFor(o.Seen, witnesses[o.Seen], stable)
                || o.Seen == latestSeen
                || IsNewerObservation(o.Seen, latestSeen, witnesses)
                || SameFiltered(witnesses[o.Seen].Entries, items, static s => !LoadOrder.IsStorageSlot(s))
                || itemGroups.Any(group => SameFiltered(witnesses[o.Seen].Entries, items,
                    s => LoadOrder.LinkGroup(s) == group))
                || itemGroups.Any(group => BandCouldMaterialize(witnesses[o.Seen].Entries, items, group) &&
                    !items.Any(i => i.Slot == o.Slot && i.Fields.Stable == stable) &&
                    witnesses[o.Seen].Entries.Any(e => LoadOrder.LinkGroup(e.Slot) == group &&
                                                       e.Slot != o.Slot && e.Fields.Stable == stable))
                || (partnerGroups.Count > 0 &&
                    ((o.Slot >= 0 && partnerGroups.Contains(LoadOrder.LinkGroup(o.Slot))) ||
                     witnesses[o.Seen].Entries.Any(e => partnerGroups.Contains(LoadOrder.LinkGroup(e.Slot)) && e.Fields.Stable == stable)))
                || (activeStorageGroups is not null &&
                    ((o.Slot >= 0 && !IsObservable(o.Slot, activeStorageGroups)) ||
                     witnesses[o.Seen].Entries.Any(e => !IsObservable(e.Slot, activeStorageGroups) && e.Fields.Stable == stable)))).ToList();
            return storagePossible.Count > 0 ? storagePossible : all;
        }
        var possible = all.Where(o => !IsSettledFor(o.Seen, witnesses[o.Seen], stable)
            || SameFiltered(witnesses[o.Seen].Entries, items, static s => !LoadOrder.IsStorageSlot(s))).ToList();
        return possible.Count > 0 ? possible : all;
    }

    /// <summary>How many items of this kind a saved state had beside the record's own item, which stood in
    /// <paramref name="slot"/> (below 0: not there). The own item may have been of another kind then (its level, perks, gem
    /// or dye changed after that save); the one look-alike counts all the same.</summary>
    private static int LookAlikesBeside(int slot, Witness state, StableFingerprint kind) =>
        state.Entries.Count(e => e.Slot != slot && e.Fields.Stable == kind);

    /// <summary>Whether any saved state of the holder has two items of the record's kind, or one beside the record's own
    /// item or without it.</summary>
    private static bool LookAlikeSeen(in MatchRecord r, IReadOnlyDictionary<uint, Witness> witnesses)
    {
        var stable = r.Stable;
        return witnesses.Values.Any(w => w.Entries.Count(e => e.Fields.Stable == stable) > 1) ||
               r.Observations.Any(o => witnesses.TryGetValue(o.Seen, out var w) && LookAlikesBeside(o.Slot, w, stable) > 0);
    }

    /// <summary>Decides every record of one holder. Pure: nothing is read or changed.</summary>
    /// <param name="records">The holder's saved records (waiting and set aside alike).</param>
    /// <param name="witnesses">Observation -> the holder's whole list of item entities at that save.</param>
    /// <param name="items">The holder's item entities now.</param>
    /// <param name="trustedGeneration">The generation whose observations the world file vouches for; null for a player,
    /// or for a world whose loaded generation is older than its file (or none).</param>
    /// <param name="asMade">The holder's items are as the loader made them in this session (<see cref="LoadOrder"/>):
    /// nothing changed places and nothing came in between the load and now. Without it rule 1 does not apply, and rule 2's
    /// look-alike doubt looks at every state of a player's record (<see cref="PossibleFiles"/>).</param>
    /// <param name="world">A world holder: rule 1 needs the world file's own generation and an equal list (a player: the
    /// list alone).</param>
    /// <param name="activeStorageGroups">For a player backed by <see cref="StorageInstanceWorld"/>: the Kiln storage
    /// link groups that have a live holder right now (null when storage bands are not tracked separately).</param>
    /// <param name="crossGroupLookAlikes">Optional set of <see cref="StableFingerprint"/>s that appeared in two or more
    /// distinct link groups in <see cref="LoadOrder.AsMadeByLinks"/> where no unseen swap can exchange differing
    /// durability/fuel (identical within each <see cref="LoadOrder.LinkZone"/>, or one link per zone), or where such a swap
    /// cannot make the inventory look like a saved state it is not (<see cref="LoadOrder.SavedStateCouldAlias"/>): for records
    /// matching these fingerprints, rule 1 is disabled and <see cref="PossibleFiles"/> treats <paramref name="asMade"/> as
    /// <c>false</c>, while unrelated single-group fingerprints keep rule 1.</param>
    public static MatchOutcome[] Match(IReadOnlyList<MatchRecord> records, IReadOnlyDictionary<uint, Witness> witnesses,
        IReadOnlyList<MatchItem> items, uint? trustedGeneration, bool asMade, bool world, IReadOnlySet<int>? activeStorageGroups = null,
        IReadOnlySet<StableFingerprint>? crossGroupLookAlikes = null)
    {
        var outcome = new MatchOutcome?[records.Count];
        var bySlot = new Dictionary<int, int>();
        for (var i = 0; i < items.Count; i++)
            if (!bySlot.TryAdd(items[i].Slot, i))
                throw new ArgumentException($"two items in flat slot {items[i].Slot}", nameof(items));

        // What a record would take, before conflicts are looked at: record -> (item, kind, reason).
        var proposal = new Dictionary<int, (int item, MatchKind kind, string reason)>();
        var untrusted = new List<int>();
        var unread = new HashSet<int>();  // rule 2 only: a state's list was not read, but the item was read in it, or nothing like it was there
        var retry = new List<int>();      // one check by rule 2: set aside before 0.2.0-dev.32.18 for a state not read, or before 0.2.0-dev.33.11 for the 0.5 m static radius
        var legacy = new HashSet<int>();  // of those, the ones saved with such a state and matched for the first time now

        var retryPrefix = world ? RetriedStaticPrefix : RetriedPrefix;
        // Not certain: set aside (rule 3); a record set aside by an earlier Kiln and checked again stays aside, unannounced.
        MatchOutcome NotCertain(int r, string why) => records[r].Retry
            ? new MatchOutcome(r, MatchKind.AlreadyAside, -1, retryPrefix + why)
            : new MatchOutcome(r, MatchKind.SetAside, -1, legacy.Contains(r) ? LegacyCheckedPrefix + why : why);

        for (var r = 0; r < records.Count; r++)
        {
            var rec = records[r];
            if (rec.Aside && !rec.Retry)
            {
                outcome[r] = new MatchOutcome(r, MatchKind.AlreadyAside, -1, "set aside in an earlier session; it is never attached automatically");
                continue;
            }
            // No witness of its own observation: nobody knows whether a look-alike stood beside it at the save, nor whether
            // the holder is as saved.
            if (!rec.Observations.Any() || (rec.Seen != 0 && !witnesses.ContainsKey(rec.Seen)))
            {
                outcome[r] = rec.Retry
                    ? new MatchOutcome(r, MatchKind.AlreadyAside, -1, retryPrefix + NoListReason)
                    : new MatchOutcome(r, MatchKind.SetAside, -1, NoListReason);
                continue;
            }
            // A state whose list was not read (a save that could not read the inventory) may be the file the client came
            // back with. Where that save read the item in the inventory, the file holds it: if the character came back with
            // it, the item is there, so the one item of its kind is it (rule 2), never "the item in its slot" (rule 1). Where
            // it read the inventory and nothing like the item was in it, that file has no look-alike either (rule 2 too).
            // Where it read neither, a look-alike may stand in its place: not certain.
            var unlisted = rec.Observations.Where(o => !witnesses.ContainsKey(o.Seen)).ToList();
            // Before 0.2.0-dev.32.18 a leave's teardown left such a state at every quit of a hosted world (a save after the
            // player entity was gone, which sends nothing), with the item not read in it (LegacyNotReadSlot). A record set
            // aside for it then (Retry), or saved with it by that Kiln's last session and matched for the first time now,
            // gets one check by rule 2 with every read state counting. Static world holders set aside before 0.2.0-dev.33.11
            // solely for the 0.5 m radius also get one check by rule 2 here.
            if (rec.Retry || (rec.Seen != 0 && unlisted.Any(o => o.Slot == LegacyNotReadSlot)))
            {
                if (!rec.Retry) legacy.Add(r);
                if (rec.OnlyTrusted || unlisted.Any(o => o.Slot < 0 && o.Slot != LegacyNotReadSlot))
                    outcome[r] = NotCertain(r, rec.OnlyTrusted ? "it was gone from the player's inventory at the save" : UnreadReason);
                else
                    retry.Add(r);
                continue;
            }
            if (unlisted.Count > 0)
            {
                if (rec.OnlyTrusted || unlisted.Any(o => o.Slot < 0 && o.Slot != NothingLikeItSlot) || InvolvesStorage(rec, witnesses, items))
                {
                    outcome[r] = new MatchOutcome(r, MatchKind.SetAside, -1, rec.OnlyTrusted ? UnreadGoneReason : UnreadReason);
                    continue;
                }
                unread.Add(r);
                untrusted.Add(r);
                continue;
            }
            var crossGroup = crossGroupLookAlikes is not null && crossGroupLookAlikes.Contains(rec.Stable);
            var recordAsMade = asMade && !crossGroup;
            var v = Vouched(rec, witnesses, items, trustedGeneration, world, activeStorageGroups);
            if (v.Kind == Vouch.Ambiguous)
            {
                outcome[r] = new MatchOutcome(r, MatchKind.SetAside, -1, v.Why);
                continue;
            }
            if (v.Kind == Vouch.Absent)
            {
                outcome[r] = new MatchOutcome(r, MatchKind.Parked, -1, v.Why);
                continue;
            }
            var lookAlike = rec.SatOut && (items.Count(i => i.Fields.Stable == rec.Stable) > 1 ||
                                           records.Count(x => !x.Aside && x.Stable == rec.Stable) > 1 || LookAlikeSeen(rec, witnesses));
            if (recordAsMade && v.Kind == Vouch.Slot && !lookAlike)
            {
                // Rule 1: nothing moved unseen, so the slot the holder's state gives is the item, twins included.
                if (bySlot.TryGetValue(v.Slot, out var it) && items[it].Fields.Stable == rec.Stable)
                    proposal[r] = (it, MatchKind.AttachExact, v.Why);
                else
                    outcome[r] = new MatchOutcome(r, MatchKind.Parked, -1, bySlot.TryGetValue(v.Slot, out var other)
                        ? $"the holder is as it was saved, but slot {v.Slot} holds {items[other].Fields.Stable}, not {rec.Stable}"
                        : $"the holder is as it was saved, but slot {v.Slot} is empty");
                continue;
            }
            if (rec.OnlyTrusted)
            {
                outcome[r] = new MatchOutcome(r, MatchKind.Parked, -1,
                    v.Kind == Vouch.Slot && recordAsMade
                        ? "it waited through an earlier visit, in which a look-alike may have taken its slot, so it cannot be matched by slot"
                    : v.Kind == Vouch.Slot && asMade && crossGroup
                        ? "it was gone from the player's inventory at the save, and a look-alike stands in another link, so it cannot be matched by slot"
                        : "it was gone from the player's inventory at the save, so it only comes back to an unchanged inventory, and this one has changed");
                continue;
            }
            untrusted.Add(r);
        }

        // Rule 2: the one item of the holder with this item id and stable fingerprint, wanted by exactly one record.
        // Every active record counts as wanting it (trusted ones too): a twin on either side is never resolved. A record
        // set aside, also one checked again below, is not active: an old record set aside never costs a newer one its item
        // (the check below does not attach past an active one either).
        var active = Enumerable.Range(0, records.Count).Where(r => !records[r].Aside).ToArray();
        foreach (var group in untrusted.GroupBy(r => records[r].Stable))
        {
            var fp = group.Key;
            var fpCrossGroup = crossGroupLookAlikes is not null && crossGroupLookAlikes.Contains(fp);
            var fpAsMade = asMade && !fpCrossGroup;
            var remaining = new List<int>();
            foreach (var r in group)
            {
                // A record whose item was only ever observed in an inactive/unloaded storage band must wait for its
                // storage band rather than attaching to (or being set aside by) an unrelated item outside that band.
                if (OnlyInInactiveStorage(records[r], items, activeStorageGroups))
                    outcome[r] = new MatchOutcome(r, MatchKind.Parked, -1, "its storage band is not active; it waits for its storage to return");
                else
                    remaining.Add(r);
            }
            if (remaining.Count == 0) continue;
            var candidates = Enumerable.Range(0, items.Count).Where(i => items[i].Fields.Stable == fp).ToArray();
            var wanting = active.Count(r => records[r].Stable == fp);
            if (candidates.Length == 0)
            {
                foreach (var r in remaining)
                    outcome[r] = new MatchOutcome(r, MatchKind.Parked, -1, $"no item {fp} in the holder");
                continue;
            }
            if (candidates.Length == 1 && wanting == 1)
            {
                var r = remaining.Single();
                var it = candidates[0];
                if (records[r].SatOut && LookAlikeSeen(records[r], witnesses))
                {
                    outcome[r] = new MatchOutcome(r, MatchKind.SetAside, -1,
                        $"it waited through an earlier visit, and a saved state has a look-alike {fp}; the one item now may be that one");
                    continue;
                }
                // At a save the holder had a look-alike of this item too, and one of the two is gone: which one is not known.
                // (A state in which the item was not there but a look-alike was: the look-alike may be what came back.)
                var possible = PossibleFiles(records[r], witnesses, items, fpAsMade, world, activeStorageGroups).ToList();
                var doubt = possible
                    .Select(o => (o.Slot, Others: LookAlikesBeside(o.Slot, witnesses[o.Seen], fp)))
                    .FirstOrDefault(o => o.Others > 0);
                if (doubt.Others > 0)
                {
                    outcome[r] = new MatchOutcome(r, MatchKind.SetAside, -1, doubt.Slot >= 0
                        ? $"at a save the holder had {doubt.Others + 1} items that are or became {fp}; now it has one, and which one is gone is not known"
                        : $"at a saved state without this item the holder had a look-alike {fp}; the one now may be that one");
                    continue;
                }
                var candSlot = items[it].Slot;
                if (activeStorageGroups is not null &&
                    ((records[r].Slot >= 0 && !IsObservable(records[r].Slot, activeStorageGroups) &&
                      !IsPartnerActiveSlot(records[r].Slot, candSlot, activeStorageGroups)) ||
                     possible.Any(o => o.Slot >= 0 && !IsObservable(o.Slot, activeStorageGroups) &&
                                       !IsPartnerActiveSlot(o.Slot, candSlot, activeStorageGroups)) ||
                     records[r].Observations.Any(o => !witnesses.ContainsKey(o.Seen) && o.Slot >= 0 &&
                                                      !IsObservable(o.Slot, activeStorageGroups) &&
                                                      !IsPartnerActiveSlot(o.Slot, candSlot, activeStorageGroups))))
                {
                    outcome[r] = new MatchOutcome(r, MatchKind.SetAside, -1,
                        $"at a saved state the item {fp} was in an inactive storage band; whether it is still parked there is not known");
                    continue;
                }
                var cause = unread.Contains(r)
                    ? "the list of a saved state was not read (the item was read in it, or nothing like it was there), so not by its slot"
                    : asMade && fpCrossGroup
                        ? "a look-alike stands in another link, so not by its slot"
                        : "the holder changed";
                proposal[r] = items[it].Slot == records[r].Slot
                    ? (it, MatchKind.AttachExact, $"{cause}; the one item {fp} is still in its slot {records[r].Slot}")
                    : (it, MatchKind.AttachMoved, $"{cause}; the one item {fp} moved from slot {records[r].Slot} to {items[it].Slot}");
                continue;
            }
            var why = asMade && fpCrossGroup
                ? $"{candidates.Length} item{(candidates.Length == 1 ? "" : "s")} and {wanting} record{(wanting == 1 ? "" : "s")} {fp} across links: a swap between links would not show in the ids"
                : $"{candidates.Length} item{(candidates.Length == 1 ? "" : "s")} and {wanting} record{(wanting == 1 ? "" : "s")} {fp} in a holder that changed since the save";
            foreach (var r in remaining) outcome[r] = new MatchOutcome(r, MatchKind.SetAside, -1, why);
        }

        // A record of a state not read before 0.2.0-dev.32.18, or a static world holder set aside before 0.2.0-dev.33.11
        // for the 0.5 m radius: rule 2 once, with every state Kiln read counting for the look-alike doubt. One set aside
        // then counts every other record of the holder (set aside or not) as wanting its item and otherwise stays aside,
        // unannounced; one saved then and matched for the first time counts the active ones, as rule 2 does, and otherwise
        // is set aside.
        foreach (var r in retry)
        {
            var fp = records[r].Stable;
            if (activeStorageGroups is not null &&
                ((records[r].Slot >= 0 && !IsObservable(records[r].Slot, activeStorageGroups)) ||
                 records[r].Observations.Any(o => o.Slot >= 0 && !IsObservable(o.Slot, activeStorageGroups))))
            {
                outcome[r] = NotCertain(r, $"at a saved state the item {fp} was in an inactive storage band");
                continue;
            }
            var candidates = Enumerable.Range(0, items.Count).Where(i => items[i].Fields.Stable == fp).ToArray();
            var wanting = records[r].Retry ? records.Count(x => x.Stable == fp) : active.Count(x => records[x].Stable == fp);
            if (candidates.Length != 1 || wanting != 1)
            {
                outcome[r] = NotCertain(r,
                    $"{candidates.Length} item{(candidates.Length == 1 ? "" : "s")} and {wanting} record{(wanting == 1 ? "" : "s")} {fp} in the holder");
                continue;
            }
            var doubt = records[r].Observations.Where(o => witnesses.ContainsKey(o.Seen))
                .Select(o => (o.Slot, Others: LookAlikesBeside(o.Slot, witnesses[o.Seen], fp)))
                .FirstOrDefault(o => o.Others > 0);
            if (doubt.Others > 0)
            {
                outcome[r] = NotCertain(r, doubt.Slot >= 0
                    ? $"at a save the holder had {doubt.Others + 1} items that are or became {fp}"
                    : $"at a saved state without this item the holder had a look-alike {fp}");
                continue;
            }
            var it = candidates[0];
            var cause = records[r].Retry
                ? world
                    ? "set aside by an earlier Kiln only because of the 0.5 m static holder radius"
                    : "set aside by an earlier Kiln only because a save could not read the inventory"
                : "a save of an earlier Kiln could not read the inventory, so not by its slot";
            proposal[r] = items[it].Slot == records[r].Slot
                ? (it, MatchKind.AttachExact, $"{cause}; the one item {fp} is in its slot {records[r].Slot}")
                : (it, MatchKind.AttachMoved, $"{cause}; the one item {fp} moved from slot {records[r].Slot} to {items[it].Slot}");
        }

        // Rule 3: several records for one item: every one of them is set aside (one checked again stays aside).
        foreach (var crowd in proposal.GroupBy(p => p.Value.item).Where(g => g.Count() > 1).ToArray())
            foreach (var (r, _) in crowd)
            {
                proposal.Remove(r);
                outcome[r] = NotCertain(r, $"{crowd.Count()} records want the item in slot {items[crowd.Key].Slot}");
            }

        foreach (var (r, (it, kind, reason)) in proposal)
            outcome[r] = items[it].HasLiveData
                ? NotCertain(r, $"the item in slot {items[it].Slot} already carries data of this session")
                : new MatchOutcome(r, kind, it, reason);

        return outcome.Select(o => o!.Value).ToArray();
    }
}

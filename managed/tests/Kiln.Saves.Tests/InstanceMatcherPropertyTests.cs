// SPDX-License-Identifier: MIT
// A seeded random test of the matcher over many holders. Each holder lives through: a save (records and witness, settled or
// not); for an unsettled one, a last simulation step the game saved and Kiln did not see; changes nobody saw between the save
// and the load; the loader making the holder's item entities (ids from one growing counter, in slot order); and changes
// nobody saw between the load and the match (swaps, moves, items taken out, items made after the load). Twins, worn items,
// records from older observations, records without a witness, records set aside before, items that already carry data,
// trusted and not, and a generation that claims trust it does not have. For every outcome the invariants must hold.
using Xunit;

namespace Kiln;

public sealed class InstanceMatcherPropertyTests(ITestOutputHelper output)
{
    private sealed class Thing
    {
        public int Identity;
        public InstanceFields Fields;
        public uint Id;          // entity id (0 before the load)
        public int LoadSlot = -1;
        public bool MadeAfterLoad;
        public bool AddedSinceSave;
    }

    private sealed record Case(MatchRecord[] Records, int[] RecordIdentity, MatchItem[] Items, Thing[] ItemThings, HashSet<int> Present,
        Dictionary<uint, Witness> Witnesses, uint? Trusted, bool AsMade, bool LoadSlotsKnown, bool HonestTrust, bool World, string Story);

    private static readonly InstanceFields[] Pool =
    [
        Rec.Of(Rec.Sword, level: 5),
        Rec.Of(Rec.Sword, level: 7),
        Rec.Of(Rec.Ring, level: 2, perksAvailable: 2),
        Rec.Of(Rec.Ring, level: 2, perksAvailable: 2, dye: 0xd7e00001),
    ];

    private const uint Holder = 1000;

    private static Case Make(Random rng)
    {
        var next = 0;
        // durability per item: distinct beyond the ratio tolerance, so the only undetectable cases (look-alikes swapped, or
        // one taken out and another put in, with nothing else changed) cannot arise unless the generator makes them on purpose
        var wear = Enumerable.Range(0, 400).Select(i => 5 * i).OrderBy(_ => rng.Next()).ToArray();
        var wearAt = 0;
        InstanceFields New() => Pool[rng.Next(Pool.Length)] with { Durability = wear[wearAt++], DurabilityMax = 1000 };
        var story = new List<string>();

        // the holder at the save: slot -> thing
        var state = new Dictionary<int, Thing>();
        var n = rng.Next(0, 9);
        while (state.Count < n) state.TryAdd(rng.Next(16), new Thing { Identity = next++, Fields = New() });
        const uint seen = 10, older = 4, missing = 77;
        var settled = rng.NextDouble() < 0.8;
        var witnesses = new Dictionary<uint, Witness>
        {
            [seen] = new(state.Select(kv => new WitnessEntry(kv.Key, kv.Value.Fields)).ToList(), settled),
        };
        var records = new List<MatchRecord>();
        var recordId = new List<int>();
        foreach (var (slot, t) in state)
        {
            if (rng.NextDouble() >= 0.7) continue;
            records.Add(new MatchRecord(slot, t.Fields.Stable, rng.NextDouble() < 0.05 ? missing : seen,
                Aside: rng.NextDouble() < 0.05, OnlyTrusted: rng.NextDouble() < 0.05));
            recordId.Add(t.Identity);
        }
        // records carried over from an older observation (their own witness, their item unknown here)
        if (rng.NextDouble() < 0.3)
        {
            var w = new List<WitnessEntry>();
            var slots = new HashSet<int>();
            for (var k = rng.Next(1, 4); k > 0; k--)
            {
                var s = rng.Next(16);
                if (!slots.Add(s)) continue;
                var f = New();
                w.Add(new WitnessEntry(s, f));
                if (rng.NextDouble() < 0.6)
                {
                    records.Add(new MatchRecord(s, f.Stable, older, Aside: rng.NextDouble() < 0.1));
                    recordId.Add(-1);
                }
            }
            witnesses[older] = new Witness(w, rng.NextDouble() < 0.8);
        }

        void Change(int ops, bool afterLoad, ref uint counter, string phase)
        {
            for (var o = 0; o < ops; o++)
            {
                var free = Enumerable.Range(0, 16).Where(s => !state.ContainsKey(s)).ToArray();
                var used = state.Keys.ToArray();
                switch (rng.Next(5))
                {
                    case 0 when used.Length > 0 && free.Length > 0:
                    {
                        var a = used[rng.Next(used.Length)];
                        var b = free[rng.Next(free.Length)];
                        state[b] = state[a];
                        state.Remove(a);
                        story.Add($"{phase}: move {a}->{b}");
                        break;
                    }
                    case 1 when used.Length > 1:
                    {
                        var a = used[rng.Next(used.Length)];
                        var b = used[rng.Next(used.Length)];
                        (state[a], state[b]) = (state[b], state[a]);
                        story.Add($"{phase}: swap {a}<->{b}");
                        break;
                    }
                    case 2 when used.Length > 0:
                    {
                        var a = used[rng.Next(used.Length)];
                        state.Remove(a);
                        story.Add($"{phase}: take {a}");
                        break;
                    }
                    case 3 when free.Length > 0:
                    {
                        var b = free[rng.Next(free.Length)];
                        var t = new Thing { Identity = next++, Fields = New(), AddedSinceSave = true };
                        if (afterLoad)
                        {
                            t.Id = counter++;
                            t.MadeAfterLoad = true;
                        }
                        state[b] = t;
                        story.Add($"{phase}: put new #{t.Identity} in {b}");
                        break;
                    }
                    case 4 when used.Length > 0:
                    {
                        var a = used[rng.Next(used.Length)];
                        state[a].Fields = state[a].Fields with { Durability = wear[wearAt++] };
                        story.Add($"{phase}: wear {a}");
                        break;
                    }
                }
            }
        }

        uint none = 0;
        // the last simulation step before the snapshot: the game saved it, an unsettled observation did not see it
        if (!settled && rng.NextDouble() < 0.5) Change(1, false, ref none, "last step");
        var ops1 = rng.Next(0, 5);
        Change(ops1, false, ref none, "save->load");
        // the loader: ids from the growing counter, in flat-slot order, right after the holder
        var id = Holder + 1;
        foreach (var (slot, t) in state.OrderBy(kv => kv.Key))
        {
            t.Id = id++;
            t.LoadSlot = slot;
            t.MadeAfterLoad = false;
        }
        var counter = id + (uint)rng.Next(0, 3);
        Change(rng.NextDouble() < 0.5 ? 0 : rng.Next(1, 4), true, ref counter, "load->match");

        var ordered = state.OrderBy(kv => kv.Key).ToArray();
        var items = ordered.Select(kv => new MatchItem(kv.Key, kv.Value.Fields, HasLiveData: rng.NextDouble() < 0.05)).ToArray();
        var things = ordered.Select(kv => kv.Value).ToArray();
        // a world holder (3 in 4) or a player (no generation, no anchor: the player's entity id is a session slot);
        // trust: none; the generation, given honestly (only when nothing changed between save and load); or claimed regardless
        var world = rng.NextDouble() < 0.75;
        var mode = world ? rng.Next(3) : 1;
        uint? trusted = mode switch { 0 => ops1 == 0 ? seen : null, 1 => null, _ => seen };
        // as the store computes it
        var made = items.Length;
        IReadOnlyList<int>? loadSlots = null;
        if (trusted is { } g && witnesses.TryGetValue(g, out var gw) && gw.Settled)
        {
            made = gw.Entries.Count;
            loadSlots = gw.Entries.Select(e => e.Slot).ToList();
        }
        var asMade = LoadOrder.AsMade(new EntityId(Holder), world, ordered.Select(kv => (kv.Key, kv.Value.Id)).ToList(), made, loadSlots, out _);
        return new Case(records.ToArray(), recordId.ToArray(), items, things, things.Select(t => t.Identity).ToHashSet(), witnesses, trusted, asMade,
            loadSlots is not null, mode != 2 || ops1 == 0, world, (world ? "chest" : "player") + ": " + string.Join("; ", story));
    }

    /// <summary>Checks one case; returns the failures in words.</summary>
    private static List<string> Check(Case c, MatchOutcome[] outcome)
    {
        var bad = new List<string>();
        if (outcome.Length != c.Records.Length) bad.Add($"{outcome.Length} outcomes for {c.Records.Length} records");
        for (var r = 0; r < outcome.Length; r++)
            if (outcome[r].Record != r) bad.Add($"outcome {r} is for record {outcome[r].Record}");
        var attached = outcome.Where(o => o.Attached).ToArray();
        // no item gets two records
        foreach (var g in attached.GroupBy(o => o.Item).Where(g => g.Count() > 1))
            bad.Add($"item in slot {c.Items[g.Key].Slot} got {g.Count()} records");
        foreach (var o in outcome)
        {
            var rec = c.Records[o.Record];
            if (!o.Attached)
            {
                if (o.Item != -1) bad.Add($"record {o.Record} is {o.Kind} but names item {o.Item}");
                continue;
            }
            // a record goes to one item, which exists
            if (o.Item < 0 || o.Item >= c.Items.Length)
            {
                bad.Add($"record {o.Record} attached to item {o.Item} of {c.Items.Length}");
                continue;
            }
            var item = c.Items[o.Item];
            var thing = c.ItemThings[o.Item];
            if (rec.Aside) bad.Add($"record {o.Record} was set aside before and got attached");
            if (item.HasLiveData) bad.Add($"record {o.Record} attached to an item that carries this session's data");
            if (item.Fields.Stable != rec.Stable) bad.Add($"record {o.Record} {rec.Stable} attached to {item.Fields.Stable}");
            // no witness, no attachment
            if (!c.Witnesses.ContainsKey(rec.Seen)) bad.Add($"record {o.Record} has no witness and got attached");
            var ruleOne = c.AsMade && InstanceMatcher.Trusted(rec, c.Witnesses, c.Items, c.Trusted, c.World);
            if (ruleOne)
            {
                // under rule 1 every attachment is the record's own slot, with equal item id and stable fingerprint
                if (item.Slot != rec.Slot) bad.Add($"trusted record {o.Record} (slot {rec.Slot}) attached in slot {item.Slot}");
                // and the item is one the loader made, in the slot it made it in (the slot: where the loader's slots are known)
                if (c.HonestTrust && thing.MadeAfterLoad) bad.Add($"record {o.Record} attached by rule 1 to item #{thing.Identity}, made after the load");
                if (c.HonestTrust && c.LoadSlotsKnown && thing.LoadSlot != item.Slot)
                    bad.Add($"record {o.Record} attached by rule 1 to item #{thing.Identity}, which moved from slot {thing.LoadSlot} to {item.Slot} after the load");
            }
            else
            {
                if (rec.OnlyTrusted) bad.Add($"record {o.Record} may come back only to an unchanged holder, attached to a changed one");
                // otherwise no attached pair has a twin on either side
                var itemTwins = c.Items.Count(i => i.Fields.Stable == rec.Stable);
                var recordTwins = c.Records.Count(x => !x.Aside && x.Stable == rec.Stable);
                if (itemTwins != 1) bad.Add($"untrusted record {o.Record} attached with {itemTwins} look-alike items in the holder");
                if (recordTwins != 1) bad.Add($"untrusted record {o.Record} attached with {recordTwins} look-alike records in the holder");
            }
            // ground truth: never another item's data, except what nobody can see: the record's own item gone and a look-alike
            // put in since the save
            if (c.HonestTrust && c.RecordIdentity[o.Record] is var truth and >= 0 && thing.Identity != truth &&
                !(!c.Present.Contains(truth) && thing.AddedSinceSave))
                bad.Add($"record of item #{truth} (slot {rec.Slot}) went to item #{thing.Identity} (slot {item.Slot})" +
                        $"{(c.Present.Contains(truth) ? ", and its own item is still there" : ", which was there at the save")}");
        }
        return bad;
    }

    [Theory]
    [InlineData(20261111, 4000)]
    [InlineData(7, 4000)]
    [InlineData(424242, 4000)]
    public void InvariantsHoldOverManyRandomHolders(int seed, int holders)
    {
        var rng = new Random(seed);
        var counts = new Dictionary<MatchKind, int>();
        int twinsSeen = 0, trustedCases = 0, notAsMade = 0, ruleOne = 0;
        var failures = new List<string>();
        for (var h = 0; h < holders; h++)
        {
            var c = Make(rng);
            var outcome = InstanceMatcher.Match(c.Records, c.Witnesses, c.Items, c.Trusted, c.AsMade, c.World);
            foreach (var o in outcome) counts[o.Kind] = counts.GetValueOrDefault(o.Kind) + 1;
            if (c.Items.GroupBy(i => i.Fields.Stable).Any(g => g.Count() > 1)) twinsSeen++;
            if (c.Trusted is not null) trustedCases++;
            if (!c.AsMade) notAsMade++;
            ruleOne += outcome.Count(o => o.Attached && c.AsMade && InstanceMatcher.Trusted(c.Records[o.Record], c.Witnesses, c.Items, c.Trusted, c.World));
            foreach (var f in Check(c, outcome))
                if (failures.Count < 20) failures.Add($"seed {seed} holder {h} (trust {c.Trusted?.ToString() ?? "none"}, as made {c.AsMade}; {c.Story}): {f}");
                else break;
        }
        output.WriteLine($"seed {seed}: {holders} holders, {twinsSeen} with twins, {trustedCases} with a trusted generation, {notAsMade} not as made, " +
                         $"{ruleOne} attached by rule 1; " + string.Join(", ", counts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value}")));
        foreach (var f in failures) output.WriteLine(f);
        // the generator must reach every kind of outcome, and rule 1 must be exercised, or the invariants were not
        foreach (var kind in Enum.GetValues<MatchKind>()) Assert.True(counts.GetValueOrDefault(kind) > 0, $"no {kind} outcome was produced");
        Assert.True(ruleOne > 0 && notAsMade > 0, "rule 1 and the load-order check were not both exercised");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // ---- Multi-link player joins: LoadOrder.AsMadeByLinks + per-fingerprint crossGroupLookAlikes ----

    private static readonly int[][] PlayerLinkSlots =
    [
        [0, 1, 2, 3],            // backpack (group -1)
        [256, 257, 258],         // worn link 0 (group 0)
        [264, 265, 266, 267],    // worn link 1 (group 1, e.g. twin rings)
        [1024, 1025, 1026],      // Kiln player storage band 0 (group 96)
    ];

    // The same with links the loader's order says nothing about (2 and 3): made in any order.
    private static readonly int[][] UnknownOrderLinkSlots =
    [
        [0, 1, 2, 3],
        [272, 273, 274],         // group 2
        [280, 281, 282, 283],    // group 3
        [1024, 1025, 1026],
    ];

    [Theory]
    [InlineData(20261217, 4000)]
    [InlineData(1337, 4000)]
    [InlineData(9001, 4000)]
    public void MultiLinkPlayerInvariantsHoldOverManyRandomJoins(int seed, int joins)
    {
        var rng = new Random(seed);
        var counts = new Dictionary<MatchKind, int>();
        int crossGroupAllowed = 0, crossGroupRuleOneTwins = 0, diffDurFuelRejected = 0, storageJoins = 0, joinWitnessRuns = 0;
        var orderedCrossLinkRuleOne = 0;
        var failures = new List<string>();

        for (var j = 0; j < joins; j++)
        {
            var nextIdentity = 0;
            var hasStorage = rng.NextDouble() < 0.4;
            var groupCount = hasStorage ? 4 : 3;
            var unknownOrder = rng.NextDouble() < 0.4;
            var allSlots = (unknownOrder ? UnknownOrderLinkSlots : PlayerLinkSlots).Take(groupCount).SelectMany(x => x).ToArray();
            // Mix exact identical durability/fuel (to exercise cross-group scoping) and differing durability/fuel (to
            // exercise witness-aliasing rejection).
            var sharedDur = rng.NextDouble() < 0.6;
            InstanceFields NewFields()
            {
                var baseF = Pool[rng.Next(Pool.Length)];
                if (sharedDur)
                    return baseF with { Durability = 100, DurabilityMax = 100, Fuel = 0, FuelMax = 0 };
                var dur = rng.Next(4) switch { 0 => 100, 1 => 50, 2 => 99, _ => 100 };
                var fuel = rng.Next(3) switch { 0 => 0, 1 => 50, _ => 100 };
                return baseF with { Durability = dur, DurabilityMax = 100, Fuel = fuel, FuelMax = fuel > 0 ? 100 : 0 };
            }

            // Build Save 1 state across multiple link groups (often placing twins inside one link AND across links).
            var state = new Dictionary<int, Thing>();
            var itemCount = rng.Next(2, Math.Min(9, allSlots.Length));
            while (state.Count < itemCount)
            {
                var slot = allSlots[rng.Next(allSlots.Length)];
                state.TryAdd(slot, new Thing { Identity = nextIdentity++, Fields = NewFields() });
            }

            // 40% of runs model Save 1 as a prior join witness (JoinIdBase), including an adversarial unobserved
            // pre-match swap of identical cross-group look-alikes before TryBindPlayer recorded join1!
            var useJoinWitness = rng.NextDouble() < 0.4;
            var save1 = useJoinWitness ? InstanceMatcher.JoinIdBase | 1u : 1u;
            var swappedBeforeJoin1 = false;
            const uint save2 = 2u;
            var story = new List<string>();
            var save1Snapshot = state.ToDictionary(kv => kv.Key, kv => new Thing { Identity = kv.Value.Identity, Fields = kv.Value.Fields });
            var save1Settled = true;
            if (useJoinWitness)
            {
                joinWitnessRuns++;
                var diffCrossAtJoin1 = false;
                var identicalCrossPairs = new List<(int A, int B)>();
                static bool SameWear(InstanceFields a, InstanceFields b) =>
                    a.Durability == b.Durability && a.DurabilityMax == b.DurabilityMax && a.Fuel == b.Fuel && a.FuelMax == b.FuelMax;
                foreach (var same in state.GroupBy(kv => kv.Value.Fields.Stable))
                {
                    var itemsOfFp = same.ToArray();
                    if (itemsOfFp.Select(kv => LoadOrder.LinkGroup(kv.Key)).Distinct().Count() <= 1) continue;
                    // As production's join witness (Settled = AsMadeByLinks): differing wear matters only between the
                    // links of one zone (the character's links; player storage is a zone of its own).
                    if (itemsOfFp.GroupBy(kv => LoadOrder.LinkZone(LoadOrder.LinkGroup(kv.Key), null))
                        .Any(z => z.Select(kv => LoadOrder.LinkGroup(kv.Key)).Distinct().Count() > 1 &&
                                  z.Any(kv => !SameWear(kv.Value.Fields, z.First().Value.Fields))))
                        diffCrossAtJoin1 = true;
                    else
                    {
                        var pair = (from left in itemsOfFp
                                    from right in itemsOfFp
                                    where LoadOrder.LinkGroup(left.Key) < LoadOrder.LinkGroup(right.Key) && SameWear(left.Value.Fields, right.Value.Fields)
                                    select ((int A, int B)?)(left.Key, right.Key)).FirstOrDefault();
                        if (pair is { } identicalPair) identicalCrossPairs.Add(identicalPair);
                    }
                }
                if (diffCrossAtJoin1 && unknownOrder) save1Settled = false;
                else if (identicalCrossPairs.Count > 0 && rng.NextDouble() < 0.6)
                {
                    // Swap identical cross-group look-alikes in live state BEFORE join1 is recorded, while
                    // save1Snapshot (client's pre-Visit-1 file) retains the unswapped identities!
                    var (a, b) = identicalCrossPairs[rng.Next(identicalCrossPairs.Count)];
                    (state[a], state[b]) = (state[b], state[a]);
                    story.Add($"pre-join1: swap {a}<->{b}");
                    swappedBeforeJoin1 = true;
                }
            }
            if (useJoinWitness && !unknownOrder && !swappedBeforeJoin1 &&
                state.Where(kv => !LoadOrder.IsStorageSlot(kv.Key)).GroupBy(kv => kv.Value.Fields.Stable)
                    .Any(g => g.Select(kv => LoadOrder.LinkGroup(kv.Key)).Distinct().Count() > 1))
                save1 |= InstanceMatcher.OrderedJoinMark(1);
            var witnesses = new Dictionary<uint, Witness>
            {
                [save1] = new(state.Select(kv => new WitnessEntry(kv.Key, kv.Value.Fields)).ToList(), save1Settled),
            };
            var save1Slots = state.ToDictionary(kv => kv.Value.Identity, kv => kv.Key);

            // Optional Save 2: apply swaps/takes/puts/wear between Save 1 and Save 2.
            var hasSave2 = rng.NextDouble() < 0.6;
            var opsBetween = hasSave2 ? rng.Next(1, 4) : 0;
            for (var o = 0; o < opsBetween; o++)
            {
                var used = state.Keys.ToArray();
                var free = allSlots.Where(s => !state.ContainsKey(s)).ToArray();
                switch (rng.Next(4))
                {
                    case 0 when used.Length > 1:
                    {
                        var a = used[rng.Next(used.Length)];
                        var b = used[rng.Next(used.Length)];
                        (state[a], state[b]) = (state[b], state[a]);
                        story.Add($"s1->s2: swap {a}<->{b}");
                        break;
                    }
                    case 1 when used.Length > 0 && free.Length > 0:
                    {
                        var a = used[rng.Next(used.Length)];
                        var b = free[rng.Next(free.Length)];
                        state[b] = state[a];
                        state.Remove(a);
                        story.Add($"s1->s2: move {a}->{b}");
                        break;
                    }
                    case 2 when used.Length > 0:
                    {
                        var a = used[rng.Next(used.Length)];
                        state.Remove(a);
                        story.Add($"s1->s2: take {a}");
                        break;
                    }
                    case 3 when free.Length > 0:
                    {
                        var b = free[rng.Next(free.Length)];
                        state[b] = new Thing { Identity = nextIdentity++, Fields = NewFields(), AddedSinceSave = true };
                        story.Add($"s1->s2: put {b}");
                        break;
                    }
                }
            }
            if (hasSave2)
                witnesses[save2] = new(state.Select(kv => new WitnessEntry(kv.Key, kv.Value.Fields)).ToList(), rng.NextDouble() < 0.85);

            var save2Slots = state.ToDictionary(kv => kv.Value.Identity, kv => kv.Key);
            var records = new List<MatchRecord>();
            var recordIdentity = new List<int>();
            foreach (var (id, s2Slot) in save2Slots)
            {
                if (rng.NextDouble() >= 0.7) continue;
                var f = state[s2Slot].Fields;
                var alt = hasSave2 ? new List<(uint, int)> { (save1, save1Slots.GetValueOrDefault(id, -1)) } : null;
                records.Add(new MatchRecord(s2Slot, f.Stable, hasSave2 ? save2 : save1, OnlyTrusted: rng.NextDouble() < 0.08, Alt: alt));
                recordIdentity.Add(id);
            }
            // Also include records for items present at Save 1 that were gone at Save 2 (OnlyTrusted).
            if (hasSave2)
            {
                foreach (var (slot, t) in save1Snapshot)
                {
                    if (save2Slots.ContainsKey(t.Identity) || rng.NextDouble() >= 0.4) continue;
                    records.Add(new MatchRecord(slot, t.Fields.Stable, save1, OnlyTrusted: true, Alt: [(save2, -1)]));
                    recordIdentity.Add(t.Identity);
                }
            }

            // Client brings either Save 1's (pre-join1 file when useJoinWitness) or Save 2's file.
            var broughtSave1 = (hasSave2 || useJoinWitness) && rng.NextDouble() < 0.4;
            var loaded = (broughtSave1 ? save1Snapshot : state)
                .ToDictionary(kv => kv.Key, kv => new Thing { Identity = kv.Value.Identity, Fields = kv.Value.Fields, AddedSinceSave = kv.Value.AddedSinceSave });
            story.Add(broughtSave1 ? "client: save1" : "client: latest");

            // Loader creates vanilla link groups in its order (the worn links, then the backpack), or for links nothing is
            // known about in a random one (within each link: ascending slot order), then storage band 0 (if present) after its
            // own storage holder entity (>100 ids later).
            uint counter = 10000;
            var vanillaGroups = loaded.Keys.Where(s => !LoadOrder.IsStorageSlot(s)).Select(LoadOrder.LinkGroup).Distinct()
                .OrderBy(g => unknownOrder ? rng.Next() : g < 0 ? 2 : g).ToArray();
            foreach (var g in vanillaGroups)
                foreach (var (slot, t) in loaded.Where(kv => LoadOrder.LinkGroup(kv.Key) == g).OrderBy(kv => kv.Key))
                {
                    t.Id = counter++;
                    t.LoadSlot = slot;
                }
            Dictionary<int, EntityId>? storageHolders = null;
            HashSet<int>? activeStorage = null;
            if (hasStorage)
            {
                storageJoins++;
                counter += 200;
                var holderEntity = new EntityId(counter++);
                var sGroup = LoadOrder.LinkGroup(1024);
                storageHolders = new Dictionary<int, EntityId> { [sGroup] = holderEntity };
                activeStorage = [sGroup];
                foreach (var (slot, t) in loaded.Where(kv => LoadOrder.LinkGroup(kv.Key) == sGroup).OrderBy(kv => kv.Key))
                {
                    t.Id = counter++;
                    t.LoadSlot = slot;
                }
            }

            // Unobserved post-load actions (swaps within a link, across links, whole-group swaps, or external item).
            var postOps = rng.NextDouble() < 0.5 ? 0 : rng.Next(1, 3);
            var hadUnobservedSlotPermCrossDiffSize = false;
            var initialGroupOrder = loaded.GroupBy(kv => LoadOrder.LinkGroup(kv.Key))
                .OrderBy(g => g.Min(kv => kv.Value.Id)).Select(g => g.Key).ToArray();
            for (var o = 0; o < postOps; o++)
            {
                var used = loaded.Keys.ToArray();
                if (used.Length < 2) break;
                switch (rng.Next(3))
                {
                    case 0: // swap two items (possibly across links)
                    {
                        var a = used[rng.Next(used.Length)];
                        var b = used[rng.Next(used.Length)];
                        (loaded[a], loaded[b]) = (loaded[b], loaded[a]);
                        story.Add($"load->match: swap {a}<->{b}");
                        break;
                    }
                    case 1: // swap two entire groups of equal size (specifically attacks Check 4!)
                    {
                        var byGroup = loaded.Keys.GroupBy(LoadOrder.LinkGroup).ToArray();
                        var equalPairs = (from x in byGroup from y in byGroup where x.Key < y.Key && x.Count() == y.Count() select (x.Order().ToArray(), y.Order().ToArray())).ToArray();
                        if (equalPairs.Length > 0)
                        {
                            var (ga, gb) = equalPairs[rng.Next(equalPairs.Length)];
                            for (var k = 0; k < ga.Length; k++)
                                (loaded[ga[k]], loaded[gb[k]]) = (loaded[gb[k]], loaded[ga[k]]);
                            story.Add($"load->match: group-swap {LoadOrder.LinkGroup(ga[0])}<->{LoadOrder.LinkGroup(gb[0])}");
                        }
                        break;
                    }
                    case 2: // external item brought in (way newer or older id)
                    {
                        var a = used[rng.Next(used.Length)];
                        loaded[a] = new Thing
                        {
                            Identity = nextIdentity++,
                            Fields = loaded[a].Fields,
                            Id = rng.NextDouble() < 0.5 ? 500u : counter + 500u,
                            MadeAfterLoad = true,
                            AddedSinceSave = true,
                        };
                        story.Add($"load->match: external @{a}");
                        break;
                    }
                }
            }

            // Detect undetectable exact-same-slot-fields swap across two saves (two identical twins swapped between
            // saves while every slot has identical fields) or a pure non-cross-group group-order permutation (inherent
            // to unknown link-creation order in AsMadeByLinks).
            var liveGroupOrder = loaded.GroupBy(kv => LoadOrder.LinkGroup(kv.Key))
                .OrderBy(g => g.Min(kv => kv.Value.Id)).Select(g => g.Key).ToArray();
            if (!liveGroupOrder.SequenceEqual(initialGroupOrder) &&
                loaded.Any(kv => kv.Value.LoadSlot != kv.Key && loaded.Count(x => x.Value.Fields.Stable == kv.Value.Fields.Stable) == 1))
                hadUnobservedSlotPermCrossDiffSize = true;

            var ordered = loaded.OrderBy(kv => kv.Key).ToArray();
            var forLoadOrder = ordered.Select(kv => (kv.Key, kv.Value.Id, kv.Value.Fields)).ToList();
            var asMade = LoadOrder.AsMadeByLinks(forLoadOrder, out var why, out var crossGroup, storageHolders);
            if (!asMade && why.Contains("differing durability/fuel", StringComparison.Ordinal)) diffDurFuelRejected++;
            if (asMade && crossGroup.Count > 0) crossGroupAllowed++;

            var matchItems = ordered.Select(kv => new MatchItem(kv.Key, kv.Value.Fields)).ToArray();
            var things = ordered.Select(kv => kv.Value).ToArray();
            var present = things.Select(t => t.Identity).ToHashSet();

            var outcomes = InstanceMatcher.Match(records, witnesses, matchItems, null, asMade, world: false,
                activeStorageGroups: activeStorage, crossGroupLookAlikes: crossGroup);

            foreach (var o in outcomes) counts[o.Kind] = counts.GetValueOrDefault(o.Kind) + 1;
            foreach (var o in outcomes)
            {
                if (!o.Attached) continue;
                var rec = records[o.Record];
                var item = matchItems[o.Item];
                var thing = things[o.Item];
                var truth = recordIdentity[o.Record];
                var isCross = crossGroup.Contains(rec.Stable);
                var recAsMade = asMade && !isCross;
                var vouched = InstanceMatcher.Vouched(rec, witnesses, matchItems, null, world: false, activeStorage);
                var ruleOne = recAsMade && vouched.Kind == Vouch.Slot;
                if (ruleOne && crossGroup.Count > 0 && matchItems.Count(i => i.Fields.Stable == rec.Stable) > 1)
                    crossGroupRuleOneTwins++;
                if (ruleOne && matchItems.Where(i => i.Fields.Stable == rec.Stable).Select(i => LoadOrder.LinkGroup(i.Slot)).Distinct().Count() > 1)
                    orderedCrossLinkRuleOne++;

                if (isCross)
                {
                    // Cross-group fingerprint must NEVER attach by Rule 1 (nor with twins).
                    if (matchItems.Count(i => i.Fields.Stable == rec.Stable) != 1 || records.Count(r => !r.Aside && r.Stable == rec.Stable) != 1)
                        failures.Add($"seed {seed} join {j}: cross-group record {o.Record} ({rec.Stable}) attached with twins ({string.Join("; ", story)})");
                }
                if (thing.Identity != truth && !(!present.Contains(truth) && thing.AddedSinceSave) && !hadUnobservedSlotPermCrossDiffSize)
                {
                    failures.Add($"seed {seed} join {j} (asMade={asMade}, cross={crossGroup.Count}, why={why}; {string.Join("; ", story)}): " +
                                 $"record #{truth} (slot {rec.Slot}) attached to item #{thing.Identity} (slot {item.Slot}) [{o.Kind}: {o.Reason}]");
                }
                if (failures.Count >= 20) break;
            }
            if (failures.Count >= 20) break;
        }

        output.WriteLine($"multi-link seed {seed}: {joins} joins ({joinWitnessRuns} join1 witnesses), {storageJoins} with storage, {crossGroupAllowed} passed with cross-group look-alikes, " +
                         $"{crossGroupRuleOneTwins} Rule-1 twin attachments alongside cross-group look-alikes, {orderedCrossLinkRuleOne} Rule-1 attachments of look-alikes in two links, {diffDurFuelRejected} rejected for differing dur/fuel; " +
                         string.Join(", ", counts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value}")));
        foreach (var f in failures) output.WriteLine(f);
        Assert.True(joinWitnessRuns > 0, "JoinIdBase witnesses were not exercised");
        Assert.True(crossGroupAllowed > 0, "cross-group scoped AsMadeByLinks was not exercised");
        Assert.True(crossGroupRuleOneTwins > 0, "Rule 1 twin attachments alongside cross-group look-alikes were not exercised");
        Assert.True(diffDurFuelRejected > 0, "differing durability/fuel rejection was not exercised");
        Assert.True(orderedCrossLinkRuleOne > 0, "Rule 1 for look-alikes in two links made in the loader's order was not exercised");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // ---- saves before the player's extra storage is restored: they read the player's own inventory whole, not the storage ----

    [Theory]
    [InlineData(20261223, 6000)]
    [InlineData(1337, 6000)]
    [InlineData(9001, 6000)]
    public void NoValueGoesToAnotherItemWhenSavesReadOnlyTheOwnInventory(int seed, int joins)
    {
        int[] own = [0, 1, 2, 3, 4, 5], storage = [1024, 1025, 1026];
        var storageGroup = LoadOrder.LinkGroup(1024);
        var rng = new Random(seed);
        int back = 0, backAfterNothingLikeIt = 0, aside = 0;
        var failures = new List<string>();
        for (var j = 0; j < joins && failures.Count < 20; j++)
        {
            var next = 0;
            var slots = rng.NextDouble() < 0.5 ? own : [.. own, .. storage];
            Thing New() => new() { Identity = next++, Fields = Pool[rng.Next(Pool.Length)] with { Durability = 100, DurabilityMax = 100 } };
            var state = new Dictionary<int, Thing>();
            for (var n = rng.Next(0, 5); n > 0; n--) state.TryAdd(slots[rng.Next(slots.Length)], New());
            var story = new List<string>();
            var saves = new List<(Dictionary<int, Thing> Items, bool OwnOnly)>();
            for (var n = rng.Next(2, 6); n > 0; n--)
            {
                for (var ops = saves.Count == 0 ? 0 : rng.Next(0, 3); ops > 0; ops--)
                {
                    var a = slots[rng.Next(slots.Length)];
                    var b = slots[rng.Next(slots.Length)];
                    switch (rng.Next(4))
                    {
                        case 0:     // move or swap
                            var (x, y) = (state.GetValueOrDefault(a), state.GetValueOrDefault(b));
                            if (x is null) state.Remove(b); else state[b] = x;
                            if (a != b) { if (y is null) state.Remove(a); else state[a] = y; }
                            story.Add($"swap {a}<->{b}");
                            break;
                        case 1:
                            state.Remove(a);
                            story.Add($"take {a}");
                            break;
                        case 2:     // a new level, gem or dye: the same item, of another kind now
                            if (state.GetValueOrDefault(a) is not { } changed) break;
                            state[a] = new() { Identity = changed.Identity, Fields = New().Fields };
                            story.Add($"change {a}");
                            break;
                        default:
                            if (state.TryAdd(a, New())) story.Add($"put {a}");
                            break;
                    }
                }
                saves.Add((new(state), rng.NextDouble() < 0.5));
                story.Add(saves[^1].OwnOnly ? $"save {saves.Count} (own only)" : $"save {saves.Count}");
            }

            var witnesses = new Dictionary<uint, Witness>();
            for (var i = 0; i < saves.Count; i++)
                if (!saves[i].OwnOnly)
                    witnesses[(uint)i + 1] = new(saves[i].Items.Select(kv => new WitnessEntry(kv.Key, kv.Value.Fields)).ToList(), rng.NextDouble() < 0.85);
            var records = new List<MatchRecord>();
            var identity = new List<int>();
            foreach (var (now, thing) in state)
            {
                if (rng.NextDouble() < 0.3) continue;
                uint seen = 0;
                var at = now;
                var all = new List<(uint Seen, int Slot)>();
                for (var i = 0; i < saves.Count; i++)
                {
                    // as InstanceStore keeps a save's state and writes a record's slot for it
                    var (items, ownOnly) = saves[i];
                    var read = ownOnly ? items.Where(kv => !LoadOrder.IsStorageSlot(kv.Key)).ToDictionary() : items;
                    var kept = new InventoryState((uint)i + 1, new EntityId(1), ownOnly ? null : read.ToDictionary(kv => (uint)kv.Value.Identity, kv => kv.Key),
                        ownOnly ? read.ToDictionary(kv => (uint)kv.Value.Identity, kv => (kv.Key, kv.Value.Fields.Stable)) : null, OwnWhole: ownOnly);
                    var slot = kept.SlotFor((uint)thing.Identity, thing.Fields.Stable);
                    all.Add((kept.Id, slot));
                    if (!ownOnly && slot >= 0) (seen, at) = (kept.Id, slot);
                }
                records.Add(new MatchRecord(at, thing.Fields.Stable, seen, Alt: all.Where(o => o.Seen != seen).ToList()));
                identity.Add(thing.Identity);
            }

            // the client is back with the file of any of the saves; the loader makes the items in slot order, the storage's later;
            // and until their storage is there and the values are matched, the player can move items and throw some away
            var file = rng.Next(saves.Count);
            var made = saves[file].Items.OrderBy(kv => kv.Key)
                .Select((kv, i) => (Slot: kv.Key, Thing: kv.Value, Id: (uint)(LoadOrder.IsStorageSlot(kv.Key) ? 20001 + i : 10000 + i))).ToList();
            story.Add($"back with save {file + 1}");
            for (var ops = rng.NextDouble() < 0.4 ? rng.Next(1, 3) : 0; ops > 0 && made.Count > 0; ops--)
            {
                var a = rng.Next(made.Count);
                var b = own[rng.Next(own.Length)];
                if (LoadOrder.IsStorageSlot(made[a].Slot)) continue;
                story.Add(made.Any(m => m.Slot == b) ? $"throw {made[a].Slot} away" : $"then {made[a].Slot}->{b}");
                if (made.Any(m => m.Slot == b)) made.RemoveAt(a);
                else made[a] = made[a] with { Slot = b };
            }
            var loaded = made.OrderBy(m => m.Slot).Select(m => KeyValuePair.Create(m.Slot, m.Thing)).ToArray();
            var ids = made.OrderBy(m => m.Slot).Select(m => (m.Slot, m.Id, m.Thing.Fields)).ToList();
            var holders = slots.Length > own.Length ? new Dictionary<int, EntityId> { [storageGroup] = new(20000) } : null;
            var asMade = LoadOrder.AsMadeByLinks(ids, out _, out var cross, holders);
            var outcomes = InstanceMatcher.Match(records, witnesses, loaded.Select(kv => new MatchItem(kv.Key, kv.Value.Fields)).ToArray(), null, asMade,
                world: false, activeStorageGroups: holders is null ? null : new HashSet<int> { storageGroup }, crossGroupLookAlikes: cross);
            foreach (var o in outcomes)
            {
                if (o.Kind == MatchKind.SetAside) aside++;
                if (!o.Attached) continue;
                back++;
                if (records[o.Record].Alt!.Any(a => a.Slot == InstanceMatcher.NothingLikeItSlot)) backAfterNothingLikeIt++;
                if (loaded[o.Item].Value.Identity != identity[o.Record])
                    failures.Add($"seed {seed} join {j} ({string.Join("; ", story)}): the value of #{identity[o.Record]} went to " +
                                 $"#{loaded[o.Item].Value.Identity} in slot {loaded[o.Item].Key} [{o.Kind}: {o.Reason}]");
            }
        }
        output.WriteLine($"own-inventory saves, seed {seed}: {back} values back ({backAfterNothingLikeIt} on items got after such a save), {aside} set aside");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(backAfterNothingLikeIt > 0 && aside > 0, "a value on an item got after such a save, and one set aside, were not both reached");
    }
}

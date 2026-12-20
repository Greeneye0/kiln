// SPDX-License-Identifier: MIT
// Item data between worlds, the parts without a game (CarriedItems.cs): the snapshot codec with its budgets, the visit
// reducer (first visit, A -> B -> A, A -> B -> C -> A, rollback, lost ancestry, a restored character save, an empty
// snapshot) and the pairing of entries with kiln.items' carried pairs at a capture and a join (twins, moves, worn and
// list places, ambiguous worn twins, refused maps). What this proves: the rules, on fixed inputs. Not proven here: that a
// real game's captures and joins give these maps (native carried_map tests and the static RE test), or delivery (not built).
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed class CarriedItemsTests
{
    private static readonly Guid Hero = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000001");
    private static readonly Guid Other = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000002");
    private const ulong W1 = 0x1111222233334444, W2 = 0x5555666677778888;
    private const uint Sword = 0x5a0d0001, Ring = 0x41a90002;
    private const ulong SwordRec = 0xabcdef0011223344, RingRec = 0x0102030405060708;

    private static CarriedEntry E(CarriedPlace place, uint index, string json, uint item = Sword, ulong record = SwordRec, string mod = "sword-mod",
        string key = "kills") => new(place, index, item, record, mod, key, json);

    private static CarriedSnapshot Snap(CarriedLedger ledger, ulong witness, params CarriedEntry[] entries) =>
        ledger.Next(Hero, "world-a", 7, witness, entries);

    // ---------------------------------------------------------------------------------------------- codec ----

    [Fact]
    public void ASnapshotRoundTripsAndItsIdIsItsContents()
    {
        var a = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1,
            [E(CarriedPlace.Main, 7, """{"Count":2}"""), E(CarriedPlace.Worn, 0, """{"Count":1}"""), E(CarriedPlace.Main, 3, """{"Count":3}""")]);
        Assert.Equal([CarriedPlace.Worn, CarriedPlace.Main, CarriedPlace.Main], a.Entries.Select(e => e.Place));
        Assert.Equal([0u, 3u, 7u], a.Entries.Select(e => e.Index));
        var bytes = CarriedCodec.Encode(a);
        var b = CarriedCodec.Decode(bytes, Hero, out var why, out var unknown);
        Assert.True(b is not null, why);
        Assert.False(unknown);
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(a.Entries, b.Entries);
        Assert.Equal((a.World, a.Generation, a.Revision, a.Witness), (b.World, b.Generation, b.Revision, b.Witness));
        Assert.Equal(bytes, CarriedCodec.Encode(b));  // canonical: the same bytes again

        var reordered = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1, a.Entries.Reverse());
        Assert.Equal(a.Id, reordered.Id);
        var changed = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1, [.. a.Entries.Take(2), a.Entries[2] with { Json = """{"Count":4}""" }]);
        Assert.NotEqual(a.Id, changed.Id);
    }

    [Fact]
    public void DamagedForeignOrUnknownSnapshotsAreNotRead()
    {
        var s = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1, [E(CarriedPlace.Main, 1, """{"Count":2}""")]);
        var text = Encoding.UTF8.GetString(CarriedCodec.Encode(s));

        Assert.Null(CarriedCodec.Decode(Encoding.UTF8.GetBytes(text.Replace("\"Count\":2", "\"Count\":9")), Hero, out var why, out _));
        Assert.Contains("damaged", why);
        Assert.Null(CarriedCodec.Decode(Encoding.UTF8.GetBytes(text), Other, out why, out _));
        Assert.Contains("not " + Other, why);

        var future = JsonNode.Parse(text)!.AsObject();
        future["schema"] = 2;
        Assert.Null(CarriedCodec.Decode(Encoding.UTF8.GetBytes(future.ToJsonString()), Hero, out why, out var unknown));
        Assert.True(unknown);  // the caller keeps such bytes as they are
        Assert.Null(CarriedCodec.Decode("[1]"u8, Hero, out _, out unknown));
        Assert.False(unknown);
        Assert.Null(CarriedCodec.Decode("{"u8, Hero, out why, out _));
        Assert.Contains("not JSON", why);
    }

    public static TheoryData<string, string> Broken => new()
    {
        { "kiln:gate", "Kiln's own" },
        { "kiln:paid", "Kiln's own" },
        { "kiln:uid", "Kiln's own" },
        { "worn16", "out of range" },
        { "witness", "16 hex digits" },
        { "unsorted", "not sorted" },
        { "twice", "not sorted" },
        { "big", "bytes" },
        { "deep", "not JSON" },
        { "ancestors", "ancestors, over" },
        { "ancestor", "not a snapshot id" },
        { "revision0", "revision 0" },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void ASnapshotOverABudgetOrMalformedIsRefusedWhole(string how, string reason)
    {
        var entries = new List<CarriedEntry> { E(CarriedPlace.Main, 1, """{"Count":1}"""), E(CarriedPlace.Main, 2, """{"Count":2}""") };
        var ancestry = new List<string>();
        ulong revision = 1;
        switch (how)
        {
            case "kiln:gate": entries.Add(E(CarriedPlace.Main, 3, "{}", mod: "kiln:gate", key: "key")); break;
            // a paid change's intent and Kiln's item id never come in from a player's machine (nor go out: CarriedValuesOf)
            case "kiln:paid": entries.Add(E(CarriedPlace.Main, 3, """{"state":"pending"}""", mod: "kiln:paid", key: "0123456789abcdef0123456789abcdef")); break;
            case "kiln:uid": entries.Add(E(CarriedPlace.Main, 3, "\"8f2b6c1e-0000-4000-8000-000000000001\"", mod: "kiln:uid", key: "id")); break;
            case "worn16": entries.Add(E(CarriedPlace.Worn, 16, "{}")); break;
            case "big": entries.Add(E(CarriedPlace.Main, 3, $"{{\"Tag\":\"{new string('x', InstanceStore.MaxValueBytes)}\"}}")); break;
            case "ancestors": ancestry.AddRange(Enumerable.Range(0, CarriedCodec.MaxAncestry + 1).Select(i => i.ToString("x64"))); break;
            case "revision0": revision = 0; break;
        }
        var s = new CarriedSnapshot(Hero, "world-a", 3, revision, ancestry, W1, entries);
        var o = JsonNode.Parse(Encoding.UTF8.GetString(CarriedCodec.Encode(s)))!.AsObject();
        var list = o["entries"]!.AsArray();
        switch (how)
        {
            case "witness": o["witness"] = "12"; break;
            case "unsorted": (list[0], list[1]) = (list[1]!.DeepClone(), list[0]!.DeepClone()); break;
            case "twice": list[1] = list[0]!.DeepClone(); break;
            case "ancestors":
                o["ancestry"] = new JsonArray(Enumerable.Range(0, CarriedCodec.MaxAncestry + 1).Select(i => (JsonNode?)i.ToString("x64")).ToArray());
                break;
            case "ancestor": o["ancestry"] = new JsonArray("not-an-id"); break;
        }
        var text = o.ToJsonString();
        if (how == "deep")  // deeper than any value the store keeps, under the envelope's levels
            text = text.Replace("""{"Count":1}""", string.Concat(Enumerable.Repeat("[", CarriedCodec.MaxDepth)) + string.Concat(Enumerable.Repeat("]", CarriedCodec.MaxDepth)));
        var got = CarriedCodec.Decode(Encoding.UTF8.GetBytes(text), Hero, out var why, out var unknown);
        Assert.Null(got);
        Assert.False(unknown);
        Assert.Contains(reason, why);
    }

    [Fact]
    public void BytesOverKilnNetsLargestMessageAreRefusedBeforeReadingAndAnyCountOfValuesUnderItIsRead()
    {
        Assert.Equal(16 * 1024 * 1024, CarriedCodec.MaxBytes);  // the ceiling of kiln.net's maxMessageBytes
        Assert.Null(CarriedCodec.Decode(new byte[CarriedCodec.MaxBytes + 1], Hero, out var why, out _));
        Assert.Contains("over", why);
        var s = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1,
            Enumerable.Range(0, 20000).Select(i => E(CarriedPlace.Main, 0, "1", key: $"k{i:D5}")));
        Assert.Equal(20000, CarriedCodec.Decode(CarriedCodec.Encode(s), Hero, out why, out _)!.Entries.Count);
    }

    // ---------------------------------------------------------------------------------------------- visits ----

    [Fact]
    public void AMissingSnapshotIsNeverAnEmptyOne()
    {
        var b = new CarriedLedger();
        Assert.Equal(CarriedVerdict.Missing, b.Decide(null, Hero, W1).Verdict);
        var empty = Snap(new CarriedLedger(), W1);
        var d = b.Decide(empty, Hero, W1);
        Assert.Equal(CarriedVerdict.Accept, d.Verdict);  // a complete empty snapshot: the explicit removal
        Assert.Empty(empty.Entries);
    }

    [Fact]
    public void AFirstVisitTakesAMatchingSnapshotAndParksOneOfAnotherInventory()
    {
        var s = Snap(new CarriedLedger(), W1, E(CarriedPlace.Main, 1, "{}"));
        Assert.True(new CarriedLedger().Decide(s, Hero, W1).Takes);
        var d = new CarriedLedger().Decide(s, Hero, W2);  // a restored or edited character save
        Assert.Equal(CarriedVerdict.Parked, d.Verdict);
        Assert.Contains("not the one the snapshot was made with", d.Reason);
        Assert.Equal(CarriedVerdict.Refused, new CarriedLedger().Decide(s, Other, W1).Verdict);
    }

    [Fact]
    public void AToBToAAndAToBToCToATakeTheDescendant()
    {
        var a = new CarriedLedger();
        var b = new CarriedLedger();
        var c = new CarriedLedger();
        var s1 = Snap(a, W1, E(CarriedPlace.Main, 1, """{"Count":1}"""));
        a.Take(s1);
        Assert.Equal(CarriedVerdict.Same, a.Decide(s1, Hero, W1).Verdict);

        Assert.True(b.Decide(s1, Hero, W1).Takes);  // A -> B
        b.Take(s1);
        var s2 = b.Next(Hero, "world-b", 2, W2, [E(CarriedPlace.Main, 1, """{"Count":2}""")]);
        b.Take(s2);
        Assert.Equal(2ul, s2.Revision);
        Assert.Equal([s1.Id], s2.Ancestry);
        var back = a.Decide(s2, Hero, W2);  // B -> A
        Assert.True(back.Takes, back.Reason);
        Assert.Contains("descendant", back.Reason);

        Assert.True(c.Decide(s2, Hero, W2).Takes);  // B -> C
        c.Take(s2);
        var s3 = c.Next(Hero, "world-c", 9, W1, [E(CarriedPlace.Main, 1, """{"Count":3}""")]);
        Assert.Equal(new[] { s2.Id, s1.Id }, s3.Ancestry);
        Assert.True(a.Decide(s3, Hero, W1).Takes);  // C -> A: A last saw s1, two hops back
        a.Take(s3);
        Assert.Equal(CarriedVerdict.Stale, a.Decide(s1, Hero, W1).Verdict);  // its own older copy never rolls it back
    }

    [Fact]
    public void RollbacksConflictsAndLostAncestryAreKeptNotTaken()
    {
        var a = new CarriedLedger();
        var s1 = Snap(a, W1, E(CarriedPlace.Main, 1, """{"Count":1}"""));
        a.Take(s1);
        var s2 = Snap(a, W1, E(CarriedPlace.Main, 1, """{"Count":2}"""));
        a.Take(s2);
        Assert.Equal(CarriedVerdict.Stale, a.Decide(s1, Hero, W1).Verdict);

        var elsewhere = new CarriedLedger();  // a branch from s1 that this world never saw
        elsewhere.Take(s1);
        var fork = elsewhere.Next(Hero, "world-b", 4, W1, [E(CarriedPlace.Main, 1, """{"Count":7}""")]);
        Assert.Equal(s2.Revision, fork.Revision);
        Assert.Equal(CarriedVerdict.Parked, a.Decide(fork, Hero, W1).Verdict);  // equal revision, other contents
        elsewhere.Take(fork);
        var later = elsewhere.Next(Hero, "world-b", 5, W1, []);
        var d = a.Decide(later, Hero, W1);
        Assert.Equal(CarriedVerdict.Parked, d.Verdict);  // newer, but not from s2: divergent history attaches nothing
        Assert.Contains("lost ancestry", d.Reason);

        var unrelated = new CarriedSnapshot(Hero, "world-x", 1, 1, [], W1, []);
        Assert.Equal(CarriedVerdict.Stale, a.Decide(unrelated, Hero, W1).Verdict);
    }

    [Fact]
    public void TheLedgerAndAncestryStayBounded()
    {
        var a = new CarriedLedger();
        CarriedSnapshot? s = null;
        for (var i = 0; i < CarriedLedger.MaxKnown + 10; i++)
        {
            s = Snap(a, W1, E(CarriedPlace.Main, 1, $"{{\"Count\":{i}}}"));
            a.Take(s);
        }
        Assert.Equal(CarriedLedger.MaxKnown, a.Known.Count);
        Assert.Equal(CarriedCodec.MaxAncestry, s!.Ancestry.Count);
        Assert.NotNull(CarriedCodec.Decode(CarriedCodec.Encode(s), Hero, out _, out _));
    }

    // ---------------------------------------------------------------------------------------------- pairing ----

    private static CarriedMap Capture(bool complete, params CarriedPair[] pairs) =>
        new(Join: false, complete, complete ? 0u : 4u, 77, 5, W1, 0x1122334455667788, Hero, 3, pairs);

    private static CarriedMap JoinMap(ulong witness, params CarriedPair[] pairs) =>
        new(Join: true, Complete: true, 0, 78, 0, witness, 0x1122334455667788, Hero, 4, pairs);

    private static CarriedPair P(CarriedPlace place, uint index, uint entity, uint item = Sword, ulong record = SwordRec, bool ambiguous = false) =>
        new(place, index, ambiguous, item, 1, entity, index, record);

    [Fact]
    public void ACaptureExportsOnlyItemsItSavedAndNeverFromARefusedMap()
    {
        var carried = new Dictionary<uint, (string, string, string)[]>
        {
            [101] = [("sword-mod", "kills", """{"Count":1}""")],
            [102] = [("sword-mod", "kills", """{"Count":2}"""), ("ring-mod", "glow", """{"On":true}""")],
            [999] = [("sword-mod", "kills", """{"Count":9}""")],  // in a chest, dropped, or only referenced: no pair, stays
        };
        IEnumerable<(string, string, string)> Of(uint e) => carried.GetValueOrDefault(e) ?? [];
        var map = Capture(true, P(CarriedPlace.Worn, 0, 101), P(CarriedPlace.Main, 4, 102, Ring, RingRec), P(CarriedPlace.Main, 5, 0));
        var entries = CarriedPairing.Export(map, Of, out var why)!;
        Assert.True(entries is not null, why);
        Assert.Equal(3, entries.Count);
        Assert.Contains(entries, e => e is { Place: CarriedPlace.Worn, Index: 0, Item: Sword, Record: SwordRec, Json: """{"Count":1}""" });
        Assert.Contains(entries, e => e is { Place: CarriedPlace.Main, Index: 4, Item: Ring, Mod: "ring-mod" });
        Assert.DoesNotContain(entries, e => e.Json.Contains("9"));

        Assert.Null(CarriedPairing.Export(Capture(false, P(CarriedPlace.Worn, 0, 101)), Of, out why));
        Assert.Contains("refused", why);
        Assert.Null(CarriedPairing.Export(Capture(true, P(CarriedPlace.Worn, 0, 101), P(CarriedPlace.Main, 1, 101)), Of, out why));
        Assert.Contains("two places", why);
        Assert.Null(CarriedPairing.Export(JoinMap(W1), Of, out _));
    }

    [Fact]
    public void AJoinAttachesTwinsByTheirOwnPlacesAndLeavesMovesAndChanges()
    {
        var s = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1,
        [
            E(CarriedPlace.Main, 3, """{"Count":3}"""),  // twin swords: equal records, two places
            E(CarriedPlace.Main, 7, """{"Count":7}"""),
            E(CarriedPlace.Worn, 2, """{"Count":20}"""),
            E(CarriedPlace.Extra, 1, """{"Count":11}"""),  // moved: the join has another record there
            E(CarriedPlace.Extra, 2, """{"Count":12}"""),  // levelled up elsewhere: another record hash
        ]);
        var join = JoinMap(W1, P(CarriedPlace.Main, 3, 503), P(CarriedPlace.Main, 7, 507), P(CarriedPlace.Worn, 2, 602),
            P(CarriedPlace.Extra, 1, 701, Ring, RingRec), P(CarriedPlace.Extra, 2, 702, Sword, SwordRec + 1));
        var (attach, left) = CarriedPairing.Attach(join, s);
        Assert.Equal([(503u, "{\"Count\":3}"), (507u, "{\"Count\":7}"), (602u, "{\"Count\":20}")],
            attach.Select(a => (a.Entity, a.Entry.Json)).OrderBy(x => x.Item1));
        Assert.Equal(2, left.Count);
        Assert.Contains(left, l => l.Entry.Index == 1 && l.Why.Contains($"item {Ring}"));
        Assert.Contains(left, l => l.Entry.Index == 2 && l.Why.Contains("not the saved one"));
    }

    [Fact]
    public void AnAmbiguousWornTwinOrADoubledEntityAttachesNothing()
    {
        var s = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1,
            [E(CarriedPlace.Worn, 0, """{"Count":1}"""), E(CarriedPlace.Worn, 1, """{"Count":2}"""), E(CarriedPlace.Main, 0, """{"Count":3}""")]);
        var (attach, left) = CarriedPairing.Attach(JoinMap(W1, P(CarriedPlace.Worn, 0, 601, ambiguous: true),
            P(CarriedPlace.Worn, 1, 602, ambiguous: true), P(CarriedPlace.Main, 0, 801)), s);
        Assert.Equal([801u], attach.Select(a => a.Entity));
        Assert.All(left, l => Assert.Contains("which item", l.Why));

        (attach, left) = CarriedPairing.Attach(JoinMap(W1, P(CarriedPlace.Worn, 0, 601), P(CarriedPlace.Worn, 1, 601), P(CarriedPlace.Main, 0, 801)), s);
        Assert.Equal([801u], attach.Select(a => a.Entity));
        Assert.Equal(2, left.Count(l => l.Why.Contains("two places")));

        (attach, left) = CarriedPairing.Attach(JoinMap(W1, P(CarriedPlace.Main, 0, 801), P(CarriedPlace.Main, 0, 802)), s);
        Assert.Empty(attach);
        Assert.Contains(left, l => l.Why.Contains("two items at its place"));
    }

    [Fact]
    public void ARefusedJoinAnotherCharacterOrAnotherInventoryAttachesNothing()
    {
        var s = new CarriedSnapshot(Hero, "world-a", 3, 1, [], W1, [E(CarriedPlace.Main, 0, "{}")]);
        var pairs = new[] { P(CarriedPlace.Main, 0, 801) };
        foreach (var (map, why) in new[]
                 {
                     (JoinMap(W2, pairs), "inventory is not the one"),
                     (JoinMap(W1, pairs) with { Complete = false, Reason = 8 }, "failed or was cancelled"),
                     (JoinMap(W1, pairs) with { Character = Other }, "another character"),
                     (Capture(true, pairs), "not a join"),
                 })
        {
            var (attach, left) = CarriedPairing.Attach(map, s);
            Assert.Empty(attach);
            Assert.Contains(why, Assert.Single(left).Why);
        }
    }

    [Fact]
    public void CarriedReviewRejectInvalidOwnersAndInconsistentPlaces()
    {
        var a = E(CarriedPlace.Main, 0, "{}");
        foreach (var other in new[] { a with { Mod = "other/mod" }, a with { Key = "different", Item = 99 }, a with { Key = "different", Record = 11 } })
        {
            var s = Snap(new CarriedLedger(), W1, a, other);
            Assert.Null(CarriedCodec.Decode(CarriedCodec.Encode(s), Hero, out _, out _));
        }
    }

    [Fact]
    public void CarriedReviewDuplicateEntityEvenWhenOnlyOnePlaceCarriesAValue()
    {
        var join = JoinMap(W1, P(CarriedPlace.Main, 0, 11), P(CarriedPlace.Main, 1, 11));
        var s = Snap(new CarriedLedger(), W1, E(CarriedPlace.Main, 0, "{}"));
        Assert.Empty(CarriedPairing.Attach(join, s).Attach);
    }

    [Fact]
    public void CarriedReviewPhysicalPositionsShareOneListAndWireIdsKeepTheOriginalCanonicalForm()
    {
        var a = E(CarriedPlace.Main, 247, """{"value":"a+b"}""");
        var b = E(CarriedPlace.Extra, 0, "{}");
        var impossible = Snap(new CarriedLedger(), W1, a, b);
        Assert.Null(CarriedCodec.Decode(CarriedCodec.Encode(impossible), Hero, out _, out _));
        var edge = Snap(new CarriedLedger(), W1, a with { Index = 246 }, b);
        var wire = CarriedCodec.Encode(edge);
        var body = JsonNode.Parse(wire)!.AsObject();
        body.Remove("id");
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()))), edge.Id);
        Assert.Equal(edge.Id, CarriedCodec.Decode(wire, Hero, out _, out _)!.Id);
    }
}

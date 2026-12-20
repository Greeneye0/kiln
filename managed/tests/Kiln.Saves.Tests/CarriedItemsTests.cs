// SPDX-License-Identifier: MIT
// Item data between worlds, the parts without a game (CarriedItems.cs): the snapshot codec with its budgets, the visit
// reducer (first visit, A -> B -> A, A -> B -> C -> A, rollback, lost ancestry, a restored character save, an empty
// snapshot) and the pairing of entries with kiln.items' carried pairs at a capture and a join (twins, moves, worn and
// list places, ambiguous worn twins, refused maps). What this proves: the rules, on fixed inputs. Not proven here: that a
// real game's captures and joins give these maps (native carried_map tests and the static RE test), or delivery (not built).
// The canonical bytes, ids and errors are compared with the JsonObject tree the codec used to build, and the allocations of
// a large snapshot are bounded. Not proven here: frame time in a live world.
using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        for (var i = 0; i < CarriedLedger.MaxNamed + 10; i++)
        {
            s = Snap(a, W1, E(CarriedPlace.Main, 1, $"{{\"Count\":{i}}}"));
            a.Take(s);
        }
        Assert.Equal(CarriedLedger.MaxKnown, a.Known.Count);
        Assert.Equal(CarriedLedger.MaxNamed, s!.Ancestry.Count);
        Assert.NotNull(CarriedCodec.Decode(CarriedCodec.Encode(s), Hero, out _, out _));
    }

    /// <summary>One world as a character lives in it: visits with saves, and a restart between any two visits.</summary>
    private sealed class Life(string world)
    {
        private CarriedLedger _ledger = new();
        private int _saves;

        public CarriedSnapshot? Last { get; private set; }

        public CarriedDecision Visit(CarriedSnapshot? copy, int saves, bool restart = true)
        {
            if (restart) _ledger = CarriedLedger.Read(_ledger.Write());
            var d = _ledger.Decide(copy, Hero, W1);
            if (d.Takes) _ledger.Take(Last = copy!);
            else
            {
                if (copy is not null && _ledger.Had(copy.Id)) _ledger.Began(copy.Id);
                if (_ledger.LastId is { } last) _ledger.Began(last);
            }
            for (var i = 0; i < saves; i++)
            {
                Last = _ledger.Next(Hero, world, 1, W1, [E(CarriedPlace.Main, 1, $"{++_saves}")]);
                _ledger.Made(Last);
            }
            return d;
        }
    }

    [Fact]
    public void CarriedRoundSevenTheWorldsBeforeALongLifeElsewhereAreNotForgotten()
    {
        Life a = new("a"), b = new("b"), c = new("c"), looked = new("looked");
        a.Visit(null, 50);
        c.Visit(a.Last, 50);
        Assert.True(b.Visit(c.Last, 2000).Takes);  // hours of play in one visit
        for (var i = 0; i < 400; i++) Assert.Equal(CarriedVerdict.Same, b.Visit(b.Last, 40, restart: i % 3 != 0).Verdict);  // more visits than ids
        Assert.True(looked.Visit(b.Last, 0).Takes);  // takes the copy, changes nothing
        for (var i = 0; i < CarriedLedger.MaxBegan; i++) Assert.Equal(CarriedVerdict.Same, b.Visit(b.Last, 40).Verdict);
        Assert.Equal(CarriedLedger.MaxNamed, b.Last!.Ancestry.Count);
        Assert.Equal([c.Last!.Id, c.Last.Ancestry[0]], b.Last.Ancestry.Take(2));
        Assert.Equal(b.Last.Wire, CarriedCodec.Decode(b.Last.Wire, Hero, out _, out _)?.Wire);
        Assert.True(looked.Visit(b.Last, 0).Takes);
        var fromB = b.Last;
        Assert.True(c.Visit(fromB, 3).Takes);
        Assert.True(a.Visit(c.Last, 3).Takes);
        // and the worlds in use stay known however often the character moves between them
        for (var i = 0; i < 2 * CarriedLedger.MaxNamed; i++)
        {
            Assert.True(b.Visit(a.Last, 40).Takes);
            Assert.True(a.Visit(b.Last, 40, restart: i % 2 == 0).Takes);
            if (i % 60 == 59) Assert.True(c.Visit(a.Last, 0).Takes);
        }
    }

    [Fact]
    public void CarriedRoundSevenAWorldRestoredFromABackupKnowsItsLatestSaves()
    {
        var here = new CarriedLedger();
        here.Take(Snap(new CarriedLedger(), W1, E(CarriedPlace.Main, 1, "0")));
        var old = new List<CarriedLedger>();
        CarriedSnapshot? last = null;
        for (var i = 1; i <= 500; i++)
        {
            last = here.Next(Hero, "world-a", 1, W1, [E(CarriedPlace.Main, 1, $"{i}")]);
            here.Made(last);
            old.Insert(0, CarriedLedger.Read(here.Write()));
        }
        for (var back = 1; back <= CarriedLedger.MaxMade; back++) Assert.True(old[back].Decide(last, Hero, W1).Takes, $"{back} saves back");
        Assert.Equal(CarriedVerdict.Parked, old[100].Decide(last, Hero, W1).Verdict);  // not known, and nothing is guessed
    }

    [Fact]
    public void CarriedRoundSevenASnapshotOfALaterKilnThatNamesMoreIsTaken()
    {
        var ids = Enumerable.Range(0, CarriedCodec.MaxAncestry).Select(i => i.ToString("x64")).ToArray();
        var later = new CarriedSnapshot(Hero, "world-b", 3, 5000, ids, W1, [E(CarriedPlace.Main, 1, "1")]);
        var read = CarriedCodec.Decode(CarriedCodec.Encode(later), Hero, out var why, out _);
        Assert.True(read is not null, why);
        Assert.Equal(ids, read.Ancestry);  // all of it: its id is the hash of what was written
        // a world whose last is the last one named still sees that the snapshot descends from it
        var a = CarriedLedger.Read(new JsonObject { ["last"] = ids[^1], ["revision"] = 7UL, ["ancestry"] = new JsonArray(), ["known"] = new JsonArray() });
        Assert.True(a.Decide(read, Hero, W1).Takes);
        a.Take(read);
        a = CarriedLedger.Read(a.Write());
        Assert.Equal(ids, a.LastAncestry);  // the world's record keeps the snapshot and its ids alike
        // and the world's own next snapshot names as many as this version does, the first ones first
        var next = Snap(a, W1, E(CarriedPlace.Main, 1, "2"));
        Assert.Equal(CarriedLedger.MaxNamed, next.Ancestry.Count);
        Assert.Equal(ids.Take(CarriedLedger.MaxTaken), next.Ancestry.Take(CarriedLedger.MaxTaken));
        Assert.Contains(read.Id, next.Ancestry);
    }

    // ------------------------------------------------------------------------------------------- settled offers ----

    private static CarriedSnapshot Theirs(int n, ulong revision = 5) => new(Hero, "world-b", 1, revision, [], W1, [E(CarriedPlace.Main, 1, $"{n}")]);

    [Fact]
    public void CarriedRoundEightASettledOfferIsNamedFirstUntilASnapshotNamesIt()
    {
        var here = new CarriedLedger();
        var last = Snap(here, W1, E(CarriedPlace.Main, 1, "1"));
        here.Made(last);
        var (x, y) = (Theirs(10, 40), Theirs(11, 7));
        Assert.Equal(CarriedVerdict.Parked, here.Decide(x, Hero, W1).Verdict);
        here.Settle(x.Id, x.Revision);
        here.Settle(y.Id, y.Revision);
        Assert.True(here.Joins);
        here = CarriedLedger.Read(here.Write());  // a save without a snapshot
        Assert.True(here.Joins);
        Assert.Equal(CarriedVerdict.Stale, here.Decide(x, Hero, W1).Verdict);
        Assert.Equal(CarriedVerdict.Stale, here.Decide(x, Hero, W1 + 1).Verdict);  // also with another inventory
        for (var i = 0; i < 2 * CarriedLedger.MaxNamed; i++)
        {
            var next = Snap(here, W1, E(CarriedPlace.Main, 1, $"{100 + i}"));
            Assert.Equal(41UL + (ulong)i, next.Revision);  // newer than both lines
            Assert.Equal(new[] { y.Id, x.Id }, next.Ancestry.Take(2));
            Assert.Contains(here.LastId, next.Ancestry);
            foreach (var theirs in new[] { x, y, last })
            {
                var there = new CarriedLedger();
                there.Take(theirs);
                Assert.True(i > 20 && theirs == last || there.Decide(next, Hero, W1).Takes, $"{i}");
            }
            here.Made(next);
            Assert.False(here.Joins);
            if (i % 50 == 3) here = CarriedLedger.Read(here.Write());
        }
    }

    // A decision on a world that has no snapshot of the character yet is one too: the copy is not a first visit's then.
    [Fact]
    public void CarriedRoundEightASettledOfferIsNotAFirstVisitsCopy()
    {
        var here = new CarriedLedger();
        var x = Theirs(10, 40);
        Assert.Equal(CarriedVerdict.Accept, here.Decide(x, Hero, W1).Verdict);
        here.Settle(x.Id, x.Revision);
        here = CarriedLedger.Read(here.Write());
        Assert.Equal(CarriedVerdict.Stale, here.Decide(x, Hero, W1).Verdict);
        var first = Snap(here, W1);
        Assert.Equal((41UL, x.Id), (first.Revision, Assert.Single(first.Ancestry)));
    }

    // A full list forgets the oldest. That one is a dispute again when it comes back, here and where it was made: it is never
    // taken over the values here, and these are never taken over its own.
    [Fact]
    public void CarriedRoundEightAForgottenSettledOfferIsADisputeAgain()
    {
        var here = new CarriedLedger();
        here.Made(Snap(here, W1, E(CarriedPlace.Main, 1, "1")));
        var offers = Enumerable.Range(0, CarriedLedger.MaxSettled + 1).Select(i => Theirs(10 + i, 5 + (ulong)i)).ToArray();
        foreach (var o in offers) here.Settle(o.Id, o.Revision);
        Assert.Equal(CarriedLedger.MaxSettled, here.Write()["settled"]!.AsArray().Count);
        foreach (var ledger in new[] { here, CarriedLedger.Read(here.Write()) })
        {
            Assert.False(ledger.Settled(offers[0].Id));
            Assert.Equal(CarriedVerdict.Parked, ledger.Decide(offers[0], Hero, W1).Verdict);
            Assert.All(offers.Skip(1), o => Assert.Equal(CarriedVerdict.Stale, ledger.Decide(o, Hero, W1).Verdict));
            var next = Snap(ledger, W1, E(CarriedPlace.Main, 1, "2"));
            foreach (var o in offers)
            {
                var there = new CarriedLedger();
                there.Take(o);
                Assert.Equal(o != offers[0], there.Decide(next, Hero, W1).Takes);
            }
            ledger.Made(next);
            Assert.Equal(CarriedVerdict.Stale, ledger.Decide(offers[0], Hero, W1).Verdict);  // older than the line now: never taken
            Assert.False(ledger.Had(offers[0].Id));  // so it is kept as another world's
        }
        // settled again: once in the list, the newest
        here.Settle(offers[5].Id, offers[5].Revision);
        Assert.Equal(offers[5].Id, here.Write()["settled"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(CarriedLedger.MaxSettled, here.Write()["settled"]!.AsArray().Count);
    }

    [Fact]
    public void CarriedRoundNineASettledOfferJoinsWhateverItsRevisionIs()
    {
        var here = new CarriedLedger();
        here.Made(Snap(here, W1, E(CarriedPlace.Main, 1, "1")));
        for (ulong below = 1; below <= 3; below++)
        {
            var theirs = Theirs((int)below, ulong.MaxValue - below);
            here.Settle(theirs.Id, theirs.Revision);
            here = CarriedLedger.Read(here.Write());
            Assert.True(here.Joins);
            for (var i = 0; i < 4; i++)
            {
                var next = CarriedCodec.Decode(Snap(here, W1, E(CarriedPlace.Main, 1, $"{below}{i}")).Wire, Hero, out var why, out _);
                Assert.True(next is not null, why);
                var there = new CarriedLedger();
                there.Take(theirs);
                Assert.True(there.Decide(next, Hero, W1).Takes);
                here.Made(next);
            }
            Assert.Equal(CarriedVerdict.Stale, here.Decide(theirs, Hero, W1).Verdict);
        }
    }

    // What does not read in the list joins nothing. The ledger, its last snapshot and the rest of the list stay.
    [Fact]
    public void CarriedRoundEightADamagedSettledListOnlyForgets()
    {
        var here = new CarriedLedger();
        here.Made(Snap(here, W1, E(CarriedPlace.Main, 1, "1")));
        var (good, bad) = (Theirs(1), Theirs(2));
        here.Settle(good.Id, good.Revision);
        here.Settle(bad.Id, bad.Revision);
        string[] whole = ["null", "7", "\"x\"", "{}", "[]", "[[]]", "[null,1,\"x\"]"];
        foreach (var text in whole)
        {
            var doc = here.Write();
            doc["settled"] = JsonNode.Parse(text);
            var back = CarriedLedger.Read(doc);
            Assert.Equal((here.LastId, false), (back.LastId, back.Joins));
        }
        string[] ids = ["null", "7", "{}", "\"\"", $"\"{bad.Id[..63]}\"", $"\"{bad.Id.ToUpperInvariant()}z\"", $"\"{good.Id}\""];
        string[] revisions = ["null", "\"5\"", "-1", "1.5", "1e400", "[]", "18446744073709551614", "18446744073709551616"];
        foreach (var (id, revision) in ids.Select(i => (i, "5")).Concat(revisions.Select(r => ($"\"{bad.Id}\"", r))))
        {
            var doc = here.Write();
            doc["settled"]![0] = JsonNode.Parse($"{{\"id\":{id},\"revision\":{revision}}}");
            var back = CarriedLedger.Read(doc);
            Assert.True(back.Settled(good.Id) && !back.Settled(bad.Id), $"{id} {revision}");
            Assert.Equal(CarriedVerdict.Parked, back.Decide(bad, Hero, W1).Verdict);
            Assert.Equal(here.LastId, back.LastId);
        }
        var longer = here.Write();
        for (var i = 0; i < 5000; i++) longer["settled"]!.AsArray().Add(new JsonObject { ["id"] = i.ToString("x64"), ["revision"] = 3UL });
        Assert.Equal(CarriedLedger.MaxSettled, CarriedLedger.Read(longer).Write()["settled"]!.AsArray().Count);
        // any byte changed: the list forgets or remembers another id, and the rest reads as before or the ledger is refused
        var bytes = Encoding.UTF8.GetBytes(here.Write().ToJsonString());
        var random = new Random(8);
        for (var i = 0; i < 20_000; i++)
        {
            var cut = (byte[])bytes.Clone();
            cut[random.Next(cut.Length)] = (byte)random.Next(32, 127);
            CarriedLedger back;
            try
            {
                if (JsonNode.Parse(cut) is not JsonObject o) continue;
                back = CarriedLedger.Read(o);
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException) { continue; }
            Assert.True(JsonNode.DeepEquals(back.Write(), CarriedLedger.Read(back.Write()).Write()));
            if (back.LastId is not null) Assert.True(CarriedCodec.Decode(Snap(back, W1, E(CarriedPlace.Main, 1, "3")).Wire, Hero, out var why, out _) is not null, why);
        }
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

    // ---------------------------------------------------------------------- canonical bytes and allocations ----

    private static CarriedSnapshot New(string world, ulong revision, IEnumerable<string> ancestry, IEnumerable<CarriedEntry> entries) =>
        new(Hero, world, 3, revision, ancestry, W1, entries);

    private static string Nested(int depth) => new string('[', depth) + new string(']', depth);

    // The JsonObject tree that Freeze built through af6189c386, kept only as the reference for the canonical bytes, the id
    // and the exceptions.
    private static (string Id, byte[] Wire) FormerFreeze(string world, ulong revision, IEnumerable<string> ancestry, IEnumerable<CarriedEntry> entries)
    {
        var sorted = entries.ToList();
        sorted.Sort(CarriedEntry.Compare);
        var list = new JsonArray();
        foreach (var e in sorted)
            list.Add(new JsonObject
            {
                ["place"] = CarriedCodec.PlaceName(e.Place), ["index"] = e.Index, ["item"] = e.Item,
                ["record"] = e.Record.ToString("x16", CultureInfo.InvariantCulture), ["mod"] = e.Mod, ["key"] = e.Key, ["value"] = JsonNode.Parse(e.Json),
            });
        var body = new JsonObject
        {
            ["schema"] = CarriedSnapshot.Schema, ["character"] = Hero.ToString("D"), ["world"] = world, ["generation"] = 3UL, ["revision"] = revision,
            ["ancestry"] = new JsonArray(ancestry.Take(CarriedCodec.MaxAncestry).Select(a => (JsonNode?)a).ToArray()),
            ["witness"] = W1.ToString("x16", CultureInfo.InvariantCulture), ["entries"] = list,
        };
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        foreach (var (key, value) in body)
        {
            writer.WritePropertyName(key);
            value!.WriteTo(writer);
        }
        writer.Flush();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(buffer.WrittenSpan);
        hash.AppendData("}"u8);
        var id = Convert.ToHexStringLower(hash.GetHashAndReset());
        writer.WriteString("id", id);
        writer.WriteEndObject();
        writer.Flush();
        return (id, buffer.WrittenSpan.ToArray());
    }

    // Values in other forms than the canonical one: raw and escaped non-ASCII text in either case, surrogate pairs,
    // characters the default encoder escapes, short escapes, number spellings, literals, whitespace, a repeated key,
    // escaped names, the deepest value a separate parse reads, and a long Unicode string.
    private static readonly string[] Forms =
    [
        """{"Count":2}""",
        "\"é ü ß 中文\"",
        """ "\u00e9\u00E9" """,
        "\"\U0001F600 \ud83d\ude00\"",
        """ "\ud83d\ude00" """,
        """ "<script>&'+`\"\\\/" """,
        """ "\u0001\n\t\b\f\r\u007f\u2028\u2029" """,
        "[1,-0,1.0,1e5,1E+05,-1.5e-3,123456789012345678901234567890,0.1]",
        "true", "false", "[]", "{}",
        """ { "a" : [ 1 , 2 ] , "b" : { } } """,
        """{"a":1,"a":2}""",
        """{"é<":1,"\u0041":2}""",
        Nested(64),
        "\"" + new string('é', 10000) + "\"",
    ];

    [Fact]
    public void CarriedAllocationsCanonicalBytesMatchTheFormerTree()
    {
        var entries = Forms.Select((v, i) => E(CarriedPlace.Main, (uint)i, v, key: $"k{i:D2}")).ToList();
        foreach (var e in entries.Append(E(CarriedPlace.Worn, 0, "null", key: "nothing")))
        {
            var (id, bytes) = FormerFreeze("world-a", 1, [], [e]);
            var one = New("world-a", 1, [], [e]);
            Assert.Equal(id, one.Id);
            Assert.Equal(bytes, one.Wire);
        }
        var names = E(CarriedPlace.Extra, 2, "{}", mod: "mod-é<&>", key: "kéy <+> \"q\" \\ \U0001F600");
        string[] ancestry = [new string('a', 64), new string('b', 64)];
        const string world = "wörld <&> \U0001F600";
        var former = FormerFreeze(world, 2, ancestry, [.. entries, names]);
        var all = New(world, 2, ancestry, [.. entries, names]);
        Assert.Equal(former.Id, all.Id);
        Assert.Equal(former.Wire, all.Wire);
        Assert.True(all.Wire.All(b => b < 0x80));  // the canonical form is ASCII: its length is its size

        // A world reads its own bytes back unchanged. A value in another form reads as its canonical text.
        var own = New("world-a", 1, [], entries);
        var read = CarriedCodec.Decode(own.Wire, Hero, out var why, out _);
        Assert.True(read is not null, why);
        Assert.Equal(entries.Select(e => JsonNode.Parse(e.Json)!.ToJsonString()), read.Entries.Select(e => e.Json));
        Assert.Equal(own.Wire, read.Wire);
        // Another writer's whitespace and raw UTF-8 for the same snapshot read as the same canonical bytes and id.
        var indented = JsonNode.Parse(own.Wire, documentOptions: new JsonDocumentOptions { MaxDepth = CarriedCodec.MaxDepth })!
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true, MaxDepth = CarriedCodec.MaxDepth });
        var raw = Encoding.UTF8.GetString(own.Wire).Replace("\\u00E9", "é");
        Assert.NotEqual(Encoding.UTF8.GetString(own.Wire), raw);
        foreach (var form in new[] { indented, raw })
            Assert.Equal(own.Wire, CarriedCodec.Decode(Encoding.UTF8.GetBytes(form), Hero, out _, out _)?.Wire);
    }

    [Fact]
    public void CarriedAllocationsKeepTheFormerErrorsAndTheirOrder()
    {
        static void Same(string world, params CarriedEntry[] entries)
        {
            var expected = Record.Exception(() => FormerFreeze(world, 1, [], entries));
            var actual = Record.Exception(() => New(world, 1, [], entries));
            Assert.NotNull(expected);
            Assert.Equal(expected.GetType(), actual?.GetType());
            Assert.Equal(expected.Message, actual!.Message);
        }
        var deep = E(CarriedPlace.Main, 1, Nested(65));
        var lone = E(CarriedPlace.Main, 1, """ "\ud800" """);  // parses, cannot be written
        var badKey = E(CarriedPlace.Main, 2, "{}", key: "k\ud800");  // written as the tree wrote it, not refused
        var unreadable = E(CarriedPlace.Main, 3, "{");
        Same("world-a", deep);
        Same("world-a", lone);
        var (formerId, formerWire) = FormerFreeze("world-a", 1, [], [badKey]);
        var written = New("world-a", 1, [], [badKey]);
        Assert.Equal(formerId, written.Id);
        Assert.Equal(formerWire, written.Wire);
        Same("world-a", unreadable);
        Same("world-a", E(CarriedPlace.Main, 1, null!));
        // the tree parsed every value before writing: a later unreadable value is reported first
        Same("world-a", lone, unreadable);
        Same("world-a", badKey, unreadable);
        Same("world-a", lone, badKey);
        Same(null!, E(CarriedPlace.Main, 1, "{}"));
        Same(null!, unreadable);

        // A value deeper than 64 levels fails as its own parse did, until the envelope's limit refuses the whole input.
        var wire = Encoding.UTF8.GetString(New("world-a", 1, [], [E(CarriedPlace.Main, 1, """{"Count":1}""")]).Wire);
        foreach (var depth in new[] { 64, 65, 69, 70 })
        {
            var got = CarriedCodec.Decode(Encoding.UTF8.GetBytes(wire.Replace("""{"Count":1}""", Nested(depth))), Hero, out var why, out var unknown);
            Assert.Null(got);
            Assert.False(unknown);
            if (depth == 64) Assert.Contains("damaged", why);  // read, but not the snapshot its id names
            else if (depth < 70) Assert.Equal(Record.Exception(() => JsonNode.Parse(Nested(depth)))!.Message, why);
            else Assert.StartsWith("not JSON", why);
        }
        // an array and a span of the same input read alike, a null array as an empty input
        Assert.Null(CarriedCodec.Decode((byte[])null!, Hero, out var none, out var noneUnknown));
        Assert.Null(CarriedCodec.Decode(ReadOnlySpan<byte>.Empty, Hero, out var empty, out var emptyUnknown));
        Assert.StartsWith("not JSON", none);
        Assert.Equal((empty, emptyUnknown), (none, noneUnknown));
        // the store's budget is the canonical size: raw UTF-8 under it can still be over once escaped
        var big = wire.Replace("""{"Count":1}""", "\"" + new string('é', 11000) + "\"");
        Assert.True(Encoding.UTF8.GetByteCount(big) < InstanceStore.MaxValueBytes);
        Assert.Null(CarriedCodec.Decode(Encoding.UTF8.GetBytes(big), Hero, out var over, out _));
        Assert.Contains($"over {InstanceStore.MaxValueBytes} bytes", over);
    }

    [Fact]
    public void CarriedAllocationsLargeSnapshotsAreNotCopiedAgainAndAgain()
    {
        foreach (var value in new[] { "{\"Count\":12,\"Tag\":\"" + new string('x', 63 * 1024) + "\"}", "\"" + new string('é', 10000) + "\"" })
        {
            var bytes = New("world-a", 1, [], Enumerable.Range(0, 64).Select(i => E(CarriedPlace.Main, 1, value, key: $"entry-{i:D3}"))).Wire;
            for (var warm = 0; warm < 2; warm++) Assert.NotNull(CarriedCodec.Decode(bytes, Hero, out _, out _));  // fills the pools
            var before = GC.GetAllocatedBytesForCurrentThread();
            var read = CarriedCodec.Decode(bytes, Hero, out var why, out _);
            var decoding = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(read is not null, why);
            before = GC.GetAllocatedBytesForCurrentThread();
            var again = New("world-a", 1, [], read.Entries);
            var freezing = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(bytes, again.Wire);
            TestContext.Current.TestOutputHelper?.WriteLine($"carried codec: {bytes.Length} B snapshot, decode {decoding} B, freeze {freezing} B allocated");
            // The values as UTF-16 (2x), the canonical bytes and the room they are written in (1x each). The former tree
            // also copied the input and every value and regrew its buffer: 7x and more for a decode, 4x for a freeze.
            Assert.InRange(decoding, bytes.Length, 6L * bytes.Length);
            Assert.InRange(freezing, bytes.Length, 3L * bytes.Length);
        }
    }
}

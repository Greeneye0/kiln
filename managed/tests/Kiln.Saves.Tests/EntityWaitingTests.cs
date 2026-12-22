// SPDX-License-Identifier: MIT
// EntityData.Waiting and Matched per mod (0.2.0-dev.29.15): the loaded attachments one mod still waits for, and those
// matched to a loaded entity. Waiting was documented as the calling mod's count but answered every mod's (Busy Hands read
// another mod's records as its own settings still missing).
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("entity identity")]
public sealed class EntityWaitingTests
{
    private static readonly Guid Kiln = Guid.Parse("00000003-0000-0000-0000-000000000003");
    private static readonly Guid Chest = Guid.Parse("00000002-0000-0000-0000-000000000002");

    public EntityWaitingTests()
    {
        TestWorld.Reset();
        TestWorld.Templates[Kiln] = new(3, 9, "PropKiln");
        TestWorld.Templates[Chest] = new(3, 9, "PropChest");
    }

    private static JsonObject Saved(params (Guid Template, double X)[] at) => JsonNode.Parse(
        "{\"entities\":[" + string.Join(",", at.Select(a => $"{{\"template\":\"{a.Template}\",\"pos\":[{a.X},0,0],\"keys\":{{\"cfg\":1}}}}")) + "]}")!.AsObject();

    [Fact]
    public void WaitingAndMatchedCountTheAskingModsAttachmentsOnly()
    {
        var t = new EntityTable();
        t.Absorb("busy-hands", Saved((Kiln, 10), (Kiln, 20)));
        t.Absorb("other-mod", Saved((Chest, 30), (Kiln, 10)));  // also on busy-hands' kiln at 10: one record, both mods' keys
        t.StartMatching();
        Assert.Equal(3, t.UnresolvedCount);                     // what EntityData.Waiting answered before, for any mod
        Assert.Equal(2, t.UnresolvedFor("busy-hands"));
        Assert.Equal(2, t.UnresolvedFor("other-mod"));
        Assert.Equal(0, t.UnresolvedFor("a-third-mod"));
        Assert.Equal(0, t.MatchedFor("busy-hands"));

        // the world loads the kiln at 10: both mods' records on it are matched, busy-hands' other kiln still waits
        TestWorld.World[5001] = new SpawnLink.Ent(new EntityId(5001), Kiln, null, new WorldPosition(10, 0, 0), 0);
        Assert.NotNull(t.FindOrMatch(new EntityId(5001)));
        Assert.Equal((1, 1), (t.UnresolvedFor("busy-hands"), t.MatchedFor("busy-hands")));
        Assert.Equal((1, 1), (t.UnresolvedFor("other-mod"), t.MatchedFor("other-mod")));
        Assert.Equal(0, t.MatchedFor("a-third-mod"));

        // a new world's data: the counts start again
        t.Clear();
        Assert.Equal((0, 0), (t.UnresolvedFor("busy-hands"), t.MatchedFor("busy-hands")));
    }

    // ---- a record waits for its entity for as long as it takes ----

    private static readonly Dictionary<string, JsonSerializerOptions> Json = new();

    private static EntityId Place(uint id, Guid template, double x, long? generation = null)
    {
        var e = new EntityId(id);
        TestWorld.World[id] = new SpawnLink.Ent(e, template, null, new WorldPosition(x, 0, 0), 0, generation);
        return e;
    }

    private static void SetField(EntityTable t, string field, object value) =>
        typeof(EntityTable).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.SetValue(t, value);

    private static void Later(EntityTable t)
    {
        foreach (var field in new[] { "_nextCheck", "_nextMatch", "_nextTurn" }) SetField(t, field, DateTime.MinValue);
        t.Tick();
    }

    private static void EndWindow(EntityTable t)
    {
        SetField(t, "_matchUntil", DateTime.UtcNow.AddSeconds(-1));
        Later(t);
        Later(t);  // one miss per session however often the table ticks
    }

    private static EntityTable Load(IEnumerable<(string Mod, byte[] Data)> saved)
    {
        var t = new EntityTable();
        foreach (var (mod, data) in saved) t.Absorb(mod, JsonNode.Parse(data)!.AsObject());
        t.StartMatching();
        return t;
    }

    private static EntityTable Load(string mod, JsonObject doc)
    {
        var t = new EntityTable();
        t.Absorb(mod, doc);
        t.StartMatching();
        return t;
    }

    private static int Missed(List<(string mod, byte[] data)> saved) =>
        JsonNode.Parse(Assert.Single(saved).data)!["entities"]!.AsArray().Single()!["missed"]?.GetValue<int>() ?? 0;

    [Fact]
    public void FiveSessionsWithoutTheEntityThenEveryValueIsBack()
    {
        var t = Load("a-mod", Saved((Chest, 10)));
        for (var session = 1; session <= 5; session++)
        {
            EndWindow(t);
            Assert.Equal(1, t.UnresolvedCount);
            var saved = t.Stage(Json).ToList();
            Assert.Equal(session, Missed(saved));
            t = Load(saved);
        }
        var chest = Place(5001, Chest, 10);
        t.Tick();
        Assert.Equal("1", t.FindOrMatch(chest)!.ByMod["a-mod"]["cfg"].Json);
        Assert.Equal(0, Missed(t.Stage(Json).ToList()));
    }

    [Fact]
    public void AnEntityThatLoadsThirtyMinutesInIsMatchedWithoutARead()
    {
        var t = Load("a-mod", Saved((Chest, 10)));
        t.Tick();
        EndWindow(t);
        Place(5001, Chest, 10);
        Later(t);
        Assert.Equal((1, 0), (t.LiveCount, t.UnresolvedCount));
        Assert.Equal(0, Missed(t.Stage(Json).ToList()));  // found after the window: not a miss
    }

    [Fact]
    public void ARecordSavedWithTwoMissedSessionsIsLoadedAndKept()
    {
        var doc = Saved((Chest, 10));
        doc["entities"]![0]!["missed"] = 2;
        var t = Load("a-mod", doc);
        EndWindow(t);
        Assert.Equal(1, t.UnresolvedCount);
        Assert.Equal(3, Missed(t.Stage(Json).ToList()));
    }

    [Fact]
    public void ASessionThatHadTheEntityIsNotAMissAfterItUnloads()
    {
        var t = Load("a-mod", Saved((Chest, 10)));
        var chest = Place(0x8000_0000 | 7, Chest, 10);
        t.Tick();
        TestWorld.World.Remove(chest.Value);
        Later(t);
        EndWindow(t);
        Assert.Equal(1, t.UnresolvedCount);
        Assert.Equal(0, Missed(t.Stage(Json).ToList()));
    }

    // A mod that spawns its own prop at every start has its data back after a start or two without the mod (as before
    // 0.2.0-dev.33.26). The save cannot say more than how many sessions a record has missed.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]   // the second session without it, past its ten minutes
    [InlineData(2, false)]  // the third, before they are over
    public void AnEntityMadeThisSessionTakesARecordThatMissedOneOrTwo(int missed, bool pastTheWindow)
    {
        var doc = Saved((Chest, 10));
        doc["entities"]![0]!["missed"] = missed;
        var t = Load("a-mod", doc);
        if (pastTheWindow) EndWindow(t);
        var spawned = Place(5001, Chest, 10, generation: 700);
        Later(t);
        Assert.Equal("1", t.FindOrMatch(spawned)!.ByMod["a-mod"]["cfg"].Json);
        Assert.Equal(0, Missed(t.Stage(Json).ToList()));
    }

    private static EntityTable WithMissed(int missed, bool pastTheWindow = false)
    {
        var doc = Saved((Chest, 10));
        doc["entities"]![0]!["missed"] = missed;
        var t = Load("a-mod", doc);
        if (pastTheWindow) EndWindow(t);
        return t;
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(2, true)]  // the third session's ten minutes are over: 33.25 dropped it here
    [InlineData(40, false)]
    public void AnEntityMadeThisSessionNeverTakesARecordThatMissedThree(int missed, bool pastTheWindow)
    {
        var t = WithMissed(missed, pastTheWindow);
        var built = Place(5001, Chest, 10.2, generation: 700);  // beside the spot; it has a SpawnTime
        Later(t);
        Assert.Null(t.FindOrMatch(built));
        Assert.Empty(t.Attach(built).ByMod);
        Assert.Equal(1, t.UnresolvedCount);

        // nor after a restart, when it is loaded like the old one would be
        var saved = t.Stage(Json).ToList();
        TestWorld.World.Clear();
        t = Load(saved);
        var loaded = Place(31, Chest, 10.2);
        Later(t);
        Assert.Null(t.FindOrMatch(loaded));
        var old = Place(32, Chest, 10);  // the one it is of comes back exactly where it stood
        Later(t);
        Assert.Equal("1", t.FindOrMatch(old)!.ByMod["a-mod"]["cfg"].Json);
    }

    [Fact]
    public void ARecordThatMissedThreeGoesWhenAnotherIsMadeExactlyOnItsPlace()
    {
        var t = WithMissed(3);
        var built = Place(5001, Chest, 10, generation: 700);
        Assert.Null(t.FindOrMatch(built));
        Later(t);
        Assert.Equal((0, 0), (t.LiveCount, t.UnresolvedCount));  // kept, the next start would give it to the new one
        Assert.Empty(t.Stage(Json));
    }

    [Fact]
    public void AWorldObjectTakesItsRecordHoweverManySessionsNobodyWasThere()
    {
        var t = WithMissed(40);
        var chest = Place(0x8000_0000 | 7, Chest, 10.2, generation: 700);  // 0.2 m off: a mod had moved it a little
        Later(t);
        Assert.Equal("1", t.FindOrMatch(chest)!.ByMod["a-mod"]["cfg"].Json);
    }

    [Fact]
    public void TheCapDropsTheLongestWaitingOfAModAndSaysSoOnce()
    {
        var tap = new Tap();
        var backend = Backend.Current;
        try
        {
            Backend.Current = tap;
            var t = new EntityTable();
            SetField(t, "WaitingCap", 3);
            var doc = Saved((Chest, 10), (Chest, 20), (Chest, 30), (Chest, 40), (Chest, 50));
            for (var i = 0; i < 5; i++) doc["entities"]![i]!["missed"] = i == 1 ? 9 : i == 3 ? 8 : 0;
            t.Absorb("greedy-mod", doc);
            t.Absorb("modest-mod", Saved((Chest, 20), (Chest, 90)));
            var live = Place(7001, Chest, 500);
            t.Attach(live).ByMod["greedy-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "1" } };
            t.StartMatching();

            Assert.Equal(3, t.UnresolvedFor("greedy-mod"));  // the live one is not counted
            Assert.Equal(2, t.UnresolvedFor("modest-mod"));  // its record on the dropped entity stays
            var saved = t.Stage(Json).ToDictionary(p => p.mod, p => JsonNode.Parse(p.data)!["entities"]!.AsArray()
                .Select(e => e!["pos"]![0]!.GetValue<double>()).OrderBy(x => x).ToArray());
            Assert.Equal([10, 30, 50, 500], saved["greedy-mod"]);  // the two that had waited the longest went
            var line = Assert.Single(tap.With("greedy-mod"));
            Assert.Equal(LogLevel.Warn, line.Level);
            Assert.Contains("dropped 2 ", line.Text);
            Assert.Empty(tap.With("modest-mod"));

            // over it again: the longest-waiting goes, no second warning. An object that only left with its area goes last.
            var world = Place(0x8000_0000 | 7, Chest, 700);
            t.Attach(world).ByMod["greedy-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "2" } };
            TestWorld.World.Remove(world.Value);
            Later(t);
            t.Stage(Json).ToList();
            Assert.Equal(3, t.UnresolvedFor("greedy-mod"));
            Assert.Contains(t.Waiting, r => r.X == 700);
            Assert.Single(tap.With("greedy-mod"), l => l.Level == LogLevel.Warn);
        }
        finally
        {
            Backend.Current = backend;
        }
    }

    [Fact]
    public void TheSavedFormIsTheOneEarlierKilnsRead()
    {
        // 0.2.0-dev.33.26 and before read these fields by name and ignore "world" (1.0); "missed" and "world" are left out
        // when they say nothing
        var world = Place(0x8000_0000 | 7, Chest, 10);
        var t = Load("a-mod", Saved((Kiln, 90)));
        t.Attach(world).ByMod["a-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "7" } };
        TestWorld.World.Remove(world.Value);
        EndWindow(t);
        Assert.Equal(
            $"{{\"format\":1,\"scope\":\"entity/a-mod\",\"entities\":[" +
            $"{{\"template\":\"{Chest}\",\"name\":\"PropChest\",\"pos\":[10,0,0],\"yaw\":0,\"world\":{0x8000_0000u | 7},\"keys\":{{\"cfg\":7}}}}," +
            $"{{\"template\":\"{Kiln}\",\"pos\":[90,0,0],\"yaw\":0,\"missed\":1,\"keys\":{{\"cfg\":1}}}}]}}",
            System.Text.Encoding.UTF8.GetString(Assert.Single(t.Stage(Json)).data));
    }

    [Fact]
    public void OfTwoRecordsOnOneSpotTheOneInUseIsWrittenLast()
    {
        // an earlier Kiln reads both into one record and keeps the values it reads last
        var doc = Saved((Chest, 10));
        doc["entities"]![0]!["missed"] = 6;
        var t = Load("a-mod", doc);
        var built = Place(5001, Chest, 10, generation: 700);  // written at once, before Kiln looked at its place
        t.Attach(built).ByMod["a-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "2" } };
        var saved = t.Stage(Json).ToList();
        Assert.Equal([1, 2], JsonNode.Parse(Assert.Single(saved).data)!["entities"]!.AsArray().Select(e => e!["keys"]!["cfg"]!.GetValue<int>()));

        TestWorld.World.Clear();
        t = Load(saved);
        Place(6001, Chest, 10);
        t.Tick();
        Assert.Equal("2", t.FindOrMatch(new EntityId(6001))!.ByMod["a-mod"]["cfg"].Json);  // this one keeps both apart
        Assert.Equal(1, t.UnresolvedCount);
    }

    private sealed class Tap : IKilnBackend
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;

        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (_lines) _lines.Add((level, text));
        }

        public List<(LogLevel Level, string Text)> With(string part)
        {
            lock (_lines) return _lines.Where(l => l.Text.Contains(part, StringComparison.Ordinal)).ToList();
        }
    }
}

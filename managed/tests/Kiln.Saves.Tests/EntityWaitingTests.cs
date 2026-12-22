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

    [Fact]
    public void AnEntityMadeThisSessionNeverTakesARecordThatHasWaitedASession()
    {
        var doc = Saved((Chest, 10));
        doc["entities"]![0]!["missed"] = 1;
        var t = Load("a-mod", doc);
        var built = Place(5001, Chest, 10, generation: 700);  // spawned in this session: it has a SpawnTime
        t.Tick();
        Assert.Null(t.FindOrMatch(built));
        Assert.Empty(t.Attach(built).ByMod);
        Assert.Equal(1, t.UnresolvedCount);

        TestWorld.World.Remove(built.Value);
        var loaded = Place(6001, Chest, 10);  // loaded from the save: none
        Later(t);
        Assert.Equal("1", t.FindOrMatch(loaded)!.ByMod["a-mod"]["cfg"].Json);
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
            Assert.Contains("2 ", line.Text);
            Assert.Empty(tap.With("modest-mod"));
        }
        finally
        {
            Backend.Current = backend;
        }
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

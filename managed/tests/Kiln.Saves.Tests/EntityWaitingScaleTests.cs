// SPDX-License-Identifier: MIT
// Records that wait for ever: what looking for them costs, what they weigh at the cap, and random sessions of a world in
// which no entity is ever given another one's data.
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("entity identity")]
public sealed class EntityWaitingScaleTests(ITestOutputHelper output)
{
    private const uint World = 0x8000_0000;
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Dictionary<string, JsonSerializerOptions> Json = new();

    private static void Set(EntityTable t, string field, object value) => typeof(EntityTable).GetField(field, Fields)?.SetValue(t, value);

    private static void Later(EntityTable t)
    {
        foreach (var field in new[] { "_nextCheck", "_nextMatch", "_nextTurn" }) Set(t, field, DateTime.MinValue);
        t.Tick();
    }

    private static Guid[] Templates(int count)
    {
        TestWorld.Reset();
        var all = Enumerable.Range(1, count).Select(i => new Guid(i, 1, 0, 0, 0, 0, 0, 0, 0, 0, 9)).ToArray();
        foreach (var g in all) TestWorld.Templates[g] = new(3, 9, "Prop");
        return all;
    }

    private static JsonObject Saved(Guid[] templates, int records) => JsonNode.Parse("{\"entities\":[" + string.Join(",",
        Enumerable.Range(0, records).Select(i =>
            $"{{\"template\":\"{templates[i % templates.Length]}\",\"name\":\"Prop_Container_Chest_01\",\"pos\":[{1000 + i * 3},100,2000]," +
            "\"keys\":{\"owner\":\"76561198000000001\"}}")) + "]}")!.AsObject();

    [Theory]
    [InlineData(0, 40, 0)]
    [InlineData(100, 40, 0)]
    [InlineData(5000, 40, 0)]
    [InlineData(5000, 1, 0)]
    [InlineData(100, 40, 1000)]
    [InlineData(5000, 40, 1000)]
    [InlineData(5000, 1, 1000)]
    public void LookingForWaitingRecordsCostsAFewWorldSearchesASecond(int records, int templates, int loaded)
    {
        var all = Templates(templates);
        TestWorld.World[1] = new SpawnLink.Ent(new EntityId(1), null, null, default, 0);  // a world with nothing of theirs
        // entities of the same kinds that are loaded, 500 m and more from every waiting record, over the first 300 m of
        // the records' east-west range (so some share a record's strip of X)
        for (var i = 0; i < loaded; i++)
        {
            var id = (uint)(10 + i);
            TestWorld.World[id] = new SpawnLink.Ent(new EntityId(id), all[i % all.Length], null,
                new WorldPosition(1000 + i % 100 * 3 + 0.2, 100, 2500 + i), 0);
        }
        var t = new EntityTable();
        t.Absorb("a-mod", Saved(all, records));
        t.StartMatching();
        Later(t);  // warm up
        TestWorld.FindCalls = 0;
        var clock = Stopwatch.StartNew();
        Later(t);  // one pass of the first ten minutes (every 5 s)
        var (passMs, passSearches) = (clock.Elapsed.TotalMilliseconds, TestWorld.FindCalls);

        Set(t, "_matchUntil", DateTime.UtcNow.AddSeconds(-1));
        Later(t);
        var most = 0;
        var searches = 0;
        clock.Restart();
        for (var second = 0; second < 60; second++)
        {
            TestWorld.FindCalls = 0;
            Later(t);
            most = Math.Max(most, TestWorld.FindCalls);
            searches += TestWorld.FindCalls;
        }
        output.WriteLine($"cost records={records} templates={templates} loaded={loaded}: in the window {passSearches} world searches and {passMs:F2} ms a pass " +
                         $"(every 5 s); after it {searches / 60.0:F1} searches (most {most}) and {clock.Elapsed.TotalMilliseconds / 60:F3} ms a second");
        Assert.True(most <= 4, $"{most} world searches in one second");
        Assert.Equal(records, t.UnresolvedCount);
    }

    [Fact]
    public void ASaveAtTheCapIsMeasured()
    {
        var all = Templates(40);
        var t = new EntityTable();
        var doc = Saved(all, 10_000);
        var clock = Stopwatch.StartNew();
        t.Absorb("a-mod", doc);
        var load = clock.Elapsed.TotalMilliseconds;
        t.StartMatching();
        clock.Restart();
        var bytes = t.Stage(Json).Sum(b => (long)b.data.Length);
        output.WriteLine($"cap records=10000: {bytes} bytes, written in {clock.Elapsed.TotalMilliseconds:F1} ms, read in {load:F1} ms");
        Assert.Equal(10_000, t.UnresolvedCount);
    }

    // ---- random sessions ----

    /// <summary>One thing that stands in the world, with the tag a mod wrote on it (null: none).</summary>
    private sealed class Thing
    {
        public required bool OfTheWorld;
        public required double X;
        public required int Cell;  // world things load and unload a cell at a time
        public uint Id;            // 0: not loaded
        public string? Tag;
    }

    [Fact]
    public void RandomSessionsNeverGiveDataToAnotherEntityAndLoseNone()
    {
        for (var seed = 0; seed < 300; seed++) Run(seed);
    }

    private static void Run(int seed)
    {
        var random = new Random(seed);
        var chest = Templates(1)[0];
        var things = new List<Thing>();
        for (var i = 0; i < 8; i++)
        {
            // pairs 0.3 m apart, the two of a pair in one cell
            things.Add(new Thing { OfTheWorld = true, X = i * 10, Cell = i % 4 });
            if (i % 2 == 0) things.Add(new Thing { OfTheWorld = true, X = i * 10 + 0.3, Cell = i % 4 });
        }
        var placedSpots = new List<double>();
        for (var i = 0; i < 5; i++) things.Add(new Thing { OfTheWorld = false, X = 500 + i * 10, Cell = -1 });
        uint counter = 1000, generation = 0, tags = 0;
        var table = new EntityTable();
        Set(table, "PlayerNear", (Func<WorldPosition, bool>)(_ => false));
        var history = new List<string>();

        void Load(Thing thing, bool built = false)
        {
            thing.Id = thing.OfTheWorld ? World | (generation << 18) | (uint)(100 + things.IndexOf(thing)) : ++counter;
            var e = new EntityId(thing.Id);
            TestWorld.World[thing.Id] = new SpawnLink.Ent(e, chest, null, new WorldPosition(thing.X, 0, 0), 0, built ? 5_000 + thing.Id : null);
        }

        void Unload(Thing thing)
        {
            TestWorld.World.Remove(thing.Id);
            thing.Id = 0;
        }

        // what a failure prints: the end of the history, what stands where, and what the table holds
        string Dump()
        {
            string Of(EntityTable.Rec r) =>
                $"{r.X}: tag {r.ByMod.GetValueOrDefault("a-mod")?["cfg"].Json ?? "none"}, missed {r.Missed}" +
                (typeof(EntityTable.Rec).GetField("WorldObject", Fields)?.GetValue(r) is true ? ", of the world" : "");
            var waiting = (List<EntityTable.Rec>)typeof(EntityTable).GetField("_unresolved", Fields)!.GetValue(table)!;
            return "history (last 30):\n" + string.Join("\n", history.TakeLast(30)) +
                   "\nloaded:\n" + string.Join("\n", things.Where(x => x.Id != 0).Select(x => $"{x.X} id {x.Id:x8} tag {x.Tag ?? "none"}")) +
                   "\nlive:\n" + string.Join("\n", table.LiveRecs.Select(Of)) + "\nwaiting:\n" + string.Join("\n", waiting.Select(Of));
        }

        void Check()
        {
            foreach (var thing in things.Where(x => x.Id != 0))
            {
                if (table.Find(new EntityId(thing.Id)) is not { } r || !r.ByMod.TryGetValue("a-mod", out var keys)) continue;
                Assert.True(keys["cfg"].Json == thing.Tag,
                    $"seed {seed}: the thing at {thing.X} (tag {thing.Tag ?? "none"}) has {keys["cfg"].Json}\n{Dump()}");
            }
        }

        for (var session = 0; session < 6; session++)
        {
            history.Add($"session {session}");
            var saved = table.Stage(Json).ToList();  // the game saves with the world still standing
            TestWorld.World.Clear();
            counter = 1000;
            foreach (var thing in things) thing.Id = 0;
            var next = new EntityTable();
            Set(next, "PlayerNear", (Func<WorldPosition, bool>)(_ => false));
            foreach (var (mod, data) in saved) next.Absorb(mod, JsonNode.Parse(data)!.AsObject());
            table = next;
            foreach (var thing in things.Where(x => !x.OfTheWorld)) Load(thing);  // placed things load with the world
            table.StartMatching();
            Later(table);
            Check();
            for (var step = 0; step < 40; step++)
            {
                var pick = things[random.Next(things.Count)];
                switch (random.Next(8))
                {
                    case 0:  // a player comes: a cell's things load
                        var cell = random.Next(4);
                        generation++;
                        foreach (var thing in things.Where(x => x.Cell == cell && x.Id == 0)) Load(thing);
                        history.Add($"load cell {cell}");
                        Later(table);  // the turn that follows: a mod only writes on what Kiln had a second to match
                        break;
                    case 1:  // everybody leaves it
                        var left = random.Next(4);
                        foreach (var thing in things.Where(x => x.Cell == left && x.Id != 0)) Unload(thing);
                        history.Add($"unload cell {left}");
                        Later(table);
                        break;
                    case 2 when pick.Id != 0:  // a mod writes on it
                        pick.Tag = (++tags).ToString();
                        table.Attach(new EntityId(pick.Id)).ByMod["a-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = pick.Tag } };
                        history.Add($"write {pick.Tag} at {pick.X}");
                        break;
                    case 3 when pick.Id != 0:  // a player breaks it, standing beside it
                        TestWorld.World.Remove(pick.Id);
                        Set(table, "PlayerNear", (Func<WorldPosition, bool>)(p => Math.Abs(p.X - pick.X) < 75));
                        Later(table);
                        Set(table, "PlayerNear", (Func<WorldPosition, bool>)(_ => false));
                        things.Remove(pick);
                        // Nothing is built within 0.5 m of a thing of the world that still stands: the save does not say which
                        // record was a world object's, so after a restart Kiln takes such a piece for it (positional identity).
                        if (!things.Any(x => x.OfTheWorld && Math.Abs(x.X - pick.X) <= 0.5)) placedSpots.Add(pick.X);
                        history.Add($"break at {pick.X}");
                        break;
                    case 4 when placedSpots.Count > 0:  // and another is built on a spot where one was broken
                        var spot = placedSpots[^1];
                        placedSpots.RemoveAt(placedSpots.Count - 1);
                        var made = new Thing { OfTheWorld = false, X = spot, Cell = -1 };
                        things.Add(made);
                        Load(made, built: true);
                        history.Add($"build at {spot}");
                        Later(table);
                        break;
                    case 5:
                        Set(table, "_matchUntil", DateTime.UtcNow.AddSeconds(-1));
                        history.Add("ten minutes pass");
                        Later(table);
                        break;
                    default:
                        Later(table);
                        break;
                }
                Check();
            }
        }

        // everything loaded at once: every tag is where it was written
        generation++;
        foreach (var thing in things.Where(x => x.Id == 0)) Load(thing);
        Set(table, "_matchUntil", DateTime.UtcNow.AddMinutes(10));
        Later(table);
        Check();
        foreach (var thing in things.Where(x => x.Tag is not null))
            Assert.True(table.Find(new EntityId(thing.Id))?.ByMod.GetValueOrDefault("a-mod")?["cfg"].Json == thing.Tag,
                $"seed {seed}: tag {thing.Tag} of the thing at {thing.X} is gone\n{Dump()}");
    }
}

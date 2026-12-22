// SPDX-License-Identifier: MIT
// What kiln.world saw of a world object's retirement (kiln.internal.world.lifetime, docs/re/entity-lifetime.md): destroyed,
// and its record goes at once; unloaded, and it waits however long a player stays; unknown, or never heard of, and the
// two-minute rule of 0.2.0-dev.33.26 decides (EntityUnloadTests). And the saved record that says which world object it was
// on ("world"), a hint after a restart: that object, or one exactly on its place, takes it; nothing else of its kind does
// before its area has been loaded without it.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("entity identity")]
public sealed class EntityRetirementTests
{
    private const uint World = 0x8000_0000;  // the id bit of a world object
    private static readonly Guid Chest = Guid.Parse("00000002-0000-0000-0000-000000000002");
    private static readonly Guid Wolf = Guid.Parse("00000004-0000-0000-0000-000000000004");

    public EntityRetirementTests()
    {
        TestWorld.Reset();
        TestWorld.Templates[Chest] = new(3, 9, "PropChest");
        TestWorld.Templates[Wolf] = new(1, 9, "Wolf");
    }

    /// <summary>What kiln.world's buffer would hand over, in order.</summary>
    internal sealed class Feed
    {
        private readonly Queue<Retirement> _queue = new();
        public uint Missed;
        /// <summary>Ids the ledger has a live incarnation for again after their retirement.</summary>
        public readonly HashSet<uint> Born = [];

        public void Say(uint entity, RetirementCause cause) => _queue.Enqueue(new Retirement { Entity = entity, Cause = cause });

        public bool Read(Span<Retirement> into, out int count, out uint missed)
        {
            (count, missed, Missed) = (0, Missed, 0);
            while (count < into.Length && _queue.TryDequeue(out var r)) into[count++] = r;
            return true;
        }
    }

    private static (EntityTable, Feed) Table()
    {
        var feed = new Feed();
        var t = new EntityTable { ReadRetired = feed.Read };
        Set(t, "Reborn", (Func<uint, bool?>)(id => feed.Born.Contains(id)));
        return (t, feed);
    }

    /// <summary>A step counter and a clock the test moves (the table asks kiln.world once a step, and forgets a destroyed
    /// object's record by the clock).</summary>
    private sealed class Time
    {
        public ulong Step = 1;
        public DateTime Now = DateTime.UtcNow;

        public Time(EntityTable t)
        {
            Set(t, "Step", (Func<ulong>)(() => Step));
            Set(t, "Clock", (Func<DateTime>)(() => Now));
        }
    }

    private static EntityId Place(uint id, Guid template, double x = 42, long? generation = null)
    {
        var e = new EntityId(id);
        TestWorld.World[id] = new SpawnLink.Ent(e, template, null, new WorldPosition(x, 0, 0), 0, generation);
        return e;
    }

    private static void Give(EntityTable t, EntityId e, string value) =>
        t.Attach(e).ByMod["a-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = value } };

    private static string? Value(EntityTable t, EntityId e) =>
        t.FindOrMatch(e) is { } r && r.ByMod.TryGetValue("a-mod", out var keys) && keys.TryGetValue("cfg", out var v) ? v.Json : null;

    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static void Set(EntityTable t, string field, object value) => typeof(EntityTable).GetField(field, Fields)?.SetValue(t, value);

    private static IEnumerable<EntityTable> All(EntityTable t) =>
        ((Dictionary<string, EntityTable>)typeof(EntityTable).GetField("_strict", Fields)!.GetValue(t)!).Values.Prepend(t);

    private static void Later(EntityTable t)
    {
        foreach (var table in All(t))
            foreach (var field in new[] { "_nextCheck", "_nextMatch", "_nextTurn" }) Set(table, field, DateTime.MinValue);
        t.Tick();
    }

    private static LoadedAreas.Viewer Player(double x = 42, int slot = 0) => new(slot, new WorldPosition(x, 0, 0));

    private static void Pass(EntityTable t, int seconds, params LoadedAreas.Viewer[] players)
    {
        t.Viewers = () => players;
        for (var i = 0; i < seconds; i++) Later(t);
    }

    private static uint Reloaded(uint id, uint loads = 1) => (id & ~(3u << 18)) | (((id >> 18) + loads) & 3) << 18;

    private static (int Live, int Waiting) Counts(EntityTable t) => (t.LiveCount, t.UnresolvedCount);

    private static List<JsonObject> Saved(EntityTable t, string mod = "a-mod") =>
        t.Stage(new Dictionary<string, JsonSerializerOptions>()).Where(b => b.mod == mod)
            .SelectMany(b => JsonNode.Parse(b.data)!["entities"]!.AsArray().Select(n => n!.AsObject())).ToList();

    private static (EntityTable, Feed) Load(params (string mod, byte[] data)[] saved)
    {
        var (t, feed) = Table();
        foreach (var (mod, data) in saved) t.Absorb(mod, JsonNode.Parse(data)!.AsObject());
        t.StartMatching();
        return (t, feed);
    }

    private static (EntityTable, Feed) Restart(EntityTable from) =>
        Load(from.Stage(new Dictionary<string, JsonSerializerOptions>()).ToArray());

    private static (string, byte[]) Bundle(string mod, params (Guid template, double x, uint? world, string value)[] records)
    {
        var list = new JsonArray();
        foreach (var (template, x, world, value) in records)
        {
            var o = new JsonObject { ["template"] = template.ToString(), ["pos"] = new JsonArray(x, 0, 0), ["keys"] = new JsonObject { ["cfg"] = int.Parse(value) } };
            if (world is { } w) o["world"] = w;
            list.Add(o);
        }
        return (mod, System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["entities"] = list }.ToJsonString()));
    }

    private const int TwoMinutes = 121;  // seconds after which an object missing from a loaded area counts as destroyed

    // ---- destroyed ----

    [Fact]
    public void AWorldObjectTheGameDestroysIsDroppedAtOnce()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        Pass(t, 2, Player());
        feed.Say(chest.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1, Player());
        Assert.Equal((0, 0), Counts(t));
        Assert.Empty(Saved(t));
    }

    [Fact]
    public void OneDestroyedAfterItLeftOrUnderALaterIdIsDroppedAtOnce()
    {
        var chest = Place(World | 100, Chest);
        var other = Place(World | 101, Chest, 90);
        var (t, feed) = Table();
        Give(t, chest, "7");
        Give(t, other, "8");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        TestWorld.World.Remove(other.Value);
        Pass(t, 1);
        Assert.Equal((0, 2), Counts(t));
        feed.Say(chest.Value, RetirementCause.Destroyed);
        feed.Say(Reloaded(other.Value, 2), RetirementCause.Destroyed);  // it was back and gone before anyone looked
        Pass(t, 1);
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void WhatIsDestroyedIsHeardBeforeAnythingIsReadOrSaved()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        var time = new Time(t);
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(chest.Value);
        Assert.Empty(Saved(t));  // the save before the next tick

        var second = Place(World | 102, Chest);
        Give(t, second, "9");
        feed.Say(second.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(second.Value);
        time.Step++;
        var wolf = Place(second.Value, Wolf);  // the same id, another kind, before the next tick
        feed.Born.Add(wolf.Value);
        Assert.Null(Value(t, wolf));
        Give(t, wolf, "3");
        Assert.Equal((1, 0), Counts(t));
        Assert.Equal("3", Value(t, wolf));
    }

    [Fact]
    public void ADestroyedObjectStillAnsweringIsReadButNotSaved()
    {
        // heard while the engine had not erased it yet: the ledger has let its incarnation go, so what answers is not a new
        // object, and the read by its id is still the destroyed one's
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Destroyed);
        Pass(t, 1);
        Assert.Equal("7", Value(t, chest));
        Assert.Empty(Saved(t));
    }

    // ---- read for a moment by its old id (0.2.0-dev.33.26 kept the record until its next check) ----

    [Fact]
    public void WhatWasDestroyedIsReadByItsOldIdUntilASecondHasPassed()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        var time = new Time(t);
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Destroyed);  // the game's own destroy: no event of Kiln's
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        Assert.Equal("7", Value(t, chest));
        Assert.Equal("7", t.Find(chest)?.ByMod["a-mod"]["cfg"].Json);
        Assert.Equal(chest.Value, Assert.Single(t.LiveRecs).Entity);
        Assert.Equal((0, 0), Counts(t));  // neither live nor waiting
        time.Now += TimeSpan.FromSeconds(0.9);
        Pass(t, 3);
        Assert.Equal("7", Value(t, chest));
        time.Now += TimeSpan.FromSeconds(0.2);
        Pass(t, 1);
        Assert.Null(Value(t, chest));
        Assert.Null(t.Find(chest));
        Assert.Empty(t.LiveRecs);
    }

    [Fact]
    public void ASaveMadeWhileItIsStillReadDoesNotHoldItNorWhatWasWrittenSince()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(chest.Value);
        Assert.Empty(Saved(t));
        t.Attach(chest).ByMod["a-mod"]["cfg"].Json = "8";  // a write by the old id, as before: read back, never saved
        Assert.Equal("8", Value(t, chest));
        Assert.Empty(Saved(t));
        var built = Place(2000, Chest);  // on its place
        Assert.Null(Value(t, built));
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void KilnsOwnDestroyedHandlerTakesIt()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(chest.Value);
        Assert.Equal("7", Value(t, chest));
        t.Destroyed(chest);
        Assert.Null(Value(t, chest));
        Assert.Empty(t.LiveRecs);
    }

    [Theory]
    [InlineData(true)]   // the destroy already heard when the id comes back
    [InlineData(false)]  // not yet
    public void ANewObjectUnderTheExactIdSeesNothingOfTheDestroyedOne(bool heard)
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        var time = new Time(t);
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(chest.Value);
        if (heard) Pass(t, 1);
        time.Step++;
        Place(chest.Value, Chest);  // the same id, the same kind, the same place
        feed.Born.Add(chest.Value);
        Assert.Null(Value(t, chest));
        Assert.Null(t.Find(chest));
        Assert.Empty(t.LiveRecs);
        Give(t, chest, "3");
        Assert.Equal("3", Value(t, chest));
        Assert.Equal("3", Assert.Single(Saved(t))["keys"]!["cfg"]!.ToJsonString());
    }

    [Fact]
    public void AStrictScopeReadsNothingOfADestroyedObject()
    {
        // As 0.2.0-dev.33.26: only an ordinary scope still reads it by its old id for a moment.
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        var time = new Time(t);
        var strict = t.Strict("strict-mod");
        strict.Attach(chest).ByMod["strict-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "1" } };
        Give(t, chest, "3");
        feed.Say(chest.Value, RetirementCause.Destroyed);
        TestWorld.World.Remove(chest.Value);
        time.Step++;
        Assert.Null(strict.FindOrMatch(chest));
        Assert.Null(strict.Find(chest));
        Assert.Null(strict.FindForRemoval(chest));
        Assert.Empty(strict.LiveRecs);
        Assert.Throws<ArgumentException>(() => strict.Attach(chest));
        Assert.Empty(Saved(t, "strict-mod"));
        Assert.Equal("3", Value(t, chest));
        time.Step++;
        Place(chest.Value, Chest);
        feed.Born.Add(chest.Value);
        Assert.Null(strict.FindOrMatch(chest));
        Assert.Null(strict.Find(chest));
    }

    [Fact]
    public void AStrictScopeReadsNothingWhenTheDestroyedObjectStillAnswers()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        var time = new Time(t);
        var strict = t.Strict("strict-mod");
        strict.Attach(chest).ByMod["strict-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "1" } };
        feed.Say(chest.Value, RetirementCause.Destroyed);
        time.Step++;
        Assert.Null(strict.FindOrMatch(chest));
        Assert.Null(strict.FindForRemoval(chest));
        Assert.Empty(Saved(t, "strict-mod"));
    }

    [Fact]
    public void ReadsAskKilnWorldOnceAStepHoweverMany()
    {
        var chests = Enumerable.Range(0, 20).Select(i => Place(World | (uint)(100 + i), Chest, i)).ToArray();
        var gone = Place(World | 500, Chest, 90);
        var wolf = Place(2000, Wolf);
        var (t, feed) = Table();
        var time = new Time(t);
        var asked = 0;
        t.ReadRetired = (Span<Retirement> into, out int count, out uint missed) =>
        {
            asked++;
            return feed.Read(into, out count, out missed);
        };
        foreach (var c in chests.Take(10)) Give(t, c, "1");
        Give(t, gone, "1");
        Give(t, wolf, "1");
        feed.Say(gone.Value, RetirementCause.Unloaded);  // one record waits, so there is something to move
        TestWorld.World.Remove(gone.Value);
        Pass(t, 1);
        time.Step++;
        asked = 0;
        foreach (var c in chests)  // half carry data, half do not
        {
            Value(t, c);
            t.Find(c);
        }
        Assert.Equal(1, asked);
        time.Step++;
        foreach (var c in chests) Value(t, c);
        Assert.Equal(2, asked);
        time.Step++;
        Value(t, wolf);  // not a world object: kiln.world has nothing about it
        t.Find(wolf);
        Assert.Equal(2, asked);
    }

    // ---- unloaded ----

    [Fact]
    public void AnUnloadedObjectWaitsHoweverLongAPlayerStays()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        Pass(t, 2, Player());
        feed.Say(chest.Value, RetirementCause.Unloaded);
        TestWorld.World.Remove(chest.Value);
        Pass(t, TwoMinutes * 3, Player());
        Assert.Equal((0, 1), Counts(t));
        var again = Place(Reloaded(chest.Value), Chest);
        Pass(t, 1, Player());
        Assert.Equal("7", Value(t, again));
    }

    [Fact]
    public void AnUnloadHeardAfterTheCheckSawItGoneStillHolds()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1, Player());
        feed.Say(chest.Value, RetirementCause.Unloaded);
        Pass(t, TwoMinutes * 2, Player());
        Assert.Equal((0, 1), Counts(t));
    }

    [Fact]
    public void AnUnloadHeardWhileItStillAnswersStillHolds()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Unloaded);
        Pass(t, 1);  // heard while the engine had not erased it yet
        TestWorld.World.Remove(chest.Value);
        Pass(t, TwoMinutes * 3, Player());
        Assert.Equal((0, 1), Counts(t));
    }

    [Fact]
    public void ADestroyKeepsAWaitingRecordWhileAnotherKindAnswersUnderItsId()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        var other = Place(chest.Value, Wolf);
        feed.Say(other.Value, RetirementCause.Destroyed);  // that one, not the chest
        Pass(t, 1);
        Assert.Equal((0, 1), Counts(t));
    }

    [Fact]
    public void AnObjectAModMovedOutOfItsCellBeforeAttachingWaitsWhileUnloaded()
    {
        // its record knows only the place the mod moved it to; the cell that unloads it is another one, and someone stays
        // at the place the record has
        var chest = Place(World | 100, Chest, 3000);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Unloaded);
        TestWorld.World.Remove(chest.Value);
        Pass(t, TwoMinutes * 2, Player(3000));
        Assert.Equal((0, 1), Counts(t));
        var again = Place(Reloaded(chest.Value), Chest, 42);
        Pass(t, 1, Player(3000));
        Assert.Equal("7", Value(t, again));
    }

    [Theory]
    [InlineData((int)RetirementCause.Unknown)]  // back in the game and gone again in a way nobody can place
    [InlineData(-1)]                            // back and gone again unheard
    public void AfterItWasBackOnlyWhatIsHeardNextCounts(int next)
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Unloaded);
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        var again = Reloaded(chest.Value);
        if (next < 0)
        {
            Place(again, Chest);
            Pass(t, 1);  // found again: the unload no longer says anything
            TestWorld.World.Remove(again);
        }
        else feed.Say(again, (RetirementCause)next);
        Pass(t, TwoMinutes, Player());
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void WhatWasMissedIsNeverTakenForADestroy()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        Pass(t, 2, Player());
        TestWorld.World.Remove(chest.Value);
        feed.Missed = 500;
        Pass(t, TwoMinutes - 1, Player());
        Assert.Equal((0, 1), Counts(t));  // the two-minute rule, no more
        Pass(t, 1, Player());
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void AGapDoesNotUndoWhatWasHeard()
    {
        var chest = Place(World | 100, Chest);
        var (t, feed) = Table();
        Give(t, chest, "7");
        feed.Say(chest.Value, RetirementCause.Unloaded);
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        feed.Missed = 9000;
        Pass(t, TwoMinutes * 2, Player());
        Assert.Equal((0, 1), Counts(t));
    }

    [Fact]
    public void TearingTheWorldDownDropsNothing()
    {
        var (t, feed) = Table();
        var chests = Enumerable.Range(0, 50).Select(i => Place(World | (uint)i, Chest, i)).ToArray();
        for (var i = 0; i < 50; i++) Give(t, chests[i], i.ToString());
        foreach (var c in chests) feed.Say(c.Value, RetirementCause.Unknown);
        TestWorld.World.Clear();
        Pass(t, 1);
        Assert.Equal(50, Saved(t).Count);
    }

    [Fact]
    public void AStrictScopeHearsTheSame()
    {
        var chest = Place(World | 100, Chest);
        var other = Place(World | 101, Chest, 90);
        var (t, feed) = Table();
        t.Strict("strict-mod").Attach(chest).ByMod["strict-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "1" } };
        t.Strict("strict-mod").Attach(other).ByMod["strict-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "2" } };
        feed.Say(chest.Value, RetirementCause.Destroyed);
        feed.Say(other.Value, RetirementCause.Unloaded);
        TestWorld.World.Clear();
        Pass(t, TwoMinutes * 2, Player(), Player(90, 1));
        Assert.Equal((0, 1), Counts(t));
        Assert.Single(Saved(t, "strict-mod"));
    }

    // ---- the saved record says which world object it was on ----

    [Fact]
    public void TheSavedRecordSaysWhichWorldObjectItWas()
    {
        var chest = Place(World | (3 << 18) | 100, Chest);
        var placed = Place(2001, Chest, 90);
        var (t, _) = Table();
        Give(t, chest, "7");
        Give(t, placed, "8");
        var saved = Saved(t);
        Assert.Equal(World | 100, saved.Single(o => o["keys"]!["cfg"]!.GetValue<int>() == 7)["world"]!.GetValue<uint>());
        Assert.False(saved.Single(o => o["keys"]!["cfg"]!.GetValue<int>() == 8).ContainsKey("world"));

        // also while it is away, and through a restart that never sees it
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        var (next, _) = Restart(t);
        var (third, _) = Restart(next);
        Assert.Equal(World | 100, Saved(third).Single(o => o.ContainsKey("world"))["world"]!.GetValue<uint>());
    }

    [Theory]
    [InlineData("\"x\"")]
    [InlineData("-5")]
    [InlineData("2001")]          // not a world object's id
    [InlineData("2147745893")]    // with a generation bit
    [InlineData("99999999999")]
    [InlineData("{}")]
    public void AWorldFieldThatSaysNothingIsIgnored(string world)
    {
        var json = $$$"""{"entities":[{"template":"{{{Chest}}}","pos":[42,0,0],"world":{{{world}}},"keys":{"cfg":7}}]}""";
        EntityTable.ValidateRecords(JsonNode.Parse(json)!.AsObject());
        var (t, _) = Load(("a-mod", System.Text.Encoding.UTF8.GetBytes(json)));
        var built = Place(2002, Chest);
        Assert.Equal("7", Value(t, built));  // as a record without the field
    }

    [Fact]
    public void ALookAlikeDoesNotTakeAWorldObjectsRecordWhileItsAreaIsNotLoaded()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7")));
        var built = Place(2001, Chest, 42.3);  // something of its kind that the game has loaded; the object is not yet
        Pass(t, 5);
        Assert.Null(Value(t, built));
        var neighbour = Place(World | 101, Chest, 41.7);  // nor another world object
        Pass(t, 5);
        Assert.Null(Value(t, neighbour));
        var own = Place(World | (2 << 18) | 100, Chest, 42);
        Pass(t, 1);
        Assert.Equal("7", Value(t, own));
        Assert.Null(Value(t, built));
    }

    [Fact]
    public void WithoutTheFieldTheNearestOfItsKindTakesItAsBefore()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, null, "7")));
        var built = Place(2001, Chest, 42.3);
        Assert.Equal("7", Value(t, built));
    }

    [Fact]
    public void ANameAloneIsNotEnough()
    {
        // after a game update the number may name another object: the template and the place have to agree
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7")));
        var far = Place(World | 100, Chest, 90);
        var wolf = Place(World | 100 | (1 << 18), Wolf, 42);
        Assert.Null(Value(t, far));
        Assert.Null(Value(t, wolf));
        Assert.Equal((0, 1), Counts(t));
    }

    [Fact]
    public void AnObjectAnUpdateRenumberedIsFoundByItsExactPlace()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7"), (Chest, 42.3, World | 101, "8")));
        // the numbers are swapped and one of them gone: exact places decide, whatever the numbers say
        var low = Place(World | 101, Chest, 42);
        var high = Place(World | 555, Chest, 42.3);
        Pass(t, 1);
        Assert.Equal("7", Value(t, low));
        Assert.Equal("8", Value(t, high));
    }

    [Fact]
    public void OnceItsAreaHasBeenLoadedWithoutItTheOldRulesApply()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7")));
        var built = Place(2001, Chest, 42.3);
        Pass(t, TwoMinutes - 1, Player());
        Assert.Null(Value(t, built));
        Pass(t, 2, Player());
        Assert.Equal("7", Value(t, built));
        Assert.False(Saved(t).Single().ContainsKey("world"));  // the record is that thing's now
    }

    [Fact]
    public void ACreatureLookAlikeWithin16MetresDoesNotTakeIt()
    {
        var (t, _) = Load(Bundle("a-mod", (Wolf, 42, World | 100, "7")));
        var stray = Place(3000, Wolf, 50);
        Pass(t, 5);
        Assert.Null(Value(t, stray));
        var own = Place(World | 100, Wolf, 55);
        Pass(t, 1);
        Assert.Equal("7", Value(t, own));
    }

    [Fact]
    public void AnExplicitAttachToALookAlikeStartsItsOwnRecord()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7")));
        var built = Place(2001, Chest, 42, generation: 5);  // made in this session
        Give(t, built, "9");
        Assert.Equal((1, 1), Counts(t));
        var own = Place(World | 100, Chest, 42);
        Assert.Equal("7", Value(t, own));
        Assert.Equal("9", Value(t, built));
    }

    // The game saves a world object that stands inside a player's base with its ordinary entities, and its cell leaves the
    // place empty at the next load: the object is back under a plain id, exactly on its place, without a SpawnTime.

    [Fact]
    public void AnObjectInsideABaseComesBackUnderAPlainId()
    {
        var chest = Place(World | 100, Chest);
        var (before, _) = Table();
        Give(before, chest, "7");
        var (t, _) = Restart(before);
        TestWorld.World.Clear();
        var again = Place(1025, Chest);
        Assert.Equal("7", Value(t, again));  // the first read, before any player is near
        Assert.Equal((1, 0), Counts(t));
        Assert.False(Saved(t).Single().ContainsKey("world"));
    }

    [Fact]
    public void AnObjectInsideABaseIsMatchedByThePassAndByAWrite()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7"), (Chest, 90, World | 101, "8")));
        var one = Place(1025, Chest);
        Place(1026, Chest, 42.2);  // something else of its kind beside it
        var two = Place(1027, Chest, 90);
        Assert.Equal("8", t.Attach(two).ByMod["a-mod"]["cfg"].Json);
        Pass(t, 1);
        Assert.Equal((2, 0), Counts(t));
        Assert.Equal("7", Value(t, one));
        Assert.Null(Value(t, new EntityId(1026)));
    }

    [Fact]
    public void AStrictScopeFindsAnObjectInsideABaseAtOnce()
    {
        var json = $$$"""{"strict":true,"entities":[{"template":"{{{Chest}}}","pos":[42,0,0],"world":{{{World | 100}}},"keys":{"cfg":7}}]}""";
        var (t, _) = Load(("strict-mod", System.Text.Encoding.UTF8.GetBytes(json)));
        var again = Place(1025, Chest);
        Assert.NotNull(t.Strict("strict-mod").FindOrMatch(again));
    }

    [Fact]
    public void TwoModsOneWithTheFieldAndOneWithoutShareARecord()
    {
        var (t, _) = Load(Bundle("a-mod", (Chest, 42, World | 100, "7")), Bundle("b-mod", (Chest, 42, null, "8")));
        Assert.Equal(1, t.UnresolvedCount);
        var built = Place(2001, Chest, 42.3);
        Assert.Null(Value(t, built));
    }

    [Fact]
    public void AStrictRecordIsNotMadeAmbiguousByLookAlikesBeforeItsObjectLoads()
    {
        var json = $$$"""{"strict":true,"entities":[{"template":"{{{Chest}}}","pos":[42,0,0],"world":{{{World | 100}}},"keys":{"cfg":7}}]}""";
        var (t, _) = Load(("strict-mod", System.Text.Encoding.UTF8.GetBytes(json)));
        Place(2001, Chest, 42.2);
        Place(2002, Chest, 41.8);
        Pass(t, 6);
        var own = Place(World | 100, Chest, 42);
        TestWorld.World.Remove(2001);
        TestWorld.World.Remove(2002);
        Pass(t, 6);
        Assert.NotNull(t.Strict("strict-mod").FindOrMatch(own));
    }

    // ---- random worlds ----

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void RandomWorldsNeverLoseOrMixUpData(int seed)
    {
        // World chests 0.3 m apart, some inside a base (after a restart they are there from the start, under plain ids), built
        // look-alikes among them (never given data), players who come and go, the game unloading (heard, or missed) and
        // destroying (heard), world teardowns and restarts. No read ever gives another
        // entity's value; what was destroyed is gone at once; everything else has its own value back at the end.
        var rng = new Random(seed);
        const int Count = 12;
        var own = Enumerable.Range(0, Count).Select(i => World | (uint)(100 + i)).ToArray();
        var at = Enumerable.Range(0, Count).Select(i => 42 + i * 0.3).ToArray();
        var lookAlikes = Enumerable.Range(0, Count).Where(_ => rng.NextDouble() < 0.4).Select(i => ((uint)(2000 + i), at[i] + (rng.NextDouble() < 0.5 ? 0.05 : 0.15))).ToArray();
        var based = Enumerable.Range(0, Count).Where(_ => rng.NextDouble() < 0.3).ToHashSet();
        var restarted = false;
        bool Plain(int i) => restarted && based.Contains(i);
        var alive = Enumerable.Range(0, Count).ToHashSet();
        var loads = 0u;
        var loaded = false;
        var near = false;

        var (t, feed) = Table();
        void Stand() => t.Viewers = () => near ? [Player()] : [];
        void Look()
        {
            foreach (var (id, x) in lookAlikes) Place(id, Chest, x);
            foreach (var i in alive.Where(Plain)) Place((uint)(3000 + i), Chest, at[i]);
        }
        EntityId Now(int i) => new(Plain(i) ? (uint)(3000 + i) : Reloaded(own[i], loads));
        void Come()
        {
            near = true;
            Stand();
            if (loaded) return;
            loaded = true;
            loads++;
            foreach (var i in alive.Where(i => !Plain(i))) Place(Reloaded(own[i], loads), Chest, at[i]);
        }
        void Leave(bool heard)
        {
            near = false;
            Stand();
            if (!loaded) return;
            loaded = false;
            foreach (var i in alive.Where(i => !Plain(i)))
            {
                var id = Reloaded(own[i], loads);
                if (heard) feed.Say(id, RetirementCause.Unloaded);
                TestWorld.World.Remove(id);
            }
            if (!heard) feed.Missed += 1;
        }

        Look();
        Come();
        for (var i = 0; i < Count; i++) Give(t, new EntityId(Reloaded(own[i], loads)), i.ToString());

        for (var step = 0; step < 120; step++)
        {
            var what = rng.Next(9);
            if (what == 0) Leave(rng.NextDouble() < 0.7);
            else if (what == 1) Come();
            else if (what == 2 && loaded && alive.Count > 0 && rng.NextDouble() < 0.5)
            {
                var i = alive.ElementAt(rng.Next(alive.Count));
                var id = Now(i).Value;
                Later(t);  // loaded for a while: its record is on it
                if (!Plain(i)) feed.Say(id, RetirementCause.Destroyed);
                TestWorld.World.Remove(id);
                alive.Remove(i);
                Later(t);
                Assert.DoesNotContain(Saved(t), o => o["keys"]!["cfg"]!.GetValue<int>() == i);
            }
            else if (what == 3)
            {
                if (loaded)
                    foreach (var i in alive.Where(i => !Plain(i))) feed.Say(Reloaded(own[i], loads), RetirementCause.Unknown);  // teardown
                foreach (var id in TestWorld.World.Keys.Where(id => (id & World) != 0).ToList()) TestWorld.World.Remove(id);
                (loaded, near) = (false, false);
                Later(t);
                (t, feed) = Restart(t);  // the last save is made before the rest of the world goes
                TestWorld.World.Clear();
                restarted = true;
                Stand();
                Look();
            }
            else if (what == 4 && loaded && alive.Count > 0)
            {
                var i = alive.ElementAt(rng.Next(alive.Count));
                var value = Value(t, Now(i));
                Assert.True(value is null || value == i.ToString(), $"seed {seed} step {step}: chest {i} read {value}");
            }
            else if (what == 5 && lookAlikes.Length > 0)
            {
                var (id, _) = lookAlikes[rng.Next(lookAlikes.Length)];
                var value = Value(t, new EntityId(id));
                Assert.True(value is null, $"seed {seed} step {step}: a look-alike read {value}");
            }
            else
            {
                var seconds = rng.Next(1, 4) == 1 ? TwoMinutes + 30 : rng.Next(1, 10);
                for (var s = 0; s < seconds; s++) Later(t);
            }
        }

        Come();
        for (var s = 0; s < 8; s++) Later(t);
        foreach (var i in Enumerable.Range(0, Count))
        {
            if (alive.Contains(i)) Assert.Equal(i.ToString(), Value(t, Now(i)));
        }
        foreach (var (id, _) in lookAlikes) Assert.Null(Value(t, new EntityId(id)));
        Assert.Equal((alive.Count, 0), Counts(t));
        Assert.Equal(alive.Order(), Saved(t).Select(o => o["keys"]!["cfg"]!.GetValue<int>()).Order());
    }
}

// SPDX-License-Identifier: MIT
// An object of the world itself (a scene placement: bit 31 of its id) leaves the game when its area unloads, exactly as a
// destroyed one does to kiln.spawn (EntityInfo: not found), and comes back when a player returns (docs/re/world.md, "Keeping a
// far area"; docs/re/entity-lifetime.md, "Area unload"). Its mod data waits for that very object, found by its id: the bits
// 18 and 19 count the loads of its cell, the others stay. What is still missing after a player has kept the area loaded for
// two minutes was destroyed. What was placed or spawned in play is never unloaded: when it goes, it was destroyed.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("entity identity")]
public sealed class EntityUnloadTests
{
    private const uint World = 0x8000_0000;  // the id bit of a world object
    private static readonly Guid Chest = Guid.Parse("00000002-0000-0000-0000-000000000002");
    private static readonly Guid Wolf = Guid.Parse("00000004-0000-0000-0000-000000000004");

    public EntityUnloadTests()
    {
        TestWorld.Reset();
        TestWorld.Templates[Chest] = new(3, 9, "PropChest");
        TestWorld.Templates[Wolf] = new(1, 9, "Wolf");
    }

    private static EntityId Place(uint id, Guid template, double x = 42, long? generation = null)
    {
        var e = new EntityId(id);
        TestWorld.World[id] = new SpawnLink.Ent(e, template, null, new WorldPosition(x, 0, 0), 0, generation);
        return e;
    }

    private static void Give(EntityTable t, EntityId e, string value) =>
        t.Attach(e).ByMod["a-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = value } };

    private static EntityTable Restart(EntityTable from)
    {
        var saved = from.Stage(new Dictionary<string, JsonSerializerOptions>()).ToList();
        var next = new EntityTable();
        foreach (var (mod, data) in saved) next.Absorb(mod, JsonNode.Parse(data)!.AsObject());
        next.StartMatching();
        return next;
    }

    private static string? Value(EntityTable t, EntityId e) =>
        t.FindOrMatch(e) is { } r && r.ByMod.TryGetValue("a-mod", out var keys) && keys.TryGetValue("cfg", out var v) ? v.Json : null;

    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static void Set(EntityTable t, string field, object value) => typeof(EntityTable).GetField(field, Fields)?.SetValue(t, value);

    /// <summary>The table and its strict scopes, which keep their own timers.</summary>
    private static IEnumerable<EntityTable> All(EntityTable t) =>
        ((Dictionary<string, EntityTable>)typeof(EntityTable).GetField("_strict", Fields)!.GetValue(t)!).Values.Prepend(t);

    /// <summary>The next Tick runs its once-a-second and every-5-s work again, as if time had passed.</summary>
    private static void Later(EntityTable t)
    {
        foreach (var table in All(t))
            foreach (var field in new[] { "_nextCheck", "_nextMatch", "_nextTurn" }) Set(table, field, DateTime.MinValue);
        t.Tick();
    }

    /// <summary>Past the first ten minutes of the session.</summary>
    private static void EndWindow(EntityTable t)
    {
        foreach (var table in All(t)) Set(table, "_matchUntil", DateTime.UtcNow.AddSeconds(-1));
        Later(t);
    }

    private static LoadedAreas.Viewer Player(double x = 42, int slot = 0) => new(slot, new WorldPosition(x, 0, 0));

    /// <summary>That many seconds with these players in the world.</summary>
    private static void Pass(EntityTable t, int seconds, params LoadedAreas.Viewer[] players)
    {
        t.Viewers = () => players;
        for (var i = 0; i < seconds; i++) Later(t);
    }

    private static uint Reloaded(uint id, uint loads = 1) => (id & ~(3u << 18)) | (((id >> 18) + loads) & 3) << 18;

    private static (int Live, int Waiting) Counts(EntityTable t) => (t.LiveCount, t.UnresolvedCount);

    private const int Destroyed = 121;  // seconds after which an object missing from a loaded area was destroyed

    [Fact]
    public void AnUnloadedChestKeepsItsDataThroughASaveAndARestart()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);  // its area unloaded
        t.Tick();                             // the once-a-second check

        var next = Restart(t);
        var again = Place(World | 100, Chest);
        next.Tick();
        Assert.Equal("7", Value(next, again));
    }

    [Fact]
    public void AnUnloadedChestWhoseIdTheGameReusesKeepsItsData()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        Place(chest.Value, Wolf, x: 900);  // another template answers for the id
        t.Tick();

        var next = Restart(t);
        var again = Place(World | 200, Chest);
        next.Tick();
        Assert.Equal("7", Value(next, again));
    }

    [Fact]
    public void AnUnloadedChestIsMatchedAgainInTheSameSessionWithoutARead()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Later(t);
        EndWindow(t);
        Assert.Equal((0, 1), (t.LiveCount, t.UnresolvedCount));

        var again = Place(World | (1 << 18) | 100, Chest);  // the cell loads again: the same placement, a new id
        Later(t);
        Assert.Equal((1, 0), (t.LiveCount, t.UnresolvedCount));
        Assert.Equal("7", Value(t, again));
    }

    // ---- the area unloads and loads again ----

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    public void AnObjectComesBackUnderAnyOfItsFourIds(uint loads)
    {
        var chest = Place(World | (2 << 18) | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 5);
        Assert.Null(t.Find(chest));

        var again = Place(Reloaded(chest.Value, loads), Chest);
        Assert.Equal("7", Value(t, again));  // a read at once, before the next check
        Assert.Equal((1, 0), Counts(t));
    }

    [Fact]
    public void AnObjectThatReloadsBetweenTwoChecksKeepsItsDataThroughAWrite()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        t.Attach(chest).ByMod["b-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "1" } };
        TestWorld.World.Remove(chest.Value);
        var again = Place(Reloaded(chest.Value), Chest);  // no check in between: the record is still on the old id

        Give(t, again, "8");
        Pass(t, 2);
        Assert.Equal((1, 0), Counts(t));  // one record, not an old one beside a new one
        Assert.Equal("8", Value(t, again));
        Assert.Equal("1", t.Find(again)!.ByMod["b-mod"]["cfg"].Json);
    }

    [Fact]
    public void ASaveWhileTheObjectIsAwayChangesNothing()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 3);
        Assert.Single(t.Stage(new Dictionary<string, JsonSerializerOptions>()));
        Assert.Single(t.Stage(new Dictionary<string, JsonSerializerOptions>()));
        var again = Place(Reloaded(chest.Value), Chest);
        Pass(t, 1);
        Assert.Equal("7", Value(t, again));
        Assert.Equal((1, 0), Counts(t));
    }

    [Fact]
    public void AnotherTemplateUnderTheSameIdGetsNothing()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        var wolf = Place(Reloaded(chest.Value), Wolf);
        Pass(t, Destroyed, Player());  // it answers for the place: Kiln cannot tell, and keeps the data
        Assert.Null(Value(t, wolf));
        Give(t, wolf, "9");
        Assert.Equal((1, 1), Counts(t));

        TestWorld.World.Remove(wolf.Value);
        var again = Place(Reloaded(chest.Value, 2), Chest);
        Pass(t, 1);
        Assert.Equal("7", Value(t, again));
        Assert.Equal((1, 1), Counts(t));  // the wolf's waits in its turn
    }

    [Fact]
    public void AMovedObjectIsFoundWhereTheWorldHasIt()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, chest, "7");
        Place(chest.Value, Chest, x: 60);  // a mod moved it
        Pass(t, 1);
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        var again = Place(Reloaded(chest.Value), Chest);  // the cell loads it at its own place, 18 m away
        Pass(t, 1);
        Assert.Equal("7", Value(t, again));
    }

    [Fact]
    public void ACreatureOfTheWorldComesBackAsItselfAmongOthersOfItsKind()
    {
        var wolf = Place(World | 100, Wolf, 42);
        Place(World | 101, Wolf, 45);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, wolf, "7");
        Place(wolf.Value, Wolf, x: 70);  // it wandered
        Pass(t, 1);
        TestWorld.World.Remove(wolf.Value);
        Pass(t, 2);
        var stranger = Place(3000, Wolf, 70);  // one that came along later, exactly where it was last seen
        Pass(t, 6);
        Assert.Equal((0, 1), Counts(t));
        Assert.Null(Value(t, stranger));
        Assert.Null(Value(t, new EntityId(World | 101)));

        var again = Place(Reloaded(wolf.Value), Wolf, 42);
        Pass(t, 1);
        Assert.Equal("7", Value(t, again));
    }

    [Fact]
    public void ASavedRecordDoesNotTakeAnObjectWhoseOwnDataWaits()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        // another mod's record of a chest 0.2 m away, from an earlier session, still looks for its own
        t.Absorb("a-mod", JsonNode.Parse($"{{\"entities\":[{{\"template\":\"{Chest}\",\"pos\":[42.2,0,0],\"keys\":{{\"cfg\":5}}}}]}}")!.AsObject());
        var again = Place(Reloaded(chest.Value), Chest);
        Set(t, "_nextCheck", DateTime.MaxValue);  // the pass by place comes before the look by id
        Set(t, "_nextMatch", DateTime.MinValue);
        t.Tick();
        Assert.Equal((0, 2), Counts(t));
        Assert.Equal("7", Value(t, again));
        Assert.Equal((1, 1), Counts(t));
    }

    [Fact]
    public void ThousandsThatLeftAreFoundInTurnsAndAtOnceWhereAPlayerIs()
    {
        var t = new EntityTable();
        for (var i = 0u; i < 1000; i++) Give(t, Place(World | i, Chest, 1000 + i * 10), i.ToString());
        TestWorld.World.Clear();
        Pass(t, 1);
        Assert.Equal((0, 1000), Counts(t));
        for (var i = 0u; i < 1000; i++) Place(Reloaded(World | i), Chest, 1000 + i * 10);
        Pass(t, 1, Player(10_000));
        Assert.Equal("900", t.Find(new EntityId(Reloaded(World | 900)))!.ByMod["a-mod"]["cfg"].Json);  // 0 m from the player
        Assert.InRange(t.LiveCount, 256, 400);
        Pass(t, 4);
        Assert.Equal((1000, 0), Counts(t));
        for (var i = 0u; i < 1000; i++) Assert.Equal(i.ToString(), Value(t, new EntityId(Reloaded(World | i))));
    }

    // ---- unloaded or destroyed ----

    [Fact]
    public void AWorldObjectDestroyedBesideAPlayerIsDroppedAfterTwoMinutes()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        Pass(t, 10, Player());
        TestWorld.World.Remove(chest.Value);
        Pass(t, Destroyed - 1, Player());
        Assert.Equal((0, 1), Counts(t));
        var built = Place(2001, Chest);  // meanwhile nothing else gets it, not one put on its spot
        Assert.Null(Value(t, built));
        Pass(t, 1, Player());
        Assert.Equal((0, 0), Counts(t));
        Assert.Empty(t.Stage(new Dictionary<string, JsonSerializerOptions>()));
    }

    [Fact]
    public void OneDestroyedWithNobodyThereWaitsUntilAPlayerStaysThere()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 500);
        Pass(t, Destroyed - 1, Player());       // a visit that is too short, twice
        Pass(t, 1, Player(9000));
        Pass(t, Destroyed - 1, Player());
        Assert.Equal((0, 1), Counts(t));
        Pass(t, 1, Player());
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void AWorldObjectKilnDestroysIsDroppedAtOnce()
    {
        var chest = Place(World | 100, Chest);
        var other = Place(World | 101, Chest, 90);
        var t = new EntityTable();
        Give(t, chest, "7");
        Give(t, other, "8");
        t.Destroyed(chest);
        Assert.Equal((1, 0), Counts(t));

        TestWorld.World.Remove(other.Value);  // also one that came back and was not looked for yet
        Pass(t, 1);
        var again = Place(Reloaded(other.Value), Chest, 90);
        t.Destroyed(again);
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void OneThatWasDestroyedAndComesBackLaterStartsWithoutTheOldData()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, Destroyed, Player());
        Pass(t, 60);  // everyone leaves; the game puts a cell back as it was after 30 minutes without anyone
        var again = Place(Reloaded(chest.Value), Chest);
        Pass(t, 1, Player());
        Assert.Null(Value(t, again));
    }

    [Fact]
    public void OneThatComesBackWhilePlayersStayHasItsData()
    {
        // the unload had begun when the player came back; it runs to its end, then the cell loads again
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        Pass(t, 1, Player(9000));
        Pass(t, 2, Player());
        TestWorld.World.Remove(chest.Value);  // now, with the player beside it
        Pass(t, 60, Player());
        var again = Place(Reloaded(chest.Value), Chest);
        Pass(t, 1, Player());
        Assert.Equal("7", Value(t, again));
    }

    [Fact]
    public void PlayersWhoTakeTurnsDoNotProveThatItIsGone()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        for (var i = 0; i < 4; i++) Pass(t, 100, Player(slot: i));  // each leaves in the second the next one comes
        Assert.Equal((0, 1), Counts(t));
        Pass(t, 60, Player(slot: 4), Player(slot: 5));
        Pass(t, 61, Player(slot: 5));                               // one of two stays: the area stayed loaded
        Assert.Equal((0, 0), Counts(t));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(380, true)]   // the next cell but one; the nearest corner of the object's is 166 m away
    [InlineData(600, false)]  // 386 m from every corner: unloaded, however long someone stands there
    public void WhatCountsIsTheCellNotTheDistance(double metres, bool dropped)
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, Destroyed + 1, Player(42 + metres));
        Assert.Equal(dropped ? 0 : 1, t.UnresolvedCount);
    }

    [Fact]
    public void AnObjectAttachedElsewhereNeedsBothPlacesLoaded()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        Place(chest.Value, Chest, x: 3000);  // a mod moved it; it still belongs to the cell at 42
        Pass(t, 1);
        TestWorld.World.Remove(chest.Value);
        Pass(t, Destroyed * 2, Player(3000));  // someone stands where it was, and its cell unloaded
        Assert.Equal((0, 1), Counts(t));
        Pass(t, Destroyed, Player(3000), Player(42, slot: 1));
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void NothingIsDroppedWhileKilnCannotLook()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Pass(t, 100, Player());
        TestWorld.InspectResult = 4;  // kiln.spawn cannot tell
        Pass(t, 100, Player());
        TestWorld.InspectResult = 0;
        Pass(t, Destroyed - 1, Player());
        Assert.Equal((0, 1), Counts(t));  // the two minutes started again
    }

    // ---- placed things, and what two mods attached ----

    [Fact]
    public void APlacedThingBrokenAndRebuiltOnItsSpotStartsWithoutTheOldData()
    {
        var chest = Place(2001, Chest);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        var rebuilt = Place(2002, Chest, generation: 5);  // in the same second
        Assert.Null(Value(t, rebuilt));
        Pass(t, 6, Player());
        Assert.Null(Value(t, rebuilt));
        Assert.Equal((0, 0), Counts(t));
    }

    [Fact]
    public void AMovedPlacedThingIsSavedWhereItStands()
    {
        var chest = Place(2001, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        Place(chest.Value, Chest, x: 60);
        var next = Restart(t);
        TestWorld.World.Clear();
        var other = Place(11, Chest);         // another at the old spot
        var moved = Place(12, Chest, x: 60);
        next.Tick();
        Assert.Null(Value(next, other));
        Assert.Equal("7", Value(next, moved));
    }

    [Fact]
    public void WhatTwoModsAttachedStaysTogetherThroughAnUnloadAndARestart()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        t.Attach(chest).ByMod["b-mod"] = new() { ["cfg"] = new WorldStore.Slot { Json = "8" } };
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        Assert.Equal((1, 1, 1), (t.UnresolvedCount, t.UnresolvedFor("a-mod"), t.UnresolvedFor("b-mod")));
        var next = Restart(t);
        Assert.Equal(1, next.UnresolvedCount);
        var again = Place(Reloaded(chest.Value), Chest);
        next.Tick();
        Assert.Equal("7", Value(next, again));
        Assert.Equal("8", next.Find(again)!.ByMod["b-mod"]["cfg"].Json);
        Assert.Equal((1, 1), (next.MatchedFor("a-mod"), next.MatchedFor("b-mod")));
    }

    [Fact]
    public void AnUnloadingModsObjectsAreWrittenOutAlsoWhileTheirEntityIsAway()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        t.Attach(chest).ByMod["a-mod"] = new() { ["cfg"] = new WorldStore.Slot { Value = new[] { 1, 2 }, Type = typeof(int[]) } };
        TestWorld.World.Remove(chest.Value);
        Pass(t, 1);
        t.Retire("a-mod", null, null!);
        var again = Place(Reloaded(chest.Value), Chest);
        Pass(t, 1);
        var slot = t.Find(again)!.ByMod["a-mod"]["cfg"];
        Assert.Null(slot.Value);
        Assert.Equal("[1,2]", slot.Json);
    }

    [Fact]
    public void SomethingPlacedInPlayIsDroppedWhenItGoes()
    {
        var chest = Place(2001, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);  // the game never unloads it: destroyed
        t.Tick();
        Assert.Equal((0, 0), (t.LiveCount, t.UnresolvedCount));
    }

    [Fact]
    public void AChestPlacedOnTheSpotOfAnUnloadedWorldObjectGetsNothing()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        Later(t);

        var built = Place(2001, Chest);  // a player's chest on the same spot
        Later(t);
        Assert.Null(Value(t, built));
        Assert.Equal(1, t.UnresolvedCount);
        Give(t, built, "8");

        TestWorld.World.Remove(built.Value);
        var again = Place(World | 100, Chest);
        Later(t);
        Assert.Equal("7", Value(t, again));
    }

    [Fact]
    public void AnUnloadedLookAlikeIsNotGivenToTheOneBesideIt()
    {
        var left = Place(World | 100, Chest, 42);
        var right = Place(World | 101, Chest, 42.3);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, left, "1");
        TestWorld.World.Remove(left.Value);  // only the one with data went
        Later(t);

        Assert.Null(Value(t, right));        // 0.3 m away, same template, no data of its own
        Later(t);
        Assert.Equal((0, 1), (t.LiveCount, t.UnresolvedCount));
        var again = Place(World | 100, Chest, 42);
        Later(t);
        Assert.Equal("1", Value(t, again));
        Assert.Null(Value(t, right));
    }

    [Fact]
    public void LookAlikesKeepTheirOwnDataWhenOneUnloads()
    {
        var left = Place(World | 100, Chest, 42);
        var right = Place(World | 101, Chest, 42.3);
        var t = new EntityTable();
        t.StartMatching();
        Give(t, left, "1");
        Give(t, right, "2");
        TestWorld.World.Remove(left.Value);
        Later(t);
        Assert.Equal("2", Value(t, right));
        var again = Place(World | 100, Chest, 42);
        Later(t);
        Assert.Equal("1", Value(t, again));
        Assert.Equal("2", Value(t, right));
    }

    [Fact]
    public void AStrictServiceValueSurvivesAnUnloadAndIsHandedOverAgain()
    {
        const string scope = "kiln:unload-strict";
        ServiceEntityData.UseStrict(scope);
        var delivered = new List<EntityId>();
        ServiceEntityData.Register(scope, new ServiceEntityData.Consumer { Loaded = (e, _) => delivered.Add(e) });
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        var chest = Place(World | 100, Chest);
        Assert.True(store.Set(chest, scope, "scale", "2"));

        Place(chest.Value, Chest, generation: 5);  // the same placement under the same id, stamped anew
        Assert.False(store.Holds(chest, scope, "scale"));
        TestWorld.World.Remove(chest.Value);
        Later(parent);
        Assert.Single(store.Replays(scope, "scale"));

        var again = Place(World | (1 << 18) | 100, Chest);
        EndWindow(parent);
        Later(parent);
        parent.HandOverServiceValues();
        Assert.Contains(again, delivered);
        Assert.True(store.Holds(again, scope, "scale"));
        Assert.Equal("2", store.Get(again, scope, "scale"));
    }

    [Fact]
    public void AStrictServiceValueComesBackBesideALookAlikeInTheSameSession()
    {
        // by place alone it would have to wait for the mod: two chests within half a metre. The id says which one it is.
        const string scope = "kiln:unload-twins";
        ServiceEntityData.UseStrict(scope);
        var parent = new EntityTable();
        var store = new ServiceEntities(parent);
        var chest = Place(World | 100, Chest);
        Place(World | 101, Chest, 42.3);
        Assert.True(store.Set(chest, scope, "scale", "2"));
        TestWorld.World.Remove(chest.Value);
        TestWorld.World.Remove(World | 101);
        Later(parent);
        var again = Place(Reloaded(chest.Value), Chest);
        var twin = Place(Reloaded(World | 101), Chest, 42.3);
        Later(parent);
        Assert.True(store.Holds(again, scope, "scale"));
        Assert.Equal("2", store.Get(again, scope, "scale"));
        Assert.Null(store.Get(twin, scope, "scale"));
    }
}

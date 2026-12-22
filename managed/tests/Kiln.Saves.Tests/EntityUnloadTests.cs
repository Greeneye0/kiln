// SPDX-License-Identifier: MIT
// An object of the world itself (a scene placement: bit 31 of its id) leaves the game when its area unloads, exactly as a
// destroyed one does to kiln.spawn (EntityInfo: not found), and comes back when a player returns (docs/re/world.md, "Keeping a
// far area"; docs/re/entity-lifetime.md, "Area unload"). Its mod data waits for it. What was placed or spawned in play is
// never unloaded: when it goes, it was destroyed.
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

    private static void PlayerNear(EntityTable t, bool near) => Set(t, "PlayerNear", (Func<WorldPosition, bool>)(_ => near));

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

    [Fact]
    public void AWorldObjectDestroyedBesideAPlayerIsDropped()
    {
        var chest = Place(World | 100, Chest);
        var t = new EntityTable();
        PlayerNear(t, true);  // its area is loaded, so it did not unload
        Give(t, chest, "7");
        TestWorld.World.Remove(chest.Value);
        t.Tick();
        Assert.Equal((0, 0), (t.LiveCount, t.UnresolvedCount));
        Assert.Empty(t.Stage(new Dictionary<string, JsonSerializerOptions>()));
    }

    [Fact]
    public void SomethingPlacedInPlayIsDroppedWhenItGoes()
    {
        var chest = Place(2001, Chest);
        var t = new EntityTable();
        PlayerNear(t, false);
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
}

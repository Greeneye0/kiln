// SPDX-License-Identifier: MIT
// 19d §4.3a placement as the game adapters ask for it: the owner stands at the middle of every ring, so its own entity
// never counts as one in the way (nor does the pet caught up); any other entity origin within 2.5 m still does. Review of
// dev.32 pets: GamePetWorld and GamePetMover asked without the owner, so a downed pet's anchor (0..3 m) never found a spot
// in a game and a revive close to its anchor failed at completion.
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

internal sealed class FlatProbe : IPlacementProbe
{
    public readonly Dictionary<EntityId, WorldPosition> At = [];
    /// <summary>The entity queries asked: where and how wide.</summary>
    public readonly List<(WorldPosition At, double Radius)> Asked = [];
    /// <summary>The step's budgets: that many rays and entity queries are answered, then each is refused.</summary>
    public int Rays = int.MaxValue, Queries = int.MaxValue;
    /// <summary>The entity query after that many throws.</summary>
    public int FailsAfter = int.MaxValue;
    /// <summary>Where there is ground (null: everywhere).</summary>
    public Func<WorldPosition, bool>? Land;
    /// <summary>Where voxel chunks are not loaded yet (null: everywhere loaded).</summary>
    public Func<WorldPosition, bool>? Unloaded;
    /// <summary>When true, Clear rays report NotLoaded.</summary>
    public bool ClearUnloaded;
    public bool Ground => true;
    public bool Origins => true;
    public bool Spent { get; private set; }
    public bool NotLoaded { get; private set; }
    public double? Floor(WorldPosition from, double down)
    {
        if (!Take()) { NotLoaded = false; return null; }
        if (Unloaded?.Invoke(from) == true) { NotLoaded = true; return null; }
        NotLoaded = false;
        return Land?.Invoke(from) ?? true ? 0 : null;
    }
    public bool Clear(WorldPosition from, WorldPosition to)
    {
        if (!Take()) { NotLoaded = false; return false; }
        if (ClearUnloaded) { NotLoaded = true; return false; }
        NotLoaded = false;
        return true;
    }
    private bool Take()
    {
        Spent = Rays <= 0;
        return Rays-- > 0;
    }

    public IReadOnlyList<EntityId>? Near(WorldPosition center, double radius, EntityId exclude)
    {
        if (Asked.Count >= FailsAfter) throw new InvalidOperationException("kiln.queries failed");
        Asked.Add((center, radius));
        if (Asked.Count > Queries) return null;
        return At.Where(kv => kv.Key != exclude && kv.Value.DistanceTo(center) <= radius).Select(kv => kv.Key).ToList();
    }

    public WorldPosition? Origin(EntityId entity) => At.TryGetValue(entity, out var p) ? p : null;
}

public sealed class PlacementTests : IDisposable
{
    private readonly FlatProbe _probe = new();
    private readonly PetDefinition _def = new() { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" };
    private readonly EntityId _owner = new(1);
    private readonly WorldPosition _at = new(10, 0, 10);

    public PlacementTests()
    {
        PetPlacement.Probe = _probe;
        _probe.At[_owner] = _at;
    }

    public void Dispose() => PetPlacement.Probe = new PetPlacement.QueriesProbe();

    // row 20: the rays of a step are shared by all mods; a search they run out on goes on in the next step
    [Fact]
    public void A_search_the_steps_rays_run_out_on_goes_on_where_it_stopped()
    {
        _probe.Land = at => at.X < 7;   // only the 4 m ring's western spot, the 21st candidate
        var search = new PlacementSearch();
        var world = new GamePetWorld();
        _probe.Rays = 10;
        Assert.Null(world.SafeGround(_at, 2, 4, _def, null, _owner, search));
        Assert.True(search.NotLooked);
        WorldPosition? spot = null;
        var steps = 1;
        for (; spot is null && steps < 20; steps++)
        {
            _probe.Rays = 10;
            spot = world.SafeGround(_at, 2, 4, _def, null, _owner, search);
        }
        Assert.NotNull(spot);
        Assert.False(search.NotLooked);
        Assert.True(spot.Value.X < 7);
        Assert.Equal(3, steps);   // 20 candidates of one ray each, then the six of the one that holds
    }

    [Fact]
    public void A_search_starts_over_where_the_owner_went()
    {
        var search = new PlacementSearch();
        var world = new GamePetWorld();
        _probe.Land = _ => false;
        _probe.Rays = 10;
        Assert.Null(world.SafeGround(_at, 2, 4, _def, null, _owner, search));
        var moved = new WorldPosition(100, 0, 10);
        _probe.Land = at => at.Z > 11.4 && Math.Abs(at.X - 100) < 0.6;   // only straight ahead of where the owner is now
        _probe.Rays = 10;
        var spot = world.SafeGround(moved, 2, 4, _def, null, _owner, search);
        Assert.NotNull(spot);
        Assert.Equal(12, Math.Round(spot.Value.Z, 3));
    }

    [Fact]
    public void A_search_that_is_through_and_found_nothing_is_no_ground_not_unlooked()
    {
        var search = new PlacementSearch();
        _probe.Land = _ => false;
        Assert.Null(new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner, search));
        Assert.False(search.NotLooked);
        Assert.False(search.NotLoaded);
    }

    [Fact]
    public void QueriesProbe_marks_NotLoaded_apart_from_Spent()
    {
        var probe = new PetPlacement.QueriesProbe();
        probe.Looked("NotLoaded");
        Assert.True(((IPlacementProbe)probe).NotLoaded);
        Assert.False(probe.Spent);
        probe.Looked("BudgetExceeded");
        Assert.False(((IPlacementProbe)probe).NotLoaded);
        Assert.True(probe.Spent);
        probe.Looked("FrameBudget");
        Assert.False(((IPlacementProbe)probe).NotLoaded);
        Assert.True(probe.Spent);
        probe.Looked(null);
        Assert.False(((IPlacementProbe)probe).NotLoaded);
        Assert.False(probe.Spent);
    }

    [Fact]
    public void Unloaded_ground_marks_search_NotLoaded_when_no_spot_is_found()
    {
        var search = new PlacementSearch();
        _probe.Unloaded = _ => true;
        Assert.Null(new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner, search));
        Assert.False(search.NotLooked);
        Assert.True(search.NotLoaded);
    }

    [Fact]
    public void Unloaded_candidates_do_not_hide_a_loaded_safe_spot()
    {
        var search = new PlacementSearch();
        _probe.Unloaded = at => at.Z > _at.Z + 0.5;   // front candidates unloaded, rear loaded
        var spot = new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner, search);
        Assert.NotNull(spot);
        Assert.False(search.NotLoaded);
        Assert.False(search.NotLooked);
    }

    [Fact]
    public void Unloaded_column_marks_search_NotLoaded_when_no_spot_is_found()
    {
        var search = new PlacementSearch();
        _probe.ClearUnloaded = true;
        Assert.Null(new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner, search));
        Assert.False(search.NotLooked);
        Assert.True(search.NotLoaded);
    }

    [Fact]
    public void Unloaded_ground_survives_a_budget_split_across_steps()
    {
        var search = new PlacementSearch();
        var world = new GamePetWorld();
        _probe.Unloaded = at => at.Z >= _at.Z;   // earlier candidates hit NotLoaded
        _probe.Land = _ => false;                // remaining candidates are loaded but have no floor
        _probe.Rays = 10;
        Assert.Null(world.SafeGround(_at, 2, 4, _def, null, _owner, search));
        Assert.True(search.NotLooked);
        Assert.False(search.NotLoaded);
        _probe.Rays = 100;
        Assert.Null(world.SafeGround(_at, 2, 4, _def, null, _owner, search));
        Assert.False(search.NotLooked);
        Assert.True(search.NotLoaded);
    }

    [Fact]
    public void The_owner_standing_there_never_blocks_its_pets_anchor_body_or_revive()
    {
        var world = new GamePetWorld();
        // a downed pet's anchor next to its owner (0..3 m): every candidate is within 2.5 m of the owner
        var anchor = world.SafeGround(_at, 0, 3, _def, null, _owner);
        Assert.NotNull(anchor);
        Assert.True(anchor.Value.DistanceTo(_at) <= 3);
        // a body 2..4 m away takes the first ring, 2 m, not the 3 m one past the owner's 2.5 m
        var body = world.SafeGround(_at, 2, 4, _def, null, _owner);
        Assert.NotNull(body);
        Assert.Equal(2, Math.Round(Math.Sqrt((body.Value.X - _at.X) * (body.Value.X - _at.X) + (body.Value.Z - _at.Z) * (body.Value.Z - _at.Z)), 3));
        // a revive's preview at the anchor, the owner standing 1 m from it
        var revive = world.SafeGround(new WorldPosition(_at.X + 1, 0, _at.Z), 0, 2, _def, null, _owner);
        Assert.NotNull(revive);
    }

    [Fact]
    public void Another_entity_there_still_takes_the_spot()
    {
        var world = new GamePetWorld();
        var other = new EntityId(5000);
        _probe.At[other] = _at;   // another player, a chest, a creature at the owner's feet
        Assert.Null(world.SafeGround(_at, 0, 1, _def, null, _owner));
        // with more room it goes past it, never on it
        var spot = world.SafeGround(_at, 0, 3, _def, null, _owner);
        Assert.NotNull(spot);
        Assert.True(spot.Value.DistanceTo(_at) > PetPlacement.FootRadius + PetPlacement.KeepAwayCrowded);
    }

    // War Horse's lab 4, dev.33.25: a stone and some branches in a meadow, and every summon was NoSafeGround.
    [Fact]
    public void Loose_things_all_around_dont_keep_a_pet_away()
    {
        var n = 5000u;
        for (var x = -4.5; x <= 4.5; x += 3)
            for (var z = -4.5; z <= 4.5; z += 3) _probe.At[new EntityId(n++)] = new WorldPosition(_at.X + x, 0, _at.Z + z);
        var spot = new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner);
        Assert.NotNull(spot);
        Assert.All(_probe.At.Where(kv => kv.Key != _owner), kv => Assert.True(kv.Value.DistanceTo(spot.Value) > PetPlacement.FootRadius + PetPlacement.KeepAwayCrowded));
    }

    // The rays see no prop: beside a wide one (a workshop), only the distance to its origin keeps the body out of it.
    [Fact]
    public void Of_crowded_spots_the_one_with_the_most_room_is_taken()
    {
        var n = 5000u;
        foreach (var c in PetPlacement.Candidates(_at, 2, 4))   // 1.5 m above every spot; 2.25 m above the one behind the owner
            _probe.At[new EntityId(n++)] = new WorldPosition(c.X, c.Z < _at.Z - 3.9 ? 2.25 : 1.5, c.Z);
        var spot = Body();
        Assert.NotNull(spot);
        Assert.Equal((_at.X, _at.Z - 4), (Math.Round(spot.Value.X, 3), Math.Round(spot.Value.Z, 3)));
    }

    [Fact]
    public void An_empty_spot_is_taken_before_a_crowded_one()
    {
        _probe.At[new EntityId(5000)] = new WorldPosition(_at.X, 0, _at.Z + 4);   // near the front spots only
        var spot = new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner);
        Assert.NotNull(spot);
        Assert.True(_probe.At[new EntityId(5000)].DistanceTo(spot.Value) > PetPlacement.FootRadius + PetPlacement.KeepAway);
    }

    // 1.75 m past the first spot (2 m in front): that spot is crowded, the next one (45 degrees) is empty
    private void SomethingByTheFirstSpot() => _probe.At[new EntityId(5000)] = new WorldPosition(_at.X, 0, _at.Z + 3.75);

    private WorldPosition? Body() => new GamePetWorld().SafeGround(_at, 2, 4, _def, null, _owner);

    [Theory]
    [InlineData("rays")]
    [InlineData("queries")]
    [InlineData("failed")]
    public void A_crowded_spot_found_before_the_reads_stop_still_answers(string how)
    {
        SomethingByTheFirstSpot();
        Assert.NotEqual(_at.X, Body()!.Value.X);   // with every read it goes on to the empty spot
        _probe.Asked.Clear();
        if (how == "rays") _probe.Rays = 6;        // the first spot's floor, 4 footprint points and column
        if (how == "queries") _probe.Queries = 1;  // the mod's frame-read budget, strict: refused
        if (how == "failed") _probe.FailsAfter = 1;
        var spot = Body();
        Assert.NotNull(spot);
        Assert.Equal((_at.X, _at.Z + 2), (spot.Value.X, spot.Value.Z));
    }

    [Fact]
    public void A_crowded_spot_takes_one_entity_query()
    {
        SomethingByTheFirstSpot();
        Body();
        Assert.Equal(2, _probe.Asked.Count);
        Assert.All(_probe.Asked, q => Assert.Equal(PetPlacement.FootRadius + PetPlacement.KeepAway, q.Radius));
        Assert.NotEqual(_probe.Asked[0].At, _probe.Asked[1].At);
    }

    [Fact]
    public void A_catch_up_spot_never_counts_the_owner_or_the_pet_itself()
    {
        var pet = new EntityId(3000);
        _probe.At[pet] = new WorldPosition(_at.X, 0, _at.Z + 2);   // the pet already next to the first spot
        var spot = new GamePetMover().SafeGround(_at, 2, 4, _def, _owner, pet);
        Assert.NotNull(spot);
        Assert.Equal(_at.Z + 2, spot.Value.Z, 3);   // the front spot of the first ring
    }
}

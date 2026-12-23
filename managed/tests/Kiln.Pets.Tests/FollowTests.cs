// SPDX-License-Identifier: MIT
// Package 4 (19d §4.3 modes, §4.3a): follow walks walk-only routes and stops inside its distance, runs past RunDistance,
// never writes without the broker's authority; no measured clearance means catch-up only; a far or stuck pet is put next to
// its owner on validated ground (or stops when its definition says so); stay holds with zero input; EngineGuard hands the
// walk to the game's guard; attack hands the body to the AI and returns to follow when the target ends. Placement and route
// acceptance rules are checked on their own.
using System.Numerics;
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

internal sealed class FakeMover : IPetMover
{
    public bool Drive = true, Fight;
    public readonly Dictionary<uint, WorldPosition> At = [];
    public readonly List<(Vector3 Move, uint Speed)> Writes = [];
    public readonly List<(WorldPosition From, WorldPosition To)> Requests = [];
    public readonly List<WorldPosition> Teleports = [];
    public readonly List<EntityId> Guards = [], Attacks = [];
    public Func<WorldPosition, WorldPosition, PetRoute?> Router = (a, b) => new PetRoute([new WorldPosition((a.X + b.X) / 2, a.Y, (a.Z + b.Z) / 2), b]);
    public bool Ground = true, TargetAlive = true, TeleportMoves = true, InAir, Takes = true;
    public OwnerAir Air = OwnerAir.Flies;   // what InAir reads as
    public double? GroundY;   // null: at the height asked for
    public int Searches;
    public int Pending;   // steps a path request stays pending

    private sealed class Req(WorldPosition from, WorldPosition to, int pending)
    {
        public readonly WorldPosition From = from, To = to;
        public int Left = pending;
    }

    public Func<PetBody, bool>? Driver, Putter, Fighter;   // FarOrderTests: the body's real leases answer
    public bool CanDrive(PetBody body) => Driver?.Invoke(body) ?? Drive;
    public bool CanPut(PetBody body) => Putter?.Invoke(body) ?? CanDrive(body);
    public bool Fighting(PetBody body) => Fighter?.Invoke(body) ?? Fight;
    public WorldPosition? Position(PetBody body) => At.TryGetValue(body.Entity.Id.Value, out var p) ? p : null;
    public void Write(PetBody body, Vector3 move, Vector3 look, uint speed) => Writes.Add((move, speed));

    public object? RequestPath(PetBody body, WorldPosition from, WorldPosition to, PetClearanceProfile clearance)
    {
        Requests.Add((from, to));
        if (!Takes) return null;
        return new Req(from, to, Pending);
    }

    public (PetRoute? Route, string? Refusal)? PollPath(object request)
    {
        var r = (Req)request;
        if (r.Left-- > 0) return null;
        var route = Router(r.From, r.To);
        return route is null ? (null, "NoRoute: none") : (route, null);
    }

    public void CancelPath(object request) { }

    public bool Teleport(PetBody body, WorldPosition to)
    {
        Teleports.Add(to);
        if (TeleportMoves) At[body.Entity.Id.Value] = to;
        return true;
    }

    public int NotLooked;
    public WorldPosition? SafeGround(WorldPosition near, double min, double max, PetDefinition def, EntityId owner, EntityId pet, PlacementSearch? search = null)
    {
        if (search is not null) search.NotLooked = NotLooked > 0;
        if (NotLooked > 0)
        {
            NotLooked--;
            return null;
        }
        Searches++;
        return Ground ? new WorldPosition(near.X + 2, GroundY ?? near.Y, near.Z) : null;
    }

    public OwnerAir AirOf(EntityId owner) => InAir ? Air : OwnerAir.No;
    public void Guard(PetBody body, EntityId owner) => Guards.Add(owner);
    public void Attack(PetBody body, EntityId target) => Attacks.Add(target);
    bool IPetMover.TargetAlive(EntityRef target) => TargetAlive;
}

public sealed class FollowTests : IDisposable
{
    private readonly FakeMover _m = new();
    private readonly PetBody _body = new(new EntityRef(new EntityId(3000), 1), 1, 1);
    private readonly PetRecord _pet;
    private readonly PetFollower _f = new();
    private PetDefinition _def = new() { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" };
    private PetOwner _owner = new(new CharacterKey(1, Guid.NewGuid()), new EntityRef(new EntityId(1), 1), new WorldPosition(20, 0, 0), 10, 1);
    private double _now;

    public FollowTests()
    {
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, new PetClearanceProfile(1, 2));
        _pet = new PetRecord { Id = new PetId(Guid.NewGuid()), Body = _body, Presence = PetPresence.Live, Life = PetLife.Ready };
        _m.At[3000] = new WorldPosition(0, 0, 0);
    }

    public void Dispose()
    {
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
    }

    private void Step(int n = 1)
    {
        for (var i = 0; i < n; i++)
        {
            _f.Step(_pet, _def, _owner, _m, _now);
            _now += 1 / 60.0;
        }
    }

    // an owner on the way through the air: round and round, 6 m/s, always as near to where they were
    private void Fly(int n)
    {
        var from = _owner.Position;
        for (var i = 0; i < n; i++)
        {
            var a = i / 60.0;
            _owner = _owner with { Position = new WorldPosition(from.X + 6 * Math.Sin(a), from.Y, from.Z + 6 * (1 - Math.Cos(a))) };
            Step();
        }
        _owner = _owner with { Position = from };
    }

    [Fact]
    public void Follow_walks_a_walk_only_route_toward_its_owner_and_stops_inside_its_distance()
    {
        Step(2);
        Assert.Single(_m.Requests);
        var (move, speed) = _m.Writes[^1];
        Assert.Equal(PetFollower.Run, speed);   // 20 m > RunDistance 10
        Assert.True(move.X > 0.9f);
        _m.At[3000] = new WorldPosition(14, 0, 0);
        _m.Writes.Clear();
        Step();
        Assert.Equal(PetFollower.Walk, _m.Writes[^1].Speed);   // 6 m: walking
        _m.At[3000] = new WorldPosition(18, 0, 0);
        Step();
        Assert.Equal((Vector3.Zero, PetFollower.Stop), _m.Writes[^1]);   // inside FollowDistance 3: stopped
    }

    [Fact]
    public void Nothing_is_written_without_the_brokers_authority()
    {
        _m.Drive = false;   // Pending, or Preempted by a rider
        Step(10);
        Assert.Empty(_m.Writes);
        Assert.Empty(_m.Teleports);
        _m.Drive = true;
        Step(2);
        Assert.NotEmpty(_m.Writes);
    }

    [Fact]
    public void Without_a_measured_clearance_the_pet_never_walks_a_route_and_catches_up_instead()
    {
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, null);
        Step(5);
        Assert.Empty(_m.Requests);
        Assert.StartsWith("ClearanceMappingUnverified", _f.Limited);
        Assert.All(_m.Writes, w => Assert.Equal(PetFollower.Stop, w.Speed));
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step();
        Assert.Single(_m.Teleports);
        Assert.Equal(new WorldPosition(102, 0, 0), _m.Teleports[0]);
    }

    [Fact]
    public void A_far_pet_is_put_next_to_its_owner_and_its_spot_is_checked_after_it_settles()
    {
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step();
        Assert.Single(_m.Teleports);
        Assert.Equal(1, _f.CatchUps);
        Step(40);   // settled within 1 m after 0.5 s: following again
        Assert.Null(_f.Limited);
    }

    [Fact]
    public void A_pet_that_does_not_settle_where_it_was_put_stops_and_never_jumps_again_unchecked()
    {
        _m.TeleportMoves = false;
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step(400);
        Assert.Single(_m.Teleports);
        Assert.StartsWith("CatchUpUnsettled", _f.Limited);
    }

    [Fact]
    public void Catch_up_is_the_mods_choice()
    {
        _def = _def with { Movement = new PetMovementPolicy { AllowCatchUp = false } };
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step(10);
        Assert.Empty(_m.Teleports);
    }

    [Fact]
    public void No_safe_ground_means_no_catch_up()
    {
        _m.Ground = false;
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step();
        Assert.Empty(_m.Teleports);
        Assert.StartsWith("NoSafeGround", _f.Limited);
    }

    [Fact]
    public void A_catch_up_whose_look_ran_out_goes_on_next_step_without_waiting()
    {
        _m.NotLooked = 2;
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step(3);
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_stuck_pet_catches_up_after_its_stuck_seconds()
    {
        Step(2);   // the route comes, it starts walking; the body never moves
        Step(60 * 5 + 5);
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_server_stall_is_no_stuck_time()
    {
        // one step the server took 6 s to make (a hitch: a long save, a loaded host) moved nothing and tried nothing: it is not 5 s
        // of a pet walking without progress (PETS-E2E lab a3: a 6 s stall in one step teleported a hound that was walking through
        // a 2 m gap behind its owner, 7.8 m short of 60)
        Step(2);        // the route comes, it starts walking; the body never moves
        Step(30);       // half a second of walking without progress
        _now += 6;      // the next step comes 6 s of game time later
        Step(30);
        Assert.Empty(_m.Teleports);
        Step(60 * 5);   // then 5 s of steps without progress: stuck
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_server_stall_is_no_time_without_a_route()
    {
        _m.Router = (_, _) => null;
        Step(30);
        _now += 6;
        Step(30);
        Assert.Empty(_m.Teleports);
        Step(60 * 5);
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void No_route_for_its_stuck_seconds_catches_up()
    {
        _m.Router = (_, _) => null;
        Step(60 * 5 + 10);
        Assert.Single(_m.Teleports);
    }

    // the owner's log, 12-22: a pet was teleported five times, 0.53 s apart, beside its gliding owner
    [Fact]
    public void An_owner_gliding_low_gets_no_catch_up_until_they_land_and_then_one_at_most()
    {
        _m.InAir = true;
        _m.Router = (_, _) => null;   // no walking route reaches an owner in the air
        for (var i = 0; i < 600; i++)   // 10 s at 9 m/s, ground under the glide all the way
        {
            _owner = _owner with { Position = new WorldPosition(_owner.Position.X + 0.15, 0, 0) };
            Step();
        }
        Assert.Empty(_m.Teleports);
        Assert.StartsWith("OwnerInAir", _f.Limited);
        Assert.All(_m.Writes, w => Assert.Equal(PetFollower.Stop, w.Speed));   // it waits on the ground
        _m.InAir = false;   // landed, more than CatchUpDistance away
        Step(60 * 8);
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_near_pet_of_an_owner_in_the_air_catches_up_only_once_there_is_no_route_on_the_ground()
    {
        _m.InAir = true;
        _m.Router = (_, _) => null;
        Fly(600);
        Assert.Empty(_m.Teleports);
        _m.InAir = false;
        Step(60 * 4);
        Assert.Empty(_m.Teleports);   // the time in the air was no time without a route
        Step(60 * 2);
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_pet_that_finds_a_route_after_its_owner_landed_walks_it()
    {
        _m.InAir = true;
        _m.Router = (_, _) => null;
        Fly(600);
        _m.InAir = false;
        _m.Router = (a, b) => new PetRoute([b]);
        _m.Writes.Clear();
        Step(90);
        Assert.Contains(_m.Writes, w => w.Speed == PetFollower.Run);
        Assert.Empty(_m.Teleports);
    }

    [Theory]
    [InlineData(true)]    // seen in the air: no search at all
    [InlineData(false)]   // nothing says so (hanging high up on a hook): a search a second, not one a step
    public void An_owner_high_up_costs_no_search_every_step(bool inAir)
    {
        _m.InAir = inAir;
        _m.Ground = false;
        _m.Router = (_, _) => null;
        _owner = _owner with { Position = new WorldPosition(100, 80, 0) };
        Fly(600);
        Assert.Empty(_m.Teleports);
        Assert.InRange(_m.Searches, 0, inAir ? 0 : 11);
    }

    // review: a state that says "in the air" and never ends (creative flight or NoClip standing still, a seat) must not keep the pet away
    [Theory]
    [InlineData(PetMovementMode.QueryInput)]
    [InlineData(PetMovementMode.Brain)]
    [InlineData(PetMovementMode.EngineGuard)]
    public void An_owner_who_hovers_is_caught_up_to_once_and_again_only_somewhere_else(PetMovementMode mode)
    {
        _def = _def with { Movement = new PetMovementPolicy { Mode = mode } };
        _m.InAir = true;
        _m.Router = (_, _) => null;
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        Step(60 * 2);
        Assert.Empty(_m.Teleports);
        Step(60 * 2);
        Assert.Single(_m.Teleports);
        Step(60 * 30);
        Assert.Single(_m.Teleports);   // beside them already: no second one
        _owner = _owner with { Position = new WorldPosition(200, 0, 0) };
        Step(60 * 4);
        Assert.Equal(2, _m.Teleports.Count);
    }

    [Fact]
    public void A_near_pet_of_an_owner_who_hovers_is_caught_up_to_once()
    {
        _m.InAir = true;
        _m.Router = (_, _) => null;
        _m.GroundY = 0;
        _owner = _owner with { Position = new WorldPosition(20, 4, 0) };
        Step(60 * 9);
        Assert.Single(_m.Teleports);
        _m.Pending = 5;
        var asked = _m.Requests.Count;
        Step(60 * 20);
        Assert.Single(_m.Teleports);
        Assert.InRange(_m.Requests.Count - asked, 1, 21);
    }

    // a body seated on something that drives reads as falling the whole way
    [Fact]
    public void An_owner_who_falls_over_level_ground_is_followed_and_one_who_loses_height_is_not()
    {
        _m.InAir = true;
        _m.Air = OwnerAir.Falls;
        _m.Router = (_, _) => null;
        _owner = _owner with { Position = new WorldPosition(100, 500, 0) };
        for (var i = 0; i < 600; i++)
        {
            _owner = _owner with { Position = new WorldPosition(100, 500 - i * 0.05, 0) };
            Step();
        }
        Assert.Empty(_m.Teleports);
        for (var i = 0; i < 60 * 4; i++)
        {
            _owner = _owner with { Position = new WorldPosition(100 + i * 0.2, 470, 0) };
            Step();
        }
        Assert.NotEmpty(_m.Teleports);
    }

    [Fact]
    public void A_way_that_opens_while_no_ground_is_found_is_walked_and_asked_for_once_a_second()
    {
        _m.Router = (_, _) => null;
        _m.Ground = false;
        _m.Pending = 5;   // an answer takes some steps, as in a game
        Step(60 * 12);
        Assert.Empty(_m.Teleports);
        Assert.InRange(_m.Requests.Count, 5, 13);
        _m.Router = (_, b) => new PetRoute([b]);
        _m.Writes.Clear();
        Step(60 * 2);
        Assert.Contains(_m.Writes, w => w.Speed == PetFollower.Run);
    }

    [Fact]
    public void A_stuck_pet_whose_owner_jumps_is_caught_up_as_they_land()
    {
        Step(2);
        Step(60 * 5 - 10);
        _m.InAir = true;
        Step(40);
        Assert.Empty(_m.Teleports);
        _m.InAir = false;
        Step(2);
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_request_that_was_not_taken_is_not_made_every_step()
    {
        _m.Takes = false;
        Step(60);
        Assert.InRange(_m.Requests.Count, 3, 5);
        _m.Takes = true;
        Step(20);
        Assert.Contains(_m.Writes, w => w.Speed == PetFollower.Run);
    }

    [Fact]
    public void A_refused_route_is_asked_again_after_a_wait_not_every_step()
    {
        _m.Router = (_, _) => null;
        Step(60 * 4);
        Assert.InRange(_m.Requests.Count, 3, 5);
        var asked = _m.Requests.Count;
        _owner = _owner with { Position = new WorldPosition(20, 0, 5) };   // the owner walked on: at once
        Step();
        Assert.Equal(asked + 1, _m.Requests.Count);
    }

    [Fact]
    public void A_walk_into_a_wall_still_catches_up_also_for_an_owner_who_keeps_jumping()
    {
        _m.Router = (_, _) => null;
        for (var i = 0; i < 60 * 9 && _m.Teleports.Count == 0; i++)
        {
            _m.InAir = i % 60 < 30;   // half of every second in a jump
            Step();
        }
        Assert.Empty(_m.Teleports);   // 4.5 s on the ground so far
        _m.InAir = false;
        Step(60);
        Assert.Single(_m.Teleports);
        Assert.InRange(_m.Requests.Count, 1, 11);
    }

    [Fact]
    public void A_catch_up_that_settled_is_followed_only_by_a_real_second_stretch_without_a_route()
    {
        _m.Router = (_, _) => null;
        Step(60 * 5 + 5);
        Assert.Single(_m.Teleports);
        _owner = _owner with { Position = new WorldPosition(_owner.Position.X + 20, 0, 0) };   // walked off while it settled
        Step(60 * 4);
        Assert.Single(_m.Teleports);
        Step(60 * 2);
        Assert.Equal(2, _m.Teleports.Count);
    }

    [Theory]
    [InlineData(PetMovementMode.Brain)]
    [InlineData(PetMovementMode.EngineGuard)]
    public void A_brains_or_the_guards_pet_is_neither_moved_nor_halted_while_its_owner_is_in_the_air(PetMovementMode mode)
    {
        _def = _def with { Movement = new PetMovementPolicy { Mode = mode } };
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        _m.InAir = true;
        Fly(600);
        Assert.Empty(_m.Teleports);
        Assert.Empty(_m.Writes);
        _m.InAir = false;
        Step();
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void A_moving_owner_gets_a_new_route_past_two_metres()
    {
        Step(2);
        Assert.Single(_m.Requests);
        _owner = _owner with { Position = new WorldPosition(20, 0, 1) };
        Step();
        Assert.Single(_m.Requests);   // 1 m: the route stands (until RepathSeconds)
        _owner = _owner with { Position = new WorldPosition(20, 0, 5) };
        Step();
        Assert.Equal(2, _m.Requests.Count);
    }

    [Fact]
    public void Stay_holds_with_zero_input_and_asks_for_no_route()
    {
        _pet.Order = PetOrder.Stay;
        Step(5);
        Assert.Empty(_m.Requests);
        Assert.All(_m.Writes, w => Assert.Equal((Vector3.Zero, PetFollower.Stop), w));
    }

    [Fact]
    public void Engine_guard_hands_the_walk_to_the_games_guard()
    {
        _def = _def with { Movement = new PetMovementPolicy { Mode = PetMovementMode.EngineGuard } };
        Step(10);
        Assert.Equal([new EntityId(1)], _m.Guards);
        Assert.Empty(_m.Writes);
        Assert.Empty(_m.Requests);
    }

    // review of dev.32 pets: an EngineGuard pet far from its owner was teleported with no check of the broker's authority, so
    // a pet a rider took (Ridden preempting its lease) was put back beside its owner, rider and all
    [Fact]
    public void An_engine_guard_pet_never_catches_up_without_the_brokers_authority()
    {
        _def = _def with { Movement = new PetMovementPolicy { Mode = PetMovementMode.EngineGuard } };
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };   // past CatchUpDistance 60
        _m.Drive = false;   // a rider's lease preempts the pet's
        Step(10);
        Assert.Empty(_m.Teleports);
        _m.Drive = true;    // the ride ended: the base lease is the winner again
        Step();
        Assert.Single(_m.Teleports);
    }

    [Fact]
    public void Attack_hands_the_body_to_the_AI_once_combat_holds_it_and_ends_with_its_target()
    {
        _pet.Order = PetOrder.Attack;
        _pet.Target = new EntityRef(new EntityId(4000), 9);
        Step(3);
        Assert.Empty(_m.Attacks);   // the PetCombat lease is not the winner yet
        _m.Fight = true;
        Step(3);
        Assert.Equal([new EntityId(4000)], _m.Attacks);
        Assert.Empty(_m.Writes);
        _m.TargetAlive = false;
        Step();
        Assert.True(_f.TargetEnded);
    }

    [Fact]
    public void A_walk_stops_while_an_attack_order_has_no_fight_yet()
    {
        Step(2);
        Assert.Equal(PetFollower.Run, _m.Writes[^1].Speed);
        _pet.Order = PetOrder.Attack;   // it waits for its body: the lease that drives it now stays
        _pet.Target = new EntityRef(new EntityId(4000), 9);
        _m.Writes.Clear();
        Step(3);
        Assert.Equal((Vector3.Zero, PetFollower.Stop), Assert.Single(_m.Writes));
        Assert.Empty(_m.Attacks);
    }

    [Theory]
    [InlineData(PetOrder.Stay)]
    [InlineData(PetOrder.Attack)]
    public void Follow_after_another_order_does_not_walk_the_way_it_had_before(PetOrder between)
    {
        Step(2);
        Assert.True(_m.Writes[^1].Move.X > 0.9f);
        _pet.Order = between;
        _pet.Target = new EntityRef(new EntityId(4000), 9);
        _m.Fight = between == PetOrder.Attack;
        Step(600);
        _owner = _owner with { Position = new WorldPosition(-20, 0, 0) };   // the other way by now
        _m.Fight = false;
        _m.Pending = 10;
        _pet.Order = PetOrder.Follow;
        _m.Writes.Clear();
        Step(5);
        Assert.DoesNotContain(_m.Writes, w => w.Move.X > 0);
        Step(20);
        Assert.True(_m.Writes[^1].Move.X < -0.9f);
    }

    [Fact]
    public void At_most_four_route_requests_are_in_flight()
    {
        _m.Pending = 1000;
        var followers = Enumerable.Range(0, 6).Select(_ => new PetFollower()).ToList();
        foreach (var f in followers) f.Step(_pet, _def, _owner, _m, 0);
        Assert.Equal(PetFollower.MaxInFlight, _m.Requests.Count);
    }

    [Fact]
    public void Only_a_found_walk_only_route_that_reaches_its_target_is_walked()
    {
        QueryPathResult R(QueryPathStatus s, bool reaches, params byte[] moves) =>
            new(s is QueryPathStatus.Found or QueryPathStatus.Partial, null, 1, 1, s, 0, reaches, moves.Select(m => new QueryPathPoint(new WorldPosition(0, 0, 0), m)).ToList(), 1, 1);
        // a point's move is named through kiln.types (keen::ecs::PathMoveType, since 0.2.0-dev.32.16): the kit's, made from
        // the Kiln.Game beside the tests
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Boot();
        bool Walked(QueryPathStatus s, bool reaches, params byte[] moves) => kiln.Run(() => GamePetMover.Accept(R(s, reaches, moves)).Route is not null);
        Assert.True(Walked(QueryPathStatus.Found, true, 0, 0));
        Assert.False(Walked(QueryPathStatus.Found, true));              // code 0 with no points is no route
        Assert.False(Walked(QueryPathStatus.Partial, false, 0, 0));     // never a partial route
        Assert.False(Walked(QueryPathStatus.Found, false, 0, 0));
        Assert.False(Walked(QueryPathStatus.Found, true, 0, 2));        // a jump
        Assert.False(Walked(QueryPathStatus.Found, true, 0, 5));        // a door
        Assert.False(Walked(QueryPathStatus.Found, true, 0, 1));        // flying
    }

    [Fact]
    public void A_spot_needs_ground_everywhere_under_it_a_flat_floor_a_clear_column_and_no_one_on_it()
    {
        PetPlacement.Samples S(double? c, double?[] foot, bool clear = true, int n = 0) => new(c, foot, clear, n);
        Assert.True(PetPlacement.Accept(S(1, [1, 1.2, 0.9, 1.4])));
        Assert.False(PetPlacement.Accept(S(null, [1, 1, 1, 1])));
        Assert.False(PetPlacement.Accept(S(1, [1, null, 1, 1])));
        Assert.False(PetPlacement.Accept(S(1, [1, 1, 1, 1.6])));   // a step of 0.6 m
        Assert.False(PetPlacement.Accept(S(1, [1, 1, 1, 1], clear: false)));
        Assert.False(PetPlacement.Accept(S(1, [1, 1, 1, 1], n: 1)));
    }

    [Fact]
    public void Candidates_go_front_first_and_are_at_most_twenty_four()
    {
        var c = PetPlacement.Candidates(new WorldPosition(0, 0, 0), 2, 4).ToList();
        Assert.Equal(24, c.Count);
        Assert.Equal(new WorldPosition(0, 0, 2), c[0]);
        Assert.All(c, p => Assert.InRange(Math.Sqrt(p.X * p.X + p.Z * p.Z), 1.99, 4.01));
        var anchor = PetPlacement.Candidates(new WorldPosition(5, 0, 5), 0, 3).First();
        Assert.Equal(new WorldPosition(5, 0, 5), anchor);
    }

    // PETS-2 item 3: a brain pet's creature block brain moves it; Kiln writes nothing and only catches a far one up
    [Fact]
    public void A_brain_pet_gets_no_input_from_Kiln_and_is_only_caught_up_when_far_and_not_staying()
    {
        _def = _def with { Movement = new PetMovementPolicy { Mode = PetMovementMode.Brain } };
        Step(30);   // 20 m: a QueryInput pet would walk
        Assert.Empty(_m.Writes);
        Assert.Empty(_m.Requests);
        Assert.Empty(_m.Teleports);
        _owner = _owner with { Position = new WorldPosition(100, 0, 0) };
        _pet.Order = PetOrder.Stay;
        Step(5);
        Assert.Empty(_m.Teleports);   // staying: never moved by Kiln
        _pet.Order = PetOrder.Follow;
        Step();
        Assert.Single(_m.Teleports);
        _m.Writes.Clear();
        Step(60);
        Assert.Single(_m.Teleports);
        Assert.All(_m.Writes, w => Assert.Equal(PetFollower.Stop, w.Speed));   // only the settle's halt after the catch-up
        _pet.Order = PetOrder.Attack;
        _pet.Target = new EntityRef(new EntityId(5000), 1);
        _m.TargetAlive = false;
        Step();
        Assert.True(_f.TargetEnded);
        Assert.Empty(_m.Attacks);
    }
}

public sealed class RosterFollowTests : IDisposable
{
    private readonly RosterTests _t = new();
    private readonly FakeMover _m = new();

    public RosterFollowTests()
    {
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, new PetClearanceProfile(1, 2));
        _t.Roster.Mover = _m;
        _t.Roster.TargetCheck = (_, _) => null;
    }

    public void Dispose()
    {
        PetClearance.ResetForTests();
        _t.Dispose();
    }

    [Fact]
    public void A_live_pets_follower_runs_each_step_and_an_ended_target_puts_it_back_on_follow()
    {
        var p = _t.Summoned(_t.A);
        foreach (var (id, b) in _t.World.Bodies) _m.At[id] = b.Position;
        _t.Step(3);
        Assert.NotEmpty(_m.Writes);
        var target = new EntityRef(new EntityId(4321), 5);
        var r = _t.Run(_t.Roster.Submit(new PetRoster.Op { Kind = PetRoster.Kind.Command, OperationId = Guid.NewGuid(), OwnerKey = _t.A, Who = _t.Who(_t.A), Pet = p.Id, Order = PetOrder.Attack, Target = target, Payload = "attack" }));
        Assert.True(r.Ok, r.Reason);
        _t.Names();
        _m.Fight = true;
        _t.Step(2);
        Assert.Contains(new EntityId(4321), _m.Attacks);
        _m.TargetAlive = false;
        _t.Step();
        Assert.Equal(PetOrder.Follow, _t.Roster.Get(p.Id)!.RequestedOrder);
        Assert.Equal(["CommandChanged"], _t.Names());
        Assert.Contains(_t.World.Orders, o => o.Order == PetOrder.Follow);
    }
}

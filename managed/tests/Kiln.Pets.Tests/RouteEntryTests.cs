// SPDX-License-Identifier: MIT
// A route answers some steps after it was asked for, and the pet walked on meanwhile: it goes on from where it is, not back
// to the route's start. Never farther along than it walked, never across a wall or onto another floor, never past a corner
// it did not walk.
using System.Numerics;
using Kiln;
using Xunit;

namespace Kiln.PetsTests;

public sealed class RouteEntryTests : IDisposable
{
    private readonly FakeMover _m = new();
    private readonly PetBody _body = new(new EntityRef(new EntityId(3000), 1), 1, 1);
    private readonly PetRecord _pet;
    private readonly PetFollower _f = new();
    private readonly PetDefinition _def = new() { Id = "mod-a:wolf", Creature = "game:enemy_wildbeast_wolf" };
    private PetOwner _owner = new(new CharacterKey(1, Guid.NewGuid()), new EntityRef(new EntityId(1), 1), new WorldPosition(20, 0, 0), 10, 1);
    private double _now, _rate = 20, _pace = 12;

    public RouteEntryTests()
    {
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
        PetClearance.SetForTests("game:enemy_wildbeast_wolf", 1, new PetClearanceProfile(1, 2));
        _pet = new PetRecord { Id = new PetId(Guid.NewGuid()), Body = _body, Presence = PetPresence.Live, Life = PetLife.Ready };
        Body = At(0, 0);
    }

    public void Dispose()
    {
        PetClearance.ResetForTests();
        PetFollower.ResetForTests();
    }

    private static WorldPosition At(double x, double z, double y = 0) => new(x, y, z);

    private WorldPosition Body
    {
        get => _m.At[3000];
        set => _m.At[3000] = value;
    }

    private void OwnerAt(WorldPosition p) => _owner = _owner with { Position = p };

    private void Step()
    {
        _f.Step(_pet, _def, _owner, _m, _now);
        _now += 1 / _rate;
    }

    // one step and the body moved by the input it holds
    private void Walk()
    {
        Step();
        if (_m.Writes.Count == 0 || _m.Writes[^1].Speed == PetFollower.Stop) return;
        var (move, _) = _m.Writes[^1];
        var d = _pace / _rate;
        Body = At(Body.X + move.X * d, Body.Z + move.Z * d, Body.Y);
    }

    // a request from where the body is, answered once the body has been at each of the places in turn: the heading then
    private Vector3 AnsweredAfter(params WorldPosition[] places)
    {
        _m.Pending = places.Length - 1;
        Step();
        foreach (var p in places)
        {
            Body = p;
            Step();
        }
        return _m.Writes[^1].Move;
    }

    private void Route(params WorldPosition[] points)
    {
        _m.Router = (_, _) => new PetRoute(points);
        OwnerAt(points[^1]);
    }

    // what is left of a fixed way from where the request was made: what a path search around walls answers
    private static Func<WorldPosition, WorldPosition, PetRoute?> RestOf(params WorldPosition[] way) => (from, _) =>
    {
        var leg = Enumerable.Range(0, way.Length - 1).MinBy(i =>
        {
            WorldPosition a = way[i], b = way[i + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            var t = Math.Clamp(((from.X - a.X) * dx + (from.Y - a.Y) * dy + (from.Z - a.Z) * dz) / (dx * dx + dy * dy + dz * dz), 0, 1);
            return from.DistanceTo(new WorldPosition(a.X + t * dx, a.Y + t * dy, a.Z + t * dz));
        });
        return new PetRoute([from, .. way.Skip(leg + 1)]);
    };

    // how a path search gives a straight way: its two ends, its end and one point between, or a point each half metre
    private static Func<WorldPosition, WorldPosition, PetRoute?> Straight(string shape) => (a, b) =>
    {
        WorldPosition Part(double t) => new(a.X + (b.X - a.X) * t, a.Y, a.Z + (b.Z - a.Z) * t);
        var parts = Math.Max(1, (int)(a.DistanceTo(b) / 0.5));
        return new PetRoute(shape switch
        {
            "ends" => [a, b],
            "middle" => [Part(0.5), b],
            _ => Enumerable.Range(0, parts + 1).Select(i => Part((double)i / parts)).ToList(),
        });
    };

    public static TheoryData<int, int, double, string> StraightWays()
    {
        var data = new TheoryData<int, int, double, string>();
        foreach (var late in new[] { 1, 3, 10 })
            foreach (var rate in new[] { 20, 60 })
                foreach (var pace in new[] { 7.5, 12 })
                    foreach (var shape in new[] { "ends", "middle", "dense" })
                        data.Add(late, rate, pace, shape);
        return data;
    }

    [Theory]
    [MemberData(nameof(StraightWays))]
    public void On_a_straight_way_late_routes_never_turn_the_pet_back(int late, int rate, double pace, string shape)
    {
        (_rate, _pace, _m.Pending) = (rate, pace, late - 1);
        _m.Router = Straight(shape);
        var goal = At(36, 27);   // 45 m
        OwnerAt(goal);
        for (var i = 0; i < late; i++) Walk();   // standing until the first route
        var last = Body.DistanceTo(goal);
        for (var i = 0; i < rate * 5 / 2; i++)
        {
            Walk();
            var now = Body.DistanceTo(goal);
            Assert.True(now <= last + 1e-3, $"step {i}: {last:F2} m from the goal, then {now:F2} m");
            last = now;
        }
        Assert.InRange(45 - last, pace * 2.5 - 2 * pace / rate, 45);
    }

    // as War Horse's run: the owner goes straight on at the pet's pace, so a new route is asked for all the time
    [Theory]
    [MemberData(nameof(StraightWays))]
    public void Behind_an_owner_who_walks_on_the_pet_covers_the_ground_its_pace_gives(int late, int rate, double pace, string shape)
    {
        (_rate, _pace, _m.Pending) = (rate, pace, late - 1);
        _m.Router = Straight(shape);
        OwnerAt(At(16, 12));   // 20 m ahead
        void Ride()
        {
            Walk();
            OwnerAt(At(_owner.Position.X + 0.8 * pace / rate, _owner.Position.Z + 0.6 * pace / rate));
        }
        for (var i = 0; i < late; i++) Ride();
        var start = Body;
        var done = 0.0;
        for (var i = 0; i < rate * 5 / 2; i++)
        {
            Ride();
            var along = 0.8 * Body.X + 0.6 * Body.Z;
            Assert.True(along >= done - 1e-3, $"step {i}: back from {done:F2} m to {along:F2} m");
            done = along;
        }
        Assert.InRange(start.DistanceTo(Body), pace * 2.5 * 0.95, pace * 2.5 + 1);
    }

    // so close behind that the answer's whole route is behind the pet when it comes: it waits, it does not go back
    [Theory]
    [InlineData(3, 12)]
    [InlineData(10, 7.5)]
    [InlineData(10, 12)]
    public void A_route_the_pet_has_walked_past_is_not_walked_back_to(int late, double pace)
    {
        (_pace, _m.Pending) = (pace, late - 1);
        _m.Router = Straight("ends");
        OwnerAt(At(4.5, 0));
        var done = 0.0;
        for (var i = 0; i < 100; i++)
        {
            Walk();
            OwnerAt(At(_owner.Position.X + pace / _rate, 0));
            Assert.True(Body.X >= done - 1e-3, $"step {i}: back from {done:F2} m to {Body.X:F2} m");
            done = Body.X;
        }
        Assert.True(done > 10);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public void After_the_owner_turned_round_the_new_route_is_followed_at_once(int late)
    {
        _m.Pending = late - 1;
        _m.Router = Straight("ends");
        OwnerAt(At(30, 0));
        for (var i = 0; i < 20; i++) Walk();
        OwnerAt(At(-30, 0));   // a request for the old place is under way or just answered
        var turned = -1;
        for (var i = 0; i < 40; i++)
        {
            var x = Body.X;
            Walk();
            if (Body.X < x - 1e-3) turned = turned < 0 ? i : turned;
            else Assert.True(turned < 0, $"step {i}: stopped or went east again after turning at step {turned}");
        }
        Assert.InRange(turned, 0, 2 * late + 1);
    }

    [Theory]
    [InlineData(1, 20, 7.5)]
    [InlineData(3, 60, 12)]
    [InlineData(10, 20, 12)]   // 6 m late: a whole leg of the way
    public void A_hairpin_behind_a_thin_wall_is_walked_to_its_end(int late, int rate, double pace)
    {
        (_rate, _pace, _m.Pending) = (rate, pace, late - 1);
        _m.Router = RestOf(At(0, 0), At(6, 0), At(6, 0.8), At(-8, 0.8));
        OwnerAt(At(-8, 0.8));
        var far = 0.0;
        for (var i = 0; i < rate * 10 && Body.DistanceTo(_owner.Position) > 3; i++)
        {
            Walk();
            far = Math.Max(far, Body.X);
            Assert.True(Body.Z < 0.6 || far >= 5.4, $"step {i}: through the wall at x {Body.X:F2}");
        }
        Assert.True(Body.DistanceTo(_owner.Position) <= 3, $"not there: {Body}");
        Assert.Empty(_m.Teleports);
    }

    [Fact]
    public void The_nearest_piece_is_not_taken_when_it_is_farther_along_than_the_pet_walked()
    {
        Route(At(0, 0), At(6, 0), At(6, 0.8), At(-8, 0.8));
        var heading = AnsweredAfter(At(2, 0.45));   // nearer the way back than the way out
        Assert.True(heading.X > 0.9f, $"{heading}");
    }

    [Fact]
    public void A_piece_on_another_floor_is_not_taken()
    {
        Route(At(0, 0), At(1, 0), At(2, 0, 3), At(8, 0, 3));
        var heading = AnsweredAfter(At(2, 0), At(4, 0));   // under the upper floor
        Assert.Equal(Vector3.Zero, heading);   // not along it, not back either
        Step();
        Assert.Equal(At(4, 0), _m.Requests[^1].From);
    }

    [Fact]
    public void Of_two_floors_that_are_both_near_the_one_the_pet_stands_on_is_taken()
    {
        // up, a landing and back over the way up; the body stands a little beside the lower piece
        WorldPosition[] way = [At(0, 0), At(3, 0, 1.2), At(3, 0.6, 1.4), At(-6, 0.6, 1.4)];
        Assert.Equal(1, PetFollower.Entry(way, At(0, 0), At(1.5, 0.35, 0.6), 6));
        Assert.Equal(3, PetFollower.Entry(way, At(0, 0), At(1.5, 0.35, 1.4), 6));
    }

    [Fact]
    public void Up_the_stairs_the_route_goes_on_from_the_upper_floor()
    {
        Route(At(0, 0), At(1, 0), At(2, 0, 3), At(8, 0, 3));
        var heading = AnsweredAfter(At(1, 0), At(2, 0, 3), At(4, 0, 3));
        Assert.True(heading.X > 0.9f, $"{heading}");
    }

    [Fact]
    public void A_corner_not_walked_yet_is_not_cut()
    {
        Route(At(0, 0), At(6, 0), At(6, 8));
        var heading = AnsweredAfter(At(4, 0));
        Assert.True(heading.X > 0.999f, $"{heading}");
    }

    [Fact]
    public void A_corner_walked_meanwhile_is_not_walked_back_to()
    {
        Route(At(0, 0), At(6, 0), At(6, 8));
        var heading = AnsweredAfter(At(3, 0), At(6, 0), At(6, 2));
        Assert.True(heading.Z > 0.999f, $"{heading}");
    }

    [Fact]
    public void Off_the_route_the_pet_goes_to_its_start_when_that_is_nearer_the_owner()
    {
        Route(At(0, 0), At(-20, 0));
        var heading = AnsweredAfter(At(3, 3));
        Assert.True(heading.X < 0 && heading.Z < 0, $"{heading}");
    }

    [Fact]
    public void Off_the_route_the_pet_does_not_go_back_to_its_start_but_asks_again()
    {
        Route(At(0, 0), At(20, 0));
        Assert.Equal(Vector3.Zero, AnsweredAfter(At(1.5, 1.5), At(3, 3)));
        Step();
        Assert.Equal(At(3, 3), _m.Requests[^1].From);
        Assert.Equal(2, _m.Requests.Count);
    }

    // a path search on a grid: a straight and a diagonal leg, and which comes first changes from one answer to the next
    private static Func<WorldPosition, WorldPosition, PetRoute?> Grid()
    {
        var n = 0;
        return (a, b) =>
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, d = Math.Min(Math.Abs(dx), Math.Abs(dz));
            var diagonal = At(Math.CopySign(d, dx), Math.CopySign(d, dz));
            return new PetRoute([a, n++ % 2 == 0 ? At(a.X + diagonal.X, a.Z + diagonal.Z) : At(b.X - diagonal.X, b.Z - diagonal.Z), b]);
        };
    }

    [Theory]
    [InlineData(4, 20, 12)]   // War Horse's: about 4 steps late
    [InlineData(6, 20, 7.5)]
    [InlineData(10, 20, 12)]
    [InlineData(12, 60, 12)]
    public void A_new_route_with_another_first_leg_never_turns_the_pet_back(int late, int rate, double pace)
    {
        (_rate, _pace, _m.Pending) = (rate, pace, late - 1);
        _m.Router = Grid();
        OwnerAt(At(18, 9));
        var start = Body;
        for (var i = 0; i < rate * 5; i++)
        {
            var before = Body.DistanceTo(_owner.Position);
            Walk();
            Assert.True(Body.DistanceTo(_owner.Position) <= before + 1e-3, $"step {i}: {before:F2} m from the owner, then {Body.DistanceTo(_owner.Position):F2} m");
            OwnerAt(At(_owner.Position.X + 0.9 * pace / rate, _owner.Position.Z + 0.43 * pace / rate));
        }
        // the grid's way is up to 8 % longer than the straight one; each stand is one answer long
        Assert.True(start.DistanceTo(Body) >= pace * 5 * 0.7, $"{start.DistanceTo(Body):F1} m");
    }

    // the step times of War Horse's records (warhorse/out/hud/runs/f and g, coming.csv) from the horse's first step on, in
    // 1/60 s; the call puts it 22 m away, the player stands
    private static readonly int[] RunF = [3, 4, 4, 3, 4, 3, 4, 4, 3, 2, 3, 3, 3, 4, 3, 3, 3, 4, 3, 3, 3, 3, 3, 3, 3, 2, 4, 3, 3, 2, 3, 2, 3, 3, 3, 3, 3, 4, 3, 3, 3, 3, 3, 3, 3, 4, 3, 3];
    private static readonly int[] RunG = [3, 3, 4, 3, 3, 4, 3, 3, 3, 3, 3, 4, 3, 2, 3, 3, 3, 3, 2, 3, 3, 2, 3, 3, 3, 2, 3, 3, 2, 3, 2, 3, 2, 3, 2, 3, 3, 3, 3, 5, 5, 6, 5, 5, 7, 5, 4, 4];

    [Theory]
    [InlineData(false, 7.5, 3)]
    [InlineData(false, 7.5, 4)]
    [InlineData(false, 7.5, 5)]
    [InlineData(true, 12, 3)]
    [InlineData(true, 12, 4)]
    [InlineData(true, 12, 5)]
    public void War_Horses_runs_go_forward_all_the_way(bool g, double pace, int late)
    {
        (_pace, _m.Pending) = (pace, late - 1);
        _m.Router = Grid();
        OwnerAt(At(18.02, 12.62));
        double time = 0, arrived = double.NaN, nearest = Body.DistanceTo(_owner.Position);
        var steps = g ? RunG : RunF;
        for (var i = 0; i < 200 && double.IsNaN(arrived); i++)
        {
            _rate = 60.0 / steps[i % steps.Length];
            Walk();
            time += 1 / _rate;
            var now = Body.DistanceTo(_owner.Position);
            // across to a corner beside it may be a few centimetres; the records show 0.8 to 1.8 m each time
            Assert.True(now <= nearest + 0.1, $"step {i}: it was {nearest:F2} m from the player, then {now:F2} m");
            nearest = Math.Min(nearest, now);
            if (now <= 3) arrived = time;
        }
        // 19 m, the grid's way 8 % longer, the first answer, and at most one stand
        Assert.InRange(arrived, 0, 19 * 1.09 / pace + 2 * late / 20.0 + 0.2);
    }

    [Fact]
    public void Two_answers_in_a_row_at_most_are_not_taken()
    {
        // pushed on at every step, so no answer's route is ever beside the pet: it does not stand and ask without end
        _m.Router = (a, b) => new PetRoute([a, b]);
        _m.Pending = 3;
        OwnerAt(At(40, 0));
        int taken = 0, stood = 0, longest = 0;
        for (var i = 0; i < 60; i++)
        {
            Step();
            if (_m.Writes[^1].Speed != PetFollower.Stop) (taken, stood) = (taken + 1, 0);
            else longest = Math.Max(longest, ++stood);
            Body = At(Body.X, Body.Z + 0.6);
        }
        Assert.True(taken > 0);
        Assert.True(longest <= 3 * 5, $"stood {longest} steps");
    }

    [Fact]
    public void Shaking_against_a_wall_is_no_way_walked()
    {
        // the way round the end of a thin wall; the body shakes in place, nearer the piece behind the wall
        Route(At(0, 0), At(3, 0), At(3, 0.8), At(-8, 0.8));
        var heading = AnsweredAfter([.. Enumerable.Range(0, 60).Select(i => At(0.3 + 0.1 * (i % 2), 0.45))]);
        Assert.True(heading.X > 0.9f, $"{heading}");
    }

    [Fact]
    public void A_pet_put_elsewhere_while_a_request_is_under_way_asks_again_from_there()
    {
        _m.Router = Straight("ends");
        _m.Pending = 3;
        OwnerAt(At(40, 0));
        Step();
        Step();
        Body = At(18, 12.6);   // 22 m, as War Horse's call does
        Step();
        Assert.Equal(2, _m.Requests.Count);
        Assert.Equal(At(18, 12.6), _m.Requests[^1].From);
        for (var i = 0; i < 4; i++) Step();
        Assert.True(_m.Writes[^1].Move.X > 0.8f, $"{_m.Writes[^1].Move}");
    }

    [Fact]
    public void Past_the_routes_end_the_pet_goes_back_to_it_when_the_owner_went_that_way()
    {
        Route(At(4, 0));
        OwnerAt(At(20, 0));
        _m.Pending = 2;
        Step();
        Body = At(3, 0);
        Step();
        Body = At(6, 0);
        OwnerAt(At(-3, 0));
        Step();
        Step();
        Assert.True(_m.Writes[^1].Move.X < -0.9f, $"{_m.Writes[^1].Move}");
        Assert.Single(_m.Requests);
    }

    [Fact]
    public void Beside_an_earlier_piece_the_route_is_not_past_its_end()
    {
        // out, across and back: the last piece ends beside the first one
        WorldPosition[] way = [At(0, 0), At(3, 0), At(3, 1.2), At(2, 1.2)];
        Assert.Equal(1, PetFollower.Entry(way, At(0, 0), At(1, 0), 6));
        Assert.Equal(4, PetFollower.Entry(way, At(0, 0), At(1, 1.2), 6));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    public void A_pet_held_by_a_wall_is_caught_up_in_its_stuck_time_however_late_the_routes_are(int late)
    {
        _m.Pending = late - 1;
        _m.Router = Grid();
        OwnerAt(At(18, 9));
        for (var i = 0; i < (int)(_rate * 6) && _m.Teleports.Count == 0; i++)
        {
            Step();
            Body = At(0.1 * (i % 2), 0);
        }
        Assert.Single(_m.Teleports);
        Assert.InRange(_now, 5, 5.8);
    }

    [Fact]
    public void A_route_the_other_way_is_followed_without_first_going_back_to_its_start()
    {
        Route(At(0, 0), At(-20, 0));
        var heading = AnsweredAfter(At(-3, 0));
        Assert.True(heading.X < -0.9f, $"{heading}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void First_points_at_the_bodys_place_are_passed_over(double walked)
    {
        Route(At(0, 0), At(0, 0), At(20, 0));
        var heading = AnsweredAfter(At(walked, 0));
        Assert.True(heading.X > 0.9f, $"{heading}");
    }

    [Fact]
    public void Beside_the_start_of_a_route_to_the_side_the_pet_does_not_step_back_to_it()
    {
        Route(At(0, 0), At(0, 20));
        var heading = AnsweredAfter(At(1.2, 0));
        Assert.True(heading.Z > 0.99f, $"{heading}");
    }

    [Fact]
    public void A_route_of_one_point_is_walked_to()
    {
        Route(At(20, 0));
        var heading = AnsweredAfter(At(3, 0));
        Assert.True(heading.X > 0.9f, $"{heading}");
    }

    [Fact]
    public void A_route_of_one_point_walked_past_is_dropped_and_asked_again()
    {
        Route(At(4, 0));
        OwnerAt(At(20, 0));
        AnsweredAfter(At(3, 0), At(6, 0));
        Assert.Equal(PetFollower.Stop, _m.Writes[^1].Speed);
        Step();
        Assert.Equal(2, _m.Requests.Count);
    }
}

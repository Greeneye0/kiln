// SPDX-License-Identifier: MIT
// The rules of CreatureRef.MoveAlong (kiln#511) on a small world: one creature that is put where a test wants it.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class MovingTests
{
    private sealed class Game : IMoveGame
    {
        public long NowMs { get; set; } = 1000;
        public MoveBody? Body = new(true, false, false, false, EnemyState.Idle, EntityId.None, EntityId.None);
        public readonly Dictionary<uint, WorldPosition> At = new() { [E.Value] = new(0, 0, 0) };
        public MoveLease State = new(MoveLeaseState.Active, 1);
        public bool Refuse, NoWaypoint, Clear = true, CalmWorks = true;
        public double Keeps = 3;
        public int Leases, Released, Calms;
        public uint LastWaypoint = 5000;
        public readonly List<string> Log = [];

        public MoveBody? Read(EntityId e) => e.Equals(E) || e.Value == 2000 ? Body : null;
        public bool IsPlayer(EntityId e) => e.Value == 1;
        public WorldPosition? Position(EntityId e) => At.TryGetValue(e.Value, out var p) ? p : null;
        public ulong Acquire(CreatureMove m, out string? why) { why = Refuse ? "another mod moves it" : null; return Refuse ? 0 : (ulong)++Leases; }
        public MoveLease Lease(CreatureMove m) => State;
        public void Release(CreatureMove m) => Released++;
        public EntityId SpawnWaypoint(WorldPosition at)
        {
            if (NoWaypoint) return EntityId.None;
            At[++LastWaypoint] = at;
            return new EntityId(LastWaypoint);
        }
        public void Destroy(EntityId w) { At.Remove(w.Value); Log.Add($"destroy {w.Value}"); }
        public void Guard(EntityId e, EntityId t) => Log.Add($"guard {t.Value}");
        public void StopGuard(EntityId e, EntityId t) => Log.Add($"stop {t.Value}");
        public void SetHome(CreatureMove m, WorldPosition h) => Log.Add($"home {h.X}");
        public double GuardDistance(EntityId e) => Keeps;
        public bool ClearLine(WorldPosition a, WorldPosition b) => Clear;
        public bool Calm(CreatureMove m) { Calms++; return CalmWorks; }
        public void Attack(CreatureMove m, EntityId t) => Log.Add($"attack {t.Value}");

        public void Put(double x, double y = 0) => At[E.Value] = new(x, y, 0);
    }

    private static readonly EntityId E = new(2000);
    private static readonly Creatures.OwnerKey Mod = Creatures.OwnerKey.Named("moving-tests");
    private readonly Game _g = new();
    private readonly Moves _moves;
    public MovingTests() => _moves = new Moves(_g);

    private static WorldPosition P(double x) => new(x, 0, 0);
    private MoveAlongResult Try(MoveAlongOptions? o = null, params double[] xs) => _moves.Begin(E, xs.Select(P).ToList(), o ?? MoveAlongOptions.Default, Mod);
    private CreatureMove Go(MoveAlongOptions? o = null, params double[] xs)
    {
        var r = Try(o, xs);
        Assert.True(r.Ok, r.Reason);
        return r.Move!;
    }
    private void Pass(double seconds) { _g.NowMs += (long)(seconds * 1000); _moves.Step(); }
    private static MoveEnd EndOf(CreatureMove m) { Assert.True(m.Ended); return m.Completion.Result; }

    [Fact]
    public void It_goes_from_point_to_point_and_lives_at_the_last_one()
    {
        var m = Go(null, 20, 40);
        Pass(0.1);
        Assert.Equal(["guard 5001"], _g.Log);
        _g.Put(19);
        Pass(3);
        Assert.Equal(1, m.Next);
        Assert.False(m.Ended);
        _g.Put(39);
        Pass(3);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
        Assert.Equal(["guard 5001", "destroy 5001", "guard 5002", "destroy 5002", "stop 5002", "stop 5001", "home 40"], _g.Log);
        Assert.Equal((1, 0), (_g.Released, _moves.Count));
    }

    [Fact]
    public void A_guard_that_stands_its_distance_short_has_arrived_only_while_it_guards_the_waypoint()
    {
        var m = Go(null, 20);
        _g.Put(15.5);  // 4.5 m short: 3 x 1.2 + 1 = 4.6
        Pass(0.1);
        Assert.False(m.Ended);
        _g.Body = _g.Body!.Value with { State = EnemyState.Guard, Guard = new EntityId(5001) };
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Fact]
    public void A_point_a_floor_above_is_not_reached_from_below()
    {
        var m = Go(null, 20);
        _g.Put(20, y: 4.5);
        Pass(0.1);
        Assert.False(m.Ended);
        _g.Put(20, y: 3.5);
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Fact]
    public void With_NeedsClearLine_a_wall_in_between_keeps_it_going()
    {
        var m = Go(new() { NeedsClearLine = true }, 20);
        _g.Clear = false;
        _g.Put(19);
        Pass(0.1);
        Assert.False(m.Ended);
        _g.Clear = true;
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Fact]
    public void No_progress_is_stuck_and_a_fight_stops_that_clock()
    {
        var m = Go(null, 50);
        Pass(14);
        _g.Put(2);  // nearer: the clock begins again
        Pass(0.5);
        Pass(14);
        Assert.False(m.Ended);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat };
        Pass(60);
        Assert.False(m.Ended);
        _g.Body = _g.Body!.Value with { State = EnemyState.Idle };
        Pass(14);
        Assert.False(m.Ended);
        Pass(1.1);
        Assert.Equal(MoveEnd.Stuck, EndOf(m));
        Assert.DoesNotContain(_g.Log, l => l.StartsWith("home", StringComparison.Ordinal));
    }

    [Fact]
    public void The_time_limit_ends_it_also_in_a_fight()
    {
        var m = Go(new() { TimeLimit = TimeSpan.FromSeconds(10) }, 50);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat };
        Pass(9);
        Assert.False(m.Ended);
        Pass(1);
        Assert.Equal(MoveEnd.TimedOut, EndOf(m));
    }

    [Fact]
    public void An_order_the_game_dropped_is_sent_again_every_three_seconds()
    {
        Go(null, 50);
        Pass(0.1);
        Pass(1);
        Assert.Single(_g.Log);
        Pass(2);
        Assert.Equal(["guard 5001", "guard 5001"], _g.Log);
        _g.Body = _g.Body!.Value with { State = EnemyState.Guard, Guard = new EntityId(5001) };
        Pass(5);
        Assert.Equal(2, _g.Log.Count);
    }

    [Fact]
    public void Nothing_is_sent_without_the_lease_and_a_ride_stops_the_clock()
    {
        _g.State = new(MoveLeaseState.Pending);
        var m = Go(null, 50);
        Pass(30);
        Assert.Empty(_g.Log);
        _g.State = new(MoveLeaseState.Active, 1);
        Pass(0.1);
        _g.State = new(MoveLeaseState.Preempted, 2);
        Pass(60);
        _g.State = new(MoveLeaseState.Active, 3);
        Pass(0.1);
        Assert.Equal(["guard 5001", "guard 5001"], _g.Log);  // again after the ride
        Assert.False(m.Ended);
    }

    [Fact]
    public void A_ride_that_came_and_went_between_two_steps_still_gets_the_order_sent_again()
    {
        Go(null, 50);
        Pass(0.1);
        _g.State = new(MoveLeaseState.Active, 3);
        Pass(0.1);
        Assert.Equal(["guard 5001", "guard 5001"], _g.Log);
    }

    [Fact]
    public void How_the_lease_ends_says_how_the_move_ended()
    {
        foreach (var (lease, end) in new[]
                 {
                     (new MoveLease(MoveLeaseState.Ended, BodyGone: true), MoveEnd.Gone),
                     (new MoveLease(MoveLeaseState.Ended, WorldEnded: true), MoveEnd.Cancelled),
                     (new MoveLease(MoveLeaseState.Ended), MoveEnd.Stuck),
                 })
        {
            _g.State = new(MoveLeaseState.Active, 1);
            var m = Go(null, 50);
            _g.Log.Clear();
            _g.State = lease;
            Pass(0.1);
            Assert.Equal(end, EndOf(m));
            Assert.All(_g.Log, l => Assert.StartsWith("destroy", l, StringComparison.Ordinal));  // no order without the lease
        }
    }

    [Fact]
    public void A_dead_creature_is_gone_and_one_tamed_on_the_way_is_let_go()
    {
        var m = Go(null, 50);
        _g.Body = _g.Body!.Value with { Dead = true };
        Pass(0.1);
        Assert.Equal(MoveEnd.Gone, EndOf(m));
        _g.Body = _g.Body!.Value with { Dead = false };
        m = Go(null, 50);
        _g.Body = _g.Body!.Value with { Ally = true };
        Pass(0.1);
        Assert.Equal(MoveEnd.Cancelled, EndOf(m));
    }

    [Fact]
    public void A_lost_waypoint_is_placed_again_three_times()
    {
        var m = Go(null, 50);
        for (var i = 1; i <= 3; i++)
        {
            _g.At.Remove(_g.LastWaypoint);
            Pass(3);
            Assert.False(m.Ended);
            Assert.Equal(5001u + (uint)i, m.Waypoint.Value);
        }
        _g.At.Remove(_g.LastWaypoint);
        Pass(3);
        Assert.Equal(MoveEnd.Stuck, EndOf(m));
    }

    [Fact]
    public void Another_entity_with_the_waypoints_id_is_never_destroyed()
    {
        var m = Go(null, 50);
        _g.At[5001] = P(300);
        Assert.True(_moves.Cancel(m));
        Assert.DoesNotContain("destroy 5001", _g.Log);
    }

    [Fact]
    public void Whom_it_guarded_gets_it_back_also_over_a_second_move()
    {
        _g.At[77] = P(-5);
        _g.Body = _g.Body!.Value with { Guard = new EntityId(77) };
        var first = Go(null, 50);
        _g.Body = _g.Body!.Value with { Guard = new EntityId(5001) };
        var second = Go(null, 60);
        Assert.Equal(MoveEnd.Cancelled, EndOf(first));
        Assert.DoesNotContain("guard 77", _g.Log);
        Assert.Equal(1, _moves.Count);
        _g.Put(60);
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(second));
        Assert.Contains("guard 77", _g.Log);
        Assert.DoesNotContain(_g.Log, l => l.StartsWith("home", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(MoveFights.OnTheWay, false, false)]
    [InlineData(MoveFights.Drop, true, false)]
    [InlineData(MoveFights.Resume, true, true)]
    public void What_it_does_with_its_fight(MoveFights fights, bool calmed, bool goesBack)
    {
        _g.At[1] = P(5);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat, Target = new EntityId(1) };
        var m = Go(new() { Fights = fights }, 20);
        Pass(0.1);
        Assert.Equal(calmed, _g.Calms > 0);
        _g.Body = _g.Body!.Value with { State = EnemyState.Idle, Target = EntityId.None };
        _g.Put(20);
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
        Assert.Equal(goesBack, _g.Log.Contains("attack 1"));
    }

    [Fact]
    public void A_target_that_left_is_not_gone_back_to_and_one_cut_short_does_not_attack()
    {
        _g.At[1] = P(5);
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        _moves.Cancel(Go(new() { Fights = MoveFights.Resume }, 20));
        Go(new() { Fights = MoveFights.Resume }, 20);
        _g.At.Remove(1);
        _g.Put(20);
        Pass(0.1);
        Assert.DoesNotContain("attack 1", _g.Log);
    }

    [Fact]
    public void A_fight_that_cannot_be_dropped_ends_the_move()
    {
        _g.CalmWorks = false;
        var m = Go(new() { Fights = MoveFights.Drop }, 20);
        Pass(0.1);
        Assert.Equal(MoveEnd.Stuck, EndOf(m));
    }

    [Fact]
    public void Who_cannot_be_moved_is_refused_with_a_reason_and_nothing_is_left_behind()
    {
        void Refused(string word, MoveAlongResult r)
        {
            Assert.False(r.Ok);
            Assert.Null(r.Move);
            Assert.Contains(word, r.Reason);
        }
        var usual = _g.Body!.Value;
        Refused("player", _moves.Begin(new EntityId(1), [P(1)], MoveAlongOptions.Default, Mod));
        Refused("no such", _moves.Begin(new EntityId(9999), [P(1)], MoveAlongOptions.Default, Mod));
        _g.Body = usual with { Ai = false };
        Refused("enemy AI", Try(null, 5));
        _g.Body = usual with { Boss = true };
        Refused("boss", Try(null, 5));
        _g.Body = usual with { Dead = true };
        Refused("dead", Try(null, 5));
        _g.Body = usual with { Ally = true };
        Refused("ally", Try(null, 5));
        _moves.Cancel(Go(new() { Allies = true }, 5));
        _g.Body = usual;
        _g.Refuse = true;
        Refused("another mod", Try(null, 5));
        _g.Refuse = false;
        var before = _g.Released;
        _g.NoWaypoint = true;
        Refused("waypoint", Try(null, 5));
        Assert.Equal(before + 1, _g.Released);
        Assert.Equal(0, _moves.Count);
    }

    [Fact]
    public void Numbers_out_of_range_throw()
    {
        Assert.Throws<ArgumentException>(() => Try());
        Assert.Throws<ArgumentException>(() => Try(null, new double[17]));
        Assert.Throws<ArgumentException>(() => Try(null, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Try(new() { Arrive = 0.4 }, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Try(new() { Arrive = double.NaN }, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Try(new() { StuckAfter = TimeSpan.FromSeconds(1) }, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Try(new() { TimeLimit = TimeSpan.FromHours(2) }, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Try(new() { Fights = (MoveFights)9 }, 5));
        Assert.Equal(0, _g.Leases);
    }

    [Fact]
    public void The_end_of_the_world_ends_every_move_and_a_second_cancel_says_no()
    {
        var m = Go(null, 50);
        _moves.Drop(null);
        Assert.Equal(MoveEnd.Cancelled, EndOf(m));
        Assert.False(_moves.Cancel(m));
        Assert.Equal((1, 0), (_g.Released, _moves.Count));
    }

    [Fact]
    public void Code_that_waits_for_the_end_may_start_the_next_move_at_once()
    {
        CreatureMove? next = null;
        var m = Go(null, 20);
        m.Completion.ContinueWith(_ => next = Try(null, 40).Move, TaskContinuationOptions.ExecuteSynchronously);
        _g.Put(20);
        Pass(0.1);
        Assert.NotNull(next);
        Assert.False(next.Ended);
        Assert.Equal(1, _moves.Count);
    }
}

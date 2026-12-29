// SPDX-License-Identifier: MIT
// The rules of CreatureRef.MoveAlong (kiln#511) on a small world: one creature that is put where a test wants it.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]
public sealed class MovingTests
{
    internal sealed class Game : IMoveGame
    {
        public long NowMs { get; set; } = 1000;
        public MoveBody? Body = new(true, false, false, false, EnemyState.Idle, EntityId.None, EntityId.None);
        public readonly Dictionary<uint, WorldPosition> At = new() { [E.Value] = new(0, 0, 0) };
        public MoveLease State = new(MoveLeaseState.Active, 1);
        public bool Refuse, NoWaypoint, Clear = true, CalmWorks = true;
        public double Keeps = 3;
        public int Leases, Released, Calms;
        public readonly Dictionary<uint, ulong> Serials = [];
        public EntityRef Capture(EntityId e) => At.ContainsKey(e.Value) ? new(e, Serials.GetValueOrDefault(e.Value, 1UL)) : default;
        public bool Current(EntityRef e) => At.ContainsKey(e.Id.Value) && (e.Serial == 0 || Capture(e.Id) == e);  // as EntityRef.IsAlive
        public readonly HashSet<uint> Dead = [];
        public bool SpawnFails, ReleaseFails;
        public Action? OnSpawn;
        public EntityId LeaseFails;
        public int Errors;
        public void Warn(CreatureMove m, Exception ex) => Errors++;
        public ulong CircleOwner { get; set; }
        public ulong CircleOf(EntityId e) => CircleOwner;
        public void StopCircle(CreatureMove m) => CircleOwner = 0;
        public uint LastWaypoint = 5000;
        public readonly List<string> Log = [];

        public MoveBody? Read(EntityId e) => e.Equals(E) || e.Value == 2001 ? Body : Dead.Contains(e.Value) ? new MoveBody(false, true, false, false, default, default, default) : null;
        public bool IsPlayer(EntityId e) => e.Value == 1;
        public WorldPosition? Position(EntityId e) => At.TryGetValue(e.Value, out var p) ? p : null;
        public ulong Acquire(CreatureMove m, out string? why) { why = Refuse ? "another mod moves it" : null; return Refuse ? 0 : (ulong)++Leases; }
        public MoveLease Lease(CreatureMove m) => m.Creature == LeaseFails ? throw new InvalidOperationException("lease") : State;
        public void Release(CreatureMove m)
        {
            Released++;
            if (ReleaseFails) throw new InvalidOperationException("release");
        }
        public EntityRef SpawnWaypoint(WorldPosition at)
        {
            if (SpawnFails) throw new InvalidOperationException("spawn");
            if (NoWaypoint) return default;
            OnSpawn?.Invoke();
            At[++LastWaypoint] = at;
            return Capture(new EntityId(LastWaypoint));
        }
        public void Destroy(EntityId w) { At.Remove(w.Value); Log.Add($"destroy {w.Value}"); }
        public void Guard(EntityId e, EntityId t) => Log.Add($"guard {t.Value}");
        public void StopGuard(EntityId e, EntityId t) => Log.Add($"stop {t.Value}");
        public void SetHome(CreatureMove m, WorldPosition h) => Log.Add($"home {h.X}");
        public double GuardDistance(EntityId e) => Keeps;
        public bool ClearLine(WorldPosition a, WorldPosition b) => Clear;
        public bool Calm(CreatureMove m) { Calms++; return CalmWorks; }
        public void Attack(CreatureMove m, EntityId t) => Log.Add($"attack {t.Value}");
        public bool RouseFails;
        public void Rouse(CreatureMove m) { if (RouseFails) throw new InvalidOperationException("gone"); Log.Add("rouse"); }
        public bool Strolls = true;
        public int Remembered, Forgot;
        public void Stroll(CreatureMove m, bool may) => Strolls = may;
        public void Remember(CreatureMove m, EntityId t) => Remembered++;
        public void Forget(CreatureMove m, EntityId t) => Forgot++;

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
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat, Target = new EntityId(1) };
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
            Assert.Equal(5001u + (uint)i, m.Waypoint.Id.Value);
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
        Assert.Equal(goesBack, _g.Log.Contains("attack 1"));
        Assert.Equal(!goesBack, m.Ended);
        Pass(5);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    // seen in the game (kiln#511): out of its fight it strolled about for up to 12 s before it looked at the order
    [Fact]
    public void It_does_not_stroll_while_it_is_on_a_move_and_may_again_afterwards()
    {
        var m = Go(null, 20);
        Pass(0.1);
        Assert.False(_g.Strolls);
        var second = Go(null, 40);
        Assert.True(m.Ended);
        Assert.False(_g.Strolls);
        Pass(0.1);
        Assert.False(_g.Strolls);
        _moves.Cancel(second);
        Assert.True(_g.Strolls);
        Go(null, 20);
        _g.State = new(MoveLeaseState.Ended, 9);
        Pass(0.1);
        Assert.True(_g.Strolls);
    }

    [Fact]
    public void A_stroll_it_is_on_already_is_waited_for_but_not_for_ever()
    {
        _g.Body = _g.Body!.Value with { State = EnemyState.Roaming };
        var m = Go(new() { StuckAfter = TimeSpan.FromSeconds(5) }, 50);
        for (var i = 0; i < 12; i++) Pass(1);
        Assert.False(m.Ended);
        for (var i = 0; i < 25; i++) Pass(1);
        Assert.Equal(MoveEnd.Stuck, EndOf(m));
    }

    private CreatureMove ArrivedWithATarget()
    {
        _g.At[1] = P(5);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat, Target = new EntityId(1) };
        var m = Go(new() { Fights = MoveFights.Resume }, 20);
        Pass(0.1);
        _g.Body = _g.Body!.Value with { State = EnemyState.Idle, Target = EntityId.None };
        _g.Put(20);
        Pass(0.1);
        _g.Log.Clear();
        return m;
    }

    // seen in the game (kiln#511): the target alone left it standing idle beside the player
    [Fact]
    public void Back_at_its_target_it_is_roused_until_its_fight_holds()
    {
        var m = ArrivedWithATarget();
        Pass(0.1);
        Assert.Empty(_g.Log);  // no target yet: the game would not take the state
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        Pass(0.1);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat };
        Pass(0.5);
        _g.Body = _g.Body!.Value with { State = EnemyState.Idle };  // the game took it back
        Pass(0.1);
        Assert.Equal(["rouse", "rouse"], _g.Log);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat };
        Pass(0.1);
        Pass(0.8);
        Assert.False(m.Ended);
        Pass(0.3);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
        Assert.Equal((2, 1), (_g.Log.Count, _g.Released));
        Assert.Equal((7, 1), (_g.Remembered, _g.Forgot));  // at every step, or the game drops the target again
    }

    [Fact]
    public void Without_its_target_it_is_told_again_and_after_five_seconds_the_move_has_arrived_all_the_same()
    {
        var m = ArrivedWithATarget();
        Pass(1.1);
        Assert.Equal(["attack 1"], _g.Log);
        Pass(3);
        Assert.False(m.Ended);
        Pass(1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Fact]
    public void A_service_that_fails_on_the_way_back_does_not_undo_the_arrival()
    {
        var m = ArrivedWithATarget();
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        _g.RouseFails = true;
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Going_back_ends_early_when_the_target_or_the_control_goes(bool target)
    {
        var m = ArrivedWithATarget();
        if (target) _g.At.Remove(1); else _g.State = new(MoveLeaseState.Preempted, 2);
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
        Assert.Empty(_g.Log);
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
    public void A_mod_awaiting_cancellation_can_replace_the_new_order_on_its_next_tick()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("move-again"));
        kiln.Step();
        CreatureMove? next = null;
        async Task Again(CreatureMove first)
        {
            if (await first.Completion == MoveEnd.Cancelled) next = Go(null, 60);
        }
        var waiting = kiln.As(mod, () => Again(Go(null, 20)));
        var second = kiln.As(mod, () => Go(null, 40));
        Assert.Null(next);
        Assert.Same(second, _moves.Of(E));
        kiln.Step();
        Assert.True(waiting.IsCompletedSuccessfully);
        Assert.NotNull(next);
        Assert.False(next.Ended);
        Assert.Equal(MoveEnd.Cancelled, EndOf(second));
        Assert.Same(next, _moves.Of(E));
        Assert.Equal(1, _moves.Count);
    }

    [Fact]
    public void Only_the_owning_mod_can_cancel_and_an_unloaded_mod_does_not_resume()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var mod = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("move-first"));
        var other = kiln.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("move-other"));
        kiln.Step();
        var owner = kiln.As(mod, () => Creatures.OwnerKey.Caller("move"));
        var m = _moves.Begin(E, [P(40)], MoveAlongOptions.Default, owner).Move!;
        Assert.False(kiln.As(other, m.Cancel));
        var resumed = false;
        async Task Wait() { await m.Completion; resumed = true; }
        kiln.As(mod, () => { _ = Wait(); });
        var saved = MovingGame.Moves;
        MovingGame.Moves = _moves;
        try { kiln.Unload(mod, checkCollected: false); }
        finally { MovingGame.Moves = saved; }
        kiln.Step();
        Assert.Equal(MoveEnd.Cancelled, EndOf(m));
        Assert.False(resumed);
    }

    [Fact]
    public void A_hosted_world_stop_drops_the_moves_before_the_next_world()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient });
        kiln.Boot();
        var saved = MovingGame.Moves;
        MovingGame.Moves = _moves;
        try
        {
            kiln.Run(MovingGame.EnsureTick);
            var m = Go(null, 20);
            kiln.Stop();
            Assert.Equal(MoveEnd.Cancelled, EndOf(m));
            Assert.Equal((1, 0), (_g.Released, _moves.Count));
        }
        finally { MovingGame.Moves = saved; }
    }

    [Fact]
    public void A_waypoint_spawn_handler_cannot_start_a_second_move_inside_the_first()
    {
        MoveAlongResult? nested = null;
        _g.OnSpawn = () => { _g.OnSpawn = null; nested = Try(null, 30); };
        var m = Go(null, 20);
        Assert.False(nested!.Ok);
        Assert.Same(m, _moves.Of(E));
        Assert.Equal(1, _moves.Count);
    }

    [Fact]
    public void Stopping_a_guard_during_a_move_does_not_put_it_back_on_arrival()
    {
        var saved = MovingGame.Moves;
        MovingGame.Moves = _moves;
        try
        {
            _g.At[77] = P(-5);
            _g.Body = _g.Body!.Value with { Guard = new EntityId(77) };
            Go(null, 20);
            Guarding.Stop(E, new EntityId(77));
            _g.Put(20);
            Pass(1);
            Assert.DoesNotContain("guard 77", _g.Log);
            Assert.Contains("home 20", _g.Log);
        }
        finally { MovingGame.Moves = saved; }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_target_without_a_serial_counts_while_it_is_there_and_alive(bool gone, bool dead)
    {
        _g.At[1] = P(6);
        _g.Serials[1] = 0;
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        var m = Go(new() { Fights = MoveFights.Resume }, 0);
        if (gone) _g.At.Remove(1);
        if (dead) _g.Dead.Add(1);
        Pass(1);
        Assert.Equal(gone || dead, m.Ended);
        Assert.Equal(!gone && !dead, _g.Log.Contains("attack 1"));
    }

    [Fact]
    public void A_kept_guard_order_stays_when_the_guarded_player_is_dead_on_arrival()
    {
        _g.At[1] = P(10);
        Guarding.Orders.Add(E, new Guarding.Order { Owner = Mod, Public = new GuardOrder(E, new EntityId(1), GuardOptions.Default, Mod.Name) });
        try
        {
            Go(null, 20);
            _g.Dead.Add(1);
            _g.Put(20);
            Pass(1);
            Assert.True(Guarding.Orders.ContainsKey(E));
            Assert.Contains("guard 1", _g.Log);
        }
        finally { Guarding.Orders.Remove(E); }
    }

    private sealed class Ledger : IEntityIncarnationSource, IEntityStampSource
    {
        public uint Now = 5;
        public ulong Spawned;
        public ulong StampOf(EntityId e) => Now == 0 ? 0 : IdentitySources.IncarnationStamp(3, Now);
        public ulong Session() => 3;
        public EntitySerialAnswer Query(EntityId e, out ulong stamp) { stamp = Spawned; return EntitySerialAnswer.Alive; }
    }

    [Fact]
    public void A_waypoint_is_still_ours_while_its_serial_cannot_be_read()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        EntitySourceOrder[] places = [EntitySourceOrder.Players, EntitySourceOrder.Items, EntitySourceOrder.Spawn];
        var (entities, incarnations, sources) = (IdentitySources.Entities, IdentitySources.Incarnations, places.Select(IdentitySources.EntitySource).ToArray());
        try
        {
            foreach (var p in places) IdentitySources.SetEntitySource(p, null);
            var ledger = new Ledger();
            (IdentitySources.Entities, IdentitySources.Incarnations) = (null, ledger);
            IdentitySources.SetEntitySource(EntitySourceOrder.Spawn, ledger);
            kiln.Run(() =>
            {
                var game = new MovingGame();
                var made = game.Capture(new EntityId(5001));
                Assert.True(made.HasSerial);
                Assert.True(game.Current(made), "as made");
                ledger.Now = 0;
                Assert.True(game.Current(made), "the ledger is busy, or forgot the id");
                ledger.Now = 5;
                ledger.Spawned = IdentitySources.Stamp(EntitySourceOrder.Spawn, 9);
                Assert.True(game.Current(made), "the game stamped it a moment later");
                ledger.Now = 6;
                Assert.False(game.Current(made), "another entity has the id");
            });
        }
        finally
        {
            (IdentitySources.Entities, IdentitySources.Incarnations) = (entities, incarnations);
            for (var i = 0; i < places.Length; i++) IdentitySources.SetEntitySource(places[i], sources[i]);
        }
    }

    [Fact]
    public void An_accepted_way_cannot_be_changed_through_its_list()
    {
        WorldPosition[] points = [P(20)];
        var m = _moves.Begin(E, points, MoveAlongOptions.Default, Mod).Move!;
        points[0] = P(50);
        Assert.Equal(P(20), m.Points[0]);
        Assert.Throws<NotSupportedException>(() => ((IList<WorldPosition>)m.Points)[0] = P(30));
    }

    [Fact]
    public void Another_mod_cannot_replace_the_move()
    {
        var first = Go(null, 20);
        var r = _moves.Begin(E, [P(40)], MoveAlongOptions.Default, Creatures.OwnerKey.Named("other"));
        Assert.False(r.Ok);
        Assert.Same(first, _moves.Of(E));
        Assert.Equal(1, _g.Leases);
    }

    [Fact]
    public void A_failed_replacement_leaves_the_first_order_and_its_lease_alone()
    {
        var first = Go(null, 20);
        Pass(0.1);
        _g.NoWaypoint = true;
        Assert.False(Try(null, 40).Ok);
        Assert.Same(first, _moves.Of(E));
        Assert.Equal((1, 0, false), (_g.Leases, _g.Released, _g.Strolls));
        Assert.Equal(["guard 5001"], _g.Log);
    }

    [Fact]
    public void A_thrown_spawn_gives_the_lease_back()
    {
        _g.SpawnFails = true;
        Assert.Throws<InvalidOperationException>(() => Go(null, 20));
        Assert.Equal(_g.Leases, _g.Released);
        Assert.Equal(0, _moves.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_broken_service_call_does_not_strand_this_or_the_next_move(bool read)
    {
        var first = Go(null, 20);
        var other = new EntityId(2001);
        _g.At[other.Value] = P(10);
        var second = _moves.Begin(other, [P(10)], MoveAlongOptions.Default, Mod).Move!;
        if (read) _g.LeaseFails = E;
        else _g.ReleaseFails = true;
        _g.Put(20);
        Pass(0.1);
        Assert.Equal(read ? MoveEnd.Stuck : MoveEnd.Arrived, EndOf(first));
        Assert.Equal(MoveEnd.Arrived, EndOf(second));
        Assert.Equal((0, 2), (_moves.Count, _g.Released));
        Assert.Equal(read ? 1 : 2, _g.Errors);
    }

    [Fact]
    public void World_stop_cleans_up_even_when_the_lease_cannot_be_read()
    {
        var m = Go(null, 20);
        _g.LeaseFails = E;
        _moves.Drop(null);
        Assert.Equal(MoveEnd.Cancelled, EndOf(m));
        Assert.Equal((1, 0), (_g.Released, _moves.Count));
        Assert.False(_g.At.ContainsKey(5001));
    }

    [Fact]
    public void A_reused_id_is_neither_guarded_nor_attacked_even_at_the_same_place()
    {
        _g.At[77] = _g.At[1] = P(10);
        _g.Body = _g.Body!.Value with { Guard = new EntityId(77), Target = new EntityId(1) };
        var m = Go(new() { Fights = MoveFights.Resume }, 20);
        _g.Serials[77] = _g.Serials[1] = _g.Serials[5001] = 2;
        _g.Put(20);
        Pass(0.1);
        Assert.DoesNotContain("guard 77", _g.Log);
        Assert.DoesNotContain("attack 1", _g.Log);
        Assert.DoesNotContain("destroy 5001", _g.Log);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_kept_guard_order_returns_only_to_the_same_target(bool changed)
    {
        // The guard event might not have reached the game yet.
        _g.At[77] = P(10);
        var order = new GuardOrder(E, new EntityId(77), GuardOptions.Default, Mod.Name);
        Guarding.Orders.Add(E, new Guarding.Order { Owner = Mod, Public = order });
        try
        {
            Go(null, 20);
            if (changed) _g.Serials[77] = 2;
            _g.Put(20);
            Pass(1);
            Assert.Equal(!changed, Guarding.Orders.ContainsKey(E));
            Assert.Equal(!changed, _g.Log.Contains("guard 77"));
            Assert.Equal(changed, _g.Log.Contains("home 20"));
        }
        finally { Guarding.Orders.Remove(E); }
    }

    [Fact]
    public void A_new_body_at_the_same_id_does_not_inherit_the_old_fight_or_guard()
    {
        _g.At[77] = _g.At[1] = P(10);
        _g.Body = _g.Body!.Value with { Guard = new EntityId(77), Target = new EntityId(1) };
        var first = Go(null, 20);
        _g.State = new(MoveLeaseState.Ended, BodyGone: true);
        _g.Body = _g.Body.Value with { Guard = default, Target = default };
        var m = Go(new() { Fights = MoveFights.Resume }, 0);
        Assert.Equal(MoveEnd.Gone, EndOf(first));
        _g.State = new(MoveLeaseState.Active, 2);
        Pass(1);
        Assert.DoesNotContain("guard 77", _g.Log);
        Assert.DoesNotContain("attack 1", _g.Log);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Fact]
    public void Replacing_a_move_does_not_refresh_a_stale_target_id()
    {
        _g.At[1] = P(10);
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        Go(null, 20);
        _g.Serials[1] = 2;
        var next = Go(new() { Fights = MoveFights.Resume }, 0);
        Pass(1);
        Assert.DoesNotContain("attack 1", _g.Log);
        Assert.Equal(MoveEnd.Arrived, EndOf(next));
    }

    [Fact]
    public void A_new_player_in_the_slot_during_Resume_gets_no_threat()
    {
        var m = ArrivedWithATarget();
        _g.Serials[1] = 2;
        Pass(1.1);
        Assert.Empty(_g.Log);
        Assert.Equal(0, _g.Remembered);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
    }

    [Fact]
    public void A_creature_tamed_while_resuming_does_not_attack()
    {
        var m = ArrivedWithATarget();
        _g.Body = _g.Body!.Value with { Ally = true };
        Pass(1.1);
        Assert.Equal(MoveEnd.Cancelled, EndOf(m));
        Assert.Equal(0, _g.Remembered);
    }

    [Fact]
    public void The_stroll_layer_waits_for_control_and_comes_off_during_a_ride()
    {
        _g.State = new(MoveLeaseState.Pending);
        Go(null, 20);
        Pass(1);
        Assert.True(_g.Strolls);
        _g.State = new(MoveLeaseState.Active, 1);
        Pass(1);
        Assert.False(_g.Strolls);
        _g.State = new(MoveLeaseState.Preempted, 2);
        Pass(1);
        Assert.True(_g.Strolls);
    }

    [Fact]
    public void Circling_without_a_target_is_no_fight()
    {
        var m = Go(null, 50);
        _g.Body = _g.Body!.Value with { State = EnemyState.Circling };
        Pass(16);
        Assert.Equal(MoveEnd.Stuck, EndOf(m));
    }

    [Fact]
    public void Only_an_accepted_move_replaces_its_mods_circle()
    {
        _g.CircleOwner = Creatures.OwnerKey.Named("other").Native;
        Assert.False(Try(null, 20).Ok);
        _g.CircleOwner = Mod.Native;
        _g.NoWaypoint = true;
        Assert.False(Try(null, 20).Ok);
        Assert.Equal(Mod.Native, _g.CircleOwner);
        _g.NoWaypoint = false;
        Go(null, 20);
        Assert.Equal(0UL, _g.CircleOwner);
    }

    [Fact]
    public void A_time_limit_bars_the_next_leg_and_leaves_the_return_to_combat_its_own_five_seconds()
    {
        var o = new MoveAlongOptions { Fights = MoveFights.Resume, TimeLimit = TimeSpan.FromSeconds(2) };
        var m = Go(o, 20, 40);
        _g.Put(20);
        Pass(2);
        Assert.Equal(MoveEnd.TimedOut, EndOf(m));
        _g.At[1] = P(5);
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        m = Go(o, 20);
        Pass(1);
        Pass(4.9);  // long past the limit
        Assert.False(m.Ended);
        Pass(0.1);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
        Assert.Equal(1, _g.Forgot);
    }

    // a move with Resume and a target, whose walk ends by itself at the next step without arriving
    private CreatureMove Ending(MoveEnd how)
    {
        _g.At[1] = P(5);
        _g.Body = _g.Body!.Value with { Target = new EntityId(1), State = EnemyState.Combat };
        var m = Go(how == MoveEnd.Stuck
            ? new() { Fights = MoveFights.Resume, StuckAfter = TimeSpan.FromSeconds(3) }
            : new() { Fights = MoveFights.Resume, TimeLimit = TimeSpan.FromSeconds(3) }, 20);
        _g.Body = _g.Body!.Value with { Target = EntityId.None, State = EnemyState.Guard, Guard = new EntityId(5001) };
        Pass(0.1);
        _g.Log.Clear();
        return m;
    }

    [Theory]
    [InlineData(MoveEnd.Stuck)]
    [InlineData(MoveEnd.TimedOut)]
    public void A_walk_that_ends_short_gives_the_fight_back_too_and_still_says_how_it_ended(MoveEnd how)
    {
        var m = Ending(how);
        Pass(3);
        Assert.False(m.Ended);
        Assert.Equal(["destroy 5001", "stop 5001", "attack 1"], _g.Log);  // no home: it did not arrive
        _g.Body = _g.Body!.Value with { Target = new EntityId(1), State = EnemyState.Idle, Guard = EntityId.None };
        Pass(0.1);
        Assert.Equal("rouse", _g.Log[^1]);
        _g.Body = _g.Body!.Value with { State = EnemyState.Combat };
        Pass(0.1);
        Pass(0.9);
        Assert.False(m.Ended);
        Pass(0.1);
        Assert.Equal(how, EndOf(m));
        Assert.Equal((1, 1, 0), (_g.Forgot, _g.Released, _moves.Count));
        Assert.DoesNotContain(_g.Log, line => line.StartsWith("home"));
    }

    [Theory]
    [InlineData(MoveEnd.Stuck, "time")]
    [InlineData(MoveEnd.Stuck, "target")]
    [InlineData(MoveEnd.Stuck, "ride")]
    [InlineData(MoveEnd.Stuck, "service")]
    [InlineData(MoveEnd.TimedOut, "time")]
    [InlineData(MoveEnd.TimedOut, "target")]
    [InlineData(MoveEnd.TimedOut, "ride")]
    [InlineData(MoveEnd.TimedOut, "service")]
    public void A_return_that_fails_still_says_how_the_walk_ended(MoveEnd how, string fails)
    {
        var m = Ending(how);
        Pass(3);
        Assert.False(m.Ended);
        if (fails == "target") _g.At.Remove(1);
        if (fails == "ride") _g.State = new(MoveLeaseState.Preempted, 2);
        if (fails == "service")
        {
            _g.RouseFails = true;
            _g.Body = _g.Body!.Value with { Target = new EntityId(1), State = EnemyState.Idle };
        }
        Pass(fails == "time" ? 5 : 0.1);
        Assert.Equal(how, EndOf(m));
        Assert.Equal((1, 1), (_g.Forgot, _g.Released));
    }

    [Theory]
    [InlineData(MoveEnd.TimedOut, false)]  // somebody rides it
    [InlineData(MoveEnd.Stuck, true)]      // the lease is over
    public void A_walk_that_ends_without_control_does_not_go_back_to_the_fight(MoveEnd how, bool over)
    {
        var m = Ending(how);
        _g.State = over ? new(MoveLeaseState.Ended) : new(MoveLeaseState.Preempted, 2);
        Pass(3);
        Assert.Equal(how, EndOf(m));
        Assert.DoesNotContain("attack 1", _g.Log);
        Assert.Equal(0, _g.Forgot);
    }

    [Theory]
    [InlineData(MoveEnd.Gone)]
    [InlineData(MoveEnd.Cancelled)]
    public void A_creature_that_died_or_was_tamed_on_the_way_is_not_sent_back_to_the_fight(MoveEnd how)
    {
        var m = Ending(MoveEnd.Stuck);
        _g.Body = _g.Body!.Value with { Dead = how == MoveEnd.Gone, Ally = how == MoveEnd.Cancelled };
        Pass(0.1);
        Assert.Equal(how, EndOf(m));
        Assert.DoesNotContain("attack 1", _g.Log);
    }

    [Fact]
    public void A_move_at_clock_zero_still_finishes_Resume_and_releases_the_hold()
    {
        _g.NowMs = 0;
        _g.At[1] = P(5);
        _g.Body = _g.Body!.Value with { Target = new EntityId(1) };
        var m = Go(new() { Fights = MoveFights.Resume }, 0);
        Pass(0);
        Pass(0.1);
        Pass(5);
        Assert.Equal(MoveEnd.Arrived, EndOf(m));
        Assert.Equal((1, 1), (_g.Remembered, _g.Forgot));
        Assert.Single(_g.Log, line => line == "home 0");
    }
}

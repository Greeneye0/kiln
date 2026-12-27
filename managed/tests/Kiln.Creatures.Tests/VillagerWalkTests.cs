// SPDX-License-Identifier: MIT
// Villager.WalkTo (dev.33 api-movement R): the walk lease over a scripted world (VillagerWalks' seams): drivers, path
// answers, arrival, stalls, supersession, interruption, release exactly once and the capability's reasons. Invented ids.
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class VillagerWalkTests
{
    private static readonly Villager Ann = new(new EntityId(41), 0xabc00041u);
    private static readonly WorldPosition Home = new(0, 0, 0), Far = new(60, 0, 0), Post = new(-20, 0, 0);

    private sealed class Script
    {
        public long Now = 1000, Session = 3;
        public bool Tick = true, WalkOn = true, FightingOn = true;
        public readonly Dictionary<EntityId, WorldPosition> At = new() { [Ann.Entity] = Home };
        public readonly Dictionary<EntityId, uint> Npc = new() { [Ann.Entity] = Ann.NpcId };
        public VillagerState State = VillagerState.Idle;
        public VillagerWalks.Fight? Fight;
        public int? Teleports = 5;
        public double Leash = 51;
        public readonly List<WorldPosition> GoTos = [];
        public int Holds, Unholds, Resumes, Narrows;
        public readonly List<double> Widens = [];
        public readonly List<ulong> Cancels = [];
        public TaskCompletionSource<QueryPathResult>? PathDone;
        public bool PathRefused;
        public ulong NextRequest = 70;
        public readonly List<(EntityId, WorldPosition, WorldPosition)> Paths = [];
        public ModContext? Mod;
        public readonly List<Action> Retired = [];
        public readonly VillagerWalks W;

        public Script()
        {
            W = new VillagerWalks
            {
                Clock = () => Now,
                Session = () => Session,
                OnTickThread = () => Tick,
                ServerThread = () => Tick,
                ServerLive = () => true,
                Can = name => name switch
                {
                    Villagers.WalkCapability => WalkOn,
                    Villagers.WalkFightingCapability => FightingOn,
                    _ => true,
                },
                Why = name => $"{name} is off in the test",
                CurrentMod = () => Mod,
                PositionOf = e => At.TryGetValue(e, out var p) ? p : null,
                IncarnationOf = _ => 1,
                NpcOf = e => Npc.TryGetValue(e, out var n) ? n : null,
                StateOf = _ => State,
                TeleportsOf = _ => Teleports,
                FightOf = _ => Fight,
                SendGoTo = (_, p) => GoTos.Add(p),
                StopWorker = (_, p) => GoTos.Add(p),
                CanSteer = _ => true,
                Hold = _ => Holds++,
                HeldForWalk = _ => true,
                Unhold = _ => Unholds++,
                HomeOf = _ => Home,
                LeashOf = _ => Leash,
                Widen = (_, r) => { Widens.Add(r); Leash = r + 1; return true; },
                ReleaseLeash = _ => Narrows++,
                RequestPath = (e, from, to) =>
                {
                    Paths.Add((e, from, to));
                    if (PathRefused) return null;
                    PathDone = new TaskCompletionSource<QueryPathResult>();
                    return (NextRequest++, PathDone.Task);
                },
                CancelPath = r => Cancels.Add(r),
                TryWhenRetired = (_, a) => { Retired.Add(a); return true; },
                CanPause = (_, _) => true,
                CivilianResume = _ => { },
            };
        }

        public void Answer(QueryPathStatus status, bool reaches = false) =>
            PathDone!.SetResult(new QueryPathResult(status is QueryPathStatus.Found or QueryPathStatus.Partial, null, NextRequest - 1, 1,
                status, null, reaches, [], 0, 1));

        public void Step(long ms = VillagerWalks.PumpMs)
        {
            Now += ms;
            W.Pump();
        }
    }

    private static VillagerWalkResult Result(VillagerWalk w)
    {
        Assert.True(w.Completion.IsCompleted, w.DisplayName);
        return w.Completion.Result;
    }

    [Fact]
    public void A_civilian_walks_after_the_path_answer_and_arrives_by_distance()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        Assert.Equal(VillagerWalkState.PathPending, w.State);
        Assert.Equal(1, s.Holds);
        Assert.True(s.W.IsWalking(Ann.Entity));
        Assert.Equal([(Ann.Entity, Home, Far)], s.Paths);
        s.Step();
        Assert.Empty(s.GoTos);  // nothing moves before the answer
        s.Answer(QueryPathStatus.Found, reaches: true);
        s.Step();
        Assert.Equal(VillagerWalkState.Walking, w.State);
        Assert.Equal([Far], s.GoTos);
        s.At[Ann.Entity] = new WorldPosition(30, 0, 0);
        s.State = VillagerState.Roam;
        s.Step(5000);  // a walk's pace: a jump of more than 12 m within 2.5 s would be a teleport
        Assert.Single(s.GoTos);  // walking: not sent again
        s.At[Ann.Entity] = new WorldPosition(59.4, 0.5, 0);
        s.Step(5000);
        var r = Result(w);
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.Equal("Arrived", r.DisplayName);
        Assert.Equal(1, s.Unholds);
        Assert.False(s.W.IsWalking(Ann.Entity));
        Assert.Single(s.GoTos);  // arrival sends no stop
    }

    [Fact]
    public void Already_there_is_arrived_at_once_and_takes_nothing()
    {
        var s = new Script();
        var w = s.W.Start(Ann, new WorldPosition(0.5, 0.5, 0), 1);
        Assert.Equal(VillagerWalkState.Arrived, Result(w).State);
        Assert.Equal(0, s.Holds);
        Assert.Empty(s.Paths);
        Assert.Equal(0, s.W.Count);
    }

    [Theory]
    [InlineData(QueryPathStatus.NoPath, VillagerWalkState.Unreachable)]
    [InlineData(QueryPathStatus.Partial, VillagerWalkState.Unreachable)]
    [InlineData(QueryPathStatus.NoTargetNode, VillagerWalkState.Unreachable)]
    [InlineData(QueryPathStatus.NoStartNode, VillagerWalkState.NoGrid)]
    [InlineData(QueryPathStatus.NotLoadedOrUnknown, VillagerWalkState.Unavailable)]
    [InlineData(QueryPathStatus.WorldClosed, VillagerWalkState.Interrupted)]
    [InlineData(QueryPathStatus.OwnerRetired, VillagerWalkState.Canceled)]
    [InlineData(QueryPathStatus.Cancelled, VillagerWalkState.Canceled)]
    [InlineData(QueryPathStatus.OutOfGrid, VillagerWalkState.Unreachable)]
    [InlineData(QueryPathStatus.UnsupportedTraversal, VillagerWalkState.Unreachable)]
    public void The_path_answer_ends_a_walk_that_cannot_arrive(QueryPathStatus status, VillagerWalkState end)
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.Answer(status);
        s.Step();
        var r = Result(w);
        Assert.Equal(end, r.State);
        Assert.False(r.Ok);
        Assert.False(string.IsNullOrEmpty(r.Reason));
        Assert.Empty(s.GoTos);
        Assert.Equal(1, s.Unholds);
    }

    [Theory]
    [InlineData(QueryPathStatus.TimedOut)]
    [InlineData(QueryPathStatus.IterationLimit)]
    [InlineData(QueryPathStatus.OwnerIdentityUnavailable)]
    public void A_query_that_cannot_answer_leaves_it_to_the_walk(QueryPathStatus status)
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.Answer(status);
        s.Step();
        Assert.Equal(VillagerWalkState.Walking, w.State);
        Assert.Equal([Far], s.GoTos);
    }

    [Fact]
    public void A_refused_query_or_one_with_no_answer_in_time_walks_too()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        Assert.Equal(VillagerWalkState.Walking, w.State);
        var t = new Script();
        var slow = t.W.Start(Ann, Far, 1);
        t.Step(VillagerWalks.PathWaitMs + 1);
        Assert.Equal(VillagerWalkState.Walking, slow.State);
        Assert.Equal([70ul], t.Cancels);
    }

    [Fact]
    public void Farther_than_one_path_query_is_unreachable_before_anything_is_taken()
    {
        var s = new Script();
        var w = s.W.Start(Ann, new WorldPosition(Queries.MaxPathDistance + 1, 0, 0), 1);
        Assert.Equal(VillagerWalkState.Unreachable, Result(w).State);
        Assert.Contains("200 m", Result(w).Reason);
        Assert.Equal(0, s.Holds);
    }

    [Fact]
    public void Bad_numbers_throw_before_anything_is_taken()
    {
        var s = new Script();
        Assert.Throws<ArgumentOutOfRangeException>(() => s.W.Start(Ann, new WorldPosition(double.NaN, 0, 0), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.W.Start(Ann, Far, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.W.Start(Ann, Far, double.PositiveInfinity));
        s.Tick = false;
        Assert.Throws<InvalidOperationException>(() => s.W.Start(Ann, Far, 1));
        Assert.Equal(0, s.Holds);
    }

    [Fact]
    public void Off_is_unavailable_with_the_reason()
    {
        var s = new Script { WalkOn = false };
        var r = Result(s.W.Start(Ann, Far, 1));
        Assert.Equal(VillagerWalkState.Unavailable, r.State);
        Assert.Contains("villagers.walk", r.Reason);
    }

    [Theory]
    [InlineData(VillagerState.Sleep)]
    [InlineData(VillagerState.Sitting)]
    [InlineData(VillagerState.GoToTarget)]
    [InlineData(VillagerState.Start)]
    public void A_villager_busy_with_his_own_task_is_busy(VillagerState state)
    {
        var s = new Script { State = state };
        var r = Result(s.W.Start(Ann, Far, 1));
        Assert.Equal(VillagerWalkState.Busy, r.State);
        Assert.Equal(0, s.Holds);
    }

    [Fact]
    public void A_stuck_civilian_stalls_and_stops_where_he_is()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.At[Ann.Entity] = new WorldPosition(10, 0, 0);
        for (var i = 0; i < 4 && !w.Completion.IsCompleted; i++)
        {
            s.Step();                       // a GoTo; he does not move
            s.Step(VillagerWalks.StallMs);  // judged: Idle again, no headway
        }
        var r = Result(w);
        Assert.Equal(VillagerWalkState.Stalled, r.State);
        Assert.Equal(new WorldPosition(10, 0, 0), s.GoTos[^1]);  // stopped where he stands
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void A_point_beyond_his_leash_widens_the_walks_own_layer_and_removes_it_once()
    {
        var s = new Script { PathRefused = true, Leash = 51 };
        var w = s.W.Start(Ann, new WorldPosition(150, 0, 0), 1);
        s.Step();
        Assert.Single(s.Widens);
        Assert.True(s.Widens[0] >= 151);
        s.Step();
        Assert.Single(s.Widens);
        w.Cancel();
        w.Cancel();
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
        Assert.Equal(1, s.Narrows);
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void A_newer_walk_of_the_same_mod_supersedes_the_older_and_another_mods_is_busy()
    {
        var s = new Script { Mod = TestMod("a") };
        var first = s.W.Start(Ann, Far, 1);
        var second = s.W.Start(Ann, Post, 1);
        Assert.Equal(VillagerWalkState.Superseded, Result(first).State);
        Assert.Equal([70ul], s.Cancels);  // the older query is cancelled
        Assert.False(second.Completion.IsCompleted);
        s.Mod = TestMod("b");
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        Assert.False(second.Completion.IsCompleted);
    }

    [Fact]
    public void A_late_path_answer_after_A_to_B_to_A_is_never_used()
    {
        var s = new Script();
        var a = s.W.Start(Ann, Far, 1);
        var firstAnswer = s.PathDone!;
        s.W.Start(Ann, Post, 1);
        var again = s.W.Start(Ann, Far, 1);
        firstAnswer.SetResult(new QueryPathResult(false, "no", 70, 1, QueryPathStatus.NoPath, null, false, [], 0, 1));
        s.Step();
        Assert.Equal(VillagerWalkState.Superseded, Result(a).State);
        Assert.Equal(VillagerWalkState.PathPending, again.State);  // its own query is still out
        s.Answer(QueryPathStatus.Found, reaches: true);
        s.Step();
        Assert.Equal(VillagerWalkState.Walking, again.State);
    }

    [Fact]
    public void A_public_command_supersedes_and_sends_no_stop()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.W.ChangeOrder(Ann.Entity, "GoTo", stop: false)?.Dispose();
        var r = Result(w);
        Assert.Equal(VillagerWalkState.Superseded, r.State);
        Assert.Equal("GoTo", r.Reason);
        Assert.Single(s.GoTos);  // only the walk's own GoTo
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void Despawn_is_gone_and_another_world_interrupts()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.At.Remove(Ann.Entity);
        s.Step();
        Assert.Equal(VillagerWalkState.Gone, Result(w).State);
        Assert.Equal([70ul], s.Cancels);

        s.At[Ann.Entity] = Home;
        var x = s.W.Start(Ann, Far, 1);
        s.Npc[Ann.Entity] = 0x1234u;  // the id names another creature now
        s.Step();
        Assert.Equal(VillagerWalkState.Gone, Result(x).State);

        s.Npc[Ann.Entity] = Ann.NpcId;
        var y = s.W.Start(Ann, Far, 1);
        s.Session++;
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(y).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void A_teleport_interrupts_before_arrival_is_judged()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.Teleports = 6;
        s.At[Ann.Entity] = Far;  // the unstuck step put him at the point: still not a walk's arrival
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        var t = new Script { PathRefused = true, Teleports = null };
        var jump = t.W.Start(Ann, Far, 1);
        t.Step();
        t.At[Ann.Entity] = new WorldPosition(0, 0, 40);  // 40 m in a quarter second, no counter
        t.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(jump).State);
    }

    [Fact]
    public void The_mods_unload_cancels_its_walks()
    {
        var s = new Script { Mod = TestMod("a") };
        var w = s.W.Start(Ann, Far, 1);
        Assert.Single(s.Retired);
        s.Retired[0]();
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
    }

    [Fact]
    public void Cancel_off_the_tick_thread_ends_on_the_next_step()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.Tick = false;
        w.Dispose();
        Assert.False(w.Completion.IsCompleted);
        s.Tick = true;
        s.Step();
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
    }

    [Fact]
    public void A_new_walk_from_inside_the_arrival_notification_is_taken()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        VillagerWalk? next = null;
        w.Completion.ContinueWith(_ => next = s.W.Start(Ann, Post, 1), TaskContinuationOptions.ExecuteSynchronously);
        s.Step();
        s.At[Ann.Entity] = Far;
        s.Step(5000);
        Assert.True(Result(w).Ok);
        Assert.NotNull(next);
        Assert.False(next!.Completion.IsCompleted);
        Assert.True(s.W.IsWalking(Ann.Entity));
        Assert.Equal(2, s.Holds);
        Assert.Equal(1, s.Unholds);  // the first walk's release came before the second took him
    }

    [Fact]
    public void A_held_fighter_reaches_the_post_without_a_second_driver()
    {
        var hold = new VillagerFightOrder.Hold(Far);
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, hold, EntityId.None) };
        var w = s.W.Start(Ann, Far, 1);
        Assert.Equal(0, s.Holds);  // his fight's own hold: no walk reason
        s.Answer(QueryPathStatus.Found, reaches: true);
        s.Step();
        Assert.Equal(VillagerWalkState.Walking, w.State);
        Assert.Empty(s.GoTos);  // never both drivers
        s.At[Ann.Entity] = new WorldPosition(58.6, 0, 0);
        s.Step(5000);
        Assert.False(w.Completion.IsCompleted);
        s.At[Ann.Entity] = new WorldPosition(59, 0, 0);
        s.Step();
        Assert.True(Result(w).Ok);
        Assert.Equal(0, s.W.Count);
        Assert.Equal(0, s.Unholds);
    }

    [Fact]
    public void A_fighter_is_interrupted_by_a_fight_and_superseded_by_a_new_order()
    {
        var hold = new VillagerFightOrder.Hold(Far);
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, hold, EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.Fight = new(VillagerCombatMode.Fighting, hold, new EntityId(99));
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        Assert.Equal(0, s.W.Count);

        s.Fight = new(VillagerCombatMode.Fighting, hold, EntityId.None);
        var x = s.W.Start(Ann, Far, 1);
        s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Far), EntityId.None);  // equal, but a new order
        s.Step();
        Assert.Equal(VillagerWalkState.Superseded, Result(x).State);
        Assert.Equal(0, s.W.Count);

        s.Fight = new(VillagerCombatMode.Fighting, hold, EntityId.None);
        var y = s.W.Start(Ann, Far, 1);
        s.Fight = new(VillagerCombatMode.Downed, hold, EntityId.None);
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(y).State);
    }

    [Fact]
    public void A_fighter_that_makes_no_headway_stalls()
    {
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Far), EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        for (var i = 0; i < 6 && !w.Completion.IsCompleted; i++) s.Step(VillagerWalks.FighterSampleMs);
        Assert.Equal(VillagerWalkState.Stalled, Result(w).State);
    }

    [Fact]
    public void Escort_attack_a_target_or_a_downing_are_busy_and_fighting_off_is_unavailable()
    {
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Escort(new EntityId(7)), EntityId.None) };
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Attack(new EntityId(8)), EntityId.None);
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Post), new EntityId(9));
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        s.Fight = new(VillagerCombatMode.Downed, new VillagerFightOrder.Hold(Post), EntityId.None);
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Post), EntityId.None);
        s.FightingOn = false;
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Far, 1)).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void A_calm_watch_walks_as_a_civilian_and_an_alarm_interrupts()
    {
        var watch = new VillagerFightOrder.Watch(Post);
        var s = new Script { Fight = new(VillagerCombatMode.Civilian, watch, EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        Assert.Equal(1, s.Holds);
        s.Step();
        Assert.Equal([Far], s.GoTos);
        s.Fight = new(VillagerCombatMode.Fighting, watch, EntityId.None);
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
    }

    [Fact]
    public void A_fight_order_on_a_walking_civilian_supersedes()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Post), EntityId.None);
        s.Step();
        Assert.Equal(VillagerWalkState.Superseded, Result(w).State);
    }

    [Fact]
    public void The_capability_says_what_is_missing()
    {
        Assert.Null(VillagerWalks.WalkOff(_ => true, n => n));
        Assert.Equal("needs creatures.commands: off", VillagerWalks.WalkOff(n => n != "creatures.commands", _ => "off"));
        Assert.Equal("needs queries.path: off", VillagerWalks.WalkOff(n => n != "queries.path", _ => "off"));
        Assert.Equal("needs villagers.hold: off", VillagerWalks.WalkOff(n => n != Villagers.HoldCapability, _ => "off"));
        Assert.Equal("needs world.entity_incarnation: off", VillagerWalks.WalkOff(n => n != "world.entity_incarnation", _ => "off"));
        Assert.Null(VillagerWalks.FightingOff(_ => true, n => n, postWalk: true));
        Assert.Contains("villager_return_to_post", VillagerWalks.FightingOff(_ => true, n => n, postWalk: false));
        Assert.Equal("needs villagers.combat: off", VillagerWalks.FightingOff(n => n != "villagers.combat", _ => "off", true));
    }

    [Fact]
    public void Display_names_are_never_empty()
    {
        foreach (var state in Enum.GetValues<VillagerWalkState>())
        {
            Assert.False(string.IsNullOrWhiteSpace(new VillagerWalkResult(state, null, null).DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(state.DisplayName()));
        }
        var s = new Script();
        Assert.Equal("Unknown", ((VillagerWalkState)999).DisplayName());
        Assert.StartsWith("Walk of villager 41", s.W.Start(Ann, Far, 1).DisplayName);
    }

    private static ModContext TestMod(string id) =>
        new(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());

    [Fact]
    public void Superseding_a_post_observation_can_finish_immediately_when_in_range()
    {
        var hold = new VillagerFightOrder.Hold(Far);
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, hold, EntityId.None), PathRefused = true };
        var first = s.W.Start(Ann, Far, 1);
        s.Step();
        Assert.Equal(VillagerWalkState.Walking, first.State);
        var next = s.W.Start(Ann, Home, 1);
        Assert.Equal(VillagerWalkState.Superseded, Result(first).State);
        Assert.Equal(VillagerWalkState.Arrived, Result(next).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void Cancel_after_a_replacement_order_does_not_resume_or_clear_the_new_post()
    {
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Watch(Far), EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Home), EntityId.None);
        w.Cancel();
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
        Assert.Empty(s.GoTos);
    }

    [Fact]
    public void A_detour_does_not_borrow_a_hold_or_an_alarmed_watch()
    {
        var s = new Script();
        foreach (var order in new VillagerFightOrder[] { new VillagerFightOrder.Hold(Post), new VillagerFightOrder.Watch(Post) })
        {
            s.Fight = new(VillagerCombatMode.Fighting, order, EntityId.None);
            Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
            Assert.Empty(s.Paths);
            Assert.Empty(s.GoTos);
            Assert.Equal(0, s.Holds);
        }
    }

    [Fact]
    public void A_fighter_losing_post_control_cannot_claim_arrival()
    {
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Watch(Post), EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, Post, 1);
        s.Step();
        s.W.CanSteer = _ => false;
        s.At[Ann.Entity] = Post;
        s.Step(5000);
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        Assert.Empty(s.GoTos);
    }

    [Fact]
    public void Reissuing_the_same_record_has_its_own_generation()
    {
        var order = new VillagerFightOrder.Hold(Far);
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, order, EntityId.None, new object()), PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.Fight = new(VillagerCombatMode.Fighting, order, EntityId.None, new object());
        s.Step();
        Assert.Equal(VillagerWalkState.Superseded, Result(w).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void A_fighter_cannot_arrive_outside_the_requested_3D_radius()
    {
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(new WorldPosition(0, 1.4, 0)), EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, new WorldPosition(0, 1.4, 0), 1);
        s.Step();
        Assert.False(w.Completion.IsCompleted);
        s.At[Ann.Entity] = new WorldPosition(0, 0.5, 0);
        s.Step();
        Assert.True(Result(w).Ok);
    }

    [Fact]
    public void Enemy_walk_requires_a_live_worker_skip_owner_features_and_no_guard()
    {
        var order = new VillagerFightOrder.Hold(Far);
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, order, EntityId.None, Ready: false) };
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        s.Fight = new(VillagerCombatMode.Fighting, order, EntityId.None, Owner: TestMod("foreign"));
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        s.Fight = new(VillagerCombatMode.Fighting, order, EntityId.None);
        var w = s.W.Start(Ann, Far, 1);
        s.W.CanSteer = _ => false;
        s.Answer(QueryPathStatus.Found, true);
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        Assert.Empty(s.GoTos);
        const EnemyFeatures both = EnemyFeatures.Move | EnemyFeatures.ReturnHome;
        Assert.True(VillagerWalkDriver.AllowsReturn(EnemyState.Idle, EntityId.None, both));
        Assert.False(VillagerWalkDriver.AllowsReturn(EnemyState.Combat, EntityId.None, both));
        Assert.False(VillagerWalkDriver.AllowsReturn(EnemyState.Idle, new EntityId(5), both));
        Assert.False(VillagerWalkDriver.AllowsReturn(EnemyState.Idle, EntityId.None, EnemyFeatures.Move));
        Assert.False(VillagerWalkDriver.AllowsReturn(EnemyState.Idle, EntityId.None, EnemyFeatures.ReturnHome));
    }

    [Fact]
    public void Supersession_callback_cannot_orphan_a_newer_walk()
    {
        var s = new Script();
        var first = s.W.Start(Ann, Far, 1);
        VillagerWalk? last = null;
        first.Completion.ContinueWith(_ => last = s.W.Start(Ann, Post, 1), TaskContinuationOptions.ExecuteSynchronously);
        var middle = s.W.Start(Ann, Far, 1);
        Assert.NotNull(last);
        Assert.Equal(VillagerWalkState.Superseded, Result(middle).State);
        Assert.False(last!.Completion.IsCompleted);
        last.Dispose();
        Assert.Equal(0, s.W.Count);
        Assert.Equal(s.Holds, s.Unholds);
        Assert.Equal(s.Paths.Count, s.Cancels.Count);
    }

    [Fact]
    public void A_manual_command_during_supersession_beats_the_outer_start()
    {
        var s = new Script();
        var first = s.W.Start(Ann, Far, 1);
        first.Completion.ContinueWith(_ => s.W.ChangeOrder(Ann.Entity, "Stay")?.Dispose(), TaskContinuationOptions.ExecuteSynchronously);
        var middle = s.W.Start(Ann, Far, 1);
        Assert.Equal(VillagerWalkState.Superseded, Result(middle).State);
        Assert.Equal(0, s.W.Count);
        Assert.Single(s.Paths);
    }

    [Fact]
    public void Timeout_cancel_reentry_preserves_the_terminal_state_and_drops_one_ticket()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.W.CancelPath = id => { s.Cancels.Add(id); w.Cancel(); };
        s.Step(VillagerWalks.PathWaitMs);
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
        Assert.Equal(Result(w).State, w.State);
        Assert.Equal([70ul], s.Cancels);
        Assert.Empty(s.GoTos);
    }

    [Fact]
    public void A_disposed_mod_cannot_restart_from_its_unload_callback()
    {
        var s = new Script { Mod = TestMod("retired") };
        var first = s.W.Start(Ann, Far, 1);
        VillagerWalk? again = null;
        first.Completion.ContinueWith(_ => again = s.W.Start(Ann, Post, 1), TaskContinuationOptions.ExecuteSynchronously);
        s.Retired[0]();
        Assert.NotNull(again);
        Assert.Equal(VillagerWalkState.Canceled, Result(again!).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void World_stop_does_not_accept_a_walk_from_completion()
    {
        var s = new Script();
        var first = s.W.Start(Ann, Far, 1);
        VillagerWalk? again = null;
        first.Completion.ContinueWith(_ => again = s.W.Start(Ann, Post, 1), TaskContinuationOptions.ExecuteSynchronously);
        s.W.Clear();
        Assert.NotNull(again);
        Assert.Equal(VillagerWalkState.Unavailable, Result(again!).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void Host_client_ticks_and_background_retirement_leave_all_mutation_to_the_server()
    {
        var s = new Script { Mod = TestMod("a") };
        var w = s.W.Start(Ann, Far, 1);
        s.W.ServerThread = () => false;
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Far, 1)).State);
        s.W.ChangeOrder(Ann.Entity, "GoTo", stop: false)?.Dispose();
        s.Retired.Single()();
        s.Step();
        Assert.False(w.Completion.IsCompleted);
        s.W.ServerThread = () => true;
        s.Step();
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
        Assert.Single(s.Cancels);
    }

    [Fact]
    public void Reused_entity_and_roster_ids_cannot_inherit_a_walk_or_supply_arrival()
    {
        var s = new Script();
        var first = s.W.Start(Ann, Far, 1);
        s.Answer(QueryPathStatus.Found, true);
        s.W.IncarnationOf = _ => 2;
        s.At[Ann.Entity] = Far;
        s.Step(5000);
        Assert.Equal(VillagerWalkState.Gone, Result(first).State);
        Assert.Null(Result(first).Position);
        Assert.Empty(s.GoTos);
        s.W.IncarnationOf = _ => 0;
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Post, 1)).State);
        Assert.Equal(1, s.Holds);
    }

    [Fact]
    public void Path_cancel_uses_the_original_mod_and_restores_the_caller()
    {
        var s = new Script { Mod = TestMod("a") };
        var outer = ModContext.CurrentMod;
        var w = s.W.Start(Ann, Far, 1);
        ModContext? owner = null;
        s.W.CancelPath = _ => owner = ModContext.CurrentMod;
        s.W.ChangeOrder(Ann.Entity, "Release")?.Dispose();
        Assert.Same(s.Mod, owner);
        Assert.Same(outer, ModContext.CurrentMod);
        Assert.Equal(VillagerWalkState.Superseded, Result(w).State);
    }

    [Fact]
    public void An_immediate_out_of_grid_answer_or_mismatched_ticket_never_drives()
    {
        foreach (var request in new ulong[] { 0, 100 })
        {
            var s = new Script();
            s.W.RequestPath = (_, _, _) => (0, Task.FromResult(new QueryPathResult(false, "refused", request, 0,
                QueryPathStatus.OutOfGrid, null, false, [], 0, 0)));
            var w = s.W.Start(Ann, Far, 1);
            s.Step();
            Assert.Equal(request == 0 ? VillagerWalkState.Unreachable : VillagerWalkState.Interrupted, Result(w).State);
            Assert.Empty(s.GoTos);
        }
    }

    [Fact]
    public void One_leash_release_does_not_drop_another_walks_layer()
    {
        var s = new Script { PathRefused = true };
        var ben = new Villager(new EntityId(42), 42);
        s.Npc[ben.Entity] = ben.NpcId;
        s.At[ben.Entity] = Home;
        s.W.LeashOf = _ => 51;  // two independent original ranges
        var one = s.W.Start(Ann, Far, 1);
        var two = s.W.Start(ben, Far, 1);
        s.Step();
        Assert.Equal(2, s.Widens.Count);
        var released = new List<ulong>();
        s.W.ReleaseLeash = w => released.Add(w.NativeOwner.Native);
        one.Cancel();
        s.Step();
        Assert.NotEqual(one.NativeOwner.Native, two.NativeOwner.Native);
        Assert.Equal([one.NativeOwner.Native], released);
        Assert.False(two.Completion.IsCompleted);
    }

    [Fact]
    public void A_refused_command_does_not_leak_the_hold_or_strand_completion()
    {
        var s = new Script { PathRefused = true };
        s.W.SendGoTo = (_, _) => throw new InvalidOperationException("no NPC commands");
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, Result(w).State);
        Assert.Equal(0, s.W.Count);
        Assert.Equal(1, s.Unholds);
        Assert.Equal(1, s.Narrows);
    }

    [Fact]
    public void Failure_to_widen_the_leash_prevents_a_walk_beyond_it()
    {
        var s = new Script { PathRefused = true };
        s.W.Widen = (_, _) => false;
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, Result(w).State);
        Assert.Empty(s.GoTos);
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void A_walk_preserves_home_even_over_an_opted_out_follow_then_restores_that_option()
    {
        var h = new VillagerHolds
        {
            Session = () => 3, NativeFlags = () => VillagerHolds.NoRoam | VillagerHolds.KeepHome,
            NativeHoldWith = (_, _) => true, NativeRelease = _ => { },
        };
        h.Retain(Ann.Entity, Ann.NpcId, VillagerHolds.ForFollow, keepHome: false);
        Assert.False(h.KeepsHome(Ann.Entity));
        h.Retain(Ann.Entity, Ann.NpcId, VillagerHolds.ForWalk);
        Assert.True(h.WalkReady(Ann.Entity));
        h.Drop(Ann.Entity, VillagerHolds.ForWalk);
        Assert.False(h.KeepsHome(Ann.Entity));
        Assert.True(h.NativeOn(Ann.Entity));
    }

    [Fact]
    public void Missing_hold_flags_refuse_before_path_admission_and_cancel_survives_a_refused_stop()
    {
        var s = new Script();
        s.W.HeldForWalk = _ => false;
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Far, 1)).State);
        Assert.Empty(s.Paths);
        Assert.Equal(1, s.Unholds);
        s.W.HeldForWalk = _ => true;
        s.PathRefused = true;
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.W.StopWorker = (_, _) => throw new InvalidOperationException("no NPC commands");
        w.Cancel();
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
        Assert.Contains("Stop refused", Result(w).Reason);
        Assert.Equal(2, s.Unholds);
    }

    [Fact]
    public void A_worker_that_takes_a_task_during_the_query_keeps_it()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.State = VillagerState.Sleep;
        s.Answer(QueryPathStatus.Found, reaches: true);
        s.Step();
        Assert.Empty(s.GoTos);
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void A_roaming_worker_that_does_not_move_eventually_stalls()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.State = VillagerState.Roam;
        for (var i = 0; i < 4; i++) s.Step(VillagerWalks.StallMs);
        Assert.Equal(VillagerWalkState.Stalled, Result(w).State);
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void A_large_arrival_radius_does_not_override_the_single_query_limit()
    {
        var s = new Script();
        Assert.Equal(VillagerWalkState.Unreachable, Result(s.W.Start(Ann, new WorldPosition(201, 0, 0), 250)).State);
        Assert.Equal(VillagerWalkState.PathPending, s.W.Start(Ann, new WorldPosition(200, 0, 0), 1).State);
    }

    [Fact]
    public void An_expiring_HoldAt_drops_only_its_own_reason_during_the_walk()
    {
        long now = 0;
        var commands = 0;
        var h = new VillagerHolds
        {
            Clock = () => now, Session = () => 3, CurrentMod = () => null, Available = () => true,
            NativeFlags = () => VillagerHolds.KeepHome | VillagerHolds.NoRoam,
            NativeHoldWith = (_, _) => true, NativeRelease = _ => { },
            PositionOf = _ => Home, HomeOf = _ => Home, LeashOf = _ => 51,
            TeleportsOf = _ => 0, StateOf = _ => VillagerState.Idle,
            SendGoTo = (_, _) => commands++, Walking = _ => true,
        };
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Boot();
        kiln.Run(() => h.Start(Ann, Post, TimeSpan.FromMilliseconds(500)));
        h.Retain(Ann.Entity, Ann.NpcId, VillagerHolds.ForWalk);
        now = 501;
        h.Pump();
        Assert.False(h.IsHeld(Ann.Entity));
        Assert.True(h.WalkReady(Ann.Entity));
        h.AfterWalk(Ann.Entity);
        h.Pump();
        Assert.Equal(1, commands);
    }

    [Fact]
    public void A_follow_checks_ownership_and_target_departure_while_steering_is_suspended()
    {
        var game = new FakeVillagerWorld();
        var ann = game.Add(41, Home);
        var target = new EntityId(5);
        game.Others[target] = Post;
        var f = new VillagerFollows(game);
        f.Follow(ann, target, 4, 40, null);
        Assert.False(f.CanPause(ann.Entity, TestMod("other")));
        var s = new Script();
        s.Npc[ann.Entity] = ann.NpcId;
        s.W.CanPause = f.CanPause;
        var w = s.W.Start(ann, Far, 1);
        Assert.Equal(VillagerWalkState.PathPending, w.State);
        game.Others.Remove(target);
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        Assert.Empty(s.GoTos);
        f.Pump();
        Assert.Equal(0, f.Count);
    }

    [Fact]
    public void An_expired_spot_range_is_replaced_only_if_the_walk_still_needs_it()
    {
        var s = new Script { PathRefused = true, Leash = 175 };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        Assert.Empty(s.Widens);
        s.Leash = 51;
        s.Step();
        s.Step();
        Assert.Single(s.Widens);
        w.Cancel();
        Assert.Equal(1, s.Narrows);
    }

    [Fact]
    public void A_large_radius_releases_the_worker_at_the_observed_arrival_point()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 55);
        s.Step();
        s.State = VillagerState.Roam;
        var here = new WorldPosition(6, 0, 0);
        s.At[Ann.Entity] = here;
        s.Step();
        Assert.Equal(VillagerWalkState.Arrived, Result(w).State);
        Assert.Equal([Far, here], s.GoTos);
    }

    [Fact]
    public void A_refused_cleanup_does_not_strand_a_hold_or_another_walk()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.W.ReleaseLeash = _ => throw new InvalidOperationException("range unavailable");
        w.Cancel();
        Assert.Equal(1, s.Unholds);
        Assert.Equal(VillagerWalkState.Canceled, Result(w).State);
        Assert.Contains("range unavailable", Result(w).Reason);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void An_inspect_refusal_ends_observation_without_touching_the_order()
    {
        var hold = new VillagerFightOrder.Hold(Far);
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, hold, EntityId.None), PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        s.W.FightOf = _ => throw new InvalidOperationException("cannot inspect");
        s.Step();
        Assert.Empty(s.GoTos);
        Assert.Equal(VillagerWalkState.Unavailable, Result(w).State);
        Assert.Equal(0, s.W.Count);
    }

    [Theory]
    [InlineData(QueryPathStatus.MalformedResult)]
    [InlineData((QueryPathStatus)999)]
    public void Losing_the_query_service_or_receiving_an_unknown_answer_cannot_authorize_movement(QueryPathStatus status)
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.Answer(status);
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, Result(w).State);
        s.W.RequestPath = (_, _, _) => throw new InvalidOperationException("no path service");
        var second = s.W.Start(Ann, Far, 1);
        Assert.Equal(VillagerWalkState.Unavailable, Result(second).State);
        Assert.Empty(s.GoTos);
        Assert.Equal(2, s.Unholds);
    }

    [Fact]
    public void Menu_host_A_join_host_B_and_reopening_A_isolate_pending_paths_in_one_controller()
    {
        var s = new Script();
        var server = false;
        s.W.ServerLive = () => server;
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Far, 1)).State);
        server = true;
        var a = s.W.Start(Ann, Far, 1);
        var oldA = s.PathDone!;
        s.W.Clear();
        server = false;
        s.Session++;
        s.W.ServerThread = () => false;
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Far, 1)).State);
        Assert.Equal(VillagerWalkState.Interrupted, Result(a).State);
        s.W.ServerThread = () => true;
        server = true;
        s.Session++;
        var b = s.W.Start(Ann, Post, 1);
        var oldB = s.PathDone!;
        s.W.Clear();
        s.Session++;
        s.NextRequest = 70;  // same ticket and entity numbers, different world
        var back = s.W.Start(Ann, Far, 1);
        oldA.SetResult(new QueryPathResult(true, null, 70, 1, QueryPathStatus.Found, null, true, [], 0, 1));
        oldB.SetResult(new QueryPathResult(false, null, 71, 2, QueryPathStatus.NoPath, null, false, [], 0, 1));
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(b).State);
        Assert.Equal(VillagerWalkState.PathPending, back.State);
        Assert.Empty(s.GoTos);
        s.Answer(QueryPathStatus.Found, true);
        s.Step();
        Assert.Equal([Far], s.GoTos);
        back.Cancel();
        Assert.Equal(s.Holds, s.Unholds);
        Assert.Equal([70ul, 71ul], s.Cancels);
    }

    [Fact]
    public void Inline_completion_cannot_take_the_pumps_or_the_superseding_mods_identity()
    {
        var s = new Script();
        var owner = TestMod("walk-owner");
        var other = TestMod("other");
        var saved = ModContext.CurrentMod;
        try
        {
            s.W.CurrentMod = () => ModContext.CurrentMod;
            ModContext.CurrentMod = owner;
            var w = s.W.Start(Ann, Far, 1);
            ModContext? observed = null;
            VillagerWalk? again = null;
            w.Completion.ContinueWith(_ =>
            {
                observed = ModContext.CurrentMod;
                again = s.W.Start(Ann, Post, 1);
            }, TaskContinuationOptions.ExecuteSynchronously);
            ModContext.CurrentMod = other;
            owner.Retire();
            s.Step();
            Assert.Same(owner, observed);
            Assert.Same(other, ModContext.CurrentMod);
            Assert.Equal(VillagerWalkState.Canceled, Result(again!).State);
            Assert.Equal(0, s.W.Count);
        }
        finally { ModContext.CurrentMod = saved; }
    }

    [Theory]
    [InlineData("RealmUnsupported")]
    [InlineData("ServiceUnavailable")]
    [InlineData("MalformedNativeUpdate")]
    public void The_path_pumps_generic_failure_never_drives(string reason)
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.PathDone!.SetResult(new QueryPathResult(false, reason, 70, 1, QueryPathStatus.Refused, null, false, [], 0, 0));
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, w.State);
        Assert.Empty(s.GoTos);
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void An_inspection_refusal_cannot_strand_a_new_lease()
    {
        var s = new Script();
        s.W.TeleportsOf = _ => throw new InvalidOperationException("counter unavailable");
        var w = s.W.Start(Ann, Far, 1);
        Assert.Equal(VillagerWalkState.Unavailable, Result(w).State);
        Assert.Equal(0, s.W.Count);
        Assert.Empty(s.Paths);
        Assert.Equal(s.Holds, s.Unholds);
        s.W.TeleportsOf = _ => 0;
        s.W.PositionOf = _ => throw new NotSupportedException("world unavailable");
        Assert.Equal(VillagerWalkState.Unavailable, Result(s.W.Start(Ann, Post, 1)).State);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void Losing_keep_home_after_admission_stops_the_worker_and_drops_the_hold()
    {
        var s = new Script { PathRefused = true };
        uint flags = VillagerHolds.NoRoam | VillagerHolds.KeepHome;
        var holds = new VillagerHolds
        {
            Session = () => s.Session, NativeFlags = () => flags,
            NativeHoldWith = (_, _) => true, NativeRelease = _ => s.Unholds++,
        };
        s.W.Hold = v => holds.Retain(v.Entity, v.NpcId, VillagerHolds.ForWalk);
        s.W.HeldForWalk = holds.WalkReady;
        s.W.Unhold = e => holds.Drop(e, VillagerHolds.ForWalk);
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        flags = VillagerHolds.NoRoam;
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, w.State);
        Assert.Equal([Far, Home], s.GoTos);
        Assert.Equal(1, s.Unholds);
    }

    [Fact]
    public void A_later_smaller_layer_or_home_change_cannot_shorten_a_walk_in_progress()
    {
        var s = new Script { PathRefused = true };
        var home = Home;
        s.W.HomeOf = _ => home;
        var w = s.W.Start(Ann, Far, 1);
        s.Step();
        Assert.Single(s.Widens);
        s.Leash = 10;
        s.W.RangesChanged(Ann.Entity);
        Assert.True(s.Leash > 60);
        home = new WorldPosition(-500, 0, 0);
        s.Step();
        Assert.True(s.Leash > 560);
        s.Leash = 10;
        s.W.Widen = (_, _) => false;
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, w.State);
        Assert.Equal(1, s.Narrows);
        Assert.Equal([Far, Home], s.GoTos);
    }

    [Fact]
    public void Release_cannot_remove_the_follow_issued_by_a_walk_completion()
    {
        var previous = (Villagers.Walks, Villagers.Follows);
        try
        {
            var game = new FakeVillagerWorld();
            var ann = game.Add(41, Home);
            var target = new EntityId(5);
            game.Others[target] = Post;
            var s = new Script();
            s.Npc[ann.Entity] = ann.NpcId;
            Villagers.Walks = s.W;
            Villagers.Follows = new VillagerFollows(game);
            var first = s.W.Start(ann, Far, 1);
            first.Completion.ContinueWith(_ => Villagers.Follows.Follow(ann, target, 4, 40, null),
                TaskContinuationOptions.ExecuteSynchronously);
            ann.Release();
            Assert.Equal(VillagerWalkState.Superseded, Result(first).State);
            Assert.True(ann.IsFollowing);
        }
        finally { (Villagers.Walks, Villagers.Follows) = previous; }
    }

    [Fact]
    public void An_immediate_replacement_still_resets_the_paused_orders_progress()
    {
        var s = new Script();
        s.W.CivilianResume = _ => s.Resumes++;
        var first = s.W.Start(Ann, Far, 1);
        var second = s.W.Start(Ann, Home, 1);
        Assert.Equal(VillagerWalkState.Superseded, Result(first).State);
        Assert.Equal(VillagerWalkState.Arrived, Result(second).State);
        Assert.Equal(1, s.Resumes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Losing_the_driver_during_a_query_prevents_commands(bool fighter)
    {
        var s = new Script();
        if (fighter) s.Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Far), EntityId.None);
        var walk = s.W.Start(Ann, Far, 1);
        if (fighter) s.FightingOn = false;
        else s.WalkOn = false;
        s.Answer(QueryPathStatus.Found, true);
        s.Step();
        Assert.Equal(VillagerWalkState.Unavailable, walk.State);
        Assert.Empty(s.GoTos);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void The_walk_row_requires_the_entity_open_service()
    {
        Assert.Equal("needs world.ecs_read: off", VillagerWalks.WalkOff(n => n != WorldConcurrent.Capability, _ => "off"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reused_entity_can_start_before_the_old_walk_is_pumped(bool changedWorld)
    {
        var s = new Script { Mod = TestMod("first") };
        var first = s.W.Start(Ann, Far, 1);
        if (changedWorld) s.Session++;
        else s.W.IncarnationOf = _ => 2;
        s.Mod = TestMod("next");
        var next = s.W.Start(Ann, Post, 1);
        Assert.Equal(VillagerWalkState.PathPending, next.State);
        Assert.Equal(changedWorld ? VillagerWalkState.Interrupted : VillagerWalkState.Gone, Result(first).State);
        Assert.Null(Result(first).Position);
        next.Cancel();
    }

    [Fact]
    public void A_retiring_walk_callback_cannot_install_new_orders_after_owner_cleanup()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var owner = TestMod("retired-orders");
        VillagerCombatResult? fight = null;
        Exception? release = null;
        kiln.Run(() =>
        {
            var outer = ModContext.CurrentMod;
            try
            {
                ModContext.CurrentMod = owner;
                var walk = v.WalkTo(Post);
                walk.Completion.ContinueWith(_ =>
                {
                    fight = VillagerCombat.Fight(v, new VillagerFightOrder.Hold(Home));
                    release = Record.Exception(v.Release);
                }, TaskContinuationOptions.ExecuteSynchronously);
                owner.Retire();
            }
            finally { ModContext.CurrentMod = outer; }
        });
        Assert.False(fight?.Ok);
        Assert.IsType<InvalidOperationException>(release);
        Assert.Null(kiln.Run(() => VillagerCombat.Get(v)));
    }

    [Fact]
    public void Retiring_a_fighting_walk_off_the_server_thread_defers_both_drivers()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var owner = TestMod("retiring-fighter");
        using var walk = kiln.Run(() =>
        {
            var outer = ModContext.CurrentMod;
            try
            {
                ModContext.CurrentMod = owner;
                Assert.True(VillagerCombat.Fight(v, new VillagerFightOrder.Hold(Post)).Ok);
                return v.WalkTo(Post);
            }
            finally { ModContext.CurrentMod = outer; }
        });
        kiln.Step(10);
        var before = kiln.VillagerCombat.Calls.Count;
        Assert.False(Game.IsTickThread);
        owner.Retire();
        Assert.Equal(before, kiln.VillagerCombat.Calls.Count);
        Assert.False(walk.Completion.IsCompleted);
        kiln.Step();
        Assert.Equal(VillagerWalkState.Canceled, walk.State);
        Assert.Null(kiln.Run(() => VillagerCombat.Get(v)));
        Assert.False(kiln.VillagerCombat.WorkerSkipped(v));
    }

    [Fact]
    public void Worker_order_cleanup_also_waits_for_the_server_driver()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Boot();
        var mod = TestMod("retiring-worker");
        var game = new FakeVillagerWorld();
        var ben = game.Add(42, Home);
        var target = new EntityId(5);
        game.Others[target] = Post;
        var follows = new VillagerFollows(game);
        var h = new VillagerHolds
        {
            HooksWorldStop = true, CurrentMod = () => mod, Available = () => true,
            NativeFlags = () => VillagerHolds.KeepHome | VillagerHolds.NoRoam,
            NativeHoldWith = (_, _) => true, NativeRelease = _ => { },
            PositionOf = _ => Home, HomeOf = _ => Home, LeashOf = _ => 51,
            TeleportsOf = _ => 0, StateOf = _ => VillagerState.Idle, SendGoTo = (_, _) => { },
        };
        kiln.Run(() =>
        {
            follows.Follow(ben, target, 4, 40, mod);
            h.Start(Ann, Post, Timeout.InfiniteTimeSpan);
        });
        mod.Retire();
        game.Unload(mod);
        Assert.Equal(1, follows.Count);
        Assert.Equal(1, h.Count);
        kiln.Step();
        Assert.Equal(0, follows.Count);
        Assert.Equal(0, h.Count);
    }

    [Fact]
    public void A_foreign_walk_cannot_steal_the_reservation_during_replacement()
    {
        var s = new Script { Mod = TestMod("issuer") };
        var old = s.W.Start(Ann, Far, 1);
        VillagerWalk? foreign = null;
        old.Completion.ContinueWith(_ =>
        {
            s.Mod = TestMod("other");
            foreign = s.W.Start(Ann, Far, 1);
        }, TaskContinuationOptions.ExecuteSynchronously);
        var next = s.W.Start(Ann, Post, 1);
        Assert.NotNull(foreign);
        Assert.Equal(VillagerWalkState.Busy, Result(foreign).State);
        Assert.Equal(VillagerWalkState.PathPending, next.State);
        next.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_old_completion_cannot_issue_a_command_on_a_recycled_entity(bool newWorld)
    {
        var s = new Script();
        var old = s.W.Start(Ann, Far, 1);
        VillagerWalk? stale = null;
        old.Completion.ContinueWith(_ => stale = s.W.Start(Ann, Far, 1), TaskContinuationOptions.ExecuteSynchronously);
        if (newWorld) s.Session++;
        else s.W.IncarnationOf = _ => 2;
        var next = s.W.Start(Ann, Post, 1);
        Assert.Equal(newWorld ? VillagerWalkState.Interrupted : VillagerWalkState.Gone, Result(old).State);
        Assert.NotNull(stale);
        Assert.Equal(VillagerWalkState.Unavailable, Result(stale).State);
        Assert.Equal(VillagerWalkState.PathPending, next.State);
        Assert.Equal(Post, s.Paths.Last().Item3);
        next.Dispose();
    }

    [Fact]
    public void A_callback_for_a_recycled_villager_still_commands_other_live_villagers()
    {
        var s = new Script();
        var ben = new Villager(new EntityId(42), 42);
        s.At[ben.Entity] = Home;
        s.Npc[ben.Entity] = ben.NpcId;
        var old = s.W.Start(Ann, Far, 1);
        VillagerWalk? other = null, same = null;
        Exception? manualOther = null, manualSame = null;
        old.Completion.ContinueWith(_ =>
        {
            other = s.W.Start(ben, Post, 1);
            same = s.W.Start(Ann, Post, 1);
            manualOther = Record.Exception(() => s.W.Manual(ben.Entity, "GoTo", stop: false)?.Dispose());
            manualSame = Record.Exception(() => s.W.Manual(Ann.Entity, "GoTo", stop: false)?.Dispose());
        }, TaskContinuationOptions.ExecuteSynchronously);
        s.W.IncarnationOf = e => e == Ann.Entity ? 2u : 1u;
        s.Step();
        Assert.Equal(VillagerWalkState.Gone, Result(old).State);
        // Only the recycled entity is off limits: Ben's walk is accepted, then superseded by his own GoTo.
        Assert.Equal(VillagerWalkState.Superseded, Result(other!).State);
        Assert.Null(manualOther);
        Assert.Equal(VillagerWalkState.Unavailable, Result(same!).State);
        Assert.IsType<InvalidOperationException>(manualSame);
        Assert.Equal(0, s.W.Count);
    }

    [Fact]
    public void A_world_stop_closes_all_walks_before_delivering_any_callback()
    {
        var s = new Script();
        var ben = new Villager(new EntityId(42), 42);
        s.At[ben.Entity] = Home;
        s.Npc[ben.Entity] = ben.NpcId;
        var first = s.W.Start(Ann, Far, 1);
        var other = s.W.Start(ben, Post, 1);
        int? left = null;
        first.Completion.ContinueWith(_ =>
        {
            left = s.W.Count;
            other.Cancel();
        }, TaskContinuationOptions.ExecuteSynchronously);
        s.W.Clear();
        Assert.Equal(0, left);
        Assert.Equal(VillagerWalkState.Interrupted, Result(other).State);
        Assert.Equal(2, s.Unholds);
    }

    [Fact]
    public void A_manual_command_before_the_first_pump_of_a_new_world_retires_the_old_world()
    {
        var s = new Script();
        var old = s.W.Start(Ann, Far, 1);
        s.Session++;
        s.W.ChangeOrder(Ann.Entity, "Stay")?.Dispose();
        Assert.Equal(VillagerWalkState.Interrupted, Result(old).State);
        Assert.Empty(s.Cancels);
        Assert.Empty(s.GoTos);
    }

    [Fact]
    public void An_order_in_progress_cannot_lend_its_uncommitted_brain_to_a_callback()
    {
        var s = new Script();
        using (s.W.ChangeOrder(Ann.Entity, "new fighting order"))
        {
            var nested = s.W.Start(Ann, Far, 1);
            Assert.Equal(VillagerWalkState.Busy, Result(nested).State);
            Assert.Empty(s.Paths);
        }
        using var next = s.W.Start(Ann, Post, 1);
        Assert.Equal(VillagerWalkState.PathPending, next.State);
    }

    [Theory]
    [InlineData(EnemyState.Investigate)]
    [InlineData(EnemyState.FleeHome)]
    [InlineData(EnemyState.ControlledByAttack)]
    [InlineData(EnemyState.Dead)]
    [InlineData(EnemyState.Invalid)]
    public void A_return_cannot_be_queued_behind_an_unrelated_brain_task(EnemyState state) =>
        Assert.False(VillagerWalkDriver.AllowsReturn(state, EntityId.None, EnemyFeatures.Move | EnemyFeatures.ReturnHome));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Escort_and_attack_are_busy_even_without_the_optional_post_driver(bool escort)
    {
        var s = new Script { FightingOn = false };
        VillagerFightOrder order = escort ? new VillagerFightOrder.Escort(new EntityId(7)) : new VillagerFightOrder.Attack(new EntityId(8));
        s.Fight = new(VillagerCombatMode.Fighting, order, EntityId.None);
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
    }

    [Fact]
    public void A_fighter_cannot_skip_a_worker_order_owned_by_someone_else()
    {
        var s = new Script { Fight = new(VillagerCombatMode.Fighting, new VillagerFightOrder.Hold(Far), EntityId.None) };
        s.W.CanPause = (_, _) => false;
        Assert.Equal(VillagerWalkState.Busy, Result(s.W.Start(Ann, Far, 1)).State);
        Assert.Empty(s.Paths);
    }

    [Fact]
    public void A_timeout_that_loses_the_worker_does_not_interrupt_his_task()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.W.CancelPath = _ => s.State = VillagerState.Eating;
        s.Step(VillagerWalks.PathWaitMs);
        s.Step();
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
        Assert.Empty(s.GoTos);
    }

    [Fact]
    public void A_stale_path_cancellation_cannot_reauthorize_a_recycled_entity()
    {
        var s = new Script();
        var w = s.W.Start(Ann, Far, 1);
        s.W.CancelPath = _ => s.W.IncarnationOf = _ => 2;
        s.Step(VillagerWalks.PathWaitMs);
        s.Step();
        Assert.Equal(VillagerWalkState.Gone, Result(w).State);
        Assert.Empty(s.GoTos);
    }

    [Fact]
    public void A_second_worker_read_that_observes_a_task_never_issues_movement()
    {
        var s = new Script { PathRefused = true };
        var w = s.W.Start(Ann, Far, 1);
        s.W.Widen = (_, _) => { s.State = VillagerState.Eating; return true; };
        s.Step();
        Assert.Empty(s.GoTos);
        Assert.Equal(VillagerWalkState.Interrupted, Result(w).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void All_of_a_mods_walks_are_released_before_its_first_unload_completion(bool onServer)
    {
        var s = new Script { Mod = TestMod("issuer") };
        var ben = new Villager(new EntityId(42), 42);
        s.At[ben.Entity] = Home;
        s.Npc[ben.Entity] = ben.NpcId;
        var first = s.W.Start(Ann, Far, 1);
        var other = s.W.Start(ben, Post, 1);
        int? left = null;
        first.Completion.ContinueWith(_ => left = s.W.Count, TaskContinuationOptions.ExecuteSynchronously);
        s.Tick = onServer;
        s.Retired.Single()();
        s.Tick = true;
        s.Step();
        Assert.Equal(0, left);
        Assert.Equal(VillagerWalkState.Canceled, Result(other).State);
        Assert.Equal(2, s.Unholds);
    }

    [Fact]
    public void Replacement_cannot_adopt_an_incarnation_created_by_the_displaced_callback()
    {
        var s = new Script();
        var old = s.W.Start(Ann, Far, 1);
        old.Completion.ContinueWith(_ => s.W.IncarnationOf = _ => 2, TaskContinuationOptions.ExecuteSynchronously);
        var next = s.W.Start(Ann, Post, 1);
        Assert.Equal(VillagerWalkState.Gone, Result(next).State);
        Assert.Null(Result(next).Position);
        Assert.Single(s.Paths);
        Assert.Equal(0, s.W.Count);
        Assert.Equal(s.Holds, s.Unholds);
    }

    [Theory]
    [InlineData("order")]
    [InlineData("cancel")]
    [InlineData("session")]
    public void Deferred_completion_rechecks_identity_before_lending_authority_to_a_callback(string when)
    {
        var s = new Script();
        var old = s.W.Start(Ann, Far, 1);
        VillagerWalk? stale = null;
        old.Completion.ContinueWith(_ => stale = s.W.Start(Ann, Far, 1), TaskContinuationOptions.ExecuteSynchronously);
        using (s.W.ChangeOrder(Ann.Entity, "Stay"))
        {
            if (when == "cancel") s.W.CancelPath = _ => s.W.IncarnationOf = _ => 2;
            else if (when == "session") s.Session++;
            else s.W.IncarnationOf = _ => 2;
        }
        Assert.NotNull(stale);
        Assert.Equal(VillagerWalkState.Unavailable, Result(stale).State);
        Assert.Equal(when == "session" ? VillagerWalkState.Interrupted : VillagerWalkState.Gone, Result(old).State);
        Assert.Null(Result(old).Position);
        Assert.Equal(0, s.W.Count);
    }

    [Theory]
    [InlineData("stay")]
    [InlineData("follow")]
    [InlineData("target")]
    [InlineData("cancel")]
    [InlineData("ticket")]
    [InlineData("completion")]
    [InlineData("late-target")]
    public void A_suspended_order_never_steers_a_recycled_villager_or_target(string change)
    {
        var previous = (Villagers.Walks, Villagers.Follows);
        try
        {
            var game = new FakeVillagerWorld();
            var ann = game.Add(41, Home);
            var target = new EntityId(5);
            game.Others[target] = Far;
            var s = new Script();
            s.Npc[ann.Entity] = ann.NpcId;
            Villagers.Walks = s.W;
            Villagers.Follows = new VillagerFollows(game);
            s.W.CanPause = Villagers.Follows.CanPause;
            if (change == "stay") Villagers.Follows.Stay(ann, null);
            else Villagers.Follows.Follow(ann, target, 4, 40, null);
            var walk = s.W.Start(ann, Post, 1);
            Assert.Equal(VillagerWalkState.PathPending, walk.State);
            game.Commands.Clear();
            if (change == "stay") game.Of(ann).Position = Far;
            var recycled = change is "target" or "cancel" or "late-target" ? target : ann.Entity;
            void Recycle() => s.W.IncarnationOf = e => e == recycled ? 2u : 1u;
            if (change == "ticket") s.W.CancelPath = _ => Recycle();
            else if (change is "completion" or "late-target")
                walk.Completion.ContinueWith(_ => Recycle(), TaskContinuationOptions.ExecuteSynchronously);
            else Recycle();
            if (change is "cancel" or "ticket" or "completion" or "late-target") walk.Cancel();
            else s.Step();
            Villagers.Follows.Pump();
            Assert.DoesNotContain(game.Commands, c => c.StartsWith("goto") || c.StartsWith("teleport"));
            Assert.Equal(0, Villagers.Follows.Count);
            Assert.Equal(change switch
            {
                "cancel" or "completion" or "late-target" => VillagerWalkState.Canceled,
                "target" => VillagerWalkState.Interrupted,
                _ => VillagerWalkState.Gone,
            }, Result(walk).State);
        }
        finally { (Villagers.Walks, Villagers.Follows) = previous; }
    }

    [Fact]
    public void A_suspended_watch_is_forgotten_when_the_villager_is_recycled()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(v, new VillagerFightOrder.Watch(Home, 20))).Ok);
        using var walk = kiln.Run(() => v.WalkTo(Post));
        Assert.Equal(VillagerWalkState.PathPending, walk.State);
        Villagers.Walks.IncarnationOf = _ => uint.MaxValue;
        kiln.Step();
        Assert.Equal(VillagerWalkState.Gone, walk.State);
        Assert.Null(kiln.Run(() => VillagerCombat.Get(v)));
    }

    [Fact]
    public void Removing_a_covering_range_between_samples_cannot_expose_a_sent_walk()
    {
        var s = new Script { Leash = 170 };
        using var walk = s.W.Start(Ann, Far, 1);
        s.Answer(QueryPathStatus.Found, true);
        s.Step();
        Assert.Empty(s.Widens);
        s.Leash = 51;
        s.Step(1);
        Assert.Single(s.Widens);
    }

    [Fact]
    public void A_late_identity_check_cannot_drop_a_new_follow_using_the_same_entry()
    {
        var previous = (Villagers.Walks, Villagers.Follows);
        try
        {
            var game = new FakeVillagerWorld();
            var ann = game.Add(41, Home);
            var target = new EntityId(5);
            game.Others[target] = Far;
            var s = new Script();
            s.Npc[ann.Entity] = ann.NpcId;
            Villagers.Walks = s.W;
            Villagers.Follows = new VillagerFollows(game);
            Villagers.Follows.Follow(ann, target, 4, 40, null);
            using var walk = s.W.Start(ann, Post, 1);
            using (s.W.ChangeOrder(ann.Entity, "a new Follow"))
            {
                s.W.IncarnationOf = _ => 2;
                Villagers.Follows.Follow(ann, target, 4, 40, null);
            }
            Assert.Equal(VillagerWalkState.Gone, Result(walk).State);
            Assert.True(ann.IsFollowing);
        }
        finally { (Villagers.Walks, Villagers.Follows) = previous; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_managed_guard_order_precludes_worker_steering(bool alreadyGuarding)
    {
        var s = new Script { PathRefused = true };
        var guard = new Guarding.Order
        {
            Public = new GuardOrder(Ann.Entity, new EntityId(5), new GuardOptions(), "test"),
            Owner = Creatures.OwnerKey.Named("test"),
        };
        try
        {
            if (alreadyGuarding) Guarding.Orders.Add(Ann.Entity, guard);
            using var walk = s.W.Start(Ann, Far, 1);
            if (!alreadyGuarding)
            {
                s.Step();
                Guarding.Orders.Add(Ann.Entity, guard);
                s.Step(1);
            }
            Assert.Equal(alreadyGuarding ? VillagerWalkState.Busy : VillagerWalkState.Interrupted, walk.State);
            Assert.Equal(alreadyGuarding ? [] : new[] { Far }, s.GoTos);
        }
        finally { Guarding.Orders.Remove(Ann.Entity); }
    }
}

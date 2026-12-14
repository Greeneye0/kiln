// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class VillagerWalkFakeTests
{
    private static readonly WorldPosition Home = new(100, 5, 200), Target = new(108, 5, 200);

    [Fact]
    public async Task Hold_survives_walk_arrival_and_an_order_reissued_during_a_query_wins()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var hold = new VillagerFightOrder.Hold(Target);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(v, hold)).Ok);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        Assert.True(kiln.Run(() => Capabilities.Is(Villagers.WalkCapability)),
            kiln.Run(() => Capabilities.Why(Villagers.WalkCapability)));
        Assert.Equal(VillagerWalkState.PathPending, walk.State);
        kiln.Step(10);
        Assert.Equal(VillagerWalkState.Walking, walk.State);
        Assert.False(walk.Completion.IsCompleted);
        Assert.Contains(kiln.VillagerCombat.Calls, c => c.Contains("return to post"));
        kiln.SetVillagerPosition(v, Target);
        kiln.Step(10);
        Assert.True(walk.Completion.IsCompleted);
        Assert.True((await walk.Completion).Ok);
        Assert.Same(hold, kiln.Run(() => VillagerCombat.Get(v))!.Order);
        kiln.SetVillagerPosition(v, Home);
        using var back = kiln.Run(() => v.WalkTo(Target));
        Assert.True(kiln.Run(() => VillagerCombat.Order(v, hold)).Ok);
        kiln.Step(10);
        Assert.Equal(VillagerWalkState.Superseded, back.State);
        Assert.Same(hold, kiln.Run(() => VillagerCombat.Get(v))!.Order);
    }

    [Fact]
    public void A_calm_watch_interrupts_the_worker_walk_on_alarm()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var watch = new VillagerFightOrder.Watch(Home, 20);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(v, watch)).Ok);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        kiln.Step(10);
        Assert.Equal(VillagerWalkState.Walking, walk.State);
        kiln.VillagerCombat.AddHostile(Target);
        kiln.Step(40);
        Assert.Equal(VillagerWalkState.Interrupted, walk.State);
        Assert.Same(watch, kiln.Run(() => VillagerCombat.Get(v))!.Order);
        Assert.True(kiln.VillagerCombat.WorkerSkipped(v));
    }

    [Fact]
    public void Dispose_ends_the_civilian_move_and_a_new_harness_has_no_pending_walk()
    {
        VillagerWalk pending;
        using (var kiln = new KilnHarness())
        {
            kiln.Boot();
            var v = kiln.VillagerCombat.AddVillager(Home);
            var walk = kiln.Run(() => v.WalkTo(Target));
            kiln.Run(walk.Dispose);
            Assert.Equal(VillagerWalkState.Canceled, walk.State);
            pending = kiln.Run(() => v.WalkTo(Target));
        }
        Assert.True(pending.Completion.IsCompleted);
        using var next = new KilnHarness();
        next.Boot();
        var other = next.VillagerCombat.AddVillager(Home);
        using var another = next.Run(() => other.WalkTo(Target));
        Assert.Equal(VillagerWalkState.PathPending, another.State);
    }

    [Theory]
    [InlineData("same order")]
    [InlineData("stand")]
    [InlineData("down")]
    public void Post_observation_ends_before_the_next_game_update(string change)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var hold = new VillagerFightOrder.Hold(Target);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(v, hold)).Ok);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        kiln.Step(10);
        Assert.Contains(kiln.VillagerCombat.Calls, c => c.Contains("return to post"));
        if (change == "down") kiln.VillagerCombat.Down(v);
        else if (change == "stand") Assert.True(kiln.Run(() => VillagerCombat.Stand(v)).Ok);
        else Assert.True(kiln.Run(() => VillagerCombat.Order(v, hold)).Ok);
        Assert.Equal(change == "down" ? VillagerWalkState.Interrupted : VillagerWalkState.Superseded, walk.State);
        kiln.Step(10);
        Assert.True(walk.Completion.IsCompleted);
        Assert.Equal(change == "stand", kiln.Run(() => VillagerCombat.Get(v)) == null);
    }

    [Fact]
    public void A_fight_command_from_completion_beats_the_walk_being_started()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var first = kiln.Run(() => v.WalkTo(Target));
        VillagerCombatResult? command = null;
        first.Completion.ContinueWith(_ => command = VillagerCombat.Fight(v, new VillagerFightOrder.Hold(Home)),
            TaskContinuationOptions.ExecuteSynchronously);
        using var replacement = kiln.Run(() => v.WalkTo(Target));
        Assert.True(command?.Ok);
        Assert.Equal(VillagerWalkState.Superseded, replacement.State);
        Assert.IsType<VillagerFightOrder.Hold>(kiln.Run(() => VillagerCombat.Get(v))!.Order);
    }

    [Fact]
    public void Joined_clients_cannot_steer_a_villager()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.JoinedClient });
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        Assert.Equal(VillagerWalkState.Unavailable, walk.State);
    }

    [Fact]
    public void Stopping_the_host_ends_a_walk_before_disposing_the_harness()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient });
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        Assert.Equal(VillagerWalkState.PathPending, walk.State);
        kiln.Stop();
        Assert.True(walk.Completion.IsCompleted);
        Assert.Equal(VillagerWalkState.Interrupted, walk.State);
    }

    [Fact]
    public void Alarm_completion_can_replace_a_second_watch_before_its_turn_in_the_same_step()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var a = kiln.VillagerCombat.AddVillager(Home);
        var b = kiln.VillagerCombat.AddVillager(Home);
        var watch = new VillagerFightOrder.Watch(Home, 20);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(a, watch)).Ok);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(b, watch)).Ok);
        using var first = kiln.Run(() => a.WalkTo(Target));
        VillagerWalk? next = null;
        first.Completion.ContinueWith(_ =>
        {
            VillagerCombat.Stand(b);
            VillagerCombat.Fight(b, new VillagerFightOrder.Hold(Target));
            next = b.WalkTo(Target);
        }, TaskContinuationOptions.ExecuteSynchronously);
        kiln.VillagerCombat.AddHostile(Target);
        kiln.Step(40);
        Assert.Equal(VillagerWalkState.Interrupted, first.State);
        Assert.NotNull(next);
        Assert.Equal(VillagerWalkState.Walking, next.State);
        Assert.IsType<VillagerFightOrder.Hold>(kiln.Run(() => VillagerCombat.Get(b))!.Order);
    }

    [Fact]
    public void A_fighter_cannot_lend_its_home_or_return_queue_to_an_unrelated_destination()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var v = kiln.VillagerCombat.AddVillager(Home);
        var hold = new VillagerFightOrder.Hold(Home);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(v, hold)).Ok);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        kiln.Step(10);
        Assert.Equal(VillagerWalkState.Busy, walk.State);
        Assert.DoesNotContain(kiln.VillagerCombat.Calls, c => c.Contains("return to post"));
        Assert.Same(hold, kiln.Run(() => VillagerCombat.Get(v))!.Order);
    }
}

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
        var hold = new VillagerFightOrder.Hold(Home);
        Assert.True(kiln.Run(() => VillagerCombat.Fight(v, hold)).Ok);
        using var walk = kiln.Run(() => v.WalkTo(Target));
        Assert.True(kiln.Run(() => Capabilities.Is(Villagers.WalkCapability)),
            kiln.Run(() => Capabilities.Why(Villagers.WalkCapability)));
        Assert.Equal(VillagerWalkState.PathPending, walk.State);
        kiln.Step(10);
        Assert.Equal(VillagerWalkState.Walking, walk.State);
        Assert.False(walk.Completion.IsCompleted);
        Assert.Contains(kiln.VillagerCombat.Calls, c => c.Contains("walk fighter"));
        kiln.SetVillagerPosition(v, Target);
        kiln.Step(10);
        Assert.True(walk.Completion.IsCompleted);
        Assert.True((await walk.Completion).Ok);
        Assert.Same(hold, kiln.Run(() => VillagerCombat.Get(v))!.Order);
        using var back = kiln.Run(() => v.WalkTo(Home));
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
}

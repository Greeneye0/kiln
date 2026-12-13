// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace Paperwing.Tests;

public sealed class FlightRunTests
{
    [Fact]
    public void LateCleanupCannotRemoveTheNextWorldsFlight()
    {
        Assert.False(FlightRun.SpawnOptions.DespawnOnUnload);
        Assert.Equal(SpawnFlags.Transient, FlightRun.SpawnOptions.Flags);
        var slot = new FlightSlot();
        var old = slot.Begin();
        old.Body = new EntityRef(new EntityId(1024), 1);
        Assert.Throws<CommandException>(() => slot.Begin());
        Assert.True(slot.Finish(old));
        var current = slot.Begin();
        current.Body = old.Body with { Serial = 2 };
        Assert.False(slot.Finish(old));
        Assert.Same(current, slot.Current);
        Assert.True(slot.Finish(current));
        Assert.Null(slot.Current);
    }

    [Fact]
    public void StoppedSpawnCannotAttachToSlotOrClobberNextRun()
    {
        var slot = new FlightSlot();
        var old = slot.Begin();
        Assert.True(slot.Finish(old));
        var orphan = new EntityRef(new EntityId(1024), 1);
        Assert.False(slot.AttachBody(old, orphan));
        Assert.Equal(default, old.Body);
        var next = slot.Begin();
        Assert.False(slot.AttachBody(old, orphan));
        Assert.Equal(default, next.Body);
        var live = new EntityRef(new EntityId(1025), 2);
        Assert.True(slot.AttachBody(next, live));
        Assert.Equal(live, next.Body);
    }

    [Fact]
    public void ShutdownDuringReleaseCannotReleaseTwice()
    {
        var slot = new FlightSlot();
        var run = slot.Begin();
        run.Lease = new ControlLeaseId(12);
        Assert.Equal(new ControlLeaseId(12), run.TakeLease());
        Assert.Equal(default, run.TakeLease());
        Assert.True(slot.Finish(run));
        Assert.False(slot.Finish(run));
    }

    [Fact]
    public void WaitActiveCannotSilentlySwitchToAnotherGrant()
    {
        var run = new FlightRun { Body = new EntityRef(new EntityId(1024), 1), Lease = new ControlLeaseId(3) };
        var grant = new ControlLeaseSnapshot(new ControlBodyKey(1, 2, run.Body.Id), run.Lease, run.Lease,
            new ControlRequestId(4), ControlRole.PetFollow, ControlRole.PetFollow, ControlLeaseState.Active,
            ControlResultCode.Granted, 5, 6, 0, "granted");
        Assert.True(run.SameGrant(grant, grant));
        Assert.False(run.SameGrant(grant, grant with { TransitionSequence = 7 }));
        Assert.False(run.SameGrant(grant, grant with { Body = grant.Body with { BodyGeneration = 3 } }));
        Assert.False(run.SameGrant(grant, grant with { State = ControlLeaseState.Preempted }));
        Assert.False(run.SameGrant(grant, grant with { EffectiveRole = ControlRole.PetStay }));
        Assert.False(run.SameGrant(grant, null));
    }

    [Fact]
    public async Task TakeoffWaitsForGroundContactButRejectsAnAirborneHandoffOrLostAuthority()
    {
        var ticks = 0;
        Task Next() { ticks++; return Task.CompletedTask; }
        FlightState Start() => ticks == 0
            ? new(FlightPhase.Grounded, FlightResult.NotReady, 0, default, null)
            : new(FlightPhase.TakingOff, FlightResult.Accepted, 0, default, null);
        await FlightRun.TakeOff(Start, Next);
        Assert.Equal(1, ticks);
        await Assert.ThrowsAsync<CommandException>(() => FlightRun.TakeOff(
            () => new(FlightPhase.Airborne, FlightResult.Accepted, 0, default, 1), Next));
        await Assert.ThrowsAsync<CommandException>(() => FlightRun.TakeOff(
            () => new(FlightPhase.LostAuthority, FlightResult.NoAuthority, 0, default, null), Next));
        Assert.Equal(1, ticks);
        await Assert.ThrowsAsync<CommandException>(() => FlightRun.TakeOff(
            () => new(FlightPhase.Grounded, FlightResult.NotReady, 0, default, null), Next));
        Assert.InRange(ticks, 2, 181);
    }

    [Fact]
    public void RouteRequiresClimbAndAnActualTurn()
    {
        var start = new WorldPosition(0, 1, 0);
        var above = new WorldPosition(0, 3, 0);
        Assert.True(FlightRun.FollowedRoute(start, above, new(3, 3, 0), new(3, 3, 3)));
        Assert.True(FlightRun.FollowedRoute(start, above, new(3, 3, 0), new(6, 3, 2)));
        Assert.False(FlightRun.FollowedRoute(start, start, new(3, 1, 0), new(3, 1, 3)));
        Assert.False(FlightRun.FollowedRoute(start, above, new(3, 3, 3), new(6, 3, 6)));
        Assert.False(FlightRun.FollowedRoute(start, above, new(3, 3, 0), new(double.NaN, 3, 3)));
        Assert.False(FlightRun.FollowedRoute(start, above, new(3, 3, 0), new(3, double.NaN, 3)));
    }
}

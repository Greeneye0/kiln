// SPDX-License-Identifier: MIT
// Late calls into Kiln.CreatureControl (Kiln 1.0, the late-call plan's R3): code of a mod that already unloaded (its thread,
// a timer, an await) asks the broker nothing and answers each member's "nothing" value. Before 1.0 such a call on the tick
// took request ids, leased, waited, released, drove and spawned movers under the gone mod's owner, and subscribed its
// cleanup on the retired mod (where it never runs); from a thread it threw the tick-thread check.
using System.Collections.Concurrent;
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreatureControlTests;

public sealed class CreatureControlLateTests
{
    [Fact]
    public void A_late_call_of_an_unloaded_mod_asks_the_broker_nothing()
    {
        var kiln = new KilnHarness();
        using var cleanup = kiln;
        kiln.Boot();
        kiln.Step(2);
        var body = new EntityRef(kiln.Entities.Create(new WorldPosition(10, 0, 10)), 0);
        var old = HostAccess.CreateContext(new ModInfo("control-late", "Control late", "1", ""), Backend.Current.OwnerCreate("control-late"), "");
        // a lease the mod took while it was loaded, kept by its code
        var lease = kiln.Run(() =>
        {
            ModContext.CurrentMod = old;
            try { return CreatureControl.Acquire(body, ControlRole.PetFollow, CreatureControl.NewRequestId()); }
            finally { ModContext.CurrentMod = null; }
        });
        Assert.True(lease.Ok, lease.Reason);
        kiln.Step(3);
        var authority = kiln.Run(() => CreatureControl.Inspect(lease.Lease))!;
        Assert.True(authority.CanDrive);

        var answers = new ConcurrentQueue<string>();
        var calls = () => kiln.CreatureControl.Calls.Count;
        // on the harness's tick thread: the OnTick shape is a dead mod's code on the tick, which passes the tick check
        kiln.Run(() =>
        {
            LateCalls.LateCall(old, () => answers.Enqueue("id " + CreatureControl.NewRequestId().Value), calls);
            LateCalls.LateCall(old, () =>
            {
                var r = CreatureControl.Acquire(body, ControlRole.PetFollow, default);  // the id a late NewRequestId answers
                answers.Enqueue($"acquire {r.Ok} {r.Reason}");
            }, calls);
            LateCalls.LateCall(old, () =>
            {
                var r = CreatureControl.WaitActive(lease.Lease);
                answers.Enqueue($"wait {r.IsCompletedSuccessfully && r.Result.Ok} {r.Result.Reason}");
            }, calls);
            LateCalls.LateCall(old, () =>
            {
                var r = CreatureControl.Release(lease.Lease);
                answers.Enqueue($"release {r.IsCompletedSuccessfully && r.Result.Ok} {r.Result.Reason}");
            }, calls);
            LateCalls.LateCall(old, () => answers.Enqueue("drive " + CreatureControl.DriveGround(authority, new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Walk))), calls);
            LateCalls.LateCall(old, () => answers.Enqueue("fly " + CreatureControl.DriveFlight(authority, Vector3.UnitX, Vector3.UnitX)), calls);
            LateCalls.LateCall(old, () => answers.Enqueue("start " + CreatureControl.StartFlight(authority).Result), calls);
            LateCalls.LateCall(old, () => answers.Enqueue("start " + CreatureControl.StartFlight(authority, new FlightProfile(8, 4, 20, 14)).Result), calls);
            LateCalls.LateCall(old, () => answers.Enqueue("start " + CreatureControl.StartMomentumFlight(authority).Result), calls);
            LateCalls.LateCall(old, () => answers.Enqueue("inspect " + CreatureControl.InspectFlight(authority).Result), calls);
            LateCalls.LateCall(old, () => answers.Enqueue("land " + CreatureControl.LandFlight(authority, new WorldPosition(10, 0, 10)).Result), calls);
            LateCalls.LateCall(old, () =>
            {
                var r = CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", new WorldPosition(12, 0, 12));
                answers.Enqueue($"mover {r.Ok} {r.Reason}");
            }, calls);
            LateCalls.LateCall(old, () => answers.Enqueue("retire " + new GroundMover("Cart", authority).Retire()), calls);
        });

        // each member three times (on the tick, a thread with the dead mod, a thread with no mod under its flow)
        var expected = new[]
        {
            "id 0", "acquire False the mod owner was retired", "wait False the mod owner was retired",
            "release False the mod owner was retired", "drive NoAuthority", "fly NoAuthority", "start NoAuthority", "start NoAuthority",
            "start NoAuthority", "inspect NoAuthority", "land NoAuthority", "mover False the mod owner was retired", "retire False",
        }.SelectMany(a => Enumerable.Repeat(a, 3));
        Assert.Equal(expected, answers);
    }
}

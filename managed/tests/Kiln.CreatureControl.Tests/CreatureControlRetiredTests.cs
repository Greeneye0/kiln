// SPDX-License-Identifier: MIT
// Late calls R6 (DECISIONS 12-21 "the retired instance keeps its 33.23 throw everywhere" and "Late calls R6: the retired
// instance keeps 33.23's checks and throws, then does nothing"; review3 For R6 B7, B8, C14, C15): the unloading instance's own
// call (Kiln running the mod's code as it unloads, the instance on the thread) reaches every check 0.2.0-dev.33.23 made before
// it acted, in that order, each throwing as it did: on a worker the tick-thread refusal, Acquire's argument checks. Then it
// asks the broker nothing. NewRequestId still hands it an id (a counter, no world change), as 33.23 did. The late shapes (its
// own thread, a timer, an await, a boot author's code after OnBoot): CreatureControlLateTests.
using System.Collections.Concurrent;
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreatureControlTests;

public sealed class CreatureControlRetiredTests
{
    [Fact]
    public void The_retired_instance_gets_33_23s_checks_and_throws_and_then_asks_the_broker_nothing()
    {
        var kiln = new KilnHarness();
        using var cleanup = kiln;
        kiln.Boot();
        kiln.Step(2);
        var body = new EntityRef(kiln.Entities.Create(new WorldPosition(10, 0, 10)), 0);
        var old = HostAccess.CreateContext(new ModInfo("control-retired", "Control retired", "1", ""), Backend.Current.OwnerCreate("control-retired"), "");
        var lease = kiln.Run(() => Under(old, () => CreatureControl.Acquire(body, ControlRole.PetFollow, CreatureControl.NewRequestId())));
        Assert.True(lease.Ok, lease.Reason);
        kiln.Step(3);
        var authority = kiln.Run(() => CreatureControl.Inspect(lease.Lease))!;
        Assert.True(authority.CanDrive);
        kiln.Run(() => old.Retire());  // its unload (the leases it held are released by it, as before)
        kiln.Step(1);
        var calls = () => kiln.CreatureControl.Calls.Count;

        // T: the retired instance on the tick. NewRequestId takes its id from the broker as 33.23 did (one call).
        var before = kiln.Run(calls);
        var id = kiln.Run(() => Under(old, CreatureControl.NewRequestId));
        Assert.NotEqual(0ul, id.Value);
        Assert.Equal(before + 1, kiln.Run(calls));
        var members = Members(body, lease.Lease, authority, id);
        var onTick = kiln.Run(() =>
        {
            var answers = new List<string>();
            foreach (var (_, call) in members)
            {
                string? answer = null;
                LateCalls.LateCall(old, () => answer = Try(call), calls, LateCallShapes.OnTick);
                answers.Add(answer!);
            }
            return answers;
        });
        Assert.Equal(
        [
            "ArgumentException: request id 0 (Parameter 'requestId')",  // 33.23's argument check, before anything else
            "acquire False the mod owner was retired",
            "wait False the mod owner was retired",
            "release False the mod owner was retired",
            // StartFlight(authority) and StartMomentumFlight(authority) answer 33.23's Unavailable first: the harness has no
            // flight profiles (Caps.FlightProfiles off), which 33.23 checked before anything else after the tick
            "drive NoAuthority", "fly NoAuthority", "start Unavailable", "start NoAuthority", "start Unavailable",
            "inspect NoAuthority", "land NoAuthority",
            "mover False the mod owner was retired", "retire False",
        ], onTick);

        // Tw: the retired instance on a worker: 33.23's tick-thread refusal (Acquire's argument check comes first)
        var onWorker = kiln.Run(() =>
        {
            var answers = new List<string>();
            foreach (var (_, call) in members)
            {
                string? answer = null;
                LateCalls.LateCall(old, () => answer = Try(call), calls, LateCallShapes.DeadOnWorker);
                answers.Add(answer!);
            }
            return answers;
        });
        Assert.Equal(members.Select(m => m.Api is null
            ? "ArgumentException: request id 0 (Parameter 'requestId')"
            : $"InvalidOperationException: {m.Api} must be called on the tick thread (use Scheduler.Post)"), onWorker);
        Assert.Equal("InvalidOperationException: CreatureControl.NewRequestId must be called on the tick thread (use Scheduler.Post)",
            OnWorker(old, () => $"id {CreatureControl.NewRequestId().Value}"));
        Assert.Single(kiln.FindLogs("control-retired: CreatureControl.Acquire was called after the mod unloaded, so it did nothing"));
    }

    // Acquire tracks the mod (WatchRetirement): a late one that got that far kept the instance for the process.
    [Fact]
    public void A_late_Acquire_keeps_nothing_of_the_mod()
    {
        var kiln = new KilnHarness();
        using var cleanup = kiln;
        kiln.Boot();
        kiln.Step(2);
        var body = new EntityRef(kiln.Entities.Create(new WorldPosition(10, 0, 10)), 0);
        Assert.True(LateCalls.Collected(kiln.Run(() => LateCalls.FromModCode(
            () => HostAccess.CreateContext(new ModInfo("control-keeps", "Control keeps", "1", ""), Backend.Current.OwnerCreate("control-keeps"), ""),
            typeof(ControlModCode), nameof(ControlModCode.Acquire), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow, body))));
    }

    /// <summary>Run as a gone mod's code, from a copy of this assembly in its load context.</summary>
    private static class ControlModCode
    {
        internal static void Acquire(EntityRef body) => CreatureControl.Acquire(body, ControlRole.PetFollow, new ControlRequestId(5));
    }

    [Fact]
    public void A_live_mod_off_the_tick_still_gets_the_tick_refusal_and_a_boot_author_after_OnBoot_gets_nothing()
    {
        var kiln = new KilnHarness();
        using var cleanup = kiln;
        kiln.Boot();
        kiln.Step(2);
        var body = new EntityRef(kiln.Entities.Create(new WorldPosition(10, 0, 10)), 0);
        var live = HostAccess.CreateContext(new ModInfo("control-live", "Control live", "1", ""), Backend.Current.OwnerCreate("control-live"), "");
        Assert.Equal("InvalidOperationException: CreatureControl.NewRequestId must be called on the tick thread (use Scheduler.Post)",
            OnWorker(live, () => $"id {CreatureControl.NewRequestId().Value}"));
        Assert.Equal("InvalidOperationException: CreatureControl.Acquire must be called on the tick thread (use Scheduler.Post)",
            OnWorker(live, () => $"acquire {CreatureControl.Acquire(body, ControlRole.PetFollow, new ControlRequestId(5)).Ok}"));

        var boot = HostAccess.CreateContext(new ModInfo("control-boot", "Control boot", "1", ""), Backend.Current.OwnerCreate("control-boot"), "");
        boot.EndBoot();
        var calls = kiln.Run(() => kiln.CreatureControl.Calls.Count);
        Assert.Equal("id 0", kiln.Run(() => Under(boot, () => $"id {CreatureControl.NewRequestId().Value}")));
        Assert.Equal("acquire False the mod owner was retired", kiln.Run(() => Under(boot, () =>
        {
            var r = CreatureControl.Acquire(body, ControlRole.PetFollow, default);
            return $"acquire {r.Ok} {r.Reason}";
        })));
        Assert.Equal("id 0", OnWorker(boot, () => $"id {CreatureControl.NewRequestId().Value}"));  // no new throw on its thread
        Assert.Equal(calls, kiln.Run(() => kiln.CreatureControl.Calls.Count));
        Assert.Single(kiln.FindLogs("control-boot: CreatureControl.NewRequestId was called after its OnBoot returned, so it did nothing"));
    }

    // Each member as the mod's code calls it, with the member name its tick refusal says (null: Acquire with request id 0,
    // whose argument check comes before the tick check).
    private static (string? Api, Func<string> Call)[] Members(EntityRef body, ControlLeaseId lease, ControlLeaseSnapshot authority, ControlRequestId id) =>
    [
        (null, () => $"acquire {CreatureControl.Acquire(body, ControlRole.PetFollow, default).Ok}"),
        ("CreatureControl.Acquire", () => { var r = CreatureControl.Acquire(body, ControlRole.PetFollow, id); return $"acquire {r.Ok} {r.Reason}"; }),
        ("CreatureControl.WaitActive", () => { var r = CreatureControl.WaitActive(lease); return $"wait {r.IsCompletedSuccessfully && r.Result.Ok} {r.Result.Reason}"; }),
        ("CreatureControl.Release", () => { var r = CreatureControl.Release(lease); return $"release {r.IsCompletedSuccessfully && r.Result.Ok} {r.Result.Reason}"; }),
        ("CreatureControl.DriveGround", () => "drive " + CreatureControl.DriveGround(authority, new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Walk))),
        ("CreatureControl.DriveFlight", () => "fly " + CreatureControl.DriveFlight(authority, Vector3.UnitX, Vector3.UnitX)),
        ("CreatureControl.StartFlight", () => "start " + CreatureControl.StartFlight(authority).Result),
        ("CreatureControl.StartFlight", () => "start " + CreatureControl.StartFlight(authority, new FlightProfile(8, 4, 20, 14)).Result),
        ("CreatureControl.StartMomentumFlight", () => "start " + CreatureControl.StartMomentumFlight(authority).Result),
        ("CreatureControl.InspectFlight", () => "inspect " + CreatureControl.InspectFlight(authority).Result),
        ("CreatureControl.LandFlight", () => "land " + CreatureControl.LandFlight(authority, new WorldPosition(10, 0, 10)).Result),
        ("CreatureControl.SpawnGroundMover", () => { var r = CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", new WorldPosition(12, 0, 12)); return $"mover {r.Ok} {r.Reason}"; }),
        ("GroundMover.Retire", () => "retire " + new GroundMover("Cart", authority).Retire()),
    ];

    private static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    // The call with mod on this thread and its flow.
    private static T Under<T>(ModContext mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    // The call on a worker thread of its own, with mod on it and its flow.
    private static string OnWorker(ModContext mod, Func<string> call)
    {
        string? answer = null;
        var worker = new Thread(() => answer = Under(mod, () => Try(call)));
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        return answer!;
    }
}

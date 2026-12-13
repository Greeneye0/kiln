// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CurrentBuildRidingTest;

public sealed partial class CurrentBuildRidingTestMod
{
    private async Task<string> ScriptedLanding(EntityId observer, bool momentum)
    {
        Require(Capabilities.Is("creature_control.flight.landing"), Capabilities.Why("creature_control.flight.landing"));
        // The current-build L03 research lab verified resident collider clearance here.
        var site = new WorldPosition(3021.6499, 903.008, 1536.25);
        await Build.Load(Build.BoxAround(site, 18, 12, 18));
        var observed = await Teleport.To(observer, site with { X = site.X + 4, Y = site.Y + 1 },
            new TeleportOptions { FindGround = true });
        Require(observed.Ok, $"observer could not load the selected site: {observed.Reason}");
        var flyer = EntityRef.Of(await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights", site with { Y = site.Y + 8 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(flyer.HasSerial, "landing stock flyer did not spawn");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(Live(flyer), "DynamicFlying") && World.Has(Live(flyer), "ActorInput"), 150, "flight body not ready");
            var request = CreatureControl.Acquire(flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(request.Ok, $"landing stock lease refused: {request.Reason}");
            lease = request.Lease;
            Require((await CreatureControl.WaitActive(lease, 5)).Ok, "landing stock lease never activated");
            var grant = CreatureControl.Inspect(lease)!;
            var tuning = new FlightProfile(6, 4, 20, 24);
            var start = momentum
                ? CreatureControl.StartMomentumFlight(grant, tuning, new FlightMomentum(2, 90))
                : CreatureControl.StartFlight(grant, tuning);
            Require(start.Result == FlightResult.Accepted, $"landing stock could not start flight: {start}");
            await Until(() => CreatureControl.InspectFlight(grant) is
                { Result: FlightResult.Accepted, Phase: FlightPhase.Airborne, ClearanceMetres: not null },
                160, "landing sample did not become steerable");

            var begin = Transform(flyer).Position;
            var physical = Queries.CheckBodyPlacement(new BodyPlacementRequest(site with { Y = site.Y + 0.08 }, 1, 1, 2.7)
            {
                RequiredCoverage = BodyPlacementCoverage.VoxelVolume | BodyPlacementCoverage.EntityColliders,
            });
            Log.Info($"{Test}: destination coverage {physical.Status}/{physical.Coverage}: {physical.Reason}");
            var landing = CreatureControl.LandFlight(grant, site);
            Require(landing is { Result: FlightResult.Accepted, Phase: FlightPhase.Landing }, $"landing command refused: {landing}");
            await Until(() => CreatureControl.InspectFlight(grant).Phase != FlightPhase.Landing, 1600, "landing did not complete");
            var receipt = CreatureControl.InspectFlight(grant);
            var end = Transform(flyer).Position;
            Require(receipt is { Result: FlightResult.Accepted, Phase: FlightPhase.Grounded },
                $"native supported contact unconfirmed: {receipt}, floor Y {site.Y:F3}, flyer {begin.Y:F3} -> {end.Y:F3}");
            Require(begin.Y - end.Y > 4 && Math.Abs(end.Y - site.Y) < 1.3 && Flat(end, site) < 0.3,
                $"landing did not remain on its selected site: {begin} -> {end}");
            return $"stock vulture {flyer} touched down at {end}; descended {begin.Y - end.Y:F2} m";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.DestroyIfAlive(flyer);
        }
    }
}

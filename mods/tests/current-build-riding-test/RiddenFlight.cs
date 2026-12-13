// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CurrentBuildRidingTest;

public sealed partial class CurrentBuildRidingTestMod
{
    private async Task<string> RiddenFlightClosed(WorldPosition floor)
    {
        const string capability = "creature_control.flight";
        await Until(() => Capabilities.Is(capability), 60, Capabilities.Why(capability));
        var profile = new FlightProfile(6, 4, 20, 14);
        var flyer = EntityRef.Of(await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights",
            floor with { X = floor.X - 5, Y = floor.Y + 10 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(flyer.HasSerial, "ridden closed fixture flyer did not spawn");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(Live(flyer), "DynamicFlying") && World.Has(Live(flyer), "ActorInput"), 150, "flight body not ready");
            var request = CreatureControl.Acquire(flyer, ControlRole.Ridden, CreatureControl.NewRequestId());
            Require(request.Ok, $"ridden lease refused: {request.Reason}");
            lease = request.Lease;
            Require((await CreatureControl.WaitActive(lease, 5)).Ok, "ridden lease did not activate");
            var grant = CreatureControl.Inspect(lease)!;
            Require(CreatureControl.StartFlight(grant, profile).Result == FlightResult.NoAuthority &&
                    CreatureControl.StartMomentumFlight(grant, profile, new FlightMomentum(2, 90)).Result == FlightResult.NoAuthority &&
                    CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX) == FlightResult.NoAuthority &&
                    CreatureControl.InspectFlight(grant).Result == FlightResult.NoAuthority &&
                    CreatureControl.LandFlight(grant, floor).Result == FlightResult.NoAuthority,
                "ridden flight gate accepted a ControlRole.Ridden transition without the disposable lab switch");
            return "ControlRole.Ridden transition refused across all flight entry points (S4 gate closed)";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.DestroyIfAlive(flyer);
        }
    }

    private async Task<string> RiddenFlightSession(EntityRef observer)
    {
        const string capability = "creature_control.flight";
        await Until(() => Capabilities.Is(capability), 60, Capabilities.Why(capability));
        // The research location is a candidate. Only current full coverage permits touchdown.
        var site = new WorldPosition(3021.6499, 903.008, 1536.25);
        await Build.Load(Build.BoxAround(site, 18, 12, 18));
        var observed = await Teleport.To(Live(observer), site with { X = site.X + 4, Y = site.Y + 1 },
            new TeleportOptions { FindGround = true });
        Require(observed.Ok, $"observer could not stage near ridden landing site: {observed.Reason}");
        var profile = new FlightProfile(6, 4, 20, 24);
        var flyer = EntityRef.Of(await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights", site with { Y = site.Y + 8 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(flyer.HasSerial, "ridden session flyer did not spawn");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(Live(flyer), "DynamicFlying") && World.Has(Live(flyer), "ActorInput"), 150, "flight body not ready");
            var request = CreatureControl.Acquire(flyer, ControlRole.Ridden, CreatureControl.NewRequestId());
            Require(request.Ok, $"ridden flight lease refused: {request.Reason}");
            lease = request.Lease;
            Require((await CreatureControl.WaitActive(lease, 5)).Ok, "ridden flight lease did not activate");
            var grant = CreatureControl.Inspect(lease)!;

            // 1. Guarded ridden airborne takeover + steering + stale-input neutral hover hold.
            var start = CreatureControl.StartFlight(grant, profile);
            Require(start.Result == FlightResult.Accepted, $"ridden flight start refused: {start}");
            await Until(() => CreatureControl.InspectFlight(grant) is
                { Result: FlightResult.Accepted, Phase: FlightPhase.Airborne, ClearanceMetres: not null },
                180, "ridden flyer never reached verified airborne control");
            var startPos = Transform(flyer).Position;
            for (var i = 0; i < 20; i++)
            {
                Require(CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX) == FlightResult.Accepted,
                    $"ridden hover drive refused at step {i}");
                await Context.Scheduler.NextTick();
            }
            var movedPos = Transform(flyer).Position;
            Require(movedPos.X - startPos.X > 0.5, $"ridden flyer moved only {movedPos.X - startPos.X:F2} m");
            for (var i = 0; i < 30; i++) await Context.Scheduler.NextTick();
            var hovered = CreatureControl.InspectFlight(grant);
            Require(hovered is { Phase: FlightPhase.Airborne, Result: FlightResult.Accepted } &&
                    hovered.CommandedVelocity.Length() < 0.05f,
                $"expired ridden input did not settle into neutral hover: {hovered}");

            // 2. Safe controlled landing -> post-landing ground drive handoff -> re-takeoff on same lease.
            var landedSummary = "landing unavailable";
            if (Capabilities.Is("creature_control.flight.landing"))
            {
                var below = Queries.GroundBelow(Transform(flyer).Position, 25).Hit?.Position ?? site;
                var landing = CreatureControl.LandFlight(grant, below);
                Require(landing is { Result: FlightResult.Accepted, Phase: FlightPhase.Landing },
                    $"ridden controlled landing refused: {landing}");
                await Until(() => CreatureControl.InspectFlight(grant).Phase != FlightPhase.Landing, 1600,
                    "ridden landing did not finish");
                var settled = CreatureControl.InspectFlight(grant);
                Require(settled is { Result: FlightResult.Accepted, Phase: FlightPhase.Grounded },
                    $"ridden landing did not confirm supported ground contact: {settled}");
                var contactY = Transform(flyer).Position.Y;
                // Ground drive must retain the completed landing on this transition.
                for (var i = 0; i < 6; i++)
                {
                    var groundDrive = CreatureControl.DriveGround(grant, new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Walk));
                    Require(groundDrive == GroundDriveResult.Queued, $"post-landing ground drive refused: {groundDrive}");
                    await Context.Scheduler.NextTick();
                }
                Require(CreatureControl.InspectFlight(grant) is { Phase: FlightPhase.Grounded, Result: FlightResult.Accepted },
                    "post-landing ground drive corrupted grounded flight phase");
                var retaken = CreatureControl.StartFlight(grant, profile);
                Require(retaken.Result == FlightResult.Accepted, $"post-landing re-takeoff refused: {retaken}");
                await Until(() => CreatureControl.InspectFlight(grant) is
                    { Result: FlightResult.Accepted, Phase: FlightPhase.Airborne, ClearanceMetres: not null },
                    300, "ridden re-takeoff did not return to airborne control");
                landedSummary = $"landed at Y {contactY:F2}, drove on ground, re-took off";
            }
            else
            {
                var pos = Transform(flyer).Position;
                var candidate = pos with { Y = pos.Y - 1 };
                Require(CreatureControl.LandFlight(grant, candidate).Result == FlightResult.Unavailable &&
                        CreatureControl.InspectFlight(grant).Phase == FlightPhase.Airborne,
                    "an unavailable landing must leave the airborne transition alone");
            }

            // 3. Airborne driver loss: releasing the Ridden lease at altitude immediately revokes authority.
            var release = CreatureControl.Release(lease);
            lease = default;
            Require(CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX) == FlightResult.NoAuthority &&
                    CreatureControl.InspectFlight(grant) is { Phase: FlightPhase.LostAuthority, Result: FlightResult.NoAuthority },
                "released ridden transition retained flight authority at altitude");
            Require((await release).Ok, "ridden flight release did not finish");
            return $"ridden vulture {flyer}: drove +{movedPos.X - startPos.X:F2} m, neutral hover held, {landedSummary}, airborne release revoked authority cleanly";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.DestroyIfAlive(flyer);
        }
    }
}

// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CurrentBuildRidingTest;

public sealed partial class CurrentBuildRidingTestMod
{
    private async Task<string> ControlLifetimeHold(WorldPosition floor)
    {
        foreach (var name in new[]
        {
            "creature_control.ground", "creature_control.ground.jump", "creature_control.flight",
            "creature_control.flight.landing", "creature_control.flight.profiles",
        })
        {
            var row = Capabilities.Get(name);
            Require(row.State == CapabilityState.Unavailable && row.Reason == CapabilityReason.Policy &&
                    row.ReasonText.Contains("EntityLifetimeUnverified", StringComparison.Ordinal),
                $"{name} did not report the lifetime hold: {row.State}/{row.Reason}: {row.ReasonText}");
        }

        var body = EntityRef.Of(await Spawn.Entity(Sabertooth, floor with { X = floor.X + 4 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(body.HasSerial, "could not create the disposable control body");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(Live(body), "SteeringAgent"), 150, "legacy broker body not ready");
            var acquired = CreatureControl.Acquire(body, ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(acquired.Ok, $"legacy broker admission failed: {acquired.Reason}");
            lease = acquired.Lease;
            Require((await CreatureControl.WaitActive(lease, 5)).Ok, "legacy broker lease did not activate");
            var authority = CreatureControl.Inspect(lease)!;
            Require(CreatureControl.DriveGround(authority, new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Run, true))
                    == GroundDriveResult.Unavailable, "a ground write or jump was accepted under the lifetime hold");
            Require(CreatureControl.StartFlight(authority, new FlightProfile(6, 4, 20, 14)).Result == FlightResult.Unavailable &&
                    CreatureControl.StartFlight(authority).Result == FlightResult.Unavailable &&
                    CreatureControl.StartMomentumFlight(authority, new FlightProfile(6, 4, 20, 14), new FlightMomentum(2, 90)).Result
                    == FlightResult.Unavailable &&
                    CreatureControl.StartMomentumFlight(authority).Result == FlightResult.Unavailable &&
                    CreatureControl.InspectFlight(authority).Result == FlightResult.Unavailable &&
                    CreatureControl.DriveFlight(authority, Vector3.UnitX, Vector3.UnitX) == FlightResult.Unavailable &&
                    CreatureControl.LandFlight(authority, floor).Result == FlightResult.Unavailable,
                "a flight path was accepted under the lifetime hold");
            var template = Content.Templates.Get(Sabertooth) ?? throw new InvalidOperationException("known fixture template unavailable");
            var mover = CreatureControl.SpawnGroundMover(template.Guid, "Lifetime hold fixture", floor);
            Require(!mover.Ok && mover.Reason?.Contains("unavailable", StringComparison.Ordinal) == true,
                $"owned mover admission was accepted or misreported: {mover.Reason}");
            return "five lifetime capability rows and all public drive, jump, flight, landing, and mover calls refused with an active legacy broker lease";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.DestroyIfAlive(body);
        }
    }
}

// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace CurrentBuildRidingTest;

public sealed partial class CurrentBuildRidingTestMod
{
    private async Task<string> ProductionFlight(WorldPosition floor)
    {
        const string capability = "creature_control.flight";
        await Until(() => Capabilities.Is(capability), 60, Capabilities.Why(capability));
        var profile = new FlightProfile(6, 4, 20, 14);
        var actorState = Field<ulong>("Actor", "currentState");
        var grounded = 1UL << Enum("keen::actor::StateFlag", "Grounded");
        var ready = 1UL << Enum("keen::actor::StateFlag", "IsReadyForGameplay");
        var flyer = await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights", floor with { X = floor.X - 5, Y = floor.Y + 10 },
            0, new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient });
        Require(!flyer.IsNone, "stock Whitewing Vulture did not spawn");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(flyer, "DynamicFlying") && (Read<ulong>(flyer, "Actor", actorState) & ready) != 0,
                200, "stock flyer has no ready flight body");
            var request = CreatureControl.Acquire(EntityRef.Of(flyer), ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(request.Ok, $"flyer broker refused: {request.Reason}");
            lease = request.Lease;
            var active = await CreatureControl.WaitActive(lease, 5);
            Require(active.Ok, $"flyer broker did not grant authority: {active.Reason}");
            var grant = CreatureControl.Inspect(lease)!;
            var start = CreatureControl.StartFlight(grant, profile);
            Require(start.Result == FlightResult.Accepted, $"start refused: {start}");
            await Until(() => CreatureControl.InspectFlight(grant).Phase == FlightPhase.Airborne, 300, "native takeoff did not finish");
            await Until(() => CreatureControl.InspectFlight(grant) is { Result: FlightResult.Accepted, ClearanceMetres: not null }, 60, "loaded surface or checked velocity store unavailable");

            async Task Drive(Vector3 move, int steps)
            {
                for (var i = 0; i < steps; i++)
                {
                    var submitted = CreatureControl.DriveFlight(grant, move, Vector3.UnitX);
                    Require(submitted == FlightResult.Accepted, $"drive refused at step {i}: {submitted}");
                    await Context.Scheduler.NextTick();
                }
            }

            var initial = Transform(flyer).Position;
            var initialClearance = CreatureControl.InspectFlight(grant).ClearanceMetres;
            await Drive(Vector3.UnitY, 100);
            var above = Transform(flyer).Position;
            var capped = CreatureControl.InspectFlight(grant);
            Require(above.Y - initial.Y > 1 && capped.ClearanceMetres is >= 13 and <= 14.5f &&
                    Math.Abs(capped.CommandedVelocity.Y) < 0.3f,
                $"unexpected ceiling behavior {initialClearance:F2} -> {capped}, Y {initial.Y:F2} -> {above.Y:F2}");

            await Drive(Vector3.UnitX, 35);
            var moving = Transform(flyer).Position;
            Require(moving.X - above.X > 2, $"active script moved only {moving.X - above.X:F2} m");
            var input = Field<Vector3>("ActorInput", "desiredWorldMoveInput");
            Require(Read<Vector3>(flyer, "ActorInput", input).X > 0.9f, "native animation input did not reach the engine");
            for (var i = 0; i < 35; i++) await Context.Scheduler.NextTick();
            var hovering = Transform(flyer).Position;
            var hover = CreatureControl.InspectFlight(grant);
            var brakingDistance = hovering.X - moving.X;
            Require(brakingDistance is > 0.4 and < 2.5, $"neutral braking covered {brakingDistance:F2} m");
            Require(hover.CommandedVelocity.Length() < 0.05f && Read<Vector3>(flyer, "ActorInput", input) == Vector3.Zero,
                $"expired input did not reach neutral: {hover}");
            for (var i = 0; i < 20; i++) await Context.Scheduler.NextTick();
            Require(Flat(hovering, Transform(flyer).Position) < 0.15 && Math.Abs(hovering.Y - Transform(flyer).Position.Y) < 0.15,
                "neutral hover did not hold the measured position");

            var higher = CreatureControl.Acquire(EntityRef.Of(flyer), ControlRole.Ridden, CreatureControl.NewRequestId());
            Require(higher.Ok, $"fixture preemption was refused: {higher.Reason}");
            try
            {
                Require((await CreatureControl.WaitActive(higher.Lease, 5)).Ok, "replacement lease did not activate");
                Require(CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX) == FlightResult.NoAuthority &&
                        CreatureControl.InspectFlight(grant).Phase == FlightPhase.LostAuthority,
                    "preempted transition retained flight authority");
                Require(CreatureControl.StartFlight(CreatureControl.Inspect(higher.Lease)!, profile).Result == FlightResult.NoAuthority,
                    "unqualified ridden control gained a flight controller");
            }
            finally { _ = CreatureControl.Release(higher.Lease); }

            var ground = await Spawn.Entity(Sabertooth, floor with { X = floor.X + 5 }, 0,
                new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient });
            Require(!ground.IsNone, "ground sample did not spawn");
            ControlLeaseId groundLease = default;
            try
            {
                await Until(() => World.Has(ground, "Actor") && (Read<ulong>(ground, "Actor", actorState) & grounded) != 0,
                    160, "ground sample never grounded");
                var groundRequest = CreatureControl.Acquire(EntityRef.Of(ground), ControlRole.PetFollow, CreatureControl.NewRequestId());
                Require(groundRequest.Ok, $"ground fixture broker refused: {groundRequest.Reason}");
                groundLease = groundRequest.Lease;
                Require((await CreatureControl.WaitActive(groundLease, 5)).Ok, "ground lease never activated");
                Require(CreatureControl.StartFlight(CreatureControl.Inspect(groundLease)!, profile).Result == FlightResult.UnsupportedBody,
                    "ground body gained a flight controller");
            }
            finally
            {
                if (groundLease != default) _ = CreatureControl.Release(groundLease);
                _ = Spawn.Destroy(ground);
            }
            return $"stock vulture {flyer}, initial {start.Phase}, rose {above.Y - initial.Y:F2} m, capped at {capped.ClearanceMetres:F2} m, moved {moving.X - above.X:F2} m, braked over {brakingDistance:F2} m, neutral hover and lease refusals";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.Destroy(flyer);
        }
    }
    private async Task<string> ProductionDragonTakeoff(WorldPosition floor)
    {
        const string name = "Kiln_Qualification_Fog_Dragon";
        var template = Content.Templates.Get(name) ?? throw new InvalidOperationException("clean Fog Dragon clone is absent");
        Require(template.IsClone && template.GetJson("components")?["value"] is JsonArray components &&
                !components.Any(c => c?["$type"]?.ToString() is
                    "keen::ecs::Boss" or "keen::ecs::BossHealthBar" or "keen::ecs::BossMusicTag" or
                    "keen::ecs::CombatLifetimeCameraOverride" or "keen::ecs::EnemyPhases" or
                    "keen::ecs::KnowledgeTriggerOnKill" or "keen::ecs::MapMarker" or "keen::ecs::SubEntities"),
            "Fog Dragon clone kept encounter components");
        var dragon = await Spawn.Entity(template.Guid, floor with { X = floor.X - 5, Y = floor.Y + 0.2 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient });
        Require(!dragon.IsNone, "clean Fog Dragon clone did not spawn");
        ControlLeaseId lease = default;
        try
        {
            var actorState = Field<ulong>("Actor", "currentState");
            var grounded = 1UL << Enum("keen::actor::StateFlag", "Grounded");
            var flying = 1UL << Enum("keen::actor::StateFlag", "Flying");
            await Until(() => World.Has(dragon, "Actor") && (Read<ulong>(dragon, "Actor", actorState) & (grounded | flying)) == grounded,
                200, "clean Fog Dragon clone never grounded");
            var request = CreatureControl.Acquire(EntityRef.Of(dragon), ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(request.Ok, $"clean Fog Dragon broker refused: {request.Reason}");
            lease = request.Lease;
            Require((await CreatureControl.WaitActive(lease, 5)).Ok, "clean Fog Dragon lease never activated");
            var grant = CreatureControl.Inspect(lease)!;
            var initial = Transform(dragon).Position;
            var started = CreatureControl.StartFlight(grant, new FlightProfile(6, 4, 20, 25));
            Require(started is { Result: FlightResult.Accepted, Phase: FlightPhase.TakingOff },
                $"grounded clone refused native takeoff: {started}");
            var takeoffSteps = 0;
            var moveField = Field<Vector3>("ActorInput", "desiredWorldMoveInput");
            for (var i = 0; i < 300; i++)
            {
                var state = CreatureControl.InspectFlight(grant);
                if (state is { Phase: FlightPhase.Airborne, Result: FlightResult.Accepted }) break;
                Require(state.Phase is FlightPhase.TakingOff or FlightPhase.Airborne, $"native takeoff ended as {state}");
                _ = CreatureControl.DriveFlight(grant, Vector3.UnitZ, Vector3.UnitZ);
                Require(Read<Vector3>(dragon, "ActorInput", moveField).Length() < 0.01f, "takeoff accepted steering input");
                if (state.Phase == FlightPhase.TakingOff) takeoffSteps++;
                await Context.Scheduler.NextTick();
            }
            Require(takeoffSteps > 1 && CreatureControl.InspectFlight(grant) is { Phase: FlightPhase.Airborne, Result: FlightResult.Accepted },
                $"native takeoff never reached its verified stores after {takeoffSteps} takeoff steps");
            var airborne = Transform(dragon).Position;
            for (var i = 0; i < 32; i++)
            {
                Require(CreatureControl.DriveFlight(grant, Vector3.UnitY, Vector3.UnitX) == FlightResult.Accepted,
                    "airborne dragon command refused");
                await Context.Scheduler.NextTick();
            }
            var moved = Transform(dragon).Position;
            Require(moved.Y - airborne.Y > 1, $"airborne dragon climb covered only {moved.Y - airborne.Y:F2} m");
            return $"clean Fog Dragon {dragon}, {takeoffSteps} takeoff steps, native takeoff Y {initial.Y:F2} to {airborne.Y:F2}, then drove {moved.Y - airborne.Y:F2} m up";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.Destroy(dragon);
        }
    }

}

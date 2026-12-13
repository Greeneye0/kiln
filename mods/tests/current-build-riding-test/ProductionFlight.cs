// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;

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
        var flyer = EntityRef.Of(await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights", floor with { X = floor.X - 5, Y = floor.Y + 10 },
            0, new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(flyer.HasSerial, "stock Whitewing Vulture did not spawn");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(Live(flyer), "DynamicFlying") && (Read<ulong>(flyer, "Actor", actorState) & ready) != 0,
                200, "stock flyer has no ready flight body");
            var request = CreatureControl.Acquire(flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(request.Ok, $"flyer broker refused: {request.Reason}");
            lease = request.Lease;
            var active = await CreatureControl.WaitActive(lease, 5);
            Require(active.Ok, $"flyer broker did not grant authority: {active.Reason}");
            var grant = CreatureControl.Inspect(lease)!;
            var start = CreatureControl.StartFlight(grant, profile);
            Require(start.Result == FlightResult.Accepted, $"start refused: {start}");
            Require(CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitZ) == FlightResult.NotReady,
                "a new transition could steer before observing its own neutral velocity store");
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

            if (File.Exists(Path.Combine(Context.DataDirectory, "production-landing")))
                await ProductionLanding(flyer, grant);

            var higher = CreatureControl.Acquire(flyer, ControlRole.Ridden, CreatureControl.NewRequestId());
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
            var resumed = await CreatureControl.WaitActive(lease, 5);
            Require(resumed.Ok && resumed.State is { CanDrive: true } renewed &&
                    renewed.TransitionSequence != grant.TransitionSequence &&
                    CreatureControl.InspectFlight(renewed).Result == FlightResult.NotStarted &&
                    CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX) == FlightResult.NoAuthority,
                "resumed lease retained the old flight or admitted input from the previous transition");

            var ground = EntityRef.Of(await Spawn.Entity(Sabertooth, floor with { X = floor.X + 5 }, 0,
                new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
            Require(ground.HasSerial, "ground sample did not spawn");
            ControlLeaseId groundLease = default;
            try
            {
                await Until(() => World.Has(Live(ground), "Actor") && (Read<ulong>(ground, "Actor", actorState) & grounded) != 0,
                    160, "ground sample never grounded");
                var groundRequest = CreatureControl.Acquire(ground, ControlRole.PetFollow, CreatureControl.NewRequestId());
                Require(groundRequest.Ok, $"ground fixture broker refused: {groundRequest.Reason}");
                groundLease = groundRequest.Lease;
                Require((await CreatureControl.WaitActive(groundLease, 5)).Ok, "ground lease never activated");
                var groundGrant = CreatureControl.Inspect(groundLease)!;
                Require(CreatureControl.StartFlight(groundGrant, profile).Result == FlightResult.UnsupportedBody &&
                        CreatureControl.StartMomentumFlight(groundGrant, profile, new FlightMomentum(2, 90)).Result == FlightResult.UnsupportedBody,
                    "ground body gained a flight controller");
            }
            finally
            {
                if (groundLease != default) _ = CreatureControl.Release(groundLease);
                _ = Spawn.DestroyIfAlive(ground);
            }
            return $"stock vulture {flyer}, initial {start.Phase}, rose {above.Y - initial.Y:F2} m, capped at {capped.ClearanceMetres:F2} m, moved {moving.X - above.X:F2} m, braked over {brakingDistance:F2} m, neutral hover and lease refusals";
        }
        finally
        {
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.DestroyIfAlive(flyer);
        }
    }
    private async Task<string> ProductionProfiles(WorldPosition floor, double expected, FlightMomentum? momentum = null)
    {
        const string registry = "kiln:movementProfiles", field = "accelerationMultiplier";
        var entry = momentum.HasValue ? "kiln:momentum" : "kiln:hover";
        const string cap = "creature_control.flight.profiles";
        Require(Capabilities.Is(cap), Capabilities.Why(cap));
        var values = Registries.Declared(registry) ?? throw new InvalidOperationException("the movement registry is absent");
        var resolved = values.Get<double>(entry, field);
        Require(Math.Abs(resolved - expected) < 0.001, $"registry resolved {resolved:F2}, expected {expected:F2}");
        if (momentum is { } expectedMomentum)
            Require(Math.Abs(values.Get<float>(entry, "deceleration") - expectedMomentum.DecelerationMetresPerSecondSquared) < 0.001 &&
                    Math.Abs(values.Get<float>(entry, "turnRate") - expectedMomentum.TurnDegreesPerSecond) < 0.001,
                $"registry momentum limits differ from the expected profile {expectedMomentum}");

        async Task<string> Measure(GameDataEntry template)
        {
            var flyer = EntityRef.Of(await Spawn.Entity(template.Guid, floor with { X = floor.X - 5, Y = floor.Y + 10 }, 0,
                new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
            Require(flyer.HasSerial, "profile sample did not spawn");
            ControlLeaseId lease = default;
            try
            {
                await Until(() => World.Has(Live(flyer), "DynamicFlying") && World.Has(Live(flyer), "ActorInput"), 150, "flight body not ready");
                var request = CreatureControl.Acquire(flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
                Require(request.Ok, $"profile sample lease refused: {request.Reason}");
                lease = request.Lease;
                Require((await CreatureControl.WaitActive(lease, 5)).Ok, "profile sample never acquired");
                var grant = CreatureControl.Inspect(lease)!;
                var start = momentum.HasValue ? CreatureControl.StartMomentumFlight(grant) : CreatureControl.StartFlight(grant);
                Require(start.Result == FlightResult.Accepted, $"body profile refused: {start}");
                await Until(() => CreatureControl.InspectFlight(grant) is { Result: FlightResult.Accepted, ClearanceMetres: not null },
                    160, "profile sample never became steerable");
                var position = Transform(flyer).Position;
                const ulong sampleTicks = 16;
                ulong elapsedTicks = 0;
                void Clock(in TickInfo tick) => elapsedTicks += Math.Min(tick.ClockDelta, 12u);
                Context.Tick.Post += Clock;
                try
                {
                    for (var i = 0; elapsedTicks < sampleTicks && i < 120; i++)
                    {
                        Require(CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX) == FlightResult.Accepted,
                            $"profile sample command refused at {i}");
                        await Context.Scheduler.NextTick();
                    }
                }
                finally { Context.Tick.Post -= Clock; }
                Require(elapsedTicks >= sampleTicks, "profile sample simulation clock did not advance");
                var change = Transform(flyer).Position.X - position.X;
                var speed = Read<Vector3>(flyer, "Velocity", Field<Vector3>("Velocity", "velocity")).X;
                var controlled = CreatureControl.InspectFlight(grant).CommandedVelocity.X;
                var acceleration = template.GetNumber("Flying.maxAcceleration");
                Require(change > 0.1 && Math.Abs(speed - controlled) < 2,
                    $"profile did not control measured displacement {change:F3} m and velocity {speed:F3}/{controlled:F3} m/s");
                var coast = 0d;
                if (momentum.HasValue)
                {
                    var same = CreatureControl.StartMomentumFlight(grant, new(6, 4, 20, 24), new(2, 90));
                    Require(same.Result == FlightResult.Accepted, "explicit check of the same momentum mode did not preserve the transition");
                    Require(CreatureControl.StartFlight(grant).Result == FlightResult.NotReady,
                        "default hover was accepted on the live momentum transition");
                    var release = Transform(flyer).Position;
                    ulong coastTicks = 0;
                    void CoastClock(in TickInfo tick) => coastTicks += Math.Min(tick.ClockDelta, 12u);
                    Context.Tick.Post += CoastClock;
                    try
                    {
                        await Until(() => coastTicks >= 10, 120, "profile momentum coast clock did not advance");
                    }
                    finally { Context.Tick.Post -= CoastClock; }
                    coast = Transform(flyer).Position.X - release.X;
                    Require(coast > 0.1 && CreatureControl.InspectFlight(grant).CommandedVelocity.X <= controlled + 0.1f,
                        $"default momentum failed to coast forward: {coast:F3} m");
                }
                return $"{template.Name} native acceleration {acceleration:F2}, {elapsedTicks} simulation ticks +{change:F3} m, measured {speed:F3} m/s, coast {coast:F3} m";
            }
            finally
            {
                if (lease != default) _ = CreatureControl.Release(lease);
                _ = Spawn.DestroyIfAlive(flyer);
            }
        }

        var vulture = Content.Templates.Get("Enemy_Vulture_Hover_Roaming_Coldheights") ??
                      throw new InvalidOperationException("stock vulture is absent");
        var dragon = Content.Templates.Get("Kiln_Qualification_Fog_Dragon") ??
                     throw new InvalidOperationException("clean Fog Dragon clone is absent");
        var first = await Measure(vulture);
        dragon.Set("Flying.flyAfterSpawn", true);
        try
        {
            var second = await Measure(dragon);
            return $"resolved {resolved:F2}x; {first}; {second}";
        }
        finally { _ = dragon.Reset("Flying.flyAfterSpawn"); }
    }

    private async Task<string> ProductionMomentum(WorldPosition floor)
    {
        ulong steeringTicks = 0;
        void Clock(in TickInfo tick) => steeringTicks += Math.Min(tick.ClockDelta, 12u);

        async Task<(double Coast, ulong CoastTicks, double TurnDegrees, ulong TurnTicks, Vector3 TurnVelocity)> Fly(bool momentum)
        {
            var flyer = EntityRef.Of(await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights",
                floor with { X = floor.X - 5, Y = floor.Y + 10 }, 0,
                new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
            Require(flyer.HasSerial, "trajectory sample did not spawn");
            ControlLeaseId lease = default;
            try
            {
                await Until(() => World.Has(Live(flyer), "DynamicFlying") && World.Has(Live(flyer), "ActorInput"), 150, "flight sample not ready");
                var request = CreatureControl.Acquire(flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
                Require(request.Ok, $"trajectory lease refused: {request.Reason}");
                lease = request.Lease;
                Require((await CreatureControl.WaitActive(lease, 5)).Ok, "trajectory sample never acquired");
                var grant = CreatureControl.Inspect(lease)!;
                var profile = new FlightProfile(6, 4, 20, 25);
                var start = momentum
                    ? CreatureControl.StartMomentumFlight(grant, profile, new FlightMomentum(2, 90))
                    : CreatureControl.StartFlight(grant, profile);
                Require(start.Result == FlightResult.Accepted, $"trajectory start refused: {start}");
                await Until(() => CreatureControl.InspectFlight(grant) is { Result: FlightResult.Accepted, Phase: FlightPhase.Airborne, ClearanceMetres: not null },
                    180, "trajectory sample never became steerable");
                async Task Steps(Vector3 move, int count)
                {
                    for (var i = 0; i < count; i++)
                    {
                        if (move != Vector3.Zero)
                            Require(CreatureControl.DriveFlight(grant, move, move) == FlightResult.Accepted, "trajectory input refused");
                        await Context.Scheduler.NextTick();
                    }
                }

                await Steps(Vector3.UnitX, 42);
                var speed = CreatureControl.InspectFlight(grant).CommandedVelocity.X;
                Require(speed is >= 5.8f and <= 6.01f, $"unexpected steady speed {speed:F2} m/s");
                // An opposite-mode Start must report refusal while the original controller remains responsive.
                var retained = momentum ? CreatureControl.StartFlight(grant, profile)
                    : CreatureControl.StartMomentumFlight(grant, profile, new FlightMomentum(2, 90));
                Require(retained is { Phase: FlightPhase.Airborne, Result: FlightResult.NotReady },
                    $"active transition did not refuse another flight mode: {retained}");
                var before = Transform(flyer).Position;
                var coastStart = steeringTicks;
                await Until(() => steeringTicks - coastStart >= 20, 120, "coast clock did not advance");
                var coastTicks = steeringTicks - coastStart;
                var coast = Transform(flyer).Position.X - before.X;
                await Steps(Vector3.UnitX, 25);
                var velocityField = Field<Vector3>("Velocity", "velocity");
                var turnStart = Read<Vector3>(flyer, "Velocity", velocityField);
                var turnClock = steeringTicks;
                await Steps(Vector3.UnitZ, 7);
                var turnTicks = steeringTicks - turnClock;
                var turn = CreatureControl.InspectFlight(grant).CommandedVelocity;
                var measured = Read<Vector3>(flyer, "Velocity", velocityField);
                Require(Vector3.Distance(turn, measured) < 1.4f && measured.Length() <= 6.1f,
                    $"physical steady limits did not hold: {turn}/{measured}");
                var turnDegrees = Math.Abs(Math.IEEERemainder(
                    (Math.Atan2(measured.Z, measured.X) - Math.Atan2(turnStart.Z, turnStart.X)) * 180 / Math.PI, 360));
                Require(turnTicks > 0 && turnDegrees > 1, $"no measured turn: {turnDegrees:F2}° over {turnTicks} ticks");
                if (momentum)
                    Require(turnDegrees <= Math.Min(180, 90.0 * turnTicks / 60) + 3,
                        $"momentum turned {turnDegrees:F2}° over {turnTicks} ticks, above the 90°/s limit");
                return (coast, coastTicks, turnDegrees, turnTicks, measured);
            }
            finally
            {
                if (lease != default) _ = CreatureControl.Release(lease);
                _ = Spawn.DestroyIfAlive(flyer);
            }
        }

        Context.Tick.Post += Clock;
        try
        {
            var hover = await Fly(false);
            var momentum = await Fly(true);
            Require(momentum.Coast > hover.Coast + 0.6, $"momentum and hover coast were not distinct: {hover} / {momentum}");
            return $"hover braked {hover.Coast:F2} m in {hover.CoastTicks} ticks; momentum coasted {momentum.Coast:F2} m in {momentum.CoastTicks} ticks; " +
                   $"hover turned {hover.TurnDegrees:F1}° in {hover.TurnTicks} ticks, momentum {momentum.TurnDegrees:F1}° in {momentum.TurnTicks} ticks; " +
                   $"measured turn velocity {hover.TurnVelocity} / {momentum.TurnVelocity} m/s";
        }
        finally { Context.Tick.Post -= Clock; }
    }

    private async Task ProductionLanding(EntityRef flyer, ControlLeaseSnapshot grant)
    {
        Require(Capabilities.Is("creature_control.flight.landing"), Capabilities.Why("creature_control.flight.landing"));
        var origin = Transform(flyer).Position;
        var below = Queries.GroundBelow(origin, 25);
        var hit = below.Hit ?? throw new InvalidOperationException($"sample landing column missing: {below.Reason}");
        var unsupported = hit.Position with { X = origin.X, Z = origin.Z, Y = hit.Position.Y + 1.5 };
        var requested = CreatureControl.LandFlight(grant, unsupported);
        Require(requested is { Phase: FlightPhase.Landing, Result: FlightResult.Accepted }, $"landing refused: {requested}");
        await Until(() => CreatureControl.InspectFlight(grant) is { Phase: FlightPhase.Airborne, Result: FlightResult.LandingAborted },
            240, "the controller did not abort the unsupported landing while airborne");
        Require(Math.Abs(Transform(flyer).Position.Y - origin.Y) <= 0.15, "unsupported landing moved the flyer vertically");
        Log.Info($"{Test}: unsupported landing aborted and held Y {origin.Y:F3}");

        if (!File.Exists(Path.Combine(Context.DataDirectory, "require-supported-landing"))) return;
        var supported = hit.Position with { X = origin.X, Z = origin.Z };
        requested = CreatureControl.LandFlight(grant, supported);
        Require(requested is { Phase: FlightPhase.Landing, Result: FlightResult.Accepted }, $"supported landing refused: {requested}");
        await Until(() => CreatureControl.InspectFlight(grant).Phase != FlightPhase.Landing, 1600, "landing did not complete");
        var ended = CreatureControl.InspectFlight(grant);
        Require(ended is { Phase: FlightPhase.Grounded, Result: FlightResult.Accepted }, $"supported landing did not complete: {ended}");
        var landed = Transform(flyer).Position;
        Require(origin.Y - landed.Y > 2 && Math.Abs(landed.Y - supported.Y) < 1.3,
            $"landing did not descend to the selected site: {origin} -> {landed}");
        Log.Info($"{Test}: supported landing lowered the flyer from {origin.Y:F3} to {landed.Y:F3}, with no teleport");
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
        var spawnColumn = floor with { X = floor.X - 5, Y = floor.Y + 12 };
        var aboveGround = Queries.GroundBelow(spawnColumn, 16).Hit?.Position ??
                          throw new InvalidOperationException("clean Fog Dragon ground is unavailable");
        var dragon = EntityRef.Of(await Spawn.Entity(template.Guid, aboveGround with { Y = aboveGround.Y + 0.05 }, 0,
            new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(dragon.HasSerial, "clean Fog Dragon clone did not spawn");
        ControlLeaseId lease = default;
        try
        {
            var actorState = Field<ulong>("Actor", "currentState");
            var grounded = 1UL << Enum("keen::actor::StateFlag", "Grounded");
            var flying = 1UL << Enum("keen::actor::StateFlag", "Flying");
            await Until(() => World.Has(Live(dragon), "Actor") && (Read<ulong>(dragon, "Actor", actorState) & (grounded | flying)) == grounded,
                200, "clean Fog Dragon clone never grounded");
            var request = CreatureControl.Acquire(dragon, ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(request.Ok, $"clean Fog Dragon broker refused: {request.Reason}");
            lease = request.Lease;
            Require((await CreatureControl.WaitActive(lease, 5)).Ok, "clean Fog Dragon lease never activated");
            var grant = CreatureControl.Inspect(lease)!;
            var initial = Transform(dragon).Position;
            var started = CreatureControl.StartFlight(grant, new FlightProfile(6, 4, 20, 25));
            Require(started is { Result: FlightResult.Accepted, Phase: FlightPhase.TakingOff },
                $"grounded clone refused native takeoff: {started}");
            var takeoffSteps = 0;
            byte? lastNativeState = null;
            var moveField = Field<Vector3>("ActorInput", "desiredWorldMoveInput");
            for (var i = 0; i < 300; i++)
            {
                var state = CreatureControl.InspectFlight(grant);
                var dynamic = World.ReadBytes(Live(dragon), "DynamicFlying");
                if (dynamic is { Length: 32 } && lastNativeState != dynamic[0])
                {
                    lastNativeState = dynamic[0];
                    var colliderSet = Read<byte>(dragon, "MovementCollider", Field<byte>("MovementCollider", "results.m_isSet"));
                    var distance = Read<float>(dragon, "MovementCollider", Field<float>("MovementCollider", "results.m_value.groundDistance"));
                    Log.Info($"{Test}: dragon native flight state {lastNativeState}, phase {state.Phase}, collider {colliderSet}/{distance:F3}m, flags 0x{Read<ulong>(dragon, "Actor", actorState):x}");
                }
                if (state is { Phase: FlightPhase.Airborne, Result: FlightResult.Accepted }) break;
                Require(state.Phase is FlightPhase.TakingOff or FlightPhase.Airborne, $"native takeoff ended as {state}");
                Require(CreatureControl.DriveFlight(grant, Vector3.UnitZ, Vector3.UnitZ) == FlightResult.NotReady,
                    $"steering was not gated during {state.Phase}");
                Require(Read<Vector3>(dragon, "ActorInput", moveField).Length() < 0.01f, "takeoff wrote steering input");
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
            _ = Spawn.DestroyIfAlive(dragon);
        }
    }

}

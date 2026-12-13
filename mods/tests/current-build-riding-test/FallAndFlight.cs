// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace CurrentBuildRidingTest;

public sealed partial class CurrentBuildRidingTestMod
{
    private async Task<string> CarriedFall(EntityRef player, WorldPosition floor)
    {
        Require(_mount.IsAlive && CreatureControl.CanDriveNow(_lease), "stock parent is unavailable");
        Require(Capabilities.Is("combat.falls"), Capabilities.Why("combat.falls"));
        var actorState = Field<ulong>("Actor", "currentState");
        var ready = 1UL << Enum("keen::actor::StateFlag", "IsReadyForGameplay");
        var sitting = 1UL << Enum("keen::actor::StateFlag", "Sitting");
        await Until(() => (Read<ulong>(player, "Actor", actorState) & ready) != 0, 1500, "bot actor did not finish its gameplay intro");
        const string fall = "DynamicFallDamage";
        var falling = Field<byte>(fall, "wasFalling");
        var apex = Field<byte>(fall, "resetFallAltitudeOnApex");
        var altitude = Field<float>(fall, "fallStartAltitude");
        var distance = Field<float>(fall, "detectedFallDistance");
        var velocity = Field<Vector3>("Velocity", "velocity");
        var initial = Combat.GetHealth(Live(player)) ?? throw new InvalidOperationException("mortal sample has no HP");
        var data = new byte[Type(Root).Size];
        Set(data, Root, "attachedToEntityId", Live(_mount).Value);
        Set(data, Root, "offset.localOffset", new Vector3(0, 1.6f, 0));
        Set(data, Root, "offset.orientationOffset", Quaternion.Identity);
        var parent = floor;
        var high = await Teleport.To(Live(_mount), parent with { Y = parent.Y + 25.5 }, new TeleportOptions { FindGround = false });
        Require(high.Ok, $"stock parent height setup refused: {high.Reason}");
        int canceled = 0, hitLoss = 0;
        using var protection = Events.On<EntityFallEvent>(e =>
        {
            if (e.Entity == _mount.Id && CreatureControl.CanDriveNow(_lease)) { e.Cancel(); return; } // Keep the disposable stock parent alive in the drop fixture.
            if (e.Entity != player.Id || !player.IsAlive) return;
            e.Cancel();
            canceled++;
            Log.Info($"{Test}: rider fall backstop: {e.Distance:F2} m, before {e.HealthBefore} HP");
        });
        using var damage = Events.On<EntityDamagedEvent>(e =>
        {
            if (e.Target != player.Id || !player.IsAlive) return;
            var lost = Math.Max(0, e.HealthBefore - e.HealthAfter);
            hitLoss += lost;
            Log.Info($"{Test}: rider incoming hit: source {e.Source} attacker {e.Attacker}, {lost} HP");
        });
        double peak = double.NegativeInfinity, minimum = double.PositiveInfinity;
        var maxVelocity = 0f;
        Task<TeleportResult>? descent = null;
        var parentField = Field<uint>(Root, "attachedToEntityId");
        var queued = false;
        bool OnMount() => Volatile.Read(ref queued) && World.Has(Live(player), Root) &&
            Read<uint>(player, Root, parentField) == Live(_mount).Value;
        Require(!World.Has(Live(player), Root), "rider already has a root attachment");
        var originallySitting = (Read<ulong>(player, "Actor", actorState) & sitting) != 0;
        try
        {
            Write(player, "Actor", actorState, Read<ulong>(player, "Actor", actorState) | sitting);
            _ = Live(_mount);
            _pending.Enqueue(ctx => Volatile.Write(ref queued, ctx.QueueAdd(player, Root, data)));
            await Until(OnMount, 30, "mortal root relation did not materialize on the fixture mount");
            Log.Info($"{Test}: ready sitting bot component materialized at Y {Transform(player).Position.Y:F3}, parent {Transform(_mount).Position.Y:F3}");
            for (var i = 0; i < 100; ++i)
            {
                Require(CreatureControl.CanDriveNow(_lease) && LabBots.Info(_driver) is { InGame: true } bot &&
                    bot.Entity == player.Id && OnMount(), "mortal rider, relation or parent authority changed");
                var y = Transform(player).Position.Y;
                if (i is 35 or 75) Log.Info($"{Test}: carried step {i}, rider Y {y:F3}, parent Y {Transform(_mount).Position.Y:F3}, state 0x{Read<ulong>(player, "Actor", actorState):x}");
                if (y > peak) { peak = y; minimum = y; }
                else minimum = Math.Min(y, minimum);
                maxVelocity = Math.Max(maxVelocity, Read<Vector3>(player, "Velocity", velocity).Length());
                Write(player, fall, falling, (byte)0);
                Write(player, fall, apex, (byte)0);
                Write(player, fall, altitude, (float)y);
                Write(player, fall, distance, 0f);
                Write(player, "Velocity", velocity, Vector3.Zero);
                var hp = Combat.GetHealth(Live(player)) ?? throw new InvalidOperationException("rider has no health");
                Require(hp is { Dead: false, Invulnerable: false, Current: > 0 }, "rider stopped being a live mortal bot");
                Require(hp.Current + hitLoss >= initial.Current,
                    $"unexplained rider HP loss {initial.Current} -> {hp.Current}, ordinary hits {hitLoss}, drop {peak - minimum:F2} m, backstop events {canceled}");
                // Move the parent through the same open column while independently maintaining the rider each step.
                if (i is >= 10 and <= 60 && i % 10 == 0)
                {
                    if (descent is not null) Require(descent.IsCompletedSuccessfully && descent.Result.Ok, "previous descent waypoint was not reached");
                    var waypoint = parent with { Y = parent.Y + 25.5 * (1 - i / 60.0) };
                    descent = Teleport.To(Live(_mount), waypoint, new TeleportOptions { FindGround = false });
                }
                await Context.Scheduler.NextTick();
            }
            Require(descent is { IsCompletedSuccessfully: true } && descent.Result.Ok, "final descent waypoint was not reached");
            Require(peak - minimum > 20, $"carried drop only moved {peak - minimum:F2} m");
        }
        finally
        {
            _pending.Clear();
            try
            {
                if (World.Has(Live(player), Root))
                {
                    Require(OnMount(), "rider acquired a different root attachment");
                    _pending.Enqueue(ctx => ctx.QueueRemove(player, Root));
                    await Until(() => !World.Has(Live(player), Root), 30, "mortal root relation did not detach");
                }
            }
            finally
            {
                _pending.Clear();
                if (!originallySitting && player.IsAlive)
                    Write(player, "Actor", actorState, Read<ulong>(player, "Actor", actorState) & ~sitting);
            }
            var moved = await Teleport.To(Live(player), floor, new TeleportOptions { FindGround = true });
            Require(moved.Ok, $"fixture teardown could not return rider to floor: {moved.Reason}");
            Write(player, "Velocity", velocity, Vector3.Zero);
        }
        return $"carried from Y {peak:F3} to {minimum:F3} ({peak - minimum:F2} m), HP {initial.Current} -> {Combat.GetHealth(Live(player))?.Current}, ordinary hits {hitLoss} HP, maximum sampled speed {maxVelocity:F3} m/s, backstop canceled {canceled} fall events, root removed";
    }

    private sealed record FlightOverride(uint Entity, ControlLeaseId Lease, Vector3 Velocity);

    private FlightOverride? _flightOverride;
    private int _activeHits, _neutralHits;

    private unsafe void FlyingStore(ref Registers registers, nuint currentEntityId, bool active)
    {
        var drive = Volatile.Read(ref _flightOverride);
        if (drive is null || registers.Rsi == 0 || registers.Rax == 0) return;
        var context = *(nuint*)registers.Rsi;
        if (context == 0) return;
        uint current = 0;
        ((delegate* unmanaged[Cdecl]<nuint, uint*, nuint>)currentEntityId)(context, &current);
        if (current != drive.Entity || !CreatureControl.CanDriveNow(drive.Lease)) return;
        var lanes = registers.Xmm(6);
        BitConverter.TryWriteBytes(lanes[..4], drive.Velocity.X);
        BitConverter.TryWriteBytes(lanes[4..8], drive.Velocity.Y);
        registers.Rbx = (registers.Rbx & ~(nuint)uint.MaxValue) | BitConverter.SingleToUInt32Bits(drive.Velocity.Z);
        if (active) Interlocked.Increment(ref _activeHits);
        else Interlocked.Increment(ref _neutralHits);
    }

    private async Task<string> Flight(WorldPosition floor)
    {
        const string stores = "creature_flight.velocity_stores";
        Require(Capabilities.Is(stores), Capabilities.Why(stores));
        var current = Symbols.Get("world/CurrentEntityId");
        var flyer = EntityRef.Of(await Spawn.Entity("Enemy_Vulture_Hover_Roaming_Coldheights", floor with { X = floor.X - 5, Y = floor.Y + 10 },
            0, new SpawnOptions { Tag = Test, Flags = SpawnFlags.Transient }));
        Require(flyer.HasSerial, "stock Whitewing Vulture did not spawn");
        ControlLeaseId lease = default;
        try
        {
            await Until(() => World.Has(Live(flyer), "DynamicFlying") && World.Has(Live(flyer), "ActorInput"), 100, "stock flyer has no flying body");
            var request = CreatureControl.Acquire(flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
            Require(request.Ok, $"flyer broker refused: {request.Reason}");
            lease = request.Lease;
            var granted = await CreatureControl.WaitActive(lease, 5);
            Require(granted.Ok, $"flyer broker never granted authority: {granted.Reason}");
            var actorState = Field<ulong>("Actor", "currentState");
            var flying = 1UL << Enum("keen::actor::StateFlag", "Flying");
            if ((Read<ulong>(flyer, "Actor", actorState) & flying) == 0)
            {
                const string start = "StartFlyingEvent";
                var data = new byte[Type(start).Size];
                Set(data, start, "targetId", Live(flyer).Value);
                _pending.Enqueue(ctx => ctx.EmitEvent(start, data));
                await Until(() => (Read<ulong>(flyer, "Actor", actorState) & flying) != 0, 300, "stock flyer never entered native Flying state");
            }

            using var active = Hooks.Mid("creature-flight/ActiveVelocityStore", (ref Registers r) => FlyingStore(ref r, current, true));
            using var neutral = Hooks.Mid("creature-flight/NeutralVelocityStore", (ref Registers r) => FlyingStore(ref r, current, false));
            var inputField = Field<Vector3>("ActorInput", "desiredWorldMoveInput");
            var gaitField = Field<byte>("ActorInput", "locomotionSpeed");
            var speed = (byte)Enum("LocomotionSpeedSelector", "Run");
            var zero = (byte)Enum("LocomotionSpeedSelector", "Zero");
            async Task<Vector3> Leg(Vector3 command, Vector3? @override, int steps)
            {
                var origin = Transform(flyer).Position;
                for (var i = 0; i < steps; ++i)
                {
                    Require(CreatureControl.CanDriveNow(lease), "flyer drive authority lost");
                    Write(flyer, "ActorInput", inputField, command);
                    Write(flyer, "ActorInput", gaitField, command == Vector3.Zero ? zero : speed);
                    Volatile.Write(ref _flightOverride, @override is { } v ? new FlightOverride(Live(flyer).Value, lease, v) : null);
                    await Context.Scheduler.NextTick();
                }
                var p = Transform(flyer).Position;
                return new Vector3((float)(p.X - origin.X), (float)(p.Y - origin.Y), (float)(p.Z - origin.Z));
            }

            await Leg(Vector3.Zero, null, 15);
            var rise = await Leg(Vector3.Zero, Vector3.UnitY * 6, 30);
            var neutralHits = Volatile.Read(ref _neutralHits);
            var zeroActive = Volatile.Read(ref _activeHits);
            Require(rise.Y > 2 && neutralHits >= 20 && zeroActive == 0,
                $"neutral leg displaced {rise}, neutral/active hits {neutralHits}/{zeroActive}");
            var move = await Leg(Vector3.UnitX, Vector3.UnitZ * 8, 30);
            var activeHits = Volatile.Read(ref _activeHits);
            Require(move.Z > 2 && activeHits >= 20, $"active leg displaced {move}, active hits {activeHits}");
            var release = await Leg(Vector3.Zero, null, 20);
            Require(Math.Abs(release.Z) < 1, $"released flyer kept override speed: delta {release}");
            return $"Whitewing Vulture, neutral {neutralHits} hits and {rise.Y:F3} m rise, active {activeHits} hits and {move.Z:F3} m along override, released delta {release}";
        }
        finally
        {
            _pending.Clear();
            Volatile.Write(ref _flightOverride, null);
            if (lease != default) _ = CreatureControl.Release(lease);
            _ = Spawn.DestroyIfAlive(flyer);
        }
    }
}

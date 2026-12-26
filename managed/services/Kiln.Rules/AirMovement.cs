// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln;

internal static unsafe partial class AirRuntime
{
    private static readonly ReflectedShape Transform = new("keen::ecs::CurrentTransform",
        ("transform.position.x", 8), ("transform.position.y", 8), ("transform.position.z", 8));
    private static readonly ReflectedShape Guest = new("keen::ecs::InteractionAttachmentGuest",
        ("lastHostEntityId.id", 4), ("lastHostRootEntityId.id", 4));

    private record struct Position(long X, long Y, long Z);

    internal static void Report(bool dedicated)
    {
        if (FakeClock != null) { ServiceCaps.Report(AirCurrents.Capability, CapabilityState.Available); return; }
        var t = RulesInternalNative.T;
        var why = t == null || t->AirStep == null || t->AirStep(null, null, 0, 0, 0, null, null) != 0
            ? "The movement clock or glider state is unavailable."
            : !Capabilities.Is("systems.wraps") || !dedicated && !Capabilities.Is(Systems.PredictionCapability)
            ? "This game cannot wrap glider movement."
            : Transform.Get() is not { Why: null, Offsets: [0, 8, 16] } || Guest.Get() is not { Why: null, Offsets: [0, 4] }
            ? "The position or attachment layout changed." : null;
        RulesNet.AirAvailable = why == null;
        if (why == null) ServiceCaps.Report(AirCurrents.Capability, CapabilityState.Available);
        else ServiceCaps.Report(AirCurrents.Capability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, why);
    }

    private static ProgramWrap? _server, _prediction;
    private static bool _serverFailed, _predictionFailed;

    private static bool StagesReady(bool both) =>
        _server?.State == WrapState.Active && (!both || _prediction?.State == WrapState.Active);

    private static bool StagesFailed(bool both) => _serverFailed || both && _predictionFailed;

    private static void EnsureStages(bool server, bool prediction)
    {
        if (server) Attach(ref _server, ref _serverFailed, WorldKind.Server);
        if (prediction) Attach(ref _prediction, ref _predictionFailed, WorldKind.Prediction);
    }

    private static void Attach(ref ProgramWrap? wrap, ref bool failed, WorldKind world)
    {
        if (failed) return;
        if (wrap == null)
        {
            // A host can open a world and schedule air before its client directory exists.
            if (world == WorldKind.Prediction && Client.ClientWorldSteps == 0) return;
            try
            {
                var result = Systems.Wrap("resolve_actor_collider", new WrapOptions { World = world });
                if (!result.Ok || result.Wrap == null) throw new InvalidOperationException(result.Reason);
                wrap = result.Wrap;
                wrap.WhenArchetype(["PlayerInput"])
                    .BeforeEach((ref EntityView e) => Move(ref e, world == WorldKind.Prediction));
            }
            catch (Exception ex)
            {
                failed = true;
                RulesRuntime.Log(LogLevel.Warn, $"Air currents are unavailable in {world}. {ex.Message}");
                return;
            }
        }
        failed = wrap.State is WrapState.Refused or WrapState.Removed;
    }

    private static void RemoveStages()
    {
        _server?.Dispose();
        _prediction?.Dispose();
        _server = _prediction = null;
        _serverFailed = _predictionFailed = false;
    }

    // After velocity and locomotion_impulse, before the game's sweep. No Velocity access,
    // temporary save/restore pair, or pointer surviving the stage. See docs/re/rules.md.
    private static void Move(ref EntityView e, bool prediction)
    {
        lock (Gate)
        {
            var s = prediction && _remote != null ? _remote : Seats.GetValueOrDefault(e.Entity);
            if (s == null || s.Who.Entity != e.Entity || s.Failed || !s.Pilot.Confirmed || prediction && s.Peer != null) return;
            var pilot = s.Pilot;
            uint raw = 0, ticks = 0;
            var actor = Unsafe.AsPointer(ref Unsafe.AsRef(in e.Read<byte>("Actor")));
            if (RulesInternalNative.T->AirStep(e.ProgramContext, actor, e.Entity.Value, prediction ? 0 : s.Who.Handle,
                    e.Step, &raw, &ticks) != 0 || ticks == 0 ||
                e.Has("InteractionAttachmentGuest") && e.Read<ulong>("InteractionAttachmentGuest") != 0)
            {
                if (prediction) pilot.Predicted = default;
                else pilot.Last = default;
                return;
            }
            var pos = e.Read<Position>("CurrentTransform");
            var p = new WorldPosition(pos.X / AirSample.Scale, pos.Y / AirSample.Scale, pos.Z / AirSample.Scale);
            var sample = pilot.Move(prediction, AirTimeline.Near(raw, _time ?? pilot.From), ticks, p, true, _remote != null);
            var y = (Int128)pos.Y + sample.Units;
            if (sample.Units != 0 && y <= long.MaxValue && y >= long.MinValue)
                e.Write<Position>("CurrentTransform").Y = (long)y;
        }
    }
}

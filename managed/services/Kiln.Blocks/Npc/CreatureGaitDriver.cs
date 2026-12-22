// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Selects authored ground animation gaits using motion measured while a mod holds the body. While the body is in
/// the air (since 1.0) the driver waits, and goes on after the touch-down.</summary>
[ServerOnly]
public sealed class CreatureGaitDriver
{
    private readonly Guid _template;
    private readonly ControlBodyKey _body;
    private readonly ControlLeaseId _control;
    private readonly int _priority;
    private readonly ModContext _owner;
    private readonly Func<bool>? _seatActive;
    private readonly GroundSpeedSample _motion = new();
    private readonly SpeedGaitSelection _selection;
    private AnimationLease? _animation;

    private CreatureGaitDriver(GaitProfile gaits, Guid template, ControlLeaseSnapshot control, int priority, ModContext owner,
        Func<bool>? seatActive)
    {
        _template = template;
        _body = control.Body;
        _control = control.Lease;
        _priority = priority;
        _owner = owner;
        _seatActive = seatActive;
        _selection = new SpeedGaitSelection(gaits);
        _owner.Tick.Pre += Update;
    }

    internal static CreatureGaitDriver Start(GaitProfile gaits, Guid template, ControlLeaseId lease, int priority,
        Func<bool>? seatActive = null)
    {
        if (TaskBackend.Current is not { OnServerTick: true, ServerSession: not 0 } ||
            ModContext.CurrentMod is not { } owner || !Capabilities.Is(CreatureControl.Caps.Ground) ||
            CreatureControl.Inspect(lease) is not { } control || !CreatureControl.CanDriveGround(owner.Owner, control))
            throw new InvalidOperationException("Starting gaits requires the calling mod's active ground control lease.");
        if (template == Guid.Empty || !Spawn.Available || Spawn.Inspect(control.Body.Entity)?.Template != template)
            throw new InvalidOperationException("The control lease must be on a body of this creature's authored template.");
        return new CreatureGaitDriver(gaits, template, control, priority, owner, seatActive);
    }

    /// <summary>The measured horizontal speed in metres per second over up to the last 200 ms of game time.</summary>
    public double? MeasuredSpeed { get; private set; }
    /// <summary>The graph input id requested for movement. A higher priority animation layer may take precedence.</summary>
    public uint? RequestedState { get; private set; }
    /// <summary>Why the driver is waiting or a request was refused. Null after submitting a gait.</summary>
    public string? Reason { get; private set; }

    private void Update(in TickInfo tick)
    {
        if (_seatActive?.Invoke() == false)
        {
            _owner.Tick.Pre -= Update;
            Invalidate("The ride seat ended or lost confirmation.");
            return;
        }
        if (!Capabilities.Is(CreatureControl.Caps.Ground) || CreatureControl.Inspect(_control) is not { } control ||
            control.IsTerminal || control.Body != _body)
        {
            _owner.Tick.Pre -= Update;
            Invalidate("Ground control ended.");
            return;
        }
        if (InTheAir(control))
        {
            Invalidate("The creature is in the air.");
            return;
        }
        if (!CreatureControl.CanDriveGround(_owner.Owner, control))
        {
            Invalidate("Ground control is preempted or unavailable.");
            return;
        }
        var entity = control.Body.Entity;
        if (!Spawn.Available || Spawn.Inspect(entity) is not { Template: { } actual } info || actual != _template)
        {
            Invalidate("The lease body does not have this creature's template and transform.");
            return;
        }

        var yawDegrees = World.Available && World.Transform(entity) is { } xform ? xform.YawDegrees : info.YawDegrees;
        var sample = _motion.MeasureMotion(control.Body, control.TransitionSequence, tick.Step, tick.ClockDelta,
            info.Position, yawDegrees);
        MeasuredSpeed = sample?.Speed;
        if (sample is not { } motion)
        {
            ReleaseAnimation();
            _selection.Reset();
            Reason = "Waiting for adjacent simulation samples on this body.";
            return;
        }

        var state = _selection.ObserveMotion(motion.Speed, motion.YawDegreesPerSecond);
        if (_animation?.Status is AnimationPlaybackStatus.Unavailable or AnimationPlaybackStatus.Released)
            ReleaseAnimation();
        if (_animation is { } lease)
        {
            if (RequestedState != state && !ActorAnimations.SetLocomotionStates(lease, state, state))
            {
                Invalidate("The gait animation lease ended.");
                return;
            }
        }
        else
        {
            // Both paths use the measured gait. The engine may still call its stock idle branch while the body coasts.
            var result = ActorAnimations.OverrideLocomotionStates(entity, state, _priority, () =>
                _seatActive?.Invoke() != false && Capabilities.Is(CreatureControl.Caps.Ground) &&
                CreatureControl.CanDriveGround(_owner.Owner, control));
            if (!result.Ok)
            {
                Reason = result.Reason;
                return;
            }
            _animation = result.Lease;
        }
        RequestedState = state;
        Reason = null;
    }

    // A flight of the lease, whoever started it. An answer that says nothing (Step 0: no table) is not the air.
    private static bool InTheAir(ControlLeaseSnapshot control) =>
        CreatureControl.ReadFlight(control) is
        {
            Step: not 0,
            Phase: FlightPhase.TakingOff or FlightPhase.Airborne or FlightPhase.Landing or FlightPhase.Falling,
        };

    /// <summary>Releases the animation request and forgets the speed history. Call before a teleport.</summary>
    [TickThreadOnly]
    public void Reset()
    {
        RequireOwner();
        Invalidate(null);
    }

    /// <summary>Stops measuring and releases the gait request. The ground control lease belongs to its caller.</summary>
    [TickThreadOnly]
    public void Stop()
    {
        RequireOwner();
        _owner.Tick.Pre -= Update;
        Invalidate(null);
    }

    private void Invalidate(string? reason)
    {
        ReleaseAnimation();
        _motion.Reset();
        _selection.Reset();
        MeasuredSpeed = null;
        Reason = reason;
    }

    private void ReleaseAnimation()
    {
        if (_animation is { } lease) ActorAnimations.Release(lease);
        _animation = null;
        RequestedState = null;
    }

    private void RequireOwner()
    {
        Game.AssertTickThread();
        if (ModContext.CurrentMod != _owner)
            throw new InvalidOperationException("Only the owner of a gait driver can update or reset it.");
    }
}

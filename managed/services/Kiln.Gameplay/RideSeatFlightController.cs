// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

internal enum VoluntaryLandingStart { ReadyToDetach, InProgress, Refused, Fatal }

internal enum VoluntaryLandingStep { InProgress, Landed, Aborted, Fatal }

internal readonly record struct RideFlightDriveStep(bool HasCommand, Vector3 Move, Vector3 Look);

internal interface IRideFlightApi
{
    bool LandingAvailable { get; }
    WorldPosition? BodyPosition(EntityId body);
    FlightState StartFlight(ControlLeaseSnapshot authority, RideFlight config);
    FlightResult DriveFlight(ControlLeaseSnapshot authority, Vector3 move, Vector3 look);
    FlightState InspectFlight(ControlLeaseSnapshot authority);
    FlightState LandFlight(ControlLeaseSnapshot authority, WorldPosition site);

    /// <summary>The newest reading of the lease's flight. The default reads nothing (step 0).</summary>
    FlightReading ReadFlight(ControlLeaseSnapshot authority) => default;
}

internal sealed class LiveRideFlightApi(ulong owner, Func<Func<FlightState>, FlightState> asOwnerState,
    Func<Func<FlightResult>, FlightResult> asOwnerResult) : IRideFlightApi
{
    public bool LandingAvailable => Capabilities.Is("creature_control.flight.landing");

    public WorldPosition? BodyPosition(EntityId body) => World.Available ? World.Position(body) : null;

    public FlightState StartFlight(ControlLeaseSnapshot authority, RideFlight config) => asOwnerState(() => config.Mode switch
    {
        RideFlightMode.Hover when config.Profile is { } profile =>
            CreatureControl.StartFlight(authority, profile),
        RideFlightMode.Hover =>
            CreatureControl.StartFlight(authority),
        RideFlightMode.Momentum when config.Profile is { } profile && config.Momentum is { } momentum =>
            CreatureControl.StartMomentumFlight(authority, profile, momentum),
        RideFlightMode.Momentum =>
            CreatureControl.StartMomentumFlight(authority),
        _ => new FlightState(FlightPhase.Grounded, FlightResult.Unavailable, 0, default, null),
    });

    public FlightResult DriveFlight(ControlLeaseSnapshot authority, Vector3 move, Vector3 look) =>
        asOwnerResult(() => CreatureControl.DriveFlight(authority, move, look));

    public FlightState InspectFlight(ControlLeaseSnapshot authority) =>
        asOwnerState(() => CreatureControl.InspectFlight(authority));

    public FlightState LandFlight(ControlLeaseSnapshot authority, WorldPosition site) =>
        asOwnerState(() => CreatureControl.LandFlight(authority, site));

    // every step of every ride: no closure, no garbage
    public FlightReading ReadFlight(ControlLeaseSnapshot authority) => CreatureControl.FlightOf(owner, authority);
}

/// <summary>Maps fresh player move, camera look, and climb/descend controls onto world-space flight directions.</summary>
internal sealed class RideFlightSteering
{
    private const float InputDeadzone = 0.05f;
    private Vector2 _heading = Vector2.UnitY;
    private bool _hasHeading;

    internal Vector2 Heading => _heading;
    internal bool HasHeading => _hasHeading;

    internal void ResetHeading(Vector2 heading)
    {
        var lenSq = heading.LengthSquared();
        if (float.IsFinite(lenSq) && lenSq > 1e-6f)
        {
            _heading = Vector2.Normalize(heading);
            _hasHeading = true;
        }
        else
        {
            _heading = Vector2.UnitY;
            _hasHeading = false;
        }
    }

    internal static bool WantsClimb(PlayerInputSample sample) =>
        sample.Status == PlayerInputStatus.Fresh &&
        (sample.Fields & PlayerInputFields.Jump) != 0 &&
        (sample.Held & PlayerInputButtons.Jump) != 0 &&
        !((sample.Fields & PlayerInputFields.Sneak) != 0 && (sample.Held & PlayerInputButtons.Sneak) != 0);

    internal RideFlightDriveStep Step(PlayerInputSample sample)
    {
        if (sample.Status != PlayerInputStatus.Fresh)
            return new(HasCommand: false, Vector3.Zero, Vector3.Zero);

        var hasLook = (sample.Fields & PlayerInputFields.Look) != 0 && IsFinite(sample.Look);
        if (hasLook)
        {
            var flat = new Vector2(sample.Look.X, sample.Look.Z);
            var flatLenSq = flat.LengthSquared();
            if (float.IsFinite(flatLenSq) && flatLenSq > 1e-6f)
            {
                _heading = Vector2.Normalize(flat);
                _hasHeading = true;
            }
        }

        var local = (sample.Fields & PlayerInputFields.Move) != 0 &&
                    float.IsFinite(sample.Move.X) && float.IsFinite(sample.Move.Y)
            ? sample.Move : Vector2.Zero;
        var localLen = local.Length();
        if (!float.IsFinite(localLen) || localLen <= InputDeadzone)
            local = Vector2.Zero;
        else if (localLen > 1f)
            local /= localLen;

        Vector2 worldXZ;
        if (local == Vector2.Zero)
        {
            worldXZ = Vector2.Zero;
        }
        else
        {
            var forward = _hasHeading ? _heading : Vector2.UnitY;
            var right = new Vector2(forward.Y, -forward.X);
            worldXZ = forward * local.Y + right * local.X;
            var worldLen = worldXZ.Length();
            if (!float.IsFinite(worldLen)) worldXZ = Vector2.Zero;
            else if (worldLen > 1f) worldXZ /= worldLen;
        }

        var climb = (sample.Fields & PlayerInputFields.Jump) != 0 && (sample.Held & PlayerInputButtons.Jump) != 0;
        var descend = (sample.Fields & PlayerInputFields.Sneak) != 0 && (sample.Held & PlayerInputButtons.Sneak) != 0;
        var vertical = (climb ? 1f : 0f) - (descend ? 1f : 0f);
        var move = new Vector3(worldXZ.X, vertical, worldXZ.Y);

        Vector3 look;
        if (hasLook)
        {
            var lookLenSq = sample.Look.LengthSquared();
            look = float.IsFinite(lookLenSq) && lookLenSq > 1e-6f ? Vector3.Normalize(sample.Look) : Vector3.Zero;
        }
        else if (_hasHeading && move != Vector3.Zero)
        {
            look = new Vector3(_heading.X, 0f, _heading.Y);
        }
        else
        {
            look = Vector3.Zero;
        }

        return new(HasCommand: true, move, look);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>Connects a confirmed protected ride to its exact winning Ridden flight lease transition: a seat with
/// <see cref="RideSeat.Flight"/> takes off by itself and keeps flying seats' rules, a ground seat follows a flight that
/// someone else started (<see cref="Adopt"/>).</summary>
internal sealed class RideSeatFlightController
{
    internal const double UnreadySeconds = 2.0;

    private readonly EntityId _bodyId;
    private readonly RideFlight? _config;  // null: a ground seat
    private readonly IRideFlightApi _api;
    private readonly RideFlightSteering _steering = new();
    private ulong _transitionSequence;
    private double _unreadyTime;
    private bool _started;
    private bool _landed;

    internal RideSeatFlightController(EntityId bodyId, RideFlight? config, IRideFlightApi api, Vector2? initialHeading = null)
    {
        _bodyId = bodyId;
        _config = config;
        _api = api;
        if (initialHeading is { } heading) _steering.ResetHeading(heading);
    }

    internal bool Started => _started;
    internal bool Landed => _landed;
    internal RideFlight? Config => _config;
    internal ulong TransitionSequence => _transitionSequence;

    /// <summary>The flight phase of the last step.</summary>
    internal FlightPhase Phase { get; private set; }

    /// <summary>Which way the rider last looked in the air, for the ground steering after a landing.</summary>
    internal Vector2? Heading => _steering.HasHeading ? _steering.Heading : null;

    /// <summary>A ground seat's creature is off the ground: follow the flight someone started on the ride's lease.</summary>
    internal void Adopt(ulong transitionSequence)
    {
        if (_started) return;
        _started = true;
        _transitionSequence = transitionSequence;
        _unreadyTime = 0;
        _landed = false;
    }

    internal void SeedHeading(Vector2 heading)
    {
        if (!_steering.HasHeading) _steering.ResetHeading(heading);
    }

    internal static bool TryLandingSite(WorldPosition bodyPosition, float? clearanceMetres, out WorldPosition site)
    {
        site = default;
        if (!double.IsFinite(bodyPosition.X) || !double.IsFinite(bodyPosition.Y) || !double.IsFinite(bodyPosition.Z) ||
            clearanceMetres is not { } clearance || !float.IsFinite(clearance) || clearance < 0f || clearance > 32f)
            return false;
        var drop = clearance > 0f ? (double)clearance : 1e-4;
        var siteY = bodyPosition.Y - drop;
        if (!double.IsFinite(siteY) || !(bodyPosition.Y > siteY) || bodyPosition.Y - siteY > 32.0)
            return false;
        site = bodyPosition with { Y = siteY };
        return true;
    }

    internal RideReason Drive(ControlLeaseSnapshot authority, PlayerInputSample sample, double seconds,
        FlightReading reading = default, RideDrive drive = RideDrive.Seat)
    {
        if (!authority.CanDrive || authority.TransitionSequence == 0) return RideReason.AuthorityLost;

        if (!_started)
            return Start(authority);

        if (authority.TransitionSequence != _transitionSequence)
            return RideReason.AuthorityLost;

        // Knocked out of the air: the engine flies again by itself. inspect_flight says LostAuthority meanwhile.
        if (reading.Step != 0 && reading.Phase == FlightPhase.Falling)
        {
            Phase = FlightPhase.Falling;
            _unreadyTime = 0;
            return RideReason.None;
        }

        var state = _api.InspectFlight(authority);
        var failure = InspectFailure(state, came: Phase);
        if (failure != RideReason.None) return failure;
        Phase = reading.Step != 0 && reading.Phase == FlightPhase.Suspended ? FlightPhase.Suspended : state.Phase;
        // A ground seat has nothing to say on the ground: its ground steering does, from the next step on.
        if (_config is null && OnGround(state)) return RideReason.None;

        if (state.Phase == FlightPhase.Grounded)
        {
            if (state.Result != FlightResult.Accepted) return RideReason.Unavailable;
            _landed = true;
            _unreadyTime = 0;
            return drive == RideDrive.Seat && RideFlightSteering.WantsClimb(sample) ? RestartGrounded(authority) : RideReason.None;
        }

        _landed = false;
        // Taking off and landing: the engine or Kiln's approach owns the body.
        if (state.Phase is FlightPhase.TakingOff or FlightPhase.Landing)
        {
            _unreadyTime = 0;
            return RideReason.None;
        }

        if (state.Phase != FlightPhase.Airborne)
            return RideReason.Unavailable;

        // The body isn't ready (nothing loaded where it is): the flight waits and goes on, or says itself when it is over.
        // The seat's own patience is for a flight that never starts to answer.
        if (reading.Step != 0 &&
            (reading.Phase == FlightPhase.Suspended ||
             (reading.Phase == FlightPhase.Airborne && reading.Result == FlightResult.NotReady)))
            seconds = 0;

        if (state.Result == FlightResult.NotReady)
            return AdvanceUnready(seconds);

        // Only the mod steers: the seat hovers (a momentum flight coasts), and the mod's order after it wins.
        if (drive == RideDrive.Mod)
            return Driven(_api.DriveFlight(authority, Vector3.Zero, Vector3.Zero), seconds);

        var step = _steering.Step(sample);
        if (!step.HasCommand)
        {
            if (state.Result == FlightResult.Accepted)
            {
                _unreadyTime = 0;
                return RideReason.None;
            }
            if (state.Result != FlightResult.LandingAborted)
                return RideReason.None;
            // Native fill() overwrites NotReady with latched LandingAborted until DriveFlight accepts a command.
            // Probe readiness with neutral zero input (identical to stale hover/momentum) so unready stores still time out.
            return Driven(_api.DriveFlight(authority, Vector3.Zero, Vector3.Zero), seconds);
        }

        return Driven(_api.DriveFlight(authority, step.Move, step.Look), seconds);
    }

    private RideReason Driven(FlightResult result, double seconds)
    {
        if (result == FlightResult.Accepted)
        {
            _unreadyTime = 0;
            return RideReason.None;
        }
        return result switch
        {
            FlightResult.NoAuthority => RideReason.AuthorityLost,
            FlightResult.NotReady => AdvanceUnready(seconds),
            _ => RideReason.Unavailable,
        };
    }

    internal VoluntaryLandingStart BeginVoluntaryLanding(ControlLeaseSnapshot? authority, out RideReason reason,
        FlightReading reading = default)
    {
        if (!_started)
        {
            reason = RideReason.None;
            return VoluntaryLandingStart.ReadyToDetach;
        }
        if (authority is not { CanDrive: true } || authority.TransitionSequence == 0 ||
            authority.TransitionSequence != _transitionSequence)
        {
            reason = RideReason.AuthorityLost;
            return VoluntaryLandingStart.Fatal;
        }

        // A knocked-down or suspended creature can't be told to land: the ride goes on.
        if (reading.Step != 0 && reading.Phase is FlightPhase.Falling or FlightPhase.Suspended)
        {
            reason = RideReason.ProtectionUnavailable;
            return VoluntaryLandingStart.Refused;
        }

        var state = _api.InspectFlight(authority);
        var failure = InspectFailure(state, came: Phase);
        if (failure != RideReason.None)
        {
            reason = failure;
            return VoluntaryLandingStart.Fatal;
        }

        if (_config is null && OnGround(state))
        {
            reason = RideReason.None;
            return VoluntaryLandingStart.ReadyToDetach;
        }

        if (state.Phase == FlightPhase.Grounded)
        {
            if (state.Result != FlightResult.Accepted)
            {
                reason = RideReason.Unavailable;
                return VoluntaryLandingStart.Fatal;
            }
            _unreadyTime = 0;
            reason = RideReason.None;
            return VoluntaryLandingStart.ReadyToDetach;
        }

        if (state.Phase == FlightPhase.Landing)
        {
            reason = RideReason.None;
            return VoluntaryLandingStart.InProgress;
        }

        if (state.Phase != FlightPhase.Airborne || state.Result == FlightResult.NotReady)
        {
            reason = RideReason.ProtectionUnavailable;
            return VoluntaryLandingStart.Refused;
        }

        if (!_api.LandingAvailable)
        {
            reason = RideReason.Unavailable;
            return VoluntaryLandingStart.Refused;
        }

        // Kiln has looked at the ground below and it is no place to land: say so now. A landing would only hover over it until
        // it gave up, with no word to the mod. Not looked yet (Pending): try.
        if (reading.Step != 0 && reading.Phase == FlightPhase.Airborne && BadPlace(reading.Landing.Refusal))
        {
            reason = RideReason.ProtectionUnavailable;
            return VoluntaryLandingStart.Refused;
        }

        if (_api.BodyPosition(_bodyId) is not { } pos || !TryLandingSite(pos, state.ClearanceMetres, out var site))
        {
            reason = RideReason.ProtectionUnavailable;
            return VoluntaryLandingStart.Refused;
        }

        var landing = _api.LandFlight(authority, site);
        if (landing.Result == FlightResult.NoAuthority)
        {
            reason = RideReason.AuthorityLost;
            return VoluntaryLandingStart.Fatal;
        }
        if (landing.Result is FlightResult.NotStarted or FlightResult.UnsupportedBody)
        {
            reason = RideReason.Unavailable;
            return VoluntaryLandingStart.Fatal;
        }
        if (landing.Result == FlightResult.Unavailable)
        {
            reason = RideReason.Unavailable;
            return landing.Phase == FlightPhase.Airborne ? VoluntaryLandingStart.Refused : VoluntaryLandingStart.Fatal;
        }
        if (landing.Phase == FlightPhase.LostAuthority)
        {
            reason = RideReason.AuthorityLost;
            return VoluntaryLandingStart.Fatal;
        }
        if (landing.Phase == FlightPhase.TimedOut)
        {
            reason = RideReason.TimedOut;
            return VoluntaryLandingStart.Fatal;
        }
        if (landing.Result is FlightResult.LandingAborted or FlightResult.NotReady)
        {
            reason = RideReason.ProtectionUnavailable;
            return VoluntaryLandingStart.Refused;
        }
        if (landing.Phase == FlightPhase.Grounded && landing.Result == FlightResult.Accepted)
        {
            _landed = true;
            _unreadyTime = 0;
            reason = RideReason.None;
            return VoluntaryLandingStart.ReadyToDetach;
        }
        if (landing.Phase == FlightPhase.Landing && landing.Result == FlightResult.Accepted)
        {
            _unreadyTime = 0;
            reason = RideReason.None;
            return VoluntaryLandingStart.InProgress;
        }

        reason = RideReason.ProtectionUnavailable;
        return VoluntaryLandingStart.Refused;
    }

    internal VoluntaryLandingStep StepLanding(ControlLeaseSnapshot? authority, double seconds, out RideReason reason,
        FlightReading reading = default)
    {
        if (!_started)
        {
            reason = RideReason.None;
            return VoluntaryLandingStep.Landed;
        }
        if (authority is not { CanDrive: true } || authority.TransitionSequence == 0 ||
            authority.TransitionSequence != _transitionSequence)
        {
            reason = RideReason.AuthorityLost;
            return VoluntaryLandingStep.Fatal;
        }

        if (reading.Step != 0 && reading.Phase is FlightPhase.Falling or FlightPhase.Suspended)
        {
            Phase = reading.Phase;
            reason = RideReason.None;
            return VoluntaryLandingStep.InProgress;
        }

        var state = _api.InspectFlight(authority);
        var failure = InspectFailure(state, came: FlightPhase.Landing);
        if (failure != RideReason.None)
        {
            reason = failure;
            return VoluntaryLandingStep.Fatal;
        }
        Phase = state.Phase;

        if (_config is null && OnGround(state))
        {
            _landed = true;
            reason = RideReason.None;
            return VoluntaryLandingStep.Landed;
        }

        if (state.Phase == FlightPhase.Grounded)
        {
            if (state.Result != FlightResult.Accepted)
            {
                reason = RideReason.Unavailable;
                return VoluntaryLandingStep.Fatal;
            }
            _landed = true;
            _unreadyTime = 0;
            reason = RideReason.None;
            return VoluntaryLandingStep.Landed;
        }

        if (state.Phase == FlightPhase.Landing)
        {
            reason = RideReason.None;
            return VoluntaryLandingStep.InProgress;
        }

        // Back in the air (broken off by itself), or a take-off broke it off.
        if (state.Phase is FlightPhase.Airborne or FlightPhase.TakingOff)
        {
            _unreadyTime = 0;
            reason = RideReason.None;
            return VoluntaryLandingStep.Aborted;
        }

        reason = RideReason.Unavailable;
        return VoluntaryLandingStep.Fatal;
    }

    private RideReason Start(ControlLeaseSnapshot authority)
    {
        if (_config is not { } config) return RideReason.None;  // a ground seat starts nothing
        var started = _api.StartFlight(authority, config);
        if (started.Result != FlightResult.Accepted)
            return started.Result == FlightResult.NoAuthority ? RideReason.AuthorityLost : RideReason.Unavailable;
        if (started.Phase == FlightPhase.LostAuthority) return RideReason.AuthorityLost;
        if (started.Phase == FlightPhase.TimedOut) return RideReason.TimedOut;
        if (started.Phase is not (FlightPhase.TakingOff or FlightPhase.Airborne)) return RideReason.Unavailable;

        _started = true;
        _landed = false;
        _transitionSequence = authority.TransitionSequence;
        _unreadyTime = 0;
        Phase = started.Phase;
        return RideReason.None;
    }

    private RideReason RestartGrounded(ControlLeaseSnapshot authority)
    {
        // Always reuse the boarding mode and profile. Only a flying seat gets here.
        var restarted = _api.StartFlight(authority, _config!.Value);
        if (restarted.Result == FlightResult.NoAuthority)
            return RideReason.AuthorityLost;
        if (restarted.Result is FlightResult.Unavailable or FlightResult.UnsupportedBody or FlightResult.NotStarted)
            return RideReason.Unavailable;
        if (restarted.Phase == FlightPhase.LostAuthority) return RideReason.AuthorityLost;
        if (restarted.Phase == FlightPhase.TimedOut) return RideReason.TimedOut;
        if (restarted.Result == FlightResult.NotReady) return RideReason.None;
        if (restarted.Result != FlightResult.Accepted || restarted.Phase is not (FlightPhase.TakingOff or FlightPhase.Airborne))
            return RideReason.Unavailable;

        _landed = false;
        _unreadyTime = 0;
        return RideReason.None;
    }

    private RideReason AdvanceUnready(double seconds)
    {
        if (double.IsPositiveInfinity(seconds)) _unreadyTime = double.PositiveInfinity;
        else if (double.IsFinite(seconds) && seconds > 0) _unreadyTime += seconds;
        return _unreadyTime > UnreadySeconds ? RideReason.TimedOut : RideReason.None;
    }

    // A refusal that is about the place, also one a later Kiln adds.
    private static bool BadPlace(LandingRefusal refusal) => refusal is not (LandingRefusal.None or LandingRefusal.Pending or
        LandingRefusal.NotFlying or LandingRefusal.Unavailable or LandingRefusal.NoAuthority);

    private static bool OnGround(FlightState state) =>
        state.Phase is FlightPhase.Grounded or FlightPhase.TimedOut || state.Result == FlightResult.NotStarted;

    private RideReason InspectFailure(FlightState state, FlightPhase came)
    {
        if (state.Result == FlightResult.NoAuthority)
            return RideReason.AuthorityLost;
        // A ground seat goes back to its ground steering: no ended or failed take-off and no touch-down ends it.
        if (_config is null && OnGround(state))
            return RideReason.None;
        if (state.Result is FlightResult.Unavailable or FlightResult.UnsupportedBody or FlightResult.NotStarted)
            return RideReason.Unavailable;
        if (state.Phase == FlightPhase.LostAuthority)
            return RideReason.AuthorityLost;
        if (state.Phase == FlightPhase.TimedOut)
            return RideReason.TimedOut;
        // A flying seat's creature touches down only by a landing (Kiln's or the mod's) or after a knock-down (including through a suspended wait).
        if (state.Phase == FlightPhase.Grounded && !(_landed || came is FlightPhase.Landing or FlightPhase.Falling or FlightPhase.Suspended))
            return RideReason.Unavailable;
        return RideReason.None;
    }
}

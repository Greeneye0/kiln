// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

/// <summary>The server flight controller phase for this lease transition.</summary>
public enum FlightPhase
{
    /// <summary>The body is on the ground.</summary>
    Grounded = 0,
    /// <summary>The native takeoff is pending or playing. The controller leaves its root motion in charge.</summary>
    TakingOff = 1,
    /// <summary>The body accepts flight input.</summary>
    Airborne = 2,
    /// <summary>The body is approaching a supported landing.</summary>
    Landing = 3,
    /// <summary>The native takeoff did not complete in time.</summary>
    TimedOut = 4,
    /// <summary>The transition no longer owns the body.</summary>
    LostAuthority = 5,
    /// <summary>Off the ground without flying: knocked out of the air, or a touchdown over an edge. The rider stays seated.
    /// Ends in <see cref="Grounded"/> or <see cref="Airborne"/>. Only <see cref="CreatureControl.ReadFlight"/>, a ride and
    /// <see cref="FlightPhaseChangedEvent"/> report it; <see cref="CreatureControl.InspectFlight"/> goes on saying
    /// <see cref="LostAuthority"/> here. Since 1.0.</summary>
    Falling = 6,
}

/// <summary>The outcome of a server flight operation.</summary>
public enum FlightResult
{
    /// <summary>The operation was accepted for the current transition.</summary>
    Accepted = 0,
    /// <summary>The checked flight controller is unavailable.</summary>
    Unavailable = 1,
    /// <summary>The snapshot does not authorize flight.</summary>
    NoAuthority = 2,
    /// <summary>The body lacks compatible native flight data.</summary>
    UnsupportedBody = 3,
    /// <summary>The actor is not ready or its native state does not allow the operation.</summary>
    NotReady = 4,
    /// <summary>The transition has no active flight.</summary>
    NotStarted = 5,
    /// <summary>A suitable site or supported contact could not be confirmed within the landing window.</summary>
    LandingAborted = 6,
}

/// <summary>Limits held for one flight lease transition.</summary>
/// <param name="HorizontalMetresPerSecond">Maximum horizontal speed, 0.5 to 60 m/s.</param>
/// <param name="ClimbMetresPerSecond">Maximum vertical speed, 0.5 to 20 m/s.</param>
/// <param name="AccelerationMetresPerSecondSquared">Maximum acceleration, 0.5 to 60 m/s².</param>
/// <param name="CeilingMetres">Maximum commanded rise above the loaded surface, 2 to 200 m.</param>
public readonly record struct FlightProfile(
    float HorizontalMetresPerSecond,
    float ClimbMetresPerSecond,
    float AccelerationMetresPerSecondSquared,
    float CeilingMetres);

/// <summary>Coasting and turning limits for momentum flight.</summary>
/// <param name="DecelerationMetresPerSecondSquared">Braking and coasting deceleration, 0.1 to 60 m/s².</param>
/// <param name="TurnDegreesPerSecond">Maximum change of horizontal velocity direction, 5 to 720 degrees/s.</param>
public readonly record struct FlightMomentum(float DecelerationMetresPerSecondSquared, float TurnDegreesPerSecond);

/// <summary>The flight controller's last server-step reading.</summary>
/// <param name="Phase">The body's current phase.</param>
/// <param name="Result">The outcome of the operation.</param>
/// <param name="CommandStep">The most recent accepted input's server step, or zero before input.</param>
/// <param name="CommandedVelocity">World velocity sent to the controller in m/s.</param>
/// <param name="ClearanceMetres">The last loaded surface reading below the body, or null when unavailable.</param>
public readonly record struct FlightState(
    FlightPhase Phase, FlightResult Result, ulong CommandStep, Vector3 CommandedVelocity, float? ClearanceMetres);

public static unsafe partial class CreatureControl
{
    /// <summary>Requests native takeoff from the ground or takes over an already-airborne compatible body.</summary>
    /// <remarks>The caller must own this exact active <see cref="ControlRole.PetFollow"/> transition. A <see cref="ControlRole.Ridden"/>
    /// transition qualifies only in a marked lab session with ridden flight switched on. The profile is fixed for the transition. The
    /// native transition finishes before steering begins. This operation controls the creature alone. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState StartFlight(ControlLeaseSnapshot authority, FlightProfile profile)
        => StartFlightCore(authority, profile, null);

    /// <summary>Starts scripted hover with the body's spawned run speed and the declared acceleration multiplier.</summary>
    /// <remarks>Limits are sampled once for the lease transition. The multiplier scales the template acceleration. The horizontal speed and acceleration are capped
    /// at 60. Vertical speed is capped at 4 m/s and the clearance ceiling is 24 m. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.FlightProfiles)]
    public static FlightState StartFlight(ControlLeaseSnapshot authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!ModContext.TryCallerOrRetired("CreatureControl.StartFlight", out _)) return LateFlight();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.StartFlight");
        return Capabilities.Is(Caps.FlightProfiles) ? StartFlightCore(authority, null, null) : UnavailableFlight();
    }

    /// <summary>Starts a scripted flight using bounded turns and release-to-coast momentum.</summary>
    /// <remarks>The controller starts from the creature's measured velocity. The chosen mode remains in effect for
    /// this lease transition. A subsequent controller can choose a different mode on a new lease transition. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState StartMomentumFlight(ControlLeaseSnapshot authority, FlightProfile profile, FlightMomentum momentum)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!(momentum.DecelerationMetresPerSecondSquared is >= 0.1f and <= 60 &&
              momentum.TurnDegreesPerSecond is >= 5 and <= 720))
            throw new ArgumentOutOfRangeException(nameof(momentum), "momentum limits must be finite and within their supported ranges");
        return StartFlightCore(authority, profile, momentum);
    }

    /// <summary>Starts scripted momentum flight using the body's spawned speed and the declared momentum profile.</summary>
    /// <remarks>Each new flight lease transition samples acceleration, deceleration and turn rate together.
    /// Subsequent pack edits apply on a new transition. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.FlightProfiles)]
    public static FlightState StartMomentumFlight(ControlLeaseSnapshot authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!ModContext.TryCallerOrRetired("CreatureControl.StartMomentumFlight", out _)) return LateFlight();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.StartMomentumFlight");
        return Capabilities.Is(Caps.FlightProfiles)
            ? StartFlightCore(authority, null, null, momentumDefaults: true) : UnavailableFlight();
    }

    private static FlightState StartFlightCore(ControlLeaseSnapshot authority, FlightProfile? explicitProfile,
                                               FlightMomentum? momentum, bool momentumDefaults = false)
    {
        ArgumentNullException.ThrowIfNull(authority);
        var profile = explicitProfile.GetValueOrDefault();
        if (explicitProfile.HasValue && !(profile.HorizontalMetresPerSecond is >= 0.5f and <= 60 &&
              profile.ClimbMetresPerSecond is >= 0.5f and <= 20 &&
              profile.AccelerationMetresPerSecondSquared is >= 0.5f and <= 60 &&
              profile.CeilingMetres is >= 2 and <= 200))
            throw new ArgumentOutOfRangeException("profile", "flight limits must be finite and within their supported ranges");
        var api = momentum.HasValue || momentumDefaults ? "CreatureControl.StartMomentumFlight" : "CreatureControl.StartFlight";
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) asks nothing, before the tick check
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return LateFlight();
        Services.RequireTickThread(api);
        if (ModContext.LateCall(api, mod)) return LateFlight();  // the unloading instance's own call: checked as before, then asks nothing

        var table = FlightTable();
        if (table == null || table->Start == null || table->Drive == null || table->Inspect == null)
            return UnavailableFlight();
        var key = FlightKey(authority);
        var request = new CreatureControlNative.FlightProfile
        {
            Size = (uint)sizeof(CreatureControlNative.FlightProfile),
            Mode = momentumDefaults ? 2u : momentum.HasValue ? 1u : 0u,
            Deceleration = momentum?.DecelerationMetresPerSecondSquared ?? 0,
            TurnRate = momentum?.TurnDegreesPerSecond ?? 0,
            Horizontal = profile.HorizontalMetresPerSecond,
            Climb = profile.ClimbMetresPerSecond,
            Acceleration = profile.AccelerationMetresPerSecondSquared,
            Ceiling = profile.CeilingMetres,
        };
        CreatureControlNative.FlightState state = default;
        state.Size = (uint)sizeof(CreatureControlNative.FlightState);
        Check(table->Start(OwnerOf(mod), &key, explicitProfile.HasValue || momentumDefaults ? &request : null, &state), "CreatureControl.StartFlight");
        return ConvertFlight(in state);
    }

    /// <summary>Submits world-space flight input for the caller's exact active transition.</summary>
    /// <param name="authority">The exact active transition.</param>
    /// <param name="move">World X/Z direction of length at most one and vertical input between -1 and +1.</param>
    /// <param name="look">World facing. Zero preserves the prior facing request.</param>
    /// <remarks>Input expires after the next server step without a refresh. In hover, expired input decelerates toward
    /// a stationary position. Physics may first consume the next command in the following step. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightResult DriveFlight(ControlLeaseSnapshot authority, Vector3 move, Vector3 look)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!FiniteFlightVector(move) || !FiniteFlightVector(look))
            throw new ArgumentException("flight directions must be finite");
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) drives nothing, before the tick check
        if (!ModContext.TryCallerOrRetired("CreatureControl.DriveFlight", out var mod)) return FlightResult.NoAuthority;
        Services.RequireTickThread("CreatureControl.DriveFlight");
        if (ModContext.LateCall("CreatureControl.DriveFlight", mod)) return FlightResult.NoAuthority;

        var table = FlightTable();
        if (table == null || table->Drive == null) return FlightResult.Unavailable;
        var request = new CreatureControlNative.FlightCommand
        {
            Size = (uint)sizeof(CreatureControlNative.FlightCommand), Authority = FlightKey(authority), Move = move, Look = look,
        };
        uint result;
        Check(table->Drive(OwnerOf(mod), &request, &result), "CreatureControl.DriveFlight");
        return (FlightResult)result;
    }

    /// <summary>Reads the flight phase for a transition owned by the caller. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState InspectFlight(ControlLeaseSnapshot authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!ModContext.TryCallerOrRetired("CreatureControl.InspectFlight", out var mod)) return LateFlight();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.InspectFlight");
        if (ModContext.LateCall("CreatureControl.InspectFlight", mod)) return LateFlight();
        var table = FlightTable();
        if (table == null || table->Inspect == null) return UnavailableFlight();
        var key = FlightKey(authority);
        CreatureControlNative.FlightState state = default;
        state.Size = (uint)sizeof(CreatureControlNative.FlightState);
        Check(table->Inspect(OwnerOf(mod), &key, &state), "CreatureControl.InspectFlight");
        return ConvertFlight(in state);
    }

    /// <summary>Starts a controlled approach to the chosen loaded surface under an active scripted flight lease.</summary>
    /// <param name="authority">The exact active PetFollow transition, or a Ridden one in a marked lab session with ridden flight switched on.</param>
    /// <param name="site">The intended standing surface at its centre, in world metres. Approach within 3 m
    /// horizontally and 32 m above the site before requesting landing.</param>
    /// <remarks>Keep the lease while the approach runs. The controller revalidates support and body space before
    /// stopping native flight and verifies supported contact before reporting Grounded. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static FlightState LandFlight(ControlLeaseSnapshot authority, WorldPosition site)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!double.IsFinite(site.X) || !double.IsFinite(site.Y) || !double.IsFinite(site.Z))
            throw new ArgumentException("landing coordinates must be finite", nameof(site));
        if (!ModContext.TryCallerOrRetired("CreatureControl.LandFlight", out var mod)) return LateFlight();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.LandFlight");
        if (ModContext.LateCall("CreatureControl.LandFlight", mod)) return LateFlight();
        var table = CreatureControlNative.T;
        if (table == null || table->Header.Size < sizeof(CreatureControlNative.LandingTable)) return UnavailableFlight();
        var landing = (CreatureControlNative.LandingTable*)table;
        if (landing->Land == null || landing->Flight.Inspect == null) return UnavailableFlight();
        var key = FlightKey(authority);
        var request = new CreatureControlNative.FlightSite { X = site.X, Y = site.Y, Z = site.Z };
        CreatureControlNative.FlightState state = default;
        state.Size = (uint)sizeof(CreatureControlNative.FlightState);
        Check(landing->Land(OwnerOf(mod), &key, &request, &state), "CreatureControl.LandFlight");
        return ConvertFlight(in state);
    }

    // Step 0 of players' flight (1.0): the shape is here, the behaviour is not built yet. Each answers that it is
    // unavailable and changes nothing.

    /// <summary>Takes off in a chosen way. The body is on the ground, or in a jump with <see cref="TakeOffStyle.Running"/>.
    /// Since 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState TakeOff(ControlLeaseSnapshot authority, FlightTakeOff takeOff) => UnavailableFlight();

    /// <summary>Flies at a velocity for one server step. Works in every flight mode. The last order of a step wins, whichever
    /// <c>DriveFlight</c> it came through. Since 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightResult DriveFlightVelocity(ControlLeaseSnapshot authority, FlightVelocity velocity) => FlightResult.Unavailable;

    /// <summary>Everything about the flight that can be read. Costs no query: Kiln refreshes the readings itself. Since
    /// 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightReading ReadFlight(ControlLeaseSnapshot authority) => UnavailableReading();

    /// <summary>Whether a landing right below would be accepted, and why not. Since 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck CheckLanding(ControlLeaseSnapshot authority) => UnavailableLanding();

    /// <summary>Whether a landing at the given place, in the given way, would be accepted, and why not. Since 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck CheckLanding(ControlLeaseSnapshot authority, FlightLanding landing) => UnavailableLanding();

    /// <summary>Starts a landing and says why not when it can't. Since 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck Land(ControlLeaseSnapshot authority, FlightLanding landing) => UnavailableLanding();

    /// <summary>Breaks a landing off; the creature flies on. Does nothing once the engine has taken over the touchdown.
    /// Since 1.0.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static FlightState CancelLanding(ControlLeaseSnapshot authority) => UnavailableFlight();

    private static LandingCheck UnavailableLanding() => new() { Refusal = LandingRefusal.Unavailable };

    private static FlightReading UnavailableReading() => new()
    {
        Phase = FlightPhase.Grounded,
        Result = FlightResult.Unavailable,
        TakeOff = FlightResult.Unavailable,
        Landing = UnavailableLanding(),
    };

    private static FlightState ConvertFlight(in CreatureControlNative.FlightState state)
        => new((FlightPhase)state.Phase, (FlightResult)state.Result, state.CommandStep, state.Velocity,
               state.Clearance >= 0 ? state.Clearance : null);

    private static FlightState UnavailableFlight() => new(FlightPhase.Grounded, FlightResult.Unavailable, 0, default, null);

    // a late call's answer (code of a mod that already unloaded): its snapshot authorizes nothing any more
    private static FlightState LateFlight() => new(FlightPhase.Grounded, FlightResult.NoAuthority, 0, default, null);

    private static bool FiniteFlightVector(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static CreatureControlNative.FlightAuthority FlightKey(ControlLeaseSnapshot authority) => new()
    {
        Body = new()
        {
            WorldEpoch = authority.Body.WorldEpoch,
            BodyGeneration = authority.Body.BodyGeneration,
            Entity = authority.Body.Entity.Value,
        },
        Lease = authority.Lease.Value,
        TransitionSequence = authority.TransitionSequence,
    };

    private static CreatureControlNative.FlightTable* FlightTable()
    {
        var table = CreatureControlNative.T;
        return table == null || table->Header.Size < sizeof(CreatureControlNative.FlightTable)
            ? null : (CreatureControlNative.FlightTable*)table;
    }
}

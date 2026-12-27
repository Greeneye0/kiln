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
    /// <see cref="LostAuthority"/> here. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    Falling = 6,
    /// <summary>The server is not moving this body now, for example because no player is near enough for its world area to
    /// be active. The flight stays in force within Kiln's readiness wait (30 s before ending with
    /// <see cref="LostAuthority"/>) and resumes automatically when the server moves the body again, while
    /// <see cref="FlightReading.Velocity"/> reads zero. Only <see cref="CreatureControl.ReadFlight"/>, a ride and
    /// <see cref="FlightPhaseChangedEvent"/> report it; <see cref="CreatureControl.InspectFlight"/> keeps reporting the
    /// underlying phase. A mod made for mod API 0.2.79 or earlier reads that underlying phase everywhere but in the event,
    /// with <see cref="FlightResult.NotReady"/>. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    Suspended = 7,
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
    /// <summary>The body lacks compatible native flight data. A take-off without a <see cref="FlightTakeOff.Profile"/>
    /// (or a start without one) also answers it when no limits can be taken from the creature: its run speed reads below
    /// 0.5 m/s, its own being that low or something other than <c>SpeedFactor</c> of Kiln's creature API holding it.
    /// Pass a profile then.</summary>
    UnsupportedBody = 3,
    /// <summary>The actor is not ready or its native state does not allow the operation.</summary>
    NotReady = 4,
    /// <summary>The transition has no active flight.</summary>
    NotStarted = 5,
    /// <summary>A suitable site or supported contact could not be confirmed within the landing window.</summary>
    LandingAborted = 6,
}

/// <summary>Limits held for one flight lease transition.</summary>
/// <param name="HorizontalMetresPerSecond">Maximum horizontal speed in m/s: any finite value above zero.</param>
/// <param name="ClimbMetresPerSecond">Maximum vertical speed in m/s: any finite value above zero.</param>
/// <param name="AccelerationMetresPerSecondSquared">Maximum acceleration in m/s²: any finite value above zero.</param>
/// <param name="CeilingMetres">Maximum commanded rise above the loaded surface in m: any value above zero,
/// <see cref="float.PositiveInfinity"/> for none.</param>
public readonly record struct FlightProfile(
    float HorizontalMetresPerSecond,
    float ClimbMetresPerSecond,
    float AccelerationMetresPerSecondSquared,
    float CeilingMetres);

/// <summary>Coasting and turning limits for momentum flight.</summary>
/// <param name="DecelerationMetresPerSecondSquared">Braking and coasting deceleration in m/s²: any finite value above zero.</param>
/// <param name="TurnDegreesPerSecond">Maximum change of horizontal velocity direction in degrees/s: any finite value above
/// zero.</param>
public readonly record struct FlightMomentum(float DecelerationMetresPerSecondSquared, float TurnDegreesPerSecond);

/// <summary>The flight controller's last server-step reading.</summary>
/// <param name="Phase">The body's current phase.</param>
/// <param name="Result">The outcome of the operation.</param>
/// <param name="CommandStep">The most recent accepted input's server step, or zero before input.</param>
/// <param name="CommandedVelocity">World velocity Kiln gave the engine in m/s, cut at the side of the world.</param>
/// <param name="ClearanceMetres">The last loaded surface reading below the body, or null when unavailable.</param>
public readonly record struct FlightState(
    FlightPhase Phase, FlightResult Result, ulong CommandStep, Vector3 CommandedVelocity, float? ClearanceMetres);

public static unsafe partial class CreatureControl
{
    /// <summary>Requests native takeoff from the ground or takes over an already-airborne compatible body.</summary>
    /// <remarks>The caller must own this exact active <see cref="ControlRole.PetFollow"/> transition. A <see cref="ControlRole.Ridden"/>
    /// transition qualifies where <c>creature_control.flight.ridden</c> is available (players can fly on a creature). The profile holds until the body
    /// is on the ground again; the next start may bring another (since 0.2.0-dev.33.28, before for the whole transition). The native
    /// transition finishes before steering begins. This operation controls the creature alone. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState StartFlight(ControlLeaseSnapshot authority, FlightProfile profile)
        => StartFlightCore(authority, profile, null);

    /// <summary>Starts scripted hover with the creature's own run speed (its template's, whatever a top speed or speed factor
    /// made of the body's) and the declared acceleration multiplier.</summary>
    /// <remarks>Limits are sampled at each start from the ground. The multiplier scales the template acceleration. The horizontal speed and acceleration are capped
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
    /// <remarks>The controller starts from the creature's measured velocity. The chosen mode remains in effect
    /// until the body is on the ground again; the next start may choose another (since 0.2.0-dev.33.28, before only a new lease
    /// transition). While a flight runs, a start in another mode answers <see cref="FlightResult.NotReady"/>. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
    /// asks nothing and answers <see cref="FlightResult.NoAuthority"/> (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState StartMomentumFlight(ControlLeaseSnapshot authority, FlightProfile profile, FlightMomentum momentum)
    {
        ArgumentNullException.ThrowIfNull(authority);
        RequireMomentum(momentum, nameof(momentum));
        return StartFlightCore(authority, profile, momentum);
    }

    /// <summary>Starts scripted momentum flight with the creature's own run speed (as <see cref="StartFlight(ControlLeaseSnapshot)"/>) and the declared momentum profile.</summary>
    /// <remarks>Each start from the ground samples acceleration, deceleration and turn rate together.
    /// Subsequent pack edits apply to the next one. A late call (code of the mod after it unloaded: from a thread, a timer or an await)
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
        if (explicitProfile.HasValue) RequireProfile(profile, "profile");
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
    /// <param name="authority">The exact active PetFollow transition, or a Ridden one where <c>creature_control.flight.ridden</c> is available.</param>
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

    // ---- players' flight (0.2.0-dev.33.28, experimental) ----

    /// <summary>Takes off into hover flight with the creature's own limits, or breaks off a landing and flies on: an empty
    /// <see cref="FlightTakeOff"/>. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="FlightResult.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.FlightProfiles)]
    public static FlightState TakeOff(ControlLeaseSnapshot authority) => TakeOff(authority, default);

    /// <summary>Takes off in a chosen way. The body is on the ground, in deep water, or in a jump with
    /// <see cref="TakeOffStyle.Running"/>. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>Without a <see cref="FlightTakeOff.Profile"/> it also needs <c>creature_control.flight.profiles</c>. In the air
    /// it changes nothing: mode and limits hold until the body is on the ground again, and another mode answers
    /// <see cref="FlightResult.NotReady"/>. During a landing a take-off breaks it off, whatever mode it names, and the flight
    /// goes on in its own mode. A lease of yours that is still Pending, because nobody is near the creature for example, answers
    /// <see cref="FlightResult.NotReady"/> too: ask again with its Active snapshot. A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="FlightResult.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightState TakeOff(ControlLeaseSnapshot authority, FlightTakeOff takeOff)
    {
        ArgumentNullException.ThrowIfNull(authority);
        var request = TakeOffRequest(takeOff);
        if (!ModContext.TryCallerOrRetired("CreatureControl.TakeOff", out var mod)) return LateFlight();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.TakeOff");
        if (ModContext.LateCall("CreatureControl.TakeOff", mod)) return LateFlight();
        if (takeOff.Body is { } body) WarnBody(body, mod);
        var table = PlayerFlight(Entry.TakeOff);
        if (table == null || table->TakeOff == null) return UnavailableFlight();
        var key = FlightKey(authority);
        var state = EmptyState();
        Check(table->TakeOff(OwnerOf(mod), &key, &request, &state), "CreatureControl.TakeOff");
        return ConvertFlight(in state);
    }

    /// <summary>Flies at a velocity for one server step. Works in every flight mode. The last order of a step wins, whichever
    /// <c>DriveFlight</c> it came through. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>Kiln passes the velocity on as it is: no smoothing, no gravity and no limit of speed, sink or height. The
    /// creature has all of it at once, in the step after the order. When the server is not moving this body now (for example,
    /// no player is near enough for its world area to be active), this call still accepts each step's order and returns
    /// <see cref="FlightResult.Accepted"/> so existing callers keep driving without dropping their flight and resume at their
    /// commanded velocity on the first ready step; inspect
    /// <see cref="CreatureControl.ReadFlight"/> (which reports <see cref="FlightPhase.Suspended"/>,
    /// <see cref="FlightResult.NotReady"/> and zero velocity) or <see cref="FlightPhaseChangedEvent"/> to detect suspension.
    /// Only at the side of the world Kiln stops a flying body in
    /// every mode, 1 m before the edge, because the game deletes a creature that leaves it: the body slides along there as along a wall. The game's own
    /// countdown for a player outside the world starts only past the edge itself, so a rider never sees it there. A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="FlightResult.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightResult DriveFlightVelocity(ControlLeaseSnapshot authority, FlightVelocity velocity)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!FiniteFlightVector(velocity.MetresPerSecond) || !FiniteFlightVector(velocity.Look))
            throw new ArgumentException("the flight velocity and look must be finite", nameof(velocity));
        if (velocity.Attitude is { } given && !UnitRotation(given))
            throw new ArgumentException("the flight attitude must be a finite quaternion of length 1", nameof(velocity));
        if (velocity.Pivot is { } point && !FiniteFlightVector(point))
            throw new ArgumentException("the pivot of a flight attitude must be finite", nameof(velocity));
        if (velocity.Place is { } goal)
        {
            if (!double.IsFinite(goal.X) || !double.IsFinite(goal.Y) || !double.IsFinite(goal.Z))
                throw new ArgumentException("the place of a flight order must be finite", nameof(velocity));
            if (velocity.MetresPerSecond != Vector3.Zero)
                throw new ArgumentException("a flight order with a place has no velocity of its own: MetresPerSecond must be zero", nameof(velocity));
            if (velocity.MaxMetresPerSecond is { } speed && !(speed > 0))
                throw new ArgumentException("the greatest speed of a flight order must be above zero", nameof(velocity));
        }
        if (!ModContext.TryCallerOrRetired("CreatureControl.DriveFlightVelocity", out var mod)) return FlightResult.NoAuthority;
        Services.RequireTickThread("CreatureControl.DriveFlightVelocity");
        if (ModContext.LateCall("CreatureControl.DriveFlightVelocity", mod)) return FlightResult.NoAuthority;
        if (velocity.Pivot is { } far && !NearFeet(far))
            WarnFarPivot(far, mod);
        var table = PlayerFlight(Entry.DriveVelocity);
        if (table == null || table->DriveVelocity == null) return FlightResult.Unavailable;
        var request = new CreatureControlNative.FlightVelocityCommand
        {
            Size = (uint)sizeof(CreatureControlNative.FlightVelocityCommand), Authority = FlightKey(authority),
            Velocity = velocity.MetresPerSecond, Look = velocity.Look,
        };
        if (velocity.Attitude is { } attitude)
        {
            request.Flags = CreatureControlNative.VelocityHasAttitude;
            (request.Attitude[0], request.Attitude[1], request.Attitude[2], request.Attitude[3]) =
                (attitude.X, attitude.Y, attitude.Z, attitude.W);
            if (velocity.Pivot is { } pivot)
            {
                request.Flags |= CreatureControlNative.VelocityHasPivot;
                request.Pivot = pivot;
            }
        }
        if (velocity.Place is { } place)
        {
            request.Flags |= CreatureControlNative.VelocityHasPlace;
            request.Place = new() { X = place.X, Y = place.Y, Z = place.Z };
            request.MaxSpeed = velocity.MaxMetresPerSecond ?? 0;
        }
        if (velocity.StayOnGround) request.Flags |= CreatureControlNative.VelocityOnGround;
        var result = (uint)FlightResult.NotReady;  // an unwritten result is not a yes
        var rc = table->DriveVelocity(OwnerOf(mod), &request, &result);
        // Everything else of the order was checked above: a service from before mod API 0.2.80 refuses the flag alone.
        if (rc == CreatureControlNative.InvalidArgument && velocity.StayOnGround) return FlightResult.Unavailable;
        Check(rc, "CreatureControl.DriveFlightVelocity");
        return (FlightResult)result;
    }

    /// <summary>Everything about the flight that can be read. Costs no query: Kiln refreshes the readings itself. Since
    /// 0.2.0-dev.33.28.</summary>
    /// <remarks>A lease of yours that is still Pending reads nothing yet: <see cref="FlightReading.Step"/> is zero, and
    /// <see cref="FlightReading.Result"/> and <see cref="FlightReading.TakeOff"/> are <see cref="FlightResult.NotReady"/>.
    /// A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="FlightResult.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Flight)]
    public static FlightReading ReadFlight(ControlLeaseSnapshot authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!ModContext.TryCallerOrRetired("CreatureControl.ReadFlight", out var mod)) return NoAuthorityReading();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.ReadFlight");
        if (ModContext.LateCall("CreatureControl.ReadFlight", mod)) return NoAuthorityReading();
        var table = PlayerFlight(Entry.ReadFlight);
        if (table == null || table->ReadFlight == null) return UnavailableReading();
        var key = FlightKey(authority);
        var reply = EmptyReading();
        Check(table->ReadFlight(OwnerOf(mod), &key, &reply), "CreatureControl.ReadFlight");
        return AsKnownTo(mod, ConvertReading(in reply), authority);
    }

    // The same reading for Kiln's own code that follows a flight in every step (the ride seats, the gait driver): under the
    // lease's own owner, without garbage, and never a throw. Default (step 0) where nothing can be read: a ride on the ground
    // needs no flight service. lookOnly: Kiln follows a mod's flight for itself, so no landing answer is prepared for it. Tick thread.
    internal static FlightReading FlightOf(ulong owner, ControlLeaseSnapshot authority, bool lookOnly = false)
    {
        var table = PlayerFlight(Entry.ReadFlight);
        if (table == null || table->ReadFlight == null || owner == 0) return UnavailableReading();
        var key = FlightKey(authority);
        var reply = EmptyReading();
        if (lookOnly) reply.Flags = CreatureControlNative.ReadingLookOnly;
        return table->ReadFlight(owner, &key, &reply) == CreatureControlNative.Ok ? ConvertReading(in reply) : default;
    }

    // FlightPhase.Suspended came after mod API 0.2.79. A mod made for an earlier one can't know it, and one that takes an
    // unknown phase for a lost flight would give its flight up. It reads the phase under it, as it did before, with the
    // result NotReady. FlightPhaseChangedEvent is one for all mods and says Suspended.
    private static readonly Version SuspendedSince = new(0, 2, 80);

    internal static FlightReading AsKnownTo(ModContext? mod, FlightReading reading, ControlLeaseSnapshot authority) =>
        reading.Phase == FlightPhase.Suspended && MadeBeforeSuspended(mod)
            ? reading with { Phase = PhaseUnder(mod, authority) } : reading;

    internal static FlightPhase AsKnownTo(ModContext? mod, FlightPhase phase, ControlLeaseSnapshot? authority) =>
        phase == FlightPhase.Suspended && MadeBeforeSuspended(mod) ? PhaseUnder(mod, authority) : phase;

    // Not known (Kiln's own code, a test) is no: a Version's < would take null for the oldest one.
    private static bool MadeBeforeSuspended(ModContext? mod) => mod?.BuiltForApi is { } made && made < SuspendedSince;

    // Landing or Airborne. A body the engine flies by itself has no flight to ask for: Airborne.
    private static FlightPhase PhaseUnder(ModContext? mod, ControlLeaseSnapshot? authority)
    {
        var table = FlightTable();
        if (authority is null || table == null || table->Inspect == null) return FlightPhase.Airborne;
        var key = FlightKey(authority);
        CreatureControlNative.FlightState state = default;
        state.Size = (uint)sizeof(CreatureControlNative.FlightState);
        return table->Inspect(OwnerOf(mod), &key, &state) == CreatureControlNative.Ok && state.Phase == (uint)FlightPhase.Landing
            ? FlightPhase.Landing : FlightPhase.Airborne;
    }

    // A flight of Kiln's is under way: taken off and not down again. The engine flying a body by itself (a stock flyer) is
    // none: the reading says NotStarted there.
    internal static bool InFlight(in FlightReading reading) =>
        reading.Step != 0 && reading.Result != FlightResult.NotStarted &&
        reading.Phase is FlightPhase.TakingOff or FlightPhase.Airborne or FlightPhase.Landing or FlightPhase.Falling or FlightPhase.Suspended;

    /// <summary>Whether a landing right below would be accepted, and why not. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>For a flight started with <c>StartFlight</c> the first answer is <see cref="LandingRefusal.Pending"/>: Kiln
    /// looks from the first check, landing or <see cref="ReadFlight"/> on. A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="LandingRefusal.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck CheckLanding(ControlLeaseSnapshot authority) =>
        Landing("CreatureControl.CheckLanding", authority, null, start: false);

    /// <summary>Whether a landing at the given place, in the given way, would be accepted, and why not. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="LandingRefusal.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck CheckLanding(ControlLeaseSnapshot authority, FlightLanding landing) =>
        Landing("CreatureControl.CheckLanding", authority, landing, start: false);

    /// <summary>Starts a landing on the ground right below and says why not when it can't: an empty
    /// <see cref="FlightLanding"/>. Since 0.2.0-dev.33.28.</summary>
    /// <remarks><see cref="LandingCheck.Ok"/> means the landing has begun. A late call (code of the mod after it unloaded:
    /// from a thread, a timer or an await) asks nothing and answers <see cref="LandingRefusal.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck Land(ControlLeaseSnapshot authority) => Land(authority, default);

    /// <summary>Starts a landing at the given place, in the given way, and says why not when it can't. Since 0.2.0-dev.33.28.</summary>
    /// <remarks><see cref="LandingCheck.Ok"/> means the landing has begun. A late call (code of the mod after it unloaded:
    /// from a thread, a timer or an await) asks nothing and answers <see cref="LandingRefusal.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static LandingCheck Land(ControlLeaseSnapshot authority, FlightLanding landing) =>
        Landing("CreatureControl.Land", authority, landing, start: true);

    /// <summary>Breaks a landing off; the creature flies on. Once the engine has taken over the touchdown it does nothing and
    /// answers <see cref="FlightResult.NotReady"/>. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>A late call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and answers
    /// <see cref="FlightResult.NoAuthority"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [TickThreadOnly]
    [RequiresCapability(Caps.Landing)]
    public static FlightState CancelLanding(ControlLeaseSnapshot authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!ModContext.TryCallerOrRetired("CreatureControl.CancelLanding", out var mod)) return LateFlight();  // a late call, before the tick check
        Services.RequireTickThread("CreatureControl.CancelLanding");
        if (ModContext.LateCall("CreatureControl.CancelLanding", mod)) return LateFlight();
        var table = PlayerFlight(Entry.CancelLanding);
        if (table == null || table->CancelLanding == null) return UnavailableFlight();
        var key = FlightKey(authority);
        var state = EmptyState();
        Check(table->CancelLanding(OwnerOf(mod), &key, &state), "CreatureControl.CancelLanding");
        var flight = ConvertFlight(in state);
        // The service says Accepted, still landing, once the engine has the touchdown: nothing was broken off.
        return flight is { Phase: FlightPhase.Landing, Result: FlightResult.Accepted }
            ? flight with { Result = FlightResult.NotReady } : flight;
    }

    private static LandingCheck Landing(string api, ControlLeaseSnapshot authority, FlightLanding? landing, bool start)
    {
        ArgumentNullException.ThrowIfNull(authority);
        var request = landing is { } wanted ? LandingRequest(wanted) : default;
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return NoAuthorityLanding();  // a late call, before the tick check
        Services.RequireTickThread(api);
        if (ModContext.LateCall(api, mod)) return NoAuthorityLanding();
        var table = PlayerFlight(start ? Entry.Land : Entry.CheckLanding);
        if (table == null || (start ? table->Land : table->CheckLanding) == null) return UnavailableLanding();
        var key = FlightKey(authority);
        var reply = new CreatureControlNative.LandingCheckReply { Size = (uint)sizeof(CreatureControlNative.LandingCheckReply) };
        var argument = landing.HasValue ? &request : null;
        var rc = start ? table->Land(OwnerOf(mod), &key, argument, &reply)
                       : table->CheckLanding(OwnerOf(mod), &key, argument, &reply);
        Check(rc, api);
        return ConvertLanding(in reply);
    }

    // ---- the phase event ----

    // Each service tick (tick thread, no lock held: the event runs mod code): the flight of a lease this face acquired, for
    // FlightPhaseChangedEvent. There is no native event. Nothing is read while nobody listens, and it only looks: the
    // listener is any mod, the flight another's. The first reading is only where the watching starts: a creature that was in
    // the air already did not just take off. A lease that stops being Active while its body flew has lost authority over the
    // flight.
    private static void WatchFlight(Lease lease, ControlLeaseSnapshot now, ulong step)
    {
        if (!lease.Mine || lease.Owner == 0) return;
        if (!Events.HasSubscribers<FlightPhaseChangedEvent>())
        {
            lease.Flight = null;
            lease.FlightWasLanding = false;
            return;
        }
        var table = PlayerFlight(Entry.ReadFlight);
        if (table == null || table->ReadFlight == null) return;
        var phase = FlightPhase.LostAuthority;
        var broken = LandingRefusal.None;
        if (now.CanDrive)
        {
            var key = FlightKey(now);
            var reply = EmptyReading();
            reply.Flags = CreatureControlNative.ReadingLookOnly;
            if (table->ReadFlight(lease.Owner, &key, &reply) != CreatureControlNative.Ok || reply.Step == 0) return;
            phase = (FlightPhase)reply.Phase;
            step = reply.Step;
            // why a landing broke off by itself; 0 after CancelLanding and in every other case
            if (reply.LandingBroken != 0) broken = (LandingRefusal)reply.LandingBroken;
        }
        else if (lease.Flight is null or FlightPhase.Grounded or FlightPhase.LostAuthority) return;
        // a take-off starts on the ground: the lease and its take-off can come in one step
        var before = lease.Flight ?? (phase == FlightPhase.TakingOff ? FlightPhase.Grounded : phase);
        lease.Flight = phase;
        if (phase == before) return;
        var wasLanding = before == FlightPhase.Landing || (before == FlightPhase.Suspended && lease.FlightWasLanding);
        lease.FlightWasLanding = phase == FlightPhase.Suspended && (before == FlightPhase.Landing || lease.FlightWasLanding);
        var refusal = wasLanding && phase == FlightPhase.Airborne ? broken : LandingRefusal.None;
        Events.Post(new FlightPhaseChangedEvent(new ControlLeaseId(lease.Handle), now.Body.Entity, before, phase, refusal, step));
    }

    // ---- the requests ----

    private static void RequireProfile(in FlightProfile p, string name)
    {
        if (!(Positive(p.HorizontalMetresPerSecond) && Positive(p.ClimbMetresPerSecond) &&
              Positive(p.AccelerationMetresPerSecondSquared) && p.CeilingMetres > 0))
            throw new ArgumentOutOfRangeException(name, "flight limits must be finite values above zero (the ceiling may be positive infinity)");
    }

    private static void RequireMomentum(in FlightMomentum m, string name)
    {
        if (!(Positive(m.DecelerationMetresPerSecondSquared) && Positive(m.TurnDegreesPerSecond)))
            throw new ArgumentOutOfRangeException(name, "momentum limits must be finite values above zero");
    }

    private static bool Positive(float v) => v > 0 && float.IsFinite(v);

    // As the service takes it: a NaN, infinite, or non-positive radius fails.
    private static void RequireBody(in FlightBody b, string name)
    {
        if (!(FiniteFlightVector(b.From) && FiniteFlightVector(b.To) && float.IsFinite(b.Radius) && b.Radius > 0))
            throw new ArgumentOutOfRangeException(name,
                "a flight body's ends must be finite and its radius finite and above zero");
    }

    // Methods of their own: a lambda in the drive calls would cost an allocation in every one of them, warning or not.
    private static void WarnFarPivot(Vector3 at, ModContext? mod) =>
        SoftLimits.WarnOnce("CreatureControl.DriveFlightVelocity.Pivot",
            () => $"CreatureControl.DriveFlightVelocity: pivot ({at.X:G}, {at.Y:G}, {at.Z:G}) m is outside the tested ±16 m range; a far pivot can sweep the body rapidly across the world or into geometry",
            mod);

    private static void WarnFarPivot(float metres, ModContext? mod) =>
        SoftLimits.WarnOnce("CreatureControl.DriveGround.Pivot",
            () => $"CreatureControl.DriveGround: pivot {metres:G} m is outside the tested -16..16 m range; a far pivot can sweep the body rapidly across the world or into geometry",
            mod);

    private static void WarnBody(FlightBody b, ModContext? mod)
    {
        if (!NearFeet(b.From) || !NearFeet(b.To))
            SoftLimits.WarnOnce("CreatureControl.TakeOff.BodyEnds",
                () => $"CreatureControl.TakeOff: FlightBody ends ({b.From}, {b.To}) exceed the tested ±16 m range; a large capsule can slow sweeps or catch distant obstacles",
                mod);
        if (b.Radius is < 0.05f or > 8f)
            SoftLimits.WarnOnce("CreatureControl.TakeOff.BodyRadius",
                () => $"CreatureControl.TakeOff: FlightBody radius {b.Radius:G} m is outside the tested 0.05..8 m range; thin capsules may tunnel through thin geometry and huge ones slow sweeps",
                mod);
    }

    private static bool NearFeet(Vector3 v) => MathF.Abs(v.X) <= 16 && MathF.Abs(v.Y) <= 16 && MathF.Abs(v.Z) <= 16;

    private static CreatureControlNative.FlightTakeOffCommand TakeOffRequest(in FlightTakeOff takeOff)
    {
        var mode = takeOff.Mode switch
        {
            FlightMode.Hover => 0u,  // KILN_FLIGHT_HOVER
            FlightMode.Momentum => 1u,  // KILN_FLIGHT_MOMENTUM
            _ => throw new ArgumentException($"unknown flight mode {takeOff.Mode}", nameof(takeOff)),
        };
        var style = takeOff.Style switch
        {
            TakeOffStyle.Lift => 0u,
            TakeOffStyle.Running => 1u,
            _ => throw new ArgumentException($"unknown take-off style {takeOff.Style}", nameof(takeOff)),
        };
        if (takeOff.Momentum.HasValue && !takeOff.Profile.HasValue)
            throw new ArgumentException("momentum limits need a flight profile", nameof(takeOff));
        var request = new CreatureControlNative.FlightTakeOffCommand
        {
            Size = (uint)sizeof(CreatureControlNative.FlightTakeOffCommand), Style = style,
            Profile = new() { Size = (uint)sizeof(CreatureControlNative.FlightProfile), Mode = mode },
        };
        if (takeOff.Body is { } body)
        {
            RequireBody(body, nameof(takeOff));
            request.Flags = CreatureControlNative.TakeOffHasBody;
            request.Body = new() { From = body.From, To = body.To, Radius = body.Radius };
        }
        if (takeOff.Profile is not { } p) return request;
        RequireProfile(p, nameof(takeOff));
        request.Flags |= CreatureControlNative.TakeOffHasProfile;
        request.Profile.Horizontal = p.HorizontalMetresPerSecond;
        request.Profile.Climb = p.ClimbMetresPerSecond;
        request.Profile.Acceleration = p.AccelerationMetresPerSecondSquared;
        request.Profile.Ceiling = p.CeilingMetres;
        if (takeOff.Momentum is not { } m) return request;
        RequireMomentum(m, nameof(takeOff));
        if (takeOff.Mode != FlightMode.Momentum) return request;  // coasting limits are momentum's
        request.Profile.Deceleration = m.DecelerationMetresPerSecondSquared;
        request.Profile.TurnRate = m.TurnDegreesPerSecond;
        return request;
    }

    private static CreatureControlNative.FlightLandingCommand LandingRequest(in FlightLanding landing)
    {
        var style = landing.Style switch
        {
            LandingStyle.Settle => 0u,  // KILN_LAND_SETTLE
            LandingStyle.Running => 1u,  // KILN_LAND_RUNNING
            LandingStyle.Drop => 2u,  // KILN_LAND_DROP
            _ => throw new ArgumentException($"unknown landing style {landing.Style}", nameof(landing)),
        };
        var request = new CreatureControlNative.FlightLandingCommand
        {
            Size = (uint)sizeof(CreatureControlNative.FlightLandingCommand), Style = style,
        };
        if (landing.Site is { } site)
        {
            if (!double.IsFinite(site.X) || !double.IsFinite(site.Y) || !double.IsFinite(site.Z))
                throw new ArgumentException("landing coordinates must be finite", nameof(landing));
            request.Flags = 1;
            request.Site = new() { X = site.X, Y = site.Y, Z = site.Z };
        }
        return request;
    }

    // ---- the answers ----

    private static CreatureControlNative.FlightState EmptyState() => new()
    {
        Size = (uint)sizeof(CreatureControlNative.FlightState), Result = (uint)FlightResult.NotReady, Clearance = -1,
    };

    // ACCEPTED is 0: the reply says NOT_READY before the call, so nothing unwritten reads as a yes.
    private static CreatureControlNative.FlightReadingReply EmptyReading() => new()
    {
        Size = (uint)sizeof(CreatureControlNative.FlightReadingReply),
        Result = (uint)FlightResult.NotReady, TakeOff = (uint)FlightResult.NotReady, Height = -1,
    };

    private static LandingCheck ConvertLanding(in CreatureControlNative.LandingCheckReply reply)
    {
        var refusal = (LandingRefusal)reply.Refusal;
        return new LandingCheck
        {
            Refusal = refusal,
            Site = (reply.Flags & CreatureControlNative.CheckHasSite) != 0
                ? new WorldPosition(reply.Site.X, reply.Site.Y, reply.Site.Z) : null,
            // only an answer that got to the water says it looked
            WaterChecked = refusal is LandingRefusal.None or LandingRefusal.Water &&
                           (reply.Flags & CreatureControlNative.CheckWaterNotChecked) == 0,
            Step = reply.Step,
        };
    }

    private static FlightReading ConvertReading(in CreatureControlNative.FlightReadingReply r)
    {
        var read = r.Step != 0;
        var result = Answer((FlightResult)r.Result, read);
        // A refusal the service gave before it read anything is a refusal of the whole reading, always the same one.
        if (!read && result == FlightResult.NoAuthority) return NoAuthorityReading();
        if (!read && result == FlightResult.Unavailable) return UnavailableReading();
        var mode = (r.Flags & CreatureControlNative.ReadingHasProfile) != 0
            ? r.Mode switch { 0 => FlightMode.Hover, 1 => FlightMode.Momentum, _ => (FlightMode?)null }  // by name
            : null;
        var ground = r.Ground is 1 or 2 ? (FlightGround)r.Ground : FlightGround.Unknown;
        var attitude = new Quaternion(r.Attitude[0], r.Attitude[1], r.Attitude[2], r.Attitude[3]);
        var ahead = (r.Flags & CreatureControlNative.ReadingHasAhead) != 0;
        var turned = new Quaternion(r.AheadAttitude[0], r.AheadAttitude[1], r.AheadAttitude[2], r.AheadAttitude[3]);
        var placed = (r.Flags & CreatureControlNative.ReadingHasPlace) != 0;
        return new FlightReading
        {
            Attitude = read && UnitRotation(attitude) ? attitude : null,  // four zeros: the service couldn't read it
            Phase = (FlightPhase)r.Phase,
            Result = result,
            TakeOff = Answer((FlightResult)r.TakeOff, read),
            Step = r.Step,
            CommandStep = r.CommandStep,
            Velocity = r.Velocity,
            CommandedVelocity = r.Commanded,
            VelocityDriven = (r.Flags & CreatureControlNative.ReadingVelocityDriven) != 0,
            Ground = ground,
            Height = ground == FlightGround.Ground && r.Height >= 0 ? r.Height : null,
            Mode = mode,
            Profile = mode is null ? null : new FlightProfile(r.Profile.Horizontal, r.Profile.Climb, r.Profile.Acceleration, r.Profile.Ceiling),
            Momentum = mode == FlightMode.Momentum ? new FlightMomentum(r.Profile.Deceleration, r.Profile.TurnRate) : null,
            Landing = ConvertLanding(in r.Landing),
            Body = (r.Flags & CreatureControlNative.ReadingHasBody) != 0 ? new FlightBody(r.Body.From, r.Body.To, r.Body.Radius) : null,
            Contact = (r.Flags & CreatureControlNative.ReadingHasContact) != 0 ? ConvertContact(in r.Contact) : null,
            Pivot = (r.Flags & CreatureControlNative.ReadingHasPivot) != 0 ? r.Pivot : null,
            PositionAhead = ahead ? new WorldPosition(r.Ahead.X, r.Ahead.Y, r.Ahead.Z) : null,
            AttitudeAhead = ahead && UnitRotation(turned) ? turned : null,
            SecondsAhead = ahead ? r.AheadSeconds : 0,
            Place = placed ? new WorldPosition(r.Place.X, r.Place.Y, r.Place.Z) : null,
            MaxMetresPerSecond = placed && r.MaxSpeed > 0 ? r.MaxSpeed : null,
            Walk = r.Walk <= (uint)FlightWalk.Unknown ? (FlightWalk)r.Walk : FlightWalk.Unknown,
        };
    }

    private static FlightContact ConvertContact(in CreatureControlNative.FlightContact c) => new()
    {
        Step = c.Step,
        Kind = c.Kind <= (uint)FlightContactKind.Player ? (FlightContactKind)c.Kind : FlightContactKind.Unknown,
        Entity = c.Entity != 0 ? new EntityId(c.Entity) : null,
        Position = (c.Flags & CreatureControlNative.ContactHasPosition) != 0 ? new WorldPosition(c.Position.X, c.Position.Y, c.Position.Z) : null,
        Normal = c.Normal,
        VelocityBefore = c.Before,
        VelocityAfter = c.After,
    };

    // A reading that read nothing (step 0) never says yes. NotReady there: the lease still waits.
    private static FlightResult? Answer(FlightResult native, bool read) =>
        read || native != FlightResult.Accepted ? native : null;

    private static LandingCheck UnavailableLanding() => new() { Refusal = LandingRefusal.Unavailable };

    private static LandingCheck NoAuthorityLanding() => new() { Refusal = LandingRefusal.NoAuthority };

    internal static FlightReading UnavailableReading() => new()
    {
        Phase = FlightPhase.Grounded,
        Result = FlightResult.Unavailable,
        TakeOff = FlightResult.Unavailable,
        Landing = UnavailableLanding(),
    };

    // the lease still waits (a ride that is boarding): as the service says it for a Pending lease
    internal static FlightReading WaitingReading() => new() { Result = FlightResult.NotReady, TakeOff = FlightResult.NotReady };

    // no such lease, not the caller's, or a late call (code of a mod that already unloaded)
    internal static FlightReading NoAuthorityReading() => new()
    {
        Phase = FlightPhase.LostAuthority,
        Result = FlightResult.NoAuthority,
        TakeOff = FlightResult.NoAuthority,
        Landing = NoAuthorityLanding(),
    };

    private static FlightState ConvertFlight(in CreatureControlNative.FlightState state)
        => new((FlightPhase)state.Phase, (FlightResult)state.Result, state.CommandStep, state.Velocity,
               state.Clearance >= 0 ? state.Clearance : null);

    private static FlightState UnavailableFlight() => new(FlightPhase.Grounded, FlightResult.Unavailable, 0, default, null);

    // a late call's answer (code of a mod that already unloaded): its snapshot authorizes nothing any more
    private static FlightState LateFlight() => new(FlightPhase.Grounded, FlightResult.NoAuthority, 0, default, null);

    private static bool FiniteFlightVector(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    // length 1, with room for rounding; a NaN or infinite part fails the comparison
    private static bool UnitRotation(Quaternion q) => MathF.Abs(q.LengthSquared() - 1f) <= 0.001f;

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

    // The end of each entry of the 200-byte table: header.size is checked for the entry that is called.
    private enum Entry : uint { TakeOff = 160, DriveVelocity = 168, ReadFlight = 176, CheckLanding = 184, Land = 192, CancelLanding = 200 }

    private static CreatureControlNative.PlayerFlightTable* PlayerFlight(Entry entry)
    {
        var table = CreatureControlNative.T;
        return table == null || table->Header.Size < (uint)entry ? null : (CreatureControlNative.PlayerFlightTable*)table;
    }

    private static CreatureControlNative.FlightTable* FlightTable()
    {
        var table = CreatureControlNative.T;
        return table == null || table->Header.Size < sizeof(CreatureControlNative.FlightTable)
            ? null : (CreatureControlNative.FlightTable*)table;
    }
}

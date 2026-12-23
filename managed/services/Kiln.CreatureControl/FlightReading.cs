// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

/// <summary>How a flight behaves without an order. <see cref="Hover"/> is 0, so that an empty <see cref="FlightTakeOff"/> is
/// a hover flight. Since 0.2.0-dev.33.28.</summary>
/// <remarks><c>RideFlightMode</c> has other numbers: a code that needs both translates by name, never by a cast.</remarks>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum FlightMode
{
    /// <summary>Brakes to a hover.</summary>
    Hover = 0,
    /// <summary>Coasts.</summary>
    Momentum = 1,
}

/// <summary>How a creature goes over into flight. The counterpart of <see cref="LandingStyle"/>. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum TakeOffStyle
{
    /// <summary>The engine's take-off: it waits for the running action, plays the creature's take-off clip if it has one,
    /// and flies when that is over, as <see cref="CreatureControl.StartFlight(ControlLeaseSnapshot)"/> does.</summary>
    Lift = 0,
    /// <summary>The creature goes over into flight in the middle of its stride or of a jump, with the speed it has: no clip
    /// of the engine, no waiting. The mod's velocity orders count from this step on.</summary>
    Running = 1,
}

/// <summary>How to take off. An empty value is a lift from a stand into hover flight with the creature's own limits.
/// Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightTakeOff
{
    /// <summary>What the flight does without an order.</summary>
    public FlightMode Mode { get; init; }

    /// <summary>Limits for Kiln's own hover and momentum, or null for the creature's own. A <see cref="FlightVelocity"/> is
    /// not limited by them.</summary>
    public FlightProfile? Profile { get; init; }

    /// <summary>Coasting and turning for <see cref="FlightMode.Momentum"/>, or null for the declared defaults. Needs
    /// <see cref="Profile"/>, as <see cref="CreatureControl.StartMomentumFlight(ControlLeaseSnapshot, FlightProfile, FlightMomentum)"/>
    /// does.</summary>
    public FlightMomentum? Momentum { get; init; }

    /// <summary>Lift from a stand, or go over from a run or a jump.</summary>
    public TakeOffStyle Style { get; init; }
}

/// <summary>A flight order in metres per second, good for one server step. Since 0.2.0-dev.33.28.</summary>
/// <param name="MetresPerSecond">The velocity in the world. Kiln passes it on as it is: no smoothing, no gravity, no limit
/// of speed, sink or height. The creature has all of it at once, in the step after the order, so change your orders little by
/// little for a soft start:
/// the flight acceleration of the creature (<c>ai.flight.acceleration</c>) counts only for hover and momentum.</param>
/// <param name="Look">Where the creature faces in the world. Zero keeps the last facing.</param>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightVelocity(Vector3 MetresPerSecond, Vector3 Look)
{
    /// <summary>The body's whole rotation in the world, pitch and roll included, or null: upright and facing
    /// <see cref="Look"/>. A finite quaternion of length 1. It counts only in the air: Kiln levels the body again by itself,
    /// by at most 90 degrees a second, when an order comes without it, and from the touch-down on. Kiln sets no limit; with a rider it was measured as safe
    /// up to 80 degrees, for a roll and for the nose down. The body turns about its feet. The collider does not turn with it, and
    /// the rider swings out by the height of the seat; a rider doesn't follow a clip that leans, so put the lean here. On a game
    /// version where Kiln can't tilt a body the order counts without it: <see cref="FlightReading.Attitude"/> says how the body
    /// really is. Since 0.2.0-dev.33.28.</summary>
    public Quaternion? Attitude { get; init; }
}

/// <summary>How a creature comes down. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum LandingStyle
{
    /// <summary>Kiln slows the creature over the place, lowers it and sets it down, as
    /// <see cref="CreatureControl.LandFlight"/> does.</summary>
    Settle = 0,
    /// <summary>The creature keeps its way and goes over into a run when its feet reach the ground. The mod's velocity
    /// orders stay in force until then; without one Kiln keeps the way and lowers it. Keep ordering a descent: an order that
    /// stays level never lands, and after five seconds the creature flies on.</summary>
    Running = 1,
}

/// <summary>Where and how to land. An empty value settles on the ground right below. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightLanding
{
    /// <summary>The surface to land on, or null for the ground right below. At most 3 m to the side and 32 m down.</summary>
    public WorldPosition? Site { get; init; }

    /// <summary>Settle on the spot, or touch down at a run.</summary>
    public LandingStyle Style { get; init; }
}

/// <summary>Whether a landing is possible, and if not, why. Only <see cref="None"/> is a yes; a later Kiln may add other
/// reasons, so treat a value you don't know as a no. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum LandingRefusal
{
    /// <summary>Not known yet. Ask again in a few steps; Kiln is looking. Also what an empty value says.</summary>
    Pending = 0,
    /// <summary>Nothing against it: it is possible.</summary>
    None = 1,
    /// <summary>The creature isn't flying: on the ground, taking off, falling or landing already.</summary>
    NotFlying = 2,
    /// <summary>No ground within reach below.</summary>
    NoGround = 3,
    /// <summary>The place isn't loaded, or what stands there isn't known yet.</summary>
    NotLoaded = 4,
    /// <summary>The place asked for is out of reach: more than 3 m to the side or 32 m down.</summary>
    TooFar = 5,
    /// <summary>The creature couldn't stand there: steeper than it can stand on (45 degrees at most), or an edge or a high
    /// step under it. Only a landing with a full stop is refused for this, never one at a run.</summary>
    Uneven = 6,
    /// <summary>Something stands in the space the body needs: a wall, a tree, a creature or a player.</summary>
    Blocked = 7,
    /// <summary>Water.</summary>
    Water = 8,
    /// <summary>Landing is switched off on this server or this game version.
    /// <c>Capabilities.Why("creature_control.flight.landing")</c> says why.</summary>
    Unavailable = 9,
    /// <summary>No such ride or lease, or not yours.</summary>
    NoAuthority = 10,
}

/// <summary>An answer about a landing. An empty value says no (<see cref="LandingRefusal.Pending"/>). Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct LandingCheck : IKilnResult
{
    /// <summary>True when a landing is possible (a check, a reading) or has begun (a land call): exactly when
    /// <see cref="Refusal"/> is <see cref="LandingRefusal.None"/>.</summary>
    public bool Ok => Refusal == LandingRefusal.None;

    /// <summary>Why not, as a value.</summary>
    public LandingRefusal Refusal { get; init; }

    /// <summary>Why not, in words for a log. Null when <see cref="Ok"/>.</summary>
    public string? Reason => Refusal switch
    {
        LandingRefusal.None => null,
        LandingRefusal.Pending => "Kiln has not looked yet; ask again in a few steps",
        LandingRefusal.NotFlying => "the creature is not flying",
        LandingRefusal.NoGround => "no ground within reach below",
        LandingRefusal.NotLoaded => "the place is not loaded, or what stands there is not known yet",
        LandingRefusal.TooFar => "the place is more than 3 m to the side or 32 m down",
        LandingRefusal.Uneven => "the creature could not stand there: too steep, or an edge or a high step under it",
        LandingRefusal.Blocked => "something stands in the space the creature needs",
        LandingRefusal.Water => "the place is in water",
        LandingRefusal.Unavailable => "landing is not available here",
        LandingRefusal.NoAuthority => "no such ride or lease, or not the calling mod's",
        _ => $"landing refusal {(int)Refusal}",
    };

    /// <summary>The surface found, or null.</summary>
    public WorldPosition? Site { get; init; }

    /// <summary>True when Kiln looked for water at the place. False where the host can't read water (then the rest was
    /// checked, and <see cref="Refusal"/> can still be <see cref="LandingRefusal.None"/>), and in every answer that never
    /// got that far, so also in an empty one.</summary>
    public bool WaterChecked { get; init; }

    /// <summary>The server step the answer is from, zero before the first look. An answer is at most half a second old.</summary>
    public ulong Step { get; init; }
}

/// <summary>What is under a flying creature. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum FlightGround
{
    /// <summary>Kiln can't tell: nothing is loaded there or the query is off.</summary>
    Unknown = 0,
    /// <summary>Ground, at <see cref="FlightReading.Height"/> metres.</summary>
    Ground = 1,
    /// <summary>Nothing within 250 m.</summary>
    None = 2,
}

/// <summary>One server step of a flight. An empty value says nothing yes: no result, no take-off, and a landing that has not
/// been looked at. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightReading
{
    /// <summary>Ground, take-off, air, landing or falling. Also <see cref="FlightPhase.Airborne"/> for a body the engine flies
    /// by itself; <see cref="Result"/> is <see cref="FlightResult.NotStarted"/> then, and the next take-off takes it over.</summary>
    public FlightPhase Phase { get; init; }

    /// <summary>Accepted while a flight of Kiln's can be steered; else why not: <see cref="FlightResult.NotStarted"/> where
    /// there is none, <see cref="FlightResult.NotReady"/> also while the lease still waits, and while an
    /// <see cref="FlightPhase.Airborne"/> flight waits for a body that isn't ready for gameplay. Null only in an empty
    /// value.</summary>
    public FlightResult? Result { get; init; }

    /// <summary>The server step of this reading, zero when nothing was read.</summary>
    public ulong Step { get; init; }

    /// <summary>The velocity the creature really has, in m/s in the world. Lower than asked for when it hits something.</summary>
    public Vector3 Velocity { get; init; }

    /// <summary>The velocity Kiln gave the engine in this step: a <see cref="FlightVelocity"/> as it came, but for the part cut
    /// at the side of the world.</summary>
    public Vector3 CommandedVelocity { get; init; }

    /// <summary>The server step of the newest order, zero before one. On a ride Kiln's seat gives an order at the start of
    /// each step, before the mod's.</summary>
    public ulong CommandStep { get; init; }

    /// <summary>True when the newest order is a <see cref="FlightVelocity"/>. On a ride that is so from the mod's own order in
    /// a step to the end of that step: the next one starts with the seat's.</summary>
    public bool VelocityDriven { get; init; }

    /// <summary>The rotation the body has in the world, or null when it wasn't read. Ready to go into
    /// <see cref="FlightVelocity.Attitude"/>.</summary>
    public Quaternion? Attitude { get; init; }

    /// <summary>What is below.</summary>
    public FlightGround Ground { get; init; }

    /// <summary>Metres from the creature's feet to the ground, or null. Terrain and what players have built count; the game's
    /// own props, a wooden bridge for example, aren't seen.</summary>
    public float? Height { get; init; }

    /// <summary>The mode in force, hover or momentum. Null on the ground.</summary>
    public FlightMode? Mode { get; init; }

    /// <summary>The limits in force for hover and momentum. Null on the ground. They don't limit a
    /// <see cref="FlightVelocity"/>.</summary>
    public FlightProfile? Profile { get; init; }

    /// <summary>The coasting limits in force. Null in hover and on the ground.</summary>
    public FlightMomentum? Momentum { get; init; }

    /// <summary>Whether it could land right below.</summary>
    public LandingCheck Landing { get; init; }

    /// <summary>Accepted when it could take off from here now; else why not. Null only in an empty value.</summary>
    public FlightResult? TakeOff { get; init; }
}

/// <summary>The flight of a creature went into another phase. Posted on the tick thread at the start of the step in which
/// Kiln saw it, for every lease acquired through <see cref="CreatureControl.Acquire"/> or a ride. Watch only. The phase a
/// creature has when its lease begins, or when the first handler subscribes, is where it starts and posts nothing. Since
/// 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
[ServerOnly]
public sealed class FlightPhaseChangedEvent : KilnEvent
{
    internal FlightPhaseChangedEvent(ControlLeaseId lease, EntityId body, FlightPhase before, FlightPhase after,
        LandingRefusal refusal, ulong step)
    {
        Lease = lease;
        Body = body;
        Before = before;
        After = after;
        Refusal = refusal;
        Step = step;
    }

    /// <summary>The lease; compare with <c>RideSnapshot.Lease</c>.</summary>
    public ControlLeaseId Lease { get; }

    /// <summary>The creature.</summary>
    public EntityId Body { get; }

    /// <summary>The phase before.</summary>
    public FlightPhase Before { get; }

    /// <summary>The phase now.</summary>
    public FlightPhase After { get; }

    /// <summary>Landing to Airborne only: why the landing was broken off. <see cref="LandingRefusal.None"/> in every other
    /// change.</summary>
    public LandingRefusal Refusal { get; }

    /// <summary>The server step.</summary>
    public ulong Step { get; }

    /// <summary>A one-line description: the lease, the body and the change.</summary>
    public override string ToString() => $"lease {Lease.Value}, body {Body.Value}: {Before} -> {After} ({Refusal}) step {Step}";
}

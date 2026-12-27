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
    /// and flies when that is over, as <see cref="CreatureControl.StartFlight(ControlLeaseSnapshot)"/> does. From the ground,
    /// or out of deep water while the creature swims or dives.</summary>
    Lift = 0,
    /// <summary>The creature goes over into flight in the middle of its stride, of a jump or of a swim, with the speed it has:
    /// no clip of the engine, no waiting. The mod's velocity orders count from this step on, in the water too.</summary>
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

    /// <summary>Lift from a stand, or go over from a run or a jump. Out of deep water both work.</summary>
    public TakeOffStyle Style { get; init; }

    /// <summary>What the creature collides with in the air, or null for the upright shape it has on foot. It counts while
    /// the engine flies the creature: at the touch-down the usual shape is back, and the feet are held above the ground all
    /// the time. It stays for the whole flight. On a game version that can't take one
    /// (<c>creature_control.flight.body</c>) the creature flies with its usual shape: <see cref="FlightReading.Body"/> says
    /// which it is. Since 0.2.0-dev.33.28.</summary>
    public FlightBody? Body { get; init; }
}

/// <summary>What a flying creature collides with: one capsule, a line with a radius. It turns with the creature, pitch and
/// roll included. Since 0.2.0-dev.33.28.</summary>
/// <remarks>Everything else of the creature goes through rock, walls and trees, and so does a rider outside the capsule.
/// It turns about the same point as the creature: the feet, or <see cref="FlightVelocity.Pivot"/>.
/// Tested for ends within ±16 m of the feet and radius 0.05 to 8 m; larger or thinner finite positive capsules warn once and still run.</remarks>
/// <param name="From">One end of the line, in metres from the creature's feet, at world size: X to its right, Y up, Z ahead.</param>
/// <param name="To">The other end. The same place as <paramref name="From"/> makes a ball.</param>
/// <param name="Radius">The thickness around the line, in metres. The capsule reaches this far beyond both ends.</param>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightBody(Vector3 From, Vector3 To, float Radius);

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
    /// by at most 90 degrees a second from 0.1 s after the last one, when an order comes without it, and from the touch-down on. Kiln sets no limit; with a
    /// rider it was measured as safe up to 80 degrees, for a roll and for the nose down. The body turns about its feet, or
    /// about <see cref="Pivot"/>. A <see cref="FlightTakeOff.Body"/> turns with it, the shape a creature has on foot stays
    /// upright. Without a pivot the rider swings out by the height of the seat; a rider doesn't follow a clip that leans, so
    /// put the lean here. On a game
    /// version where Kiln can't tilt a body the order counts without it: <see cref="FlightReading.Attitude"/> says how the body
    /// really is. Since 0.2.0-dev.33.28.</summary>
    public Quaternion? Attitude { get; init; }

    /// <summary>The point of the body it turns about on its way to <see cref="Attitude"/>, or null: its feet. In metres from
    /// the feet, at world size, in the creature's own directions: X to its right, Y up, Z ahead. Tested within ±16 m on each axis (farther finite pivots warn once and still run).
    /// That point flies at <see cref="MetresPerSecond"/>, and the feet swing round it: with the middle of the body here, a
    /// creature rolls and loops on the spot. A <see cref="FlightTakeOff.Body"/> turns about the same point, and
    /// <see cref="FlightReading.Velocity"/> leaves the feet's swing out. Counts only together with an attitude: a body that
    /// Kiln levels by itself turns about its feet, so to keep the point, give the attitudes back to level too. Since
    /// 0.2.0-dev.33.28.</summary>
    public Vector3? Pivot { get; init; }

    /// <summary>Where to be once the step that carries out this order has moved the body, or null: the order is a velocity.
    /// The place is for the creature's feet, or for <see cref="Pivot"/> when the order has one. Kiln works the velocity out
    /// in that step, from where the body is then, so nothing of an earlier order counts twice: order the same place step
    /// after step and the creature stands on it. <see cref="MetresPerSecond"/> must be zero;
    /// <see cref="MaxMetresPerSecond"/> limits the way there: always give it. What stands in the way stops the creature as
    /// with any velocity. Like every flight order it holds for one step; without a next one the creature goes on as fast as
    /// it was before that step at most. Since 0.2.0-dev.33.31.</summary>
    public WorldPosition? Place { get; init; }

    /// <summary>The greatest speed towards <see cref="Place"/> in m/s, above zero, or null: none, and the creature is at the
    /// place after the one step however far it is, at thousands of m/s when the place was an old one. A farther place is
    /// flown towards in a straight line at this speed. Counts only with a place. Since 0.2.0-dev.33.31.</summary>
    public float? MaxMetresPerSecond { get; init; }

    /// <summary>The order stays on the ground: the creature goes over the ground as ordered and Kiln takes its height from
    /// the terrain and player buildings under and ahead of it, so <see cref="MetresPerSecond"/>'s Y and
    /// <see cref="Place"/>'s Y count for nothing. It stays in flight as far as the game knows (flight clips, unless the mod
    /// plays its own) and faces, leans and turns about <see cref="Pivot"/> as ordered. It stops where the ground falls away
    /// ahead, at a wall or a slope too steep for the body and at water deeper than a third of its height (at least half a
    /// metre), and stands where the ground can't be read: <see cref="FlightReading.Walk"/> says which. From high up it
    /// comes down first; over water that deep it goes on at its height and comes down past it. Props, doors and creatures are not looked for: the body's collision meets them. A server from
    /// before mod API 0.2.80 answers <see cref="FlightResult.Unavailable"/> and carries nothing out. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public bool StayOnGround { get; init; }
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
    /// <summary>The flight is over right where the creature is, in the next step: no approach, no look at the ground, no
    /// check whether it can stand there. The game decides what the creature does then: it stands, slides down a slope that is
    /// steep for it, falls when there is nothing under its feet, or swims. For a creature that lies on a hillside after a
    /// crash, or for a flight that ends in the water. It also takes over a landing that runs.</summary>
    Drop = 2,
}

/// <summary>Where and how to land. An empty value settles on the ground right below. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightLanding
{
    /// <summary>The surface to land on, or null for the ground right below. At most 3 m to the side and 32 m down.
    /// <see cref="LandingStyle.Drop"/> doesn't use it: it ends where the creature is.</summary>
    public WorldPosition? Site { get; init; }

    /// <summary>Settle on the spot, touch down at a run, or stop flying at once.</summary>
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

/// <summary>What became of a flight order that stays on the ground (<see cref="FlightVelocity.StayOnGround"/>). Since
/// mod API 0.2.80 (0.2.0-dev.33.37).</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum FlightWalk
{
    /// <summary>No such order was carried out in this step.</summary>
    None = 0,
    /// <summary>It follows the ground, going or standing.</summary>
    OnGround = 1,
    /// <summary>It is still above the ground, on its way down. Over water too deep to walk in it keeps its height.</summary>
    ComingDown = 2,
    /// <summary>Stopped: the ground ahead falls away by more than the body steps down or a slope it stands on.</summary>
    Ledge = 3,
    /// <summary>Stopped: a wall, or a slope too steep for the body, ahead.</summary>
    TooSteep = 4,
    /// <summary>Stopped: the water ahead is too deep.</summary>
    Water = 5,
    /// <summary>Stopped: the ground can't be read now (not loaded, or the server's ray budget is used up).</summary>
    Unknown = 6,
}

/// <summary>What a flying creature hit. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum FlightContactKind
{
    /// <summary>The game doesn't say, as for most objects under the feet, or Kiln can't read it on this game version.</summary>
    Unknown = 0,
    /// <summary>The land itself: earth, rock, a cave's roof.</summary>
    Terrain = 1,
    /// <summary>Building blocks, of players and of the game's own houses and ruins.</summary>
    Building = 2,
    /// <summary>An object that isn't alive: a tree, a rock that stands on the land, furniture, a door.</summary>
    Prop = 3,
    /// <summary>A creature.</summary>
    Creature = 4,
    /// <summary>A player.</summary>
    Player = 5,
}

/// <summary>A step in which something stopped a flying creature or turned its way. A reading and nothing more: Kiln deals no
/// damage, stops nothing and bounces nothing off. Since 0.2.0-dev.33.28.</summary>
/// <remarks>The game stops the creature at the surface by itself and takes only the speed into the surface from it, so it slides
/// along a wall and on over level ground. The ground under the feet counts like any other surface. A graze along a wall that
/// costs less than a tenth of the step's way is no contact: the game doesn't report it. A creature that keeps pushing against
/// a wall has a contact in every step. Of several surfaces in one step the one hit hardest counts.</remarks>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightContact
{
    /// <summary>The server step it happened in. Compare it with the last one you handled.</summary>
    public ulong Step { get; init; }

    /// <summary>What it was.</summary>
    public FlightContactKind Kind { get; init; }

    /// <summary>What it was, in a word a player can read. Never empty.</summary>
    public string DisplayName => Kind switch
    {
        FlightContactKind.Terrain => "Terrain",
        FlightContactKind.Building => "Building",
        FlightContactKind.Prop => "Object",
        FlightContactKind.Creature => "Creature",
        FlightContactKind.Player => "Player",
        _ => "Obstacle",
    };

    /// <summary>The prop, creature or player, or null.</summary>
    public EntityId? Entity { get; init; }

    /// <summary>Where they touched in the world, or null when the game doesn't say.</summary>
    public WorldPosition? Position { get; init; }

    /// <summary>The way the surface faces, away from it, of length 1. Y is 1 for level ground, 0 for a wall and -1 for a
    /// ceiling.</summary>
    public Vector3 Normal { get; init; }

    /// <summary>The velocity it came with, in m/s in the world.</summary>
    public Vector3 VelocityBefore { get; init; }

    /// <summary>The velocity the game left it.</summary>
    public Vector3 VelocityAfter { get; init; }

    /// <summary>How fast it went into the surface, in m/s: low for a graze, all of the speed for a head-on hit.</summary>
    public float ImpactSpeed => MathF.Max(0, -Vector3.Dot(VelocityBefore, Normal));
}

/// <summary>One server step of a flight. An empty value says nothing yes: no result, no take-off, and a landing that has not
/// been looked at. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct FlightReading
{
    /// <summary>Ground, take-off, air, landing, falling or suspended. Also <see cref="FlightPhase.Airborne"/> (or
    /// <see cref="FlightPhase.Suspended"/> when the server is not moving it) for a body the engine flies by itself;
    /// <see cref="Result"/> is <see cref="FlightResult.NotStarted"/> then, and the next take-off takes it over.</summary>
    public FlightPhase Phase { get; init; }

    /// <summary>Accepted while a flight of Kiln's can be steered; else why not: <see cref="FlightResult.NotStarted"/> where
    /// there is none, and <see cref="FlightResult.NotReady"/> while the lease still waits or when the server is not moving
    /// this body now (with <see cref="FlightPhase.Suspended"/>). Null only in an empty value.</summary>
    public FlightResult? Result { get; init; }

    /// <summary>The server step of this reading, zero when nothing was read.</summary>
    public ulong Step { get; init; }

    /// <summary>The velocity the creature really has, in m/s in the world. Zero when <see cref="Phase"/> is
    /// <see cref="FlightPhase.Suspended"/> (the server is holding the body still), and lower than asked for when it hits
    /// something. With a <see cref="FlightVelocity.Pivot"/> it is that point's: the swing of the feet round it isn't in
    /// here.</summary>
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

    /// <summary>What this flight collides with in the air, or null: the shape the creature has on foot, because the take-off
    /// named no <see cref="FlightTakeOff.Body"/> or this game version can't take one. Since 0.2.0-dev.33.28.</summary>
    public FlightBody? Body { get; init; }

    /// <summary>The last thing the creature hit since it took off, or null. It stays until the next take-off. Kiln looks from
    /// the first reading of the flight on; a ride is read from its start. Since 0.2.0-dev.33.28.</summary>
    public FlightContact? Contact { get; init; }

    /// <summary>The point of the body the newest order turns it about, or null: its feet, or an order without an attitude.
    /// <see cref="FlightVelocity.Pivot"/> as it was given. Since 0.2.0-dev.33.28.</summary>
    public Vector3? Pivot { get; init; }

    /// <summary>Where the creature's feet will be once this server step has moved it, or null: Kiln isn't moving it in the air
    /// (on the ground, or a landing hands it back to the game in this step), or nothing was read. An order you give now starts from there, not from where the creature is while the step's mods
    /// run: work a way to a place out from this. Kiln takes what it gave the engine in this step; the ground, a wall and an
    /// action that moves the creature by its clip aren't counted. With a <see cref="Pivot"/> the feet's swing round it is in
    /// here. Since 0.2.0-dev.33.31.</summary>
    public WorldPosition? PositionAhead { get; init; }

    /// <summary>The rotation this step gives the body: the newest order's <see cref="FlightVelocity.Attitude"/>, else the one
    /// it has now. The game's own turning towards <see cref="FlightVelocity.Look"/> isn't counted. Null when
    /// <see cref="PositionAhead"/> is, or the rotation wasn't read. Since 0.2.0-dev.33.31.</summary>
    public Quaternion? AttitudeAhead { get; init; }

    /// <summary>The seconds counted for <see cref="PositionAhead"/>: the length of this server step, at most 0.05. It is 0
    /// where the server doesn't move the body, or has moved it already in this step: the creature will be where it is.
    /// Since 0.2.0-dev.33.31.</summary>
    public float SecondsAhead { get; init; }

    /// <summary>The place the newest order names, or null: an order without one. <see cref="FlightVelocity.Place"/> as it was
    /// given. Since 0.2.0-dev.33.31.</summary>
    public WorldPosition? Place { get; init; }

    /// <summary><see cref="FlightVelocity.MaxMetresPerSecond"/> of the newest order: null without a place, or without a
    /// greatest speed. It is no limit of the flight's own. Since 0.2.0-dev.33.31.</summary>
    public float? MaxMetresPerSecond { get; init; }

    /// <summary>What became of an order with <see cref="FlightVelocity.StayOnGround"/> in this step:
    /// <see cref="FlightWalk.None"/> without one. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public FlightWalk Walk { get; init; }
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

// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The flight controller mode chosen when boarding a flying seat. The seat's own take-offs keep it for the whole
/// ride; <see cref="RideSeats.TakeOff(RideSessionId, FlightTakeOff)"/> from the ground may choose another.</summary>
public enum RideFlightMode
{
    /// <summary>Hover flight: brakes toward a stationary hover when input stops.</summary>
    Hover = 1,

    /// <summary>Momentum flight: coasts and turns within bounded deceleration and turn rate.</summary>
    Momentum = 2,
}

/// <summary>Explicit flight configuration for a <see cref="RideSeat"/>: the mode and limits of every take-off the seat makes by itself. Chosen once at boarding.</summary>
/// <param name="Mode">Whether the seat uses hover or momentum flight.</param>
/// <param name="Profile">Optional explicit speed, climb, acceleration and ceiling limits. Null uses the body's spawned defaults and the declared <c>kiln:movementProfiles</c> entry for <paramref name="Mode"/>.</param>
/// <param name="Momentum">Optional explicit coasting and turning limits for <see cref="RideFlightMode.Momentum"/>. Must be null for hover and supplied together with <paramref name="Profile"/> for explicit momentum.</param>
public readonly record struct RideFlight(
    RideFlightMode Mode,
    FlightProfile? Profile = null,
    FlightMomentum? Momentum = null);

/// <summary>Who steers a ridden creature. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum RideDrive
{
    /// <summary>Kiln's seat turns the rider's input into movement. An order of the mod in the same step wins.</summary>
    Seat = 0,

    /// <summary>Only the mod's orders move the creature. Without one it stands on the ground and hovers in the air.</summary>
    Mod = 1,
}

/// <summary>How a ride ends. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum RideExit
{
    /// <summary>As <see cref="RideSeats.End(RideSessionId)"/>: on the ground the rider gets off in place; in the air the
    /// creature lands first.</summary>
    Normal = 0,

    /// <summary>The rider lets go now. One who is stuck in something when it is asked for (a deck above the mount, a
    /// treetop) is placed on a safe spot; otherwise they fall from where they are at the game's speed, with no fall damage
    /// until they stand, swim or hang on something. The glider works.</summary>
    SafeFall = 1,

    /// <summary>The rider lets go now and Kiln does nothing more for them: no hold, no protection. For a mod that has checked
    /// the ground, or a fall that may hurt.</summary>
    LetGo = 2,
}

/// <summary>Where a moved rider is. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public enum RideMoveStatus
{
    /// <summary>Not moved. See the reason.</summary>
    Refused = 0,

    /// <summary>Accepted and on its way. Two server steps as a rule. <see cref="RideSeats.Inspect"/> says when it is
    /// done.</summary>
    Moving = 1,

    /// <summary>The rider is confirmed at the offset.</summary>
    There = 2,
}

/// <summary>The answer to <see cref="RideSeats.Move(RideSessionId, AttachmentOffset)"/>. Since 0.2.0-dev.33.28.</summary>
/// <param name="Status">Whether the move is accepted, on its way or done.</param>
/// <param name="Reason">Why it was refused, else <see cref="RideReason.None"/>.</param>
/// <param name="Offset">The last confirmed place.</param>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public readonly record struct RideMove(RideMoveStatus Status, RideReason Reason, AttachmentOffset Offset);

/// <summary>A seat for one driver with an offset in the selected frame.</summary>
/// <param name="Body">The captured server entity that carries the rider.</param>
/// <param name="Offset">The rider's position in metres and orientation in the selected frame.</param>
/// <param name="BoardingRange">The maximum distance in metres from the rider to the body during boarding. Must be finite and greater than zero; values up to 32 m are tested, and larger values warn once and proceed.</param>
/// <param name="InheritScale">Whether the rider inherits the body's scale. A root frame requires this to be true. A point frame requires false.</param>
public readonly record struct RideSeat(
    AttachmentEntity Body, AttachmentOffset Offset, float BoardingRange, bool InheritScale)
{
    /// <summary>The seat frame, defaulting to the body root. Any admitted rider (a player, since 0.2.0-dev.33.21) can board a root or an animated point seat; a point also needs live attachment slots.</summary>
    public AttachmentTarget Target { get; init; } = AttachmentTarget.Root;

    /// <summary>Optional flight controller selection, defaulting to null for an ordinary ground seat. Chosen once at boarding. Since 0.2.0-dev.33.28 a player can board a flying seat where <c>creature_control.flight.ridden</c> is available; elsewhere boarding is refused with <see cref="RideReason.ProtectionUnavailable"/>. Flight also needs native flight qualification. A ground seat (null) can take off later with <see cref="RideSeats.TakeOff(RideSessionId)"/>.</summary>
    public RideFlight? Flight { get; init; }

    /// <summary>A slot of the body the rider goes with, from the first step on. Null, the default: they go with the body's root.
    /// Needs <see cref="AttachmentTarget.Root"/>. <see cref="RideSeats.SetSlot"/> changes it during the ride. A seat on a slot
    /// the game doesn't know is refused with <see cref="RideReason.InvalidSeat"/>; one on a slot the body hasn't doesn't get
    /// beyond boarding (<see cref="RideReason.TimedOut"/>). Since 0.2.0-dev.33.28.</summary>
    public RideSlot? Slot { get; init; }

    /// <summary>Who steers from the first step on. <see cref="RideSeats.SetDrive"/> changes it. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public RideDrive Drive { get; init; } = RideDrive.Seat;

    /// <summary>The rider strikes with their weapon as on the ground. Off (the default) they count as falling, as anybody in a
    /// seat does: the game takes one blow or skill of a blade from them and no other until they stand, and a held attack key
    /// gives the move for the air instead of the heavy blow. They don't land, take steps or leave the seat by it. For a weapon's
    /// own skill they still count as in the air, so a leap stays out, and the others work each time. Bows and staves are fired as
    /// ever; a wand gives its heavy spell for a held key. A player whose game has an older Kiln, or none, keeps today's blows.
    /// Since 0.2.0-dev.33.31.</summary>
    public bool GroundBlows { get; init; }

    /// <summary>Draw the rider going from their last picture to the seat on each screen. Null sits at once.
    /// A root with a Slot can ease in too. A server point always sits at once. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public AttachmentEase? EaseIn { get; init; }
}

/// <summary>Identifies one ride of one body generation in a server world.</summary>
/// <param name="World">The server world session in which boarding began.</param>
/// <param name="Body">The reusable entity ID of the body carrying the rider.</param>
/// <param name="BodyGeneration">The body generation recorded in the attachment capture.</param>
/// <param name="Sequence">The sequence assigned to this ride. A new server process chooses a fresh starting sequence.</param>
public readonly record struct RideSessionId(ulong World, EntityId Body, uint BodyGeneration, ulong Sequence)
{
    /// <summary>The exact ID accepted by the operator's ride end command.</summary>
    public override string ToString() => FormattableString.Invariant($"{World}/{Body.Value}/{BodyGeneration}/{Sequence}");
}

/// <summary>The phase of one seat session.</summary>
public enum RideStatus
{
    /// <summary>The request was refused. See the snapshot's reason.</summary>
    Refused,

    /// <summary>The seat and rider are reserved while the lease, action hold and attachment are acquired.</summary>
    Boarding,

    /// <summary>The rider is attached and the winning lease can drive the body.</summary>
    Active,

    /// <summary>Drive authority has been withdrawn and teardown is pending.</summary>
    Exiting,

    /// <summary>The session is closed and its reservation has been released.</summary>
    Ended,
}

/// <summary>Why a seat operation was refused or a ride ended.</summary>
public enum RideReason
{
    /// <summary>No refusal or exit reason has been recorded.</summary>
    None,

    /// <summary>The seat, rider, or boarding range was invalid for this request.</summary>
    InvalidSeat,

    /// <summary>A different request or session already reserves the body.</summary>
    SeatBusy,

    /// <summary>The rider already has another seat reservation in this world.</summary>
    RiderBusy,

    /// <summary>The session or one of its captured endpoints no longer matches live state.</summary>
    Stale,

    /// <summary>The rider was outside the boarding range or the distance could not be confirmed.</summary>
    OutOfRange,

    /// <summary>The seat's current client eligibility check refused the player.</summary>
    Ineligible,

    /// <summary>A required capability or the seat session service could not accept the operation.</summary>
    Unavailable,

    /// <summary>The session failed to acquire or no longer holds the winning drive lease.</summary>
    AuthorityLost,

    /// <summary>The required player action hold could not be acquired or stopped reporting installation.</summary>
    ActionsUnavailable,

    /// <summary>The seat could not obtain the required rider protection and recovery, or no rider can be admitted now:
    /// <c>Capabilities.Why("attachments.player")</c> says why (player carry off in the server's kiln.json, protection
    /// missing, a held fault). Also a flying seat where players cannot fly: <c>Capabilities.Why("creature_control.flight.ridden")</c>
    /// says why.</summary>
    ProtectionUnavailable,

    /// <summary>The attachment operation was refused or the relation stopped being active.</summary>
    AttachmentRefused,

    /// <summary>Boarding exceeded its simulation-time deadline.</summary>
    TimedOut,

    /// <summary>The owning mod requested a voluntary exit.</summary>
    Voluntary,

    /// <summary>A forced exit was requested, such as through the operator command.</summary>
    Forced,

    /// <summary>The captured rider connection ended or changed.</summary>
    Disconnected,

    /// <summary>The mod that owned the seat session unloaded. Also the refusal of a late call: code of a mod that already
    /// unloaded (its own thread, a timer or an await) boards, reads and ends nothing.</summary>
    OwnerUnloaded,
}

/// <summary>The current state of a seat session.</summary>
/// <param name="Id">The exact session identifier, or the default value for a request without a session.</param>
/// <param name="Rider">The player's entity ID, when known.</param>
/// <param name="Owner">The ID of the mod that owns or requested the session, when known.</param>
/// <param name="Status">The current session phase or request outcome.</param>
/// <param name="Reason">The reason for a refusal or exit, or <see cref="RideReason.None"/>.</param>
/// <remarks>To see whether a ride's status changed, compare <see cref="Status"/>, not two whole snapshots: since 0.2.0-dev.33.28 they also
/// differ when the rider's place or the flight phase changes.</remarks>
public readonly record struct RideSnapshot(
    RideSessionId Id, EntityId Rider, string Owner, RideStatus Status, RideReason Reason)
{
    /// <summary>The control lease of the ride, for <see cref="CreatureControl"/>. Zero before boarding got one and after the
    /// end. Releasing it ends the ride. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public ControlLeaseId Lease { get; init; }

    /// <summary>The slot of the body the rider goes with, or null: with its root. Since 0.2.0-dev.33.28.</summary>
    public RideSlot? Slot { get; init; }

    /// <summary>Where the server has the rider on the creature's root now, what a <see cref="Slot"/> did to them included.
    /// Without a slot the same as <see cref="Offset"/>. <c>default</c> until the ride is active. Since 0.2.0-dev.33.28.</summary>
    public AttachmentOffset Placed { get; init; }

    /// <summary>The rider's confirmed place on the creature, with a <see cref="Slot"/> the one on a creature at rest.
    /// <c>default</c> until the ride is active. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public AttachmentOffset Offset { get; init; }

    /// <summary>The newest place asked for with <see cref="RideSeats.Move(RideSessionId, AttachmentOffset)"/>, until the rider is confirmed there; else null.
    /// Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public AttachmentOffset? MovingTo { get; init; }

    /// <summary>What is left of a move with a duration, on the server's clock. Zero without one, and while the rider's last
    /// step is being confirmed. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public TimeSpan MoveLeft { get; init; }

    /// <summary>Who steers. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public RideDrive Drive { get; init; }

    /// <summary>Ground, take-off, air, landing or falling. <see cref="RideSeats.ReadFlight"/> has the details. Since
    /// 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public FlightPhase FlightPhase { get; init; }

    /// <summary>The seat has its rider strike as on the ground (<see cref="RideSeat.GroundBlows"/>). Since
    /// 0.2.0-dev.33.31.</summary>
    public bool GroundBlows { get; init; }

    /// <summary>The start requested on the seat. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public AttachmentEase? EaseIn { get; init; }

    /// <summary>The rider's own last reported picture. A joined player's answer takes time to arrive.
    /// Each other screen has its own <see cref="Attachments.ScreenArrival"/>. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public AttachmentArrival Arrival { get; init; }
}

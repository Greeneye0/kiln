// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A seat for one driver with an offset in the selected frame.</summary>
public readonly record struct RideSeat(
    AttachmentEntity Body, AttachmentOffset Offset, float BoardingRange, bool InheritScale)
{
    /// <summary>The seat frame, defaulting to the body root. Boarding an animated player seat requires rider qualification.</summary>
    public AttachmentTarget Target { get; init; } = AttachmentTarget.Root;
}

/// <summary>Identifies one ride of one body generation in a server world.</summary>
public readonly record struct RideSessionId(ulong World, EntityId Body, uint BodyGeneration, ulong Sequence)
{
    /// <summary>The exact ID accepted by the operator's ride end command.</summary>
    public override string ToString() => FormattableString.Invariant($"{World}/{Body.Value}/{BodyGeneration}/{Sequence}");
}

/// <summary>The phase of one seat session.</summary>
public enum RideStatus
{
    Refused, Boarding, Active, Exiting, Ended,
}

/// <summary>Why a seat operation was refused or a ride ended.</summary>
public enum RideReason
{
    None, InvalidSeat, SeatBusy, RiderBusy, Stale, OutOfRange, Ineligible, Unavailable,
    AuthorityLost, ActionsUnavailable, ProtectionUnavailable, AttachmentRefused, TimedOut,
    Voluntary, Forced, Disconnected, OwnerUnloaded,
}

/// <summary>The current state of a seat session.</summary>
public readonly record struct RideSnapshot(
    RideSessionId Id, EntityId Rider, string Owner, RideStatus Status, RideReason Reason);

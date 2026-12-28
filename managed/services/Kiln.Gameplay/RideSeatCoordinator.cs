// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

internal readonly record struct RideCandidate(ulong World, EntityId Body, uint Generation, EntityId Rider, ulong Owner, string Mod);

internal enum RideAuthority { Waiting, Ready, Lost }

internal interface IRideAttachment
{
    AttachmentSnapshot Current { get; }
    AttachmentArrival Arrival => default;
    AttachmentReason End(bool forced);

    // Players' flight (0.2.0-dev.33.28). The defaults say no.
    AttachmentSnapshot Update(AttachmentOffset offset) => default;
    AttachmentReason EndAs(RideExit how) => AttachmentReason.CapabilityLost;
}

internal interface IRideActionHold : IDisposable
{
    bool IsInstalled { get; }
}

internal interface IRideBinding
{
    RideCandidate Candidate { get; }
    bool IsFlight => false;
    bool SameRider(IRideBinding other);
    RideReason Validate(bool checkRange);
    IDisposable? Lease();
    // Why the last Lease() gave none; Cause has the refusal's own words.
    RideReason LeaseRefusal => RideReason.AuthorityLost;
    ControlLeaseId ControlLease { get; }
    RideAuthority Authority { get; }
    IRideActionHold? HoldActions();
    IRideAttachment? Attach(out RideReason reason);
    RideReason Drive(double seconds);
    // What the last refused Lease or Drive ran into, for the log.
    string? Cause => null;
    VoluntaryLandingStart BeginVoluntaryLanding(out RideReason reason)
    {
        reason = RideReason.None;
        return VoluntaryLandingStart.ReadyToDetach;
    }
    VoluntaryLandingStep StepLanding(double seconds, out RideReason reason)
    {
        reason = RideReason.None;
        return VoluntaryLandingStep.Landed;
    }
    void CancelVoluntaryLanding() { }
    bool OwnerAlive { get; }

    // The rider's size as they got on, and whether the entity is still that player (0.2.0-dev.33.31). Null: not known.
    System.Numerics.Vector3? RiderSize => null;
    bool? RiderStays => true;

    // RideSeat.GroundBlows (0.2.0-dev.33.31).
    bool GroundBlows => false;
    AttachmentEase? EaseIn => null;

    // Players' flight (0.2.0-dev.33.28). The defaults say no, or nothing.
    AttachmentOffset Offset => default;

    // A rider who goes with a slot of the body (RideSlots.cs). A point seat hangs on one already.
    RideSlot? Slot => null;
    bool OnRoot => true;
    AttachmentOffset? SlotPlace(byte slot) => BodySlots.Place(Candidate.Body, slot);
    IRideAttachment? Attach(AttachmentOffset at, out RideReason reason) => Attach(out reason);

    FlightPhase Phase => FlightPhase.Grounded;
    RideDrive DriveMode { get => RideDrive.Seat; set { } }
    FlightState TakeOff(FlightTakeOff takeOff) => new(FlightPhase.Grounded, FlightResult.Unavailable, 0, default, null);
    LandingCheck Land(FlightLanding landing) => new() { Refusal = LandingRefusal.Unavailable };
    FlightReading ReadFlight() => CreatureControl.NoAuthorityReading();
}

/// <summary>Owns the reservation and the rollback order. The same transitions serve mod code and operator commands.</summary>
internal sealed class RideSeatCoordinator(Action<string>? say = null, Action<RiderWay>? show = null, Action<RiderOnSlot>? sit = null,
    Action<RiderLead>? lead = null, RiderSizes? sizes = null, Action<RiderSeated>? seated = null, Action<string>? warn = null)
{
    private const int TestedCapacity = 256;
    private const double BoardSeconds = 2;
    // A move that is not confirmed after this many steps is given up (the attachment service gives up after 8 tries).
    private const int MoveSteps = 30;
    // A screen may still draw the last way this long after its end: a move without a duration has to say so there.
    private const double ShownAfter = 1;
    // A seat on a slot is told again, for players who came near since. A screen that hears nothing for 5 seconds forgets it.
    private const double SlotAgain = 2;
    // Steps after a contact in which a flight doesn't lean ahead: the body bounces, slides or crashes as the server says.
    private const ulong HitSteps = 10;
    private readonly Dictionary<RideSessionId, Entry> _rides = [];
    private readonly Dictionary<(ulong World, EntityId Body), Entry> _byBody = [];
    private readonly Dictionary<(ulong World, EntityId Rider), Entry> _byRider = [];
    private readonly Dictionary<EntityId, List<Entry>> _byRiderEntity = [];
    private readonly Dictionary<ulong, int> _ownerCounts = [];
    private readonly Dictionary<RideSessionId, (ulong Owner, RideSnapshot Snapshot)> _ended = [];
    private readonly Queue<RideSessionId> _previous = [];
    // Native world and body-generation counters can repeat after a server restart.
    private ulong _next = (ulong)Random.Shared.NextInt64(1L << 32, long.MaxValue);

    internal bool Idle => _rides.Count == 0;

    private void TrackEntry(Entry entry)
    {
        var key = entry.Binding.Candidate;
        _rides.Add(entry.Id, entry);
        _byBody[(key.World, key.Body)] = entry;
        _byRider[(key.World, key.Rider)] = entry;
        if (!_byRiderEntity.TryGetValue(key.Rider, out var list)) _byRiderEntity[key.Rider] = list = [];
        list.Add(entry);
        _ownerCounts.TryGetValue(key.Owner, out var count);
        _ownerCounts[key.Owner] = count + 1;
    }

    private void UntrackEntry(Entry entry)
    {
        if (!_rides.Remove(entry.Id)) return;
        var key = entry.Binding.Candidate;
        if (_byBody.TryGetValue((key.World, key.Body), out var byBody) && ReferenceEquals(byBody, entry))
            _byBody.Remove((key.World, key.Body));
        if (_byRider.TryGetValue((key.World, key.Rider), out var byRider) && ReferenceEquals(byRider, entry))
            _byRider.Remove((key.World, key.Rider));
        if (_byRiderEntity.TryGetValue(key.Rider, out var list))
        {
            list.Remove(entry);
            if (list.Count == 0) _byRiderEntity.Remove(key.Rider);
        }
        if (_ownerCounts.TryGetValue(key.Owner, out var count))
        {
            if (count <= 1) _ownerCounts.Remove(key.Owner);
            else _ownerCounts[key.Owner] = count - 1;
        }
    }

    internal RideSnapshot Board(IRideBinding binding)
    {
        var key = binding.Candidate;
        if (_byBody.TryGetValue((key.World, key.Body), out var current))
            return current.Binding.Candidate.Owner == key.Owner && current.Binding.Candidate.Generation == key.Generation &&
                   current.Binding.SameRider(binding) && current.Status != RideStatus.Exiting
                ? current.Snapshot
                : Refused(RideReason.SeatBusy);
        if (_byRider.ContainsKey((key.World, key.Rider))) return Refused(RideReason.RiderBusy);

        var reason = binding.Validate(checkRange: true);
        if (reason != RideReason.None) return Refused(reason);
        var number = BodySlots.None;
        if (binding.Slot is { } slot && (reason = ReasonFor(binding, slot, out number)) != RideReason.None) return Refused(reason);
        var id = new RideSessionId(key.World, key.Body, key.Generation, ++_next);
        var entry = new Entry(id, binding);
        // The size they come with: what a ride of a moment ago still owes them, else what they have now.
        var owed = sizes?.Take(key.Rider);
        (entry.Size, entry.Owes) = (owed ?? binding.RiderSize, owed is not null);
        if (binding.Slot is not null) Seat(entry, binding.Slot, number, 0);
        TrackEntry(entry);
        if (_rides.Count > TestedCapacity)
            SoftLimits.WarnOnce("RideSeatCoordinator.ActiveRides",
                () => $"kiln rides: {_rides.Count} active ride seats exceeds the tested {TestedCapacity}; client rider_view smoothing holds {TestedCapacity} rows, so riders past that fall back to server step positions",
                scope: this, sink: warn ?? say);
        try
        {
            entry.Lease = binding.Lease();
            if (entry.Lease != null) return entry.Snapshot;
            SayNoLease(key, binding);
            return RefuseBoard(entry, binding.LeaseRefusal);
        }
        catch
        {
            Close(entry, RideReason.Unavailable, "an error while boarding", recordHistory: false);
            throw;
        }
    }

    internal RideSnapshot Inspect(RideSessionId id, ulong owner)
    {
        if (_rides.TryGetValue(id, out var entry) && entry.Binding.Candidate.Owner == owner) return entry.Snapshot;
        if (_ended.TryGetValue(id, out var ended) && ended.Owner == owner) return ended.Snapshot;
        return Refused(RideReason.Stale);
    }

    internal ControlLeaseId? ActiveGaitLease(RideSessionId id, ulong owner, ulong world)
    {
        if (world == 0 || id.World != world || owner == 0 ||
            !_rides.TryGetValue(id, out var entry) || entry.Binding.Candidate.Owner != owner ||
            entry.Binding.IsFlight ||
            entry.Status != RideStatus.Active || entry.Lease is null || !entry.Binding.OwnerAlive ||
            entry.Binding.Authority != RideAuthority.Ready ||
            entry.Hold is not { IsInstalled: true } || entry.Attachment?.Current.Status != AttachmentStatus.Active)
            return null;
        var lease = entry.Binding.ControlLease;
        return lease.Value != 0 ? lease : null;
    }

    internal static RideReason ReasonFromAttachment(AttachmentReason reason) => reason switch
    {
        AttachmentReason.ParentDied or AttachmentReason.ParentGone or AttachmentReason.ChildDied or
            AttachmentReason.ChildGone or AttachmentReason.WorldEnded or AttachmentReason.Stale or
            AttachmentReason.WorldMismatch => RideReason.Stale,
        AttachmentReason.Disconnected => RideReason.Disconnected,
        AttachmentReason.OwnerUnloaded or AttachmentReason.NotOwner => RideReason.OwnerUnloaded,
        AttachmentReason.GuardUnavailable => RideReason.ProtectionUnavailable,
        AttachmentReason.CapabilityLost => RideReason.Unavailable,
        AttachmentReason.Forced => RideReason.Forced,
        AttachmentReason.Voluntary => RideReason.Voluntary,
        _ => RideReason.AttachmentRefused,
    };

    private static bool IsTerminalAttachmentLoss(AttachmentReason reason) => reason is
        AttachmentReason.ParentDied or AttachmentReason.ParentGone or AttachmentReason.ChildDied or
        AttachmentReason.ChildGone or AttachmentReason.Disconnected or AttachmentReason.WorldEnded or
        AttachmentReason.OwnerUnloaded or AttachmentReason.NotOwner or AttachmentReason.WorldMismatch or
        AttachmentReason.CapabilityLost or AttachmentReason.EngineConflict or AttachmentReason.Forced or
        AttachmentReason.Stale or AttachmentReason.Replaced;

    // ---- players' flight: the mod's calls on its own ride ----

    internal static FlightState NoFlight => new(FlightPhase.LostAuthority, FlightResult.NoAuthority, 0, default, null);
    internal static LandingCheck NoLanding => new() { Refusal = LandingRefusal.NoAuthority };

    // The calling mod's ride that is boarding or active.
    private Entry? Riding(RideSessionId id, ulong owner) =>
        _rides.TryGetValue(id, out var entry) && entry.Binding.Candidate.Owner == owner &&
        entry.Status is RideStatus.Boarding or RideStatus.Active ? entry : null;

    internal FlightState TakeOff(RideSessionId id, ulong owner, FlightTakeOff takeOff)
    {
        if (Riding(id, owner) is not { } entry) return NoFlight;
        if (entry.Status != RideStatus.Active) return new(FlightPhase.Grounded, FlightResult.NotReady, 0, default, null);
        var state = entry.Binding.TakeOff(takeOff);
        // The newest order wins: a take-off breaks off a landing, and an end that only waited to get off.
        if (state.Result == FlightResult.Accepted)
        {
            if (entry.LandingPending)
            {
                entry.LandingPending = false;
                entry.Binding.CancelVoluntaryLanding();
            }
            if (entry.EndPending == RideExit.Normal) entry.EndPending = null;
        }
        return state;
    }

    internal LandingCheck Land(RideSessionId id, ulong owner, FlightLanding landing)
    {
        if (Riding(id, owner) is not { } entry) return NoLanding;
        return entry.Status == RideStatus.Active ? entry.Binding.Land(landing) : default;  // boarding: Pending
    }

    internal FlightReading ReadFlight(RideSessionId id, ulong owner) =>
        Riding(id, owner) is { } entry ? entry.Binding.ReadFlight() : CreatureControl.NoAuthorityReading();

    internal RideSnapshot SetDrive(RideSessionId id, ulong owner, RideDrive drive)
    {
        if (Riding(id, owner) is not { } entry) return Inspect(id, owner);
        entry.Binding.DriveMode = drive;
        return entry.Snapshot;
    }

    // ---- how far the mount leans ahead on its rider's screen (FlightLead.cs) ----

    internal RideSnapshot SetFlightLead(RideSessionId id, ulong owner, FlightLead wanted)
    {
        if (Riding(id, owner) is not { } entry) return Inspect(id, owner);
        entry.Lead = wanted;
        return entry.Snapshot;
    }

    internal FlightLead? FlightLeadOf(RideSessionId id, ulong owner) => Riding(id, owner)?.Lead;

    private static bool Leads(Entry entry)
    {
        if (entry.LandingPending || entry.EndPending is not null) return false;
        var flight = entry.Binding.ReadFlight();
        return flight is { Step: not 0, Phase: FlightPhase.Airborne, Result: FlightResult.Accepted } &&
               !(flight.Contact is { } hit && flight.Step < hit.Step + HitSteps);
    }

    // Players near hear who is seated (RiderSeated.cs), and again for those who came near since.
    private void Seated(Entry entry, double seconds)
    {
        if (seconds > 0) entry.SeatIn -= seconds;
        if (entry.SeatTold && entry.SeatIn > 0) return;
        (entry.SeatTold, entry.SeatIn) = (true, SlotAgain);
        seated?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body,
            entry.Binding.GroundBlows ? RiderSeated.GroundBlows : (byte)0));
    }

    // Each step of an active ride. A ride whose mod never set a lead ends at the first line.
    private void Lead(Entry entry, double seconds)
    {
        if (entry.Lead.IsOff && entry.LeadWord == RiderLeadWord.Over) return;
        var word = entry.Lead.IsOff ? RiderLeadWord.Over : Leads(entry) ? RiderLeadWord.Leads : RiderLeadWord.Held;
        if (seconds > 0) entry.LeadIn -= seconds;
        if (word == entry.LeadWord && entry.Lead == entry.LeadTold && entry.LeadIn > 0) return;
        (entry.LeadWord, entry.LeadTold, entry.LeadIn) = (word, entry.Lead, SlotAgain);
        lead?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body, word, entry.Lead));
    }

    // ---- a rider who goes with a slot of the body ----

    private static RideReason ReasonFor(IRideBinding binding, RideSlot slot, out byte number)
    {
        number = BodySlots.None;
        if (!binding.OnRoot || (slot.Rest is { } rest && !RideSeats.ValidateOffset(rest))) return RideReason.InvalidSeat;
        if (!BodySlots.Readable) return RideReason.Unavailable;
        if (BodySlots.Number(slot.Name) is not { } known) return RideReason.InvalidSeat;
        number = known;
        return RideReason.None;
    }

    private static void Seat(Entry entry, RideSlot? slot, byte number, double over)
    {
        entry.Attachment?.Begin(entry.Sent);
        entry.Follow.Set(slot, number, over);
        entry.SlotIn = 0;
        entry.SlotNews = true;
        entry.Moved = true;  // an update of the attachment may be on its way from here on
    }

    internal RideSnapshot SetSlot(RideSessionId id, ulong owner, RideSlot? slot, double over)
    {
        if (Riding(id, owner) is not { } entry) return Inspect(id, owner);
        if (entry.EndPending is not null || slot == entry.Follow.Slot) return entry.Snapshot;
        var number = BodySlots.None;
        if (slot is { } named)
        {
            var refused = ReasonFor(entry.Binding, named, out number);
            // While boarding the seat waits for the slot, as one that began with it.
            if (refused == RideReason.None && entry.Status == RideStatus.Active && entry.Binding.SlotPlace(number) is null)
                refused = RideReason.Unavailable;
            if (refused != RideReason.None) return entry.Snapshot with { Reason = refused };
        }
        Seat(entry, slot, number, over);
        return entry.Snapshot;
    }

    // Each step of an active ride, before the screens hear of a new way: that one begins at the place told here.
    private void Sit(Entry entry, double seconds)
    {
        var step = seconds > 0 ? seconds : 0;
        var follow = entry.Follow;
        entry.SlotIn -= step;
        if (entry.SlotNews || (!follow.Rests && entry.SlotIn <= 0))
        {
            entry.SlotNews = false;
            entry.SlotIn = SlotAgain;
            var place = entry.Show is null ? entry.Newest : entry.ShownFor > ShownAfter ? entry.ShownTo : entry.Sent ?? entry.Offset;
            sit?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body, follow.Number, follow.Rest, place, (float)follow.Left));
        }
        follow.Pass(step);
    }

    internal RideMove Move(RideSessionId id, ulong owner, AttachmentOffset to, double over = 0)
    {
        if (Riding(id, owner) is not { } entry) return new(RideMoveStatus.Refused, RideReason.Stale, default);
        if (!RideSeats.ValidateOffset(to)) return new(RideMoveStatus.Refused, RideReason.InvalidSeat, entry.Offset);
        if (entry.EndPending is not null) return new(RideMoveStatus.Refused, RideReason.Voluntary, entry.Offset);
        var active = entry.Status == RideStatus.Active;
        if (over > 0 && !(active && entry is { Way: null, Sent: null } && to == entry.Offset))
        {
            entry.Way = new(entry.Way?.Now, to, over);
            entry.Show = (to, over);
            return new(RideMoveStatus.Moving, RideReason.None, entry.Offset);
        }
        // A way still drawn to another place, or not at its end yet, is over now. Asking again says nothing new. A screen that
        // draws the rider on a slot goes by what it is told, not by the attachment.
        entry.Show = entry.ShownFor > 0 && (entry.ShownTo != to || entry.ShownFor > ShownAfter) ||
                     !entry.Follow.Rests && to != entry.Newest ? (to, 0) : null;
        entry.Way = null;
        if (active && entry.Sent is null && to == entry.Offset)
        {
            entry.Wanted = null;
            return new(RideMoveStatus.There, RideReason.None, entry.Offset);
        }
        entry.Wanted = to;  // the newest wins
        if (active && entry.Sent is null && Send(entry) is var refused && refused != RideReason.None)
            return new(RideMoveStatus.Refused, refused, entry.Offset);
        return new(active && entry.Wanted is null ? RideMoveStatus.There : RideMoveStatus.Moving, RideReason.None, entry.Offset);
    }

    // Sends the wanted place. None: it is on its way, there, or tried again next step (the service was busy).
    private static RideReason Send(Entry entry)
    {
        if (entry.Wanted is not { } to || entry.Attachment is not { } attachment ||
            attachment.Current.Status != AttachmentStatus.Active) return RideReason.None;  // the next step sees why
        entry.Moved = true;
        var answer = attachment.Update(to);
        if (answer.Status == AttachmentStatus.Pending)
        {
            entry.Sent = to;
            entry.SentSteps = 0;
        }
        else if (answer.Status == AttachmentStatus.Active && answer.Relation.Offset == to)
        {
            entry.Offset = to;
            entry.Wanted = null;
        }
        else if (answer.Reason != AttachmentReason.Busy)
        {
            entry.Wanted = null;
            return ReasonFromAttachment(answer.Reason);
        }
        return RideReason.None;
    }

    // Each step: the relation says where the rider is, also when the mod moved them through its attachment handle. The place
    // on its way is confirmed once the relation carries it, or given up; then the newest is sent.
    private static void Follow(Entry entry, AttachmentSnapshot current)
    {
        entry.Offset = current.Relation.Offset;
        if (entry.Sent is { } sent)
        {
            if (entry.Offset != sent && ++entry.SentSteps < MoveSteps) return;
            entry.Sent = null;
            if (entry.Wanted == sent) entry.Wanted = null;
        }
        if (entry.Wanted == entry.Offset) entry.Wanted = null;
        if (Send(entry) != RideReason.None) Stay(entry);  // a refusal drops the wish; the rider stays where they are
    }

    // The way is over before its end, and the ride goes on: the screens near take the rider back to where they are.
    private static void Stay(Entry entry)
    {
        if (entry.Way is null) return;
        entry.Way = null;
        entry.Wanted = null;
        entry.Show = entry.ShownFor > 0 ? (entry.Sent ?? entry.Offset, 0) : null;
    }

    // Each step of an active ride: the way goes on, and the screens near hear of a new one, once a step at most.
    private void Walk(Entry entry, double seconds)
    {
        var step = seconds > 0 ? seconds : 0;
        entry.ShownFor = Math.Max(0, entry.ShownFor - step);
        if (entry.Show is { } told)
        {
            entry.Show = null;
            entry.ShownFor = told.Over + ShownAfter;
            entry.ShownTo = told.To;
            show?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body, told.To, (float)told.Over));
        }
        if (entry.Way is not { } way) return;
        way.From ??= entry.Wanted ?? entry.Sent ?? entry.Offset;
        way.Passed += step;
        entry.Wanted = way.Now;
        if (way.Left <= 0) entry.Way = null;
    }

    internal RideSnapshot End(RideSessionId id, ulong owner, bool forced = false, RideExit how = RideExit.Normal)
    {
        if (!_rides.TryGetValue(id, out var entry) || (!forced && entry.Binding.Candidate.Owner != owner))
            return _ended.TryGetValue(id, out var ended) && (forced || ended.Owner == owner)
                ? ended.Snapshot : Refused(RideReason.Stale);
        if (entry.Status == RideStatus.Exiting)
        {
            if (forced)
            {
                entry.ForceDetach = true;
                FinishExit(entry);
            }
            return entry.Snapshot;
        }
        if (forced) return Close(entry, RideReason.Forced, "an operator");
        if (entry.Attachment is { } attachment)
        {
            var current = attachment.Current;
            if (current.Status is AttachmentStatus.Ending or AttachmentStatus.Ended ||
                (current.Status == AttachmentStatus.Refused && IsTerminalAttachmentLoss(current.Reason)))
                return Close(entry, ReasonFromAttachment(current.Reason), Relation(current.Reason), detach: current.Reason != AttachmentReason.Voluntary);
        }
        if (entry.Status == RideStatus.Active)
        {
            var validation = entry.Binding.Validate(checkRange: false);
            if (validation != RideReason.None) return Close(entry, validation, SeatCheck);
            if (entry.Binding.Authority != RideAuthority.Ready) return Close(entry, RideReason.AuthorityLost, Lease);
            if (entry.Hold is not { IsInstalled: true }) return Close(entry, RideReason.ActionsUnavailable, ActionHold);
        }
        // SafeFall and LetGo don't land first, and let go wherever the rider is on their way.
        if (how != RideExit.Normal)
        {
            Stay(entry);
            return TryVoluntaryDetach(entry, how);
        }
        if (entry.LandingPending) return entry.Snapshot;
        if (entry.Status == RideStatus.Active)
        {
            switch (entry.Binding.BeginVoluntaryLanding(out var landingReason))
            {
                case VoluntaryLandingStart.ReadyToDetach:
                    break;
                case VoluntaryLandingStart.InProgress:
                    entry.LandingPending = true;
                    return entry.Snapshot;
                case VoluntaryLandingStart.Refused:
                    return entry.Snapshot with { Reason = landingReason };
                default:
                    return Close(entry, landingReason == RideReason.None ? RideReason.Unavailable : landingReason, Landing);
            }
        }
        return TryVoluntaryDetach(entry);
    }

    private RideSnapshot TryVoluntaryDetach(Entry entry, RideExit how = RideExit.Normal)
    {
        if (entry.Attachment is { } attachment)
        {
            var current = attachment.Current;
            if (current.Status is AttachmentStatus.Ending or AttachmentStatus.Ended ||
                (current.Status == AttachmentStatus.Refused && IsTerminalAttachmentLoss(current.Reason)))
                return Close(entry, ReasonFromAttachment(current.Reason), Relation(current.Reason), detach: current.Reason != AttachmentReason.Voluntary);
            // A move is on its way: the service would answer Busy. The end follows by itself.
            if (entry.Sent is not null || entry.Way is not null)
            {
                entry.EndPending = how;
                return entry.Snapshot;
            }
            var endReason = how == RideExit.Normal ? attachment.End(false) : attachment.EndAs(how);
            if (entry.Status is RideStatus.Exiting or RideStatus.Ended) return entry.Snapshot;
            if (endReason != AttachmentReason.Voluntary)
            {
                if (endReason == AttachmentReason.Busy && entry.Moved)  // a move given up here may still be pending there
                {
                    entry.EndPending = how;
                    return entry.Snapshot;
                }
                // The service can't end that way here: the ride goes on.
                if (how != RideExit.Normal && endReason == AttachmentReason.CapabilityLost &&
                    attachment.Current.Status == AttachmentStatus.Active)
                    return entry.Snapshot with { Reason = RideReason.Unavailable };
                if (IsTerminalAttachmentLoss(endReason))
                    return Close(entry, ReasonFromAttachment(endReason), Relation(endReason));
                return entry.Snapshot with { Reason = ReasonFromAttachment(endReason) };
            }
        }
        return Close(entry, RideReason.Voluntary, "the rider", detach: false);
    }

    /// <summary>A mod set a size for this entity: on a rider it is what they have after the ride.</summary>
    internal void Resized(EntityId entity, System.Numerics.Vector3 size)
    {
        foreach (var entry in _rides.Values)
            if (entry.Binding.Candidate.Rider == entity) entry.Size = size;
        sizes?.Asked(entity, size);
    }

    /// <summary>The body a rider sits on in an active ride seat (kiln.pets: is an owner's mount in the air?), or null.</summary>
    internal EntityId? BodyOf(EntityId rider)
    {
        if (_byRiderEntity.TryGetValue(rider, out var list))
            foreach (var entry in list)
                if (entry.Status == RideStatus.Active) return entry.Binding.Candidate.Body;
        return null;
    }

    /// <summary>True when a rider is currently boarding or seated on <paramref name="body"/>.</summary>
    internal bool HasRider(EntityId body)
    {
        foreach (var entry in _rides.Values)
            if (entry.Binding.Candidate.Body == body && entry.Status is RideStatus.Boarding or RideStatus.Active)
                return true;
        return false;
    }

    internal RideSnapshot[] List() => [.. _rides.Values.Select(e => e.Snapshot).OrderBy(x => x.Id.Sequence)];
    internal bool HasOwner(ulong owner) => _ownerCounts.TryGetValue(owner, out var count) && count > 0;

    internal void EndOwner(ulong owner, Action<Exception> log)
    {
        foreach (var entry in _rides.Values.Where(e => e.Binding.Candidate.Owner == owner).ToArray())
        {
            try { Close(entry, RideReason.OwnerUnloaded, "its mod unloading"); }
            catch (Exception e) { log(e); }
        }
    }

    internal void Advance(double seconds, Action<Exception> log)
    {
        foreach (var entry in _rides.Values.ToArray())
        {
            try { Advance(entry, seconds); }
            catch (Exception e)
            {
                log(e);
                try { Close(entry, RideReason.Unavailable, $"an error in its step ({e.GetType().Name})"); }
                catch (Exception cleanup) { log(cleanup); }
            }
        }
    }

    private void Advance(Entry entry, double seconds)
    {
        if (entry.Status == RideStatus.Ended) return;
        if (entry.Status == RideStatus.Exiting)
        {
            FinishExit(entry);
            return;
        }

        var boarding = entry.Status == RideStatus.Boarding;
        var current = entry.Binding.Validate(checkRange: boarding);
        if (current != RideReason.None)
        {
            Close(entry, current, SeatCheck);
            return;
        }
        var authority = entry.Binding.Authority;
        if (authority == RideAuthority.Lost || (entry.Hold != null && authority != RideAuthority.Ready))
        {
            Close(entry, RideReason.AuthorityLost, Lease);
            return;
        }
        if (boarding)
        {
            if (double.IsPositiveInfinity(seconds)) entry.BoardingTime = double.PositiveInfinity;
            else if (double.IsFinite(seconds) && seconds > 0) entry.BoardingTime += seconds;
            if (entry.BoardingTime > BoardSeconds)
            {
                Close(entry, RideReason.TimedOut, Boarding);
                return;
            }
            if (authority != RideAuthority.Ready) return;
            if (entry.Hold == null)
            {
                entry.Hold = entry.Binding.HoldActions();
                if (entry.Hold == null)
                {
                    Close(entry, RideReason.ActionsUnavailable, ActionHold);
                    return;
                }
            }
        }
        if (entry.Hold is not { IsInstalled: true })
        {
            if (!boarding || entry.Attachment != null) Close(entry, RideReason.ActionsUnavailable, ActionHold);
            return;
        }
        if (boarding)
        {
            if (entry.Attachment == null)
            {
                if (!entry.Follow.Ready) return;  // the body's graph hasn't placed the slot yet
                var (at, put) = (entry.Binding.Offset, entry.Follow.Put(entry.Binding.Offset));
                // A native callback may reenter End before Attach returns its handle.
                entry.AcquiringAttachment = true;
                try { entry.Attachment = entry.Binding.Attach(put, out current) is { } made ? new(made, entry.Follow, at, put) : null; }
                finally { entry.AcquiringAttachment = false; }
                if (entry.Status == RideStatus.Exiting)
                {
                    FinishExit(entry);
                    return;
                }
                if (entry.Attachment == null)
                {
                    Close(entry, current, "the attachment, refused");
                    return;
                }
                if (!entry.Hold.IsInstalled)
                {
                    Close(entry, RideReason.ActionsUnavailable, ActionHold);
                    return;
                }
                Seated(entry, 0);
            }
            var currentAttachment = entry.Attachment.Current;
            switch (currentAttachment.Status)
            {
                case AttachmentStatus.Pending: return;
                case AttachmentStatus.Active: break;
                default:
                    Close(entry, ReasonFromAttachment(currentAttachment.Reason), Relation(currentAttachment.Reason),
                          detach: currentAttachment.Reason != AttachmentReason.Voluntary);
                    return;
            }
            current = entry.Binding.Validate(checkRange: true);
            if (current == RideReason.None && entry.Binding.Authority != RideAuthority.Ready) current = RideReason.AuthorityLost;
            if (current == RideReason.None && !entry.Hold.IsInstalled) current = RideReason.ActionsUnavailable;
            if (current != RideReason.None) { Close(entry, current, Boarding); return; }
        }
        else
        {
            var currentAttachment = entry.Attachment?.Current;
            if (currentAttachment is not { Status: AttachmentStatus.Active })
            {
                var why = currentAttachment is { } snap ? snap.Reason : AttachmentReason.None;
                // Voluntary: a teleport took the rider off, and the seat is ending as if they had got off.
                Close(entry, currentAttachment is null ? RideReason.AttachmentRefused : ReasonFromAttachment(why), Relation(why),
                      detach: why != AttachmentReason.Voluntary);
                return;
            }
            Seated(entry, seconds);
            Sit(entry, seconds);
            Walk(entry, seconds);
            Follow(entry, currentAttachment.Value);
            entry.Attachment!.Step(free: entry is { EndPending: null, Sent: null, Wanted: null });
            Lead(entry, seconds);
            if (entry.EndPending is { } how && entry.Sent is null && entry.Way is null)
            {
                entry.EndPending = null;
                _ = End(entry.Id, entry.Binding.Candidate.Owner, how: how);
                if (entry.Status != RideStatus.Active) return;
            }
            if (entry.LandingPending)
            {
                switch (entry.Binding.StepLanding(seconds, out var landingReason))
                {
                    case VoluntaryLandingStep.InProgress:
                        return;
                    case VoluntaryLandingStep.Aborted:
                        entry.LandingPending = false;
                        return;
                    case VoluntaryLandingStep.Landed:
                        entry.LandingPending = false;
                        _ = TryVoluntaryDetach(entry);
                        return;
                    default:
                        entry.LandingPending = false;
                        Close(entry, landingReason == RideReason.None ? RideReason.Unavailable : landingReason, Landing);
                        return;
                }
            }
        }

        current = entry.Binding.Drive(seconds);
        if (current != RideReason.None)
            Close(entry, current, entry.Binding.Cause is { } cause ? $"the drive step: {cause}" : "the drive step");
        else if (entry.Status == RideStatus.Boarding)
        {
            entry.Status = RideStatus.Active;
            entry.Offset = entry.Binding.Offset;
            PredictionHistory.AddForHost(HistoryKind.Ride, entry.Binding.Candidate.Rider, "began");
        }
    }

    // A creature that couldn't be taken, in the refusal's own words: once each, a mod may ask again every step.
    private readonly HashSet<string> _noLease = [];
    private void SayNoLease(RideCandidate key, IRideBinding binding)
    {
        if (binding.Cause is not { } cause) return;
        var line = $"kiln rides: {key.Mod} can't seat a rider on creature {key.Body}: {cause}";
        if (_noLease.Count >= TestedCapacity) _noLease.Clear();
        if (_noLease.Add(line)) say?.Invoke(line);
    }

    private RideSnapshot RefuseBoard(Entry entry, RideReason reason)
    {
        Close(entry, reason, Boarding, recordHistory: false);
        return Refused(reason);
    }

    // Where a close came from, for the log.
    private const string SeatCheck = "the seat's check of rider and creature", Lease = "its control lease",
        ActionHold = "the hold on the rider's actions", Boarding = "boarding", Landing = "its landing";

    private static string Relation(AttachmentReason why) => $"the attachment ({why})";

    private RideSnapshot Close(Entry entry, RideReason reason, string from, bool detach = true, bool recordHistory = true)
    {
        if (entry.Status == RideStatus.Ended) return entry.Snapshot;
        // A ride that somebody got off, or that never began, needs no line. One Kiln closes says once where that came from.
        if (reason != RideReason.Voluntary && recordHistory && entry.Status != RideStatus.Exiting)
            say?.Invoke($"kiln rides: ride {entry.Id} of {entry.Binding.Candidate.Mod} closed by Kiln while {entry.Status}: " +
                        $"{reason}, from {from} (flight: {entry.Binding.Phase})");
        if (entry.LandingPending)
        {
            entry.LandingPending = false;
            entry.Binding.CancelVoluntaryLanding();
        }
        if (!entry.Follow.Rests && entry.Status == RideStatus.Active)
            sit?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body, BodySlots.Over, RidePlaces.Root, RidePlaces.Root, 0));
        if (entry.SeatTold)
        {
            entry.SeatTold = false;
            seated?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body, RiderSeated.Over));
        }
        if (entry.LeadWord != RiderLeadWord.Over)
        {
            entry.LeadWord = RiderLeadWord.Over;
            lead?.Invoke(new(entry.Binding.Candidate.Rider, entry.Binding.Candidate.Body, RiderLeadWord.Over, FlightLead.Off));
        }
        entry.Status = RideStatus.Exiting;
        entry.Wanted = entry.Sent = null;
        entry.Way = null;
        entry.EndPending = null;
        if (entry.Reason == RideReason.None) entry.Reason = reason;
        entry.ForceDetach |= detach || entry.AcquiringAttachment;
        FinishExit(entry, recordHistory);
        return entry.Snapshot;
    }

    private void FinishExit(Entry entry, bool recordHistory = true)
    {
        // Releasing the winning lease seals input now, even when removal and bounded recovery take later steps.
        Exception? failure = null;
        if (entry.Lease is { } lease)
        {
            entry.Lease = null;
            try { lease.Dispose(); }
            catch (Exception e) { failure = e; }
        }
        bool detached;
        try { detached = EnsureDetached(entry); }
        catch (Exception e)
        {
            failure ??= e;
            detached = false;
        }
        if (detached)
        {
            if (entry.Hold is { } hold)
            {
                entry.Hold = null;
                try { hold.Dispose(); }
                catch (Exception e) { failure ??= e; }
            }
            // Nothing carries them now: their own size again. A ride that never held them changed none.
            if (entry.Size is { } size && (entry.Attachment is not null || entry.Owes))
                sizes?.Give(entry.Binding.Candidate.Rider, size, () => entry.Binding.RiderStays);
            UntrackEntry(entry);
            entry.Status = RideStatus.Ended;
            if (recordHistory)
            {
                PredictionHistory.AddForHost(HistoryKind.Ride, entry.Binding.Candidate.Rider, "ended");
                _ended[entry.Id] = (entry.Binding.Candidate.Owner, entry.Snapshot);
                _previous.Enqueue(entry.Id);
                if (_previous.Count > TestedCapacity) _ended.Remove(_previous.Dequeue());
            }
        }
        if (failure != null) throw failure;
    }

    private static bool EnsureDetached(Entry entry)
    {
        if (entry.AcquiringAttachment) return false;
        if (entry.Attachment is not { } attachment) return true;
        // A native exact handle becomes stale only after its retired receipt is evicted. A failed read cannot prove removal.
        if (attachment.Current is { Status: AttachmentStatus.Ended } or
            { Status: AttachmentStatus.Refused, Reason: AttachmentReason.Stale }) return true;
        if (entry.ForceDetach && entry.Binding.OwnerAlive) attachment.End(true);
        return false;
    }

    private static RideSnapshot Refused(RideReason reason) => new(default, default, "", RideStatus.Refused, reason);

    // A move with a duration. From is known once the ride is active: a way asked for while boarding starts then.
    private sealed class Way(AttachmentOffset? from, AttachmentOffset to, double over)
    {
        internal AttachmentOffset? From = from;
        internal readonly AttachmentOffset To = to;
        internal double Passed;
        internal double Left => Math.Max(0, over - Passed);
        internal AttachmentOffset? Now
        {
            get
            {
                if (From is not { } start || Left <= 0) return From is null ? null : To;
                var part = (float)(Passed / over);
                return new(Vector3.Lerp(start.Position, To.Position, part),
                    Quaternion.Normalize(Quaternion.Slerp(start.Orientation, To.Orientation, part)));
            }
        }
    }

    private sealed class Entry(RideSessionId id, IRideBinding binding)
    {
        internal readonly RideSessionId Id = id;
        internal readonly IRideBinding Binding = binding;
        internal IDisposable? Lease;
        internal IRideActionHold? Hold;
        internal System.Numerics.Vector3? Size;     // the rider's own, to give back
        internal bool Owes;                         // from the ride before this one
        internal SlotSeat? Attachment;
        internal readonly SlotFollow Follow = new(binding.SlotPlace);
        internal double SlotIn;                    // seconds until its seat on a slot is told again
        internal double SeatIn;                    // seconds until it is told again that they are seated
        internal bool SeatTold;
        internal bool SlotNews;                    // a change of it that nobody was told of yet
        internal FlightLead Lead, LeadTold;        // as the mod set it, and as the rider's game heard it last
        internal RiderLeadWord LeadWord;
        internal double LeadIn;                    // seconds until it is told again
        internal bool AcquiringAttachment, ForceDetach, LandingPending, Moved;
        internal AttachmentOffset Offset;          // the confirmed place, once active
        internal AttachmentOffset? Wanted, Sent;   // the newest place asked for, and the one on its way
        internal int SentSteps;
        internal Way? Way;
        internal AttachmentOffset Newest => Way?.To ?? Wanted ?? Sent ?? Offset;
        internal (AttachmentOffset To, double Over)? Show;  // still to be told to the screens near
        internal double ShownFor;                           // seconds one of them may still draw the last way told
        internal AttachmentOffset ShownTo;                  // and where that one ends
        internal RideExit? EndPending;             // an end that waits for the move to finish
        internal double BoardingTime;
        internal RideStatus Status = RideStatus.Boarding;
        internal RideReason Reason;
        internal RideSnapshot Snapshot => new(Id, Binding.Candidate.Rider, Binding.Candidate.Mod, Status,
            Status == RideStatus.Active && (LandingPending || EndPending is not null) ? RideReason.Voluntary : Reason)
        {
            Lease = Lease is not null ? Binding.ControlLease : default,
            Offset = Offset,
            Slot = Follow.Slot,
            Placed = Status == RideStatus.Boarding ? default : Attachment?.Put ?? Offset,
            // The newest place asked for. Back to where the rider still is counts too while another place is on its way.
            MovingTo = Way is { } way ? way.To : Sent is null && Wanted == Offset ? null : Wanted ?? Sent,
            MoveLeft = Way is { } left ? TimeSpan.FromSeconds(Math.Min(left.Left, TimeSpan.MaxValue.TotalSeconds / 2)) : default,
            Drive = Binding.DriveMode,
            FlightPhase = Binding.Phase,
            GroundBlows = Binding.GroundBlows,
            EaseIn = Binding.EaseIn,
            Arrival = Binding.EaseIn is null || Status is RideStatus.Exiting or RideStatus.Ended ? default :
                Attachment?.Arrival ?? new(AttachmentArrivalState.Waiting, 0),
        };
    }
}

// SPDX-License-Identifier: MIT
namespace Kiln;

internal readonly record struct RideCandidate(ulong World, EntityId Body, uint Generation, EntityId Rider, ulong Owner, string Mod);

internal enum RideAuthority { Waiting, Ready, Lost }

internal interface IRideAttachment
{
    AttachmentSnapshot Current { get; }
    AttachmentReason End(bool forced);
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
    ControlLeaseId ControlLease { get; }
    RideAuthority Authority { get; }
    IRideActionHold? HoldActions();
    IRideAttachment? Attach(out RideReason reason);
    RideReason Drive(double seconds);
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
}

/// <summary>Owns the reservation and the rollback order. The same transitions serve mod code and operator commands.</summary>
internal sealed class RideSeatCoordinator
{
    private const int Capacity = 256;
    private const double BoardSeconds = 2;
    private readonly Dictionary<RideSessionId, Entry> _rides = [];
    private readonly Dictionary<RideSessionId, (ulong Owner, RideSnapshot Snapshot)> _ended = [];
    private readonly Queue<RideSessionId> _previous = [];
    // Native world and body-generation counters can repeat after a server restart.
    private ulong _next = (ulong)Random.Shared.NextInt64(1L << 32, long.MaxValue);

    internal bool Idle => _rides.Count == 0;

    internal RideSnapshot Board(IRideBinding binding)
    {
        var key = binding.Candidate;
        foreach (var current in _rides.Values)
        {
            if (current.Id.World != key.World) continue;
            if (current.Id.Body == key.Body)
                return current.Binding.Candidate.Owner == key.Owner && current.Binding.Candidate.Generation == key.Generation &&
                       current.Binding.SameRider(binding) && current.Status != RideStatus.Exiting
                    ? current.Snapshot
                    : Refused(RideReason.SeatBusy);
            if (current.Binding.Candidate.Rider == key.Rider) return Refused(RideReason.RiderBusy);
        }

        if (_rides.Count >= Capacity) return Refused(RideReason.Unavailable);
        var reason = binding.Validate(checkRange: true);
        if (reason != RideReason.None) return Refused(reason);
        var id = new RideSessionId(key.World, key.Body, key.Generation, ++_next);
        var entry = new Entry(id, binding);
        _rides.Add(id, entry);
        try
        {
            entry.Lease = binding.Lease();
            if (entry.Lease != null) return entry.Snapshot;
            return RefuseBoard(entry, RideReason.AuthorityLost);
        }
        catch
        {
            Close(entry, RideReason.Unavailable, recordHistory: false);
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
            entry.Binding.IsFlight || entry.LandingPending ||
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

    internal RideSnapshot End(RideSessionId id, ulong owner, bool forced = false)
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
        if (forced) return Close(entry, RideReason.Forced, detach: true);
        if (entry.Attachment is { } attachment)
        {
            var current = attachment.Current;
            if (current.Status is AttachmentStatus.Ending or AttachmentStatus.Ended ||
                (current.Status == AttachmentStatus.Refused && IsTerminalAttachmentLoss(current.Reason)))
                return Close(entry, ReasonFromAttachment(current.Reason), detach: current.Reason != AttachmentReason.Voluntary);
        }
        if (entry.Status == RideStatus.Active)
        {
            var validation = entry.Binding.Validate(checkRange: false);
            if (validation != RideReason.None) return Close(entry, validation, detach: true);
            if (entry.Binding.Authority != RideAuthority.Ready) return Close(entry, RideReason.AuthorityLost, detach: true);
            if (entry.Hold is not { IsInstalled: true }) return Close(entry, RideReason.ActionsUnavailable, detach: true);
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
                    return Close(entry, landingReason == RideReason.None ? RideReason.Unavailable : landingReason, detach: true);
            }
        }
        return TryVoluntaryDetach(entry);
    }

    private RideSnapshot TryVoluntaryDetach(Entry entry)
    {
        if (entry.Attachment is { } attachment)
        {
            var current = attachment.Current;
            if (current.Status is AttachmentStatus.Ending or AttachmentStatus.Ended ||
                (current.Status == AttachmentStatus.Refused && IsTerminalAttachmentLoss(current.Reason)))
                return Close(entry, ReasonFromAttachment(current.Reason), detach: current.Reason != AttachmentReason.Voluntary);
            var endReason = attachment.End(false);
            if (entry.Status is RideStatus.Exiting or RideStatus.Ended) return entry.Snapshot;
            if (endReason != AttachmentReason.Voluntary)
            {
                if (IsTerminalAttachmentLoss(endReason))
                    return Close(entry, ReasonFromAttachment(endReason), detach: true);
                return entry.Snapshot with { Reason = ReasonFromAttachment(endReason) };
            }
        }
        return Close(entry, RideReason.Voluntary, detach: false);
    }

    /// <summary>The body a rider sits on in an active ride seat (kiln.pets: is an owner's mount in the air?), or null.</summary>
    internal EntityId? BodyOf(EntityId rider)
    {
        foreach (var entry in _rides.Values)
            if (entry.Status == RideStatus.Active && entry.Binding.Candidate.Rider == rider) return entry.Binding.Candidate.Body;
        return null;
    }

    internal RideSnapshot[] List() => [.. _rides.Values.Select(e => e.Snapshot).OrderBy(x => x.Id.Sequence)];
    internal bool HasOwner(ulong owner) => _rides.Values.Any(e => e.Binding.Candidate.Owner == owner);

    internal void EndOwner(ulong owner, Action<Exception> log)
    {
        foreach (var entry in _rides.Values.Where(e => e.Binding.Candidate.Owner == owner).ToArray())
        {
            try { Close(entry, RideReason.OwnerUnloaded); }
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
                try { Close(entry, RideReason.Unavailable); }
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
            Close(entry, current);
            return;
        }
        var authority = entry.Binding.Authority;
        if (authority == RideAuthority.Lost || (entry.Hold != null && authority != RideAuthority.Ready))
        {
            Close(entry, RideReason.AuthorityLost);
            return;
        }
        if (boarding)
        {
            if (double.IsPositiveInfinity(seconds)) entry.BoardingTime = double.PositiveInfinity;
            else if (double.IsFinite(seconds) && seconds > 0) entry.BoardingTime += seconds;
            if (entry.BoardingTime > BoardSeconds)
            {
                Close(entry, RideReason.TimedOut);
                return;
            }
            if (authority != RideAuthority.Ready) return;
            if (entry.Hold == null)
            {
                entry.Hold = entry.Binding.HoldActions();
                if (entry.Hold == null)
                {
                    Close(entry, RideReason.ActionsUnavailable);
                    return;
                }
            }
        }
        if (entry.Hold is not { IsInstalled: true })
        {
            if (!boarding || entry.Attachment != null) Close(entry, RideReason.ActionsUnavailable);
            return;
        }
        if (boarding)
        {
            if (entry.Attachment == null)
            {
                // A native callback may reenter End before Attach returns its handle.
                entry.AcquiringAttachment = true;
                try { entry.Attachment = entry.Binding.Attach(out current); }
                finally { entry.AcquiringAttachment = false; }
                if (entry.Status == RideStatus.Exiting)
                {
                    FinishExit(entry);
                    return;
                }
                if (entry.Attachment == null)
                {
                    Close(entry, current);
                    return;
                }
                if (!entry.Hold.IsInstalled)
                {
                    Close(entry, RideReason.ActionsUnavailable);
                    return;
                }
            }
            var currentAttachment = entry.Attachment.Current;
            switch (currentAttachment.Status)
            {
                case AttachmentStatus.Pending: return;
                case AttachmentStatus.Active: break;
                default: Close(entry, ReasonFromAttachment(currentAttachment.Reason)); return;
            }
            current = entry.Binding.Validate(checkRange: true);
            if (current == RideReason.None && entry.Binding.Authority != RideAuthority.Ready) current = RideReason.AuthorityLost;
            if (current == RideReason.None && !entry.Hold.IsInstalled) current = RideReason.ActionsUnavailable;
            if (current != RideReason.None) { Close(entry, current); return; }
        }
        else
        {
            var currentAttachment = entry.Attachment?.Current;
            if (currentAttachment is not { Status: AttachmentStatus.Active })
            {
                var reason = currentAttachment is { } snap ? ReasonFromAttachment(snap.Reason) : RideReason.AttachmentRefused;
                Close(entry, reason);
                return;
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
                        Close(entry, landingReason == RideReason.None ? RideReason.Unavailable : landingReason);
                        return;
                }
            }
        }

        current = entry.Binding.Drive(seconds);
        if (current != RideReason.None) Close(entry, current);
        else if (entry.Status == RideStatus.Boarding)
        {
            entry.Status = RideStatus.Active;
            PredictionHistory.AddForHost(HistoryKind.Ride, entry.Binding.Candidate.Rider, "began");
        }
    }

    private RideSnapshot RefuseBoard(Entry entry, RideReason reason)
    {
        Close(entry, reason, recordHistory: false);
        return Refused(reason);
    }

    private RideSnapshot Close(Entry entry, RideReason reason, bool detach = true, bool recordHistory = true)
    {
        if (entry.Status == RideStatus.Ended) return entry.Snapshot;
        if (entry.LandingPending)
        {
            entry.LandingPending = false;
            entry.Binding.CancelVoluntaryLanding();
        }
        entry.Status = RideStatus.Exiting;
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
            _rides.Remove(entry.Id);
            entry.Status = RideStatus.Ended;
            if (recordHistory)
            {
                PredictionHistory.AddForHost(HistoryKind.Ride, entry.Binding.Candidate.Rider, "ended");
                _ended[entry.Id] = (entry.Binding.Candidate.Owner, entry.Snapshot);
                _previous.Enqueue(entry.Id);
                if (_previous.Count > Capacity) _ended.Remove(_previous.Dequeue());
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

    private sealed class Entry(RideSessionId id, IRideBinding binding)
    {
        internal readonly RideSessionId Id = id;
        internal readonly IRideBinding Binding = binding;
        internal IDisposable? Lease;
        internal IRideActionHold? Hold;
        internal IRideAttachment? Attachment;
        internal bool AcquiringAttachment, ForceDetach, LandingPending;
        internal double BoardingTime;
        internal RideStatus Status = RideStatus.Boarding;
        internal RideReason Reason;
        internal RideSnapshot Snapshot => new(Id, Binding.Candidate.Rider, Binding.Candidate.Mod, Status,
            Status == RideStatus.Active && LandingPending ? RideReason.Voluntary : Reason);
    }
}

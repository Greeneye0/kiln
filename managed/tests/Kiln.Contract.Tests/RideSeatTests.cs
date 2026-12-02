// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.ContractTests;

public sealed class RideSeatTests
{
    [Fact]
    public void SeatTargetDefaultsToRootAndExplicitPointsRequireRiderQualification()
    {
        var root = new RideSeat(default, default, 3, InheritScale: true);
        Assert.Equal(AttachmentTarget.Root, root.Target);
        Assert.Equal(RideReason.None, RideSeats.ValidateFrame(root));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFrame(root with { InheritScale = false }));

        var point = root with { Target = AttachmentTarget.Point(5), InheritScale = false };
        Assert.Equal(AttachmentTarget.Point(5), point.Target);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.ValidateFrame(point));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFrame(point with { InheritScale = true }));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFrame(point with { Target = AttachmentTarget.Point(255) }));
    }

    private static void Step(RideSeatCoordinator seats, double elapsed = .02) =>
        seats.Advance(elapsed, error => throw new InvalidOperationException("Seat fixture failed.", error));

    private sealed class Tracked(Action released) : IDisposable
    {
        public void Dispose() => released();
    }

    private sealed class HoldBinding(Binding binding) : IRideActionHold
    {
        public bool IsInstalled => binding.ActionsInstalled;
        public void Dispose() => binding.Trace.Add("hold");
    }

    private sealed class FixtureAttachment(List<string> trace) : IRideAttachment
    {
        public AttachmentStatus Status { get; set; } = AttachmentStatus.Pending;
        public AttachmentReason Reason { get; set; }
        public AttachmentSnapshot Current => new(1, Status, Reason, default);
        public bool Veto { get; set; }
        public AttachmentReason End(bool forced)
        {
            trace.Add(forced ? "force" : "voluntary");
            if (Status == AttachmentStatus.Refused) return Reason;
            if (!forced && Veto) return AttachmentReason.Vetoed;
            Status = AttachmentStatus.Ending;
            return forced ? AttachmentReason.Forced : AttachmentReason.Voluntary;
        }
    }

    [Fact]
    public void ExactExpiredReceiptCompletesExitButUnavailableQueryKeepsTheHold()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var pending = seats.Board(binding);
        Step(seats);
        var attachment = binding.Attachment!;
        attachment.Status = AttachmentStatus.Active;
        Step(seats);
        seats.End(pending.Id, 0, forced: true);

        attachment.Status = AttachmentStatus.Refused;
        attachment.Reason = AttachmentReason.CapabilityLost;
        binding.OwnerAlive = false;
        Step(seats);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(pending.Id, 5).Status);
        Assert.DoesNotContain("hold", binding.Trace);

        attachment.Reason = AttachmentReason.Stale;
        Step(seats);
        Assert.Equal(RideStatus.Ended, seats.Inspect(pending.Id, 5).Status);
        Assert.Equal(["lease", "force", "hold"], binding.Trace);
        Assert.True(seats.Idle);
    }

    private sealed class Binding(uint rider = 16, ulong owner = 5, uint body = 8000, ulong world = 2, uint generation = 12) : IRideBinding
    {
        public RideCandidate Candidate { get; } = new(world, new(body), generation, new(rider), owner, "fixture");
        public RideReason Reason { get; set; }
        public RideAuthority Authority { get; set; } = RideAuthority.Ready;
        public bool LoanLease { get; set; } = true;
        public bool CanHold { get; set; } = true;
        public bool ActionsInstalled { get; set; } = true;
        public bool OwnerAlive { get; set; } = true;
        public ControlLeaseId ControlLease { get; set; } = new(41);
        public RideReason AttachmentFailure { get; set; }
        public FixtureAttachment? Attachment { get; set; }
        public RideReason DriveFailure { get; set; }
        public List<string> Trace { get; } = [];
        public Action? DuringAttach { get; set; }
        public int Drives { get; private set; }
        public bool SameRider(IRideBinding other) => other.Candidate.Rider == Candidate.Rider;
        public RideReason Validate(bool checkRange) => Reason;
        public IDisposable? Lease() => LoanLease ? new Tracked(() => Trace.Add("lease")) : null;
        public IRideActionHold? HoldActions() => CanHold ? new HoldBinding(this) : null;
        public IRideAttachment? Attach(out RideReason reason)
        {
            DuringAttach?.Invoke();
            reason = AttachmentFailure;
            return reason == RideReason.None ? Attachment = new(Trace) : null;
        }
        public RideReason Drive()
        {
            Drives++;
            return DriveFailure;
        }
    }

    [Fact]
    public void OperatorSequenceDiffersWhenNativeWorldAndGenerationRepeat()
    {
        var original = new RideSeatCoordinator().Board(new Binding()).Id;
        var replacement = new RideSeatCoordinator().Board(new Binding()).Id;
        Assert.NotEqual(original, replacement);
        Assert.True(original.Sequence >= (1UL << 32));
    }

    [Fact]
    public void GaitLeaseRequiresTheOwnedActiveRideAndItsCurrentWorld()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var id = seats.Board(binding).Id;
        Assert.Null(seats.ActiveGaitLease(id, 5, 2));
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);

        Assert.Equal(binding.ControlLease, seats.ActiveGaitLease(id, 5, 2));
        Assert.Null(seats.ActiveGaitLease(id, 6, 2));
        Assert.Null(seats.ActiveGaitLease(id, 5, 3));
        Assert.Null(seats.ActiveGaitLease(id with { BodyGeneration = id.BodyGeneration + 1 }, 5, 2));
        binding.ActionsInstalled = false;
        Assert.Null(seats.ActiveGaitLease(id, 5, 2));
        binding.ActionsInstalled = true;
        binding.Attachment.Status = AttachmentStatus.Ending;
        Assert.Null(seats.ActiveGaitLease(id, 5, 2));
        binding.Attachment.Status = AttachmentStatus.Active;
        binding.OwnerAlive = false;
        Assert.Null(seats.ActiveGaitLease(id, 5, 2));
    }

    [Fact]
    public void GaitLeaseCannotOpenAnExitingOrReplacedSeat()
    {
        var seats = new RideSeatCoordinator();
        var original = new Binding();
        var oldId = seats.Board(original).Id;
        Step(seats);
        original.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(original.ControlLease, seats.ActiveGaitLease(oldId, 5, 2));

        Assert.Equal(RideStatus.Exiting, seats.End(oldId, 5).Status);
        Assert.Null(seats.ActiveGaitLease(oldId, 5, 2));
        original.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(RideStatus.Ended, seats.Inspect(oldId, 5).Status);
        Assert.Null(seats.ActiveGaitLease(oldId, 5, 2));

        var replacement = new Binding { ControlLease = new(42) };
        var newId = seats.Board(replacement).Id;
        Step(seats);
        replacement.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.NotEqual(oldId.Sequence, newId.Sequence);
        Assert.Null(seats.ActiveGaitLease(oldId, 5, 2));
        Assert.Equal(replacement.ControlLease, seats.ActiveGaitLease(newId, 5, 2));
    }

    [Theory]
    [InlineData(AttachmentStatus.Pending, 0)]
    [InlineData(AttachmentStatus.Active, 1)]
    public void BoardWaitsForConfirmedActionsAndForcesExitIfConfirmationIsLost(AttachmentStatus phase, int drives)
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding { ActionsInstalled = false };
        var pending = seats.Board(binding);
        Step(seats);
        Assert.Equal(RideStatus.Boarding, seats.Inspect(pending.Id, 5).Status);
        Assert.Null(binding.Attachment);
        Assert.Equal(0, binding.Drives);

        binding.ActionsInstalled = true;
        Step(seats);
        binding.Attachment!.Status = phase;
        Step(seats);
        Assert.Equal(phase == AttachmentStatus.Active ? RideStatus.Active : RideStatus.Boarding, seats.Inspect(pending.Id, 5).Status);
        binding.ActionsInstalled = false;
        Step(seats);
        Assert.Equal(drives, binding.Drives);
        Assert.Equal(RideReason.ActionsUnavailable, seats.Inspect(pending.Id, 5).Reason);
        Assert.Equal(["lease", "force"], binding.Trace);
        binding.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(["lease", "force", "hold"], binding.Trace);
    }

    [Fact]
    public void LosingConfirmationInsideAttachForcesTeardownInTheSameStep()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var pending = seats.Board(binding);
        binding.DuringAttach = () => binding.ActionsInstalled = false;
        Step(seats);
        Assert.Equal(RideReason.ActionsUnavailable, seats.Inspect(pending.Id, 5).Reason);
        Assert.Equal(["lease", "force"], binding.Trace);
        Assert.Equal(0, binding.Drives);
    }

    [Theory]
    [InlineData(RideReason.TimedOut)]
    [InlineData(RideReason.Disconnected)]
    public void UnconfirmedActionsReleaseTheHoldAndLeaseWithoutAttaching(RideReason failure)
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding { ActionsInstalled = false };
        var pending = seats.Board(binding);
        Step(seats);
        if (failure == RideReason.Disconnected) binding.Reason = failure;
        Step(seats, 2.1);
        Assert.True(seats.Idle);
        Assert.Null(binding.Attachment);
        Assert.Equal(failure, seats.Inspect(pending.Id, 5).Reason);
        Assert.Equal(["lease", "hold"], binding.Trace);
    }

    [Fact]
    public void FirstDriveRefusalRollsBackTheConfirmedAttachmentBeforeActivation()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding { DriveFailure = RideReason.Unavailable };
        var first = seats.Board(binding);
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(first.Id, 5).Status);
        Assert.Equal(["lease", "force"], binding.Trace);
        binding.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(RideReason.Unavailable, seats.Inspect(first.Id, 5).Reason);
        Assert.Equal("hold", binding.Trace[^1]);
    }

    [Fact]
    public void ReserveBeforeTheLeaseAndOnlyPublishAfterTheAttach()
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding { Authority = RideAuthority.Waiting };
        var r = seats.Board(a);
        Assert.Equal(RideStatus.Boarding, r.Status);
        Assert.Equal(r.Id, seats.Board(new Binding()).Id);
        Assert.Equal(RideReason.SeatBusy, seats.Board(new Binding(rider: 15)).Reason);
        Assert.Equal(RideReason.RiderBusy, seats.Board(new Binding(body: 8001)).Reason);
        Step(seats);
        Assert.Null(a.Attachment);
        a.Authority = RideAuthority.Ready;
        Step(seats);
        Assert.NotNull(a.Attachment);
        Assert.Equal(0, a.Drives);
        a.Attachment.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(RideStatus.Active, seats.Inspect(r.Id, 5).Status);
        Assert.Equal(1, a.Drives);
    }

    [Theory]
    [InlineData(RideReason.AuthorityLost)]
    [InlineData(RideReason.ActionsUnavailable)]
    [InlineData(RideReason.ProtectionUnavailable)]
    [InlineData(RideReason.AttachmentRefused)]
    public void FailureAtEachAcquisitionUnwindsTheResourcesAlreadyAcquired(RideReason failure)
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding
        {
            LoanLease = failure != RideReason.AuthorityLost,
            CanHold = failure != RideReason.ActionsUnavailable,
            AttachmentFailure = failure,
        };
        var r = seats.Board(a);
        Step(seats);
        Assert.True(seats.Idle);
        Assert.Equal(failure, r.Status == RideStatus.Refused ? r.Reason : seats.Inspect(r.Id, 5).Reason);
        Assert.Equal(failure switch
        {
            RideReason.AuthorityLost => Array.Empty<string>(),
            RideReason.ActionsUnavailable => ["lease"],
            _ => ["lease", "hold"],
        }, a.Trace);
        Assert.Equal(0, a.Drives);
        Assert.Equal(RideStatus.Boarding, seats.Board(new Binding()).Status);
    }

    [Theory]
    [InlineData(RideReason.OutOfRange)]
    [InlineData(RideReason.Disconnected)]
    [InlineData(RideReason.Ineligible)]
    [InlineData(RideReason.Stale)]
    public void AChangeBeforeCommitEndsWithoutPublishingActive(RideReason change)
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding();
        var r = seats.Board(a);
        Step(seats);
        a.Attachment!.Status = AttachmentStatus.Active;
        a.Reason = change;
        Step(seats);
        Assert.Equal(new[] { "lease", "force" }, a.Trace);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(r.Id, 5).Status);
        Assert.Equal(0, a.Drives);
        a.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(change, seats.Inspect(r.Id, 5).Reason);
        Assert.Equal("hold", a.Trace[^1]);
    }

    [Fact]
    public void ForcedExitBypassesAVetoAndOldIdCannotAffectItsReplacement()
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding();
        var r = seats.Board(a);
        Step(seats);
        a.Attachment!.Status = AttachmentStatus.Active;
        a.Attachment.Veto = true;
        Step(seats);
        Assert.Equal(RideReason.Stale, seats.End(r.Id, 7).Reason);
        Assert.Equal(RideReason.AttachmentRefused, seats.End(r.Id, 5).Reason);
        Assert.Equal(RideStatus.Active, seats.Inspect(r.Id, 5).Status);
        Assert.Equal(RideStatus.Exiting, seats.End(r.Id, 0, forced: true).Status);
        Assert.Equal(new[] { "voluntary", "lease", "force" }, a.Trace);
        a.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        var replacement = seats.Board(new Binding());
        Assert.NotEqual(r.Id, replacement.Id);
        Assert.Equal(RideStatus.Ended, seats.End(r.Id, 0, forced: true).Status);
        Assert.Equal(RideStatus.Boarding, seats.Inspect(replacement.Id, 5).Status);
    }

    [Fact]
    public void ExitReenteredDuringAnAttachStillRollsBackItsResult()
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding();
        var pending = seats.Board(a);
        a.DuringAttach = () => seats.End(pending.Id, 5);
        Step(seats);
        Assert.Equal(new[] { "lease", "force" }, a.Trace);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(pending.Id, 5).Status);
        Assert.Equal(0, a.Drives);
        a.Attachment!.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void PreemptionAndTimeoutRevokeTheLeaseBeforeTheNextDrive()
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding();
        var r = seats.Board(a);
        Step(seats);
        a.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        a.Authority = RideAuthority.Lost;
        Step(seats);
        Assert.Equal(1, a.Drives);
        Assert.Equal(RideReason.AuthorityLost, seats.Inspect(r.Id, 5).Reason);
        a.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        var waiter = new Binding { Authority = RideAuthority.Waiting };
        var waiting = seats.Board(waiter);
        Step(seats, 2.1);
        Assert.Equal(RideReason.TimedOut, seats.Inspect(waiting.Id, 5).Reason);
        Assert.Equal(["lease"], waiter.Trace);
    }

    [Fact]
    public void OperatorUsesTheRegisteredAdminPermission()
    {
        var seats = new RideSeatCoordinator();
        var first = new Binding(generation: 0);
        var r = seats.Board(first);
        Step(seats);
        first.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        using var command = RideSeats.RegisterOperatorCommand(seats);
        var guest = CommandSource.Remote("read-only", admin: false);
        Assert.True(Commands.Execute(guest, $"rides end {r.Id}").Denied);
        Assert.Equal(RideStatus.Active, seats.Inspect(r.Id, 5).Status);
        Assert.Contains(Commands.Execute(CommandSource.Console, "rides list").Output,
            line => line.StartsWith(r.Id.ToString() + " ", StringComparison.Ordinal));

        Assert.Equal(RideStatus.Exiting, seats.End(r.Id, 5).Status);
        first.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        var replacement = seats.Board(new Binding(generation: 0));
        Assert.True(Commands.Execute(CommandSource.Console, $"rides end {r.Id}").Ok);
        Assert.Equal(RideStatus.Ended, seats.Inspect(r.Id, 5).Status);
        Assert.True(Commands.Execute(CommandSource.Console, $"rides end {r.Id}").Ok);
        Assert.Equal(RideStatus.Boarding, seats.Inspect(replacement.Id, 5).Status);
        Assert.True(Commands.Execute(CommandSource.Console, $"rides end {replacement.Id}").Ok);
        Assert.Equal(RideReason.Forced, seats.Inspect(replacement.Id, 5).Reason);
    }

    [Fact]
    public void OwnerUnloadForceEndsEvenWithAnAttachedRider()
    {
        var seats = new RideSeatCoordinator();
        var a = new Binding();
        var r = seats.Board(a);
        Step(seats);
        a.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        seats.EndOwner(5, error => throw error);
        Assert.Equal(RideReason.OwnerUnloaded, seats.Inspect(r.Id, 5).Reason);
        Assert.Equal(new[] { "lease", "force" }, a.Trace);
        a.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.True(seats.Idle);
        Assert.Equal("hold", a.Trace[^1]);
    }
}

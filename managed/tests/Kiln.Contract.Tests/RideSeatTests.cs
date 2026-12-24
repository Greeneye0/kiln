// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln.Contract.Tests;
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
        // Any admitted rider: a real player (since 0.2.0-dev.33.21) or a lab bot.
        Assert.Equal(RideReason.None, RideSeats.ValidateFrame(point, RideSeats.RiderSource.Player));
        Assert.Equal(RideReason.None, RideSeats.ValidateFrame(point, RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFrame(point with { InheritScale = true }, RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFrame(point with { InheritScale = true }, RideSeats.RiderSource.Player));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFrame(point with { Target = AttachmentTarget.Point(36) }, RideSeats.RiderSource.Player));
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
        public AttachmentReason? VoluntaryEndRefusal { get; set; }
        public AttachmentReason End(bool forced)
        {
            trace.Add(forced ? "force" : "voluntary");
            if (Status == AttachmentStatus.Refused) return Reason;
            if (!forced && VoluntaryEndRefusal is { } refusal) return refusal;
            if (!forced && Veto) return AttachmentReason.Vetoed;
            Status = AttachmentStatus.Ending;
            return forced ? AttachmentReason.Forced : AttachmentReason.Voluntary;
        }
    }

    // kiln.pets asks which body an owner rides: only a seated rider has one
    [Fact]
    public void OnlyASeatedRiderHasAMountBody()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var pending = seats.Board(binding);
        Step(seats);
        Assert.Null(seats.BodyOf(new EntityId(16)));
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(new EntityId(8000), seats.BodyOf(new EntityId(16)));
        Assert.Null(seats.BodyOf(new EntityId(17)));
        seats.End(pending.Id, 0, forced: true);
        Assert.Null(seats.BodyOf(new EntityId(16)));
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
        public int ValidateCalls { get; private set; }
        public bool SameRider(IRideBinding other) => other.Candidate.Rider == Candidate.Rider;
        public RideReason Validate(bool checkRange)
        {
            ValidateCalls++;
            return Reason;
        }
        public IDisposable? Lease() => LoanLease ? new Tracked(() => Trace.Add("lease")) : null;
        public IRideActionHold? HoldActions() => CanHold ? new HoldBinding(this) : null;
        public IRideAttachment? Attach(out RideReason reason)
        {
            DuringAttach?.Invoke();
            reason = AttachmentFailure;
            return reason == RideReason.None ? Attachment = new(Trace) : null;
        }
        public double LastDriveSeconds { get; private set; }
        public RideReason Drive(double seconds)
        {
            Drives++;
            LastDriveSeconds = seconds;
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
        binding.Authority = RideAuthority.Lost;
        Assert.Null(seats.ActiveGaitLease(id, 5, 2));
        binding.Authority = RideAuthority.Ready;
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

    private static PlayerInputSample Input(Vector2 move, Vector3? look = null, ulong step = 1,
        PlayerInputButtons held = PlayerInputButtons.None, PlayerInputButtons pressed = PlayerInputButtons.None,
        PlayerInputStatus status = PlayerInputStatus.Fresh,
        PlayerInputFields fields = PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump | PlayerInputFields.Sprint) =>
        new(status, PlayerInputSource.Replicated, fields, step, step, move, look ?? Vector3.UnitZ, held, pressed, PlayerInputButtons.None);

    private static float HeadingYawDeg(Vector2 heading) => MathF.Atan2(heading.X, heading.Y) * 180f / MathF.PI;

    [Fact]
    public void HeadingFromRotationPreservesMountOrientationAcrossAllCardinals()
    {
        var north = RideSeats.RideSteering.HeadingFromRotation(Quaternion.Identity);
        Assert.Equal(0f, north.X, 4);
        Assert.Equal(1f, north.Y, 4);

        var east = RideSeats.RideSteering.HeadingFromRotation(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f));
        Assert.Equal(1f, east.X, 4);
        Assert.Equal(0f, east.Y, 4);

        var south = RideSeats.RideSteering.HeadingFromRotation(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI));
        Assert.Equal(0f, south.X, 4);
        Assert.Equal(-1f, south.Y, 4);

        var west = RideSeats.RideSteering.HeadingFromRotation(Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2f));
        Assert.Equal(-1f, west.X, 4);
        Assert.Equal(0f, west.Y, 4);

        // Degenerate or non-finite rotations fall back cleanly to North (+Z).
        Assert.Equal(Vector2.UnitY, RideSeats.RideSteering.HeadingFromRotation(default));
        Assert.Equal(Vector2.UnitY, RideSeats.RideSteering.HeadingFromRotation(new Quaternion(float.NaN, 0, 0, 1)));
    }

    [Fact]
    public void FreeLookCameraNeverTurnsOrSteersTheHorse()
    {
        var steering = new RideSeats.RideSteering();
        var initial = Vector2.Normalize(new Vector2(0.6f, -0.8f));
        steering.ResetHeading(initial);

        // Sweeping camera across full 360 degrees while idle, trotting, galloping, and reversing never changes heading.
        var looks = new[]
        {
            new Vector3(1, 0, 0), new Vector3(0, 0, -1), new Vector3(-1, 0, 0),
            new Vector3(0.5f, 0.5f, 0.7f), new Vector3(-0.8f, -0.2f, -0.5f),
        };
        ulong step = 1;
        foreach (var look in looks)
        {
            var idle = steering.Step(Input(Vector2.Zero, look, step++), 1.0 / 60.0);
            Assert.Equal(Vector2.Zero, idle.Move);
            Assert.Equal(initial.X, idle.Look.X, 5);
            Assert.Equal(initial.Y, idle.Look.Y, 5);

            var trot = steering.Step(Input(Vector2.UnitY, look, step++), 1.0 / 60.0);
            Assert.Equal(GroundGait.Run, trot.Gait);
            Assert.Equal(initial.X, trot.Look.X, 5);
            Assert.Equal(initial.Y, trot.Look.Y, 5);
            Assert.Equal(initial.X, trot.Move.X, 5);
            Assert.Equal(initial.Y, trot.Move.Y, 5);

            var gallop = steering.Step(Input(Vector2.UnitY, look, step++, held: PlayerInputButtons.Sprint), 1.0 / 60.0);
            Assert.Equal(GroundGait.Sprint, gallop.Gait);
            Assert.Equal(initial.X, gallop.Look.X, 5);
            Assert.Equal(initial.Y, gallop.Look.Y, 5);
        }
    }

    [Fact]
    public void AdStandingTurnsSmoothlyInPlaceWithWeightedAccelerationAndDeceleration()
    {
        var steering = new RideSeats.RideSteering();
        const double dt = 1.0 / 60.0;
        ulong step = 1;

        // First tick of D accelerates smoothly (weighted, not instant 115 deg/s snap) and moves zero horizontally.
        var first = steering.Step(Input(Vector2.UnitX, Vector3.UnitZ, step++), dt);
        Assert.Equal(Vector2.Zero, first.Move);
        Assert.InRange(steering.AngularVelocityDegreesPerSecond, 5f, 20f);
        Assert.True(first.Look.X > 0f, "Pressing D from North (+Z) turns clockwise toward East (+X).");

        // Holding D ramps smoothly to StandingTurnDegPerSec (~115 deg/s) while keeping Move == Vector2.Zero.
        GroundDriveCommand latest = first;
        for (var i = 0; i < 30; i++)
            latest = steering.Step(Input(Vector2.UnitX, -Vector3.UnitZ, step++), dt);
        Assert.Equal(Vector2.Zero, latest.Move);
        Assert.Equal(RideSeats.RideSteering.StandingTurnDegPerSec, steering.AngularVelocityDegreesPerSecond, 2);
        var yawAfterRight = HeadingYawDeg(latest.Look);
        Assert.True(yawAfterRight > 35f && yawAfterRight < 65f);

        // Releasing D decelerates smoothly instead of stopping in one frame, then settles cleanly at zero.
        var afterRelease1 = steering.Step(Input(Vector2.Zero, Vector3.UnitZ, step++), dt);
        Assert.Equal(Vector2.Zero, afterRelease1.Move);
        Assert.InRange(steering.AngularVelocityDegreesPerSecond, 80f, 114f);
        for (var i = 0; i < 20; i++)
            _ = steering.Step(Input(Vector2.Zero, Vector3.UnitZ, step++), dt);
        Assert.Equal(0f, steering.AngularVelocityDegreesPerSecond, 4);

        // Pressing A turns counter-clockwise (decreasing yaw toward West/-X).
        steering.ResetHeading(Vector2.UnitY);
        for (var i = 0; i < 30; i++)
            latest = steering.Step(Input(-Vector2.UnitX, Vector3.UnitZ, step++), dt);
        Assert.Equal(Vector2.Zero, latest.Move);
        Assert.Equal(-RideSeats.RideSteering.StandingTurnDegPerSec, steering.AngularVelocityDegreesPerSecond, 2);
        Assert.True(latest.Look.X < 0f, "Pressing A from North (+Z) turns counter-clockwise toward West (-X).");
    }

    [Fact]
    public void SpeedScaledTurningWidensSmoothlyFromStandingToTrotToGallopArc()
    {
        Assert.Equal(115f, RideSeats.RideSteering.MaxTurnRateDegPerSec(0f), 3);
        Assert.Equal(105f, RideSeats.RideSteering.MaxTurnRateDegPerSec(7.5f), 3);
        Assert.Equal(70f, RideSeats.RideSteering.MaxTurnRateDegPerSec(12.0f), 3);
        Assert.InRange(RideSeats.RideSteering.MaxTurnRateDegPerSec(9.75f), 85f, 90f);

        const double dt = 1.0 / 60.0;
        var diagRight = Vector2.Normalize(new Vector2(1f, 1f)); // Keyboard W+D on unit-clamped stick.
        ulong step = 1;

        // Trot + D settles at ~105 deg/s with full unit forward move along heading (no speed drop on diagonal input).
        var trot = new RideSeats.RideSteering();
        GroundDriveCommand trotCmd = default;
        for (var i = 0; i < 60; i++)
            trotCmd = trot.Step(Input(diagRight, Vector3.UnitZ, step++), dt, measuredHorizontalSpeed: 7.5f);
        Assert.Equal(GroundGait.Run, trotCmd.Gait);
        Assert.Equal(105f, trot.AngularVelocityDegreesPerSecond, 1);
        Assert.Equal(1f, trotCmd.Move.Length(), 4);
        Assert.Equal(1f, Vector2.Dot(trotCmd.Move, trotCmd.Look), 4);

        // Gallop + D widens smoothly into a sweeping ~70 deg/s cavalry arc with full forward traction.
        var gallop = new RideSeats.RideSteering();
        GroundDriveCommand gallopCmd = default;
        for (var i = 0; i < 90; i++)
            gallopCmd = gallop.Step(Input(diagRight, Vector3.UnitZ, step++, held: PlayerInputButtons.Sprint), dt,
                measuredHorizontalSpeed: 12.0f);
        Assert.Equal(GroundGait.Sprint, gallopCmd.Gait);
        Assert.Equal(70f, gallop.AngularVelocityDegreesPerSecond, 1);
        Assert.Equal(1f, gallopCmd.Move.Length(), 4);
        Assert.Equal(1f, Vector2.Dot(gallopCmd.Move, gallopCmd.Look), 4);
        Assert.True(trot.AngularVelocityDegreesPerSecond > gallop.AngularVelocityDegreesPerSecond);
    }

    [Fact]
    public void StrafeModeDrivesPureLateralWalkWithoutTurningAndGallopOverridesForMountedArchery()
    {
        var steering = new RideSeats.RideSteering();
        steering.ResetHeading(Vector2.UnitY);
        const double dt = 1.0 / 60.0;

        // Aiming/blocking + D drives pure right (+X) lateral movement at Walk while keeping heading North (+Z).
        var rightStrafe = steering.Step(Input(Vector2.UnitX, -Vector3.UnitX, step: 1), dt, strafeMode: true);
        Assert.Equal(GroundGait.Walk, rightStrafe.Gait);
        Assert.Equal(Vector2.UnitY, rightStrafe.Look);
        Assert.Equal(1f, rightStrafe.Move.X, 4);
        Assert.Equal(0f, rightStrafe.Move.Y, 4);

        // Aiming/blocking + A drives pure left (-X) lateral movement at Walk while keeping heading North (+Z).
        var leftStrafe = steering.Step(Input(-Vector2.UnitX, Vector3.UnitX, step: 2), dt, strafeMode: true);
        Assert.Equal(GroundGait.Walk, leftStrafe.Gait);
        Assert.Equal(Vector2.UnitY, leftStrafe.Look);
        Assert.Equal(-1f, leftStrafe.Move.X, 4);
        Assert.Equal(0f, leftStrafe.Move.Y, 4);

        // Aiming + W + Shift + D stays in gallop arc steering instead of dropping into a sideways walk.
        var diagRight = Vector2.Normalize(new Vector2(1f, 1f));
        var gallopAim = steering.Step(Input(diagRight, Vector3.UnitZ, step: 3, held: PlayerInputButtons.Sprint), dt,
            strafeMode: true, measuredHorizontalSpeed: 12.0f);
        Assert.Equal(GroundGait.Sprint, gallopAim.Gait);
        Assert.True(steering.AngularVelocityDegreesPerSecond > 0f);
        Assert.Equal(1f, Vector2.Dot(Vector2.Normalize(gallopAim.Move), gallopAim.Look), 4);
    }

    [Fact]
    public void ReverseWalkPaceJumpDeduplicationAndStaleInputBehaveCleanly()
    {
        var steering = new RideSeats.RideSteering();
        steering.ResetHeading(Vector2.UnitX); // Facing East (+X)
        const double dt = 1.0 / 60.0;

        // S backs up along -heading (-X) at Walk gait.
        var reverse = steering.Step(Input(-Vector2.UnitY, Vector3.UnitZ, step: 1), dt);
        Assert.Equal(GroundGait.Walk, reverse.Gait);
        Assert.Equal(-1f, reverse.Move.X, 4);
        Assert.Equal(0f, reverse.Move.Y, 4);
        Assert.Equal(Vector2.UnitX, reverse.Look);

        // Walk pace + W uses Walk gait; with steering adds subtle lateral lead into walk.blend.
        var walkStraight = steering.Step(Input(Vector2.UnitY, Vector3.UnitZ, step: 2), dt, walkPace: true);
        Assert.Equal(GroundGait.Walk, walkStraight.Gait);
        Assert.Equal(1f, walkStraight.Move.X, 4);
        Assert.Equal(0f, walkStraight.Move.Y, 4);

        var walkTurn = steering.Step(Input(Vector2.Normalize(new Vector2(1f, 1f)), Vector3.UnitZ, step: 3), dt, walkPace: true);
        Assert.Equal(GroundGait.Walk, walkTurn.Gait);
        var right = new Vector2(walkTurn.Look.Y, -walkTurn.Look.X);
        Assert.True(Vector2.Dot(walkTurn.Move, walkTurn.Look) > 0.8f);
        Assert.True(Vector2.Dot(walkTurn.Move, right) > 0.2f);

        // Jump edge fires once per SampleStep.
        var jump1 = steering.Step(Input(Vector2.UnitY, step: 4, pressed: PlayerInputButtons.Jump), dt);
        var jump2 = steering.Step(Input(Vector2.UnitY, step: 4, pressed: PlayerInputButtons.Jump), dt);
        Assert.True(jump1.Jump);
        Assert.False(jump2.Jump);

        // Stale input stops movement and angular velocity while holding heading steady.
        var headingBeforeStale = steering.Heading;
        var stale = steering.Step(Input(Vector2.UnitX, step: 5, status: PlayerInputStatus.Stale), dt);
        Assert.Equal(Vector2.Zero, stale.Move);
        Assert.Equal(headingBeforeStale, stale.Look);
        Assert.Equal(0f, steering.AngularVelocityDegreesPerSecond);
    }

    [Fact]
    public void RangedAimKeepsTrotAndGallopSteeringOnForwardInputAndStrafesOnPureLateral()
    {
        var steering = new RideSeats.RideSteering();
        steering.ResetHeading(Vector2.UnitY); // North (+Z)
        const double dt = 1.0 / 60.0;
        var diagRight = Vector2.Normalize(new Vector2(1f, 1f));
        var diagLeft = Vector2.Normalize(new Vector2(-1f, 1f));
        var diagBackLeft = Vector2.Normalize(new Vector2(-1f, -1f));
        ulong step = 1;

        // Drawing a bow or charging a staff while trotting forward (W) keeps trot gait.
        var aimTrotStraight = steering.Step(Input(Vector2.UnitY, step: step++), dt, rangedAim: true, measuredHorizontalSpeed: 7.5f);
        Assert.Equal(GroundGait.Run, aimTrotStraight.Gait);
        Assert.Equal(Vector2.UnitY, aimTrotStraight.Look);

        // Steering while aiming at trot (W+D) keeps trotting and turns smoothly instead of slamming brakes to Walk.
        GroundDriveCommand aimTrotRight = default;
        for (var i = 0; i < 15; i++)
            aimTrotRight = steering.Step(Input(diagRight, step: step++), dt, rangedAim: true, measuredHorizontalSpeed: 7.5f);
        Assert.Equal(GroundGait.Run, aimTrotRight.Gait);
        Assert.True(steering.AngularVelocityDegreesPerSecond > 40f);
        Assert.Equal(1f, Vector2.Dot(Vector2.Normalize(aimTrotRight.Move), aimTrotRight.Look), 4);

        // Aiming + W+A also keeps trotting and turns left (negative angular velocity).
        steering.ResetHeading(Vector2.UnitY);
        GroundDriveCommand aimTrotLeft = default;
        for (var i = 0; i < 15; i++)
            aimTrotLeft = steering.Step(Input(diagLeft, step: step++), dt, rangedAim: true, measuredHorizontalSpeed: 7.5f);
        Assert.Equal(GroundGait.Run, aimTrotLeft.Gait);
        Assert.True(steering.AngularVelocityDegreesPerSecond < -40f);
        Assert.Equal(1f, Vector2.Dot(Vector2.Normalize(aimTrotLeft.Move), aimTrotLeft.Look), 4);

        // Aiming + Shift + W+D gallops along a smooth arc.
        steering.ResetHeading(Vector2.UnitY);
        var aimGallop = steering.Step(Input(diagRight, step: step++, held: PlayerInputButtons.Sprint), dt,
            rangedAim: true, measuredHorizontalSpeed: 12.0f);
        Assert.Equal(GroundGait.Sprint, aimGallop.Gait);
        Assert.True(steering.AngularVelocityDegreesPerSecond > 0f);

        // Pure A/D while aiming strafes laterally at Walk with heading locked.
        steering.ResetHeading(Vector2.UnitY);
        var aimStrafeRight = steering.Step(Input(Vector2.UnitX, step: step++), dt, rangedAim: true);
        Assert.Equal(GroundGait.Walk, aimStrafeRight.Gait);
        Assert.Equal(Vector2.UnitY, aimStrafeRight.Look);
        Assert.Equal(1f, aimStrafeRight.Move.X, 4);
        Assert.Equal(0f, aimStrafeRight.Move.Y, 4);

        var aimStrafeLeft = steering.Step(Input(-Vector2.UnitX, step: step++), dt, rangedAim: true);
        Assert.Equal(GroundGait.Walk, aimStrafeLeft.Gait);
        Assert.Equal(Vector2.UnitY, aimStrafeLeft.Look);
        Assert.Equal(-1f, aimStrafeLeft.Move.X, 4);
        Assert.Equal(0f, aimStrafeLeft.Move.Y, 4);

        // Slight analog-stick upward slop while pushing right during ranged aim still strafes cleanly without spinning.
        var sloppyStickRight = steering.Step(Input(new Vector2(0.98f, 0.15f), step: step++), dt, rangedAim: true);
        Assert.Equal(GroundGait.Walk, sloppyStickRight.Gait);
        Assert.Equal(Vector2.UnitY, sloppyStickRight.Look);
        Assert.True(sloppyStickRight.Move.X > 0.9f);

        // Aiming with walk pace or backing up + A/D also strafes at Walk without turning the horse off target.
        var aimWalkDiag = steering.Step(Input(diagRight, step: step++), dt, walkPace: true, rangedAim: true);
        Assert.Equal(GroundGait.Walk, aimWalkDiag.Gait);
        Assert.Equal(Vector2.UnitY, aimWalkDiag.Look);
        Assert.True(aimWalkDiag.Move.X > 0.6f && aimWalkDiag.Move.Y > 0.6f);

        var aimBackLeft = steering.Step(Input(diagBackLeft, step: step++), dt, rangedAim: true);
        Assert.Equal(GroundGait.Walk, aimBackLeft.Gait);
        Assert.Equal(Vector2.UnitY, aimBackLeft.Look);
        Assert.True(aimBackLeft.Move.X < -0.6f && aimBackLeft.Move.Y < -0.6f);
    }

    [Fact]
    public void GroundLocalProjectionAndTurnHandednessAgreeAcrossAllCompassQuadrants()
    {
        // Mirrors native ground.h:84 (left-handed: +X right, +Z forward):
        // local.x = world.x * look.z - world.z * look.x; local.z = world.x * look.x + world.z * look.z
        static Vector2 ToLocal(Vector2 world, Vector2 look) =>
            new(world.X * look.Y - world.Y * look.X, world.X * look.X + world.Y * look.Y);

        var headings = new[]
        {
            Vector2.UnitY,                               // North (+Z)
            Vector2.UnitX,                               // East  (+X)
            -Vector2.UnitY,                              // South (-Z)
            -Vector2.UnitX,                              // West  (-X)
            Vector2.Normalize(new Vector2(1f, 1f)),      // NE
        };

        const double dt = 1.0 / 60.0;
        ulong step = 1;
        foreach (var h in headings)
        {
            var steering = new RideSeats.RideSteering();
            steering.ResetHeading(h);

            // Strafe D -> local (+1, 0) => moveDirection +90 (strafe_right).
            var rightCmd = steering.Step(Input(Vector2.UnitX, step: step++), dt, strafeMode: true);
            var rightLocal = ToLocal(rightCmd.Move, rightCmd.Look);
            Assert.Equal(1f, rightLocal.X, 4);
            Assert.Equal(0f, rightLocal.Y, 4);

            // Strafe A -> local (-1, 0) => moveDirection -90 (strafe_left).
            var leftCmd = steering.Step(Input(-Vector2.UnitX, step: step++), dt, strafeMode: true);
            var leftLocal = ToLocal(leftCmd.Move, leftCmd.Look);
            Assert.Equal(-1f, leftLocal.X, 4);
            Assert.Equal(0f, leftLocal.Y, 4);

            // Turning D rotates CW from above (positive cross-step toward right = (h.Y, -h.X)).
            var rightAxis = new Vector2(h.Y, -h.X);
            steering.ResetHeading(h);
            var turnRight = steering.Step(Input(Vector2.UnitX, step: step++), dt);
            Assert.True(Vector2.Dot(turnRight.Look, rightAxis) > 0f);

            // Turning A rotates CCW from above (toward -right).
            steering.ResetHeading(h);
            var turnLeft = steering.Step(Input(-Vector2.UnitX, step: step++), dt);
            Assert.True(Vector2.Dot(turnLeft.Look, rightAxis) < 0f);
        }
    }

    [Fact]
    public void EdgeCasesClampTimeStepsHandleReverseThresholdWalkSprintOverrideAndMissingLookField()
    {
        var steering = new RideSeats.RideSteering();
        steering.ResetHeading(Vector2.UnitY);
        const double dt = 1.0 / 60.0;
        ulong step = 1;

        // Zero, negative, NaN and infinite dt must produce finite output and zero heading drift.
        foreach (var badDt in new[] { 0.0, -0.05, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var cmd = steering.Step(Input(Vector2.UnitX, step: step++), badDt);
            Assert.Equal(Vector2.UnitY, cmd.Look);
            Assert.True(float.IsFinite(cmd.Move.X) && float.IsFinite(cmd.Move.Y));
            Assert.Equal(0f, steering.AngularVelocityDegreesPerSecond);
        }

        // Huge frame hitch (5 s) is clamped to 0.25 s so heading never snaps wildly.
        var hitch = steering.Step(Input(Vector2.UnitX, step: step++), 5.0);
        var hitchYaw = HeadingYawDeg(hitch.Look);
        Assert.InRange(hitchYaw, 1f, RideSeats.RideSteering.StandingTurnDegPerSec * 0.25f + 0.1f);

        // Reverse just outside deadzone (-0.08) with Sprint held must stay Walk with non-negative EffectiveSpeed.
        steering.ResetHeading(Vector2.UnitY);
        var slightReverse = steering.Step(Input(new Vector2(0f, -0.08f), step: step++, held: PlayerInputButtons.Sprint), dt);
        Assert.Equal(GroundGait.Walk, slightReverse.Gait);
        Assert.True(slightReverse.Move.Y < 0f);
        Assert.True(steering.EffectiveSpeed >= 0f);

        // Shift overrides walkPace toggle to gallop.
        var walkSprint = steering.Step(Input(Vector2.UnitY, step: step++, held: PlayerInputButtons.Sprint), dt, walkPace: true);
        Assert.Equal(GroundGait.Sprint, walkSprint.Gait);

        // Tank steering works without PlayerInputFields.Look and guards extreme overflow input vectors.
        var moveOnly = steering.Step(Input(Vector2.UnitY, step: step++, fields: PlayerInputFields.Move), dt);
        Assert.Equal(GroundGait.Run, moveOnly.Gait);
        Assert.Equal(1f, moveOnly.Move.Length(), 4);

        var overflow = steering.Step(Input(new Vector2(1e30f, 1e30f), step: step++), dt);
        Assert.True(float.IsFinite(overflow.Move.X) && float.IsFinite(overflow.Move.Y));
        Assert.Equal(Vector2.Zero, overflow.Move);

        // TryHeadingFromRotation rejects degenerate quaternions and extracts pitched cardinal headings cleanly.
        Assert.False(RideSeats.RideSteering.TryHeadingFromRotation(default, out _));
        Assert.False(RideSeats.RideSteering.TryHeadingFromRotation(new Quaternion(float.NaN, 0, 0, 1), out _));
        var pitchedWest = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2f) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.25f);
        Assert.True(RideSeats.RideSteering.TryHeadingFromRotation(pitchedWest, out var westHeading));
        Assert.Equal(-1f, westHeading.X, 4);
        Assert.Equal(0f, westHeading.Y, 4);
    }

    [Theory]
    [InlineData(AttachmentReason.ParentDied, RideReason.Stale)]
    [InlineData(AttachmentReason.ParentGone, RideReason.Stale)]
    [InlineData(AttachmentReason.ChildDied, RideReason.Stale)]
    [InlineData(AttachmentReason.ChildGone, RideReason.Stale)]
    [InlineData(AttachmentReason.WorldEnded, RideReason.Stale)]
    [InlineData(AttachmentReason.Disconnected, RideReason.Disconnected)]
    [InlineData(AttachmentReason.OwnerUnloaded, RideReason.OwnerUnloaded)]
    [InlineData(AttachmentReason.GuardUnavailable, RideReason.ProtectionUnavailable)]
    [InlineData(AttachmentReason.CapabilityLost, RideReason.Unavailable)]
    public void TargetLossAndNativeTeardownPreserveExactRideReason(AttachmentReason nativeReason, RideReason expected)
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var ride = seats.Board(binding);
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(RideStatus.Active, seats.Inspect(ride.Id, 5).Status);

        binding.Attachment.Status = AttachmentStatus.Ending;
        binding.Attachment.Reason = nativeReason;
        Step(seats);
        var exiting = seats.Inspect(ride.Id, 5);
        Assert.Equal(RideStatus.Exiting, exiting.Status);
        Assert.Equal(expected, exiting.Reason);
        Assert.Contains("lease", binding.Trace);
        Assert.DoesNotContain("hold", binding.Trace);

        binding.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        var ended = seats.Inspect(ride.Id, 5);
        Assert.Equal(RideStatus.Ended, ended.Status);
        Assert.Equal(expected, ended.Reason);
        Assert.Contains("hold", binding.Trace);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void VoluntaryEndReportsAnUnavailableGuardAndClosesImmediatelyOnTargetLoss()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var ride = seats.Board(binding);
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);

        // A guard refusal reports ProtectionUnavailable until native teardown is observed.
        binding.Attachment.VoluntaryEndRefusal = AttachmentReason.GuardUnavailable;
        var refused = seats.End(ride.Id, 5);
        Assert.Equal(RideStatus.Active, refused.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, refused.Reason);
        Assert.Equal(RideStatus.Active, seats.Inspect(ride.Id, 5).Status);
        Assert.DoesNotContain("lease", binding.Trace);
        binding.Attachment.VoluntaryEndRefusal = null;

        // If native attachment already ended due to target loss before voluntary End, End closes immediately and preserves exact reason.
        binding.Attachment.Status = AttachmentStatus.Ended;
        binding.Attachment.Reason = AttachmentReason.ParentDied;
        var lost = seats.End(ride.Id, 5);
        Assert.Equal(RideStatus.Ended, lost.Status);
        Assert.Equal(RideReason.Stale, lost.Reason);
        Assert.Equal(["voluntary", "lease", "hold"], binding.Trace);
        Assert.True(seats.Idle);

        // If native End() itself observes mid-step target loss while Current was still Active, End forces teardown immediately.
        var midStep = new Binding();
        var ride2 = seats.Board(midStep);
        Step(seats);
        midStep.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        midStep.Attachment.VoluntaryEndRefusal = AttachmentReason.Disconnected;
        var midLost = seats.End(ride2.Id, 5);
        Assert.Equal(RideStatus.Exiting, midLost.Status);
        Assert.Equal(RideReason.Disconnected, midLost.Reason);
        Assert.Equal(["voluntary", "lease", "force"], midStep.Trace);
        midStep.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.True(seats.Idle);
        Assert.Equal("hold", midStep.Trace[^1]);
    }

    [Fact]
    public void ValidateOffsetIdleHeadingGuardSyncSampleStepAndForcedExitUpgradeBehaveCleanly()
    {
        // ValidateOffset accepts finite positions below 2^31 m (fixed-point world width) and unit quaternion within 0.001 (W12).
        Assert.True(RideSeats.ValidateOffset(new AttachmentOffset(new Vector3(0, 1.56f, 0), Quaternion.Identity)));
        Assert.True(RideSeats.ValidateOffset(new AttachmentOffset(new Vector3(2_000_000f, 0, 0), Quaternion.Identity)));
        Assert.False(RideSeats.ValidateOffset(new AttachmentOffset(new Vector3(float.NaN, 0, 0), Quaternion.Identity)));
        Assert.False(RideSeats.ValidateOffset(new AttachmentOffset(new Vector3(2_147_483_648f, 0, 0), Quaternion.Identity)));
        Assert.False(RideSeats.ValidateOffset(new AttachmentOffset(Vector3.Zero, default)));
        Assert.False(RideSeats.ValidateOffset(new AttachmentOffset(Vector3.Zero, new Quaternion(0, 0, 0, 2f))));

        // SyncSampleStep prevents pre-boarding Jump edge replay on the first mounted drive while allowing new jumps.
        var steering = new RideSeats.RideSteering();
        steering.SyncSampleStep(42);
        var staleJump = steering.Step(Input(Vector2.Zero, step: 42, pressed: PlayerInputButtons.Jump), 1.0 / 60.0);
        Assert.False(staleJump.Jump);
        var freshJump = steering.Step(Input(Vector2.Zero, step: 43, pressed: PlayerInputButtons.Jump), 1.0 / 60.0);
        Assert.True(freshJump.Jump);

        // SuppressUninitializedIdleLook avoids snapping an uninitialized mount to North while idle.
        var idle = new GroundDriveCommand(Vector2.Zero, Vector2.UnitY, GroundGait.Walk, false);
        Assert.Equal(Vector2.Zero, RideSeats.RideSteering.SuppressUninitializedIdleLook(idle, headingKnown: false, 0f).Look);
        Assert.Equal(Vector2.UnitY, RideSeats.RideSteering.SuppressUninitializedIdleLook(idle, headingKnown: true, 0f).Look);
        var turning = new GroundDriveCommand(Vector2.Zero, Vector2.UnitX, GroundGait.Walk, false);
        Assert.Equal(Vector2.UnitX, RideSeats.RideSteering.SuppressUninitializedIdleLook(turning, headingKnown: false, 15f).Look);

        // Forced End upgrades an already-Exiting voluntary ride to force-detach immediately.
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var ride = seats.Board(binding);
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(RideStatus.Exiting, seats.End(ride.Id, 5).Status);
        Assert.Equal(["voluntary", "lease"], binding.Trace);
        Assert.Equal(RideStatus.Exiting, seats.End(ride.Id, 0, forced: true).Status);
        Assert.Equal(["voluntary", "lease", "force"], binding.Trace);
        binding.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void ThrowingHoldDisposeStillClearsReservationAndRefusedBoardDoesNotLeakHistory()
    {
        var seats = new RideSeatCoordinator();
        var errors = new List<Exception>();
        var holdThrows = new ThrowingHoldBinding();
        var ride = seats.Board(holdThrows);
        Step(seats);
        holdThrows.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);
        holdThrows.Attachment.Status = AttachmentStatus.Ended;
        holdThrows.Attachment.Reason = AttachmentReason.ParentDied;
        seats.Advance(0.02, errors.Add);
        Assert.Single(errors);
        Assert.True(seats.Idle);
        Assert.Equal(RideStatus.Ended, seats.Inspect(ride.Id, 5).Status);

        // Refused boarding (no lease) never pollutes history or blocks subsequent boarding.
        var refused = seats.Board(new Binding { LoanLease = false });
        Assert.Equal(RideStatus.Refused, refused.Status);
        Assert.Equal(RideReason.AuthorityLost, refused.Reason);
        Assert.True(seats.Idle);
        Assert.Equal(RideStatus.Ended, seats.Inspect(ride.Id, 5).Status);
    }

    private sealed class ThrowingHoldBinding : IRideBinding
    {
        public RideCandidate Candidate { get; } = new(2, new(8000), 12, new(16), 5, "fixture");
        public RideAuthority Authority => RideAuthority.Ready;
        public ControlLeaseId ControlLease => new(41);
        public bool OwnerAlive => true;
        public FixtureAttachment? Attachment { get; private set; }
        public bool SameRider(IRideBinding other) => other.Candidate.Rider == Candidate.Rider;
        public RideReason Validate(bool checkRange) => RideReason.None;
        public IDisposable Lease() => new Tracked(() => { });
        public IRideActionHold HoldActions() => new BadHold();
        public IRideAttachment Attach(out RideReason reason)
        {
            reason = RideReason.None;
            return Attachment = new([]);
        }
        public RideReason Drive(double seconds) => RideReason.None;

        private sealed class BadHold : IRideActionHold
        {
            public bool IsInstalled => true;
            public void Dispose() => throw new InvalidOperationException("hold dispose boom");
        }
    }

    [Fact]
    public void NonFiniteElapsedTimeCannotStallBoardingTimeout()
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding { Authority = RideAuthority.Waiting };
        var ride = seats.Board(binding);
        Step(seats, double.NaN);
        Step(seats, -5.0);
        Step(seats, 2.1);
        Assert.Equal(RideStatus.Ended, seats.Inspect(ride.Id, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats.Inspect(ride.Id, 5).Reason);
        Assert.Equal(["lease"], binding.Trace);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void ThrowingLeaseDisposeStillReleasesHoldAndClearsReservation()
    {
        var seats = new RideSeatCoordinator();
        var leaseDisposed = false;
        var holdDisposed = false;
        var errors = new List<Exception>();
        var binding = new ThrowingLeaseBinding(() => leaseDisposed = true, () => holdDisposed = true);
        var ride = seats.Board(binding);
        seats.Advance(0.02, errors.Add);
        Assert.True(leaseDisposed);
        Assert.True(holdDisposed);
        Assert.True(seats.Idle);
        Assert.Equal(RideStatus.Ended, seats.Inspect(ride.Id, 5).Status);
    }

    private sealed class ThrowingLeaseBinding(Action onLease, Action onHold) : IRideBinding
    {
        public RideCandidate Candidate { get; } = new(2, new(8000), 12, new(16), 5, "fixture");
        public RideAuthority Authority => RideAuthority.Ready;
        public ControlLeaseId ControlLease => new(41);
        public bool OwnerAlive => true;
        public bool SameRider(IRideBinding other) => other.Candidate.Rider == Candidate.Rider;
        public RideReason Validate(bool checkRange) => RideReason.None;
        public IDisposable Lease() => new Tracked(() => { onLease(); throw new InvalidOperationException("lease dispose boom"); });
        public IRideActionHold HoldActions() => new ThrowingHold(onHold);
        public IRideAttachment? Attach(out RideReason reason)
        {
            reason = RideReason.ProtectionUnavailable;
            return null;
        }
        public RideReason Drive(double seconds) => RideReason.None;

        private sealed class ThrowingHold(Action onHold) : IRideActionHold
        {
            public bool IsInstalled => true;
            public void Dispose() => onHold();
        }
    }

    [Theory]
    [InlineData(AttachmentReason.CapabilityLost, RideReason.Unavailable)]
    [InlineData(AttachmentReason.NotOwner, RideReason.OwnerUnloaded)]
    [InlineData(AttachmentReason.WorldMismatch, RideReason.Stale)]
    [InlineData(AttachmentReason.Forced, RideReason.Forced)]
    [InlineData(AttachmentReason.EngineConflict, RideReason.AttachmentRefused)]
    public void VoluntaryEndClosesImmediatelyWhenNativeRetiresAttachmentForLossOrConflict(
        AttachmentReason endResult, RideReason expected)
    {
        var seats = new RideSeatCoordinator();
        var binding = new Binding();
        var ride = seats.Board(binding);
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);

        binding.Attachment.VoluntaryEndRefusal = endResult;
        var result = seats.End(ride.Id, 5);
        Assert.Equal(RideStatus.Exiting, result.Status);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(["voluntary", "lease", "force"], binding.Trace);

        binding.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(RideStatus.Ended, seats.Inspect(ride.Id, 5).Status);
        Assert.Equal(expected, seats.Inspect(ride.Id, 5).Reason);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void ReentrantEndOfAnotherEntryDuringAdvanceDoesNotStepEndedSession()
    {
        var seats = new RideSeatCoordinator();
        var first = new Binding(rider: 16, body: 8000);
        var second = new Binding(rider: 17, body: 8001);
        var id1 = seats.Board(first).Id;
        var id2 = seats.Board(second).Id;
        var validatesBeforeStep = second.ValidateCalls;
        first.DuringAttach = () => seats.End(id2, 0, forced: true);

        Step(seats);

        Assert.Equal(RideStatus.Boarding, seats.Inspect(id1, 5).Status);
        Assert.Equal(RideStatus.Ended, seats.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.Forced, seats.Inspect(id2, 5).Reason);
        Assert.Equal(validatesBeforeStep, second.ValidateCalls);
        Assert.Null(second.Attachment);
        Assert.Equal(0, second.Drives);
    }

    [Fact]
    public void GroundSteeringIgnoresSprintAndJumpBitsWhenTheirInputFieldsAreAbsent()
    {
        var steering = new RideSeats.RideSteering();
        steering.ResetHeading(Vector2.UnitY);

        var cmd = steering.Step(
            Input(Vector2.UnitY, step: 1, held: PlayerInputButtons.Sprint, pressed: PlayerInputButtons.Jump,
                fields: PlayerInputFields.Move | PlayerInputFields.Look),
            1.0 / 60.0);

        Assert.Equal(GroundGait.Run, cmd.Gait);
        Assert.False(cmd.Jump);
    }

    [Fact]
    public void CoordinatorAllowsMoreThan256ActiveRidesAndWarnsOnce()
    {
        var logs = new List<string>();
        var seats = new RideSeatCoordinator(say: logs.Add);
        for (uint i = 0; i < 260; i++)
        {
            var snap = seats.Board(new Binding(rider: 100 + i, body: 8000 + i));
            Assert.Equal(RideStatus.Boarding, snap.Status);
        }
        Assert.Equal(260, seats.List().Length);
        Assert.Single(logs, l => l.Contains("256", StringComparison.Ordinal));
    }
}

public sealed class RideSeatUnloadTests : FakeTableTest
{
    [Fact]
    public void BoardAcceptsBoardingRangeAbove32WithWarningAndRefusesNonPositive()
    {
        var body = new AttachmentEntity(new AttachmentNative.Key { Entity = 4096, Generation = 1, World = 1 });
        var offset = new AttachmentOffset(Vector3.Zero, Quaternion.Identity);

        var zero = RideSeats.Board(new RideSeat(body, offset, 0f, true), new EntityId(1));
        Assert.Equal(RideStatus.Refused, zero.Status);
        Assert.Equal(RideReason.InvalidSeat, zero.Reason);

        var neg = RideSeats.Board(new RideSeat(body, offset, -5f, true), new EntityId(1));
        Assert.Equal(RideStatus.Refused, neg.Status);
        Assert.Equal(RideReason.InvalidSeat, neg.Reason);

        // BoardingRange > 32 passes InvalidSeat validation, logs one warning for this mod, and reaches capability checks.
        var far = RideSeats.Board(new RideSeat(body, offset, 64f, true), new EntityId(1));
        Assert.Equal(RideStatus.Refused, far.Status);
        Assert.NotEqual(RideReason.InvalidSeat, far.Reason);
        _ = RideSeats.Board(new RideSeat(body, offset, 128f, true), new EntityId(1));
        // the line names the mod
        Assert.Single(Backend.Lines, l => l.Contains("Warn:", StringComparison.Ordinal) && l.Contains("writer: RideSeats.Board: BoardingRange", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unloading_mod_can_still_read_and_end_its_sessions_but_cannot_board()
    {
        var id = new RideSessionId(9, new EntityId(4096), 7, 1UL << 40);
        var seat = new RideSeat(default, new AttachmentOffset(Vector3.Zero, Quaternion.Identity), 3, InheritScale: true);
        Mod.BeginUnload();  // OnUnload runs after this: Kiln closed the mod's rides (EndOwner) when the unload began

        var inspected = RideSeats.Inspect(id);
        Assert.Equal((RideStatus.Refused, RideReason.Stale), (inspected.Status, inspected.Reason));
        var ended = RideSeats.End(id);
        Assert.Equal((RideStatus.Refused, RideReason.Stale), (ended.Status, ended.Reason));
        Assert.Throws<InvalidOperationException>(() => RideSeats.Board(seat, new EntityId(1)));
    }
}

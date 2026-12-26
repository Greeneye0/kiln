// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Contract.Tests;
using Xunit;

namespace Kiln.ContractTests;

public sealed class RideSeatFlightTests
{
    private static readonly FlightProfile ValidProfile = new(6f, 4f, 20f, 24f);
    private static readonly FlightMomentum ValidMomentum = new(2f, 90f);

    private static ControlLeaseSnapshot RiddenGrant(ulong lease = 41, ulong transition = 3, bool active = true) => new(
        new ControlBodyKey(2, 12, new EntityId(8000)),
        new ControlLeaseId(lease),
        active ? new ControlLeaseId(lease) : default,
        new ControlRequestId(7),
        ControlRole.Ridden,
        active ? ControlRole.Ridden : ControlRole.None,
        active ? ControlLeaseState.Active : ControlLeaseState.Preempted,
        active ? ControlResultCode.Granted : ControlResultCode.Preempted,
        TransitionSequence: transition,
        NoticeSequence: 1,
        ChangedMask: 1,
        Reason: string.Empty);

    private static PlayerInputSample Input(
        Vector2 move = default,
        Vector3? look = null,
        ulong step = 1,
        PlayerInputButtons held = PlayerInputButtons.None,
        PlayerInputStatus status = PlayerInputStatus.Fresh,
        PlayerInputFields fields = PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump | PlayerInputFields.Sneak) =>
        new(status, PlayerInputSource.Synthetic, fields, step, step, move, look ?? Vector3.UnitZ, held, PlayerInputButtons.None, PlayerInputButtons.None);

    private static void Step(RideSeatCoordinator seats, double elapsed = 0.02) =>
        seats.Advance(elapsed, error => throw new InvalidOperationException("Flight seat fixture failed.", error));

    private sealed class FakeFlightApi : IRideFlightApi
    {
        public bool LandingAvailable { get; set; } = true;
        public WorldPosition? Position { get; set; } = new WorldPosition(100, 12, 200);

        public int StartCalls { get; private set; }
        public RideFlight? LastStartConfig { get; private set; }
        public ControlLeaseSnapshot? LastStartAuthority { get; private set; }
        public FlightState NextStartState { get; set; } = new(FlightPhase.Airborne, FlightResult.Accepted, 0, Vector3.Zero, 12f);

        public int InspectCalls { get; private set; }
        public FlightState NextInspectState { get; set; } = new(FlightPhase.Airborne, FlightResult.Accepted, 1, Vector3.Zero, 12f);
        public FlightReading NextReading { get; set; }
        public FlightReading ReadFlight(ControlLeaseSnapshot authority) => NextReading;

        public int DriveCalls { get; private set; }
        public Vector3 LastMove { get; private set; }
        public Vector3 LastLook { get; private set; }
        public ControlLeaseSnapshot? LastDriveAuthority { get; private set; }
        public FlightResult NextDriveResult { get; set; } = FlightResult.Accepted;
        public Action<Vector3, Vector3>? OnDrive { get; set; }

        public int LandCalls { get; private set; }
        public WorldPosition LastLandSite { get; private set; }
        public ControlLeaseSnapshot? LastLandAuthority { get; private set; }
        public FlightState NextLandState { get; set; } = new(FlightPhase.Landing, FlightResult.Accepted, 1, Vector3.Zero, 12f);

        public WorldPosition? BodyPosition(EntityId body) => Position;

        public FlightState StartFlight(ControlLeaseSnapshot authority, RideFlight config)
        {
            StartCalls++;
            LastStartAuthority = authority;
            LastStartConfig = config;
            return NextStartState;
        }

        public FlightResult DriveFlight(ControlLeaseSnapshot authority, Vector3 move, Vector3 look)
        {
            DriveCalls++;
            LastDriveAuthority = authority;
            LastMove = move;
            LastLook = look;
            OnDrive?.Invoke(move, look);
            return NextDriveResult;
        }

        public FlightState InspectFlight(ControlLeaseSnapshot authority)
        {
            InspectCalls++;
            return NextInspectState;
        }

        public FlightState LandFlight(ControlLeaseSnapshot authority, WorldPosition site)
        {
            LandCalls++;
            LastLandAuthority = authority;
            LastLandSite = site;
            return NextLandState;
        }
    }

    private sealed class Tracked(Action released) : IDisposable
    {
        public void Dispose() => released();
    }

    private sealed class FlightHold(FlightSeatBinding binding) : IRideActionHold
    {
        public bool IsInstalled => binding.ActionsInstalled;
        public void Dispose() => binding.Trace.Add("hold");
    }

    private sealed class FlightAttachment(List<string> trace) : IRideAttachment
    {
        public AttachmentStatus Status { get; set; } = AttachmentStatus.Pending;
        public AttachmentReason Reason { get; set; }
        public bool Veto { get; set; }
        public AttachmentReason? VoluntaryEndRefusal { get; set; }
        public AttachmentSnapshot Current => new(1, Status, Reason, default);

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

    private sealed class FlightSeatBinding : IRideBinding
    {
        public FlightSeatBinding(RideFlight config, FakeFlightApi api, Vector2? initialHeading = null,
            uint rider = 16, ulong owner = 5, uint body = 8000, ulong world = 2, uint generation = 12)
        {
            Config = config;
            Api = api;
            Candidate = new(world, new(body), generation, new(rider), owner, "flight-fixture");
            Controller = new RideSeatFlightController(new(body), config, api, initialHeading);
        }

        public RideFlight Config { get; }
        public FakeFlightApi Api { get; }
        public RideSeatFlightController Controller { get; }
        public RideCandidate Candidate { get; }
        public bool IsFlight => true;
        public RideReason ValidationFailure { get; set; }
        public RideAuthority Authority { get; set; } = RideAuthority.Ready;
        public ControlLeaseId ControlLease { get; set; } = new(41);
        public ControlLeaseSnapshot? Snapshot { get; set; } = RiddenGrant();
        public bool ActionsInstalled { get; set; } = true;
        public bool OwnerAlive { get; set; } = true;
        public PlayerInputSample CurrentInput { get; set; } = Input();
        public FlightAttachment? Attachment { get; private set; }
        public List<string> Trace { get; } = [];

        public bool SameRider(IRideBinding other) =>
            other is FlightSeatBinding flight && flight.Candidate.Rider == Candidate.Rider && flight.Config == Config;

        public RideReason Validate(bool checkRange) => ValidationFailure;
        public IDisposable Lease() => new Tracked(() => Trace.Add("lease"));
        public IRideActionHold HoldActions() => new FlightHold(this);

        public IRideAttachment Attach(out RideReason reason)
        {
            reason = RideReason.None;
            return Attachment = new(Trace);
        }

        public FlightPhase Phase => Controller.Phase;
        public FlightReading ReadFlight() => Snapshot is { CanDrive: true } a ? Api.ReadFlight(a) : default;

        public RideReason Drive(double seconds)
        {
            if (Snapshot is not { CanDrive: true } authority) return RideReason.AuthorityLost;
            return Controller.Drive(authority, CurrentInput, seconds, Api.ReadFlight(authority));
        }

        public VoluntaryLandingStart BeginVoluntaryLanding(out RideReason reason) =>
            Controller.BeginVoluntaryLanding(Snapshot, out reason, Snapshot is { CanDrive: true } a ? Api.ReadFlight(a) : default);

        public VoluntaryLandingStep StepLanding(double seconds, out RideReason reason) =>
            Controller.StepLanding(Snapshot, seconds, out reason, Snapshot is { CanDrive: true } a ? Api.ReadFlight(a) : default);

        public void CancelVoluntaryLanding() => Trace.Add("cancel-landing");
    }

    private static (RideSeatCoordinator Seats, FlightSeatBinding Binding, RideSessionId Id) ActivateFlight(
        RideFlight config, FakeFlightApi api, Vector2? initialHeading = null)
    {
        var seats = new RideSeatCoordinator();
        var binding = new FlightSeatBinding(config, api, initialHeading);
        var pending = seats.Board(binding);
        Assert.Equal(RideStatus.Boarding, pending.Status);
        Step(seats);
        Assert.NotNull(binding.Attachment);
        binding.Attachment.Status = AttachmentStatus.Active;
        Step(seats);
        Assert.Equal(RideStatus.Active, seats.Inspect(pending.Id, 5).Status);
        return (seats, binding, pending.Id);
    }

    [Fact]
    public void FlightConfigValidationRejectsBadModesProfilesAndUnknownRiders()
    {
        var root = new RideSeat(default, default, 3, InheritScale: true);
        Assert.Null(root.Flight);
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(root.Flight));

        // Default and unknown modes are always InvalidSeat, even for lab riders.
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(default(RideFlight), RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(default(RideFlight), RideSeats.RiderSource.None));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight((RideFlightMode)99), RideSeats.RiderSource.Lab));

        // Hover defaults and explicit valid profile require an admitted rider.
        var hoverDefaults = new RideFlight(RideFlightMode.Hover);
        var hoverExplicit = new RideFlight(RideFlightMode.Hover, ValidProfile);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.ValidateFlight(hoverDefaults));
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(hoverDefaults, RideSeats.RiderSource.Lab));
        // A player's flying seat passes since 0.2.0-dev.33.28 (creature_control.flight.ridden gates it in Board).
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(hoverDefaults, RideSeats.RiderSource.Player));
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(hoverExplicit, RideSeats.RiderSource.Player));
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.ValidateFlight(hoverExplicit));
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(hoverExplicit, RideSeats.RiderSource.Lab));

        // Hover cannot carry momentum limits.
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile, ValidMomentum), RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Hover, null, ValidMomentum), RideSeats.RiderSource.None));

        // Momentum defaults and explicit Profile+Momentum require an admitted rider; half-specified momentum is invalid.
        var momentumDefaults = new RideFlight(RideFlightMode.Momentum);
        var momentumExplicit = new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.ValidateFlight(momentumDefaults));
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(momentumDefaults, RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.ValidateFlight(momentumExplicit));
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(momentumExplicit, RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.None, RideSeats.ValidateFlight(momentumExplicit, RideSeats.RiderSource.Player));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, null), RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Momentum, null, ValidMomentum), RideSeats.RiderSource.Lab));

        // Kiln sets no limit of its own (0.2.0-dev.33.28): any finite positive number passes, and the ceiling may be +infinity.
        foreach (var anyProfile in new[]
        {
            new FlightProfile(0.4f, 0.4f, 0.4f, 1.9f),
            new FlightProfile(500f, 200f, 500f, 5000f),
            new FlightProfile(6f, 4f, 20f, float.PositiveInfinity),
        })
            Assert.Equal(RideReason.None, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Hover, anyProfile), RideSeats.RiderSource.Player));
        foreach (var anyMomentum in new[] { new FlightMomentum(0.05f, 4.9f), new FlightMomentum(500f, 2000f) })
            Assert.Equal(RideReason.None, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, anyMomentum), RideSeats.RiderSource.Player));

        // Zero, negative and non-finite limits fail with InvalidSeat before the rider check.
        foreach (var badProfile in new[]
        {
            new FlightProfile(0f, 4f, 20f, 24f),
            new FlightProfile(-6f, 4f, 20f, 24f),
            new FlightProfile(6f, 0f, 20f, 24f),
            new FlightProfile(6f, 4f, 0f, 24f),
            new FlightProfile(6f, 4f, 20f, 0f),
            new FlightProfile(float.NaN, 4f, 20f, 24f),
            new FlightProfile(6f, float.PositiveInfinity, 20f, 24f),
            new FlightProfile(6f, 4f, 20f, float.NaN),
        })
        {
            Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Hover, badProfile)));
            Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Momentum, badProfile, ValidMomentum), RideSeats.RiderSource.Lab));
        }

        foreach (var badMomentum in new[]
        {
            new FlightMomentum(0f, 90f),
            new FlightMomentum(2f, 0f),
            new FlightMomentum(float.NaN, 90f),
            new FlightMomentum(2f, float.PositiveInfinity),
        })
        {
            Assert.Equal(RideReason.InvalidSeat, RideSeats.ValidateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, badMomentum)));
        }

        // Ground root and animated point seats take any admitted rider.
        Assert.Equal(RideReason.None, RideSeats.ValidateFrame(root));
        var point = root with { Target = AttachmentTarget.Point(3), InheritScale = false };
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.ValidateFrame(point));
        Assert.Equal(RideReason.None, RideSeats.ValidateFrame(point, RideSeats.RiderSource.Lab));
        Assert.Equal(RideReason.None, RideSeats.ValidateFrame(point, RideSeats.RiderSource.Player));
    }

    [Fact]
    public void FlightSteeringMapsMoveLookClimbDescendStaleIdleAndEdgeCasesCleanly()
    {
        var steering = new RideFlightSteering();

        // Stale and Unavailable samples emit no command so native expiry brakes or coasts.
        var stale = steering.Step(Input(Vector2.UnitY, Vector3.UnitX, held: PlayerInputButtons.Jump, status: PlayerInputStatus.Stale));
        Assert.False(stale.HasCommand);
        var unavailable = steering.Step(Input(Vector2.UnitY, Vector3.UnitX, status: PlayerInputStatus.Unavailable));
        Assert.False(unavailable.HasCommand);

        // Fresh idle without Look field sends neutral move and zero look (never snaps uninitialized mount to North).
        var idleNoLook = steering.Step(Input(Vector2.Zero, Vector3.UnitZ, fields: PlayerInputFields.Move | PlayerInputFields.Jump | PlayerInputFields.Sneak));
        Assert.True(idleNoLook.HasCommand);
        Assert.Equal(Vector3.Zero, idleNoLook.Move);
        Assert.Equal(Vector3.Zero, idleNoLook.Look);

        // Facing East (+X): W moves +X, D moves -Z (left-handed right axis), Jump climbs +1, Sneak descends -1.
        var eastForwardClimb = steering.Step(Input(Vector2.UnitY, Vector3.UnitX, held: PlayerInputButtons.Jump));
        Assert.True(eastForwardClimb.HasCommand);
        Assert.Equal(1f, eastForwardClimb.Move.X, 4);
        Assert.Equal(1f, eastForwardClimb.Move.Y, 4);
        Assert.Equal(0f, eastForwardClimb.Move.Z, 4);
        Assert.Equal(Vector3.UnitX, eastForwardClimb.Look);

        var eastRightDescend = steering.Step(Input(Vector2.UnitX, Vector3.UnitX, held: PlayerInputButtons.Sneak));
        Assert.Equal(0f, eastRightDescend.Move.X, 4);
        Assert.Equal(-1f, eastRightDescend.Move.Y, 4);
        Assert.Equal(-1f, eastRightDescend.Move.Z, 4);

        // Simultaneous Jump + Sneak cancel to zero vertical input.
        var cancelVertical = steering.Step(Input(Vector2.Zero, Vector3.UnitZ, held: PlayerInputButtons.Jump | PlayerInputButtons.Sneak));
        Assert.Equal(0f, cancelVertical.Move.Y, 4);

        // Missing Jump/Sneak field flags ignore held bits.
        var missingVerticalFields = steering.Step(Input(Vector2.Zero, Vector3.UnitZ,
            held: PlayerInputButtons.Jump | PlayerInputButtons.Sneak, fields: PlayerInputFields.Move | PlayerInputFields.Look));
        Assert.Equal(0f, missingVerticalFields.Move.Y, 4);

        // Looking straight up preserves the prior horizontal heading (+Z here) for WASD while sending unit 3D look.
        var straightUp = steering.Step(Input(Vector2.UnitY, Vector3.UnitY));
        Assert.Equal(0f, straightUp.Move.X, 4);
        Assert.Equal(1f, straightUp.Move.Z, 4);
        Assert.Equal(Vector3.UnitY, straightUp.Look);

        // Deadzone, overflow and NaN vectors sanitize cleanly to finite commands.
        var deadzone = steering.Step(Input(new Vector2(0.03f, 0.03f), new Vector3(1, 0, 1)));
        Assert.Equal(Vector3.Zero, deadzone.Move);
        Assert.Equal(1f, deadzone.Look.Length(), 4);

        var overflow = steering.Step(Input(new Vector2(1e30f, 1e30f), new Vector3(float.NaN, 0, 1)));
        Assert.Equal(Vector3.Zero, overflow.Move);
        Assert.Equal(Vector3.Zero, overflow.Look);
    }

    [Fact]
    public void HoverAndMomentumExplicitAndDefaultConfigsLockModeAndForbidLiveModeSwitch()
    {
        foreach (var config in new[]
        {
            new RideFlight(RideFlightMode.Hover),
            new RideFlight(RideFlightMode.Hover, ValidProfile),
            new RideFlight(RideFlightMode.Momentum),
            new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum),
        })
        {
            var api = new FakeFlightApi
            {
                NextStartState = new(FlightPhase.Airborne, FlightResult.Accepted, 0, Vector3.Zero, 10f),
                NextInspectState = new(FlightPhase.Airborne, FlightResult.NotReady, 0, Vector3.Zero, 10f),
            };
            var (seats, binding, id) = ActivateFlight(config, api);
            Assert.Equal(1, api.StartCalls);
            Assert.Equal(config, api.LastStartConfig);
            Assert.Equal(binding.Snapshot, api.LastStartAuthority);

            // Ground gaits must never bind onto a flying seat lease.
            Assert.Null(seats.ActiveGaitLease(id, 5, 2));

            // Attempting to re-board the same seat with the opposite flight mode is refused with SeatBusy.
            var opposite = config.Mode == RideFlightMode.Hover
                ? new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum)
                : new RideFlight(RideFlightMode.Hover, ValidProfile);
            var switched = seats.Board(new FlightSeatBinding(opposite, api));
            Assert.Equal(RideStatus.Refused, switched.Status);
            Assert.Equal(RideReason.SeatBusy, switched.Reason);
            Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
            Assert.Equal(1, api.StartCalls);

            // While neutral velocity-store witness is still arming (Airborne + NotReady), DriveFlight is not called yet.
            Step(seats);
            Assert.Equal(0, api.DriveCalls);
            Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);

            // Once armed (Airborne + Accepted), fresh move/look/climb commands reach DriveFlight on the exact winning lease.
            api.NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 1, Vector3.Zero, 10f);
            binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitX, step: 2, held: PlayerInputButtons.Jump);
            Step(seats);
            Assert.Equal(1, api.DriveCalls);
            Assert.Equal(binding.Snapshot, api.LastDriveAuthority);
            Assert.Equal(new Vector3(1, 1, 0), api.LastMove);
            Assert.Equal(Vector3.UnitX, api.LastLook);

            // Stale input submits no DriveFlight command so native expiry brakes hover or coasts momentum.
            binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitX, step: 2, status: PlayerInputStatus.Stale);
            Step(seats);
            Assert.Equal(1, api.DriveCalls);
            Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
        }
    }

    [Fact]
    public void GroundedTakeoffWaitsWithoutSteeringAndTakeoffOrWitnessTimeoutForcesTeardown()
    {
        // 1. Grounded takeoff plays root motion undisturbed, then arms and steers once Airborne.
        var api = new FakeFlightApi
        {
            NextStartState = new(FlightPhase.TakingOff, FlightResult.Accepted, 0, Vector3.Zero, null),
            NextInspectState = new(FlightPhase.TakingOff, FlightResult.Accepted, 0, Vector3.Zero, null),
        };
        var (seats, binding, id) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api);
        binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitZ, step: 1, held: PlayerInputButtons.Jump);

        for (var i = 0; i < 10; i++) Step(seats, 0.25); // > 2s takeoff must not trip unready witness timer
        Assert.Equal(0, api.DriveCalls);
        Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);

        api.NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 1, Vector3.Zero, 5f);
        Step(seats);
        Assert.Equal(1, api.DriveCalls);

        // 2. Native takeoff timeout tears down cleanly with RideReason.TimedOut.
        var timeoutApi = new FakeFlightApi
        {
            NextStartState = new(FlightPhase.TakingOff, FlightResult.Accepted, 0, Vector3.Zero, null),
            NextInspectState = new(FlightPhase.TimedOut, FlightResult.NotReady, 0, Vector3.Zero, null),
        };
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Hover), timeoutApi);
        Step(seats2);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats2.Inspect(id2, 5).Reason);
        Assert.Equal(["lease", "force"], binding2.Trace);
        binding2.Attachment!.Status = AttachmentStatus.Ended;
        Step(seats2);
        Assert.Equal(["lease", "force", "hold"], binding2.Trace);
        Assert.True(seats2.Idle);

        // 3. Prolonged Airborne+NotReady (broken velocity-store witness) times out cleanly even with bad dt values.
        var stuckApi = new FakeFlightApi
        {
            NextStartState = new(FlightPhase.Airborne, FlightResult.Accepted, 0, Vector3.Zero, 6f),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.NotReady, 0, Vector3.Zero, 6f),
        };
        var (seats3, binding3, id3) = ActivateFlight(new RideFlight(RideFlightMode.Momentum), stuckApi);
        Step(seats3, double.NaN);
        Step(seats3, -1.0);
        Step(seats3, 1.5);
        Assert.Equal(RideStatus.Active, seats3.Inspect(id3, 5).Status);
        Step(seats3, 0.6);
        Assert.Equal(RideStatus.Exiting, seats3.Inspect(id3, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats3.Inspect(id3, 5).Reason);
        Assert.Equal(["lease", "force"], binding3.Trace);
    }

    [Theory]
    [InlineData(FlightResult.NoAuthority, RideReason.AuthorityLost)]
    [InlineData(FlightResult.UnsupportedBody, RideReason.Unavailable)]
    [InlineData(FlightResult.Unavailable, RideReason.Unavailable)]
    [InlineData(FlightResult.NotReady, RideReason.Unavailable)]
    public void StartFlightRefusalRollsBackBeforePublishingActive(FlightResult startResult, RideReason expectedReason)
    {
        var api = new FakeFlightApi
        {
            NextStartState = new(FlightPhase.Grounded, startResult, 0, Vector3.Zero, null),
        };
        var seats = new RideSeatCoordinator();
        var binding = new FlightSeatBinding(new RideFlight(RideFlightMode.Hover, ValidProfile), api);
        var pending = seats.Board(binding);
        Step(seats);
        binding.Attachment!.Status = AttachmentStatus.Active;
        Step(seats);

        // Refusal happens during Boarding -> Active transition; Active is never published.
        Assert.Equal(RideStatus.Exiting, seats.Inspect(pending.Id, 5).Status);
        Assert.Equal(expectedReason, seats.Inspect(pending.Id, 5).Reason);
        Assert.Equal(["lease", "force"], binding.Trace);
        Assert.Equal(0, api.DriveCalls);

        binding.Attachment.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(RideStatus.Ended, seats.Inspect(pending.Id, 5).Status);
        Assert.Equal(expectedReason, seats.Inspect(pending.Id, 5).Reason);
        Assert.Equal(["lease", "force", "hold"], binding.Trace);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void MidFlightRefusalAuthorityLossAndTransitionMismatchForceTeardown()
    {
        // 1. Transition sequence change between ticks immediately revokes flight without calling DriveFlight.
        var api1 = new FakeFlightApi();
        var (seats1, binding1, id1) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api1);
        binding1.Snapshot = RiddenGrant(transition: 4);
        Step(seats1);
        Assert.Equal(0, api1.DriveCalls);
        Assert.Equal(RideStatus.Exiting, seats1.Inspect(id1, 5).Status);
        Assert.Equal(RideReason.AuthorityLost, seats1.Inspect(id1, 5).Reason);
        Assert.Equal(["lease", "force"], binding1.Trace);

        // 2. DriveFlight returning NoAuthority forces immediate recovery teardown.
        var api2 = new FakeFlightApi { NextDriveResult = FlightResult.NoAuthority };
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum), api2);
        Step(seats2);
        Assert.Equal(1, api2.DriveCalls);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.AuthorityLost, seats2.Inspect(id2, 5).Reason);
        Assert.Equal(["lease", "force"], binding2.Trace);

        // 3. Unexpected external Grounded phase without controlled landing fails closed with Unavailable.
        var api3 = new FakeFlightApi { NextInspectState = new(FlightPhase.Grounded, FlightResult.Accepted, 1, Vector3.Zero, 0f) };
        var (seats3, binding3, id3) = ActivateFlight(new RideFlight(RideFlightMode.Hover), api3);
        Step(seats3);
        Assert.Equal(0, api3.DriveCalls);
        Assert.Equal(RideStatus.Exiting, seats3.Inspect(id3, 5).Status);
        Assert.Equal(RideReason.Unavailable, seats3.Inspect(id3, 5).Reason);
    }

    [Fact]
    public void VoluntaryEndExecutesControlledLandingBeforeVoluntaryRelease()
    {
        var api = new FakeFlightApi
        {
            Position = new WorldPosition(3021.65, 911.5, 1536.25),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 5, Vector3.Zero, 8.5f),
            NextLandState = new(FlightPhase.Landing, FlightResult.Accepted, 5, Vector3.Zero, 8.5f),
        };
        var (seats, binding, id) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api);

        // Voluntary End starts controlled landing onto the surface 8.5 m directly below the body.
        var requested = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, requested.Status);
        Assert.Equal(RideReason.Voluntary, requested.Reason);
        Assert.Equal(1, api.LandCalls);
        Assert.Equal(3021.65, api.LastLandSite.X, 4);
        Assert.Equal(903.0, api.LastLandSite.Y, 4);
        Assert.Equal(1536.25, api.LastLandSite.Z, 4);
        Assert.Empty(binding.Trace); // lease, attachment and hold all remain intact during landing

        // Repeated voluntary End while landing is idempotent and does not restart LandFlight.
        var repeated = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, repeated.Status);
        Assert.Equal(RideReason.Voluntary, repeated.Reason);
        Assert.Equal(1, api.LandCalls);

        // While Phase == Landing, rider steering is suspended (zero DriveFlight calls).
        api.NextInspectState = new(FlightPhase.Landing, FlightResult.Accepted, 5, new Vector3(0, -1, 0), 4.0f);
        binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitX, step: 10, held: PlayerInputButtons.Jump);
        Step(seats);
        Step(seats);
        Assert.Equal(0, api.DriveCalls);
        Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.Voluntary, seats.Inspect(id, 5).Reason);

        // Touchdown confirms Grounded -> triggers voluntary attachment release -> Exiting -> Ended / Voluntary.
        api.NextInspectState = new(FlightPhase.Grounded, FlightResult.Accepted, 5, Vector3.Zero, 0f);
        Step(seats);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.Voluntary, seats.Inspect(id, 5).Reason);
        Assert.Equal(["voluntary", "lease"], binding.Trace);

        binding.Attachment!.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(RideStatus.Ended, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.Voluntary, seats.Inspect(id, 5).Reason);
        Assert.Equal(["voluntary", "lease", "hold"], binding.Trace);
        Assert.True(seats.Idle);
    }

    [Fact]
    public void LandingRefusalAndAsyncAbortKeepRiderAirborneAndRestoreFlightControl()
    {
        var api = new FakeFlightApi
        {
            Position = new WorldPosition(10, 45, 20),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 40f), // > 32 m limit
        };
        var (seats, binding, id) = ActivateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum), api);

        // Too high (> 32 m clearance) -> immediate ProtectionUnavailable without calling LandFlight.
        var tooHigh = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, tooHigh.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, tooHigh.Reason);
        Assert.Equal(0, api.LandCalls);
        Assert.Equal(RideReason.None, seats.Inspect(id, 5).Reason);

        // Missing landing capability -> immediate Unavailable without detaching.
        api.LandingAvailable = false;
        api.NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 8f);
        var noLandingCap = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, noLandingCap.Status);
        Assert.Equal(RideReason.Unavailable, noLandingCap.Reason);
        Assert.Equal(0, api.LandCalls);
        api.LandingAvailable = true;

        // Accepted landing that later aborts asynchronously in native -> returns cleanly to Active airborne control.
        api.Position = new WorldPosition(10, 8, 20);
        var started = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, started.Status);
        Assert.Equal(RideReason.Voluntary, started.Reason);
        Assert.Equal(1, api.LandCalls);

        // Native aborts landing and latches Result = LandingAborted until next DriveFlight clears it.
        api.NextInspectState = new(FlightPhase.Airborne, FlightResult.LandingAborted, 2, Vector3.Zero, 8f);
        Step(seats);
        Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.None, seats.Inspect(id, 5).Reason);
        Assert.Empty(binding.Trace);

        // Next tick with latched LandingAborted must NOT kill the ride; fresh DriveFlight clears it and resumes steering.
        api.OnDrive = (_, _) => api.NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 3, Vector3.Zero, 8f);
        binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitZ, step: 3);
        Step(seats);
        Assert.Equal(1, api.DriveCalls);
        Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);

        // Retrying voluntary End now succeeds cleanly.
        var retried = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, retried.Status);
        Assert.Equal(RideReason.Voluntary, retried.Reason);
        Assert.Equal(2, api.LandCalls);
    }

    [Fact]
    public void GroundedVetoAfterLandingStaysSeatedAndClimbRestartsLockedMode()
    {
        var config = new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum);
        var api = new FakeFlightApi
        {
            Position = new WorldPosition(5, 6, 5),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 1, Vector3.Zero, 6f),
            NextLandState = new(FlightPhase.Landing, FlightResult.Accepted, 1, Vector3.Zero, 6f),
        };
        var (seats, binding, id) = ActivateFlight(config, api);
        binding.Attachment!.Veto = true;

        Assert.Equal(RideReason.Voluntary, seats.End(id, 5).Reason);
        api.NextInspectState = new(FlightPhase.Grounded, FlightResult.Accepted, 1, Vector3.Zero, 0f);
        Step(seats);

        // Voluntary detach was vetoed after touchdown: rider stays Active and safely grounded, no DriveFlight spam.
        Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.None, seats.Inspect(id, 5).Reason);
        Assert.Equal(["voluntary"], binding.Trace);
        Assert.True(binding.Controller.Landed);

        binding.CurrentInput = Input(Vector2.Zero, Vector3.UnitZ, step: 2);
        Step(seats);
        Assert.Equal(0, api.DriveCalls);
        Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);

        // Holding Jump while grounded restarts takeoff using the exact same locked Momentum config.
        api.NextStartState = new(FlightPhase.TakingOff, FlightResult.Accepted, 1, Vector3.Zero, null);
        binding.CurrentInput = Input(Vector2.Zero, Vector3.UnitZ, step: 3, held: PlayerInputButtons.Jump);
        Step(seats);
        Assert.Equal(2, api.StartCalls);
        Assert.Equal(config, api.LastStartConfig);
        Assert.False(binding.Controller.Landed);
    }

    [Fact]
    public void ForcedExitsDuringAirborneFlightAndDuringControlledLandingRunMandatoryRecoveryImmediately()
    {
        // 1. Operator forced exit while controlled landing is in progress cancels landing and forces recovery immediately.
        var api1 = new FakeFlightApi
        {
            Position = new WorldPosition(0, 15, 0),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 1, Vector3.Zero, 15f),
            NextLandState = new(FlightPhase.Landing, FlightResult.Accepted, 1, Vector3.Zero, 15f),
        };
        var (seats1, binding1, id1) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api1);
        Assert.Equal(RideReason.Voluntary, seats1.End(id1, 5).Reason);
        Assert.Equal(1, api1.LandCalls);

        var forced = seats1.End(id1, 0, forced: true);
        Assert.Equal(RideStatus.Exiting, forced.Status);
        Assert.Equal(RideReason.Forced, forced.Reason);
        Assert.Equal(["cancel-landing", "lease", "force"], binding1.Trace);

        binding1.Attachment!.Status = AttachmentStatus.Ended;
        Step(seats1);
        Assert.Equal(RideStatus.Ended, seats1.Inspect(id1, 5).Status);
        Assert.Equal(RideReason.Forced, seats1.Inspect(id1, 5).Reason);
        Assert.Equal(["cancel-landing", "lease", "force", "hold"], binding1.Trace);
        Assert.True(seats1.Idle);

        // 2. Owner unload at altitude revokes lease and forces recovery without starting landing.
        var api2 = new FakeFlightApi();
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Momentum), api2);
        seats2.EndOwner(5, e => throw e);
        Assert.Equal(0, api2.LandCalls);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.OwnerUnloaded, seats2.Inspect(id2, 5).Reason);
        Assert.Equal(["lease", "force"], binding2.Trace);

        // 3. Disconnect during controlled landing cancels landing and hands off to forced recovery.
        var api3 = new FakeFlightApi();
        var (seats3, binding3, id3) = ActivateFlight(new RideFlight(RideFlightMode.Hover), api3);
        _ = seats3.End(id3, 5);
        binding3.ValidationFailure = RideReason.Disconnected;
        Step(seats3);
        Assert.Equal(RideStatus.Exiting, seats3.Inspect(id3, 5).Status);
        Assert.Equal(RideReason.Disconnected, seats3.Inspect(id3, 5).Reason);
        Assert.Equal(["cancel-landing", "lease", "force"], binding3.Trace);
    }

    [Fact]
    public void TryLandingSiteEnforcesFiniteBoundsAndStrictlyPositiveDrop()
    {
        var body = new WorldPosition(100, 50, 200);
        Assert.True(RideSeatFlightController.TryLandingSite(body, 12.5f, out var site));
        Assert.Equal(new WorldPosition(100, 37.5, 200), site);

        // Zero clearance still yields a strictly lower site within 1 mm so native p.y > site.y passes cleanly.
        Assert.True(RideSeatFlightController.TryLandingSite(body, 0f, out var zeroSite));
        Assert.True(body.Y > zeroSite.Y && body.Y - zeroSite.Y <= 0.001);

        Assert.True(RideSeatFlightController.TryLandingSite(body, 32f, out var maxSite));
        Assert.Equal(18.0, maxSite.Y, 4);

        Assert.False(RideSeatFlightController.TryLandingSite(body, 32.01f, out _));
        Assert.False(RideSeatFlightController.TryLandingSite(body, -0.1f, out _));
        Assert.False(RideSeatFlightController.TryLandingSite(body, null, out _));
        Assert.False(RideSeatFlightController.TryLandingSite(body, float.NaN, out _));
        Assert.False(RideSeatFlightController.TryLandingSite(new WorldPosition(double.NaN, 50, 0), 5f, out _));
    }

    [Fact]
    public void DriveFlightNotReadyAfterLandingAbortedTimesOutInsteadOfResettingUnreadyTimer()
    {
        var api = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.Airborne, FlightResult.LandingAborted, 2, Vector3.Zero, 8f),
            NextDriveResult = FlightResult.NotReady,
        };
        var (seats, binding, id) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api);
        binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitZ, step: 3);

        // Native fill() overwrites NotReady with latched LandingAborted; repeated NotReady from DriveFlight must still bound the wait.
        for (var i = 0; i < 3; i++)
        {
            Step(seats, 0.6);
            Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
        }
        Step(seats, 0.3);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats.Inspect(id, 5).Reason);
        Assert.Equal(["lease", "force"], binding.Trace);

        binding.Attachment!.Status = AttachmentStatus.Ended;
        Step(seats);
        Assert.Equal(RideStatus.Ended, seats.Inspect(id, 5).Status);
        Assert.Equal(["lease", "force", "hold"], binding.Trace);
        Assert.True(seats.Idle);

        // Once DriveFlight returns Accepted, accumulated NotReady time resets cleanly so later brief NotReady does not trip early.
        var recoverApi = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 8f),
            NextDriveResult = FlightResult.NotReady,
        };
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum), recoverApi);
        binding2.CurrentInput = Input(Vector2.UnitY, Vector3.UnitZ, step: 4);
        Step(seats2, 1.5);
        Assert.Equal(RideStatus.Active, seats2.Inspect(id2, 5).Status);
        recoverApi.NextDriveResult = FlightResult.Accepted;
        Step(seats2, 0.2);
        Assert.Equal(RideStatus.Active, seats2.Inspect(id2, 5).Status);
        recoverApi.NextDriveResult = FlightResult.NotReady;
        Step(seats2, 1.5);
        Assert.Equal(RideStatus.Active, seats2.Inspect(id2, 5).Status);
        Step(seats2, 0.6);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats2.Inspect(id2, 5).Reason);
    }

    [Fact]
    public void StaleInputAfterLandingAbortedProbesVelocityReadinessAndTimesOutIfUnready()
    {
        var api = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.Airborne, FlightResult.LandingAborted, 2, Vector3.Zero, 8f),
            NextDriveResult = FlightResult.NotReady,
        };
        var (seats, binding, id) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api);
        binding.CurrentInput = new PlayerInputSample(PlayerInputStatus.Stale, PlayerInputSource.Synthetic,
            PlayerInputFields.None, 2, 10, Vector2.Zero, Vector3.Zero, PlayerInputButtons.None,
            PlayerInputButtons.None, PlayerInputButtons.None);

        // Even with stale player input, latched LandingAborted must not hide unready velocity stores forever.
        for (var i = 0; i < 3; i++)
        {
            Step(seats, 0.6);
            Assert.Equal(RideStatus.Active, seats.Inspect(id, 5).Status);
        }
        Step(seats, 0.3);
        Assert.Equal(RideStatus.Exiting, seats.Inspect(id, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats.Inspect(id, 5).Reason);
        Assert.Equal(["lease", "force"], binding.Trace);

        // When velocity stores recover, one neutral probe clears latched LandingAborted and resets the timer.
        var recoverApi = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.Airborne, FlightResult.LandingAborted, 2, Vector3.Zero, 8f),
            NextDriveResult = FlightResult.NotReady,
        };
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Momentum, ValidProfile, ValidMomentum), recoverApi);
        binding2.CurrentInput = binding.CurrentInput;
        Step(seats2, 1.5);
        Assert.Equal(RideStatus.Active, seats2.Inspect(id2, 5).Status);
        recoverApi.NextDriveResult = FlightResult.Accepted;
        recoverApi.OnDrive = (move, look) =>
        {
            Assert.Equal(Vector3.Zero, move);
            Assert.Equal(Vector3.Zero, look);
            recoverApi.NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 3, Vector3.Zero, 8f);
        };
        Step(seats2, 0.2);
        var probesAfterClear = recoverApi.DriveCalls;
        Assert.Equal(RideStatus.Active, seats2.Inspect(id2, 5).Status);
        // Once LandingAborted is cleared to Accepted, stale input does not spam DriveFlight.
        Step(seats2, 0.2);
        Assert.Equal(probesAfterClear, recoverApi.DriveCalls);
        // And if stores go unready again later while input is stale, the full 2 s budget applies cleanly.
        recoverApi.NextInspectState = new(FlightPhase.Airborne, FlightResult.NotReady, 3, Vector3.Zero, 8f);
        Step(seats2, 1.5);
        Assert.Equal(RideStatus.Active, seats2.Inspect(id2, 5).Status);
        Step(seats2, 0.6);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats2.Inspect(id2, 5).Reason);
    }

#pragma warning disable KILNX038
    [Fact]
    public void SuspendedReadingKeepsRideActiveAndRefusesVoluntaryLandingUntilBodyMovesAgain()
    {
        var api = new FakeFlightApi
        {
            Position = new WorldPosition(10, 40, 20),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 40f),
            NextReading = new FlightReading
            {
                Step = 10,
                Phase = FlightPhase.Suspended,
                Result = FlightResult.NotReady,
                Velocity = Vector3.Zero,
                CommandedVelocity = Vector3.Zero,
            },
            NextDriveResult = FlightResult.Accepted,
        };
        var (seats, binding, id) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api);
        binding.CurrentInput = Input(Vector2.UnitY, Vector3.UnitZ, step: 3);

        // Even beyond the 2 s unready timeout, Suspended reading keeps the ride active and surfaces FlightPhase.Suspended,
        // while an old-style caller checking DriveFlight == Accepted never drops the ride or logs errors.
        var oldCallerErrors = 0;
        for (var i = 0; i < 6; i++)
        {
            Step(seats, 0.6);
            var snap = seats.Inspect(id, 5);
            Assert.Equal(RideStatus.Active, snap.Status);
            Assert.Equal(FlightPhase.Suspended, snap.FlightPhase);
            if (api.DriveFlight(binding.Snapshot!, Vector3.UnitX, Vector3.UnitX) != FlightResult.Accepted)
                oldCallerErrors++;
        }
        Assert.Equal(0, oldCallerErrors);

        // Voluntary landing is refused while suspended (stays Active; does not force teardown).
        var refusedEnd = seats.End(id, 5);
        Assert.Equal(RideStatus.Active, refusedEnd.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, refusedEnd.Reason);
        Assert.Empty(binding.Trace);

        // When the server moves the body again, phase returns to Airborne and driving resumes cleanly.
        api.NextReading = new FlightReading
        {
            Step = 11,
            Phase = FlightPhase.Airborne,
            Result = FlightResult.Accepted,
            Velocity = new Vector3(10, 0, 0),
        };
        api.NextDriveResult = FlightResult.Accepted;
        Step(seats, 0.1);
        var resumed = seats.Inspect(id, 5);
        Assert.Equal(RideStatus.Active, resumed.Status);
        Assert.Equal(FlightPhase.Airborne, resumed.FlightPhase);
    }
#pragma warning restore KILNX038

    [Fact]
    public void InspectAndLandingOfflineOrNotStartedStatesReportUnavailableAndForceRecovery()
    {
        // 1. Native flight_inspect returns (LostAuthority, Unavailable) when !available() -> must report Unavailable.
        var offlineInspectApi = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.LostAuthority, FlightResult.Unavailable, 0, Vector3.Zero, null),
        };
        var (seats1, binding1, id1) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), offlineInspectApi);
        Step(seats1);
        Assert.Equal(RideStatus.Exiting, seats1.Inspect(id1, 5).Status);
        Assert.Equal(RideReason.Unavailable, seats1.Inspect(id1, 5).Reason);
        Assert.Equal(["lease", "force"], binding1.Trace);

        // 2. Native flight_inspect returns (LostAuthority, NotStarted) when flights map was cleared -> must report Unavailable.
        var clearedInspectApi = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.LostAuthority, FlightResult.NotStarted, 0, Vector3.Zero, null),
        };
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Momentum), clearedInspectApi);
        Step(seats2);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.Unavailable, seats2.Inspect(id2, 5).Reason);
        Assert.Equal(["lease", "force"], binding2.Trace);

        // 3. Native flight_land returns (LostAuthority, Unavailable) when !available() -> must force immediate teardown with Unavailable.
        var offlineLandApi = new FakeFlightApi
        {
            Position = new WorldPosition(10, 12, 20),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 10f),
            NextLandState = new(FlightPhase.LostAuthority, FlightResult.Unavailable, 0, Vector3.Zero, null),
        };
        var (seats3, binding3, id3) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), offlineLandApi);
        var offlineEnd = seats3.End(id3, 5);
        Assert.Equal(RideStatus.Exiting, offlineEnd.Status);
        Assert.Equal(RideReason.Unavailable, offlineEnd.Reason);
        Assert.Equal(["lease", "force"], binding3.Trace);

        // 4. Native flight_land returns (Airborne, Unavailable) when !landing_ready while flight stays airborne -> Refused / Unavailable.
        var noLandingReadyApi = new FakeFlightApi
        {
            Position = new WorldPosition(10, 12, 20),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 10f),
            NextLandState = new(FlightPhase.Airborne, FlightResult.Unavailable, 2, Vector3.Zero, 10f),
        };
        var (seats4, binding4, id4) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), noLandingReadyApi);
        var refusedEnd = seats4.End(id4, 5);
        Assert.Equal(RideStatus.Active, refusedEnd.Status);
        Assert.Equal(RideReason.Unavailable, refusedEnd.Reason);
        Assert.Empty(binding4.Trace);

        // 5. Genuine LostAuthority + NoAuthority still reports AuthorityLost.
        var lostApi = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.LostAuthority, FlightResult.NoAuthority, 0, Vector3.Zero, null),
        };
        var (seats5, binding5, id5) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), lostApi);
        Step(seats5);
        Assert.Equal(RideStatus.Exiting, seats5.Inspect(id5, 5).Status);
        Assert.Equal(RideReason.AuthorityLost, seats5.Inspect(id5, 5).Reason);
        Assert.Equal(["lease", "force"], binding5.Trace);
    }

    [Fact]
    public void UnlandedGroundedOrUnconfirmedTouchdownFailsClosedAndStuckTouchdownTimesOut()
    {
        // 1. Unexpected Grounded before controlled landing must NOT trigger voluntary detach on End().
        var unexpectedGroundedApi = new FakeFlightApi
        {
            NextInspectState = new(FlightPhase.Grounded, FlightResult.Accepted, 1, Vector3.Zero, 0f),
        };
        var (seats1, binding1, id1) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), unexpectedGroundedApi);
        var end1 = seats1.End(id1, 5);
        Assert.Equal(RideStatus.Exiting, end1.Status);
        Assert.Equal(RideReason.Unavailable, end1.Reason);
        Assert.Equal(["lease", "force"], binding1.Trace);

        // 2. Unconfirmed Grounded (Result != Accepted) during StepLanding must NOT voluntarily detach.
        var unconfirmedTouchdownApi = new FakeFlightApi
        {
            Position = new WorldPosition(10, 10, 10),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 8f),
            NextLandState = new(FlightPhase.Landing, FlightResult.Accepted, 2, Vector3.Zero, 8f),
        };
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), unconfirmedTouchdownApi);
        Assert.Equal(RideReason.Voluntary, seats2.End(id2, 5).Reason);
        unconfirmedTouchdownApi.NextInspectState = new(FlightPhase.Grounded, FlightResult.NotReady, 2, Vector3.Zero, 0f);
        Step(seats2);
        Assert.Equal(RideStatus.Exiting, seats2.Inspect(id2, 5).Status);
        Assert.Equal(RideReason.Unavailable, seats2.Inspect(id2, 5).Reason);
        Assert.Equal(["lease", "force"], binding2.Trace);

        // 3. Stuck touchdown timeout (Phase == TimedOut, latched Result == LandingAborted) forces recovery with TimedOut.
        var stuckTouchdownApi = new FakeFlightApi
        {
            Position = new WorldPosition(10, 10, 10),
            NextInspectState = new(FlightPhase.Airborne, FlightResult.Accepted, 2, Vector3.Zero, 8f),
            NextLandState = new(FlightPhase.Landing, FlightResult.Accepted, 2, Vector3.Zero, 8f),
        };
        var (seats3, binding3, id3) = ActivateFlight(new RideFlight(RideFlightMode.Momentum), stuckTouchdownApi);
        Assert.Equal(RideReason.Voluntary, seats3.End(id3, 5).Reason);
        stuckTouchdownApi.NextInspectState = new(FlightPhase.TimedOut, FlightResult.LandingAborted, 2, Vector3.Zero, -1f);
        Step(seats3);
        Assert.Equal(RideStatus.Exiting, seats3.Inspect(id3, 5).Status);
        Assert.Equal(RideReason.TimedOut, seats3.Inspect(id3, 5).Reason);
        Assert.Equal(["lease", "force"], binding3.Trace);

        // 4. Zero TransitionSequence on an active grant is treated as lost authority.
        var zeroSeqApi = new FakeFlightApi();
        var (seats4, binding4, id4) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), zeroSeqApi);
        binding4.Snapshot = RiddenGrant(transition: 0);
        Step(seats4);
        Assert.Equal(RideStatus.Exiting, seats4.Inspect(id4, 5).Status);
        Assert.Equal(RideReason.AuthorityLost, seats4.Inspect(id4, 5).Reason);
        Assert.Equal(["lease", "force"], binding4.Trace);
    }

    [Fact]
    public void VoluntaryEndDuringBrokenSessionOrLostAuthorityForcesTeardownInsteadOfLanding()
    {
        // 1. Disconnected active airborne ride calling End() before Step must not invoke LandFlight.
        var api1 = new FakeFlightApi();
        var (seats1, binding1, id1) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api1);
        binding1.ValidationFailure = RideReason.Disconnected;
        var end1 = seats1.End(id1, 5);
        Assert.Equal(0, api1.LandCalls);
        Assert.Equal(RideStatus.Exiting, end1.Status);
        Assert.Equal(RideReason.Disconnected, end1.Reason);
        Assert.Equal(["lease", "force"], binding1.Trace);

        // 2. Authority loss while LandingPending calling End() before Step must cancel landing and force teardown now.
        var api2 = new FakeFlightApi();
        var (seats2, binding2, id2) = ActivateFlight(new RideFlight(RideFlightMode.Hover, ValidProfile), api2);
        Assert.Equal(RideReason.Voluntary, seats2.End(id2, 5).Reason);
        binding2.Authority = RideAuthority.Lost;
        var end2 = seats2.End(id2, 5);
        Assert.Equal(RideStatus.Exiting, end2.Status);
        Assert.Equal(RideReason.AuthorityLost, end2.Reason);
        Assert.Equal(["cancel-landing", "lease", "force"], binding2.Trace);

        // 3. Action hold loss while LandingPending calling End() before Step must cancel landing and force teardown now.
        var api3 = new FakeFlightApi();
        var (seats3, binding3, id3) = ActivateFlight(new RideFlight(RideFlightMode.Momentum), api3);
        Assert.Equal(RideReason.Voluntary, seats3.End(id3, 5).Reason);
        binding3.ActionsInstalled = false;
        var end3 = seats3.End(id3, 5);
        Assert.Equal(RideStatus.Exiting, end3.Status);
        Assert.Equal(RideReason.ActionsUnavailable, end3.Reason);
        Assert.Equal(["cancel-landing", "lease", "force"], binding3.Trace);
    }
}

public sealed unsafe class RideSeatFlightAdmissionTests : FakeTableTest
{
    private sealed class FakeSerials : IEntitySerialSource
    {
        public bool TryGetSerial(EntityId entity, out ulong serial)
        {
            serial = entity.Value;
            return entity.Value != 0;
        }
    }

    private readonly IEntitySerialSource? _prevEntities = IdentitySources.Entities;
    private static PlayerStates.Native.InputSessionData _session;
    private static bool _hasSession;
    private static uint _inputFields;
    private static bool _labAvailable;
    private static LabBotNative.Info _bot;
    private static bool _hasBot;
    private static int _openCalls;
    private static ulong? _overridePlayerStamp;
    private static double _bodyX = 50;
    private static ulong _nextReq = 1;
    private static ulong _nextLease = 100;
    private static int _releaseControlCalls, _releaseBodyCalls;
    private static bool _leaseReleased;
    private static Players.NativePlayer _player;
    private static bool _hasPlayer;
    private static bool _hosting;

    // kiln.players' table up to the members RideSeats reads (Get), laid out as Players.Table.
    [StructLayout(LayoutKind.Sequential)]
    private struct FakePlayersTable
    {
        public ServiceHeader Header;
        public nint Status, List;
        public delegate* unmanaged[Cdecl]<uint, Players.NativePlayer*, int> Get;
        public nint FindName, FindSteamId, Position, Events, LastSeq, Subscribe, Unsubscribe, RawSlot, ReplayLog, ProbePosition;
    }

    // kiln.client's table: State only (hosting, the local player).
    [StructLayout(LayoutKind.Sequential)]
    private struct FakeClientState
    {
        public uint Size, Side, Session, Generation, LocalPlayer, Flags, ClientSession, ServerSession;
        public ulong ClientSteps, ServerSteps;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeClientTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<FakeClientState*, int> State;
        public nint SubscribeTick, Unsubscribe, Post, OnClientThread, ClientWorld;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePlayerGet(uint entity, Players.NativePlayer* outPlayer)
    {
        if (!_hasPlayer || entity != _player.Entity) return 2;  // NotFound
        *outPlayer = _player;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeClientStateFn(FakeClientState* state)
    {
        state->Side = 1;
        state->Session = _hosting ? 2u : 0u;  // ClientState.Hosting
        state->LocalPlayer = 1;
        state->Flags = 1;
        return 0;
    }

    private void ServePlayersAndClient()
    {
        var players = Alloc<FakePlayersTable>();
        players->Header = new ServiceHeader { Size = (uint)sizeof(FakePlayersTable), Version = 1 };
        players->Get = &FakePlayerGet;
        var playersField = typeof(Players).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Players), "_table", Pointer.Box(null, playersField.FieldType));
        Swap(typeof(Players), "_looked", false);
        Backend.Tables["kiln.players"] = (nint)players;

        var client = Alloc<FakeClientTable>();
        client->Header = new ServiceHeader { Size = (uint)sizeof(FakeClientTable), Version = 1 };
        client->State = &FakeClientStateFn;
        var clientField = typeof(Client).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(typeof(Client), "_table", Pointer.Box(null, clientField.FieldType));
        Backend.Tables["kiln.client"] = (nint)client;
    }

    private static Players.NativePlayer InGamePlayer(uint entity = 1, uint handle = 64, ulong joined = 10) => new()
    {
        Size = (uint)sizeof(Players.NativePlayer),
        Entity = entity,
        Slot = entity - 1,
        State = 2,       // InGame
        Flags = 0x10,    // the game's player record
        Handle = handle,
        JoinedStep = joined,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeControlBodyKey
    {
        public ulong WorldEpoch, BodyGeneration;
        public uint Entity, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeControlRequest
    {
        public uint Size, Role;
        public FakeControlBodyKey Body;
        public ulong RequestId;
        public uint Flags, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeControlState
    {
        public uint Size, LeaseState, Result, RequestedRole, EffectiveRole, ChangedMask;
        public FakeControlBodyKey Body;
        public ulong Lease, WinningLease, RequestId, TransitionSequence, NoticeSequence;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeControlTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, FakeControlBodyKey*, int> BindBody;
        public delegate* unmanaged[Cdecl]<ulong, FakeControlRequest*, FakeControlState*, int> AcquireControl;
        public delegate* unmanaged[Cdecl]<ulong, ulong, FakeControlState*, int> QueryControl;
        public delegate* unmanaged[Cdecl]<ulong, ulong, FakeControlBodyKey, ulong, uint*, int> CanDrive;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> ReleaseControl;
        public delegate* unmanaged[Cdecl]<ulong, FakeControlState*, uint, uint*, uint*, int> Notices;
        public delegate* unmanaged[Cdecl]<FakeControlBodyKey, uint, int> Quarantine;
        public delegate* unmanaged[Cdecl]<ulong, FakeControlBodyKey, int> BodyRetired;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint> RootPolicy;
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> NextRequest;
        public delegate* unmanaged[Cdecl]<ulong, FakeControlBodyKey, int> ReleaseBody;
    }

    public override void Dispose()
    {
        Mod.Retire();
        IdentitySources.Entities = _prevEntities;
        _overridePlayerStamp = null;
        _bodyX = 50;
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeInputFields() => _inputFields;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInputSession(uint entity, PlayerStates.Native.InputSessionData* outSession)
    {
        if (!_hasSession || entity != _session.Entity) return PlayerStates.Native.NotFound;
        *outSession = _session;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReadInput(PlayerStates.Native.InputSessionData* session, PlayerStates.Native.InputSampleData* sample)
    {
        sample->Status = (uint)PlayerInputStatus.Stale;
        return PlayerStates.Native.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBotStatus(LabBotNative.Status* status)
    {
        status->Available = _labAvailable ? 1u : 0u;
        return LabBotNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBotList(LabBotNative.Info* list, uint capacity, uint* count)
    {
        if (!_hasBot || capacity == 0)
        {
            *count = 0;
            return LabBotNative.Ok;
        }
        list[0] = _bot;
        *count = 1;
        return LabBotNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAttachOpen(ulong owner, uint entity, AttachmentNative.Key* key)
    {
        _openCalls++;
        var stamp = entity <= 1023
            ? (_overridePlayerStamp ?? RideSeats.ExpectedPlayerStamp(new PlayerInputSession(_session)))
            : 0UL;
        *key = new AttachmentNative.Key { Entity = entity, Generation = 7, World = 99, PlayerSession = stamp };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAttachForceEnd(ulong owner, ulong handle, AttachmentNative.State* state) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWorldPosition(uint entity, WorldNative.Vec3* pos)
    {
        *pos = entity <= 1023 ? new WorldNative.Vec3 { X = 0, Y = 0, Z = 0 } : new WorldNative.Vec3 { X = _bodyX, Y = 0, Z = 0 };
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeWorldTransform(uint entity, WorldNative.Transform* xform)
    {
        *xform = default;
        xform->Position = entity <= 1023 ? new WorldNative.Vec3 { X = 0, Y = 0, Z = 0 } : new WorldNative.Vec3 { X = _bodyX, Y = 0, Z = 0 };
        xform->Rotation[3] = 1f;
        xform->Scale[0] = xform->Scale[1] = xform->Scale[2] = 1f;
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeNextRequest(ulong owner, ulong* id)
    {
        *id = ++_nextReq;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeBindBody(ulong owner, uint entity, uint kind, uint retire, FakeControlBodyKey* key)
    {
        *key = new FakeControlBodyKey { WorldEpoch = 99, BodyGeneration = 7, Entity = entity };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAcquireControl(ulong owner, FakeControlRequest* req, FakeControlState* state)
    {
        _leaseReleased = false;
        *state = new FakeControlState
        {
            Size = (uint)sizeof(FakeControlState),
            LeaseState = (uint)ControlLeaseState.Pending,
            Result = (uint)ControlResultCode.None,
            RequestedRole = req->Role,
            Body = req->Body,
            Lease = ++_nextLease,
            RequestId = req->RequestId,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeQueryControl(ulong owner, ulong lease, FakeControlState* state)
    {
        *state = new FakeControlState
        {
            Size = (uint)sizeof(FakeControlState),
            LeaseState = (uint)(_leaseReleased ? ControlLeaseState.Released : ControlLeaseState.Pending),
            Result = (uint)(_leaseReleased ? ControlResultCode.Canceled : ControlResultCode.None),
            RequestedRole = (uint)ControlRole.Ridden,
            Body = new FakeControlBodyKey { WorldEpoch = 99, BodyGeneration = 7, Entity = 4096 },
            Lease = lease,
            RequestId = _nextReq,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReleaseControl(ulong owner, ulong lease)
    {
        _leaseReleased = true;
        _releaseControlCalls++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReleaseBody(ulong owner, FakeControlBodyKey key)
    {
        _releaseBodyCalls++;
        return 0;
    }

    private void InstallFakeTables()
    {
        _hasPlayer = false;
        _hosting = false;
        _openCalls = 0;
        _overridePlayerStamp = null;
        _bodyX = 50;
        _releaseControlCalls = _releaseBodyCalls = 0;
        _leaseReleased = false;
        IdentitySources.Entities = new FakeSerials();
        var ps = Alloc<PlayerStates.Native.Table>();
        ps->Header = new ServiceHeader { Size = (uint)sizeof(PlayerStates.Native.Table), Version = 1 };
        ps->InputFields = &FakeInputFields;
        ps->InputSession = &FakeInputSession;
        ps->ReadInput = &FakeReadInput;
        Swap(typeof(PlayerStates), "_looked", false);
        Serve("kiln.playerstate", ps, typeof(PlayerStates), "_table");

        var lab = Alloc<LabBotNative.Table>();
        lab->Header = new ServiceHeader { Size = (uint)sizeof(LabBotNative.Table), Version = 1 };
        lab->StatusFn = &FakeBotStatus;
        lab->List = &FakeBotList;
        Swap(typeof(LabBotNative), "_looked", false);
        Serve("kiln.labbot", lab, typeof(LabBotNative), "_table");

        var attach = Alloc<AttachmentNative.ForceTable>();
        attach->Prefix.Header = new ServiceHeader { Size = (uint)sizeof(AttachmentNative.ForceTable), Version = 1 };
        attach->Prefix.Open = &FakeAttachOpen;
        attach->ForceEnd = &FakeAttachForceEnd;
        Backend.Tables["kiln.attachments"] = (nint)attach;

        var cc = Alloc<FakeControlTable>();
        cc->Header = new ServiceHeader { Size = (uint)sizeof(FakeControlTable), Version = 1 };
        cc->BindBody = &FakeBindBody;
        cc->AcquireControl = &FakeAcquireControl;
        cc->QueryControl = &FakeQueryControl;
        cc->ReleaseControl = &FakeReleaseControl;
        cc->NextRequest = &FakeNextRequest;
        cc->ReleaseBody = &FakeReleaseBody;
        var ccNative = typeof(CreatureControl).Assembly.GetType("Kiln.CreatureControlNative")!;
        var ccField = ccNative.GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        Swap(ccNative, "_table", Pointer.Box(null, ccField.FieldType));
        Swap(ccNative, "_tableOverridden", false);
        Backend.Tables["kiln.creature_control"] = (nint)cc;

        var world = Alloc<WorldNative.Table>();
        world->Header = new ServiceHeader { Size = (uint)sizeof(WorldNative.Table), Version = WorldNative.Version };
        world->GetPosition = &FakeWorldPosition;
        world->GetTransform = &FakeWorldTransform;
        Swap(typeof(WorldNative), "_looked", false);
        Serve(WorldNative.Name, world, typeof(WorldNative), "_table");
    }

    [Fact]
    public void BoardRefusesRealAndMismatchedPlayersBeforeCaptureAndFailsClosedWithoutFlightCapabilities()
    {
        InstallFakeTables();
        var body = new AttachmentEntity(new AttachmentNative.Key { Entity = 4096, Generation = 7, World = 99 });
        var rider = new EntityId(1);
        var hoverSeat = new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10f, true)
            { Flight = new RideFlight(RideFlightMode.Hover, new FlightProfile(6f, 4f, 20f, 24f)) };
        var defaultMomentumSeat = hoverSeat with { Flight = new RideFlight(RideFlightMode.Momentum) };

        // 1. Real joined/hosted player (valid input session, no matching lab bot) on a flying seat while players' flight
        //    (creature_control.flight.ridden) is off: ProtectionUnavailable before Attachments.Capture or any seat/lease work.
        _hasSession = true;
        _session = new PlayerStates.Native.InputSessionData { WorldSession = 99, JoinedStep = 10, Entity = 1, Connection = 64, Peer = 77 };
        _inputFields = (uint)(PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump | PlayerInputFields.Sneak);
        _labAvailable = false;
        _hasBot = false;

        // 0. Without kiln.world's attachments.player row (player carry off, protection missing, a held fault) nothing
        //    is admitted: ProtectionUnavailable before any capture, whatever the seat.
        var groundRoot = new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10f, true);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(groundRoot, rider).Reason);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Assert.Equal(0, _openCalls);
        Backend.Features.Add(RideSeats.PlayerCarryCapability);

        var nonLabHover = RideSeats.Board(hoverSeat, rider);
        Assert.Equal(RideStatus.Refused, nonLabHover.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, nonLabHover.Reason);
        Assert.Equal(0, _openCalls);

        var nonLabMomentum = RideSeats.Board(defaultMomentumSeat, rider);
        Assert.Equal(RideStatus.Refused, nonLabMomentum.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, nonLabMomentum.Reason);
        Assert.Equal(0, _openCalls);

        // 2. Invalid flight configuration returns InvalidSeat even when the player is not a lab bot.
        var badSeat = hoverSeat with { Flight = default(RideFlight) };
        var bad = RideSeats.Board(badSeat, rider);
        Assert.Equal(RideStatus.Refused, bad.Status);
        Assert.Equal(RideReason.InvalidSeat, bad.Reason);
        Assert.Equal(0, _openCalls);

        // 3. A lab server with a bot whose Connection/Peer does NOT match the player still refuses ProtectionUnavailable.
#pragma warning disable KILNX001
        Backend.Features.Add(LabBots.Capability);
        _labAvailable = true;
        _hasBot = true;
        _bot = new LabBotNative.Info
        {
            Size = (uint)sizeof(LabBotNative.Info),
            Id = 1,
            Phase = (uint)LabBotPhase.InGame,
            Slot = 0,
            Entity = 1,
            Machine = 77,
            Player = 128, // mismatched connection!
            JoinedStep = 10,
            InGameStep = 12,
        };
#pragma warning restore KILNX001
        var mismatched = RideSeats.Board(hoverSeat, rider);
        Assert.Equal(RideStatus.Refused, mismatched.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, mismatched.Reason);
        Assert.Equal(0, _openCalls);

        // 4. A root ground seat (Flight == null): a live bot holds the slot but is not this session, so the rider is
        //    neither that lab bot nor a player; the seat's admission check refuses it (after capture).
        var groundRootSeat = new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10f, true);
        var groundRefused = RideSeats.Board(groundRootSeat, rider);
        Assert.Equal(RideStatus.Refused, groundRefused.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, groundRefused.Reason);
        Assert.True(_openCalls > 0);
        _openCalls = 0;

        // 5. An animated point ground seat needs an admitted rider before any capture.
        var groundPointSeat = new RideSeat(body, new AttachmentOffset(Vector3.Zero, Quaternion.Identity), 10f, false)
            { Target = AttachmentTarget.Point(2) };
        var pointRefused = RideSeats.Board(groundPointSeat, rider);
        Assert.Equal(RideStatus.Refused, pointRefused.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, pointRefused.Reason);
        Assert.Equal(0, _openCalls);

        // 6. Matching synthetic lab bot with all flight capabilities reaches range check (OutOfRange without nearby positions).
        _bot.Player = 64;
        Backend.Features.Add(RideSeats.FlightRiddenCapability);
        Backend.Features.Add("attachments.root");
        Backend.Features.Add("creature_control");
        Backend.Features.Add("creature_control.flight");
        Backend.Features.Add("creature_control.flight.landing");
        Backend.Features.Add("creature_control.flight.profiles");
        Assert.Equal(RideReason.OutOfRange, RideSeats.Board(hoverSeat, rider).Reason);
        Assert.Equal(RideReason.OutOfRange, RideSeats.Board(defaultMomentumSeat, rider).Reason);
        Assert.True(_openCalls > 0);

        // 7. Dropping each required gate individually fails closed: players' flight as ProtectionUnavailable, the rest as
        //    Unavailable.
        Backend.Features.Remove(RideSeats.FlightRiddenCapability);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Backend.Features.Add(RideSeats.FlightRiddenCapability);

        Backend.Features.Remove("creature_control");
        Assert.Equal(RideReason.Unavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Backend.Features.Add("creature_control");

        Backend.Features.Remove("creature_control.flight");
        Assert.Equal(RideReason.Unavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Backend.Features.Add("creature_control.flight");

        Backend.Features.Remove("creature_control.flight.landing");
        Assert.Equal(RideReason.Unavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Backend.Features.Add("creature_control.flight.landing");

        // Declared default profile requires creature_control.flight.profiles; explicit profile still passes to range check.
        Backend.Features.Remove("creature_control.flight.profiles");
        Assert.Equal(RideReason.Unavailable, RideSeats.Board(defaultMomentumSeat, rider).Reason);
        Assert.Equal(RideReason.OutOfRange, RideSeats.Board(hoverSeat, rider).Reason);
        Backend.Features.Add("creature_control.flight.profiles");

        // Missing vertical flight input field (Sneak) fails closed with Unavailable.
        _inputFields = (uint)(PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump);
        Assert.Equal(RideReason.Unavailable, RideSeats.Board(hoverSeat, rider).Reason);
    }

    [Fact]
    public void BoardEnforcesExactLabRiderIdentityStampWorldBrokerAndPinsReplacementBot()
    {
        InstallFakeTables();
        var body = new AttachmentEntity(new AttachmentNative.Key { Entity = 4096, Generation = 7, World = 99 });
        var rider = new EntityId(1);
        var hoverSeat = new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10f, true)
            { Flight = new RideFlight(RideFlightMode.Hover, new FlightProfile(6f, 4f, 20f, 24f)) };

#pragma warning disable KILNX001
        Backend.Features.Add(RideSeats.PlayerCarryCapability);
        Backend.Features.Add(LabBots.Capability);
        Backend.Features.Add(RideSeats.FlightRiddenCapability);
        Backend.Features.Add("attachments.root");
        Backend.Features.Add("creature_control");
        Backend.Features.Add("creature_control.flight");
        Backend.Features.Add("creature_control.flight.landing");
        Backend.Features.Add("creature_control.flight.profiles");
        _labAvailable = true;
        _hasSession = true;
        _hasBot = true;
        _inputFields = (uint)(PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump | PlayerInputFields.Sneak);

        // Connection low-6-bit slot mismatch (55 & 63 != 0 for Entity 1) must fail closed before capture.
        _session = new PlayerStates.Native.InputSessionData { WorldSession = 99, JoinedStep = 10, Entity = 1, Connection = 55, Peer = 77 };
        _bot = new LabBotNative.Info
        {
            Size = (uint)sizeof(LabBotNative.Info),
            Id = 1,
            Phase = (uint)LabBotPhase.InGame,
            Slot = 0,
            Entity = 1,
            Machine = 77,
            Player = 55,
            JoinedStep = 10,
            InGameStep = 12,
        };
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Assert.Equal(0, _openCalls);

        // Wrong slot, zero Id, zero JoinedStep, InGameStep < JoinedStep, or zero Peer all refuse ProtectionUnavailable.
        _session = new PlayerStates.Native.InputSessionData { WorldSession = 99, JoinedStep = 10, Entity = 1, Connection = 64, Peer = 77 };
        _bot.Player = 64;

        _bot.Slot = 1;
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        _bot.Slot = 0;

        _bot.Id = 0;
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        _bot.Id = 1;

        _bot.JoinedStep = 0;
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        _bot.JoinedStep = 10;

        _bot.InGameStep = 9;
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        _bot.InGameStep = 12;

        _session.Peer = 0;
        _bot.Machine = 0;
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hoverSeat, rider).Reason);
        _session.Peer = 77;
        _bot.Machine = 77;
        Assert.Equal(0, _openCalls);

        // Cross-world InputSession fails closed with Stale before capture.
        _session.WorldSession = 98;
        Assert.Equal(RideReason.Stale, RideSeats.Board(hoverSeat, rider).Reason);
        Assert.Equal(0, _openCalls);
        _session.WorldSession = 99;

        // Torn capture whose PlayerSession stamp does not match InputSession fails closed with Stale.
        _overridePlayerStamp = 555UL;
        Assert.Equal(RideReason.Stale, RideSeats.Board(hoverSeat, rider).Reason);
        _overridePlayerStamp = null;

        // Missing operational broker capability ("creature_control") fails closed with Unavailable even when in range.
        _bodyX = 2;
        Backend.Features.Remove("creature_control");
        Assert.Equal(RideReason.Unavailable, RideSeats.Board(hoverSeat, rider).Reason);
        Backend.Features.Add("creature_control");

        // Exact bot boards cleanly, then a replacement bot reusing (Entity, Slot, Machine, Connection) with a new Id
        // must immediately fail Validate and roll back the lease with ProtectionUnavailable!
        var boarding = RideSeats.Board(hoverSeat, rider);
        Assert.Equal(RideStatus.Boarding, boarding.Status);
        Assert.Equal(0, _releaseControlCalls);

        _bot.Id = 2;
        Step();
        var afterReplacement = RideSeats.Inspect(boarding.Id);
        Assert.Equal(RideStatus.Ended, afterReplacement.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, afterReplacement.Reason);
        Assert.Equal(1, _releaseControlCalls);
        // The seat releases during its pump. The broker sees the terminal state on the next poll.
        Step();
        Assert.Equal(1, _releaseBodyCalls);
#pragma warning restore KILNX001
    }

    [Fact]
    public void BoardAdmitsTheExactInGamePlayerOnGroundSeatsAndEndsWhenTheRecordChanges()
    {
        InstallFakeTables();
        ServePlayersAndClient();
        var body = new AttachmentEntity(new AttachmentNative.Key { Entity = 4096, Generation = 7, World = 99 });
        var rider = new EntityId(1);
        var root = new RideSeat(body, new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity), 10f, true);
        var point = new RideSeat(body, new AttachmentOffset(Vector3.Zero, Quaternion.Identity), 10f, false)
            { Target = AttachmentTarget.Point(2) };
        var hover = root with { Flight = new RideFlight(RideFlightMode.Hover, new FlightProfile(6f, 4f, 20f, 24f)) };

        Backend.Features.Add("attachments.root");
        Backend.Features.Add("attachments.slot");
        Backend.Features.Add("creature_control");
        Backend.Features.Add("creature_control.ground");
        Backend.Features.Add("creature_control.flight");
        Backend.Features.Add("creature_control.flight.landing");
        Backend.Features.Add("creature_control.flight.profiles");
        _hasSession = true;
        _session = new PlayerStates.Native.InputSessionData { WorldSession = 99, JoinedStep = 10, Entity = 1, Connection = 64, Peer = 0 };
        _inputFields = (uint)(PlayerInputFields.Move | PlayerInputFields.Look | PlayerInputFields.Jump | PlayerInputFields.Sneak);
        _labAvailable = false;
        _hasBot = false;
        _hasPlayer = true;
        _player = InGamePlayer();
        _hosting = true;  // the host's own player (machine 0 on a hosted world)

        // Player carry off (or no protection): refused before capture.
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(root, rider).Reason);
        Assert.Equal(0, _openCalls);
        Backend.Features.Add(RideSeats.PlayerCarryCapability);

        // The game's record must be this session's: same slot, connection and join, in game.
        _player = InGamePlayer(joined: 9);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(point, rider).Reason);
        _player = InGamePlayer(handle: 128);
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(point, rider).Reason);
        _player = InGamePlayer();
        _player.State = 3;  // leaving
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(point, rider).Reason);
        _player = InGamePlayer();
        _hasPlayer = false;
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(point, rider).Reason);
        _hasPlayer = true;
        Assert.Equal(0, _openCalls);

        // A player's flying seat is refused before capture while players' flight is off.
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(hover, rider).Reason);
        Assert.Equal(0, _openCalls);

        // Root and animated point seats admit the exact player and reach the ordinary checks.
        Assert.Equal(RideReason.OutOfRange, RideSeats.Board(root, rider).Reason);
        Assert.Equal(RideReason.OutOfRange, RideSeats.Board(point, rider).Reason);
        Assert.True(_openCalls > 0);
        Backend.Features.Remove("attachments.slot");
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(point, rider).Reason);
        Backend.Features.Add("attachments.slot");

        // On both frames a joined player needs the exact ready peer and matching mod.
        // The authorized peer still cannot board from 50 m away.
        _hosting = false;
        _session.Peer = 77;
        var peer = new NetPeer(77) { Player = rider };
        Swap(typeof(NetEngine), "_serverSnapshot", new[] { peer });
        foreach (var seat in new[] { root, point })
        {
            peer.State = NetPeerState.Connecting;
            peer.Mods = [new(Mod.Info.Id, Mod.Info.Version, ModSide.Both)];
            Assert.Equal(RideReason.Ineligible, RideSeats.Board(seat, rider).Reason);
            peer.State = NetPeerState.Ready;
            peer.Mods = [];
            Assert.Equal(RideReason.Ineligible, RideSeats.Board(seat, rider).Reason);
            peer.Mods = [new(Mod.Info.Id, "wrong-version", ModSide.Both)];
            Assert.Equal(RideReason.Ineligible, RideSeats.Board(seat, rider).Reason);
            peer.Mods = [new(Mod.Info.Id, Mod.Info.Version, ModSide.Both)];
            _session.Peer = 78;
            Assert.Equal(RideReason.Ineligible, RideSeats.Board(seat, rider).Reason);
            _session.Peer = 77;
            Assert.Equal(RideReason.OutOfRange, RideSeats.Board(seat, rider).Reason);
        }
        _session.Peer = 0;
        _hosting = true;

#pragma warning disable KILNX001
        // On a lab server a live bot holding the slot that is not this session refuses the player source.
        Backend.Features.Add(LabBots.Capability);
        _labAvailable = true;
        _hasBot = true;
        _bot = new LabBotNative.Info
        {
            Size = (uint)sizeof(LabBotNative.Info),
            Id = 1,
            Phase = (uint)LabBotPhase.Loading,
            Slot = 0,
            Machine = 77,
            Player = 64,
            JoinedStep = 10,
        };
        Assert.Equal(RideReason.ProtectionUnavailable, RideSeats.Board(root, rider).Reason);
        // A bot that left keeps its row but no longer holds the slot.
        _bot.Phase = (uint)LabBotPhase.Left;
        Assert.Equal(RideReason.OutOfRange, RideSeats.Board(root, rider).Reason);
        _hasBot = false;
#pragma warning restore KILNX001

        // In range the player boards; a changed record (another join under the same session) ends it at once.
        _bodyX = 2;
        var boarding = RideSeats.Board(root, rider);
        Assert.Equal(RideStatus.Boarding, boarding.Status);
        Assert.Equal(0, _releaseControlCalls);
        _player = InGamePlayer(joined: 11);
        Step();
        var after = RideSeats.Inspect(boarding.Id);
        Assert.Equal(RideStatus.Ended, after.Status);
        Assert.Equal(RideReason.ProtectionUnavailable, after.Reason);
        Assert.Equal(1, _releaseControlCalls);
        Step();
        Assert.Equal(1, _releaseBodyCalls);
    }
}

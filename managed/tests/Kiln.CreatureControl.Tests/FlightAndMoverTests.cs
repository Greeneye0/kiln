// SPDX-License-Identifier: MIT
// Offline tests for managed Kiln.CreatureControl flight, landing, ground-drive, and no-AI ground mover surfaces:
// argument & range checks, [TickThreadOnly] enforcement, short/null native table handling, capability gating, and
// full 152-byte LandingTable marshaling via UnmanagedCallersOnly stubs.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreatureControlTests;

public sealed unsafe class FlightAndMoverTests
{
    private static readonly ControlLeaseSnapshot SampleAuthority = new(
        new ControlBodyKey(7, 42, new EntityId(2050)),
        new ControlLeaseId(101),
        new ControlLeaseId(101),
        new ControlRequestId(9),
        ControlRole.PetFollow,
        ControlRole.PetFollow,
        ControlLeaseState.Active,
        ControlResultCode.Granted,
        TransitionSequence: 3,
        NoticeSequence: 5,
        ChangedMask: 1,
        Reason: string.Empty);

    private static readonly FlightProfile ValidProfile = new(6, 4, 20, 14);
    private static readonly FlightMomentum ValidMomentum = new(2, 90);

    private sealed class StubState
    {
        public int DriveGroundCalls;
        public CreatureControlNative.GroundCommand LastGroundCommand;
        public uint NextGroundResult;

        public bool PendingMover;
        public int SpawnMoverCalls;
        public CreatureControlNative.MoverSpawnCommand LastMoverSpawn;
        public int NextSpawnRc = CreatureControlNative.Ok;
        public ulong NextSpawnLease = 555;
        public string NextSpawnReason = "";

        public int RetireMoverCalls;
        public CreatureControlNative.BodyKey LastRetireBody;
        public int NextRetireRc = CreatureControlNative.Ok;

        public int ReleaseBodyCalls;
        public CreatureControlNative.BodyKey LastReleasedBody;

        public int StartCalls;
        public CreatureControlNative.FlightAuthority LastFlightAuthority;
        public bool LastStartHadProfile;
        public CreatureControlNative.FlightProfile LastStartProfile;
        public CreatureControlNative.FlightState NextFlightState;

        public int DriveFlightCalls;
        public CreatureControlNative.FlightCommand LastFlightCommand;
        public uint NextFlightDriveResult;

        public int InspectFlightCalls;
        public int LandFlightCalls;
        public CreatureControlNative.FlightSite LastLandSite;
    }

    private static StubState? _stub;

    // Kiln.CreatureControl's leases are static and its tick runs in every harness: a lease an earlier test left ends at the first
    // step on this table, and its release and its body's go through these two. A null one there is a segfault, not a failed test.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubReleaseControl(ulong owner, ulong lease) => CreatureControlNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubReleaseBody(ulong owner, CreatureControlNative.BodyKey body)
    {
        if (_stub is { } s)
        {
            s.ReleaseBodyCalls++;
            s.LastReleasedBody = body;
        }
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubQueryControl(ulong owner, ulong lease, CreatureControlNative.State* state)
    {
        if (_stub is not { PendingMover: true } s || lease != s.NextSpawnLease) return CreatureControlNative.NotFound;
        state->Lease = lease;
        state->LeaseState = (uint)ControlLeaseState.Pending;
        state->RequestedRole = (uint)ControlRole.Vehicle;
        state->Body = new CreatureControlNative.BodyKey { WorldEpoch = 7, BodyGeneration = 99, Entity = 3001 };
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubNotices(ulong owner, CreatureControlNative.State* states, uint cap, uint* written, uint* resync)
    {
        if (written != null) *written = 0;
        if (resync != null) *resync = 0;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubDriveGround(ulong owner, CreatureControlNative.GroundCommand* cmd, uint* result)
    {
        var s = _stub!;
        s.DriveGroundCalls++;
        s.LastGroundCommand = *cmd;
        *result = s.NextGroundResult;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubSpawnMover(ulong owner, CreatureControlNative.MoverSpawnCommand* cmd, CreatureControlNative.State* state)
    {
        var s = _stub!;
        s.SpawnMoverCalls++;
        s.LastMoverSpawn = *cmd;
        if (s.NextSpawnRc != CreatureControlNative.Ok) return s.NextSpawnRc;
        *state = default;
        state->Size = (uint)sizeof(CreatureControlNative.State);
        state->Body = new CreatureControlNative.BodyKey { WorldEpoch = 7, BodyGeneration = 99, Entity = 3001 };
        state->Lease = s.NextSpawnLease;
        state->WinningLease = s.NextSpawnLease;
        state->LeaseState = s.NextSpawnLease != 0 ? (uint)ControlLeaseState.Pending : (uint)ControlLeaseState.Failed;
        state->Result = s.NextSpawnLease != 0 ? (uint)ControlResultCode.Granted : (uint)ControlResultCode.AiInhibited;
        state->RequestedRole = (uint)ControlRole.Vehicle;
        state->EffectiveRole = (uint)ControlRole.Vehicle;
        var bytes = Encoding.UTF8.GetBytes(s.NextSpawnReason);
        for (var i = 0; i < bytes.Length && i < 159; i++) state->Reason[i] = bytes[i];
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubRetireMover(ulong owner, CreatureControlNative.BodyKey body)
    {
        var s = _stub!;
        s.RetireMoverCalls++;
        s.LastRetireBody = body;
        return s.NextRetireRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubStartFlight(ulong owner, CreatureControlNative.FlightAuthority* auth,
                                       CreatureControlNative.FlightProfile* profile, CreatureControlNative.FlightState* state)
    {
        var s = _stub!;
        s.StartCalls++;
        s.LastFlightAuthority = *auth;
        s.LastStartHadProfile = profile != null;
        s.LastStartProfile = profile != null ? *profile : default;
        *state = s.NextFlightState;
        state->Size = (uint)sizeof(CreatureControlNative.FlightState);
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubDriveFlight(ulong owner, CreatureControlNative.FlightCommand* cmd, uint* result)
    {
        var s = _stub!;
        s.DriveFlightCalls++;
        s.LastFlightCommand = *cmd;
        *result = s.NextFlightDriveResult;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubInspectFlight(ulong owner, CreatureControlNative.FlightAuthority* auth, CreatureControlNative.FlightState* state)
    {
        var s = _stub!;
        s.InspectFlightCalls++;
        s.LastFlightAuthority = *auth;
        *state = s.NextFlightState;
        state->Size = (uint)sizeof(CreatureControlNative.FlightState);
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StubLandFlight(ulong owner, CreatureControlNative.FlightAuthority* auth,
                                      CreatureControlNative.FlightSite* site, CreatureControlNative.FlightState* state)
    {
        var s = _stub!;
        s.LandFlightCalls++;
        s.LastFlightAuthority = *auth;
        s.LastLandSite = *site;
        *state = s.NextFlightState;
        state->Size = (uint)sizeof(CreatureControlNative.FlightState);
        return CreatureControlNative.Ok;
    }

    private static CreatureControlNative.LandingTable MakeFullTable(uint size)
    {
        var t = new CreatureControlNative.LandingTable();
        t.Flight.Mover.Ground.Base.Header = new ServiceHeader { Size = size, Version = CreatureControlNative.Version };
        t.Flight.Mover.Ground.Base.QueryControl = &StubQueryControl;
        t.Flight.Mover.Ground.Base.Notices = &StubNotices;
        t.Flight.Mover.Ground.Base.ReleaseControl = &StubReleaseControl;
        t.Flight.Mover.Ground.Base.ReleaseBody = &StubReleaseBody;
        t.Flight.Mover.Ground.DriveGround = &StubDriveGround;
        t.Flight.Mover.SpawnMover = &StubSpawnMover;
        t.Flight.Mover.RetireMover = &StubRetireMover;
        t.Flight.Start = &StubStartFlight;
        t.Flight.Drive = &StubDriveFlight;
        t.Flight.Inspect = &StubInspectFlight;
        t.Land = &StubLandFlight;
        return t;
    }

    private static KilnHarness BootHarness()
    {
        var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(2);
        return kiln;
    }

    [Fact]
    public void ArgumentValidationAndTickThreadGuardsRunBeforeTableAccess()
    {
        using var kiln = BootHarness();
        var prev = CreatureControlNative.SwapTableForTest(null, overridden: true);
        try
        {
            kiln.Run(() =>
            {
                Assert.Throws<ArgumentNullException>(() => CreatureControl.StartFlight(null!, ValidProfile));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.StartFlight(null!));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.StartMomentumFlight(null!, ValidProfile, new FlightMomentum(0, 0)));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.StartMomentumFlight(null!));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.DriveFlight(null!, Vector3.Zero, Vector3.Zero));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.InspectFlight(null!));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.LandFlight(null!, new WorldPosition(0, 0, 0)));
                Assert.Throws<ArgumentNullException>(() => CreatureControl.DriveGround(null!, new GroundDriveCommand(Vector2.Zero, Vector2.Zero, GroundGait.Run)));

                // Kiln sets no range of its own (0.2.0-dev.33.28): only a value above zero is one, and the ceiling may be infinite.
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartFlight(SampleAuthority, new FlightProfile(0, 4, 20, 14)));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartFlight(SampleAuthority, new FlightProfile(float.PositiveInfinity, 4, 20, 14)));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartFlight(SampleAuthority, new FlightProfile(6, float.NaN, 20, 14)));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartFlight(SampleAuthority, new FlightProfile(6, 4, 20, -1.5f)));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartMomentumFlight(SampleAuthority, ValidProfile, new FlightMomentum(0, 90)));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartMomentumFlight(SampleAuthority, ValidProfile, new FlightMomentum(2, float.NaN)));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.StartMomentumFlight(SampleAuthority, ValidProfile, new FlightMomentum(float.PositiveInfinity, 90)));

                Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlight(SampleAuthority, new Vector3(float.NaN, 0, 0), Vector3.Zero));
                Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlight(SampleAuthority, Vector3.Zero, new Vector3(0, float.PositiveInfinity, 0)));
                Assert.Throws<ArgumentException>(() => CreatureControl.LandFlight(SampleAuthority, new WorldPosition(double.NaN, 0, 0)));
                Assert.Throws<ArgumentException>(() => CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(new Vector2(float.NaN, 0), Vector2.Zero, GroundGait.Run)));
                Assert.Throws<ArgumentException>(() => CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(Vector2.Zero, Vector2.Zero, (GroundGait)99)));
                foreach (var pivot in new[] { float.NaN, float.NegativeInfinity })
                    Assert.Throws<ArgumentException>(() => CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(Vector2.Zero, Vector2.UnitX, GroundGait.Walk) { Pivot = pivot }));
                foreach (var pivot in new[] { 16.5f, -16.5f })
                    Assert.Equal(GroundDriveResult.Unavailable, CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(Vector2.Zero, Vector2.UnitX, GroundGait.Walk) { Pivot = pivot }));
                Assert.Throws<ArgumentException>(() => CreatureControl.SpawnGroundMover(Guid.Empty, "Cart", new WorldPosition(0, 0, 0)));
                Assert.Throws<ArgumentException>(() => CreatureControl.SpawnGroundMover(Guid.NewGuid(), "  ", new WorldPosition(0, 0, 0)));
                Assert.Throws<ArgumentException>(() => CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", new WorldPosition(double.PositiveInfinity, 0, 0)));
                Assert.Throws<ArgumentException>(() => CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", new WorldPosition(0, 0, 0), float.NaN));
            });

            // Off-tick-thread calls MUST throw InvalidOperationException even when the native table is absent.
            var mover = new GroundMover("Cart", SampleAuthority);
            Exception? threadError = null;
            var worker = new Thread(() =>
            {
                try
                {
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.StartFlight(SampleAuthority, ValidProfile));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.StartFlight(SampleAuthority));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.StartMomentumFlight(SampleAuthority, ValidProfile, ValidMomentum));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.StartMomentumFlight(SampleAuthority));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.DriveFlight(SampleAuthority, Vector3.UnitX, Vector3.UnitX));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.InspectFlight(SampleAuthority));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.LandFlight(SampleAuthority, new WorldPosition(1, 2, 3)));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Run)));
                    Assert.Throws<InvalidOperationException>(() => CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", new WorldPosition(1, 2, 3)));
                    Assert.Throws<InvalidOperationException>(() => mover.Retire());
                }
                catch (Exception e) { threadError = e; }
            });
            worker.Start();
            worker.Join();
            Assert.Null(threadError);
        }
        finally
        {
            CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden);
        }
    }

    [Fact]
    public void NullAndShortTablesReturnUnavailableSafely()
    {
        using var kiln = BootHarness();
        kiln.Capabilities.Override("creature_control.flight.profiles", true);
        var prev = CreatureControlNative.SwapTableForTest(null, overridden: true);
        try
        {
            kiln.Run(() =>
            {
                Assert.Equal(FlightResult.Unavailable, CreatureControl.StartFlight(SampleAuthority, ValidProfile).Result);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.StartFlight(SampleAuthority).Result);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.StartMomentumFlight(SampleAuthority, ValidProfile, ValidMomentum).Result);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.StartMomentumFlight(SampleAuthority).Result);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.DriveFlight(SampleAuthority, Vector3.UnitX, Vector3.UnitX));
                Assert.Equal(FlightResult.Unavailable, CreatureControl.InspectFlight(SampleAuthority).Result);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.LandFlight(SampleAuthority, new WorldPosition(0, 0, 0)).Result);
                Assert.Equal(GroundDriveResult.Unavailable, CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Run)));
                var spawn = CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", new WorldPosition(0, 0, 0));
                Assert.False(spawn.Ok);
                Assert.False(new GroundMover("Cart", SampleAuthority).Retire());
            });

            // A 144-byte FlightTable supports flight ops, while LandFlight returns Unavailable without reading past Header.Size.
            _stub = new StubState
            {
                NextFlightState = new CreatureControlNative.FlightState
                {
                    Phase = (uint)FlightPhase.Airborne,
                    Result = (uint)FlightResult.Accepted,
                    CommandStep = 12,
                    Velocity = new Vector3(1, 2, 3),
                    Clearance = 4.5f,
                },
            };
            var table = MakeFullTable((uint)sizeof(CreatureControlNative.FlightTable));
            CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table, overridden: true);
            kiln.Run(() =>
            {
                var started = CreatureControl.StartFlight(SampleAuthority, ValidProfile);
                Assert.Equal(FlightResult.Accepted, started.Result);
                Assert.Equal(FlightPhase.Airborne, started.Phase);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.LandFlight(SampleAuthority, new WorldPosition(1, 2, 3)).Result);
                Assert.Equal(0, _stub.LandFlightCalls);
            });
        }
        finally
        {
            CreatureControlNative.ReportCapForTest("creature_control.flight.profiles", false);
            _stub = null;
            CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden);
        }
    }

    [Theory]
    [InlineData("retire")]
    [InlineData("drive")]
    [InlineData("query")]
    [InlineData("inspect")]
    [InlineData("steer")]
    public void AdmissionRequiresTheRestOfTheController(string missing)
    {
        using var kiln = BootHarness();
        _stub = new StubState();
        var table = MakeFullTable((uint)sizeof(CreatureControlNative.LandingTable));
        switch (missing)
        {
            case "retire": table.Flight.Mover.RetireMover = null; break;
            case "drive": table.Flight.Mover.Ground.DriveGround = null; break;
            case "query": table.Flight.Mover.Ground.Base.QueryControl = null; break;
            case "inspect": table.Flight.Inspect = null; break;
            case "steer": table.Flight.Drive = null; break;
        }
        var prev = CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table);
        try
        {
            kiln.Run(() =>
            {
                if (missing is "inspect" or "steer")
                {
                    Assert.Equal(FlightResult.Unavailable, CreatureControl.StartFlight(SampleAuthority, ValidProfile).Result);
                    Assert.Equal(0, _stub.StartCalls);
                    if (missing == "inspect")
                        Assert.Equal(FlightResult.Unavailable, CreatureControl.LandFlight(SampleAuthority, default).Result);
                    return;
                }
                Assert.False(CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", default).Ok);
                Assert.Equal(0, _stub.SpawnMoverCalls);
            });
        }
        finally
        {
            CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden);
            _stub = null;
        }
    }

    [Fact]
    public void UnloadingAMoverOnlyModCancelsItsPendingWait()
    {
        using var kiln = BootHarness();
        var mod = kiln.Load<CreatureControlTests.EmptyMod>(new ModManifest("cart-owner"));
        _stub = new StubState { PendingMover = true, NextSpawnLease = 777 };
        var table = MakeFullTable((uint)sizeof(CreatureControlNative.LandingTable));
        var prev = CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table);
        try
        {
            var mover = kiln.As(mod, () => CreatureControl.SpawnGroundMover(Guid.NewGuid(), "Cart", default)).Mover!;
            var wait = kiln.As(mod, () => CreatureControl.WaitActive(mover.Lease));
            Assert.False(wait.IsCompleted);
            kiln.Unload(mod);
            Assert.True(wait.IsCanceled);
            _stub.PendingMover = false;
            kiln.Step();
        }
        finally
        {
            CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden);
            _stub = null;
        }
    }

    [Fact]
    public void A_lease_an_earlier_harness_left_gives_its_body_back_on_the_next_table()
    {
        ControlRequestResult left;
        using (var earlier = BootHarness())
        {
            var body = new EntityRef(earlier.Entities.Create(new WorldPosition(10, 0, 10)), 0);
            left = earlier.Run(() => CreatureControl.Acquire(body, ControlRole.PetFollow, CreatureControl.NewRequestId()));
            Assert.True(left.Ok, left.Reason);
            earlier.Step(3);
        }
        _stub = new StubState();
        var table = MakeFullTable((uint)sizeof(CreatureControlNative.LandingTable));
        var prev = CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table);
        try
        {
            using var kiln = BootHarness();
            Assert.Equal(1, _stub.ReleaseBodyCalls);
            Assert.Equal(left.Initial!.Body.Entity.Value, _stub.LastReleasedBody.Entity);
            kiln.Step(2);
            Assert.Equal(1, _stub.ReleaseBodyCalls);
        }
        finally
        {
            CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden);
            _stub = null;
        }
    }

    [Fact]
    public void FullLandingTableMarshalsFlightLandingProfilesGroundAndMovers()
    {
        _stub = new StubState();
        var table = MakeFullTable((uint)sizeof(CreatureControlNative.LandingTable));
        var prev = CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table, overridden: true);
        try
        {
            using var kiln = BootHarness();
            kiln.Run(() =>
            {
                // 1. Explicit hover start + negative clearance -> null ClearanceMetres
                _stub.NextFlightState = new CreatureControlNative.FlightState
                {
                    Phase = (uint)FlightPhase.TakingOff,
                    Result = (uint)FlightResult.Accepted,
                    CommandStep = 0,
                    Velocity = Vector3.Zero,
                    Clearance = -1f,
                };
                var hover = CreatureControl.StartFlight(SampleAuthority, ValidProfile);
                Assert.Equal(FlightPhase.TakingOff, hover.Phase);
                Assert.Equal(FlightResult.Accepted, hover.Result);
                Assert.Null(hover.ClearanceMetres);
                Assert.True(_stub.LastStartHadProfile);
                Assert.Equal(0u, _stub.LastStartProfile.Mode);
                Assert.Equal(6f, _stub.LastStartProfile.Horizontal);
                Assert.Equal(14f, _stub.LastStartProfile.Ceiling);
                Assert.Equal(SampleAuthority.Body.Entity.Value, _stub.LastFlightAuthority.Body.Entity);
                Assert.Equal(SampleAuthority.Lease.Value, _stub.LastFlightAuthority.Lease);
                Assert.Equal(SampleAuthority.TransitionSequence, _stub.LastFlightAuthority.TransitionSequence);

                // 2. Declared default hover & momentum gated by creature_control.flight.profiles capability
                CreatureControlNative.ReportCapForTest("creature_control.flight.profiles", false);
                var callsBefore = _stub.StartCalls;
                Assert.Equal(FlightResult.Unavailable, CreatureControl.StartFlight(SampleAuthority).Result);
                Assert.Equal(FlightResult.Unavailable, CreatureControl.StartMomentumFlight(SampleAuthority).Result);
                Assert.Equal(callsBefore, _stub.StartCalls);

                CreatureControlNative.ReportCapForTest("creature_control.flight.profiles", true);
                _ = CreatureControl.StartFlight(SampleAuthority);
                Assert.Equal(callsBefore + 1, _stub.StartCalls);
                Assert.False(_stub.LastStartHadProfile);
                _ = CreatureControl.StartMomentumFlight(SampleAuthority);
                Assert.Equal(callsBefore + 2, _stub.StartCalls);
                Assert.True(_stub.LastStartHadProfile);
                Assert.Equal(2u, _stub.LastStartProfile.Mode);
                Assert.Equal(0f, _stub.LastStartProfile.Horizontal);

                // 3. Explicit momentum start
                _ = CreatureControl.StartMomentumFlight(SampleAuthority, ValidProfile, ValidMomentum);
                Assert.True(_stub.LastStartHadProfile);
                Assert.Equal(1u, _stub.LastStartProfile.Mode);
                Assert.Equal(2f, _stub.LastStartProfile.Deceleration);
                Assert.Equal(90f, _stub.LastStartProfile.TurnRate);

                // 4. DriveFlight, InspectFlight, LandFlight
                _stub.NextFlightDriveResult = (uint)FlightResult.Accepted;
                var drove = CreatureControl.DriveFlight(SampleAuthority, new Vector3(0.5f, 0.25f, -0.5f), new Vector3(0, 0, 1));
                Assert.Equal(FlightResult.Accepted, drove);
                Assert.Equal(new Vector3(0.5f, 0.25f, -0.5f), _stub.LastFlightCommand.Move);
                Assert.Equal(new Vector3(0, 0, 1), _stub.LastFlightCommand.Look);

                _stub.NextFlightState = new CreatureControlNative.FlightState
                {
                    Phase = (uint)FlightPhase.Landing,
                    Result = (uint)FlightResult.Accepted,
                    CommandStep = 44,
                    Velocity = new Vector3(0.2f, -0.5f, 0.1f),
                    Clearance = 3.25f,
                };
                var inspected = CreatureControl.InspectFlight(SampleAuthority);
                Assert.Equal(FlightPhase.Landing, inspected.Phase);
                Assert.Equal(44ul, inspected.CommandStep);
                Assert.Equal(3.25f, inspected.ClearanceMetres);
                Assert.Equal(new Vector3(0.2f, -0.5f, 0.1f), inspected.CommandedVelocity);

                var site = new WorldPosition(3021.6499, 903.008, 1536.25);
                var landed = CreatureControl.LandFlight(SampleAuthority, site);
                Assert.Equal(FlightPhase.Landing, landed.Phase);
                Assert.Equal(site.X, _stub.LastLandSite.X);
                Assert.Equal(site.Y, _stub.LastLandSite.Y);
                Assert.Equal(site.Z, _stub.LastLandSite.Z);

                // 5. DriveGround marshaling
                _stub.NextGroundResult = (uint)GroundDriveResult.JumpUnavailable;
                var gres = CreatureControl.DriveGround(SampleAuthority, new GroundDriveCommand(new Vector2(0.75f, -0.25f), new Vector2(0, 1), GroundGait.Sprint, Jump: true));
                Assert.Equal(GroundDriveResult.JumpUnavailable, gres);
                Assert.Equal((uint)GroundGait.Sprint, _stub.LastGroundCommand.Gait);
                Assert.Equal(0.75f, _stub.LastGroundCommand.MoveX);
                Assert.Equal(-0.25f, _stub.LastGroundCommand.MoveZ);
                Assert.Equal(1u, _stub.LastGroundCommand.Jump);
                Assert.Equal(0f, _stub.LastGroundCommand.Pivot);  // nobody asked: the body turns about its middle

                _stub.NextGroundResult = (uint)GroundDriveResult.PivotUnavailable;
                var turn = new GroundDriveCommand(Vector2.Zero, Vector2.UnitX, GroundGait.Walk) { Pivot = -0.8f };
                Assert.Equal(GroundDriveResult.PivotUnavailable, CreatureControl.DriveGround(SampleAuthority, turn));
                Assert.Equal(-0.8f, _stub.LastGroundCommand.Pivot);
                Assert.Equal((uint)sizeof(CreatureControlNative.GroundCommand), _stub.LastGroundCommand.Size);

                // 6. SpawnGroundMover & GroundMover.Retire round-trip and refusal mapping
                var tpl = Guid.NewGuid();
                var spawnPos = new WorldPosition(10.5, 20.25, -30.75);
                var spawned = CreatureControl.SpawnGroundMover(tpl, "  Test Cart\t", spawnPos, 135f);
                Assert.True(spawned.Ok, spawned.Reason);
                Assert.Equal("Test Cart", spawned.Mover!.DisplayName);
                Assert.Equal(tpl, _stub.LastMoverSpawn.Template);
                Assert.Equal(spawnPos.X, _stub.LastMoverSpawn.X);
                Assert.Equal(135f, _stub.LastMoverSpawn.YawDegrees);
                Assert.Equal(new EntityId(3001), spawned.Mover.Body.Entity);
                Assert.Equal(new ControlLeaseId(555), spawned.Mover.Lease);

                Assert.True(spawned.Mover.Retire());
                Assert.Equal(3001u, _stub.LastRetireBody.Entity);
                Assert.Equal(99ul, _stub.LastRetireBody.BodyGeneration);
                _stub.NextRetireRc = CreatureControlNative.NotFound;
                Assert.False(spawned.Mover.Retire());

                _stub.NextSpawnRc = CreatureControlNative.NotFound;
                Assert.False(CreatureControl.SpawnGroundMover(tpl, "Missing", spawnPos).Ok);
                _stub.NextSpawnRc = CreatureControlNative.BufferTooSmall;
                Assert.False(CreatureControl.SpawnGroundMover(tpl, "Full", spawnPos).Ok);
                _stub.NextSpawnRc = CreatureControlNative.Ok;
                _stub.NextSpawnLease = 0;
                _stub.NextSpawnReason = "AiInhibited: could not silence AI";
                var refused = CreatureControl.SpawnGroundMover(tpl, "Refused", spawnPos);
                Assert.False(refused.Ok);
                Assert.Contains("AiInhibited", refused.Reason);
            });
            kiln.Step();  // let the broker forget the retired mover before removing its table
        }
        finally
        {
            CreatureControlNative.ReportCapForTest("creature_control.flight.profiles", false);
            _stub = null;
            CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden);
        }
    }
}

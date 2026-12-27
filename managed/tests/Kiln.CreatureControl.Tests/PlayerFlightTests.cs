// SPDX-License-Identifier: MIT
// Players' flight (0.2.0-dev.33.28), managed Kiln.CreatureControl: take-off, velocity orders, readings, landing checks and the phase
// event, over a stub of the 200-byte table. The rule these pin: an empty answer never says yes. The native behaviour is
// native/services/creature_control/tests.
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreatureControlTests;

public sealed unsafe class PlayerFlightTests
{
    private static readonly ControlLeaseSnapshot Authority = new(
        new ControlBodyKey(7, 42, new EntityId(2050)), new ControlLeaseId(101), new ControlLeaseId(101), new ControlRequestId(9),
        ControlRole.PetFollow, ControlRole.PetFollow, ControlLeaseState.Active, ControlResultCode.Granted,
        TransitionSequence: 3, NoticeSequence: 5, ChangedMask: 1, Reason: string.Empty);

    private sealed class Stub
    {
        public int TakeOffCalls, DriveCalls, ReadCalls, CheckCalls, LandCalls, CancelCalls;
        public CreatureControlNative.FlightTakeOffCommand LastTakeOff;
        public CreatureControlNative.FlightVelocityCommand LastVelocity;
        public CreatureControlNative.FlightAuthority LastAuthority;
        public CreatureControlNative.FlightLandingCommand LastLanding;
        public bool HadLanding;
        public CreatureControlNative.FlightState NextState;
        public uint NextDriveResult = (uint)FlightResult.Accepted;
        public CreatureControlNative.FlightReadingReply NextReading;
        public CreatureControlNative.LandingCheckReply NextCheck;
        public int ReadRc = CreatureControlNative.Ok, DriveRc = CreatureControlNative.Ok;
        public uint? PreResult, PreTakeOff, PreFlags;  // what read_flight found in the caller's struct
        public int Total => TakeOffCalls + DriveCalls + ReadCalls + CheckCalls + LandCalls + CancelCalls;
    }

    private static Stub _stub = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TakeOff(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightTakeOffCommand* t,
                               CreatureControlNative.FlightState* state)
    {
        _stub.TakeOffCalls++;
        _stub.LastAuthority = *a;
        _stub.LastTakeOff = *t;
        *state = _stub.NextState;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Inspect(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightState* state)
    {
        _stub.LastAuthority = *a;
        *state = _stub.NextState;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DriveVelocity(ulong owner, CreatureControlNative.FlightVelocityCommand* v, uint* result)
    {
        _stub.DriveCalls++;
        _stub.LastVelocity = *v;
        *result = _stub.NextDriveResult;
        return _stub.DriveRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadFlight(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightReadingReply* r)
    {
        _stub.ReadCalls++;
        _stub.LastAuthority = *a;
        _stub.PreResult = r->Result;
        _stub.PreTakeOff = r->TakeOff;
        _stub.PreFlags = r->Flags;
        *r = _stub.NextReading;
        return _stub.ReadRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CheckLanding(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightLandingCommand* l,
                                    CreatureControlNative.LandingCheckReply* reply)
    {
        _stub.CheckCalls++;
        _stub.LastAuthority = *a;
        _stub.HadLanding = l != null;
        _stub.LastLanding = l != null ? *l : default;
        *reply = _stub.NextCheck;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Land(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightLandingCommand* l,
                            CreatureControlNative.LandingCheckReply* reply)
    {
        _stub.LandCalls++;
        _stub.LastAuthority = *a;
        _stub.HadLanding = l != null;
        _stub.LastLanding = l != null ? *l : default;
        *reply = _stub.NextCheck;
        return CreatureControlNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CancelLanding(ulong owner, CreatureControlNative.FlightAuthority* a, CreatureControlNative.FlightState* state)
    {
        _stub.CancelCalls++;
        _stub.LastAuthority = *a;
        *state = _stub.NextState;
        return CreatureControlNative.Ok;
    }

    private static CreatureControlNative.FlightReadingReply Tilted(CreatureControlNative.FlightReadingReply reply, Quaternion q)
    {
        (reply.Attitude[0], reply.Attitude[1], reply.Attitude[2], reply.Attitude[3]) = (q.X, q.Y, q.Z, q.W);
        return reply;
    }

    // Lease bookkeeping of other tests may run on this table at a step: it needs the broker's release entries.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong owner, ulong lease) => CreatureControlNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseBody(ulong owner, CreatureControlNative.BodyKey body) => CreatureControlNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Query(ulong owner, ulong lease, CreatureControlNative.State* state) => CreatureControlNative.NotFound;

    private static CreatureControlNative.PlayerFlightTable Table(uint size)
    {
        var t = new CreatureControlNative.PlayerFlightTable();
        t.Landing.Flight.Mover.Ground.Base.Header = new ServiceHeader { Size = size, Version = CreatureControlNative.Version };
        t.Landing.Flight.Mover.Ground.Base.ReleaseControl = &Release;
        t.Landing.Flight.Mover.Ground.Base.ReleaseBody = &ReleaseBody;
        t.Landing.Flight.Mover.Ground.Base.QueryControl = &Query;
        t.Landing.Flight.Inspect = &Inspect;
        t.TakeOff = &TakeOff;
        t.DriveVelocity = &DriveVelocity;
        t.ReadFlight = &ReadFlight;
        t.CheckLanding = &CheckLanding;
        t.Land = &Land;
        t.CancelLanding = &CancelLanding;
        return t;
    }

    private static KilnHarness Boot()
    {
        var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(2);
        return kiln;
    }

    // Runs `body` on a booted harness with the stub table of `size` bytes in place.
    private static void OnStub(Action<KilnHarness> body, uint size = 200)
    {
        using var kiln = Boot();
        _stub = new Stub();
        var table = Table(size);
        var prev = CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table);
        try { body(kiln); }
        finally { CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden); }
    }

    private static CreatureControlNative.LandingCheckReply Check(uint refusal, uint flags = 0, double x = 0, ulong step = 0) =>
        new() { Size = 48, Refusal = refusal, Flags = flags, Site = new() { X = x, Y = 2, Z = 3 }, Step = step };

    private static CreatureControlNative.FlightState State(FlightPhase phase, FlightResult result) =>
        new() { Size = (uint)sizeof(CreatureControlNative.FlightState), Phase = (uint)phase, Result = (uint)result, Clearance = -1 };

    [Fact]
    public void The_structs_and_the_table_are_the_headers()
    {
        Assert.Equal(32, sizeof(CreatureControlNative.FlightBody));
        Assert.Equal(80, sizeof(CreatureControlNative.FlightTakeOffCommand));
        Assert.Equal(80, sizeof(CreatureControlNative.FlightContact));
        Assert.Equal(136, sizeof(CreatureControlNative.FlightVelocityCommand));
        Assert.Equal(40, sizeof(CreatureControlNative.FlightLandingCommand));
        Assert.Equal(48, sizeof(CreatureControlNative.LandingCheckReply));
        Assert.Equal(384, sizeof(CreatureControlNative.FlightReadingReply));
        Assert.Equal(152, sizeof(CreatureControlNative.LandingTable));
        Assert.Equal(200, sizeof(CreatureControlNative.PlayerFlightTable));

        Assert.Equal(16, (int)Marshal.OffsetOf<CreatureControlNative.FlightTakeOffCommand>(nameof(CreatureControlNative.FlightTakeOffCommand.Profile)));
        Assert.Equal(48, (int)Marshal.OffsetOf<CreatureControlNative.FlightTakeOffCommand>(nameof(CreatureControlNative.FlightTakeOffCommand.Body)));
        Assert.Equal(8, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.Authority)));
        Assert.Equal(48, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.Velocity)));
        Assert.Equal(60, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.Look)));
        Assert.Equal(72, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.Attitude)));
        Assert.Equal(88, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.Pivot)));
        Assert.Equal(104, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.Place)));
        Assert.Equal(128, (int)Marshal.OffsetOf<CreatureControlNative.FlightVelocityCommand>(nameof(CreatureControlNative.FlightVelocityCommand.MaxSpeed)));
        Assert.Equal(16, (int)Marshal.OffsetOf<CreatureControlNative.FlightLandingCommand>(nameof(CreatureControlNative.FlightLandingCommand.Site)));
        Assert.Equal(40, (int)Marshal.OffsetOf<CreatureControlNative.LandingCheckReply>(nameof(CreatureControlNative.LandingCheckReply.Step)));

        var reading = new (string Field, int At)[]
        {
            (nameof(CreatureControlNative.FlightReadingReply.Phase), 4), (nameof(CreatureControlNative.FlightReadingReply.Result), 8),
            (nameof(CreatureControlNative.FlightReadingReply.TakeOff), 12), (nameof(CreatureControlNative.FlightReadingReply.Step), 16),
            (nameof(CreatureControlNative.FlightReadingReply.CommandStep), 24), (nameof(CreatureControlNative.FlightReadingReply.Velocity), 32),
            (nameof(CreatureControlNative.FlightReadingReply.Commanded), 44), (nameof(CreatureControlNative.FlightReadingReply.Height), 56),
            (nameof(CreatureControlNative.FlightReadingReply.Ground), 60), (nameof(CreatureControlNative.FlightReadingReply.Mode), 64),
            (nameof(CreatureControlNative.FlightReadingReply.Flags), 68), (nameof(CreatureControlNative.FlightReadingReply.Profile), 72),
            (nameof(CreatureControlNative.FlightReadingReply.Landing), 104), (nameof(CreatureControlNative.FlightReadingReply.LandingBroken), 152),
            (nameof(CreatureControlNative.FlightReadingReply.Attitude), 160), (nameof(CreatureControlNative.FlightReadingReply.Body), 176),
            (nameof(CreatureControlNative.FlightReadingReply.Contact), 208), (nameof(CreatureControlNative.FlightReadingReply.Pivot), 288),
            (nameof(CreatureControlNative.FlightReadingReply.Ahead), 304), (nameof(CreatureControlNative.FlightReadingReply.AheadAttitude), 328),
            (nameof(CreatureControlNative.FlightReadingReply.AheadSeconds), 344),
            (nameof(CreatureControlNative.FlightReadingReply.Place), 352), (nameof(CreatureControlNative.FlightReadingReply.MaxSpeed), 376),
            (nameof(CreatureControlNative.FlightReadingReply.Walk), 380),
        };
        foreach (var (field, at) in reading)
            Assert.Equal(at, (int)Marshal.OffsetOf<CreatureControlNative.FlightReadingReply>(field));

        var table = new (string Field, int At)[]
        {
            (nameof(CreatureControlNative.PlayerFlightTable.TakeOff), 152), (nameof(CreatureControlNative.PlayerFlightTable.DriveVelocity), 160),
            (nameof(CreatureControlNative.PlayerFlightTable.ReadFlight), 168), (nameof(CreatureControlNative.PlayerFlightTable.CheckLanding), 176),
            (nameof(CreatureControlNative.PlayerFlightTable.Land), 184), (nameof(CreatureControlNative.PlayerFlightTable.CancelLanding), 192),
        };
        // function pointers have no Marshal.OffsetOf: their offsets are read from a value
        var t = new CreatureControlNative.PlayerFlightTable();
        var start = (byte*)&t;
        Assert.Equal(table.Select(x => x.At), new[]
        {
            (int)((byte*)&t.TakeOff - start), (int)((byte*)&t.DriveVelocity - start), (int)((byte*)&t.ReadFlight - start),
            (int)((byte*)&t.CheckLanding - start), (int)((byte*)&t.Land - start), (int)((byte*)&t.CancelLanding - start),
        });
    }

    /// <summary>The same structs against the C header itself: abigen writes its layouts to abi-manifest.json and the Rust
    /// mirror from them, and `abigen --check` keeps all three together. A field added on one side only fails here.</summary>
    [Fact]
    public void The_structs_match_the_manifest_made_from_the_header()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "abi-manifest.json")));
        var layouts = manifest.RootElement.GetProperty("headers").GetProperty("native/core/abi/services/kiln_creature_control.h")
            .GetProperty("layouts");
        // C# groups three floats into a vector and calls three fields by a shorter name
        var renamed = new Dictionary<string, string>
        {
            ["KilnFlightReading.commandstep"] = "command_step", ["KilnFlightReading.takeoff"] = "take_off",
            ["KilnFlightReading.landingbroken"] = "landing_broken",
            ["KilnFlightReading.aheadattitude"] = "ahead_attitude", ["KilnFlightReading.aheadseconds"] = "ahead_seconds",
            ["KilnFlightVelocity.velocity"] = "velocity_x", ["KilnFlightVelocity.look"] = "look_x",
            ["KilnFlightVelocity.maxspeed"] = "max_mps", ["KilnFlightReading.maxspeed"] = "max_mps",
        };

        Compare<CreatureControlNative.FlightReadingReply>("KilnFlightReading");
        Compare<CreatureControlNative.LandingCheckReply>("KilnLandingCheck");
        Compare<CreatureControlNative.FlightBody>("KilnFlightBody");
        Compare<CreatureControlNative.FlightContact>("KilnFlightContact");
        Compare<CreatureControlNative.FlightTakeOffCommand>("KilnFlightTakeOff");
        Compare<CreatureControlNative.FlightVelocityCommand>("KilnFlightVelocity");
        Compare<CreatureControlNative.FlightLandingCommand>("KilnFlightLanding");
        Assert.Equal(layouts.GetProperty("KilnCreatureControlApi").GetProperty("size").GetInt32(), sizeof(CreatureControlNative.PlayerFlightTable));

        void Compare<T>(string c) where T : unmanaged
        {
            var layout = layouts.GetProperty(c);
            Assert.True(layout.GetProperty("size").GetInt32() == sizeof(T), $"{c}: C# has {sizeof(T)} bytes");
            var fields = typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public);
            var seen = new HashSet<string>();
            foreach (var field in fields)
            {
                var low = field.Name.ToLowerInvariant();
                var name = renamed.GetValueOrDefault($"{c}.{low}", low);
                Assert.True(layout.GetProperty("fields").TryGetProperty(name, out var at), $"{c} has no {name}");
                Assert.True(at.GetInt32() == (int)Marshal.OffsetOf<T>(field.Name), $"{c}.{name} is at {at} in C");
                seen.Add(name);
            }
            // y and z of a vector are inside the C# field that starts at x
            foreach (var field in layout.GetProperty("fields").EnumerateObject())
                Assert.True(seen.Contains(field.Name) || field.Name is "velocity_y" or "velocity_z" or "look_y" or "look_z",
                    $"C# doesn't know {c}.{field.Name}");
        }
    }

    [Fact]
    public void Empty_answers_say_no()
    {
        var check = default(LandingCheck);
        Assert.Equal(LandingRefusal.Pending, check.Refusal);
        Assert.False(check.Ok);
        Assert.False(check.WaterChecked);
        Assert.Null(check.Site);
        Assert.NotNull(check.Reason);

        var reading = default(FlightReading);
        Assert.Null(reading.Result);
        Assert.Null(reading.TakeOff);
        Assert.False(reading.Landing.Ok);
        Assert.Equal(LandingRefusal.Pending, reading.Landing.Refusal);
        Assert.Equal(FlightGround.Unknown, reading.Ground);
        Assert.Null(reading.Height);
        Assert.Null(reading.Attitude);
        Assert.Null(reading.Body);
        Assert.Null(reading.Contact);
        Assert.Null(default(FlightTakeOff).Body);
        Assert.Equal((FlightContactKind.Unknown, 0f), (default(FlightContact).Kind, default(FlightContact).ImpactSpeed));
    }

    [Theory]
    [InlineData(152)]  // 33.26's table: none of the new entries
    [InlineData(0)]    // no table at all
    public void A_table_without_the_new_entries_answers_unavailable(uint size)
    {
        void Assertions()
        {
            var takeOff = CreatureControl.TakeOff(Authority, default);
            Assert.Equal(FlightResult.Unavailable, takeOff.Result);
            Assert.Equal(FlightResult.Unavailable, CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(Vector3.UnitX, Vector3.UnitX)));
            var reading = CreatureControl.ReadFlight(Authority);
            Assert.Equal(FlightResult.Unavailable, reading.Result);
            Assert.Equal(FlightResult.Unavailable, reading.TakeOff);
            Assert.Equal(LandingRefusal.Unavailable, reading.Landing.Refusal);
            Assert.False(reading.Landing.WaterChecked);
            Assert.Null(reading.Attitude);
            Assert.Equal(FlightResult.Unavailable, CreatureControl.TakeOff(Authority).Result);
            foreach (var check in new[]
            {
                CreatureControl.CheckLanding(Authority), CreatureControl.CheckLanding(Authority, default(FlightLanding)),
                CreatureControl.Land(Authority), CreatureControl.Land(Authority, default),
            })
            {
                Assert.Equal(LandingRefusal.Unavailable, check.Refusal);
                Assert.False(check.Ok);
                Assert.False(check.WaterChecked);
            }
            Assert.Equal(FlightResult.Unavailable, CreatureControl.CancelLanding(Authority).Result);
        }

        using var kiln = Boot();
        _stub = new Stub();
        var table = Table(size);
        var prev = CreatureControlNative.SwapTableForTest(size == 0 ? null : (CreatureControlNative.Table*)&table);
        try
        {
            kiln.Run(Assertions);
            Assert.Equal(0, _stub.Total);
        }
        finally { CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden); }
    }

    [Theory]
    [InlineData(160u, 1)]  // take_off only
    [InlineData(168u, 2)]  // and drive_flight_velocity
    [InlineData(176u, 3)]  // and read_flight
    [InlineData(184u, 4)]  // and check_landing
    [InlineData(192u, 5)]  // and land
    [InlineData(200u, 6)]  // and cancel_landing
    public void Each_entry_is_gated_by_its_own_end(uint size, int present) => OnStub(kiln =>
    {
        _stub.NextState = State(FlightPhase.Airborne, FlightResult.Accepted);
        _stub.NextReading = new CreatureControlNative.FlightReadingReply { Step = 1, Result = 0, TakeOff = 0 };
        _stub.NextCheck = Check(1);
        kiln.Run(() =>
        {
            _ = CreatureControl.TakeOff(Authority, default);
            _ = CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(Vector3.UnitX, Vector3.UnitX));
            _ = CreatureControl.ReadFlight(Authority);
            _ = CreatureControl.CheckLanding(Authority);
            _ = CreatureControl.Land(Authority, default);
            _ = CreatureControl.CancelLanding(Authority);
        });
        var calls = new[] { _stub.TakeOffCalls, _stub.DriveCalls, _stub.ReadCalls, _stub.CheckCalls, _stub.LandCalls, _stub.CancelCalls };
        Assert.Equal(Enumerable.Range(0, 6).Select(i => i < present ? 1 : 0), calls);
    }, size);

    [Fact]
    public void Take_off_marshals_its_style_mode_and_limits() => OnStub(kiln =>
    {
        _stub.NextState = State(FlightPhase.TakingOff, FlightResult.Accepted);
        kiln.Run(() =>
        {
            var lift = CreatureControl.TakeOff(Authority, default);
            Assert.Equal(FlightPhase.TakingOff, lift.Phase);
            Assert.Equal(FlightResult.Accepted, lift.Result);
            Assert.Equal(80u, _stub.LastTakeOff.Size);
            Assert.Equal(0u, _stub.LastTakeOff.Style);
            Assert.Equal(0u, _stub.LastTakeOff.Flags);  // no profile: the body's and the declared defaults for the mode
            Assert.Equal(0u, _stub.LastTakeOff.Profile.Mode);
            Assert.Equal(Authority.Body.Entity.Value, _stub.LastAuthority.Body.Entity);
            Assert.Equal(Authority.Lease.Value, _stub.LastAuthority.Lease);

            var empty = _stub.LastTakeOff;
            Assert.Equal(FlightResult.Accepted, CreatureControl.TakeOff(Authority).Result);  // the short form is the empty one
            Assert.Equal((2, empty), (_stub.TakeOffCalls, _stub.LastTakeOff));

            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Mode = FlightMode.Momentum, Style = TakeOffStyle.Running });
            Assert.Equal(1u, _stub.LastTakeOff.Style);
            Assert.Equal(0u, _stub.LastTakeOff.Flags);
            Assert.Equal(1u, _stub.LastTakeOff.Profile.Mode);

            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff
            {
                Mode = FlightMode.Momentum,
                Profile = new FlightProfile(100, 30, 40, float.PositiveInfinity),
                Momentum = new FlightMomentum(2, 900),
            });
            Assert.Equal(1u, _stub.LastTakeOff.Flags);
            Assert.Equal(32u, _stub.LastTakeOff.Profile.Size);
            Assert.Equal(1u, _stub.LastTakeOff.Profile.Mode);
            Assert.Equal(100f, _stub.LastTakeOff.Profile.Horizontal);
            Assert.Equal(30f, _stub.LastTakeOff.Profile.Climb);
            Assert.Equal(40f, _stub.LastTakeOff.Profile.Acceleration);
            Assert.Equal(float.PositiveInfinity, _stub.LastTakeOff.Profile.Ceiling);
            Assert.Equal(2f, _stub.LastTakeOff.Profile.Deceleration);
            Assert.Equal(900f, _stub.LastTakeOff.Profile.TurnRate);

            // momentum limits are for Momentum; hover has none
            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new FlightProfile(6, 4, 20, 14), Momentum = new FlightMomentum(2, 90) });
            Assert.Equal(0u, _stub.LastTakeOff.Profile.Mode);
            Assert.Equal(0f, _stub.LastTakeOff.Profile.Deceleration);
            Assert.Equal(0f, _stub.LastTakeOff.Profile.TurnRate);
        });
    });

    [Fact]
    public void A_take_off_carries_the_flights_own_body() => OnStub(kiln =>
    {
        _stub.NextState = State(FlightPhase.TakingOff, FlightResult.Accepted);
        var body = new FlightBody(new(0, 1.5f, -0.6f), new(0.1f, 2.5f, 0.6f), 0.5f);
        kiln.Run(() =>
        {
            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Body = body });
            Assert.Equal(2u, _stub.LastTakeOff.Flags);  // a body, and still the creature's own limits
            Assert.Equal((body.From, body.To, body.Radius), (_stub.LastTakeOff.Body.From, _stub.LastTakeOff.Body.To, _stub.LastTakeOff.Body.Radius));
            Assert.Equal(0u, _stub.LastTakeOff.Body.Reserved);

            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Body = body, Profile = new FlightProfile(6, 4, 20, 14) });
            Assert.Equal(3u, _stub.LastTakeOff.Flags);
            Assert.Equal((0.5f, 6f), (_stub.LastTakeOff.Body.Radius, _stub.LastTakeOff.Profile.Horizontal));

            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Body = new(new(-16, 16, 0), new(-16, 16, 0), 8) });  // the widest, a ball
            Assert.Equal(2u, _stub.LastTakeOff.Flags);
        });
    });

    [Fact]
    public void A_velocity_order_goes_as_it_is() => OnStub(kiln =>
    {
        kiln.Run(() =>
        {
            var velocity = new Vector3(90, -40, 3);
            Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(velocity, new Vector3(0, 0, 1))));
            Assert.Equal(136u, _stub.LastVelocity.Size);
            Assert.Equal(0u, _stub.LastVelocity.Flags);
            Assert.Equal(velocity, _stub.LastVelocity.Velocity);
            Assert.Equal(new Vector3(0, 0, 1), _stub.LastVelocity.Look);
            Assert.Equal(Authority.Lease.Value, _stub.LastVelocity.Authority.Lease);
            Assert.Equal(Authority.TransitionSequence, _stub.LastVelocity.Authority.TransitionSequence);

            _stub.NextDriveResult = (uint)FlightResult.NotReady;
            Assert.Equal(FlightResult.NotReady, CreatureControl.DriveFlightVelocity(Authority, default(FlightVelocity)));
        });
    });

    [Fact]
    public void An_attitude_goes_as_four_floats_with_its_flag() => OnStub(kiln =>
    {
        kiln.Run(() =>
        {
            var order = new FlightVelocity(new Vector3(20, 0, 0), Vector3.UnitX);
            // pitch and roll together, and one a rounding off unit length
            foreach (var attitude in new[] { Quaternion.CreateFromYawPitchRoll(1f, 0.5f, -1.4f), new Quaternion(0, 0, 0, 1.0004f) })
            {
                Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(Authority, order with { Attitude = attitude }));
                Assert.Equal(1u, _stub.LastVelocity.Flags);
                Assert.Equal(attitude, Sent(_stub.LastVelocity));
            }

            Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(Authority, order));
            Assert.Equal(0u, _stub.LastVelocity.Flags);
            Assert.Equal(default, Sent(_stub.LastVelocity));
        });
    });

    [Fact]
    public void A_pivot_goes_only_with_an_attitude() => OnStub(kiln =>
    {
        kiln.Run(() =>
        {
            var middle = new Vector3(0, 1.4f, 0.3f);
            var order = new FlightVelocity(new Vector3(20, 0, 0), Vector3.UnitX) { Attitude = Quaternion.Identity, Pivot = middle };
            Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(Authority, order));
            Assert.Equal((3u, middle, 0u), (_stub.LastVelocity.Flags, _stub.LastVelocity.Pivot, _stub.LastVelocity.Reserved));

            // the feet by name are a point like any other
            _ = CreatureControl.DriveFlightVelocity(Authority, order with { Pivot = Vector3.Zero });
            Assert.Equal((3u, Vector3.Zero), (_stub.LastVelocity.Flags, _stub.LastVelocity.Pivot));

            // a mod that always names its point may leave the attitude out
            _ = CreatureControl.DriveFlightVelocity(Authority, order with { Attitude = null });
            Assert.Equal((0u, Vector3.Zero), (_stub.LastVelocity.Flags, _stub.LastVelocity.Pivot));

            _ = CreatureControl.DriveFlightVelocity(Authority, order with { Pivot = null });
            Assert.Equal((1u, Vector3.Zero), (_stub.LastVelocity.Flags, _stub.LastVelocity.Pivot));

            _ = CreatureControl.DriveFlightVelocity(Authority, order with { Pivot = new Vector3(-16, 16, 16) });
            Assert.Equal(new Vector3(-16, 16, 16), _stub.LastVelocity.Pivot);
            _ = CreatureControl.DriveFlightVelocity(Authority, order with { Pivot = new Vector3(0, 16.01f, 0) });
            Assert.Equal(new Vector3(0, 16.01f, 0), _stub.LastVelocity.Pivot);
            foreach (var bad in new[] { new Vector3(float.NaN, 0, 0), new Vector3(0, 0, float.NegativeInfinity) })
                Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlightVelocity(Authority, order with { Pivot = bad }));
        });
    });

    [Fact]
    public void A_place_goes_with_its_greatest_speed() => OnStub(kiln =>
    {
        kiln.Run(() =>
        {
            var place = new WorldPosition(5000.25, 31, -2);
            var order = new FlightVelocity(default, Vector3.UnitX) { Place = place, MaxMetresPerSecond = 12 };
            Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(Authority, order));
            var sent = _stub.LastVelocity;
            Assert.Equal((4u, 12f, Vector3.Zero), (sent.Flags, sent.MaxSpeed, sent.Velocity));
            Assert.Equal((place.X, place.Y, place.Z), (sent.Place.X, sent.Place.Y, sent.Place.Z));

            // without a speed there is none; an attitude and a pivot go along
            _ = CreatureControl.DriveFlightVelocity(Authority,
                order with { MaxMetresPerSecond = null, Attitude = Quaternion.Identity, Pivot = Vector3.UnitY });
            Assert.Equal((7u, 0f, Vector3.UnitY), (_stub.LastVelocity.Flags, _stub.LastVelocity.MaxSpeed, _stub.LastVelocity.Pivot));

            // a speed without a place limits nothing and isn't sent
            _ = CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(Vector3.UnitX, default) { MaxMetresPerSecond = 3 });
            Assert.Equal((0u, 0f), (_stub.LastVelocity.Flags, _stub.LastVelocity.MaxSpeed));

            foreach (var bad in new[]
            {
                order with { MetresPerSecond = new Vector3(0, 0, 0.001f) }, order with { MaxMetresPerSecond = 0 },
                order with { MaxMetresPerSecond = -1 }, order with { MaxMetresPerSecond = float.NaN },
                order with { Place = new WorldPosition(double.NaN, 0, 0) },
                order with { Place = new WorldPosition(0, 0, double.PositiveInfinity) },
            })
                Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlightVelocity(Authority, bad));
        });
    });

    [Fact]
    public void An_order_can_stay_on_the_ground() => OnStub(kiln =>
    {
        kiln.Run(() =>
        {
            var order = new FlightVelocity(new Vector3(3, 0, 1), Vector3.UnitX) { StayOnGround = true };
            Assert.Equal(FlightResult.Accepted, CreatureControl.DriveFlightVelocity(Authority, order));
            Assert.Equal(8u, _stub.LastVelocity.Flags);
            _ = CreatureControl.DriveFlightVelocity(Authority, order with { Attitude = Quaternion.Identity });
            Assert.Equal(9u, _stub.LastVelocity.Flags);
            _ = CreatureControl.DriveFlightVelocity(Authority,
                new FlightVelocity(default, Vector3.UnitX) { StayOnGround = true, Place = new WorldPosition(1, 2, 3), MaxMetresPerSecond = 4 });
            Assert.Equal(12u, _stub.LastVelocity.Flags);

            // A service from before the flag refuses it: the order isn't carried out, and nothing throws.
            _stub.DriveRc = CreatureControlNative.InvalidArgument;
            Assert.Equal(FlightResult.Unavailable, CreatureControl.DriveFlightVelocity(Authority, order));
            Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlightVelocity(Authority, order with { StayOnGround = false }));
        });

        foreach (var (sent, read) in new (uint, FlightWalk)[]
                 {
                     (0, FlightWalk.None), (1, FlightWalk.OnGround), (2, FlightWalk.ComingDown), (3, FlightWalk.Ledge),
                     (4, FlightWalk.TooSteep), (5, FlightWalk.Water), (6, FlightWalk.Unknown), (99, FlightWalk.Unknown),
                 })
        {
            _stub.NextReading = new CreatureControlNative.FlightReadingReply { Size = 384, Step = 7, Walk = sent };
            kiln.Run(() => Assert.Equal(read, CreatureControl.ReadFlight(Authority).Walk));
        }
    });

    private static Quaternion Sent(CreatureControlNative.FlightVelocityCommand c) =>
        new(c.Attitude[0], c.Attitude[1], c.Attitude[2], c.Attitude[3]);

    [Fact]
    public void A_reading_is_converted_in_full() => OnStub(kiln =>
    {
        _stub.NextReading = new CreatureControlNative.FlightReadingReply
        {
            Size = 176, Phase = (uint)FlightPhase.Falling, Result = (uint)FlightResult.Accepted, TakeOff = (uint)FlightResult.NotReady,
            Step = 77, CommandStep = 76, Velocity = new Vector3(1, -9, 2), Commanded = new Vector3(3, 4, 5), Height = 12.5f, Ground = 1,
            Mode = 1, Flags = 3,
            Profile = new() { Size = 32, Mode = 1, Horizontal = 60, Climb = 4, Acceleration = 10, Ceiling = 24, Deceleration = 2, TurnRate = 90 },
            Landing = Check(1, flags: 1, x: 8, step: 75),
        };
        var tilted = Quaternion.CreateFromYawPitchRoll(0.3f, -0.6f, 0.9f);
        var next = Tilted(_stub.NextReading, tilted);
        var ahead = Quaternion.CreateFromYawPitchRoll(0.4f, -0.5f, 0.7f);
        next.Flags |= CreatureControlNative.ReadingHasAhead;
        next.Ahead = new() { X = 4.5, Y = 5, Z = 6 };
        next.AheadSeconds = 0.05f;
        next.Flags |= CreatureControlNative.ReadingHasPlace;
        next.Place = new() { X = 7, Y = 8.5, Z = 9 };
        next.MaxSpeed = 6;
        (next.AheadAttitude[0], next.AheadAttitude[1], next.AheadAttitude[2], next.AheadAttitude[3]) = (ahead.X, ahead.Y, ahead.Z, ahead.W);
        _stub.NextReading = next;
        var read = kiln.Run(() => CreatureControl.ReadFlight(Authority));
        Assert.Equal((uint)FlightResult.NotReady, _stub.PreResult);  // the caller's struct says nothing yes before the call
        Assert.Equal((uint)FlightResult.NotReady, _stub.PreTakeOff);
        Assert.Equal(0u, _stub.PreFlags);
        Assert.Equal(FlightPhase.Falling, read.Phase);
        Assert.Equal(FlightResult.Accepted, read.Result);
        Assert.Equal(FlightResult.NotReady, read.TakeOff);
        Assert.Equal(77ul, read.Step);
        Assert.Equal(76ul, read.CommandStep);
        Assert.Equal(new Vector3(1, -9, 2), read.Velocity);
        Assert.Equal(new Vector3(3, 4, 5), read.CommandedVelocity);
        Assert.True(read.VelocityDriven);
        Assert.Equal(FlightGround.Ground, read.Ground);
        Assert.Equal(12.5f, read.Height);
        Assert.Equal(FlightMode.Momentum, read.Mode);
        Assert.Equal(new FlightProfile(60, 4, 10, 24), read.Profile);
        Assert.Equal(new FlightMomentum(2, 90), read.Momentum);
        Assert.True(read.Landing.Ok);
        Assert.True(read.Landing.WaterChecked);
        Assert.Equal(new WorldPosition(8, 2, 3), read.Landing.Site);
        Assert.Equal(75ul, read.Landing.Step);
        Assert.Equal(tilted, read.Attitude);
        Assert.Equal(new WorldPosition(4.5, 5, 6), read.PositionAhead);
        Assert.Equal(ahead, read.AttitudeAhead);
        Assert.Equal(0.05f, read.SecondsAhead);
        Assert.Equal(new WorldPosition(7, 8.5, 9), read.Place);
        Assert.Equal(6f, read.MaxMetresPerSecond);
        // what was read goes back into an order as it is
        var order = new FlightVelocity(read.Velocity, default) { Attitude = read.Attitude };
        Assert.Equal(FlightResult.Accepted, kiln.Run(() => CreatureControl.DriveFlightVelocity(Authority, order)));
        Assert.Equal(tilted, Sent(_stub.LastVelocity));
    });

    [Fact]
    public void A_steps_own_reading_costs_no_garbage_and_never_throws() => OnStub(kiln =>
    {
        _stub.NextReading = new() { Phase = (uint)FlightPhase.Airborne, Step = 7, Ground = 1, Height = 3, Flags = 2 };
        var (first, garbage, failed) = kiln.Run(() =>
        {
            var one = CreatureControl.FlightOf(5, Authority);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) one = CreatureControl.FlightOf(5, Authority);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            _stub.ReadRc = 4;
            return (one, bytes, CreatureControl.FlightOf(5, Authority));
        });
        Assert.Equal((FlightPhase.Airborne, 7ul, 3f), (first.Phase, first.Step, first.Height));
        Assert.True(CreatureControl.InFlight(first));
        // without the flag there is no place ahead, whatever the bytes say
        Assert.Equal((null, null, 0f), (first.PositionAhead, first.AttitudeAhead, first.SecondsAhead));
        Assert.Equal((null, null), (first.Place, first.MaxMetresPerSecond));
        Assert.Equal(0, garbage);
        Assert.Equal(default, failed);
    });

    [Theory]
    [InlineData(FlightPhase.TakingOff, FlightResult.Accepted, 1ul, true)]
    [InlineData(FlightPhase.Airborne, FlightResult.Accepted, 1ul, true)]
    [InlineData(FlightPhase.Airborne, FlightResult.LandingAborted, 1ul, true)]
    [InlineData(FlightPhase.Landing, FlightResult.NotReady, 1ul, true)]
    [InlineData(FlightPhase.Falling, FlightResult.NotReady, 1ul, true)]
    [InlineData(FlightPhase.Suspended, FlightResult.NotReady, 1ul, true)]
    [InlineData(FlightPhase.Suspended, FlightResult.NotStarted, 1ul, false)]  // the engine flies it by itself
    [InlineData(FlightPhase.Airborne, FlightResult.NotStarted, 1ul, false)]  // the engine flies it by itself
    [InlineData(FlightPhase.Grounded, FlightResult.NotStarted, 1ul, false)]
    [InlineData(FlightPhase.TimedOut, FlightResult.NotReady, 1ul, false)]
    [InlineData(FlightPhase.LostAuthority, FlightResult.NoAuthority, 1ul, false)]
    [InlineData(FlightPhase.Airborne, FlightResult.Accepted, 0ul, false)]    // nothing read
    public void A_flight_of_Kilns_is_under_way_only_between_its_take_off_and_its_touch_down(FlightPhase phase, FlightResult result,
        ulong step, bool under) =>
        Assert.Equal(under, CreatureControl.InFlight(new FlightReading { Phase = phase, Result = result, Step = step }));

    [Fact]
    public void Suspended_flight_marshals_phase_result_and_zero_velocity_and_preserves_33_28_callers() => OnStub(kiln =>
    {
        _stub.NextDriveResult = (uint)FlightResult.Accepted;
        _stub.NextReading = new CreatureControlNative.FlightReadingReply
        {
            Phase = (uint)FlightPhase.Suspended,
            Result = (uint)FlightResult.NotReady,
            TakeOff = (uint)FlightResult.NotReady,
            Step = 42,
            CommandStep = 42,
            Velocity = Vector3.Zero,
            Commanded = Vector3.Zero,
            Height = -1,
            Flags = CreatureControlNative.ReadingVelocityDriven | CreatureControlNative.ReadingHasProfile,
            Profile = new() { Horizontal = 20, Climb = 4, Acceleration = 12, Ceiling = float.PositiveInfinity },
        };
        var (drive, read) = kiln.Run(() => (
            CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(new(20, 0, 0), Vector3.UnitX)),
            CreatureControl.ReadFlight(Authority)));
        // Old-style 0.2.0-dev.33.28-33.30 callers compare DriveFlightVelocity with Accepted; suspension is surfaced on ReadFlight.
        Assert.Equal(FlightResult.Accepted, drive);
        Assert.Equal(FlightPhase.Suspended, read.Phase);
        Assert.Equal(FlightResult.NotReady, read.Result);
        Assert.Equal(Vector3.Zero, read.Velocity);
        Assert.Equal(Vector3.Zero, read.CommandedVelocity);
        Assert.True(CreatureControl.InFlight(read));
    });

    // A mod made before there was FlightPhase.Suspended would take it for a flight that is lost.
    [Theory]
    [InlineData("0.2.79", FlightPhase.Airborne, FlightResult.NotReady, FlightPhase.Airborne)]
    [InlineData("0.2.79", FlightPhase.Landing, FlightResult.NotReady, FlightPhase.Landing)]
    [InlineData("0.2.79", FlightPhase.LostAuthority, FlightResult.NotStarted, FlightPhase.Airborne)]  // the engine flies it by itself
    [InlineData("0.2.80", FlightPhase.Airborne, FlightResult.NotReady, FlightPhase.Suspended)]
    [InlineData("1.0.0", FlightPhase.Landing, FlightResult.NotReady, FlightPhase.Suspended)]
    [InlineData(null, FlightPhase.Airborne, FlightResult.NotReady, FlightPhase.Suspended)]  // not known: Kiln's own code
    public void A_mod_made_before_Suspended_reads_the_phase_under_it(string? madeFor, FlightPhase under, FlightResult result, FlightPhase reads) => OnStub(kiln =>
    {
        _stub.NextState = State(under, FlightResult.Accepted);
        _stub.NextReading = new() { Phase = (uint)FlightPhase.Suspended, Result = (uint)result, Step = 42, Height = -1 };
        var mod = HostAccess.CreateContext(new ModInfo("flight-made-for", "Flight made for", "1", ""), Backend.Current.OwnerCreate("flight-made-for"), "");
        mod.BuiltForApi = madeFor is null ? null : Version.Parse(madeFor);
        var read = kiln.Run(() =>
        {
            var before = HostAccess.Current;
            HostAccess.Current = mod;
            try { return CreatureControl.ReadFlight(Authority); }
            finally { HostAccess.Current = before; }
        });
        Assert.Equal((reads, (FlightResult?)result, 42ul), (read.Phase, read.Result, read.Step));
    });

    [Fact]
    public void A_reading_tells_the_body_and_the_last_contact() => OnStub(kiln =>
    {
        var reply = new CreatureControlNative.FlightReadingReply
        {
            Phase = (uint)FlightPhase.Airborne, Step = 90, Height = -1, Flags = 4 | 8,
            Body = new() { From = new(0, 1.5f, 0), To = new(0, 2.5f, 0), Radius = 0.5f },
            Contact = new()
            {
                Step = 88, Position = new() { X = 1000.25, Y = 40, Z = -7 }, Entity = 0, Kind = 1, Flags = 1,
                Normal = new(0, 0.6f, -0.8f), Before = new(0, -5, 30), After = new(0, 0, 2),
            },
        };
        FlightReading Read()
        {
            _stub.NextReading = reply;
            return kiln.Run(() => CreatureControl.ReadFlight(Authority));
        }

        var read = Read();
        Assert.Equal(new FlightBody(new(0, 1.5f, 0), new(0, 2.5f, 0), 0.5f), read.Body);
        var hit = read.Contact!.Value;
        Assert.Equal((88ul, FlightContactKind.Terrain), (hit.Step, hit.Kind));
        Assert.Null(hit.Entity);
        Assert.Equal(new WorldPosition(1000.25, 40, -7), hit.Position);
        Assert.Equal((new Vector3(0, 0.6f, -0.8f), new Vector3(0, -5, 30), new Vector3(0, 0, 2)), (hit.Normal, hit.VelocityBefore, hit.VelocityAfter));
        Assert.Equal(27f, hit.ImpactSpeed, 4);  // into the slope, not the whole speed
        Assert.Equal(0f, (hit with { VelocityBefore = new(0, 5, -30) }).ImpactSpeed);  // away from it

        reply.Contact.Kind = 4;
        reply.Contact.Entity = 4711;
        reply.Contact.Flags = 0;
        hit = Read().Contact!.Value;
        Assert.Equal(FlightContactKind.Creature, hit.Kind);
        Assert.Equal(new EntityId(4711), hit.Entity);
        Assert.Null(hit.Position);
        reply.Contact.Kind = 99;  // a kind of a later service
        Assert.Equal(FlightContactKind.Unknown, Read().Contact!.Value.Kind);
        foreach (var kind in Enum.GetValues<FlightContactKind>().Append((FlightContactKind)99))
            Assert.False(string.IsNullOrWhiteSpace(new FlightContact { Kind = kind }.DisplayName));

        reply.Pivot = new(0, 1.4f, 0.3f);
        reply.Flags = 16;
        Assert.Equal(new Vector3(0, 1.4f, 0.3f), Read().Pivot);

        reply.Flags = 0;  // what the service leaves unset is nothing, whatever stands there
        Assert.Null(Read().Body);
        Assert.Null(Read().Contact);
        Assert.Null(Read().Pivot);
    });

    [Fact]
    public void A_reading_leaves_out_what_the_flags_and_the_height_do_not_say() => OnStub(kiln =>
    {
        _stub.NextReading = new CreatureControlNative.FlightReadingReply
        {
            Phase = (uint)FlightPhase.Grounded, Result = (uint)FlightResult.NotStarted, TakeOff = 0, Step = 5, Height = -1, Ground = 2,
            Mode = 1, Flags = 0, Profile = new() { Horizontal = 6 },
        };
        var read = kiln.Run(() => CreatureControl.ReadFlight(Authority));
        Assert.Equal(FlightResult.NotStarted, read.Result);
        Assert.Equal(FlightResult.Accepted, read.TakeOff);
        Assert.Equal(FlightGround.None, read.Ground);
        Assert.Null(read.Height);
        Assert.Null(read.Mode);
        Assert.Null(read.Profile);
        Assert.Null(read.Momentum);
        Assert.False(read.VelocityDriven);
        Assert.False(read.Landing.Ok);
        Assert.Equal(LandingRefusal.Pending, read.Landing.Refusal);
        Assert.Null(read.Landing.Site);

        _stub.NextReading = new CreatureControlNative.FlightReadingReply { Phase = 2, Step = 6, Flags = 2, Mode = 0, Profile = new() { Horizontal = 6 } };
        var hover = kiln.Run(() => CreatureControl.ReadFlight(Authority));
        Assert.Equal(FlightMode.Hover, hover.Mode);
        Assert.NotNull(hover.Profile);
        Assert.Null(hover.Momentum);  // coasting limits only in momentum
        Assert.Null(hover.Attitude);  // four zeros are no rotation: the service couldn't read it
    });

    [Theory]
    [InlineData(FlightResult.Accepted, null)]  // ACCEPTED is 0: a zeroed reply says it
    [InlineData(FlightResult.NotReady, FlightResult.NotReady)]  // the lease still waits
    public void Nothing_read_is_never_accepted(FlightResult native, FlightResult? said) => OnStub(kiln =>
    {
        _stub.NextReading = Tilted(new() { Step = 0, Result = (uint)native, TakeOff = (uint)native }, Quaternion.Identity);
        var read = kiln.Run(() => CreatureControl.ReadFlight(Authority));
        Assert.Equal(said, read.Result);
        Assert.Equal(said, read.TakeOff);
        Assert.False(read.Landing.Ok);
        Assert.Null(read.Attitude);
    });

    [Theory]
    [InlineData(FlightResult.NoAuthority)]
    [InlineData(FlightResult.Unavailable)]
    public void A_refusal_at_step_zero_is_kept_and_says_no_in_every_part(FlightResult native) => OnStub(kiln =>
    {
        // a foreign or unknown lease, or the row off: a zeroed reply apart from the result
        _stub.NextReading = new CreatureControlNative.FlightReadingReply
        {
            Step = 0, Phase = (uint)FlightPhase.LostAuthority, Result = (uint)native, TakeOff = (uint)native,
        };
        var read = kiln.Run(() => CreatureControl.ReadFlight(Authority));
        Assert.Equal(native, read.Result);
        Assert.Equal(native, read.TakeOff);
        var refusal = native == FlightResult.NoAuthority ? LandingRefusal.NoAuthority : LandingRefusal.Unavailable;
        Assert.Equal(refusal, read.Landing.Refusal);
        Assert.False(read.Landing.WaterChecked);
        Assert.Equal(native == FlightResult.NoAuthority ? FlightPhase.LostAuthority : FlightPhase.Grounded, read.Phase);
    });

    [Fact]
    public void Landing_checks_marshal_the_place_and_the_style() => OnStub(kiln =>
    {
        _stub.NextCheck = Check(6, flags: 1, x: 5, step: 9);
        kiln.Run(() =>
        {
            var check = CreatureControl.CheckLanding(Authority);
            Assert.False(_stub.HadLanding);  // null: right below
            Assert.Equal(LandingRefusal.Uneven, check.Refusal);
            Assert.Equal(new WorldPosition(5, 2, 3), check.Site);
            Assert.Equal(9ul, check.Step);
            Assert.False(check.Ok);

            _ = CreatureControl.CheckLanding(Authority, default(FlightLanding));
            Assert.True(_stub.HadLanding);
            Assert.Equal(40u, _stub.LastLanding.Size);
            Assert.Equal(0u, _stub.LastLanding.Style);
            Assert.Equal(0u, _stub.LastLanding.Flags);

            var site = new WorldPosition(3021.6499, 903.008, 1536.25);
            _ = CreatureControl.Land(Authority, new FlightLanding { Site = site, Style = LandingStyle.Running });
            Assert.Equal(1u, _stub.LastLanding.Style);
            Assert.Equal(1u, _stub.LastLanding.Flags);
            Assert.Equal(site.X, _stub.LastLanding.Site.X);
            Assert.Equal(site.Y, _stub.LastLanding.Site.Y);
            Assert.Equal(site.Z, _stub.LastLanding.Site.Z);
            Assert.Equal(1, _stub.LandCalls);

            Assert.Equal(LandingRefusal.Uneven, CreatureControl.Land(Authority).Refusal);  // the short form: settle right below
            Assert.Equal((2, 0u, 0u), (_stub.LandCalls, _stub.LastLanding.Style, _stub.LastLanding.Flags));

            _ = CreatureControl.Land(Authority, new FlightLanding { Style = LandingStyle.Drop });
            Assert.Equal((3, 2u, 0u), (_stub.LandCalls, _stub.LastLanding.Style, _stub.LastLanding.Flags));

            _stub.NextState = State(FlightPhase.Airborne, FlightResult.Accepted);
            Assert.Equal(FlightPhase.Airborne, CreatureControl.CancelLanding(Authority).Phase);
            Assert.Equal(1, _stub.CancelCalls);
        });
    });

    [Theory]
    [InlineData(0u, 0u, false)]   // pending
    [InlineData(1u, 0u, true)]    // ok
    [InlineData(1u, 2u, false)]   // ok, but the host can't read water
    [InlineData(8u, 0u, true)]    // water was found
    [InlineData(8u, 2u, false)]
    [InlineData(2u, 0u, false)]   // not flying: the check never got to the water
    [InlineData(3u, 0u, false)]
    [InlineData(4u, 0u, false)]
    [InlineData(5u, 0u, false)]
    [InlineData(6u, 0u, false)]
    [InlineData(7u, 0u, false)]
    [InlineData(9u, 0u, false)]
    [InlineData(10u, 0u, false)]
    public void Water_is_checked_only_where_the_answer_got_that_far(uint refusal, uint flags, bool checkedWater) => OnStub(kiln =>
    {
        _stub.NextCheck = Check(refusal, flags);
        var check = kiln.Run(() => CreatureControl.CheckLanding(Authority));
        Assert.Equal((LandingRefusal)refusal, check.Refusal);
        Assert.Equal(refusal == 1, check.Ok);
        Assert.Equal(checkedWater, check.WaterChecked);
    });

    [Fact]
    public void Kiln_sets_no_limit_of_its_own_on_a_flight_profile() => OnStub(kiln =>
    {
        _stub.NextState = State(FlightPhase.TakingOff, FlightResult.Accepted);
        kiln.Run(() =>
        {
            foreach (var bad in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new(bad, 4, 20, 14) }));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new(6, bad, 20, 14) }));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new(6, 4, bad, 14) }));
            }
            foreach (var bad in new[] { 0f, -1f, float.NaN, float.NegativeInfinity })
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new(6, 4, 20, bad) }));
            foreach (var bad in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority,
                    new FlightTakeOff { Mode = FlightMode.Momentum, Profile = new(6, 4, 20, 14), Momentum = new(bad, 90) }));
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority,
                    new FlightTakeOff { Mode = FlightMode.Momentum, Profile = new(6, 4, 20, 14), Momentum = new(2, bad) }));
            }
            Assert.Equal(0, _stub.TakeOffCalls);
            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new(0.01f, 500, 0.01f, 0.5f) });
            _ = CreatureControl.TakeOff(Authority, new FlightTakeOff { Profile = new(1000, 4, 1000, float.PositiveInfinity) });
            Assert.Equal(2, _stub.TakeOffCalls);
        });
    });

    [Fact]
    public void A_wrong_value_is_refused_before_anything_is_asked() => OnStub(kiln =>
    {
        kiln.Run(() =>
        {
            Assert.Throws<ArgumentNullException>(() => CreatureControl.TakeOff(null!));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.TakeOff(null!, default));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.DriveFlightVelocity(null!, default(FlightVelocity)));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.ReadFlight(null!));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.CheckLanding(null!));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.CheckLanding(null!, default(FlightLanding)));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.Land(null!));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.Land(null!, default));
            Assert.Throws<ArgumentNullException>(() => CreatureControl.CancelLanding(null!));

            Assert.Throws<ArgumentException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Mode = (FlightMode)2 }));
            Assert.Throws<ArgumentException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Style = (TakeOffStyle)2 }));
            Assert.Throws<ArgumentException>(() => CreatureControl.TakeOff(Authority,
                new FlightTakeOff { Mode = FlightMode.Momentum, Momentum = new(2, 90) }));  // needs Profile
            var body = new FlightBody(new(0, 1.5f, 0), new(0, 2.5f, 0), 0.5f);
            foreach (var wrong in new[]
            {
                default, body with { Radius = -0.1f }, body with { Radius = float.NaN }, body with { Radius = float.PositiveInfinity },
                body with { From = new(float.NaN, 0, 0) }, body with { To = new(0, 0, float.NegativeInfinity) },
            })
                Assert.Throws<ArgumentOutOfRangeException>(() => CreatureControl.TakeOff(Authority, new FlightTakeOff { Body = wrong }));
            Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(new(float.NaN, 0, 0), default)));
            Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(default, new(0, float.PositiveInfinity, 0))));
            foreach (var attitude in new[]
            {
                default, new Quaternion(float.NaN, 0, 0, 1), new Quaternion(0, float.PositiveInfinity, 0, 0),
                new Quaternion(0, 0, 0, 1.01f), new Quaternion(0, 0, 0, 2), new Quaternion(0.5f, 0, 0, 0.5f),
            })
                Assert.Throws<ArgumentException>(() => CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(Vector3.UnitX, default) { Attitude = attitude }));
            Assert.Throws<ArgumentException>(() => CreatureControl.CheckLanding(Authority, new FlightLanding { Site = new(double.NaN, 0, 0) }));
            Assert.Throws<ArgumentException>(() => CreatureControl.Land(Authority, new FlightLanding { Style = (LandingStyle)3 }));
        });
        Assert.Equal(0, _stub.Total);
        // FlightBody values beyond the tested bounds (±16 m ends, 0.05..8 m radius) pass through with a warning (W17).
        kiln.Run(() =>
        {
            var body = new FlightBody(new(0, 1.5f, 0), new(0, 2.5f, 0), 0.5f);
            foreach (var wide in new[] { body with { Radius = 0.04f }, body with { Radius = 8.1f }, body with { From = new(0, 16.1f, 0) } })
            {
                Assert.Equal(FlightResult.Accepted, CreatureControl.TakeOff(Authority, new FlightTakeOff { Body = wide }).Result);
                Assert.Equal(wide.Radius, _stub.LastTakeOff.Body.Radius);
                Assert.Equal(wide.From, _stub.LastTakeOff.Body.From);
            }
        });
    });

    [Fact]
    public void The_new_members_need_the_tick_thread() => OnStub(kiln =>
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                Assert.Throws<InvalidOperationException>(() => CreatureControl.TakeOff(Authority));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.TakeOff(Authority, default));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.DriveFlightVelocity(Authority, default(FlightVelocity)));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.ReadFlight(Authority));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.CheckLanding(Authority));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.CheckLanding(Authority, default(FlightLanding)));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.Land(Authority));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.Land(Authority, default));
                Assert.Throws<InvalidOperationException>(() => CreatureControl.CancelLanding(Authority));
            }
            catch (Exception e) { failure = e; }
        });
        worker.Start();
        worker.Join();
        Assert.Null(failure);
        Assert.Equal(0, _stub.Total);
    });

    private static readonly (string Name, Func<string> Call)[] Members =
    [
        ("take off", () => $"{CreatureControl.TakeOff(Authority).Result}"),
        ("take off so", () => $"{CreatureControl.TakeOff(Authority, default).Result}"),
        ("drive", () => $"{CreatureControl.DriveFlightVelocity(Authority, new FlightVelocity(Vector3.UnitX, Vector3.UnitX))}"),
        ("read", () =>
        {
            var r = CreatureControl.ReadFlight(Authority);
            return $"{r.Phase} {r.Result} {r.TakeOff} {r.Landing.Refusal} {r.Landing.WaterChecked} {r.Attitude is null}";
        }),
        ("check", () => Text(CreatureControl.CheckLanding(Authority))),
        ("check at", () => Text(CreatureControl.CheckLanding(Authority, default(FlightLanding)))),
        ("land", () => Text(CreatureControl.Land(Authority))),
        ("land at", () => Text(CreatureControl.Land(Authority, default))),
        ("cancel", () => $"{CreatureControl.CancelLanding(Authority).Result}"),
    ];

    private static string Text(LandingCheck c) => $"{c.Refusal} {c.Ok} {c.WaterChecked}";

    private static readonly string[] Refused =
    [
        "NoAuthority", "NoAuthority", "NoAuthority", "LostAuthority NoAuthority NoAuthority NoAuthority False True",
        "NoAuthority False False", "NoAuthority False False", "NoAuthority False False", "NoAuthority False False", "NoAuthority",
    ];

    [Fact]
    public void A_late_call_of_an_unloaded_mod_asks_nothing_and_is_refused() => OnStub(kiln =>
    {
        var old = HostAccess.CreateContext(new ModInfo("flight-late", "Flight late", "1", ""), Backend.Current.OwnerCreate("flight-late"), "");
        var answers = new ConcurrentQueue<string>();
        kiln.Run(() =>
        {
            foreach (var (_, call) in Members)
                LateCalls.LateCall(old, () => answers.Enqueue(call()), () => _stub.Total, LateCallShapes.NullUnderFlow);
        });
        Assert.Equal(Refused, answers);
        Assert.Equal(0, _stub.Total);
    });

    // The kit's broker (leases that really become Active) with the reading entry on top; `read` sets the next reading and steps.
    private static void OnBroker(Action<KilnHarness, Action<FlightPhase, LandingRefusal>> body)
    {
        using var kiln = Boot();
        _stub = new Stub();
        var table = new CreatureControlNative.PlayerFlightTable();
        *(CreatureControlNative.Table*)&table = *CreatureControlNative.T;
        table.Landing.Flight.Mover.Ground.Base.Header = new ServiceHeader { Size = 200, Version = CreatureControlNative.Version };
        table.ReadFlight = &ReadFlight;
        var prev = CreatureControlNative.SwapTableForTest((CreatureControlNative.Table*)&table);
        ulong step = 100;
        try
        {
            body(kiln, (phase, broken) =>
            {
                _stub.NextReading = new() { Step = ++step, Phase = (uint)phase, LandingBroken = (uint)broken };
                kiln.Step();
            });
        }
        finally { CreatureControlNative.SwapTableForTest(prev.Table, prev.Overridden); }
    }

    private static (EntityRef Body, ControlLeaseId Lease) Leased(KilnHarness kiln)
    {
        var body = new EntityRef(kiln.Entities.Create(new WorldPosition(10, 0, 10)), 0);
        var lease = kiln.Run(() => CreatureControl.Acquire(body, ControlRole.PetFollow, CreatureControl.NewRequestId()));
        Assert.True(lease.Ok, lease.Reason);
        return (body, lease.Lease);
    }

    [Fact]
    public void A_change_of_phase_is_posted_once_and_a_broken_landing_says_why() => OnBroker((kiln, read) =>
    {
        var seen = new List<FlightPhaseChangedEvent>();
        using var sub = kiln.Run(() => Events.On<FlightPhaseChangedEvent>(seen.Add));
        var (body, lease) = Leased(kiln);
        kiln.Step(3);
        Assert.Empty(seen);  // nothing was read yet (step 0)

        void Read(FlightPhase phase, LandingRefusal broken = LandingRefusal.Pending) => read(phase, broken);
        Read(FlightPhase.Grounded);
        Read(FlightPhase.TakingOff);
        Read(FlightPhase.Airborne);
        Read(FlightPhase.Airborne);
        Read(FlightPhase.Landing);
        Read(FlightPhase.Airborne, LandingRefusal.Water);  // broken off
        Read(FlightPhase.Landing);
        Read(FlightPhase.Airborne);  // the mod cancelled it: no reason
        Read(FlightPhase.Falling, LandingRefusal.Water);  // a reason only for Landing -> Airborne
        Read(FlightPhase.Airborne);
        Read(FlightPhase.Landing);
        Read(FlightPhase.Grounded, LandingRefusal.Blocked);
        Read(FlightPhase.Airborne);

        var release = kiln.Run(() => CreatureControl.Release(lease));
        kiln.Step(6);
        Assert.True(release.IsCompletedSuccessfully);

        var none = LandingRefusal.None;
        Assert.Equal(new (FlightPhase, FlightPhase, LandingRefusal)[]
        {
            (FlightPhase.Grounded, FlightPhase.TakingOff, none), (FlightPhase.TakingOff, FlightPhase.Airborne, none),
            (FlightPhase.Airborne, FlightPhase.Landing, none), (FlightPhase.Landing, FlightPhase.Airborne, LandingRefusal.Water),
            (FlightPhase.Airborne, FlightPhase.Landing, none), (FlightPhase.Landing, FlightPhase.Airborne, none),
            (FlightPhase.Airborne, FlightPhase.Falling, none), (FlightPhase.Falling, FlightPhase.Airborne, none),
            (FlightPhase.Airborne, FlightPhase.Landing, none), (FlightPhase.Landing, FlightPhase.Grounded, none),
            (FlightPhase.Grounded, FlightPhase.Airborne, none), (FlightPhase.Airborne, FlightPhase.LostAuthority, none),
        }, seen.Select(e => (e.Before, e.After, e.Refusal)));
        Assert.All(seen, e => Assert.Equal(lease, e.Lease));
        Assert.All(seen, e => Assert.Equal(body.Id, e.Body));
        Assert.Equal(102ul, seen[0].Step);
    });

    [Fact]
    public void A_creature_that_was_in_the_air_already_did_not_just_take_off() => OnBroker((kiln, read) =>
    {
        var seen = new List<FlightPhaseChangedEvent>();
        using var sub = kiln.Run(() => Events.On<FlightPhaseChangedEvent>(seen.Add));
        _ = Leased(kiln);
        kiln.Step(3);
        read(FlightPhase.Airborne, default);  // a stock flyer, or a rider who left it up there
        Assert.Empty(seen);
        read(FlightPhase.Landing, default);
        Assert.Equal((FlightPhase.Airborne, FlightPhase.Landing), Assert.Single(seen.Select(e => (e.Before, e.After))));

        seen.Clear();
        _ = Leased(kiln);  // a second creature: its lease and its take-off in one step
        read(FlightPhase.TakingOff, default);
        kiln.Step(3);
        Assert.Contains((FlightPhase.Grounded, FlightPhase.TakingOff), seen.Select(e => (e.Before, e.After)));
    });

    [Fact]
    public void Nothing_is_read_for_the_event_while_nobody_listens() => OnBroker((kiln, read) =>
    {
        _ = Leased(kiln);
        read(FlightPhase.Airborne, default);
        read(FlightPhase.Landing, default);
        Assert.Equal(0, _stub.ReadCalls);

        var seen = new List<FlightPhaseChangedEvent>();
        using var sub = kiln.Run(() => Events.On<FlightPhaseChangedEvent>(seen.Add));
        read(FlightPhase.Airborne, default);  // the first reading after that is where it starts
        Assert.Equal((1, 0), (_stub.ReadCalls, seen.Count));
        // It only looks: the listener is any mod, and the flight's own mod may know only the older calls.
        Assert.Equal(CreatureControlNative.ReadingLookOnly, _stub.PreFlags);
        read(FlightPhase.Grounded, default);
        Assert.Equal((FlightPhase.Airborne, FlightPhase.Grounded), Assert.Single(seen.Select(e => (e.Before, e.After))));
    });

    [Fact]
    public void A_landing_the_engine_finishes_is_not_broken_off() => OnStub(kiln =>
    {
        _stub.NextState = State(FlightPhase.Landing, FlightResult.Accepted);  // what the service says once the stop is sent
        var state = kiln.Run(() => CreatureControl.CancelLanding(Authority));
        Assert.Equal((FlightPhase.Landing, FlightResult.NotReady), (state.Phase, state.Result));
    });

    [Fact]
    public void Stale_landing_broken_is_not_re_reported_across_Airborne_Suspended_Airborne_while_Landing_Suspended_Airborne_keeps_it() => OnBroker((kiln, read) =>
    {
        var seen = new List<FlightPhaseChangedEvent>();
        using var sub = kiln.Run(() => Events.On<FlightPhaseChangedEvent>(seen.Add));
        _ = Leased(kiln);
        kiln.Step(3);

        // 1. Landing breaks off over water -> reported once as Landing -> Airborne (Water).
        read(FlightPhase.Airborne, LandingRefusal.Pending);
        read(FlightPhase.Landing, LandingRefusal.Pending);
        read(FlightPhase.Airborne, LandingRefusal.Water);
        // 2. Later while Airborne, native still retains f->broken = Water across Suspended -> Airborne:
        //    must NOT re-report Water as a fresh broken landing!
        read(FlightPhase.Suspended, LandingRefusal.Pending);
        read(FlightPhase.Airborne, LandingRefusal.Water);
        // 3. Entering Suspended directly from Landing and breaking off on resume: MUST report Blocked!
        read(FlightPhase.Landing, LandingRefusal.Pending);
        read(FlightPhase.Suspended, LandingRefusal.Pending);
        read(FlightPhase.Airborne, LandingRefusal.Blocked);

        var none = LandingRefusal.None;
        Assert.Equal(new (FlightPhase, FlightPhase, LandingRefusal)[]
        {
            (FlightPhase.Airborne, FlightPhase.Landing, none),
            (FlightPhase.Landing, FlightPhase.Airborne, LandingRefusal.Water),
            (FlightPhase.Airborne, FlightPhase.Suspended, none),
            (FlightPhase.Suspended, FlightPhase.Airborne, none),
            (FlightPhase.Airborne, FlightPhase.Landing, none),
            (FlightPhase.Landing, FlightPhase.Suspended, none),
            (FlightPhase.Suspended, FlightPhase.Airborne, LandingRefusal.Blocked),
        }, seen.Select(e => (e.Before, e.After, e.Refusal)));
    });

    [Fact]
    public void The_retired_instance_keeps_its_tick_check_and_then_asks_nothing() => OnStub(kiln =>
    {
        var old = HostAccess.CreateContext(new ModInfo("flight-retired", "Flight retired", "1", ""), Backend.Current.OwnerCreate("flight-retired"), "");
        kiln.Run(() => old.Retire());
        var onTick = kiln.Run(() =>
        {
            var answers = new List<string>();
            foreach (var (_, call) in Members)
                LateCalls.LateCall(old, () => answers.Add(call()), () => _stub.Total, LateCallShapes.OnTick);
            return answers;
        });
        Assert.Equal(Refused, onTick);
        foreach (var (_, call) in Members)
            LateCalls.LateCall(old, () => Assert.Throws<InvalidOperationException>(() => call()), () => _stub.Total, LateCallShapes.DeadOnWorker);
        Assert.Equal(0, _stub.Total);
    });
}

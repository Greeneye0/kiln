// SPDX-License-Identifier: MIT
// The native table of kiln.creature_control v1 (native/core/abi/services/kiln_creature_control.h), mirrored field by
// field. Sizes: body key 24, request 48, state 248 bytes (pinned by Kiln.CreatureControl.Tests).
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class CreatureControlNative
{
    public const string Service = "kiln.creature_control";
    public const uint Version = 1;

    // KilnResult
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5, Revoked = 6, Internal = 7;

    public const uint BaselineEnemy = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct BodyKey
    {
        public ulong WorldEpoch, BodyGeneration;
        public uint Entity, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Request
    {
        public uint Size, Role;
        public BodyKey Body;
        public ulong RequestId;
        public uint Flags, Reserved;
    }

    /// <summary>Request.Flags, for Kiln's own services: the entry of a base lease waits for a ready body (registry.h).</summary>
    public const uint WaitForReady = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct State
    {
        public uint Size, LeaseState, Result, RequestedRole, EffectiveRole, ChangedMask;
        public BodyKey Body;
        public ulong Lease, WinningLease, RequestId, TransitionSequence, NoticeSequence;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, BodyKey*, int> BindBody;
        public delegate* unmanaged[Cdecl]<ulong, Request*, State*, int> AcquireControl;
        public delegate* unmanaged[Cdecl]<ulong, ulong, State*, int> QueryControl;
        public delegate* unmanaged[Cdecl]<ulong, ulong, BodyKey, ulong, uint*, int> CanDrive;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> ReleaseControl;
        public delegate* unmanaged[Cdecl]<ulong, State*, uint, uint*, uint*, int> Notices;
        public delegate* unmanaged[Cdecl]<BodyKey, uint, int> Quarantine;
        public delegate* unmanaged[Cdecl]<ulong, BodyKey, int> BodyRetired;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint> RootPolicy;
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> NextRequest;
        public delegate* unmanaged[Cdecl]<ulong, BodyKey, int> ReleaseBody;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GroundCommand
    {
        public uint Size, Gait;
        public BodyKey Body;
        public ulong Lease, TransitionSequence;
        public float MoveX, MoveZ, LookX, LookZ;
        public uint Jump, Reserved;
        public float Pivot;
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GroundTable
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<ulong, GroundCommand*, uint*, int> DriveGround;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MoverSpawnCommand
    {
        public uint Size, Reserved;
        public Guid Template;
        public double X, Y, Z;
        public float YawDegrees;
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MoverTable
    {
        public GroundTable Ground;
        public delegate* unmanaged[Cdecl]<ulong, MoverSpawnCommand*, State*, int> SpawnMover;
        public delegate* unmanaged[Cdecl]<ulong, BodyKey, int> RetireMover;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightAuthority
    {
        public BodyKey Body;
        public ulong Lease, TransitionSequence;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightProfile
    {
        public uint Size, Mode;
        public float Horizontal, Climb, Acceleration, Ceiling, Deceleration, TurnRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightCommand
    {
        public uint Size, Reserved;
        public FlightAuthority Authority;
        public Vector3 Move, Look;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightState
    {
        public uint Size, Phase, Result, Reserved;
        public ulong CommandStep;
        public Vector3 Velocity;
        public float Clearance;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightTable
    {
        public MoverTable Mover;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightProfile*, FlightState*, int> Start;
        public delegate* unmanaged[Cdecl]<ulong, FlightCommand*, uint*, int> Drive;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightState*, int> Inspect;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightSite
    {
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LandingTable
    {
        public FlightTable Flight;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightSite*, FlightState*, int> Land;
    }

    // KILN_TAKE_OFF_* flags
    public const uint TakeOffHasProfile = 1, TakeOffHasBody = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightBody
    {
        public Vector3 From, To;
        public float Radius;
        public uint Reserved;
    }

    // Players' flight (0.2.0-dev.33.28). profile.mode is KILN_FLIGHT_HOVER 0 or _MOMENTUM 1.
    [StructLayout(LayoutKind.Sequential)]
    public struct FlightTakeOffCommand
    {
        public uint Size, Style, Flags, Reserved;
        public FlightProfile Profile;
        public FlightBody Body;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightVelocityCommand
    {
        public uint Size, Flags;
        public FlightAuthority Authority;
        public Vector3 Velocity, Look;
        public fixed float Attitude[4];
        public Vector3 Pivot;  // with VelocityHasPivot
        public uint Reserved;
        public FlightSite Place;  // with VelocityHasPlace
        public float MaxSpeed;  // 0: none
        public uint Reserved2;
    }

    // flags bit 0: the site is set, else right below
    [StructLayout(LayoutKind.Sequential)]
    public struct FlightLandingCommand
    {
        public uint Size, Style, Flags, Reserved;
        public FlightSite Site;
    }

    // KILN_LANDING_CHECK_* flags
    public const uint CheckHasSite = 1, CheckWaterNotChecked = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct LandingCheckReply
    {
        public uint Size, Refusal, Flags, Reserved;
        public FlightSite Site;
        public ulong Step;
    }

    // KILN_FLIGHT_READING_* flags: a velocity order is in force; mode and profile, the body, the contact, the pivot are set
    public const uint ReadingVelocityDriven = 1, ReadingHasProfile = 2, ReadingHasBody = 4, ReadingHasContact = 8,
        ReadingHasPivot = 16, ReadingHasAhead = 32, ReadingHasPlace = 64;
    public const uint ReadingLookOnly = 1u << 31;  // on the way in: the flight keeps the rules it has
    // FlightVelocityCommand.Flags; a pivot only with an attitude, a place only with a zero velocity
    public const uint VelocityHasAttitude = 1, VelocityHasPivot = 2, VelocityHasPlace = 4, VelocityOnGround = 8;

    public const uint ContactHasPosition = 1;  // FlightContact.Flags

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightContact
    {
        public ulong Step;
        public FlightSite Position;
        public uint Entity, Kind, Flags;  // kind KILN_FLIGHT_CONTACT_*
        public Vector3 Normal, Before, After;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlightReadingReply
    {
        public uint Size, Phase, Result, TakeOff;
        public ulong Step, CommandStep;
        public Vector3 Velocity, Commanded;
        public float Height;
        public uint Ground, Mode, Flags;
        public FlightProfile Profile;
        public LandingCheckReply Landing;
        public uint LandingBroken, Reserved;
        public fixed float Attitude[4];  // x, y, z, w: as measured; all zero when nothing was read
        public FlightBody Body;
        public FlightContact Contact;
        public Vector3 Pivot;
        public uint Reserved2;
        public FlightSite Ahead;  // with ReadingHasAhead
        public fixed float AheadAttitude[4];  // all zero when nothing was read
        public float AheadSeconds;
        public uint Reserved3;
        public FlightSite Place;  // with ReadingHasPlace
        public float MaxSpeed;
        public uint Walk;
    }

    /// <summary>The 200-byte table: the entries after <c>land_flight</c>. Each is checked against header.size by itself.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlayerFlightTable
    {
        public LandingTable Landing;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightTakeOffCommand*, FlightState*, int> TakeOff;
        public delegate* unmanaged[Cdecl]<ulong, FlightVelocityCommand*, uint*, int> DriveVelocity;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightReadingReply*, int> ReadFlight;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightLandingCommand*, LandingCheckReply*, int> CheckLanding;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightLandingCommand*, LandingCheckReply*, int> Land;
        public delegate* unmanaged[Cdecl]<ulong, FlightAuthority*, FlightState*, int> CancelLanding;
    }

    private static Table* _table;
    private static bool _tableOverridden;

    /// <summary>The table, or null when kiln.creature_control is not here (its row says why). A missing table is asked
    /// for again at the next use, so one published later is found.</summary>
    public static Table* T => _tableOverridden ? _table : (_table != null ? _table : (_table = Services.Get<Table>(Service, Version)));

    internal readonly struct TableOverride
    {
        public readonly Table* Table;
        public readonly bool Overridden;
        public TableOverride(Table* table, bool overridden) { Table = table; Overridden = overridden; }
    }

    internal static TableOverride SwapTableForTest(Table* table, bool overridden = true)
    {
        var prev = new TableOverride(_table, _tableOverridden);
        _table = table;
        _tableOverridden = overridden;
        return prev;
    }

    internal static void ReportCapForTest(string name, bool available) =>
        Capabilities.Report(name, available ? CapabilityState.Available : CapabilityState.Unavailable,
                            available ? CapabilityReason.None : CapabilityReason.ServiceMissing,
                            available ? "" : "kiln.creature_control with default flight profiles is not available");

    public static string ReasonOf(in State s)
    {
        fixed (byte* p = s.Reason)
        {
            var n = 0;
            while (n < 160 && p[n] != 0) n++;
            return System.Text.Encoding.UTF8.GetString(p, n);
        }
    }
}

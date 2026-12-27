// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_camera.h (kiln.camera v1, and the lease read appended in 1.0). The sizes are
// pinned by Kiln.Camera.Tests to the numbers of native/services/camera/abi_asserts.h.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class CameraNative
{
    public const string Service = "kiln.camera";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5, Revoked = 6;

    // KilnCameraRequest.parts
    public const uint PartMode = 1, PartPath = 2, PartProfile = 4, PartShake = 8, PartLens = 16, PartClip = 32;
    public const uint PartCut = 64, PartDetail = 128, PartRadius = 256, PartSlope = 512;
    // KilnCameraRequest.lens_source
    public const uint LensNone = 0, LensConstant = 1, LensKeys = 2;
    // KilnCameraResult.flags
    public const uint MayHaveApplied = 1, AlreadyEnded = 2;
    // KilnCameraProfile.collision_policy
    public const uint CollisionNone = 0, CollisionCloser = 1;
    public const int MaxKeys = 256, MaxDurationMs = 120000, MaxSpeedRows = 16, MaxKicks = 16;

    [StructLayout(LayoutKind.Sequential)]
    public struct Pose
    {
        public double X, Y, Z;
        public float Qx, Qy, Qz, Qw;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Key
    {
        public uint AtMs, Reserved;
        public Pose Pose;
        public float FovDegrees;
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Profile
    {
        public uint Size, Follow, RotationMode, Collision;
        public float Distance, OffsetX, OffsetY, OffsetZ, OffsetWorldY, Qx, Qy, Qz, Qw;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Shake
    {
        public float Amplitude, Frequency;
        public uint FalloffMs, Seed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Closer
    {
        public float BallMetres, LeastMetres;
        public uint InMs, OutMs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SpeedRow
    {
        public float Speed, Metres, Degrees, TrembleMetres;
    }

    [System.Runtime.CompilerServices.InlineArray(MaxSpeedRows)]
    public struct SpeedRows
    {
        private SpeedRow _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Motion
    {
        public uint SpeedRowCount, SpeedEaseMs;
        public float LeadSeconds, LeadMostMetres;
        public uint LeadEaseMs;
        public float TrembleHz;
        public SpeedRows Rows;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Tilt
    {
        public float DegreesPerTurnRate, MostDegrees;
        public uint EaseMs, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KickPush
    {
        public uint Size;
        public float X, Y, Z;
        public uint RiseMs, FallMs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Request
    {
        public uint Size, Parts, Endpoint, Player;
        public uint InputPolicy, DurationMs, BlendInMs, BlendOutMs;
        public int Priority;
        public uint LensSource;
        public float FovDegrees;
        public byte CameraId, Transition, Reserved0, Reserved1;
        public Profile Profile;
        public Shake Shake;
        public uint KeyCount;
        public Key* Keys;
        public Closer Closer;
        public Motion Motion;
        public Tilt Tilt;
        public float NearPlane, FarPlane, CutAbove, DetailRadius;
        public double DetailX, DetailY, DetailZ;
        public double CutPointX, CutPointZ;
        public float CutRiseX, CutRiseZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public uint Size, Ok, ReasonCode, CommitScope, Flags, Endpoint, Player, Generation;
        public ulong Lease, Revision, Frame;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Change
    {
        public uint Size, Kind, Endpoint, Player, Generation, EndReason, ReasonCode, Reserved;
        public ulong Lease, Revision, Frame;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Visual
    {
        public uint Size, Valid, Generation, Reserved;
        public ulong Frame, TargetSampleStep, CapturedNs;
        public Pose Pose;
        public float FovRadians, Aspect, Near, Far;
        public float HeldCloserMetres;
        public float TargetSpeed;
        public float TargetTurnRate;
        public float TiltDegrees;
        public float KickX, KickY, KickZ;
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, uint, ulong*, int> Capabilities;
        public delegate* unmanaged[Cdecl]<ulong, Request*, ulong*, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, int> Apply;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, Request*, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, int> Update;
        public delegate* unmanaged[Cdecl]<ulong, ulong, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, int> End;
        public delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<Change*, void*, void>, void*, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<Visual*, uint*, int> GetVisual;
        public delegate* unmanaged[Cdecl]<ulong, void*, int> BindTransport;
        public delegate* unmanaged[Cdecl]<ulong, int> UnbindTransport;
        public delegate* unmanaged[Cdecl]<ulong, ulong, ulong, uint, uint, NativeStr, int> TransportEnded;
        // since 1.0 (the version stays 1): only when the header covers them (R)
        public delegate* unmanaged[Cdecl]<ulong, LeaseInfo*, Key*, uint, int> LeaseInfo;
        public delegate* unmanaged[Cdecl]<uint, uint, ulong*, uint, uint*, int> LeasesOf;
        // since 0.2.0-dev.33.28
        public delegate* unmanaged[Cdecl]<ulong, ulong, KickPush*, uint*, int> Kick;
    }

    // KilnCameraLeaseInfo.state and .flags (since 1.0)
    public const uint LeasePending = 1, LeaseActive = 2, LeaseEnding = 3;
    public const uint LeaseUpdatePending = 1;

    /// <summary>KilnCameraLeaseInfo (lease_info, since 1.0) has 560 bytes with the request at 56.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LeaseInfo
    {
        public uint Size, State, Endpoint, Player, Generation, Flags;
        public ulong Owner, Lease, Revision;
        public uint ElapsedMs, Reserved;
        public Request Request;
    }

    /// <summary>The service's table when it has the lease read (kiln.camera of 1.0 or later: the header covers lease_info and
    /// leases_of), else null.</summary>
    public static Table* R
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= LeaseReadEnd ? t : null;
        }
    }

    private const uint LeaseReadEnd = 104;

    /// <summary>KilnCameraTransport: the bridge Kiln.Camera binds (CameraBridgeStartup). 40 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Transport
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, ulong, ulong, Request*, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, int> Submit;
        public delegate* unmanaged[Cdecl]<uint, ulong*, int> Caps;
        public delegate* unmanaged[Cdecl]<ulong, void> Retire;
        public delegate* unmanaged[Cdecl]<ulong, ulong, KickPush*, uint*, int> Kick;
    }

    public const uint EndpointServerMode = 1, EndpointLocal = 2, EndpointRemote = 3;

    private static Table* _table;

    /// <summary>The service's table, or null. Looked up again while it is missing.</summary>
    public static Table* T => _table != null ? _table : (_table = Services.Get<Table>(Service, Version));
}

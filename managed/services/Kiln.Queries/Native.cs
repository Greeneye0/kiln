// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_queries.h (kiln.queries v1; the water member in Water.cs, the water writes in
// WaterWrites.cs).
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe partial class QueriesNative
{
    public const string Service = "kiln.queries";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4;
    public const uint Sphere = 0, Box = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
        public Vec3(WorldPosition p) { X = p.X; Y = p.Y; Z = p.Z; }
        public readonly WorldPosition Position => new(X, Y, Z);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RayRequest
    {
        public uint Size, Realm;
        public Vec3 From, To;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RayResult
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Hit, Material;
        public ushort Voxel, Reserved;
        public Vec3 Position;
        public double Distance;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EntityRequest
    {
        public uint Size, Shape;
        public Vec3 Center, HalfExtents;
        public double Radius;
        public uint Exclude, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EntityResult
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Written, Total;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathRequest
    {
        public uint Size, Anchor;
        public Vec3 From, To;
        public double HorizontalSpace, VerticalSpace;
        public uint MaxIterations, ClosestFallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathAdmission
    {
        public uint Size, Ok;
        public ulong Request;
        public uint Status, Reserved;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathUpdate
    {
        public uint Size, Before, After, Status;
        public ulong Request, Sequence;
        public uint Generation, Anchor;
        public uint Terminal, Ok, GameResult, ReachesTarget;
        public uint PointCount, Steps;
        public double Length;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathPoint
    {
        public Vec3 Position;
        public uint RawMove, Reserved;
    }

    public const int BufferTooSmall = 5, Revoked = 6;
    public const uint NoGameResult = 0xffffffff;
    public const int MaxPathPoints = 4096;

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<RayRequest*, RayResult*, int> RayVoxels;
        public delegate* unmanaged[Cdecl]<EntityRequest*, uint*, uint, EntityResult*, int> Entities;
        public delegate* unmanaged[Cdecl]<ulong, PathRequest*, PathAdmission*, int> PathSubmit;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> PathCancel;
        public delegate* unmanaged[Cdecl]<ulong, PathUpdate*, PathPoint*, uint, uint*, int> PathPoll;
        public delegate* unmanaged[Cdecl]<ulong, int> PathRetire;
    }

    // since 0.2.0-dev.32 (the Gate, lane G10): the ray and entity queries for the asking mod, whose frame-read budget
    // counts what they read; used only when the header covers them
    [StructLayout(LayoutKind.Sequential)]
    public struct TableTail
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<ulong, RayRequest*, RayResult*, int> RayVoxelsBy;
        public delegate* unmanaged[Cdecl]<ulong, EntityRequest*, uint*, uint, EntityResult*, int> EntitiesBy;
    }

    // since dev.33: follows the 176-byte shipped kiln.queries prefix (TableWaterWrites = 104 bytes +
    // path_submit_ex, path_poll_ex, door_bind/state/set/lock/release_owner, playable_bounds, shroud_sample = 72 bytes).
    [StructLayout(LayoutKind.Sequential)]
    public struct PlacementTail
    {
        public TableWaterWrites Base;
        public nint PathSubmitExSlot;
        public nint PathPollExSlot;
        public nint DoorBindSlot;
        public nint DoorStateSlot;
        public nint DoorSetSlot;
        public nint DoorLockSlot;
        public nint DoorReleaseOwnerSlot;
        public nint PlayableBoundsSlot;
        public nint ShroudSampleSlot;
        public delegate* unmanaged[Cdecl]<ulong, EntityRequest*, uint*, uint, EntityResult*, int> PlacementOriginsBy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VolumeTail
    {
        public PlacementTail Previous;
        public delegate* unmanaged[Cdecl]<ulong, uint, EntityRequest*, uint*, uint, uint, EntityResult*, int> Check;
    }

    public static VolumeTail* Volume
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(VolumeTail) && ((VolumeTail*)t)->Check != null
                ? (VolumeTail*)t : null;
        }
    }

    public static PlacementTail* Placement
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(PlacementTail) && ((PlacementTail*)t)->PlacementOriginsBy != null
                ? (PlacementTail*)t : null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlacementWorld
    {
        public ServiceHeader Header;
        private fixed byte _throughWrapOriginal[352];
        public delegate* unmanaged[Cdecl]<uint> InProgram;  // kiln.world v4, offset 360
    }

    public static bool? InsideProgram()
    {
        var world = Services.Get<PlacementWorld>("kiln.world", 4);
        return world != null && world->InProgram != null ? world->InProgram() != 0 : null;
    }

    /// <summary>The owner-taking members when the service has them, else null.</summary>
    public static TableTail* Owned
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableTail) ? (TableTail*)t : null;
        }
    }

    private static Table* _table;

    /// <summary>The service's table, or null. Looked up again while it is missing.</summary>
    public static Table* T => _table != null ? _table : (_table = Services.Get<Table>(Service, Version));

    /// <summary>For the test kit's next harness: look the table up again.</summary>
    internal static void Forget()
    {
        _table = null;
        _cells = null;
    }
}

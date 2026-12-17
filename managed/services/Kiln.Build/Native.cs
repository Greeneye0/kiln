// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_build.h (kiln.build v1). Layouts are checked by size at first use.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class BuildNative
{
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5,
        Revoked = 6, Internal = 7;

    // KILN_BUILD_F_*
    public const uint FRespectZones = 1u << 0, FInBases = 1u << 1, FAllowAltars = 1u << 2, FUnloaded = 1u << 3,
        FDryRun = 1u << 4, FTransient = 1u << 5;

    // KILN_BUILD_R_*
    public const uint RChanged = 1u << 0, RVerified = 1u << 1, RZone = 1u << 2, RBase = 1u << 3, RNotLoaded = 1u << 4,
        RDryRun = 1u << 5, RKept = 1u << 6;

    // KILN_BUILD_ZONE_* (KilnBuildZoneQuery.result, since 0.2.0-dev.32.17)
    public const uint ZoneLenient = 1u << 0, ZoneStrict = 1u << 1, ZoneOutside = 1u << 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
        public Vec3(WorldPosition p) { X = p.X; Y = p.Y; Z = p.Z; }
        public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
        public WorldPosition ToPosition() => new(X, Y, Z);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GuidBytes
    {
        public fixed byte B[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Grid
    {
        public uint Size, Level;
        public double CellSize;
        public Vec3 Origin;
        public fixed int CellsMin[3];
        public fixed int CellsMax[3];
        public fixed uint TileCells[2];
        public fixed uint Tiles[2];
        public uint Block, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public uint Size, Flags;
        public ulong CellsChanged;
        public uint BlocksWritten, Zone;
        public fixed int BoxOrigin[3];
        public fixed uint BoxDims[3];
        public double Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Write
    {
        public uint Size, Flags;
        public fixed int Origin[3];
        public fixed uint Dims[3];
        public ushort* Cells;
        public byte* Mask;
        public uint Actor, Reserved;
        public NativeStr OriginMod;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Shape
    {
        public uint Size, Flags, Op, Kind;
        public Vec3 Center, Half;
        public double LevelY;
        public float Strength;
        public uint Passes;
        public byte Material, FromMaterial, Reserved0, Reserved1;
        public uint Actor;
        public NativeStr OriginMod;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Prop
    {
        public uint Size, Flags;
        public GuidBytes Template;
        public NativeStr TemplateName;
        public Vec3 Position;
        public fixed float Rotation[4];
        public uint ItemId, Actor;
        public NativeStr OriginMod;
        // since 0.2.0-dev.32.17 (KilnBuildProp is 112 bytes; the older record 104): the absolute uniform scale, 0 = the template's own
        public float Scale;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PropInfo
    {
        public uint Size, Entity;
        public GuidBytes Template;
        public Vec3 Position;
        public fixed float Rotation[4];
        public fixed float Scale[3];
        public uint ItemId, Kind, Flags;
        public fixed byte Name[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Base
    {
        public uint Size, Altar;
        public Vec3 Center, Half;
        public uint Abandoned, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Read, Write, Props, World;
        public ulong Reads, Writes, CellsRead, CellsWritten, BlocksWritten, PropsPlaced, PropsRemoved, Refused;
        public fixed byte Detail[160];
        public byte Persist;
        public fixed byte Reserved[7];
        public ulong KeptChunks, SavesSeen, BoxesAdded;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BlockInfo
    {
        public uint Size, Refusal, Kind, Material, Fill;
        public int Provenance, Hardness, Health, Damage;
        public uint Reserved;
        public Vec3 Center;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Break
    {
        public uint Size, Flags;
        public fixed int Origin[3];
        public fixed uint Dims[3];
        public fixed int Damage[5];
        public uint Reserved;
        public fixed byte Materials[32];
        public byte* Selection;
        public uint Actor, BuildFlags;
        public NativeStr OriginMod;
        public double TerrainHealthScale, TerrainHealSeconds;
        public Vec3 SphereCenter;
        public double SphereRadius, SphereMargin, SphereMinimum;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BreakResult
    {
        public uint Size, Refusal, Flags, Reserved;
        public ulong Considered, Damaged, Removed, Dropped;
        public ulong ProtectedCells, UnknownCells, UnbreakableCells, ExcludedCells;
        public Result Write;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<Grid*, int> GetGrid;
        public delegate* unmanaged[Cdecl]<int*, uint*, int> Ready;
        public delegate* unmanaged[Cdecl]<int*, uint*, ushort*, nuint, int> Read;
        public delegate* unmanaged[Cdecl]<Write*, Result*, int> WriteCells;
        public delegate* unmanaged[Cdecl]<Shape*, int*, uint*, int> ShapeBox;
        public delegate* unmanaged[Cdecl]<Shape*, Result*, int> RunShape;
        public delegate* unmanaged[Cdecl]<Prop*, uint*, int> PropPlace;
        public delegate* unmanaged[Cdecl]<uint, int> PropRemove;
        public delegate* unmanaged[Cdecl]<Vec3, Vec3, uint, PropInfo*, nuint, nuint*, int> PropsInBox;
        public delegate* unmanaged[Cdecl]<uint, PropInfo*, int> PropInfoOf;
        public delegate* unmanaged[Cdecl]<Base*, nuint, nuint*, int> Bases;
        public delegate* unmanaged[Cdecl]<uint, uint> ItemMaterial;
        public delegate* unmanaged[Cdecl]<uint, GuidBytes*, int> ItemTemplate;
        public delegate* unmanaged[Cdecl]<int*, uint*, int> Keep;
        public delegate* unmanaged[Cdecl]<int*, uint*, ulong*, int> Release;
        public delegate* unmanaged[Cdecl]<uint, uint, int> TerrainBudgetReserve;
        public delegate* unmanaged[Cdecl]<double, void> TerrainBudgetCharge;
        public nint GridForSession;
        public delegate* unmanaged[Cdecl]<Vec3, BlockInfo*, int> BlockAt;
        public delegate* unmanaged[Cdecl]<Vec3, Vec3, uint, BlockInfo*, int> FindWall;
        public delegate* unmanaged[Cdecl]<Break*, BreakResult*, int> BreakBox;
    }

    // since 0.2.0-dev.32 (the Gate): the edits with the caller's owner, so the Gate's records of worldState's build,
    // terrain and destroy actions name the mod (Conflicts). The same calls at once (kiln_build.h, offset 184).
    [StructLayout(LayoutKind.Sequential)]
    public struct TableBy
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<ulong, Write*, Result*, int> WriteCellsBy;
        public delegate* unmanaged[Cdecl]<ulong, Shape*, Result*, int> RunShapeBy;
        public delegate* unmanaged[Cdecl]<ulong, Prop*, uint*, int> PropPlaceBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, int> PropRemoveBy;
        public delegate* unmanaged[Cdecl]<ulong, Break*, BreakResult*, int> BreakBoxBy;
    }

    // KilnBuildZoneQuery (104 bytes): the game's placement-zone checks of a box (since 0.2.0-dev.32.17)
    [StructLayout(LayoutKind.Sequential)]
    public struct ZoneQuery
    {
        public uint Size, Result;
        public Vec3 NoBuildMin, NoBuildMax, BoundsMin, BoundsMax;
    }

    // since 0.2.0-dev.32.17: zone_query at offset 224 (feature build.placement)
    [StructLayout(LayoutKind.Sequential)]
    public struct TableZones
    {
        public TableBy By;
        public delegate* unmanaged[Cdecl]<ZoneQuery*, int> ZoneQuery;
    }

    // KilnBuildVoxelStoreStats (120 bytes): live Solid VoxelStore dynamic-expansion telemetry (since 0.2.0-dev.33.10)
    [StructLayout(LayoutKind.Sequential)]
    public struct VoxelStoreStats
    {
        public uint Size, DynamicEnabled, ServerChunks, ServerPoolCount, ServerPendingMips;
        public uint ClientChunks, ClientPoolCount, ClientPendingMips;
        public ulong ServerUsedPayload, ServerTruePhysical, ServerCapacityBytes;
        public ulong ClientUsedPayload, ClientTruePhysical, ClientCapacityBytes;
        public ulong OsSafeHeadroom, ConfiguredMaxBytes, OsTotalPhys, OsAvailPhys;
        public uint ServerActive, ClientActive;
    }

    // since 0.2.0-dev.33.10: voxel_store_stats at offset 272 (table size 280 bytes)
    [StructLayout(LayoutKind.Sequential)]
    public struct TableVoxelStore
    {
        public TableZones Zones;
        public nint WriteBlocks, KeptChunks, PropGeometry, PropsOverlapping, PropColliderBounds;
        public delegate* unmanaged[Cdecl]<VoxelStoreStats*, int> VoxelStoreStats;
    }

    /// <summary>The table with voxel_store_stats when this kiln.build has it, else null.</summary>
    public static TableVoxelStore* VoxelStore(Table* t) =>
        t != null && t->Header.Size >= (uint)sizeof(TableVoxelStore) && sizeof(TableVoxelStore) == 280 && sizeof(VoxelStoreStats) == 120 ? (TableVoxelStore*)t : null;

    /// <summary>The table with zone_query when this kiln.build has it, else null.</summary>
    public static TableZones* Zones(Table* t) =>
        t != null && t->Header.Size >= (uint)sizeof(TableZones) && sizeof(ZoneQuery) == 104 ? (TableZones*)t : null;

    // the owner forms when this kiln.build has them and a mod is calling (else the members above, counted under kiln.build)
    public static TableBy* By(Table* t, out ulong owner)
    {
        owner = Services.CallerOwner;
        return t != null && owner != 0 && t->Header.Size >= (uint)sizeof(TableBy) ? (TableBy*)t : null;
    }

    /// <summary>kept_chunks' answers (since 0.2.0-dev.33.2): Ok, or the exception for the code.</summary>
    public static void CheckKept(int rc)
    {
        switch (rc)
        {
            case Ok: return;
            case Unavailable: throw new BuildException("kiln.build kept_chunks: unavailable (Kiln's save regions are not hooked on this build, or no server world runs)", rc);
            default: Build.Check(rc, "kept_chunks"); return;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Prefix
    {
        public ServiceHeader Header;
        public fixed byte Rows[128]; // original v1 through release; optional tail is checked member-by-member
    }

    private static Table* _table;

    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            // Startup reports capabilities before a late publisher/test backend may offer the table. Cache a binding,
            // never its absence, so reporting a row cannot permanently disable otherwise-working Build calls.
            if (sizeof(Grid) != 88 || sizeof(Result) != 56 || sizeof(Write) != 72 || sizeof(Shape) != 104 ||
                sizeof(Prop) != 112 || sizeof(PropInfo) != 216 || sizeof(Base) != 64 || sizeof(Status) != 264 ||
                sizeof(BlockInfo) != 64 || sizeof(Break) != 184 || sizeof(BreakResult) != 136 || sizeof(Table) != 184)
                throw new InvalidOperationException("Kiln.Build: native layout mismatch (kiln_build.h changed)");
            _table = (Table*)Services.Get<Prefix>("kiln.build", 1);
            return _table;
        }
    }

    public static string Utf8Z(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }

    public static Guid ReadGuid(GuidBytes* g)
    {
        Span<byte> b = stackalloc byte[16];
        for (var i = 0; i < 16; i++) b[i] = g->B[i];
        return new Guid(b);
    }

    public static void WriteGuid(Guid id, GuidBytes* g)
    {
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b);
        for (var i = 0; i < 16; i++) g->B[i] = b[i];
    }
}

// SPDX-License-Identifier: MIT
// Queries.GroundHeight and Queries.ShapeCast (since 0.2.0-dev.33.28): how high the ground is under a point, and how far a
// ball or a box is free, from a world's own half-metre cells. Wrapper for kiln.queries.cells
// (native/core/abi/services/kiln_queries.h; docs/kiln/services/queries.md "Ground height and shape casts").
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>How high the ground is under a point (<see cref="Queries.GroundHeight"/>). Since 0.2.0-dev.33.28.
/// Not <see cref="Ok"/>: nothing is known, and <see cref="Reason"/> says why: <c>WorldNotReady</c> (that world is not
/// there), <c>NotLoaded</c> (the game has not loaded the ground there), <c>OutOfGrid</c>.</summary>
/// <param name="Ok">True when the cells were read.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="Found">True when there is ground within the reach asked for.</param>
/// <param name="Height">The ground's height (a world Y in metres); 0 when not <see cref="Found"/>.</param>
public readonly record struct GroundHeightReading(bool Ok, string? Reason, bool Found, double Height) : IKilnResult
{
    /// <summary>The point asked about is itself in the ground: <see cref="Height"/> is its own height. Ask from higher up.</summary>
    public bool Inside { get; init; }

    /// <summary>The packed voxel of the ground's cell: the material in the low byte (1 to 127 terrain, 128 and up a
    /// building's block) and how full it is in the high byte. 0 when not <see cref="Found"/>.</summary>
    public ushort Voxel { get; init; }

    /// <summary>The ground there is a building's block.</summary>
    public bool OnBuilding => Found && (Voxel & 0xff) >= 128;
}

/// <summary>A ball or a box for <see cref="Queries.ShapeCast"/>. Since 0.2.0-dev.33.28. Sizes are metres from the middle,
/// each 0 to <see cref="Queries.MaxCastSize"/>.</summary>
public readonly record struct CastShape
{
    private CastShape(bool isBox, double halfX, double halfY, double halfZ, double yawDegrees) =>
        (IsBox, HalfX, HalfY, HalfZ, YawDegrees) = (isBox, halfX, halfY, halfZ, yawDegrees);

    /// <summary>A box, else a ball.</summary>
    public bool IsBox { get; }

    /// <summary>A box's half size along its own x; a ball's radius.</summary>
    public double HalfX { get; }

    /// <summary>A box's half height; 0 for a ball.</summary>
    public double HalfY { get; }

    /// <summary>A box's half size along its own z; 0 for a ball.</summary>
    public double HalfZ { get; }

    /// <summary>A box turned about the vertical: 0 its z side along +Z, 90 along +X (as <c>YawDegrees</c> elsewhere).</summary>
    public double YawDegrees { get; }

    /// <summary>A ball of this radius. 0 is a line.</summary>
    /// <exception cref="ArgumentException">The radius is not 0 to <see cref="Queries.MaxCastSize"/>.</exception>
    public static CastShape Ball(double radius) => new(false, Size(radius, nameof(radius)), 0, 0, 0);

    /// <summary>A box of these half sizes, turned <paramref name="yawDegrees"/> about the vertical.</summary>
    /// <exception cref="ArgumentException">A half size is not 0 to <see cref="Queries.MaxCastSize"/>, or the yaw is not
    /// finite.</exception>
    public static CastShape Box(double halfX, double halfY, double halfZ, double yawDegrees = 0) =>
        double.IsFinite(yawDegrees)
            ? new(true, Size(halfX, nameof(halfX)), Size(halfY, nameof(halfY)), Size(halfZ, nameof(halfZ)), yawDegrees % 360)
            : throw new ArgumentException($"CastShape.Box: yaw {yawDegrees} is not finite", nameof(yawDegrees));

    private static double Size(double v, string name) =>
        v >= 0 && v <= Queries.MaxCastSize ? v : throw new ArgumentException($"CastShape: {name} {v} is not 0 to {Queries.MaxCastSize} m", name);
}

/// <summary>How far a shape is free on its way (<see cref="Queries.ShapeCast"/>). Since 0.2.0-dev.33.28. Not
/// <see cref="Ok"/>: not all of the way is known, and <see cref="Reason"/> says why: <c>WorldNotReady</c>, <c>NotLoaded</c>
/// (the game has not loaded the ground there; <see cref="Distance"/> is how far the shape was seen to be free),
/// <c>OutOfGrid</c>.</summary>
/// <param name="Ok">True when the way was read.</param>
/// <param name="Reason">Why it is not known; null when <see cref="Ok"/>.</param>
/// <param name="Hit">Something is in the way.</param>
/// <param name="Distance">Metres the shape is free from the start: <see cref="Length"/> when nothing is in the way.</param>
/// <param name="Length">Metres from the start to the end asked about.</param>
/// <param name="Stop">Where the shape's middle is after <see cref="Distance"/>.</param>
public readonly record struct ShapeCastReading(bool Ok, string? Reason, bool Hit, double Distance, double Length, WorldPosition Stop) : IKilnResult
{
    /// <summary>The shape is already in something where it starts (<see cref="Distance"/> 0).</summary>
    public bool StartedInside { get; init; }

    /// <summary>The whole way is known to be free.</summary>
    public bool Free => Ok && !Hit;
}

public static unsafe partial class Queries
{
    /// <summary>The largest ball radius and box half size of <see cref="ShapeCast"/>, in metres. Since 0.2.0-dev.33.28.</summary>
    public const double MaxCastSize = 4;

    /// <summary>The longest <see cref="ShapeCast"/>, in metres. Since 0.2.0-dev.33.28.</summary>
    public const double MaxCastLength = 64;

    /// <summary>True when <see cref="GroundHeight"/> and <see cref="ShapeCast"/> work here. Since 0.2.0-dev.33.28.</summary>
    [AnyThread]
    public static bool CellsAvailable => Capabilities.Is(QueriesCaps.Cells) && QueriesNative.Cells != null;

    /// <summary>How high the ground is at or under <paramref name="from"/>, at most <paramref name="maxDown"/> metres down,
    /// in the server's world or in the world the player's own game draws. Since 0.2.0-dev.33.28. Cheap enough for every
    /// frame: a 4 m block of cells is read once and kept a quarter of a second, however many points ask about it.
    /// <para>It reads the game's half-metre cells: terrain and buildings, never creatures, players, props, placed objects or
    /// water. Terrain is followed smoothly; a building's block is a flat floor at its top, and a wall beside the point does
    /// not lift the ground.</para></summary>
    /// <param name="world"><see cref="WorldKind.Server"/> (tick thread only) or <see cref="WorldKind.Client"/> (any thread,
    /// also inside a wrap stage on a client program; <see cref="WorldKind.Prediction"/> is the same ground).</param>
    /// <param name="from">The point to look from, usually a foot or a hoof, a little above where the ground should be.</param>
    /// <param name="maxDown">How far below <paramref name="from"/> to look, in metres.</param>
    /// <exception cref="ArgumentException">A coordinate is not finite, <paramref name="maxDown"/> is not above 0 and at most
    /// <see cref="MaxRayLength"/>, or <paramref name="world"/> is no world.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.cells</c> is off.</exception>
    /// <exception cref="InvalidOperationException">The server world off the tick thread, or inside a world program's update,
    /// a wrap stage or a game system hook there.</exception>
    [RequiresCapability("queries.cells")]
    public static GroundHeightReading GroundHeight(WorldKind world, WorldPosition from, double maxDown = 4)
    {
        const string api = "Queries.GroundHeight";
        var kind = CellWorld(world, api);
        Finite(from, api, nameof(from));
        if (!(maxDown > 0) || !(maxDown <= MaxRayLength)) throw new ArgumentException($"{api}: maxDown {maxDown} is not above 0 and at most {MaxRayLength}", nameof(maxDown));
        var t = CellsTable(world);
        var request = new QueriesNative.GroundRequest
        {
            Size = (uint)sizeof(QueriesNative.GroundRequest), World = kind, From = new(from), MaxDown = maxDown,
        };
        var result = new QueriesNative.GroundResult { Size = (uint)sizeof(QueriesNative.GroundResult) };
        CellsAnswer(t->Ground(Services.CallerOwner, &request, &result), api, result.Reason);
        if (result.Ok == 0) return new GroundHeightReading(false, CellsReason(result.Reason), false, 0);
        if (result.Found == 0) return new GroundHeightReading(true, null, false, 0);
        return new GroundHeightReading(true, null, true, result.Y) { Inside = result.Inside != 0, Voxel = result.Voxel };
    }

    /// <summary>How far a ball or a box is free on the straight way from <paramref name="from"/> to <paramref name="to"/>
    /// (its middle), in the server's world or in the world the player's own game draws. Since 0.2.0-dev.33.28.
    /// <para>It reads the game's half-metre cells: terrain and buildings. It does <b>not</b> see props, placed objects,
    /// doors, creatures, players or water.</para></summary>
    /// <param name="world">As <see cref="GroundHeight"/>.</param>
    /// <param name="from">Where the middle of the ball or box starts.</param>
    /// <param name="to">Where its middle would end.</param>
    /// <param name="shape">The ball or box to move, <see cref="CastShape.Ball"/> or <see cref="CastShape.Box"/>.</param>
    /// <exception cref="ArgumentException">A coordinate is not finite, the way is longer than <see cref="MaxCastLength"/>,
    /// or <paramref name="world"/> is no world.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.cells</c> is off.</exception>
    /// <exception cref="InvalidOperationException">As <see cref="GroundHeight"/>.</exception>
    [RequiresCapability("queries.cells")]
    public static ShapeCastReading ShapeCast(WorldKind world, WorldPosition from, WorldPosition to, CastShape shape)
    {
        const string api = "Queries.ShapeCast";
        var kind = CellWorld(world, api);
        Finite(from, api, nameof(from));
        Finite(to, api, nameof(to));
        var (dx, dy, dz) = (to.X - from.X, to.Y - from.Y, to.Z - from.Z);
        if (!(Math.Sqrt(dx * dx + dy * dy + dz * dz) <= MaxCastLength)) throw new ArgumentException($"{api}: {from} to {to} is longer than {MaxCastLength} m", nameof(to));
        var t = CellsTable(world);
        var request = new QueriesNative.CastRequest
        {
            Size = (uint)sizeof(QueriesNative.CastRequest), World = kind, From = new(from), To = new(to),
            Shape = shape.IsBox ? QueriesNative.Box : QueriesNative.Sphere,
            Half = new(new WorldPosition(shape.HalfX, shape.HalfY, shape.HalfZ)), YawDegrees = shape.YawDegrees,
        };
        var result = new QueriesNative.CastResult { Size = (uint)sizeof(QueriesNative.CastResult) };
        CellsAnswer(t->Cast(Services.CallerOwner, &request, &result), api, result.Reason);
        return new ShapeCastReading(result.Ok != 0, result.Ok != 0 ? null : CellsReason(result.Reason), result.Hit != 0, result.Distance,
                                    result.Length, result.Stop.Position) { StartedInside = result.Inside != 0 };
    }

    // the native world kind; the server's only on the tick thread (said before the table is asked)
    private static uint CellWorld(WorldKind world, string api)
    {
        switch (world)
        {
            case WorldKind.Server:
                Services.RequireTickThread(api);
                return (uint)WorldKind.Server;
            case WorldKind.Client or WorldKind.Prediction: return (uint)WorldKind.Client;
            default: throw new ArgumentException($"{api}: {world} is not a world with ground", nameof(world));
        }
    }

    private static void Finite(WorldPosition p, string api, string name)
    {
        if (!WaterCoord(p.X) || !WaterCoord(p.Y) || !WaterCoord(p.Z)) throw new ArgumentException($"{api}: {p} is not finite or is out of the world's range", name);
    }

    private static QueriesNative.CellsTable* CellsTable(WorldKind world)
    {
        QueriesCaps.Require(QueriesCaps.Cells);
        var t = QueriesNative.Cells;
        return t != null ? t : throw QueriesCaps.Off(QueriesCaps.Cells);
    }

    private static void CellsAnswer(int rc, string api, NativeStr reason)
    {
        switch (rc)
        {
            case QueriesNative.Ok: return;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused the request");
            case QueriesNative.WrongThread: throw WrongThread(api, reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.Cells);
            default: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
    }

    // the refusals a frame can meet again and again: no new string for them
    private static string CellsReason(NativeStr reason)
    {
        if (reason.Ptr == null || reason.Len == 0) return "Refused";
        var said = new ReadOnlySpan<byte>(reason.Ptr, checked((int)reason.Len));
        return said.SequenceEqual("NotLoaded"u8) ? "NotLoaded"
            : said.SequenceEqual("WorldNotReady"u8) ? "WorldNotReady"
            : said.SequenceEqual("OutOfGrid"u8) ? "OutOfGrid"
            : reason.ToString();
    }
}

internal static unsafe partial class QueriesNative
{
    public const string CellsService = "kiln.queries.cells";

    [StructLayout(LayoutKind.Sequential)]
    public struct GroundRequest  // 40 bytes
    {
        public uint Size, World;
        public Vec3 From;
        public double MaxDown;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GroundResult  // 48 bytes
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Found, Inside;
        public double Y;
        public ushort Voxel, Reserved;
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CastRequest  // 96 bytes
    {
        public uint Size, World;
        public Vec3 From, To;
        public uint Shape, Reserved;
        public Vec3 Half;
        public double YawDegrees;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CastResult  // 72 bytes
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Hit, Inside;
        public double Distance, Length;
        public Vec3 Stop;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CellsTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, GroundRequest*, GroundResult*, int> Ground;
        public delegate* unmanaged[Cdecl]<ulong, CastRequest*, CastResult*, int> Cast;
    }

    private static CellsTable* _cells;

    /// <summary>kiln.queries.cells' table, or null. Looked up again while it is missing.</summary>
    public static CellsTable* Cells => _cells != null ? _cells : (_cells = Services.Get<CellsTable>(CellsService, Version));
}

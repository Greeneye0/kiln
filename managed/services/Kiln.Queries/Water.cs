// SPDX-License-Identifier: MIT
// Queries.WaterAt / WaterDepth / WaterArea (since 0.2.0-dev.32.14): the server's water, read only. Wrapper for
// kiln.queries' water member (native/core/abi/services/kiln_queries.h; docs/kiln/services/queries.md "Water"). The game's
// in-water test and the level search are Town Portals 2.0.4's (GreeneyeDS / Greeneye0, MIT).
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The server's water at one point. Not <see cref="Ok"/>: nothing is known, and <see cref="Reason"/> says why:
/// <c>WorldNotReady</c> (no server world, or the game has not updated its water yet), <c>OtherThread</c> (the game updates
/// its water on another thread than the tick thread, so a read could race it), <c>FrameBudget</c> (the mod's strict
/// frame-read budget is spent). <c>BudgetExceeded</c> is no longer answered (since 0.2.0-dev.32.17 Kiln counts no
/// in-water tests a step).</summary>
/// <param name="Ok">True when the water was read.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="At">The point asked about.</param>
/// <param name="Wet">True when the point is under the water's surface.</param>
/// <param name="SurfaceFound">True when the surface is within the rise asked for: <paramref name="Depth"/> is its height above
/// the point. False with <paramref name="Wet"/> and a rise: the water goes on above it (<paramref name="Depth"/> is the rise).</param>
/// <param name="Depth">Metres from the point up to the surface (lower bound, ~1 mm steps); 0 when dry or when no rise was asked for.</param>
public sealed record WaterReading(bool Ok, string? Reason, WorldPosition At, bool Wet, bool SurfaceFound, double Depth) : IKilnResult;

/// <summary>The server's water over a grid of points (<see cref="Queries.WaterArea"/>), row by row along X, then Z. Not
/// <see cref="Ok"/>: a point was refused (<see cref="Reason"/> as <see cref="WaterReading"/>'s); <see cref="Samples"/> holds the
/// points read before it.</summary>
/// <param name="Ok">True when every point was read.</param>
/// <param name="Reason">Why the rest is not known; null when <see cref="Ok"/>.</param>
/// <param name="Samples">The points read, each <see cref="WaterReading.Ok"/>.</param>
/// <param name="Points">How many points the grid has.</param>
public sealed record WaterAreaReading(bool Ok, string? Reason, IReadOnlyList<WaterReading> Samples, int Points) : IKilnResult;

public static unsafe partial class Queries
{
    /// <summary>The former water rise limit, no longer enforced.</summary>
    public const double MaxWaterRise = 16;
    /// <summary>The former water grid point limit, no longer enforced.</summary>
    public const int MaxWaterPoints = 1024;

    /// <summary>True when the water questions work here: kiln.queries has them and <c>queries.water</c> is on.</summary>
    [AnyThread]
    public static bool WaterAvailable => Capabilities.Is(QueriesCaps.Water) && QueriesNative.Watered != null;

    /// <summary>Whether <paramref name="at"/> is under the server's water (one in-water test).</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite or is out of the world's range.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.water</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap stage
    /// or a game system hook (the world is mid-step there).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.water")]
    public static WaterReading WaterAt(WorldPosition at) => Water(at, 0, "Queries.WaterAt");

    /// <summary>Whether <paramref name="at"/> is under the server's water and how far the water reaches above it, looked
    /// up to <paramref name="maxRise"/> metres (0.25 m steps, the last halved eight times: ~1 mm lower bound). Kiln counts no in-water
    /// tests against a step budget (since 0.2.0-dev.32.17).</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite or is out of range, or <paramref name="maxRise"/> is
    /// negative, non-finite or takes the search outside the game coordinate range.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.water</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap stage
    /// or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.water")]
    public static WaterReading WaterDepth(WorldPosition at, double maxRise = 4) => Water(at, maxRise, "Queries.WaterDepth");

    /// <summary>The server's water over the square of half side <paramref name="halfExtent"/> round
    /// <paramref name="center"/>, every <paramref name="spacing"/> metres along X and Z at the centre's height (each point as
    /// <see cref="WaterDepth"/> with <paramref name="maxRise"/>). The grid must fit one .NET array; it stops at
    /// the first refusal (such as the mod's strict frame-read budget: ask for the rest next step).</summary>
    /// <exception cref="ArgumentException">A number is not finite or out of range, <paramref name="spacing"/> is not above
    /// 0, or the grid cannot fit one .NET array.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.water</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap stage
    /// or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.water")]
    public static WaterAreaReading WaterArea(WorldPosition center, double halfExtent, double spacing, double maxRise = 0)
    {
        const string api = "Queries.WaterArea";
        Services.RequireTickThread(api);
        if (!double.IsFinite(halfExtent) || halfExtent < 0) throw new ArgumentException($"{api}: half extent {halfExtent} is not a finite number of 0 or more", nameof(halfExtent));
        if (!double.IsFinite(spacing) || !(spacing > 0)) throw new ArgumentException($"{api}: spacing {spacing} is not above 0", nameof(spacing));
        // counted in doubles first: a long side of 2^32 squares to 0, and a side past a long's range does not convert
        var sides = Math.Floor(2 * halfExtent / spacing) + 1;
        if (!(sides * sides <= Array.MaxLength)) throw new ArgumentException($"{api}: {sides} x {sides} points are more than one .NET array can hold", nameof(spacing));
        var side = (long)sides;
        var samples = new List<WaterReading>();
        for (var j = 0; j < side; j++)
            for (var i = 0; i < side; i++)
            {
                var at = new WorldPosition(center.X - halfExtent + i * spacing, center.Y, center.Z - halfExtent + j * spacing);
                var r = Water(at, maxRise, api);
                if (!r.Ok) return new WaterAreaReading(false, r.Reason, samples, (int)(side * side));
                samples.Add(r);
            }
        return new WaterAreaReading(true, null, samples, (int)(side * side));
    }

    private static WaterReading Water(WorldPosition at, double maxRise, string api)
    {
        Services.RequireTickThread(api);
        if (!WaterCoord(at.X) || !WaterCoord(at.Y) || !WaterCoord(at.Z)) throw new ArgumentException($"{api}: {at} is not finite or is out of the world's range", nameof(at));
        if (!double.IsFinite(maxRise) || maxRise < 0 || !WaterCoord(at.Y + maxRise))
            throw new ArgumentException($"{api}: maxRise {maxRise} is negative, non-finite or outside the game coordinate range", nameof(maxRise));
        QueriesCaps.Require(QueriesCaps.Water);
        var t = QueriesNative.Watered;
        if (t == null) throw QueriesCaps.Off(QueriesCaps.Water);
        var request = new QueriesNative.WaterRequest
        {
            Size = (uint)sizeof(QueriesNative.WaterRequest), At = new(at), MaxRise = maxRise,
        };
        var result = new QueriesNative.WaterResult { Size = (uint)sizeof(QueriesNative.WaterResult) };
        switch (t->Water(Services.CallerOwner, &request, &result))
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused {at} with a rise of {maxRise} m");
            case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.Water);
            case var rc: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (result.Ok == 0) return new WaterReading(false, Reason(result.Reason), at, false, false, 0);
        return new WaterReading(true, null, at, result.Wet != 0, result.Surface != 0, result.Depth);
    }

    private static bool WaterCoord(double v) => double.IsFinite(v) && Math.Abs(v) < 2147483647.0;
}

internal static unsafe partial class QueriesNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct WaterRequest  // 40 bytes
    {
        public uint Size, Reserved;
        public Vec3 At;
        public double MaxRise;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WaterResult  // 48 bytes
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Wet, Surface;
        public double Depth;
        public uint Probes, Reserved;
    }

    // since 0.2.0-dev.32.14: the water question, appended after entities_by; used only when the header covers it
    [StructLayout(LayoutKind.Sequential)]
    public struct TableWater
    {
        public TableTail Base;
        public delegate* unmanaged[Cdecl]<ulong, WaterRequest*, WaterResult*, int> Water;
    }

    /// <summary>The table with its water member when the service has it, else null.</summary>
    public static TableWater* Watered
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(TableWater) ? (TableWater*)t : null;
        }
    }
}

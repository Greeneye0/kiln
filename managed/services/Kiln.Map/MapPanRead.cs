// SPDX-License-Identifier: MIT
// Map.PanLimitOf (since 1.0; the contract's "every do gets a get"): the read-back of Map.LimitPan by the limit it answered.
// kiln.map ends a limit on its own (its owner's retirement, a world the player left for another), and the managed side
// does not hear of it, so the read asks kiln.map for that one handle every time: pan_limit_info, appended to KilnMapApi
// after pan_info (native/core/abi/services/kiln_map.h, KILN_MAP_V6_SIZE; native/core/src/services/ui_map_pan.cpp).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

public static partial class Map
{
    /// <summary>The bounds <paramref name="limit"/> keeps the world map in now: a <see cref="LimitPan"/> answer, as kiln.map
    /// holds it (the map keeps to the intersection of every mod's limits, <see cref="PanBounds"/>). Whoever holds the answer
    /// reads it: the mod that set it, or code it handed the limit to. Null once the limit ended (disposed, its mod unloaded,
    /// the player left the world it was set in for another), when it never took effect (where pan limits do not act:
    /// <see cref="PanLimitsAvailable"/>), when it is not a <see cref="LimitPan"/> answer, with a kiln-core older than 1.0,
    /// and for a late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
    /// unload), which reads null and never throws. A limit set with no world loaded reads its bounds already: it acts from
    /// the next world entered. Any thread. Since 1.0.</summary>
    /// <param name="limit">The limit <see cref="LimitPan"/> returned.</param>
    /// <exception cref="ArgumentNullException"><paramref name="limit"/> is null.</exception>
    /// <seealso cref="LimitPan"/>
    /// <seealso cref="PanBounds"/>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: a late call from the mod's own thread
    public static MapWorldBounds? PanLimitOf(IDisposable limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        return ModContext.TryReader("Map.PanLimitOf", Assembly.GetCallingAssembly(), out _) ? MapPanRead.BoundsOf(limit) : null;
    }
}

/// <summary>kiln.map's <c>pan_limit_info</c> row (since 1.0), appended after <c>pan_info</c>. A mirror of its own, so that
/// <see cref="MapNative.Table"/> stays the v5 table.</summary>
internal static unsafe class MapPanRead
{
    /// <summary>KILN_MAP_PAN_LIMIT_NEXT_WORLD.</summary>
    public const uint NextWorld = 1;

    /// <summary>KILN_MAP_V6_SIZE: the table with pan_limit_info.</summary>
    public static readonly int V6Size = sizeof(Table);

    /// <summary>KilnMapPanLimitInfo (48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public uint Size, Flags;
        public ulong Owner;
        public MapLayersNative.Bounds Bounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public MapNative.Table Base;  // 0..215: v5
        public delegate* unmanaged[Cdecl]<ulong, Info*, int> PanLimitInfo;  // 216
    }

    /// <summary>kiln.map's table with the row, or null: none, a server's, or one older than 1.0.</summary>
    public static Table* T
    {
        get
        {
            var t = (Table*)MapCanvasNative.T5;
            return t != null && t->Base.Header.Size >= (uint)sizeof(Table) && t->PanLimitInfo != null ? t : null;
        }
    }

    internal static MapWorldBounds? BoundsOf(IDisposable limit)
    {
        // The answer is the key: whoever holds it reads it (bounds only, no code; Map.PanBounds shows every limit's
        // intersection to anyone). Kiln registers none of its own: an unattributed call has no owner, and its answer is inert.
        if (limit is not MapPanLimit p || p.Mod is null || p.IsDisposed) return null;
        var handle = p.Handle;
        var t = T;
        if (handle == 0 || t == null) return null;
        var info = new Info { Size = (uint)sizeof(Info) };
        if (t->PanLimitInfo(handle, &info) != MapNative.Ok || info.Owner != MapCanvasNative.OwnerOf(p.Mod)) return null;
        var bounds = MapCanvasNative.BoundsOf(in info.Bounds);
        return MapCanvasNative.BoundsOk(bounds) ? bounds : null;
    }
}

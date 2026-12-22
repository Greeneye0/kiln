// SPDX-License-Identifier: MIT
// Pan limits (dev.33 lane atlas, Q7): the game's world map (the M map and the in-game menu's map tab) keeps what it shows
// inside the bounds the mods set, whatever moves it (a drag, the pad, the glide after a drag, a zoom about the cursor,
// Map.CenterOn); zoom is not limited. Several limits act together (their intersection). A limit lasts for the client
// world it was set in, and ends with its mod. Wraps kiln.map v5's pan_limit (native/core/abi/services/kiln_map.h;
// MapCanvasNative). The public contract is docs/kiln/services/map-views-and-pan.md.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Map
{
    /// <summary>Pan limits act on this client and game version (capability <c>map.pan_bounds</c>). False on a dedicated
    /// server, with a kiln-core without kiln.map v5, and where this game build's map is not measured.
    /// <see cref="PanLimitsUnavailableReason"/> says why. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static bool PanLimitsAvailable => MapPanRuntime.Available(out _, out _);

    /// <summary>Why <see cref="PanLimitsAvailable"/> is false, in plain words; "" when it is true. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static string PanLimitsUnavailableReason => MapPanRuntime.Available(out var why, out _) ? "" : why;

    /// <summary>The bounds the world map keeps to now: the intersection of every live limit (every mod's), or null with
    /// none (or where pan limits do not act). Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static MapWorldBounds? PanBounds => MapPanRuntime.Available(out _, out var b) ? b : null;

    /// <summary>Keeps the world map inside <paramref name="bounds"/>, owned by the calling mod: from the map's next frame
    /// on, whatever moves the map stops where it would show anything outside them (with other mods' limits: their
    /// intersection, <see cref="PanBounds"/>). Along an axis where the map shows more than the bounds (zoomed out), the
    /// bounds show centred. Zoom is not limited. The limit lasts for the client world it is set in (set with no world
    /// loaded: for the next world entered); it ends with <see cref="IDisposable.Dispose"/>, when its mod unloads, or when
    /// the player is in another world. Where pan limits do not act (a dedicated server, an older kiln-core, a game build
    /// that is not measured: <see cref="PanLimitsAvailable"/>) the limit is still returned and does nothing.
    /// Kiln logs the reason when the limit cannot take effect. Read it back with <see cref="PanLimitOf"/> (since 1.0).
    /// Since 0.2.0-dev.33.3.</summary>
    /// <param name="bounds">The world the map may show, metres (x east, z north; finite, with an area, no edge further
    /// than 10 000 km).</param>
    /// <returns>The limit: dispose it to let the map move freely again (calling Dispose again does nothing).</returns>
    /// <exception cref="ArgumentException"><paramref name="bounds"/> is empty, not finite or beyond 10 000 km.</exception>
    /// <exception cref="InvalidOperationException">The bounds do not overlap the limits already set (by this mod or
    /// another), or the service is available but could not register the limit. Nothing changes.</exception>
    /// <seealso cref="PanLimitOf"/>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable LimitPan(MapWorldBounds bounds)
    {
        // a late call's limit is gone already, as a retired mod's; a live mod's own thread is that mod's
        var late = !ModContext.TryCallerOrRetired("Map.LimitPan", Assembly.GetCallingAssembly(), out var mod);
        return MapPanRuntime.Limit(bounds, mod, late);
    }
}

/// <summary>One pan limit (Map.LimitPan's answer).</summary>
internal sealed class MapPanLimit : IDisposable
{
    internal readonly object Gate = new();
    private volatile bool _disposed;

    internal MapPanLimit(ModContext? mod, MapWorldBounds bounds)
    {
        Mod = mod;
        Bounds = bounds;
    }

    internal ModContext? Mod { get; }
    internal MapWorldBounds Bounds { get; }
    internal ulong Handle { get; set; }  // kiln.map's handle, 0 when there is none (a limit that does nothing)
    internal bool IsDisposed => _disposed;
    internal uint RegisteredBySession { get; set; }

    public void Dispose() => MapPanRuntime.Remove(this);

    public override string ToString() => $"pan limit {Bounds.MinX:0.#}..{Bounds.MaxX:0.#} x {Bounds.MinZ:0.#}..{Bounds.MaxZ:0.#}";

    internal bool MarkGone()
    {
        lock (Gate)
        {
            if (_disposed) return false;
            _disposed = true;
            return true;
        }
    }
}

internal static unsafe class MapPanRuntime
{
    private static readonly MapModItems<MapPanLimit> Mine = new(Remove, "map pan limit", "Map.LimitPan");
    private static readonly object Registrations = new();
    internal static Func<uint>? SessionOverride;
    private static uint _lastSession;

    internal static bool Available(out string why, out MapWorldBounds? bounds)
    {
        bounds = null;
        why = MapCanvasNative.Missing("pan limits");
        if (why.Length > 0) return false;
        MapCanvasNative.PanInfo i = default;
        i.Size = (uint)sizeof(MapCanvasNative.PanInfo);
        var rc = MapCanvasNative.T5->PanInfo(&i);
        if (rc != MapNative.Ok)
        {
            why = $"kiln.map's pan limits answered {rc}";
            return false;
        }
        if (i.Size < sizeof(MapCanvasNative.PanInfo))
        {
            why = "kiln.map returned incomplete pan limit information";
            return false;
        }
        var reason = MapNative.TextOf(i.Reason, MapNative.ReasonBytes);
        if (i.State == MapCanvasNative.PanOff)
        {
            why = reason.Length > 0 ? reason : "pan limits are off";
            return false;
        }
        // kiln_map.h: the reason is "" unless the state is OFF
        if (reason.Length > 0)
        {
            why = $"kiln.map returned an inconsistent pan limit state ({i.State}: \"{reason}\")";
            return false;
        }
        if (i.State == MapCanvasNative.PanIdle && i.Limits == 0) return true;
        var active = MapCanvasNative.BoundsOf(in i.Bounds);
        if (i.State != MapCanvasNative.PanActive || i.Limits == 0 || !MapCanvasNative.BoundsOk(active))
        {
            why = "kiln.map returned an inconsistent pan limit state";
            return false;
        }
        bounds = active;
        return true;
    }

    internal static MapPanLimit Limit(MapWorldBounds bounds, ModContext? mod, bool late)
    {
        if (!MapCanvasNative.BoundsOk(bounds))
            throw new ArgumentException("the pan bounds are empty, not finite or beyond 10 000 km", nameof(bounds));
        // No other registration may become live between observing IDLE and dropping stale wrappers.
        lock (Registrations) return Register(bounds, mod, late);
    }

    private static MapPanLimit Register(MapWorldBounds bounds, ModContext? mod, bool late)
    {
        var limit = new MapPanLimit(mod, bounds);
        MapPanLimit Inactive(string reason)
        {
            limit.MarkGone();
            MapCalls.Log(LogLevel.Warn, $"could not set {limit} because {reason}");
            return limit;
        }

        if (late)  // logged already
        {
            limit.MarkGone();
            return limit;
        }
        if (mod is { Alive: false }) return Inactive("the mod unloaded");
        var t = MapCanvasNative.T5;
        if (!Available(out var why, out var active) || t == null) return Inactive(why);
        if (active == null) Mine.DropExpired(static _ => true);
        var owner = MapCanvasNative.OwnerOf(mod);
        if (owner == 0) throw new InvalidOperationException("the pan limit has no native owner");
        int rc;
        lock (limit.Gate)
        {
            var b = MapCanvasNative.BoundsOf(bounds);
            ulong handle = 0;
            rc = t->PanLimit(owner, &b, &handle);
            if (rc == MapNative.Ok) limit.Handle = handle;
        }
        switch (rc)
        {
            case MapNative.Ok when limit.Handle != 0:
                // A native mod may register first in every world, so we may never see IDLE.
                // Read after registration to give the handle a conservative upper bound.
                // A menu registration can still apply in the next client session.
                uint session = SessionOverride?.Invoke() ?? ClientEvents.Session;
                if (session > _lastSession && session > 1)
                    Mine.DropExpired(x => x.RegisteredBySession < session - 1);
                _lastSession = limit.RegisteredBySession = session;
                Mine.Watch(mod, limit);
                return limit;
            case MapNative.BufferTooSmall:
                limit.MarkGone();
                throw new InvalidOperationException(
                    "these pan bounds do not overlap the pan limits already set (Map.PanBounds): with them the map could show nothing");
            case MapNative.InvalidArgument:
                limit.MarkGone();
                throw new ArgumentException("kiln.map refused the pan bounds", nameof(bounds));
            case MapNative.Revoked when mod is { Alive: false }:
                return Inactive("the mod unloaded");
            case MapNative.Unavailable when !Available(out why, out _):
                return Inactive(why);
            default:
                throw new InvalidOperationException($"{limit} could not be set (kiln.map answered {rc} without a usable handle)");
        }
    }

    internal static void Remove(MapPanLimit limit)
    {
        int rc = MapNative.Ok;
        lock (limit.Gate)
        {
            if (!limit.MarkGone()) return;
            var h = limit.Handle;
            limit.Handle = 0;
            var t = MapCanvasNative.T5;
            if (h != 0 && t != null) rc = t->PanLimitRemove(h);
            Mine.Forget(limit.Mod, limit);
        }
        if (rc != MapNative.Ok && rc != MapNative.NotFound) MapCalls.Log(LogLevel.Warn, $"ending {limit} answered {rc}");
    }

    internal static void ResetForTests()
    {
        SessionOverride = null;
        _lastSession = 0;
        Mine.Clear();
    }
}

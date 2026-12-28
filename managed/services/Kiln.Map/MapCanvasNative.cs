// SPDX-License-Identifier: MIT
// Map canvases and pan limits' interop (dev.33 lane atlas, Q6 and Q7): the mirrors of kiln.map v5's structs
// (native/core/abi/services/kiln_map.h "v5"; the slots are MapNative.Table's tail, offsets 160..208) and the runtime
// behind Map.DrawCanvas / MapCanvas. kiln.map draws the canvases itself in the game's UI frame,
// so this side only copies the view in (create, update), ends it (destroy: never blocks) and reads its state (info). A
// mod's unload disposes its canvases (kiln.map also drops them with the mod's native owner). Testable:
// MapCanvasNative.TableOverride (a fake kiln.map v5), MapRuntime.IsClientOverride.
using System.Numerics;
using System.Runtime.InteropServices;

#pragma warning disable KILNX002  // MapCanvasShape, MapCanvasView.Shape (0.2.0-dev.33.17): Kiln's own use

namespace Kiln;

internal static unsafe class MapCanvasNative
{
    public const uint Hidden = 1, AllScreens = 2, Round = 4;  // Round: since 0.2.0-dev.33.17 (kiln#329)
    // kiln-game-value: not a game value: kiln.map v5's own state codes (KILN_MAP_CANVAS_OFF/WAITING/DRAWN/SKIPPED in kiln_map.h), never the game's
    public const uint StateOff = 0, StateWaiting = 1, StateDrawn = 2, StateSkipped = 3;
    // kiln-game-value: not a game value: kiln.map v5's own canvas reason codes (KILN_MAP_CANVAS_WHY_* in kiln_map.h). This is
    // the last one this side knows; MapCanvasStatus has the same numbers for them (its own values start at 64, which kiln.map's
    // stay below).
    public const uint WhyDrawLimit = 10;
    public const uint WhyNoRotation = 11;  // since 1.0: the last one (KILN_MAP_CANVAS_WHY_NO_ROTATION)
    // kiln-game-value: not a game value: kiln.map v5's own canvas-info flag (KILN_MAP_CANVAS_CAN_ROTATE in kiln_map.h), never the game's
    public const uint CanRotate = 0x100;   // since 1.0: canvas_info(0).flags
    // kiln-game-value: not a game value: kiln.map v5's own pan-limit state codes (KILN_MAP_PAN_* in kiln_map.h), never the game's
    public const uint PanOff = 0, PanIdle = 1, PanActive = 2;

    /// <summary>The largest edge kiln.map takes, metres (mapcanvas::bounds_ok).</summary>
    public const double EdgeMax = 1e7;

    /// <summary>KILN_MAP_V5_SIZE: the table with the canvas and pan slots.</summary>
    public static readonly int V5Size = sizeof(ServiceHeader) + 26 * sizeof(nint);

    [StructLayout(LayoutKind.Sequential)]
    public struct Desc
    {
        public uint Size, Flags;
        public NativeStr DisplayName;
        public MapLayersNative.Bounds World;
        public float ClipX, ClipY, ClipWidth, ClipHeight;
        public float Rotation;   // since 1.0: the bearing at the top, degrees; 0 north up
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public uint Size, State, Why, Flags;
        public ulong Frame, Session, Draws;
        public MapLayersNative.Bounds Visible;
        public float ClipX, ClipY, ClipWidth, ClipHeight;
        public float UnitsPerMetre, WorldWidth, WorldDepth, CanvasWidth, CanvasHeight;
        public uint Canvases;
        public fixed byte DisplayName[MapLayersNative.NameBytes];
        public fixed byte Reason[MapNative.ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PanInfo
    {
        public uint Size, State, Limits, Reserved;
        public MapLayersNative.Bounds Bounds;
        public ulong Frames, Moves;
        public fixed byte Reason[MapNative.ReasonBytes];
    }

    /// <summary>Tests: a fake kiln.map v5 table instead of the core's.</summary>
    internal static MapNative.Table* TableOverride;

    /// <summary>kiln.map's table when it has v5 (the canvas and pan slots), else null.</summary>
    public static MapNative.Table* T5
    {
        get
        {
            var t = TableOverride != null ? TableOverride : MapNative.T;
            return t != null && t->Header.Version >= 4 && t->Header.Size >= V5Size && t->CanvasCreate != null &&
                   t->CanvasUpdate != null && t->CanvasDestroy != null && t->CanvasInfo != null && t->PanLimit != null &&
                   t->PanLimitRemove != null && t->PanInfo != null
                ? t : null;
        }
    }

    /// <summary>The world bounds kiln.map takes: finite, with an area, no edge further than 10 000 km.</summary>
    public static bool BoundsOk(MapWorldBounds b) =>
        b.IsValid && Math.Abs(b.MinX) <= EdgeMax && Math.Abs(b.MinZ) <= EdgeMax && Math.Abs(b.MaxX) <= EdgeMax &&
        Math.Abs(b.MaxZ) <= EdgeMax;

    public static MapLayersNative.Bounds BoundsOf(MapWorldBounds b) => new() { MinX = b.MinX, MinZ = b.MinZ, MaxX = b.MaxX, MaxZ = b.MaxZ };

    public static MapWorldBounds BoundsOf(in MapLayersNative.Bounds b) => new(b.MinX, b.MinZ, b.MaxX, b.MaxZ);

    // A mod without its own native owner can still be watched for retirement. An unattributed
    // call has no such lifetime, so it must never register a process-long canvas or limit.
    private static readonly object OwnerGate = new();
    private static ulong _own;

    internal static ulong OwnerOf(ModContext? mod)
    {
        if (mod == null) return 0;
        if (mod.Owner != 0) return mod.Owner;
        lock (OwnerGate)
        {
            if (_own == 0) _own = Backend.Current.OwnerCreate("kiln.map.canvases");
            return _own;
        }
    }

    /// <summary>Why kiln.map v5 is not usable here; "" when it is (a client with the table).</summary>
    public static string Missing(string what)
    {
        if (MapRuntime.IsClientOverride == null && !Client.Available)
            return "the client service is unavailable (offline or no kiln-core)";
        if (!IsClient()) return $"{what} are a game client's (this is a dedicated server)";
        if (T5 != null) return "";
        return MapNative.T == null && TableOverride == null
            ? "kiln.map is not here (no kiln-core)"
            : $"this kiln-core's kiln.map has no {what} (they need Kiln 0.2.0-dev.33.3 or later)";
    }

    public static bool IsClient() => MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient);
}

/// <summary>The mods' canvases and limits, so a mod's unload ends what it made (kiln.map also drops them with the
/// mod's native owner, but a mod without one shares Kiln.Map's, which never retires).</summary>
internal sealed class MapModItems<T> where T : class
{
    private readonly Dictionary<ModContext, List<T>> _byMod = new();
    private readonly object _lock = new();
    private readonly Action<T> _end;
    private readonly string _what, _api;

    public MapModItems(Action<T> end, string what, string api)
    {
        _end = end;
        _what = what;
        _api = api;
    }

    public void Watch(ModContext? mod, T item)
    {
        if (mod is null) return;
        var gone = false;
        lock (_lock)
        {
            if (!_byMod.TryGetValue(mod, out var list))
            {
                // TryOnRetiring refuses a mod that went since the caller check: its cleanup would never run
                if (mod.TryOnRetiring(() => Retire(mod))) _byMod[mod] = list = new List<T>();
                else gone = true;
            }
            list?.Add(item);
        }
        if (gone)
        {
            ModContext.LateCall(_api, mod);
            End(item);
        }
        else if (!mod.Alive) Retire(mod);
    }

    public void Forget(ModContext? mod, T item)
    {
        if (mod is null) return;
        lock (_lock)
            if (_byMod.TryGetValue(mod, out var list))
                list.Remove(item);
    }

    // Keep the retirement subscriptions. Native expiry can leave every mod's list stale.
    public void DropExpired(Predicate<T> expired)
    {
        lock (_lock)
            foreach (var list in _byMod.Values) list.RemoveAll(expired);
    }

    public void Clear()
    {
        lock (_lock) _byMod.Clear();
    }

    private void Retire(ModContext mod)
    {
        T[] gone;
        lock (_lock)
        {
            if (!_byMod.Remove(mod, out var list)) return;
            gone = list.ToArray();
        }
        foreach (var x in gone) End(x);
    }

    private void End(T item)
    {
        try { _end(item); }
        catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"ending {_what} '{item}' at its mod's unload failed: {e.Message}"); }
    }
}

internal static unsafe class MapCanvasRuntime
{
    private static readonly MapModItems<MapCanvas> Mine = new(Dispose, "map canvas", "Map.DrawCanvas");

    // ---- availability ----

    internal static bool Available(out string why)
    {
        why = MapCanvasNative.Missing("map canvases");
        if (why.Length > 0) return false;
        var i = InfoOf(MapCanvasNative.T5, 0, out var rc);
        if (rc != MapNative.Ok)
        {
            why = $"kiln.map's map canvases answered {rc}";
            return false;
        }
        var reason = MapNative.TextOf(i.Reason, MapNative.ReasonBytes);
        if (!ValidInfo(in i, reason, out why)) return false;
        if (i.State is MapCanvasNative.StateWaiting or MapCanvasNative.StateDrawn) return true;
        if (i.State != MapCanvasNative.StateOff)
        {
            why = $"kiln.map returned an unknown canvas service state ({i.State})";
            return false;
        }
        why = reason.Length > 0 ? reason : "map canvases are off";
        return false;
    }

    // Turning is a second answer of the service (canvas 0's flags): a kiln-core without it leaves the bit clear.
    internal static bool RotationAvailable(out string why)
    {
        if (!Available(out why)) return false;
        var i = InfoOf(MapCanvasNative.T5, 0, out var rc);
        if (rc == MapNative.Ok && (i.Flags & MapCanvasNative.CanRotate) != 0) return true;
        why = "turning a map canvas is not measured on this game build";
        return false;
    }

    // ---- checks ----

    internal static MapCanvasView Check(MapCanvasView? view, string param)
    {
        ArgumentNullException.ThrowIfNull(view, param);
        if (!view.HasDisplayName)
            throw new ArgumentException("a map canvas needs a display name (not empty)", param);
        if (view.DisplayName.Contains('\0')) throw new ArgumentException("a map canvas's display name has a NUL character", param);
        if (!MapCanvasNative.BoundsOk(view.World))
            throw new ArgumentException("the canvas's world bounds are empty, not finite or beyond 10 000 km", param);
        if (view.UnitsPerMetre == 0)
            throw new ArgumentException("the canvas needs a positive finite scale and size, with rectangle components within ±1,000,000", param);
        if (!double.IsFinite(view.Rotation))
            throw new ArgumentException("the canvas's rotation must be a finite number of degrees", param);
        return view;
    }

    // ---- making and ending ----

    internal static MapCanvas Draw(MapCanvasView view, ModContext? mod, bool late)
    {
        Check(view, nameof(view));
        var canvas = new MapCanvas(mod, view);
        if (late || (mod is { Alive: false } && ModContext.LateCall("Map.DrawCanvas", mod)))
        {
            canvas.Unloaded = true;
            canvas.MarkGone();
            return canvas;
        }
        var t = MapCanvasNative.T5;
        if (!Available(out var why) || t == null)
        {
            canvas.Dormant = why;
            return canvas;
        }
        var owner = MapCanvasNative.OwnerOf(mod);
        if (owner == 0)
        {
            canvas.Dormant = "the canvas has no native owner (the host made none)";
            MapCalls.Log(LogLevel.Warn, $"map canvas '{view.DisplayName}': {canvas.Dormant}; it never draws");
            return canvas;
        }
        int rc;
        lock (canvas.Gate)
        {
            ulong handle = 0;
            var d = DescOf(view, out var name);
            fixed (byte* p = name)
            {
                d.DisplayName = new NativeStr { Ptr = p, Len = (nuint)name.Length };
                rc = t->CanvasCreate(owner, &d, &handle);
            }
            if (rc == MapNative.Ok) canvas.Handle = handle;
        }
        switch (rc)
        {
            case MapNative.Ok:
                if (canvas.Handle == 0) canvas.Dormant = "kiln.map returned no canvas handle";
                else Mine.Watch(mod, canvas);
                return canvas;
            case MapNative.Revoked:
                canvas.Unloaded = true;
                canvas.MarkGone();
                return canvas;
            case MapNative.InvalidArgument:
                throw new ArgumentException(Refused(view), nameof(view));
            case MapNative.Unavailable:
                canvas.Dormant = Available(out var off) ? "kiln.map refused to create this canvas" : off;
                return canvas;
            default:
                canvas.Dormant = $"the canvas could not be made (kiln.map answered {rc})";
                MapCalls.Log(LogLevel.Warn, $"map canvas '{view.DisplayName}': {canvas.Dormant}; it never draws");
                return canvas;
        }
    }

    // Under canvas.Gate. The caller publishes the new view only after this succeeds.
    internal static void Update(MapCanvas canvas, MapCanvasView view)
    {
        if (canvas.Handle == 0) return;  // a dormant canvas has only a managed view
        var t = MapCanvasNative.T5;
        if (t == null) throw new InvalidOperationException("kiln.map no longer provides map canvases");
        var d = DescOf(view, out var name);
        int rc;
        fixed (byte* p = name)
        {
            d.DisplayName = new NativeStr { Ptr = p, Len = (nuint)name.Length };
            rc = t->CanvasUpdate(canvas.Handle, &d);
        }
        if (rc == MapNative.InvalidArgument) throw new ArgumentException(Refused(view), nameof(view));
        if (rc != MapNative.Ok)
            throw new InvalidOperationException($"map canvas '{view.DisplayName}': update answered {rc}");
    }

    internal static void Dispose(MapCanvas canvas)
    {
        int rc = MapNative.Ok;
        lock (canvas.Gate)
        {
            if (!canvas.MarkGone()) return;
            var h = canvas.Handle;
            canvas.Handle = 0;
            var t = MapCanvasNative.T5;
            if (h != 0 && t != null) rc = t->CanvasDestroy(h);
            Mine.Forget(canvas.Mod, canvas);
        }
        if (rc != MapNative.Ok && rc != MapNative.NotFound)
            MapCalls.Log(LogLevel.Warn, $"ending map canvas '{canvas.DisplayName}' answered {rc}");
    }

    // A native refusal of a view the checks here passed: a round canvas on a core older than 0.2.0-dev.33.17 (it does not
    // know KILN_MAP_CANVAS_ROUND), else the native checks.
    private static string Refused(MapCanvasView view) => view.Shape == MapCanvasShape.Round
        ? "kiln.map refused the canvas's view: a round canvas needs Kiln 0.2.0-dev.33.17 or later"
        : view.Rotation != 0 ? "kiln.map refused the canvas's view: a turned canvas needs Kiln 1.0 or later"
        : "kiln.map refused the canvas's view";

    // the desc without its name (the caller pins `name` and points DisplayName at it)
    private static MapCanvasNative.Desc DescOf(MapCanvasView view, out byte[] name)
    {
        name = System.Text.Encoding.UTF8.GetBytes(view.DisplayName);
        return new MapCanvasNative.Desc
        {
            Size = (uint)sizeof(MapCanvasNative.Desc),
            Flags = (view.Visible ? 0u : MapCanvasNative.Hidden) | (view.AllScreens ? MapCanvasNative.AllScreens : 0u) |
                    (view.Shape == MapCanvasShape.Round ? MapCanvasNative.Round : 0u),
            World = MapCanvasNative.BoundsOf(view.World),
            ClipX = view.Clip.X, ClipY = view.Clip.Y, ClipWidth = view.Clip.Width, ClipHeight = view.Clip.Height,
            Rotation = (float)view.Bearing,
        };
    }

    // ---- state ----

    internal static MapCanvasNative.Info InfoOf(MapNative.Table* t, ulong handle, out int rc)
    {
        MapCanvasNative.Info i = default;
        i.Size = (uint)sizeof(MapCanvasNative.Info);
        rc = t == null ? MapNative.Unavailable : t->CanvasInfo(handle, &i);
        return i;
    }

    // kiln_map.h: DRAWN has why 0 and an empty reason. Other states may carry their diagnostic.
    private static bool ValidInfo(in MapCanvasNative.Info i, string reason, out string why)
    {
        why = "";
        if (i.Size < sizeof(MapCanvasNative.Info)) why = "kiln.map returned incomplete canvas information";
        else if (i.State > MapCanvasNative.StateSkipped ||
                 (i.State == MapCanvasNative.StateDrawn && (i.Why != 0 || reason.Length > 0)))
            why = $"kiln.map returned an inconsistent canvas state ({i.State}, reason {i.Why}: \"{reason}\")";
        return why.Length == 0;
    }

    // kiln_map.h's answer for a canvas as the public value; MapCanvasStatus has the numbers of KILN_MAP_CANVAS_WHY_*.
    private static MapCanvasStatus StatusOf(in MapCanvasNative.Info i) =>
        i.State == MapCanvasNative.StateDrawn ? MapCanvasStatus.Drawn
        : i.Why is > 0 and <= MapCanvasNative.WhyNoRotation ? (MapCanvasStatus)i.Why
        : MapCanvasStatus.Unknown;

    /// <summary>The canvas's native state now, or null with why there is none. <paramref name="status"/> and
    /// <paramref name="why"/> are of the same read.</summary>
    internal static MapCanvasNative.Info? StateOf(MapCanvas canvas, out MapCanvasStatus status, out string why)
    {
        ulong h;
        lock (canvas.Gate)
        {
            if (canvas.IsDisposed)
            {
                status = canvas.Unloaded || canvas.Mod is { Alive: false } ? MapCanvasStatus.ModUnloaded : MapCanvasStatus.Disposed;
                why = "the canvas was disposed (or its mod unloaded)";
                return null;
            }
            h = canvas.Handle;
        }
        if (h == 0)
        {
            status = MapCanvasStatus.NotMade;
            why = canvas.Dormant is { Length: > 0 } d ? d
                : Available(out var off) ? "the canvas was made before map canvases could draw here; make it again"
                : off;
            return null;
        }
        var i = InfoOf(MapCanvasNative.T5, h, out var rc);
        if (rc != MapNative.Ok)
        {
            // kiln.map ends a canvas by itself only when the mod's owner retires
            status = rc == MapNative.NotFound ? MapCanvasStatus.ModUnloaded : MapCanvasStatus.Unavailable;
            why = rc == MapNative.NotFound ? "kiln.map no longer has the canvas (its owner retired)" : $"kiln.map's canvas_info answered {rc}";
            return null;
        }
        var reason = MapNative.TextOf(i.Reason, MapNative.ReasonBytes);
        if (!ValidInfo(in i, reason, out why))
        {
            status = MapCanvasStatus.Unknown;
            return null;
        }
        status = StatusOf(in i);
        why = i.State == MapCanvasNative.StateDrawn ? ""
            : reason is { Length: > 0 } r ? r
            : i.State == MapCanvasNative.StateSkipped ? "the canvas is hidden or outside the screen"
            : i.State == MapCanvasNative.StateOff ? "map canvases are off"
            : "the canvas waits for the in-game HUD";
        return i;
    }

    // Finite and positive on both axes (kiln.map reports 0 for an unknown canvas).
    internal static Vector2? UiCanvasSizeOf(MapCanvas canvas) =>
        StateOf(canvas, out _, out _) is { } i && float.IsFinite(i.CanvasWidth) && float.IsFinite(i.CanvasHeight) &&
        i.CanvasWidth > 0 && i.CanvasHeight > 0
            ? new Vector2(i.CanvasWidth, i.CanvasHeight)
            : null;

    internal static void ResetForTests()
    {
        Mine.Clear();
        MapCanvasNative.TableOverride = null;
    }
}

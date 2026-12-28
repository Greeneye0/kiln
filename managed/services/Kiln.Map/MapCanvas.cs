// SPDX-License-Identifier: MIT
// Map canvases (dev.33 lane atlas, Q6): the game's own world map, drawn by the game's own map renderer into a rectangle
// of the in-game HUD a mod names (a minimap, say), north up or turned to a bearing. The producer needs no mod draw callback.
// Wraps kiln.map v5 (native/core/abi/services/kiln_map.h; MapCanvasNative). The public contract
// is docs/kiln/services/map-views-and-pan.md.
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Map
{
    /// <summary>Map canvases draw on this client and game version (capability <c>map.canvas</c>). False on a dedicated
    /// server, with a kiln-core without kiln.map v5, and where this game build's HUD and map are not measured.
    /// <see cref="CanvasesUnavailableReason"/> says why. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static bool CanvasesAvailable => MapCanvasRuntime.Available(out _);

    /// <summary>Why <see cref="CanvasesAvailable"/> is false, in plain words; "" when it is true. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static string CanvasesUnavailableReason => MapCanvasRuntime.Available(out var why) ? "" : why;

    /// <summary>A map canvas can be turned (<see cref="MapCanvasView.Rotation"/>) on this client and game version
    /// (capability <c>map.canvas_rotation</c>). False where canvases do not draw at all, with an older kiln-core and on a
    /// game version where the turn is not measured: there a canvas with a rotation is not drawn
    /// (<see cref="MapCanvasStatus.RotationUnavailable"/>). <see cref="CanvasRotationUnavailableReason"/> says why not. Since
    /// 1.0.</summary>
    [AnyThread]
    public static bool CanvasRotationAvailable => MapCanvasRuntime.RotationAvailable(out _);

    /// <summary>Why <see cref="CanvasRotationAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string CanvasRotationUnavailableReason => MapCanvasRuntime.RotationAvailable(out var why) ? "" : why;

    /// <summary>Shows a part of the game's world map in a rectangle of the HUD, owned by the calling mod: from the next UI
    /// frame of the in-game HUD on, the game's map renderer draws <see cref="MapCanvasView.World"/> into
    /// <see cref="MapCanvasView.Clip"/> (terrain and the explored-map fog as the game's map shows them; not its marker
    /// icons, the player's arrow or map layers: draw your own on top, <see cref="MapCanvasView.ToUi(double, double)"/>). The canvas
    /// exists while no world is loaded and while a game screen covers the HUD; it draws again on its own. Where canvases
    /// can never draw here (a dedicated server, an older kiln-core, a game build that is not measured) it is still made and
    /// never draws (<see cref="MapCanvas.Reason"/>). Removed when the mod unloads or with
    /// <see cref="MapCanvas.Dispose"/>. Since 0.2.0-dev.33.3.</summary>
    /// <param name="view">The world to show, the rectangle and the canvas's name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="view"/> is null.</exception>
    /// <exception cref="ArgumentException">An empty display name (or one with a NUL character), world bounds that are empty,
    /// not finite or beyond 10 000 km, or an invalid rectangle or scale.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapCanvas DrawCanvas(MapCanvasView view)
    {
        // a late call's canvas is gone already, as a retired mod's; a live mod's own thread is that mod's
        var late = !ModContext.TryCallerOrRetired("Map.DrawCanvas", Assembly.GetCallingAssembly(), out var mod);
        return MapCanvasRuntime.Draw(view, mod, late);
    }
}

/// <summary>The outline a map canvas cuts the map to (<see cref="MapCanvasView.Shape"/>). Since 0.2.0-dev.33.17: checked against the game's UI code in Kiln's tests, and in a player's game on
/// 0.2.0-dev.33.26.</summary>
public enum MapCanvasShape
{
    /// <summary>The whole <see cref="MapCanvasView.Clip"/> rectangle.</summary>
    Rectangle = 0,
    /// <summary>The circle inscribed in <see cref="MapCanvasView.Clip"/> (an ellipse when the rectangle is not square), for
    /// a round minimap. The game's UI cuts rectangles only, so the map is drawn once per piece of a stepped outline: up to
    /// <see cref="MapCanvas.RoundPieces"/> pieces, each a full map draw cut to its piece (more drawing work than a
    /// rectangle). The steps are at most 4 UI units deep on a canvas up to about 160 units across and about 1/40 of the
    /// width on a larger one (6 units on a 250-unit minimap); the outline stays within half a step of the true circle,
    /// so a frame ring that wide over the edge hides them. Draw your own frame and markers on top, as for a
    /// rectangle.</summary>
    Round = 1,
}

/// <summary>What a map canvas shows and where (<see cref="Map.DrawCanvas"/>, <see cref="MapCanvas.Update"/>). The world
/// is drawn whole and centred at one scale, north up unless <see cref="Rotation"/> turns it: the rectangle's shorter side (for the world's shape) fits it, the
/// other side shows more world. Since 0.2.0-dev.33.3.</summary>
/// <param name="World">The world to show, metres (x east, z north; finite, with an area).</param>
/// <param name="Clip">Where on the HUD: top-left corner and size in the game's UI units (the space the game lays its HUD
/// out in: 1920 x 1080 on a 16:9 window, wider or taller on other shapes, <see cref="MapCanvas.UiCanvasSize"/>). Finite,
/// wider and higher than 0, with each component within ±1,000,000. The map is cut at its edges.</param>
/// <param name="DisplayName">The canvas's name for players and logs, e.g. "Minimap". Never null or empty.</param>
public sealed record MapCanvasView(MapWorldBounds World, UiRect Clip, string DisplayName)
{
    private readonly string? _displayName = DisplayName;
    internal bool HasDisplayName => !string.IsNullOrWhiteSpace(_displayName);

    /// <summary>The name for players and logs. An unnamed view displays as "Map canvas" until given a name.</summary>
    public string DisplayName
    {
        get => string.IsNullOrWhiteSpace(_displayName) ? "Map canvas" : _displayName;
        init => _displayName = value;
    }

    /// <summary>Drawn (the default) or kept but not drawn.</summary>
    public bool Visible { get; init; } = true;

    /// <summary>Also drawn while a game screen is open over the HUD (inventory, map, menus). Off by default: the canvas
    /// shows on the plain in-game HUD only. Hidden HUD and full-screen paths always suppress it.</summary>
    public bool AllScreens { get; init; }

    /// <summary>The outline the map is cut to: <see cref="MapCanvasShape.Rectangle"/> (the default) or
    /// <see cref="MapCanvasShape.Round"/>, the circle inscribed in <see cref="Clip"/> (an ellipse when it is not square).
    /// The centre, scale, <see cref="VisibleWorld"/> and <see cref="ToUi(double, double)"/> are the same for both. Since
    /// 0.2.0-dev.33.17 (kiln#329).</summary>
    public MapCanvasShape Shape { get; init; }

    /// <summary>The compass bearing at the top of the canvas, in degrees clockwise from north: 0 (the default) is north up,
    /// 90 puts east at the top. Set it to the player's facing for a minimap that turns with them. The map turns about the
    /// centre of <see cref="Clip"/>; the rectangle, the scale and the centre of <see cref="World"/> stay, and
    /// <see cref="ToUi(double, double)"/> and <see cref="VisibleWorld"/> follow. Text and icons you draw stay upright. Any
    /// finite value (450 is 90). The art the game paints past the map's edges is not drawn on a turned canvas. Where
    /// <see cref="Map.CanvasRotationAvailable"/> is false a turned canvas is not drawn. Turning adds no draws: the game turns
    /// the same map pieces as it builds them. Since 1.0.</summary>
    public double Rotation { get; init; }

    // Rotation in [0, 360).
    internal double Bearing => double.IsFinite(Rotation) ? (Rotation % 360 + 360) % 360 : 0;

    /// <summary>UI units per world metre the canvas draws at: the smaller of the rectangle's width over the world's width
    /// and its height over the world's depth (0 for a view that is not valid).</summary>
    public double UnitsPerMetre
    {
        get
        {
            if (!MapCanvasNative.BoundsOk(World) || !(Math.Abs(Clip.X) <= 1e6f && Math.Abs(Clip.Y) <= 1e6f &&
                Clip.Width is > 0 and <= 1e6f && Clip.Height is > 0 and <= 1e6f)) return 0;
            var scale = Math.Min(Clip.Width / World.Width, Clip.Height / World.Depth);
            return (float)scale > 0 && float.IsFinite((float)scale) ? scale : 0;
        }
    }

    /// <summary>The world the rectangle shows: <see cref="World"/>, widened about its centre on the axis where the
    /// rectangle is the longer one for it. With a <see cref="Rotation"/> it is the upright box that holds everything the
    /// turned rectangle shows (so it holds a little more than shows).</summary>
    public MapWorldBounds VisibleWorld
    {
        get
        {
            var s = UnitsPerMetre;
            if (!(s > 0)) return World;
            double cx = (World.MinX + World.MaxX) / 2, cz = (World.MinZ + World.MaxZ) / 2;
            double hx = Clip.Width / s / 2, hz = Clip.Height / s / 2;
            if (Bearing != 0)
            {
                var a = Bearing * Math.PI / 180;
                double c = Math.Abs(Math.Cos(a)), n = Math.Abs(Math.Sin(a));
                (hx, hz) = (c * hx + n * hz, n * hx + c * hz);
            }
            return new MapWorldBounds(cx - hx, cz - hz, cx + hx, cz + hz);
        }
    }

    /// <summary>Where the world point (<paramref name="x"/>, <paramref name="z"/>) shows on the HUD, in UI units (north
    /// up: a larger z is higher, a smaller y). Points outside <see cref="VisibleWorld"/> land outside
    /// <see cref="Clip"/>.</summary>
    /// <param name="x">Metres east.</param>
    /// <param name="z">Metres north.</param>
    public Vector2 ToUi(double x, double z)
    {
        var s = UnitsPerMetre;
        double cx = (World.MinX + World.MaxX) / 2, cz = (World.MinZ + World.MaxZ) / 2;
        double dx = (x - cx) * s, dy = (cz - z) * s;
        if (Bearing != 0)
        {
            var a = -Bearing * Math.PI / 180;
            (dx, dy) = (dx * Math.Cos(a) - dy * Math.Sin(a), dx * Math.Sin(a) + dy * Math.Cos(a));
        }
        return new Vector2((float)(Clip.X + Clip.Width / 2 + dx), (float)(Clip.Y + Clip.Height / 2 + dy));
    }

    /// <summary>Where a world position shows on the HUD, in UI units (its height is ignored).</summary>
    /// <param name="position">The world position to project.</param>
    public Vector2 ToUi(WorldPosition position) => ToUi(position.X, position.Z);
}

/// <summary>Whether a map canvas is drawn, and if not, why (<see cref="MapCanvas.Status"/>): the value a mod acts on.
/// <see cref="MapCanvas.Reason"/> says the same in words. A canvas that waits draws again on its own. Values below 64 are
/// kiln-core's answers; from 64 on they are Kiln.Map's own. A later Kiln can add values to both. Since 1.0.</summary>
public enum MapCanvasStatus
{
    /// <summary>The game submitted terrain for it in the last UI frame: <see cref="MapCanvas.Ready"/> is true.</summary>
    Drawn = 0,
    /// <summary>Map canvases, or the map view they stand on, do not work on this client now.</summary>
    Unavailable = 1,
    /// <summary>Waiting for a UI frame of the game: the canvas is new, or its last frame was in another world.</summary>
    NoFrame = 2,
    /// <summary>No world is being played (title screen, loading).</summary>
    NotPlaying = 3,
    /// <summary>The in-game HUD is hidden or another screen covers it (<see cref="MapCanvasView.AllScreens"/> keeps a canvas
    /// over the inventory, the map and menus).</summary>
    ScreenCovered = 4,
    /// <summary><see cref="MapCanvasView.Visible"/> is false.</summary>
    Hidden = 5,
    /// <summary>The game's world map is not ready to draw.</summary>
    MapNotReady = 6,
    /// <summary>A game call faulted while a canvas was drawn: canvases are off until the game restarts.</summary>
    Faulted = 7,
    /// <summary>The rectangle is outside the game's UI canvas (<see cref="MapCanvas.UiCanvasSize"/>).</summary>
    OffScreen = 8,
    /// <summary>The last UI pass of the game recorded no draws.</summary>
    NotDrawPass = 9,
    /// <summary>The frame's draw limit: the game can clip only so much in one frame, all mods' canvases share that, and
    /// this one does not fit whole. Ask for less (a rectangle costs far less than a round canvas) or show fewer.</summary>
    DrawLimit = 10,
    /// <summary>The canvas has a <see cref="MapCanvasView.Rotation"/> and this game version cannot turn a canvas: set the
    /// rotation to 0 to show it north up. <see cref="Map.CanvasRotationAvailable"/> says it beforehand. Since 1.0.</summary>
    RotationUnavailable = 11,
    /// <summary>The canvas was never made: canvases could not draw when <see cref="Map.DrawCanvas"/> was called (a dedicated
    /// server, an older kiln-core, a game version Kiln has not measured, a refusal). It never draws; make a new one once
    /// <see cref="Map.CanvasesAvailable"/> is true.</summary>
    NotMade = 64,
    /// <summary>The canvas was disposed.</summary>
    Disposed = 65,
    /// <summary>The calling mod has unloaded or is unloading: the canvas is gone, or was made after that and never
    /// existed.</summary>
    ModUnloaded = 66,
    /// <summary>An answer this Kiln.Map does not know (a newer kiln-core's), or one that contradicts itself:
    /// <see cref="MapCanvas.Reason"/> has the words.</summary>
    Unknown = 67,
}

/// <summary>A mod's map canvas (<see cref="Map.DrawCanvas"/>): the game's world map drawn into a rectangle of the HUD.
/// Every member works on any thread. Since 0.2.0-dev.33.3.</summary>
public sealed class MapCanvas : IDisposable
{
    internal readonly object Gate = new();
    private volatile MapCanvasView _view;
    private volatile bool _disposed;

    /// <summary>The most pieces a <see cref="MapCanvasShape.Round"/> canvas draws the map in, each a full map draw cut
    /// to its piece: the circle's inscribed square and four caps of up to six strips (kiln_map.h
    /// KILN_MAP_CANVAS_ROUND_PIECES). Since 0.2.0-dev.33.17.</summary>
    public const int RoundPieces = 25;

    internal MapCanvas(ModContext? mod, MapCanvasView view)
    {
        Mod = mod;
        _view = view;
    }

    internal ModContext? Mod { get; }
    internal ulong Handle { get; set; }   // kiln.map's handle, 0 when there is none (any more)
    internal string? Dormant { get; set; }  // why it was never made natively ("" or null: see MapCanvasRuntime.StateOf)
    internal bool Unloaded { get; set; }    // gone from the start: a late call's, or kiln.map refused its owner as retired

    /// <summary>The view as set last (<see cref="Map.DrawCanvas"/>, <see cref="Update"/>).</summary>
    [AnyThread]
    public MapCanvasView View => _view;

    /// <summary>The canvas's name for players and logs (the view's). Never null or empty.</summary>
    [AnyThread]
    public string DisplayName => _view.DisplayName;

    /// <summary>The game submitted terrain for this canvas in the last UI frame. Individual tiles may still be
    /// streaming. False while no world is loaded, while a game
    /// screen covers the HUD (unless <see cref="MapCanvasView.AllScreens"/>), while it is hidden or outside the screen, the
    /// game's map is not ready yet, or canvases do not draw here: <see cref="Reason"/> says why.</summary>
    [AnyThread]
    public bool Ready => MapCanvasRuntime.StateOf(this, out _, out _) is { State: MapCanvasNative.StateDrawn };

    /// <summary>Why <see cref="Ready"/> is false, in plain words; "" when it is true. <see cref="Status"/> is the same
    /// answer as a value.</summary>
    [AnyThread]
    public string Reason
    {
        get
        {
            MapCanvasRuntime.StateOf(this, out _, out var why);
            return why;
        }
    }

    /// <summary>Whether the canvas is drawn, and if not, why: <see cref="MapCanvasStatus.Drawn"/> exactly while
    /// <see cref="Ready"/> is true. Each read asks again, so it follows the last UI frame. Since 1.0.</summary>
    [AnyThread]
    public MapCanvasStatus Status
    {
        get
        {
            MapCanvasRuntime.StateOf(this, out var status, out _);
            return status;
        }
    }

    /// <summary>The size of the game's UI canvas in UI units at the canvas's last draw (the space
    /// <see cref="MapCanvasView.Clip"/> is in: 1920 x 1080 on a 16:9 window), or null before it was drawn. For keeping a
    /// canvas in a corner when the window's shape changes.</summary>
    [AnyThread]
    public Vector2? UiCanvasSize => MapCanvasRuntime.UiCanvasSizeOf(this);

    /// <summary>The canvas is gone: disposed, or its mod unloaded. It never draws again and every call on it does
    /// nothing.</summary>
    [AnyThread]
    public bool IsDisposed => _disposed || Mod is { Alive: false };

    /// <summary>Shows another part of the world, moves the rectangle or renames the canvas, from the next UI frame on
    /// (for example each frame, to follow the player). Does nothing once disposed.</summary>
    /// <param name="view">The new view.</param>
    /// <exception cref="ArgumentNullException"><paramref name="view"/> is null.</exception>
    /// <exception cref="ArgumentException">As <see cref="Map.DrawCanvas"/>.</exception>
    /// <exception cref="InvalidOperationException">The native service refused an update to an existing canvas.
    /// <see cref="View"/> still describes the last accepted view.</exception>
    [AnyThread]
    public void Update(MapCanvasView view)
    {
        lock (Gate)
        {
            if (IsDisposed) return;
            MapCanvasRuntime.Check(view, nameof(view));
            MapCanvasRuntime.Update(this, view);
            _view = view;
        }
    }

    /// <summary>Removes the canvas: no UI frame that starts after this returns draws it. Calling it again does
    /// nothing.</summary>
    [AnyThread]
    public void Dispose() => MapCanvasRuntime.Dispose(this);

    /// <summary>The display name.</summary>
    public override string ToString() => DisplayName;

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

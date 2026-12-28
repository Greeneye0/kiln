// SPDX-License-Identifier: MIT
// The map's view (GitHub issue 154): what the game's world map shows, as client pixels and world metres. Built from
// kiln.map's numbers of one UI frame (UI units, MapNative) and the game window's client size; the conversions are
// docs/re/map.md section 8's (x east from the map's left edge, z north from its bottom edge) and kiln.ui.inventory's
// units-to-pixels mapping (pixel = viewport origin + unit * pixels per unit, scaled to the client size). Pure: tested by
// Kiln.Map.Tests on numbers alone.
using System.Numerics;

namespace Kiln;

/// <summary>A rectangle: <see cref="X"/>, <see cref="Y"/> its top-left corner. Since mod API 0.2.33 (dev.32).</summary>
/// <param name="X">The left edge.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public readonly record struct MapRect(float X, float Y, float Width, float Height)
{
    /// <summary>The right edge.</summary>
    public float Right => X + Width;

    /// <summary>The bottom edge.</summary>
    public float Bottom => Y + Height;

    /// <summary>The centre.</summary>
    public Vector2 Center => new(X + Width / 2, Y + Height / 2);

    /// <summary>The rectangle has an area.</summary>
    public bool IsEmpty => !(Width > 0) || !(Height > 0);

    /// <summary><paramref name="point"/> is inside (the right and bottom edges are outside).</summary>
    public bool Contains(Vector2 point) => !IsEmpty && point.X >= X && point.X < Right && point.Y >= Y && point.Y < Bottom;
}

/// <summary>The game's world map as one frame showed it on this client: where the world is on the screen, the part of it
/// that shows, the zoom, and conversions between the game window's client pixels and world positions. Read it with
/// <see cref="Map.View"/>. A value: it does not follow the map after it was read. Since mod API 0.2.33 (dev.32).</summary>
/// <remarks>Positions on the map have no height: a world position from the map has <see cref="WorldPosition.Y"/> 0 (the
/// map is a view from above; see <see cref="MapClick.Height"/>). Pixels are the game window's client pixels, the space of
/// <see cref="KeyPress.Position"/> and of Kiln's overlay (Ui windows).</remarks>
public sealed record MapView
{
    internal MapView(MapViewData data, Vector2 clientSize)
    {
        Data = data;
        ClientSize = clientSize;
        // kiln.ui.inventory's mapping: the game draws its UI on its viewport; a client of another size scales that picture
        var pw = data.Viewport.Width + 2 * data.Viewport.X;
        var ph = data.Viewport.Height + 2 * data.Viewport.Y;
        var kx = clientSize.X > 0 && pw > 0 ? clientSize.X / pw : 1f;
        var ky = clientSize.Y > 0 && ph > 0 ? clientSize.Y / ph : 1f;
        _sx = data.PixelsPerUnit * kx;
        _sy = data.PixelsPerUnit * ky;
        _ox = data.Viewport.X * kx;
        _oy = data.Viewport.Y * ky;
        WorldRect = ToPixels(data.Map);
        Visible = data.HasClip ? ToPixels(data.Clip) : WorldRect;
        GameMarker = data.Hover is { } h ? MapHoverMarkers.From(h) : null;
    }

    internal MapViewData Data { get; }
    private readonly float _sx, _sy, _ox, _oy;

    /// <summary>Client pixels per game UI unit (x).</summary>
    internal float PixelsPerUnit => _sx;

    /// <summary>The game UI frame this view is of (it counts up while the game runs).</summary>
    public ulong Frame => Data.Frame;

    /// <summary>How old the view was when it was read, in milliseconds.</summary>
    public long AgeMilliseconds => (long)Math.Min(Data.AgeMs, long.MaxValue);

    /// <summary>The game window's client size the pixels are of.</summary>
    public Vector2 ClientSize { get; }

    /// <summary>The whole world on the screen, client pixels: its left edge is x 0 and its right edge
    /// <see cref="WorldWidth"/>; its bottom edge is z 0 and its top edge <see cref="WorldDepth"/>. Mostly larger than the
    /// screen.</summary>
    public MapRect WorldRect { get; }

    /// <summary>Where the map shows, client pixels (the map's frame; the whole <see cref="WorldRect"/> where the game
    /// build gave Kiln no frame, <see cref="HasVisibleFrame"/> false).</summary>
    public MapRect Visible { get; }

    /// <summary><see cref="Visible"/> is the map's own frame (feature <c>map.view.clip</c>).</summary>
    public bool HasVisibleFrame => Data.HasClip;

    /// <summary>Metres the map covers from west to east (x).</summary>
    public double WorldWidth => Data.WorldWidth;

    /// <summary>Metres the map covers from south to north (z).</summary>
    public double WorldDepth => Data.WorldDepth;

    /// <summary>The game's zoom: its UI units per metre (larger is closer).</summary>
    public double Zoom => Data.Zoom;

    /// <summary>Client pixels per metre at this zoom.</summary>
    public double PixelsPerMetre => WorldWidth > 0 ? WorldRect.Width / WorldWidth : 0;

    /// <summary>Metres per client pixel at this zoom.</summary>
    public double MetresPerPixel => PixelsPerMetre > 0 ? 1 / PixelsPerMetre : 0;

    /// <summary>The world position at the middle of <see cref="Visible"/> (height 0).</summary>
    public WorldPosition Center => ScreenToWorld(Visible.Center);

    /// <summary>The map is the in-game menu's map tab (true) or the map screen M opens (false).</summary>
    public bool InMenuTab => Data.HudScreen == 4;

    /// <summary>The map's screen this view is of: a handle that <see cref="Map.Close(MapScreen)"/> and the other map
    /// controls check, so they do nothing once the player closed this map or opened another (a <see cref="MapClick"/>'s
    /// view carries the screen it was made on). <see cref="MapScreen.None"/> where this Kiln cannot tell (a kiln-core
    /// without kiln.map v2). Since 0.2.0-dev.32.11.</summary>
    public MapScreen Screen => Data.Generation != 0 ? new MapScreen(Data.Session, Data.Generation) : MapScreen.None;

    /// <summary>The world position under the game's own mouse cursor as the game kept it that frame, or null (a
    /// controller drives the map, or the build gave Kiln no cursor).</summary>
    public WorldPosition? GameCursor => Data.HasCursor ? new WorldPosition(Data.CursorX, 0, Data.CursorZ) : null;

    /// <summary>The game's own map marker under the game's mouse cursor in that frame (the one its hover card names), or
    /// null: no marker there, a Kiln marker there (that is <see cref="MapClick.Marker"/> on a click), or the game's markers
    /// are not read here (<see cref="Map.GameMarkersAvailable"/>). A click's view has the one under the cursor at the press
    /// (<c>click.View.GameMarker</c>). Since 0.2.0-dev.32.12.</summary>
    public MapGameMarker? GameMarker { get; }

    /// <summary>The world position under <paramref name="pixel"/> (client pixels), anywhere on the plane, also off the map
    /// (height 0).</summary>
    public WorldPosition ScreenToWorld(Vector2 pixel)
    {
        var w = WorldRect;
        if (w.IsEmpty) return default;
        var x = (pixel.X - w.X) / w.Width * WorldWidth;
        var z = (1 - (pixel.Y - w.Y) / w.Height) * WorldDepth;
        return new WorldPosition(x, 0, z);
    }

    /// <summary>The world position under <paramref name="pixel"/> when it is on the map: inside <see cref="Visible"/> and
    /// inside the world. False elsewhere.</summary>
    public bool TryScreenToWorld(Vector2 pixel, out WorldPosition world)
    {
        world = default;
        if (!IsOnMap(pixel)) return false;
        world = ScreenToWorld(pixel);
        return true;
    }

    /// <summary><paramref name="pixel"/> shows the map: inside <see cref="Visible"/> and inside the world.</summary>
    public bool IsOnMap(Vector2 pixel)
    {
        if (!Visible.Contains(pixel)) return false;
        var p = ScreenToWorld(pixel);
        return p.X >= 0 && p.X <= WorldWidth && p.Z >= 0 && p.Z <= WorldDepth && double.IsFinite(p.X) && double.IsFinite(p.Z);
    }

    /// <summary>The client pixel where <paramref name="world"/> is on the map (its height is ignored). It may be off the
    /// screen: see <see cref="IsVisible"/>.</summary>
    public Vector2 WorldToScreen(WorldPosition world)
    {
        var w = WorldRect;
        if (w.IsEmpty || !(WorldWidth > 0) || !(WorldDepth > 0)) return new Vector2(float.NaN, float.NaN);
        return new Vector2((float)(w.X + world.X / WorldWidth * w.Width), (float)(w.Y + (1 - world.Z / WorldDepth) * w.Height));
    }

    /// <summary><paramref name="world"/> shows on the map now (inside <see cref="Visible"/>).</summary>
    public bool IsVisible(WorldPosition world) => IsOnMap(WorldToScreen(world));

    /// <summary>The distance on the screen, in client pixels, of <paramref name="metres"/> on the map at this zoom.</summary>
    public float MetresToPixels(double metres) => (float)(metres * PixelsPerMetre);

    private MapRect ToPixels(MapRect units) =>
        new(_ox + units.X * _sx, _oy + units.Y * _sy, units.Width * _sx, units.Height * _sy);
}

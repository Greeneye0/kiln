// SPDX-License-Identifier: MIT
// Map (GitHub issue 154): the game's world map on this client: whether it is open, its view, and the clicks on it.
// The clicks come from Kiln's overlay (kiln.ui's owned input, KeyInput) on the game's window thread, where Kiln decides
// whether the game gets the press and whether its own map menu takes it (MapGameMenu); Clicked and the menu run later, on
// the game's main thread before the client world's next step (Client.Post), never inside the game's input handler.
using System.Numerics;

namespace Kiln;

/// <summary>A mouse button on the map. Since mod API 0.2.33 (dev.32).</summary>
public enum MapButton
{
    /// <summary>The left button.</summary>
    Left = 1,

    /// <summary>The right button (Kiln's map menu opens on it).</summary>
    Right = 2,

    /// <summary>The middle button (the wheel's).</summary>
    Middle = 3,

    /// <summary>The first side button (Mouse4, "back").</summary>
    Back = 4,

    /// <summary>The second side button (Mouse5, "forward").</summary>
    Forward = 5,
}

/// <summary>What kind of map marker a <see cref="MapMarkerRef"/> is. Since mod API 0.2.33 (dev.32).</summary>
public enum MapMarkerKind
{
    /// <summary>A Kiln marker (Kiln.Markers): a mod's own, set on this client or sent by the server.</summary>
    Kiln = 0,
}

/// <summary>A marker under the cursor: a Kiln.Markers marker on the map (<see cref="MarkerSpec.Id"/> and the mod that set
/// or sent it). Since mod API 0.2.33 (dev.32).</summary>
/// <param name="Id">The marker's id (<see cref="MarkerSpec.Id"/>), unique within <paramref name="Owner"/>.</param>
/// <param name="Owner">The id of the mod the marker belongs to (its namespace in Kiln.Markers: the mod that set it on
/// this client, or the server mod that sent it).</param>
/// <param name="Source">Set on this client (<see cref="MarkerSource.Local"/>) or sent by the server
/// (<see cref="MarkerSource.Received"/>).</param>
/// <param name="Icon">Its map icon.</param>
/// <param name="Position">Where the map shows it (a marker that follows an entity: where it was at the click).</param>
public sealed record MapMarkerRef(string Id, string Owner, MarkerSource Source, MarkerIcon Icon, WorldPosition Position)
{
    /// <summary>What kind of marker it is (Kiln markers only: the game's own marker under the cursor is
    /// <see cref="MapView.GameMarker"/>, since 0.2.0-dev.32.12).</summary>
    public MapMarkerKind Kind { get; init; } = MapMarkerKind.Kiln;

    /// <summary>The marker belongs to the mod <paramref name="modId"/>.</summary>
    public bool IsOwnedBy(string modId) => string.Equals(Owner, modId, StringComparison.Ordinal);
}

/// <summary>A click on the world map: which button, where in the world, the marker under the cursor if any, and the map's
/// view at the time. Also the context of Kiln's map menu and of a map action. Since mod API 0.2.33 (dev.32).</summary>
/// <param name="Button">The mouse button.</param>
/// <param name="Mods">Ctrl, Shift and Alt held at the press.</param>
/// <param name="Pixel">The cursor in the game window's client pixels.</param>
/// <param name="Position">The world position under the cursor (height 0: see <see cref="Height"/>); on a marker, the
/// cursor's position, not the marker's (that is <see cref="MapMarkerRef.Position"/>).</param>
/// <param name="Marker">The Kiln marker under the cursor, or null.</param>
/// <param name="View">The map's view at the press.</param>
public sealed record MapClick(MapButton Button, KeyMods Mods, Vector2 Pixel, WorldPosition Position, MapMarkerRef? Marker,
    MapView View)
{
    /// <summary>The ground's height there when it is known (the marker's height on a marker), else null: the map is a view
    /// from above and a client knows no height for a far spot. A map action can look for the ground on the server
    /// (<see cref="MapActionRequest.FindGround"/>).</summary>
    public double? Height { get; init; }

    /// <summary>Kiln's map menu took this click: a plain right-click the game did not get (a mod cancelled or moved the
    /// game's map menu, <see cref="MapGameMenu"/>) where a mod's entry applies, or the server's trigger for Kiln's menu
    /// (<see cref="MapMenu.ServerTrigger"/>, since 0.2.0-dev.32.17) where an entry applies.</summary>
    public bool OpenedMenu { get; init; }

    /// <summary>The game got this press as without Kiln. False for a right-click Kiln kept from it: a cancelled
    /// <see cref="MapGameMenu.Opening"/>, or one that is not the trigger a mod moved the game's map menu to
    /// (<see cref="MapGameMenu.Rebind"/>). Since mod API 0.2.33 (dev.32).</summary>
    public bool ReachedGame { get; init; } = true;

    /// <summary>The click was on no Kiln marker (<see cref="Marker"/> null). One of the game's own markers can be under
    /// the cursor then: <c>View.GameMarker</c> (since 0.2.0-dev.32.12).</summary>
    public bool OnGround => Marker is null;
}

/// <summary>The game's world map on this client: whether it is open, its view (centre, zoom, conversions between the
/// screen and the world) and the clicks on it. Kiln's menu at a right-click is <see cref="MapMenu"/>; the server half of
/// an entry is <see cref="MapActions"/>. Game client only (on a dedicated server <see cref="IsOpen"/> is false and
/// <see cref="View"/> null). Since mod API 0.2.33 (dev.32).</summary>
/// <remarks>
/// <para>Threads: <see cref="IsOpen"/> and <see cref="View"/> any thread. <see cref="Clicked"/>, menu providers and entry
/// callbacks run on the game's main thread, before the client world's next step after the click (Client.Post): never
/// inside the game's input handler. A handler that throws is logged under its mod and the others still run.</para>
/// <para>Capabilities: <c>kiln.map</c> (the core's table) and <c>map.view</c> (this game build's map screen, sigdb), with
/// <c>map.clicks</c>, <c>map.menu</c> and <c>map.actions</c> reported by Kiln.Map. Without them the game's own map works
/// as without Kiln.</para>
/// </remarks>
[ClientOnly]
public static partial class Map
{
    /// <summary>The map view is read on this client (capability <c>map.view</c>).</summary>
    [AnyThread]
    public static bool Available => MapCaps.ViewOn;

    /// <summary>The game's world map is open now (the M screen or the in-game menu's map tab).</summary>
    [AnyThread]
    public static bool IsOpen => MapRuntime.CurrentView() is not null;

    /// <summary>The map's view now, in the game window's client pixels, or null while it is not open (or not
    /// <see cref="Available"/>).</summary>
    [AnyThread]
    public static MapView? View => MapRuntime.CurrentView();

    /// <summary>The current foreground game-window pointer on the open map, in world metres (height zero), or null
    /// outside the world/visible clip, without a pointer, or when the map frame is older than 120 ms. Unlike
    /// <see cref="MapView.GameCursor"/>, reads the pointer at the call. Requires the native cursor tail of kiln.map.
    /// Since mod API 0.2.47.</summary>
    [AnyThread]
    public static unsafe WorldPosition? CursorPosition => MapNative.ReadCursorFrom(MapNative.T);

    /// <summary>A click with any mouse button on the open map (on its visible part), on the game's main thread after the
    /// click. The game got the click too unless <see cref="MapClick.ReachedGame"/> says Kiln kept it (a mod cancelled or
    /// moved the game's map menu); <see cref="MapClick.OpenedMenu"/> says Kiln's menu took it. Owned by the subscribing mod
    /// (removed when it unloads).</summary>
    public static event Action<MapClick>? Clicked
    {
        add => MapRuntime.AddClicked(value);
        remove => MapRuntime.RemoveClicked(value);
    }
}

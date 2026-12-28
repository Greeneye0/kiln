# Map views and pan limits

Show the game's own map in a box on the HUD (a minimap), keep the world map from scrolling past an area, and hold it still
while the player drags something over it. All work on a game client, in a hosted or a joined world. Since 0.2.0-dev.33.3,
holding since 1.0. The contract (ABI, threads, evidence) is
[services/map-views-and-pan.md](../services/map-views-and-pan.md).

## Keep a minimap on the HUD

Create one instance when your mod has a position. Call `Follow` as the player moves. Dispose the instance when the
view is no longer needed. Kiln also releases it on mod unload.

```csharp
using System;
using Kiln;

public sealed class RegionView : IDisposable
{
    private readonly MapCanvas minimap;

    public RegionView(WorldPosition start) => minimap = Map.DrawCanvas(ViewAt(start));

    public void Follow(WorldPosition position) => minimap.Update(ViewAt(position));

    public string Status => minimap.Ready ? minimap.DisplayName : minimap.Reason;

    public void Dispose() => minimap.Dispose();

    private static MapCanvasView ViewAt(WorldPosition p) => new(
        new MapWorldBounds(p.X - 300, p.Z - 300, p.X + 300, p.Z + 300),
        new UiRect(1620, 20, 280, 280),
        "Minimap");
}
```

- **The game draws it.** Terrain and the explored-map fog, from the game's own map renderer, over the HUD's widgets and
  cut at the rectangle. The canvas requires no draw callback.
- **North up, or turned.** `Rotation` (since 1.0) is the compass bearing at the top, in degrees: 0 is north, 90 east. Set
  it to the player's facing and the minimap turns with them; `ToUi` turns too, so your markers stay on their spots and your
  text and icons stay upright.
- **One scale, centred.** The bounds are drawn whole, centred in the rectangle; the rectangle's shorter side (for the
  bounds' shape) fits them and the other side shows more world. Give bounds with the rectangle's shape to fill it
  exactly. `view.UnitsPerMetre`, `view.VisibleWorld` and `view.ToUi(x, z)` give the same projection Kiln draws with.
- **UI units.** `Clip` is in the game's UI units: the space the HUD is laid out in, 1920 x 1080 on a 16:9 window (wider
  or taller on other shapes). `minimap.UiCanvasSize` gives the size once it has drawn, for anchoring to a corner.
- **Only the map.** The game's marker icons, the player's arrow, Kiln markers and map layers are not on a canvas: draw
  your own on top with Kiln.Ui at `view.ToUi(...)`.
- **Round.** `Shape = MapCanvasShape.Round` (since 0.2.0-dev.33.17) cuts the map to
  the circle inside `Clip` (an ellipse when the clip is not square). Centre, scale and `ToUi` are unchanged, so your frame
  and markers line up. The rim is stepped: steps up to 4 UI units deep on a minimap up to about 160 units across, about
  1/40 of the width on a bigger one (6 units on a 250-unit minimap), and the map is drawn up to `MapCanvas.RoundPieces`
  (25) times a frame. Draw your own ring over the edge (half a step wide covers it) for a clean look. In a player's game
  on 0.2.0-dev.33.26, the same route took 12.79 ms a frame on average with a 420 px round minimap on Kiln's canvas and
  12.74 ms with that mod's own map drawing.
- **When it shows.** On the plain in-game HUD. Set `AllScreens = true` to keep it while the inventory, the map or a menu
  is open. Hidden HUD and full-screen modes still take precedence. `Visible = false` keeps it without drawing.
- **Ready, Status and Reason.** `minimap.Ready` is true when the game submitted terrain in the last HUD frame. Otherwise
  `minimap.Status` (since 1.0) says why as a value your mod can act on, and `minimap.Reason` says it in plain words (no
  world yet, another screen, hidden, the map not ready, the frame's draw limit, canvases off here). A canvas that waits
  draws again on its own; `Faulted`, `NotMade`, `Disposed` and `ModUnloaded` do not come back.
- **How many.** The game can clip only so much in one frame, so all mods' canvases share one limit: on a plain HUD about
  160 rectangle canvases, or about 6 round ones 200 units across (a round canvas costs up to 25 times a rectangle).
  A canvas that does not fit whole draws nothing and answers `MapCanvasStatus.DrawLimit`. Every mod's first canvas goes
  before any mod's second, so keep your most important one first.
- **Where it cannot draw** (a dedicated server, an older Kiln, a game version Kiln has not measured) the canvas is still
  made and never draws: check `Map.CanvasesAvailable` / `Map.CanvasesUnavailableReason`.

A minimap that turns with the camera:

```csharp
using System;
using System.Numerics;
using Kiln;

public static class MinimapHeading
{
    // Call it from your mod's update: what the camera looks at is at the top of the minimap.
    public static void Turn(MapCanvas minimap)
    {
        if (!Map.CanvasRotationAvailable) return;  // a turned canvas would not draw here: stay north up
        if (!Capabilities.Is("camera.rendered_snapshot")) return;
        if (Camera.GetVisual() is not { Ok: true, Snapshot: { } camera }) return;
        var forward = Vector3.Transform(Vector3.UnitZ, camera.Pose.Rotation);
        minimap.Update(minimap.View with { Rotation = Math.Atan2(forward.X, forward.Z) * 180 / Math.PI });
    }
}
```

At the draw limit a mod can ask for less. A rectangle costs a small part of a round canvas:

```csharp
using Kiln;

public static class MinimapLimit
{
    // Call it from your mod's update: a round canvas the frame has no room for becomes a rectangle.
    public static void Fit(MapCanvas minimap)
    {
        if (minimap.Status == MapCanvasStatus.DrawLimit && minimap.View.Shape == MapCanvasShape.Round)
            minimap.Update(minimap.View with { Shape = MapCanvasShape.Rectangle });
    }
}
```

## Keep the map in an area

```csharp
using System;
using Kiln;

public static class IslandQuest
{
    public static void Run(Action quest)
    {
        using var limit = Map.LimitPan(new MapWorldBounds(2000, 1500, 6000, 4500));
        quest();
    }
}
```

- Whatever moves the map stops at the edges: a drag, the pad, the glide after a drag, zooming about the cursor,
  `Map.CenterOn`. Zoom itself is not limited; zoomed out past the area, it shows centred.
- Several limits (yours and other mods') act together: the map keeps to their overlap, `Map.PanBounds`. Bounds that do
  not overlap the limits already set throw `InvalidOperationException` and change nothing. Registration failure
  on an available service also raises this exception.
- A limit lasts for the world it was set in (set in the main menu: for the next world). Dispose it, unload the mod, or
  enter another world, and it is gone.
- `Map.PanLimitOf(limit)` reads one of your limits back (since 1.0, any thread): its bounds while it lasts, null once it
  is gone (also when the player entered another world and you never disposed it). Whoever holds the limit reads it (code
  you hand it to as well); a late call (your code after your mod unloaded) reads null and never throws.
- It acts on the world map only (the M map and the in-game menu's map tab), not on a canvas or the skill tree.
- `Map.PanLimitsAvailable` / `Map.PanLimitsUnavailableReason` say whether it works here; where it does not, `LimitPan`
  still returns a limit that does nothing.

## Hold the map while the player drags

Since 1.0. Without it the map moves along with the mouse and sets a pin where the player lets go.

```csharp
using Kiln;

/// <summary>Moves one point of a route with the mouse. Make one in your mod's Load.</summary>
public sealed class RoutePointDrag
{
    private MapHold? _hold;

    public RoutePointDrag(WorldPosition point)
    {
        Current = point;
        Map.Clicked += click =>
        {
            // a press within 20 metres of the point starts the drag
            if (click.Button != MapButton.Left || !Map.HoldAvailable) return;
            if (Math.Abs(click.Position.X - Current.X) < 20 && Math.Abs(click.Position.Z - Current.Z) < 20) _hold = Map.Hold();
        };
        Map.Released += release =>
        {
            // comes once for every click, also when the map closes or the player switches to another window
            if (release.Button != MapButton.Left || _hold is null) return;
            if (release.Position is { } at) Current = at;
            _hold.Dispose();
            _hold = null;
        };
    }

    /// <summary>Where the point is now. Read it each frame while your mod draws its route.</summary>
    public WorldPosition Current { get; private set; }

    /// <summary>Call it each frame: the point follows the mouse while the button is down.</summary>
    public void Update()
    {
        if (_hold is { IsAlive: true } && Map.CursorPosition is { } cursor) Current = cursor;
    }
}
```

- `Map.Released` says that the button came up, and `Map.IsButtonDown(button)` whether it is down
  ([services/map.md](../services/map.md#the-button-came-up)).
- A hold ends by itself when the map closes, when the player changes world and when your mod unloads. `IsAlive` and
  `Reason` tell you.
- `Map.HoldAvailable` / `Map.HoldUnavailableReason` say whether it works here.
- More on the open map, all since 1.0, in [services/map.md](../services/map.md): show or select a marker (`Map.PointAt`,
  `Map.Select`), read its card (`Map.Card`), the filters and the player arrows (`Map.Filters`, `Map.PlayerArrows`), change the
  look of the unexplored area (`MapFog.SetLook`) and draw a dungeon map without the terrain
  (`MapLayerOptions.HidesTerrain`).

**What players need:** a Kiln client of the same version. Nothing is sent to the server; a joined or hosted world is the
same.

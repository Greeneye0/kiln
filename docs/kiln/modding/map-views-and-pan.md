# Map views and pan limits

Show the game's own map in a box on the HUD (a minimap), and keep the world map from scrolling past an area. Both work
on a game client, in a hosted or a joined world. Since 33.x. The contract (ABI, threads, evidence) is
[services/map-views-and-pan.md](../services/map-views-and-pan.md).

## A minimap: `Map.DrawCanvas`

```csharp
// 280 x 280 UI units in the top-right corner, 600 m around the player, following them
var half = 300.0;
MapCanvasView ViewAt(WorldPosition p) => new(
    new MapWorldBounds(p.X - half, p.Z - half, p.X + half, p.Z + half),
    new UiRect(1920 - 20 - 280, 20, 280, 280),
    "Minimap");

var minimap = Map.DrawCanvas(ViewAt(start));     // start, position: where your mod has the player
// when the player moved far enough (or each frame):
minimap.Update(ViewAt(position));
// later:
minimap.Dispose();   // or let the mod unload
```

- **The game draws it.** Terrain and the explored-map fog, from the game's own map renderer, north up, over the HUD's
  widgets and cut at the rectangle. No pixels to supply, nothing runs in your code at draw time.
- **One scale, centred.** The bounds are drawn whole, centred in the rectangle; the rectangle's shorter side (for the
  bounds' shape) fits them and the other side shows more world. Give bounds with the rectangle's shape to fill it
  exactly. `view.UnitsPerMetre`, `view.VisibleWorld` and `view.ToUi(x, z)` give the same projection Kiln draws with.
- **UI units.** `Clip` is in the game's UI units: the space the HUD is laid out in, 1920 x 1080 on a 16:9 window (wider
  or taller on other shapes). `minimap.UiCanvasSize` gives the size once it has drawn, for anchoring to a corner.
- **Only the map.** The game's marker icons, the player's arrow, Kiln markers and map layers are not on a canvas: draw
  your own on top with Kiln.Ui at `view.ToUi(...)`.
- **When it shows.** On the plain in-game HUD. Set `AllScreens = true` to keep it while the inventory, the map or a menu
  is open. Hidden HUD and full-screen modes still take precedence. `Visible = false` keeps it without drawing.
- **Ready and Reason.** `minimap.Ready` is true when it was drawn in the last HUD frame; otherwise `minimap.Reason` says
  why in plain words (no world yet, another screen, hidden, the map not ready, canvases off here). The canvas waits and
  draws again on its own.
- **Where it cannot draw** (a dedicated server, an older Kiln, a game version Kiln has not measured) the canvas is still
  made and never draws: check `Map.CanvasesAvailable` / `Map.CanvasesUnavailableReason`.

## Keep the map in an area: `Map.LimitPan`

```csharp
// the world map may show only the island while this mod's quest runs
var limit = Map.LimitPan(new MapWorldBounds(2000, 1500, 6000, 4500));
// ...
limit.Dispose();     // the map moves freely again
```

- Whatever moves the map stops at the edges: a drag, the pad, the glide after a drag, zooming about the cursor,
  `Map.CenterOn`. Zoom itself is not limited; zoomed out past the area, it shows centred.
- Several limits (yours and other mods') act together: the map keeps to their overlap, `Map.PanBounds`. Bounds that do
  not overlap the limits already set throw `InvalidOperationException` and change nothing.
- A limit lasts for the world it was set in (set in the main menu: for the next world). Dispose it, unload the mod, or
  enter another world, and it is gone.
- It acts on the world map only (the M map and the in-game menu's map tab), not on a canvas or the skill tree.
- `Map.PanLimitsAvailable` / `Map.PanLimitsUnavailableReason` say whether it works here; where it does not, `LimitPan`
  still returns a limit that does nothing.

**What players need:** a Kiln client of the same version. Nothing is sent to the server; a joined or hosted world is the
same.

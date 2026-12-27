# kiln.map v5 / Kiln.Map: map canvases and pan limits

Since 0.2.0-dev.33.3 ([#142](https://github.com/Kiln-Team/kiln/issues/142),
[#215](https://github.com/Kiln-Team/kiln/issues/215)). Two building blocks on the game's world map, on a game client
(hosted or joined world alike):

- **Map canvases**: the game's own map, drawn by the game's own map renderer into a rectangle of the in-game HUD a mod
  names (a minimap), north up or, since 1.0, [turned to a bearing](#turning-a-canvas). kiln.map draws it on the play HUD
  without a mod draw callback.
- **Pan limits**: the world map (the M map and the in-game menu's map tab) keeps what it shows inside the bounds the
  mods set, whatever moves it. Zoom is not limited.

Kiln provides the framework for map mods: players see nothing new until they run a mod that uses it. The rest of the map
API (view, clicks, menu, control, fog, layers) is [map.md](map.md); the mod guide is
[modding/map-views-and-pan.md](../modding/map-views-and-pan.md).

| Part | Where | What |
|---|---|---|
| `kiln.map` v5 | the same table's tail (`native/core/abi/services/kiln_map.h` "v5"; `KILN_MAP_V5_SIZE` 216, the version stays 4) | `canvas_create`, `canvas_update`, `canvas_destroy`, `canvas_info`, `pan_limit`, `pan_limit_remove`, `pan_info` |
| `kiln.map`, since 1.0 | after v5 (`KILN_MAP_V6_SIZE` 224) | `pan_limit_info` |
| the producer | `native/core/src/services/ui_map_canvas.cpp`, `ui_map_pan.cpp`, `ui_map_canvas_core.h` (the pure parts) | the HUD close link, the map view update link |
| sigdb | `sigdb/symbols/client.d/map-canvas.json` (feature `map.canvas`), `map-pan.json` (`map.pan_bounds`) | qualified static for client 27234833 |
| `Kiln.Map` | `managed/services/Kiln.Map/MapCanvas.cs`, `MapPan.cs`, `MapPanRead.cs`, `MapCanvasNative.cs` | `Map.DrawCanvas`, `MapCanvasView`, `MapCanvas`, `Map.LimitPan`, `Map.PanBounds`, `Map.PanLimitOf` |

A caller checks `header.size >= KILN_MAP_V5_SIZE` before it reads a v5 slot, and `header.size >= KILN_MAP_V6_SIZE` before
`pan_limit_info` (an older kiln-core's table is shorter).

## Map canvases

### The ABI

`canvas_create(owner, desc, &handle)` copies a `KilnMapCanvasDesc` (80 bytes):

| Field | Means |
|---|---|
| `flags` | `KILN_MAP_CANVAS_HIDDEN` (kept, not drawn); `KILN_MAP_CANVAS_ALL_SCREENS` (also while a game screen is open over the HUD: inventory, map, menus; default: the plain in-game HUD only); `KILN_MAP_CANVAS_ROUND` (since 0.2.0-dev.33.17: cut to the circle inscribed in the clip, an ellipse when it is not square; [round canvases](#round-canvases)) |
| `display_name` | UTF-8, not empty, no NUL; up to 127 bytes kept (cut on a character boundary) |
| `world` | the world to show, metres (x east, z north): finite, max > min, no edge beyond 10 000 km |
| `clip_x`, `clip_y`, `clip_width`, `clip_height` | where on the HUD: the game's UI units (the units of `KilnMapView`'s `clip_*`), top-left corner and size. Each component must be within ±1,000,000, with positive width, height and finite positive float scale |
| `rotation` (since 1.0) | the compass bearing at the top, degrees clockwise from north: 0 north up, 90 east at the top; any finite value ([turning](#turning-a-canvas)). A kiln-core before 1.0 refuses a value other than 0 |
| `reserved` | 0 |

The world is drawn whole and centred at one scale: `units_per_metre = min(clip_width / world width, clip_height / world
depth)`, the bounds' centre at the rectangle's centre. The rectangle's other axis shows more world (`visible` in
`canvas_info`). Kiln draws the whole world map at that scale and offset, and the game's own UI scissor cuts it at the
rectangle.

`canvas_update(handle, desc)` takes everything in a new desc from the next UI frame on. `canvas_destroy(handle)` never
blocks: no UI frame that starts after it returns draws the canvas. A canvas lives until it is destroyed or its owner
retires; it exists while no world is loaded and while a screen covers the HUD, and draws again on its own.

`canvas_info(handle, out)` (`KilnMapCanvasInfo`, 400 bytes) gives the canvas as set and as last drawn:

| `state` | Means |
|---|---|
| `KILN_MAP_CANVAS_DRAWN` | drawn in the last UI frame of the play HUD: `frame`, `session`, `visible`, `units_per_metre`, the world's size and the UI canvas's size (`canvas_width`, `canvas_height`) are that frame's |
| `KILN_MAP_CANVAS_WAITING` | will draw once the game shows the play HUD: no world, another screen, the map not ready, not a draw pass; or left out by the [frame's draw limit](#the-frames-draw-limit) |
| `KILN_MAP_CANVAS_SKIPPED` | hidden by its flags, or its rectangle lies outside the UI canvas |
| `KILN_MAP_CANVAS_OFF` | will not draw: `reason` says why (feature off, a fault, a server) |

`why` names the last frame's reason (`KILN_MAP_CANVAS_WHY_*`) and `reason` says it in words ("" when drawn). In C#
`MapCanvas.Status` (since 1.0) has the same numbers, and from 64 on the cases only the managed side knows (never made,
disposed, the mod unloaded, a number from a newer kiln-core); native reasons stay below 64. Once a fault turned canvases
off, `why` is `KILN_MAP_CANVAS_WHY_FAULTED` for all of them, also one that did not draw in that frame (before 1.0 those
answered `UNAVAILABLE` with the fault's words). A layout pass preserves a draw from the same frame only. A frame without
the play HUD clears readiness. Canvas 0 is the service: `state` OFF with its reason, or WAITING/DRAWN; `canvases` alive
(every owner) and `draws` in total.

Return codes: `INVALID_ARGUMENT` for owner 0, a missing desc or handle, a short desc, an empty name, unknown flags,
bounds or a rectangle that break the rules above. `UNAVAILABLE` on a server or when `map.canvas` is off for the process
(`canvas_info(0)` says why). `REVOKED` for an owner that is retiring. `NOT_FOUND` for an unknown or destroyed canvas. Every
slot works on any thread.

### What a canvas shows

The game's map renderer draws its terrain and the explored-map fog as the game's map shows them. A canvas does **not**
show the game's marker icons, the player's arrow, Kiln's map layers or Kiln markers: a mod draws its own over the canvas
(Kiln.Ui), projected with the same rule (`MapCanvasView.ToUi`). The view is north up unless the desc has a
`rotation`, and rectangular unless `KILN_MAP_CANVAS_ROUND` is set.

### Turning a canvas

Since 1.0 (kiln#329). `rotation` is the compass bearing shown at the top: a minimap that turns with the player sets it to
the player's facing each update. The map turns about the centre of the clip rectangle; the rectangle, the scale and the
world bounds' centre stay as they are. `canvas_info`'s `visible` is the upright box that holds everything the turned
rectangle shows.

How it is drawn: the game builds each map quad (the terrain, then the explored-map fog) with an angle it can already
take, and passes 0 for the map. For the length of Kiln's own draw of a turned canvas, a mid-function link
(`ui/MapQuadTurn`, in `ui/MapTerrainQuad`) sets the angle and moves the quad's rectangle so the turn is about the canvas's
centre. The game loads map tiles for what its window holds, so Kiln widens that rectangle to the turned view for the same
draw and puts it back. The art the game paints past the map's edges is cut to upright rectangles, so a turned canvas
leaves it out (`ui/MapCanvasEdgeGate`). Both links go in with the first canvas a mod turns, and that canvas shows a frame
later (`why` says so until then); without a turned canvas the game's functions stay untouched. There is no second render target and there are no extra draws; the added work is
a sine and cosine per map quad. **Not yet timed or seen in a game.**

Only the map turns. What a mod draws over it keeps upright: place it with `MapCanvasView.ToUi`, which turns with the view.

```csharp
using System;
using System.Numerics;
using Kiln;

public static class TurningMinimap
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

Where the game build cannot turn a canvas (`map.canvas_rotation` off), a canvas with a rotation other than 0 is not drawn:
`state` SKIPPED, `why` `KILN_MAP_CANVAS_WHY_NO_ROTATION`; north-up canvases draw as before. `canvas_info(0).flags` has
`KILN_MAP_CANVAS_CAN_ROTATE` where turning works.

### Round canvases

Since 0.2.0-dev.33.17 (kiln#329). The game's UI clip stack cuts rectangles only, so a round
canvas is drawn as a stepped outline of rectangles: the square inscribed in the circle, then on each of its four sides a
cap cut into strips, each strip as wide as the circle's chord at the strip's middle. A cap takes the fewest strips (1 to
6) no deeper than `KILN_MAP_CANVAS_ROUND_EDGE` (4) UI units; past 6 (a circle more than about 160 units across) it keeps
6, each about 1/40 of the diameter deep. The outline stays within half a strip of the true circle: 2 units up to about
160 units across, 3 units on a 250-unit minimap. An ellipse counts the strips of its top and bottom caps and of its side
caps apart. The pieces do not overlap and share their edges (`round_pieces` in `ui_map_canvas_core.h`): at most
`KILN_MAP_CANVAS_ROUND_PIECES` (25: the square and up to 6 strips per side), fewer for a small canvas, for every size and
UI scale. The centre, scale, world rectangle and `visible` are the rectangle's: the flag changes only what is cut away,
so `ToUi` and a mod's own frame and markers line up with it.

Each piece is one complete map draw (scope node, clip push, the game's map draw, clip pop), all in the same UI scope and
frame, so a round canvas costs up to 25 map draws a frame where a rectangle costs one. `draws` in `canvas_info` counts
frames, not pieces. A fault in any piece ends that frame's pieces and turns canvases off as for a rectangle. A piece with
no area (a cap strip cut away by the parent clip or the screen edge) is skipped. The canvas is `DRAWN` when any piece
submitted terrain. A mod that wants a smooth rim draws its own frame over the edge, half a strip wide or more.

The cost: the scissor cuts each draw's pixels to its piece, so the pixels drawn add up to the circle's area, less than
the rectangle's; the rest is paid per piece, the game's map draw setup and its draw calls, up to 25 times a frame instead
of once. A small canvas takes fewer pieces (5 for one up to about 27 units across, 13 for 60 units).

Measured by Maskinen on one machine ([kiln#387](https://github.com/Kiln-Team/kiln/pull/387#issuecomment-7940853178):
3840x2160, the GPU the limit at about 88 fps, a world hosted by the client, 12 to 15 s a row; the build still drew past
the limit below in part). Client ticks stayed at 60 a second.

| Canvases | GPU fps | client tick p95 / p99 / max, ms |
|---|---|---|
| none (three runs) | 87.6 to 88.4 | 23.2 to 23.4 / 23.6 to 23.9 / 24.6 to 26.8 |
| 1 rectangle, 250 units | 87.7 | 23.45 / 23.93 / 24.20 |
| 1 round, 250 units | 87.3 | 23.53 / 23.96 / 26.79 |
| 7 rectangles, 200 units | 87.8 | 23.30 / 23.86 / 25.74 |
| 7 round, 200 units (175 map draws) | 87.3 | 23.47 / 23.92 / 25.14 |
| 10 rectangles | 87.1 | 23.64 / 24.09 / 26.53 |
| 20 rectangles | 86.0 | 23.96 / 24.37 / 27.23 |
| 10 or 20 round asked, about 200 map draws made | 86.7 to 87.1 | 23.63 to 23.65 / 24.15 to 24.20 / 25.03 to 27.69 |

### The frame's draw limit

The game keeps every clip rectangle of a UI frame in one list: `ClipPush` adds one, `ClipPop` leaves it there, and the
next frame starts empty. The renderer reserves 1,024 and does not let the list grow (read in clients 27234833 and
27410447; `map_canvas_pan_sigdb_test.py` checks it). The game has no answer to a full list: what it draws next gets the
frame's first rectangle instead of its own, so a list or a text can run over its edge. One map draw adds up to five,
Kiln's clip and four the game's map draw clips its own parts to: a rectangle canvas takes 5, a round one up to 125.

- **Whole or not at all.** Before the first canvas of a frame is drawn, Kiln counts what the game's own UI has in the
  list and keeps another **128** free for what the game draws after the canvases. A canvas is drawn only when all its
  pieces fit in the rest.
- **Why 128.** The HUD, the inventory, chests, the map, the skill tree, the chat and the confirm dialogs, every scrolled
  list among them, draw before the canvases, so they are counted as they are. After them the game's UI frame has three
  screens left: the transition and respawn screen, the QR code popup and the error message. With each of their `ClipPush`
  call sites run once they add at most 102, 106 and 37. This follows the direct calls in both clients and was never
  measured in a game; a row of key hints or buttons runs some sites more than once, and many sites exclude each other. Not
  counted: a mod that calls the game's UI functions itself after the canvases.
- **Who gets the room.** Every mod's first canvas is asked before any mod's second, then every second, and so on; within
  a round, the canvas made first goes first. So a mod with many canvases does not push out another mod's only one. A
  canvas that does not fit is passed over, and a smaller one after it may still fit. Those drawn are drawn in the order
  they were made, as before. Since 1.0 each EMF mod counts as a mod of its own: kiln-emf makes its canvas with that
  mod's owner. All Lua scripts are one EMF mod and still count together.
- **Stable.** The same canvases and the same use of the list give the same answer every frame. When the game's own use
  rises, it counts at once; when it falls, only after 300 frames below the peak, and then to the highest use of those
  frames, so a canvas at the edge does not come and go with a HUD line. Another HUD screen or world starts again; a canvas
  made, resized or destroyed counts in the next frame.
- **What a mod sees.** A canvas left out draws nothing: `WAITING`, `why` = `KILN_MAP_CANVAS_WHY_DRAW_LIMIT` (C#:
  `MapCanvasStatus.DrawLimit`), and `reason` says the frame's draw limit is reached. A canvas that finds the list
  full when its turn comes, or part way, answers the same. Before 1.0 `why` was `KILN_MAP_CANVAS_WHY_MAP_NOT_READY` and
  only `reason` told the two apart. kiln.log says it once.
  Should a map draw ever take more than the five counted, a canvas that was to fit can be drawn in part: `why` is the
  draw limit too, `reason` says it stopped part way, and kiln.log says once how many rectangles it took.

On a plain HUD that is room for about 6 round canvases 200 units across, 9 of 100 units, 12 of 60 units, or 160
rectangles, all mods together.

### Where and when it draws

kiln.map links the end of the play HUD path (`ui/PlayHudClose`), after the HUD widgets and before their visibility
scope closes. The two full-screen paths bypass this link. A hidden HUD suppresses even `ALL_SCREENS`, which opts
into the ordinary inventory, map and menu screens. For each live, visible canvas, in that frame only, during a drawing pass on an eligible HUD screen, Kiln takes the following steps.

1. Open a UI scope with a stable node for each canvas and client session. The game's scope open reads and increments
   a count in the top window entry without checking that the window stack has one, so Kiln opens no scope on an
   empty or unreadable window stack.
2. Save the node's rectangle and set the whole world map's rectangle for the canvas's scale and offset.
3. Check the parent clip, scissor and any active transform, then push the canvas rectangle. ClipPush appends to three
   of the game's slices (the clips, the scissor rectangles and the scissor indices) without testing their storage, and
   a full clip or index slice without a change function is the game's fatal error, which never returns. The map draw
   then clips its own parts the same way: up to four, each pushed and popped in turn. So each slice must be coherent
   and have readable slots for every append before Kiln's pop (two clips, two indices, five rectangles). The clips and
   indices may also grow through their change function; the rectangles must have the room, since their list does not
   grow. Both stacks must grow by one. The new scissor index must refer to the appended rectangle, and the
   intersection must have positive area.
4. Call the game's map draw under a structured-exception guard with the scale, world size and fit in a temporary
   view. Kiln's map view, layers and control hooks ignore this call. The map draw pushes one sub-layer at a time onto
   the context's layer slice with the same unchecked append, so Kiln calls it only when that slice has a readable
   slot or a change function.
5. Check the last recorded command at `ui/MapFogLayer`, immediately after the terrain quad. It must belong to
   the terrain layer on this draw list and use this canvas's scissor, terrain shader and a valid material binding.
   The quad can return normally without recording a command. The canvas then waits.
6. Restore the caller's texture, shader, flags and material binding while preserving submitted geometry and draw
   order. If a fault leaves a sub-layer pushed, Kiln checks the context, list, stack depth and saved layer before
   attempting to pop it.
7. Pop only a complete clip and scissor pair on the same draw list, with the same parent scissor index, readable
   transform state and the clip the game reads on top after the pop. Check the depths, restore the rectangle and close
   the scope.
   If the game faults midway through a stack operation, Kiln disables the feature. It cannot unwind an incomplete
   game operation safely.

A recorded command cannot guarantee that every tile has streamed or reached the screen. The game visits its tile
grid for each canvas before culling. The measured renderer has room for 100 tile ids per table.
After the game acquires the grid, Kiln checks both dimensions on its own canvas calls. An unreadable,
empty or oversized grid takes the game's cleanup path and the canvas waits. Clipping a whole world
into a small panel still incurs that traversal for valid grids. Kiln
samples the world size, level-of-detail data and materials once per HUD pass. It checks the whole detail
table with one guarded copy for small tables. Larger tables must fit one readable memory region. It checks the client session again
before each draw. Actual whole-world frame cost remains unmeasured.

The game's map needs its frame context, play data, world size, active window, terrain and fog bindings. The canvas waits without a client
world or on an ineligible screen. A layout pass can open and close a scope without issuing a map draw. A fault in
any of the game's calls turns map canvases off for the process (until the game restarts): the row `map.canvas` goes
off, kiln.log says where, every canvas answers OFF with the reason. Kiln holds no game pointer between frames.

Mods subscribed to the gate function `ui.mapCanvasDraw` see Kiln's canvas draws too (one call per canvas per frame, one per
piece for a round canvas), as they see the map menu's.

## EMF canvases (the contract for the EMF adapter)

EMF v35's `canvas_set` / `canvas_draw` are built on map canvases (not released yet). The adapter is kiln-emf's
(`native/plugins/emf/src/canvas_host.cpp` on the game-free `canvas_model.cpp`; [emf.md](../emf.md#canvases-the-minimap-mod)); Kiln supplies
the producer and this contract. The acceptance fixture, `native/core/tests/ui_map_emf_contract_test.inc`, runs that
adapter itself over the real producer and a fake game UI. (Until the adapter existed the fixture had a test double,
which answered false for a MAP it could not draw. EMF does not, so the contract changed with the adapter.)

**Taken is not drawn.** `canvas_draw` answers true when the mod's drawing is accepted and kept. It says nothing about
the screen: the map may not be there yet, or not at all on this client. False is only for a request that is wrong: an
unknown canvas or another mod's, and both calls on a dedicated server. A refused request changes nothing.

| EMF | kiln.map v5 |
|---|---|
| backend | `header.version >= 4`, `header.size >= KILN_MAP_V5_SIZE` and all four canvas slots present, else nothing of it is called. Without one, or while `canvas_create` / `canvas_update` refuses (`map.canvas` off: `canvas_info(0)` says why), the drawing is still taken (true), everything but the map is drawn, kiln.log has one line, and the map comes by itself when kiln.map can draw it: no new call of the mod is needed |
| one canvas per canvas id that is not hidden and whose drawing has a usable MAP command | one Kiln canvas, named `"EMF <mod>:<id>"`, owned by the calling EMF mod's own `KilnOwner` (since 1.0; kiln-emf's for a mod that has none). The client step makes, changes and ends it, never the mod's call |
| canvas ids | global, as in EMF: an id another mod has is refused. 32 canvases of all mods together |
| `EmfCanvas` x, y, w, h (units of a 1080-high screen, from `corner`) | UI units: `k = UI canvas height / 1080`, the EMF screen is `UI canvas width / k` wide; `TOP_RIGHT`/`BOTTOM_RIGHT`: `x0 = width - x - w`; `BOTTOM_*`: `y0 = 1080 - y - h`; `clip = (x0, y0, w, h) * k` |
| the UI canvas's size | `canvas_width` and `canvas_height` of a canvas that is `DRAWN` now, 1920 x 1080 until there is one; laid out again when it changes. A waiting, hidden or skipped canvas can still report the size of an earlier frame, so its numbers are not used. When kiln.map calls a rectangle `OFF_SCREEN` that the believed size has on the screen (a smaller window), the adapter tries smaller sizes until a canvas is drawn |
| MAP `a[0]`, `a[1]` (world x, z at the canvas centre), `a[2]` (metres per canvas unit, 0.01 to 1000) | `world = (a[0], a[1]) ± (w, h) * a[2] / 2`: the canvas's own aspect, so the contain scale fills it exactly (`units_per_metre = k / a[2]`) |
| `hidden` | `canvas_destroy`; the overlay is not drawn either. The drawing stays and is back when the canvas is shown |
| `canvas_set` again with the same id, a new MAP | `canvas_update` of the same Kiln canvas. One that is refused would show the old place, so the canvas is destroyed and made again |
| `canvas_set(..., NULL)`, or a list with no usable MAP command (an empty list, or NULL commands) | `canvas_destroy` |
| `shape = CIRCLE` | drawn as its rectangle (Kiln clips to rectangles only; the mod paints the corners, as in EMF) |
| other command kinds | Kiln.Ui's overlay; kiln.map is not involved |
| a command list | at most 2048 commands, the rest cut; a command with bad numbers is left out; the last usable MAP wins; the texts and image ids are copied |
| an answer that the handle is unknown | made again; `canvas_destroy` of one is complete |
| a refusal | asked again when the map changes and every five seconds; one mod's trouble never holds up another's map |
| `KILN_ERR_REVOKED` (the mod's owner has retired; kiln.map has dropped its canvases) | the canvas is ended for good, with no log line and no retry. A later `canvas_set` or `canvas_draw` under a new owner makes a new one |
| the client's world stops | every Kiln canvas is destroyed. The mods' canvases and drawings stay, as in EMF (a mod may set them once), and are drawn in the next world |
| the plugin unloads | its Kiln canvases destroyed, later calls refused; the owner's retirement ends whatever is left |

Skipped canvases do not tell the UI canvas's size. Until kiln.map reports it for them, the adapter's search can show a
map at a wrong place for a moment after the window became smaller.

The overlay's side (fog cells, markers, the cut at a round canvas's circle, which canvas's map is on the screen) is the private
service `kiln.emf.canvas` (`canvas_service.h`), tested by `canvas_test.cpp`, `canvas_host_test.cpp` (also under TSan) and
`EmfCanvasesTests.cs`. The markers are the ones the mods here set with `marker_set`: kiln.markers does not tell the
records another peer sent (`marker_send`), so those are not on a minimap.

## Pan limits

`pan_limit(owner, &bounds, &handle)`: from the next frame of the world map on, the map keeps what it shows inside
`bounds` (metres; finite, with an area, no edge beyond 10 000 km). Every live limit acts together: the bounds in force are
their **intersection**. Where the map shows more than the bounds along an axis (zoomed out), the bounds show centred on
that axis. Zoom is not limited.

- `BUFFER_TOO_SMALL`: the new bounds miss the intersection of the limits already set; nothing changes (each limit stays
  as it was).
- A limit lasts for the **client world** it was set in; one set with no world loaded (the main menu) belongs to the next
  world entered, even when the map stays closed throughout that world. On exit it expires, so it cannot refuse a new
  limit in the menu. After expiry, `pan_limit_remove` answers
  `NOT_FOUND` for it.
- `pan_limit_remove(handle)` ends one limit; an owner's retirement ends all of its limits.
- `pan_info(out)` (`KilnMapPanInfo`, 224 bytes): `state` OFF (with `reason`), IDLE (no limit) or ACTIVE; `limits` alive,
  `bounds` in force, `frames` checked and `moves` made.
- `pan_limit_info(handle, out)` (since 1.0; `KilnMapPanLimitInfo`, 48 bytes; `out->size` set by the caller and kept): one
  limit as kiln.map holds it now: its `owner`, its own `bounds` (not the intersection) and `flags`
  (`KILN_MAP_PAN_LIMIT_NEXT_WORLD`: set with no world loaded, it acts from the next world entered). `NOT_FOUND` once it
  ended: removed, its owner retired or retiring, or a world the player left for another (the read drops a past world's
  limits first, as `pan_limit_remove` does). `INVALID_ARGUMENT`: handle 0, `out` NULL or `out->size` below 48.
- `UNAVAILABLE` on a server or with `map.pan_bounds` off; `REVOKED` for a retiring owner; every slot on any thread.

kiln.map links the point in the game's map view update where its own clamp, any zoom glide and the plain path meet, before
the pan and the visible rectangle are computed from the centre (sigdb `ui/MapViewUpdateMerge`). It acts only when that
update was called by the world map menu (checked by the return address, `ui/MapMenuViewUpdateReturn`): the same update
drives the skill tree and other pan-and-zoom views, which are left alone. It keeps the visible rectangle (the shown middle
and the half extents of the frame at the current zoom, with the zoom-about-the-cursor pivot) inside the bounds and moves
the view's centre and its drag base by the same amount, so a drag, the pad, the glide after a drag, a zoom about the
cursor and `Map.CenterOn` all stop at the edges. The focus request still reaches the game once after the current
draw. Its completion reports that the game accepted the focus. The next view update constrains the visible centre,
including during the glide. A failed write turns pan limits off for the process (`map.pan_bounds`
goes off, kiln.log says why).

## Kiln.Map

| Member | Threads | Notes |
|---|---|---|
| `Map.DrawCanvas(MapCanvasView) -> MapCanvas` | any | owned by the calling mod; made also where it can never draw (`Reason` says why) |
| `MapCanvasView(World, Clip, DisplayName)` + `Visible`, `AllScreens`, `Shape` | value | `UnitsPerMetre`, `VisibleWorld`, `ToUi(x, z)`: the producer's projection |
| `MapCanvas.Update(view)`, `Dispose()` | any | `Ready`, `Reason`, `View`, `DisplayName`, `UiCanvasSize`, `IsDisposed`. A rejected update throws and leaves `View` unchanged |
| `Map.CanvasesAvailable`, `CanvasesUnavailableReason` | any | `map.canvas` and kiln.map v5 here |
| `MapCanvasView.Rotation`, `Map.CanvasRotationAvailable` (since 1.0) | value; any | the bearing at the top, degrees (0 north up); not finite throws. `ToUi` and `VisibleWorld` follow it. Where turning is not available a turned canvas answers `MapCanvasStatus.RotationUnavailable` |
| `MapCanvasShape` (`Rectangle`, `Round`), `MapCanvas.RoundPieces` | value | `Shape = MapCanvasShape.Round` sets `KILN_MAP_CANVAS_ROUND` (0.2.0-dev.33.17). An older Kiln refuses the flag: the canvas is made and never draws, and its `Reason` says it needs 0.2.0-dev.33.17 |
| `Map.LimitPan(MapWorldBounds) -> IDisposable` | any | throws `InvalidOperationException` for conflicting bounds or registration failure on an available service. An unavailable service returns an inert limit. Kiln logs the reason at registration and exposes current availability through `PanLimitsUnavailableReason` |
| `Map.PanBounds` | any | the intersection in force, or null |
| `Map.PanLimitOf(limit) -> MapWorldBounds?` (since 1.0) | any | the bounds of a `LimitPan` answer while kiln.map holds it (`pan_limit_info`, asked every time: kiln.map ends a limit on its own with a world change); whoever holds the answer reads it. Null once it ended (disposed, its mod unloaded, another world), for an inert limit or anything else, with a kiln-core older than 1.0, and for a late call (code of a mod that already unloaded), which never throws |
| `Map.PanLimitsAvailable`, `PanLimitsUnavailableReason` | any | `map.pan_bounds` and kiln.map v5 here |

A mod's unload disposes its canvases and limits. On a worker thread the owner is found as every any-thread API finds
its calling mod ([which mod a call belongs to](../modding/tasks.md#which-mod-an-any-thread-call-belongs-to): the calling
code's mod load context, then the mod code above a framework frame, then the mod whose callback started the thread, task
or timer). Without an identifiable mod, Kiln logs the call once, a canvas explains that it has no owner and an available
pan service refuses registration. The native table copies the request on the calling thread. Only the game's UI thread
opens a HUD scope or changes the map centre.

## Capabilities

| Row | Kind | Off when |
|---|---|---|
| `map.canvas` | sigdb feature, class 4 (writes a node rectangle of Kiln's own scope for the length of its draw; draws through the game's UI) | a server; the client build is not qualified; a fault (for the process) |
| `map.canvas_rotation` (since 1.0) | sigdb feature, class 4 (changes a map quad's rectangle and angle inside Kiln's own canvas draw) | `map.canvas` is off; the client build is not qualified for the turn; a link did not go in |
| `map.pan_bounds` | sigdb feature, class 4 (steers the map menu's view centre) | a server; the client build is not qualified; a failed write (for the process) |

The features require world lifecycle tracking. The client world's start and stop events publish its session number
and live state together. A hosted server's events do not change this state. If the event subscription or lifecycle
tracking is unavailable, both features stay off.

Rows and citations: `sigdb/capabilities/map.json`.

## Evidence and qualification

`map.canvas` and `map.pan_bounds` are qualified **static** on clients 27234833 and 27410447, and so is
`map.canvas_rotation` (`level: static`): every pattern resolves once,
each constant is read from the exe, and `native/core/tests/map_canvas_pan_sigdb_test.py` proves the sites from the exe
file (read, never run): the HUD link precedes the shared root close and both full-screen branches bypass its bytes; the clip push and pop are the game's clip stack on the same depth, and the push appends to slices with a capacity
and change function (a full fixed slice ends in the game's fatal error); the map draw's own parts each push and pop one
clip, and it pushes and pops one sub-layer at a time on the same context; the scope open increments the top window
entry's count without checking the depth; the map draw reads its
view block only at the scale and the fit (its sub-layer callee only at the scale); the fit base is 2048; the view update
keeps its view in one register for its whole body, its frame size gives the return address's place, the merge window has
no branch target and nothing position-dependent, and the map menu's return follows its call of the update. For the
turn it proves that the link sits where both arms have stored angle 0 and a copy of the rectangle, that the quad builder
reads that angle and turns about the rectangle's centre, that the terrain and the fog quad both go through it, and that
the edge art's function returns at once on the answer Kiln gives. On other
client builds the features are off (not qualified). Host tests: `native/core/tests/ui_map_canvas_test.inc` (fake game
UI: draws, passes, readiness, faults at each call, owners, two canvases, worlds, the clamp; round canvases: the pieces'
cover and edges, one push/draw/pop per piece, the same projection, a fault mid-outline; the frame's draw limit: the
last canvas that does not fit, eight round canvases with room for seven, one rectangle past it, the game's share, mixed
shapes, two mods, the hold) and the EMF fixture above;
`managed/tests/Kiln.Map.Tests/MapCanvasTests.cs`, `MapPanTests.cs`.

**Seen on a real client** (Maskinen, one machine, kiln#387): a round canvas draws round with its stepped rim, and the
costs above. On 0.2.0-dev.33.26 (kiln#329) a mod's 420 px round minimap was measured in two 25 s passes over the same
route: 12.79 ms a frame on average with Kiln's canvas, 12.74 ms with the mod's own map drawing, and no frame over 33.3 ms in
either. The frame's draw limit as kept here is not yet seen in a game.

**Not yet seen on a real client.** Still to observe: a canvas on the HUD (terrain, streamed tiles, fog, order over the HUD
widgets, the clip), HUD-hidden and photo modes, the other two paths that close the same frame, small scales (fog and
level of detail), host and joined-world exits; the pan clamp's feel at the edges with mouse, pad, glide and zoom about the
cursor, the in-game menu's map tab, and cursor hit tests at the edges.

## Not covered

No minimap widget, smooth (anti-aliased) round edge, marker icons or player arrow on a canvas, route planner, new map art or map
texture (a mod draws its own overlay). Kiln's map layers are not drawn on canvases. A canvas draws on the play HUD's UI
pass only.

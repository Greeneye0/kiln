# kiln.map v5 / Kiln.Map: map canvases and pan limits

Since 0.2.0-dev.33.3 ([#142](https://github.com/frostdev-ops/kiln/issues/142),
[#215](https://github.com/frostdev-ops/kiln/issues/215)). Two building blocks on the game's world map, on a game client
(hosted or joined world alike):

- **Map canvases**: the game's own map, drawn by the game's own map renderer into a rectangle of the in-game HUD a mod
  names (a minimap), north up. kiln.map draws it on the play HUD without a mod draw callback.
- **Pan limits**: the world map (the M map and the in-game menu's map tab) keeps what it shows inside the bounds the
  mods set, whatever moves it. Zoom is not limited.

Kiln provides the framework for map mods: players see nothing new until they run a mod that uses it. The rest of the map
API (view, clicks, menu, control, fog, layers) is [map.md](map.md); the mod guide is
[modding/map-views-and-pan.md](../modding/map-views-and-pan.md).

| Part | Where | What |
|---|---|---|
| `kiln.map` v5 | the same table's tail (`native/core/abi/services/kiln_map.h` "v5"; `KILN_MAP_V5_SIZE` 216, the version stays 4) | `canvas_create`, `canvas_update`, `canvas_destroy`, `canvas_info`, `pan_limit`, `pan_limit_remove`, `pan_info` |
| the producer | `native/core/src/services/ui_map_canvas.cpp`, `ui_map_pan.cpp`, `ui_map_canvas_core.h` (the pure parts) | the HUD close link, the map view update link |
| sigdb | `sigdb/symbols/client.d/map-canvas.json` (feature `map.canvas`), `map-pan.json` (`map.pan_bounds`) | qualified static for client 27234833 |
| `Kiln.Map` | `managed/services/Kiln.Map/MapCanvas.cs`, `MapPan.cs`, `MapCanvasNative.cs` | `Map.DrawCanvas`, `MapCanvasView`, `MapCanvas`, `Map.LimitPan`, `Map.PanBounds` |

A caller checks `header.size >= KILN_MAP_V5_SIZE` before it reads a v5 slot (an older kiln-core's table is shorter).

## Map canvases

### The ABI

`canvas_create(owner, desc, &handle)` copies a `KilnMapCanvasDesc` (80 bytes):

| Field | Means |
|---|---|
| `flags` | `KILN_MAP_CANVAS_HIDDEN` (kept, not drawn); `KILN_MAP_CANVAS_ALL_SCREENS` (also while a game screen is open over the HUD: inventory, map, menus; default: the plain in-game HUD only) |
| `display_name` | UTF-8, not empty, no NUL; up to 127 bytes kept (cut on a character boundary) |
| `world` | the world to show, metres (x east, z north): finite, max > min, no edge beyond 10 000 km |
| `clip_x`, `clip_y`, `clip_width`, `clip_height` | where on the HUD: the game's UI units (the units of `KilnMapView`'s `clip_*`), top-left corner and size. Each component must be within ±1,000,000, with positive width, height and finite positive float scale |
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
| `KILN_MAP_CANVAS_WAITING` | will draw once the game shows the play HUD: no world, another screen, the map not ready, not a draw pass |
| `KILN_MAP_CANVAS_SKIPPED` | hidden by its flags, or its rectangle lies outside the UI canvas |
| `KILN_MAP_CANVAS_OFF` | will not draw: `reason` says why (feature off, a fault, a server) |

`why` names the last frame's reason (`KILN_MAP_CANVAS_WHY_*`) and `reason` says it in words ("" when drawn). A layout
pass preserves a draw from the same frame only. A frame without the play HUD clears readiness. Canvas 0 is the
service: `state` OFF with its reason, or WAITING/DRAWN; `canvases` alive (every owner) and `draws` in total.

Return codes: `INVALID_ARGUMENT` for owner 0, a missing desc or handle, a short desc, an empty name, unknown flags,
bounds or a rectangle that break the rules above. `UNAVAILABLE` on a server or when `map.canvas` is off for the process
(`canvas_info(0)` says why). `REVOKED` for an owner that is retiring. `NOT_FOUND` for an unknown or destroyed canvas. Every
slot works on any thread.

### What a canvas shows

The game's map renderer draws its terrain and the explored-map fog as the game's map shows them. A canvas does **not**
show the game's marker icons, the player's arrow, Kiln's map layers or Kiln markers: a mod draws its own over the canvas
(Kiln.Ui), projected with the same rule (`MapCanvasView.ToUi`). The view is north up and rectangular; Kiln does not claim
rotation or a circular mask from this call.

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
   and have readable slots for every append before Kiln's pop (two clips, two indices, five rectangles), or a change
   function. Both stacks must grow by one. The new scissor index must refer to the appended rectangle, and the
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

Mods subscribed to the gate function `ui.mapCanvasDraw` see Kiln's canvas draws too (one call per canvas per frame), as
they see the map menu's.

## EMF canvases (the contract for the EMF adapter)

EMF v35's `canvas_set` / `canvas_draw` (the last two EMF functions Kiln reports as unsupported) can be built on map
canvases. The adapter is kiln-emf's (`native/plugins/emf/src/canvas_host.cpp`; [emf.md](../emf.md#canvases-the-minimap-mod)); Kiln supplies the
producer and this contract. The acceptance fixture is `native/core/tests/ui_map_emf_contract_test.inc`: a **test
double** of the adapter on EMF's own public types (`emf_api.h`, read only) that runs against the real producer over a
fake game UI. The real adapter passes when it behaves as the double:

| EMF | kiln.map v5 |
|---|---|
| backend | `header.version >= 4`, `header.size >= KILN_MAP_V5_SIZE` and all four canvas slots present (else no call); a drawing with a MAP command answers false (unsupported) without v5 or when `canvas_create` / `canvas_update` answers `UNAVAILABLE` (`map.canvas` off: `canvas_info(0)` says why) |
| one canvas per (EMF mod, canvas id) whose drawing has a usable MAP command | one Kiln canvas, owned by the EMF plugin's own `KilnOwner`; name e.g. `"EMF <mod>:<id>"` |
| `EmfCanvas` x, y, w, h (units of a 1080-high screen, from `corner`) | UI units: `k = UI canvas height / 1080`, the EMF screen is `UI canvas width / k` wide; `TOP_RIGHT`/`BOTTOM_RIGHT`: `x0 = width - x - w`; `BOTTOM_*`: `y0 = 1080 - y - h`; `clip = (x0, y0, w, h) * k` |
| the UI canvas's size | Use finite positive `canvas_width` and `canvas_height` from a complete, currently `DRAWN` reply. Recompute placement on resize. A waiting or hidden panel can still report dimensions from a previous frame or world. The fixture defaults to 1920 x 1080 without a live sample. |
| MAP `a[0]`, `a[1]` (world x, z at the canvas centre), `a[2]` (metres per canvas unit, > 0) | `world = (a[0], a[1]) ± (w, h) * a[2] / 2`: the canvas's own aspect, so the contain scale fills it exactly (`units_per_metre = k / a[2]`) |
| `hidden` | Set `KILN_MAP_CANVAS_HIDDEN` and hide the overlay as well. Synchronize both with EMF marker visibility on the map, in menus and at the console. |
| `canvas_set` again with the same id | `canvas_update` of the same Kiln canvas |
| `canvas_set(..., NULL)`, or a `canvas_draw` list with no usable MAP command | `canvas_destroy` |
| `shape = CIRCLE` | drawn as its rectangle (Kiln clips to rectangles only; EMF paints the corners itself) |
| other command kinds | EMF's own overlay; Kiln is not involved |
| an EMF mod unloaded | its Kiln canvases destroyed; the plugin's owner retiring ends every canvas it made |
| invalid id or rectangle, more than 32 distinct ids per mod, missing handle or refused producer change | return false and keep the last accepted snapshot. A destroy that reports an already missing handle is complete |
| command replacement | copy up to 2048 commands, skipping bad numbers. The last usable MAP wins. Preserve overlay order and copy UTF-8 text and image references for the full snapshot lifetime |
| client world exit | destroy all producer handles and drop all EMF snapshots before the next world |

The fixture exercises a test table, copied command values and point-inclusion examples. It copies image ids.
The adapter must serialize replacement and retirement across threads and publish a consistent copy for drawing.
The fixture drives these changes sequentially.
The adapter must retain the actual image resources until the snapshot is retired. The shipping plugin still returns unsupported for
both canvas calls. Its overlay must mask FOG and MARKERS to the inscribed circle on a circular panel, including
geometry crossing the edge. MAP and ordinary shapes can paint the corners. A rectangular scissor alone cannot do this.

MARKERS needs a copied snapshot of effective client markers for the current world, after recipient selection,
suppression, visibility and entity tracking. Include only `EMF_MARKER_MINIMAP` (stored as
`KILN_MARKER_APPEAR_MINIMAP`). The game's `map_markers` list cannot supply this snapshot. The marker service still
needs to expose it. Use the current world's fog samples and the drawn canvas's live world size. Project each command
using its own centre and metres per unit, with +Z up. Keep overlay and MAP availability separate. Lua forwarding,
effective markers, circular rendering and the production table still need adapter tests.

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
| `MapCanvasView(World, Clip, DisplayName)` + `Visible`, `AllScreens` | value | `UnitsPerMetre`, `VisibleWorld`, `ToUi(x, z)`: the producer's projection |
| `MapCanvas.Update(view)`, `Dispose()` | any | `Ready`, `Reason`, `View`, `DisplayName`, `UiCanvasSize`, `IsDisposed`. A rejected update throws and leaves `View` unchanged |
| `Map.CanvasesAvailable`, `CanvasesUnavailableReason` | any | `map.canvas` and kiln.map v5 here |
| `Map.LimitPan(MapWorldBounds) -> IDisposable` | any | throws `InvalidOperationException` for conflicting bounds or registration failure on an available service. An unavailable service returns an inert limit. Kiln logs the reason at registration and exposes current availability through `PanLimitsUnavailableReason` |
| `Map.PanBounds` | any | the intersection in force, or null |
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
| `map.pan_bounds` | sigdb feature, class 4 (steers the map menu's view centre) | a server; the client build is not qualified; a failed write (for the process) |

Both features require world lifecycle tracking. The client world's start and stop events publish its session number
and live state together. A hosted server's events do not change this state. If the event subscription or lifecycle
tracking is unavailable, both features stay off.

Rows and citations: `sigdb/capabilities/map.json`.

## Evidence and qualification

Both features are qualified **static** on client 27234833 only (`level: static`, one exe): every pattern resolves once,
each constant is read from the exe, and `native/core/tests/map_canvas_pan_sigdb_test.py` proves the sites from the exe
file (read, never run): the HUD link precedes the shared root close and both full-screen branches bypass its bytes; the clip push and pop are the game's clip stack on the same depth, and the push appends to slices with a capacity
and change function (a full fixed slice ends in the game's fatal error); the map draw's own parts each push and pop one
clip, and it pushes and pops one sub-layer at a time on the same context; the scope open increments the top window
entry's count without checking the depth; the map draw reads its
view block only at the scale and the fit (its sub-layer callee only at the scale); the fit base is 2048; the view update
keeps its view in one register for its whole body, its frame size gives the return address's place, the merge window has
no branch target and nothing position-dependent, and the map menu's return follows its call of the update. On other
client builds both features are off (not qualified). Host tests: `native/core/tests/ui_map_canvas_test.inc` (fake game
UI: draws, passes, readiness, faults at each call, owners, two canvases, worlds, the clamp) and the EMF fixture above;
`managed/tests/Kiln.Map.Tests/MapCanvasTests.cs`, `MapPanTests.cs`.

**Not yet seen on a real client.** Still to observe: a canvas on the HUD (terrain, streamed tiles, fog, order over the HUD
widgets, the clip), HUD-hidden and photo modes, the other two paths that close the same frame, small scales (fog and
level of detail), host and joined-world exits; the pan clamp's feel at the edges with mouse, pad, glide and zoom about the
cursor, the in-game menu's map tab, and cursor hit tests at the edges.

## Not covered

No minimap widget, rotation, circular mask, marker icons or player arrow on a canvas, route planner, new map art or map
texture (a mod draws its own overlay). Kiln's map layers are not drawn on canvases. A canvas draws on the play HUD's UI
pass only.

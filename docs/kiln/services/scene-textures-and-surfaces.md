# Scene textures and surfaces: world captures and depth-tested surfaces (since 0.2.0-dev.33.3)

Client only. These features complement [render textures](render-textures.md).

- **World capture.** `RenderTexture.CaptureWorld` / `CaptureWorldEvery` fill a render texture with the picture of the
  world *before* the game's HUD and before Kiln's overlay: no hotbar, no compass, no mod windows. The presented capture
  (`Capture` / `CaptureEvery`, since 0.2.0-dev.32.14) is unchanged and still copies the whole presented frame.
- **Scene surfaces.** `Render.DrawSurface` draws a render texture on a rectangle in the world that is tested against the
  game's scene depth, so terrain, walls and characters in front of it cover it. `Render.OverrideSurface` lets any mod
  edit the typed pass (tint, depth mode, texture coordinates, order) of every surface before Kiln hands it to the overlay.

- **Owned models (since 1.0).** [Render.DrawMesh](../modding/scene-textures-and-surfaces.md) places indexed
  triangles in the game frame. Each instance owns its own RGBA8 or PNG picture. Replacing it with
  `SceneMesh.Update` leaves other instances and game materials alone. Choose an
  early stage for wall occlusion or opaque depth and motion. A separate
  [material](#mesh-materials-since-10) can animate UVs and colour or project light.
- **Pictures of the world on a model (since 1.0).** `SceneMesh.SetTexture` shows a render texture's world capture on such a
  model, drawn by the game's own passes. See [Kept pictures](#kept-pictures-since-10).
- **Another viewpoint in a texture (since 1.0).** `Render.CreateView` has the game's own renderer draw a second place into a
  render texture ([render.md](../render.md#a-second-view-of-the-world-since-10)).

One more ask of the same request (REQUESTS.md line 326) is **held** in this build: a texture bound to one game model
instance's material slot (`render.model_texture`). No public API, row or switch exists for it; see [Held](#held).

| Layer | Where |
|---|---|
| C# | `managed/services/Kiln.Ui/RenderTexture.cs` (`CaptureWorld`, `CaptureWorldEvery`, `WorldCapture`, `RenderTextureReason.NoWorldSource`, `Render.WorldCaptureAvailable`), `SceneSurface.cs` (`SceneSurface`, `SurfaceDraw`, `SurfaceDrawState`/`Reason`/`Outcome`, `SceneSurfaceStats`, `Render.DrawSurface`, `Render.OverrideSurface`, `Render.SurfaceStats`), `SurfacePass.cs` (`SurfacePass`), `RenderNative.cs` (table mirror) |
| C table | `native/core/abi/services/kiln_render.h`: `KILN_RENDER_CAPTURE_WORLD` (texture_capture flag), reason `KILN_RENDER_TEXTURE_NO_WORLD_SOURCE` (15), info flag `KILN_RENDER_TEXTURE_WORLD_CAPTURE`; `surface_create`, `surface_info`, `surface_release`, `surface_clear`, `surface_status` appended at offset 312 (table 352 bytes, version stays 9) |
| Native | `native/services/ui/render_texture.cpp` (world capture slots and copy), `faces_depth.cpp` (the upscaler-pass tap, shared with world faces), `scene_surface_core.h` (validation, records, ownership, per-frame plan; no Vulkan), `scene_surface.cpp` (pipeline, depth and texture sets, draw), `vk.cpp` (frame order), `render.cpp` (table, overlay demand) |
| Shaders | `native/services/ui/shaders/scene_surface.vert`, `scene_surface.frag` (an SDR fragment variant and an HDR one built with `KILN_HDR_OUTPUT`, its output mode a specialization constant), and the world capture's `scene_capture.comp`, compiled by `gen_scene.sh` into `scene_spv.h` |
| Capabilities | `render.capture_world`, `render.surface_pass`, `render.surface_depth` (`sigdb/capabilities/ui.json`); symbols `sigdb/symbols/client.d/scene-capture.json` |
| Tests | `native/services/ui/tests/scene_test.sh` (wiring scan + `scene_surface_test.cpp`), `render_texture_test.sh`, `faces_depth_gate_test.sh`; `managed/tests/Kiln.Ui.Tests/SceneSurfaceTests.cs`, `RenderTextureTests.cs`; `managed/tests/Kiln.TestKit.Tests/SceneSurfaceKitTests.cs` |

## Capabilities

| Row | Side | Available when | Otherwise |
|---|---|---|---|
| `render.capture_world` | client | sigdb knows this game build's upscaler-pass colour input (the row `requires` `ui.render_texture` and `ui.world_faces.depth`; the tap's links go in at the first world capture) | unavailable with the reason; the service turns it off for the session when the colour's layout check, a link or the tap fails. A frame without the upscaler's pass (main menu, loading screens, an anti-aliasing path that does not upscale) refuses the capture with `NoWorldSource` |
| `render.scene_picture` | client | `render.capture_world`, `ui.native_images` and the game's own declaration of a compute output are known on this build | a mesh cannot show a render texture (`mesh_texture` says why); every other use of a world capture stays |
| `render.work_time` | client | the game's time stamps are known on this build (`requires` `render.gpu_frames`) | `Render.ReadFrameCost` has Kiln's processor time alone |
| `render.second_view` | client | the game's code that makes, steps, draws and ends a view of the world is known on this build (`requires` `render.scene_views`, `render.frame_stages`, `render.terrain_region`) | `Render.CreateView` gives a view that has ended and says why |
| `render.view_target` | client | `ui.native_images` and the description of the game's scene depth are known on this build | internal: Kiln has no colour and depth image to draw a second view into |
| `render.surface_pass` | client | Kiln's overlay draws with Vulkan on the game's device | pending until then; unavailable (dedicated server, overlay off) with the reason |
| `render.surface_depth` | client | `render.surface_pass` and the scene depth world faces read (`ui.world_faces.depth`) | Tested surfaces are not drawn (`NoDepth`); TestedOrPlain ones draw untested |

The overlay shader slot and the vanilla material override remain
[held](#held). For user geometry, `SceneMesh.SetMaterial` supplies a pair of
cooked stages through the render table. Its status is local to the model.

Hosted worlds work like any client: a host's game client draws its own surfaces and captures its own frame. Nothing here
runs on a server, touches the server world, replicates, or changes what the server streams or makes relevant.

## Terrain regions (since 1.0)

[Render.WatchTerrain](../modding/scene-textures-and-surfaces.md#read-a-patch-of-terrain-since-10)
uses the entries at bytes 544 and 552 of `kiln.render` v9. Check for at least 560 bytes and both
function pointers. On an older host the managed watch explains the missing
observer. Dedicated servers have no terrain renderer.

1. Set `KilnTerrainRequest.size`, two finite increasing corners in metres,
   a positive byte capacity and `refresh` (0 or 1). Call `terrain_watch`
   with handle zero to create a watch or its current handle to replace the
   request. Each successful call starts a fresh revision. Large boxes warn
   above the 24 metre fixture size. A refused update preserves the old watch.
2. Set `KilnTerrainSnapshot.size`. Call `terrain_read` with no data buffer
   for status and length. Supply a buffer to get a consistent copy. Retry
   `KILN_ERR_BUFFER_TOO_SMALL` with the watch's capacity if more grids arrived.
   Walk `chunks` records within `bytes`. Each starts with `KilnTerrainChunk`,
   then the product of the three extents in 16-bit samples, then padding to
   eight bytes. The first coordinates are in half-metre cells, including
   negative coordinates. X varies fastest. Ages are milliseconds at copy time.
3. Pass a null snapshot to release the watch. World exit and owner retirement
   also release it. The last release stops observation and drops both links.

`render.terrain_region` observes the named worker read and the mesher's process
call. Only a successful level-six read from the identified primary source can
publish a grid. A replacement at the same origin supersedes stale data, even
when the new grid no longer fits. Malformed data, failed reads and full buffers
are counted per revision. Coarser levels, other sources and distant grids are
ignored. The worker copies into reserved storage and calls no managed code.

`render.terrain_refresh` additionally checks the process target, the boxed,
unbounded and recursive mark calls, the root array and its stride. After the
original process call, under the game's mesher lock, the renderer asks the game
to revisit intersecting nodes once per revision. Missing layout evidence leaves
the watch passive. The work grows with the roots and intersecting subtrees.
There are no terrain edits, save changes or additional drawing hooks. Geometry
uses the same scene mesh path as any other model. The synthetic tests exercise
both known strides. Live frame cost and resulting pixels are unverified.

## Primary frame stages (native, since 1.0)

On a client, `stages_watch` requests a mask of places in the player's own world view.
Only the requested links are shared. The last release removes them. Registration
works in the middle of a world because each view is compared with the current
client's scene, world, view state and device. A cached read takes no game sample.
The picture can still be missing while the world loads.

| Mask in `kiln_render.h` | What was observed |
|---|---|
| `KILN_RENDER_BEFORE_WATER` | The last pass before water shading |
| `KILN_RENDER_BEFORE_EFFECTS` | At least one of three effect calls for this view |
| `KILN_RENDER_BEFORE_GLOW` | The glow preparation call with this view's post object and colour |
| `KILN_RENDER_BEFORE_AA` | The scene colour at the entrance to the anti-aliasing recorder |
| `KILN_RENDER_AFTER_SCENE` | The recorder returned through the game link and the scene's output selector picked a valid colour handle |

The native v9 table appends `stages_watch` and `stages_read` at 496 and 504.
Test the length and both pointers. Use the same owner for every call. The frame
number is the GPU clock's `next` during recording. A nonzero number means the view
reported a draw. It says nothing about GPU completion. Compare `requested` with
`supported` for missing build support and `available` for skipped stages.
`reason` and `detail` describe the first gap. When upscaling is off, the final
colour is the scene input. A replacement that bypasses the recorder has no
verified final colour. The watch ends on release or owner retirement. A new
world invalidates the sample and leaves the watch waiting for the next view.
No command is added by a watch. Checks so far use archived clients and host
frames. A 33.x server needs no update. A 33.x client lacks this table extension.

## Local photos (since 1.0)

`texture_photo` appends one function at byte 536 of kiln.render v9. Check the
pointer and a table size of at least 544 bytes. Pass the texture owner's ID,
its texture handle, a `KilnRenderCapture` with the area and optional READBACK,
and a sized `KilnRenderPhoto`. Read with a null request and cancel with STOP.
Check the returned state for a conflict or an unavailable client. Older tables
lack this call.

Only one photo uses the primary frame at once. `photo.cpp` wraps
`render.hideThreshold` and `players.equipmentVisibility` after their original
answers and uses the game's local player filter. It never changes gameplay
Invisible, inventory, the camera or replication. Normal answers resume on
release. The game applies those answers on its next visibility update.
The primary view wrapper excludes regular mesh draws. Its matched upscaler
pass carries the photo generation and recording frame through the command executor.
A delayed command can copy only while its original run of ready frames continues.
If the area or hide evidence lapses, the next run needs its own command.
An abandoned copy cannot replace the previous image or
its readback. Publication needs a submitted overlay frame.

The [mod example](../modding/scene-textures-and-surfaces.md#take-a-photo-without-your-character-since-10)
explains the visible hide and settling times. A three-second timer ends the
request even without another frame. A world change, unload or device loss
also ends the request and the usual texture lifetime rules still apply.
These controls are local to the client, including a host. No protocol or
save data changes. In-game visibility and ordering still need verification.

### Camera photos (since 1.0)

For [a photo at an applied camera revision](../modding/scene-textures-and-surfaces.md#take-a-photo-with-your-camera-settings-since-10),
check for at least 568 bytes and a non-null `camera_photo` at byte 560.
Pass the texture owner, handle, a sized `KilnCameraPhotoRequest` and a
sized `KilnCameraPhoto`. Set the lease, player, session and revision from
the successful local camera result. Size the nested capture and set
`hide_local` to 1 for the visibility checks above, or 0 to skip both hide
links and all equipment queries. Read with a null request. To cancel, set
STOP in the nested capture and pass the admitted generation.

The photo follows the player's primary view. It reads the selected camera
and checks the perspective, the matching pre-HUD colour and the completed
camera frame. A command can copy only its own draw. Publication waits for
both the completed draw and the copy, the game's graphics submission and a
later submitted overlay frame. A changed revision stops the request. The
previous image and its stamp remain available until a successful replacement
or the texture ends. A missing camera link leaves ordinary photos available.

## World capture

`CaptureWorld(area, readBack)` queues one copy; `CaptureWorldEvery(interval, area, readBack)` repeats it (16 ms to one
hour) until `StopCapturing`, another request or the texture's end. Both return `None` when queued, else the refusal.

- **Source.** The colour input of the game's upscaler pass (FSR or DLSS), the same pass whose depth world faces read.
  Kiln's command is recorded in that pass's own chunk of the frame, after the scene and before the HUD. One tap serves
  both consumers.
- **Format.** Kiln's own 8-bit sRGB RGBA whatever the swapchain is; HDR output converts when the overlay draws it.
  Read-back gives the same 8-bit sRGB RGBA as a presented capture.
- **Publication.** A copy recorded at present K is published at the overlay frame of present K+1 at the earliest, once
  submitted (a frame goes in for it even when the overlay has nothing else to draw); the pixels are ready when that
  submission completes. `WorldCapture` says the picture the texture holds now is a world capture: while a world capture
  waits it keeps describing the earlier picture, so `Ready` with `WorldCapture` never means a picture with the HUD.
- **Switching.** A texture holding a presented picture keeps showing it (and reading it back) until the first world
  copy replaces it; a world capture refused or stopped before that leaves the presented picture as it was.
- **Refusal.** A world capture due for 2 s that was never copied (no upscaler pass at all) is refused `NoWorldSource`;
  so is any pending one when the frame has no source. A repeat ends then too (it never falls back to copying the
  presented frame, HUD and all): `Repeating` turns false, the picture already in the texture stays, and the mod asks
  again when it wants to.
- **No feedback.** World captures copy the upscaler input, before Kiln's overlay draws. A surface showing a capture is
  never in its own picture.

## Scene surfaces

```text
record SceneSurface(WorldPosition Center, Vector3 Right, Vector3 Up, float Width, float Height,
    RenderTexture Texture, string DisplayName)
record SurfacePass(Color Tint, WorldFaceDepth Depth, Vector4 UvTransform, string DisplayName)
    float DepthBias = 0.02f                 // metres a part may lie behind the scene and still show, 0..1000
    float DepthBiasPerMetre = 0.001f        // plus this share of its distance, 0..1
    int Priority                            // order among surfaces: higher later (on top), then creation
    bool Hidden                             // kept, not drawn
    RenderTexture? LightFrom                // optional full-view world capture with read-back (1.0)
    float LightGain = 1                     // 1..16: what LightFrom's estimate is multiplied by, the wall's colour out (1.0)
SurfacePass.Default                         // White, Tested, (1, 1, 0, 0), "Surface pass"
Render.DrawSurface(SceneSurface, SurfacePass) -> SurfaceDraw      // never null
Render.OverrideSurface(Func<SceneSurface, SurfacePass, SurfacePass>) -> IDisposable
SurfaceDraw: State, Reason, LastFrame, DepthTested, Frame, Detail, Surface, Pass, EffectivePass, Brightness,
    Update(SceneSurface, SurfacePass) -> SurfaceDrawReason, Dispose()
Render.SurfacesAvailable, SurfaceDepthAvailable, SurfaceStats
```

**Geometry.** The rectangle is centred on `Center`, `Width` along `Right` and `Height` along `Up` (both normalized; they
must not be parallel). Texture (0, 0) is the corner `Center - Right x Width/2 + Up x Height/2`: the top left when Right
points right and Up points up as you look at it. A far surface reads the mipmaps of a picture a mod set (since 0.2.0-dev.33.42,
[render-textures.md](render-textures.md#a-mods-own-picture-since-020-dev3342)); a capture has none. `UvTransform` maps a corner's 0..1 position as `uv * (X, Y) + (Z, W)`;
outside 0..1 the edge texels continue. The surface is two-sided and unlit: the texel times `Tint` (alpha included),
blended over the scene. On an HDR display a picture already in the display's encoding (a presented capture of that
swapchain) is tinted in that encoding. A white tint leaves the picture as captured by default.

**Wall brightness (since 1.0).** Set `SurfacePass.LightFrom` to a full-view `CaptureWorldEvery` texture with
`readBack: true`. One small texture can serve many draws. At each copy Kiln saves the picture's projected
corners. Once the copy is ready it averages the linear luminance at an 8 × 8 grid of visible sample positions,
encodes that as sRGB and multiplies the RGB tint. Alpha stays the same. The original pass and texture stay intact.
`SurfaceDraw.Brightness` reads the last multiplier from 0 to 1. Null means the original tint was used.
`LightGain` (1 to 16) multiplies the estimate; each colour of tint x gain x estimate stays at most 1. `Update` goes on with
the estimate it had while `LightFrom` is the same texture.

The measurement includes the colour of the wall, objects in front and any light already in the pre-HUD picture.
It cannot change a model's material or give a picture its own shadows. Only a capture taken while the surface
is drawn can supply a reading. Leave several frames between copies for read-back. The previous reading stays
while the next one is pending. Stopping repeats keeps the last picture. Disposing the source removes the effect.
The capture and surfaces end with their owners or world. No placeholder slots or saved changes are needed.
Older clients keep their original tint regardless of server version. See the [example](../modding/scene-textures-and-surfaces.md#dim-a-picture-with-the-wall-since-10).

**Depth.** `Tested`: a texel covered by the scene (`surface depth > scene depth + DepthBias + DepthBiasPerMetre x surface
depth`) is hidden; in a frame without the scene depth the whole surface is omitted (`LastFrame = NoDepth`).
`TestedOrPlain`: tested when the frame has depth, else drawn untested. `Plain`: never tested. The depth is the one world
faces read (reverse Z, the camera's near and far planes, carrying the frame's sub-pixel render jitter); the sky covers
nothing. Along foreground silhouettes the shader compensates the frame's jitter and weighs a 4x4 texel neighbourhood
(extrapolating the surface's own depth to each texel) as a share of alpha, so foreground edges crossing a surface should
be much steadier from frame to frame while keeping fully free and fully covered pixels unchanged (not yet seen in a real
game).

**Drawing cost.** Each depth-tested pixel uses four depth gathers. At 3840×2160, drawing 256 labels of 128×32 pixels
took about 0.03 to 0.04 ms on an RTX 3080 Ti and 1.46 ms on the integrated graphics of a Ryzen 7 7800X3D. A single
full-screen picture took about 0.21 and 10.85 ms respectively. These are headless draw times with one white texture
and half-resolution depth, after subtracting an empty pass. They exclude capture, texture updates and the rest of the
game. Limit the total area of tested pictures, counting overlaps.

**Placing on walls and pillars.** To aim a surface at terrain, building blocks or props on the client, use
`Crosshair.TryGet` ([client-crosshair.md](client-crosshair.md); not yet seen in a real game). Unlike
`Queries.RaycastVoxels` (voxels only, authority) and `Build.PropBounds` / `Build.PropColliderBounds` (bounding boxes,
authority), `Crosshair.TryGet`
reads the game's own scene trace including props, returning a point on the flat voxel or physics collider surface rather
than an entity's centre. Because drawn stone and masonry protrude out of that flat surface by their height-map
displacement (typically ~0.1 m) and a single centre ray does not see a pillar or trim crossing the rest of the
rectangle, a surface hung at `Position` with the default `DepthBias` (`0.02f`) can be partly hidden behind raised stones
or relief. Setting `DepthBias` to about `0.15f` clears typical stone displacement today; the drawback is that a player,
creature or object standing closer than that bias in front of the surface is painted over by it.

**Measuring a rectangle (since 1.0).** Call `Render.ProbeSurface(area)` and poll the returned `SurfaceProbe.Read()`
on later frames. Dispose the probe to free the result or cancel. It draws nothing. Only the geometry of `Area`
matters. A 17 × 17 grid covers the proposed rectangle, projected into the game's scene depth at its render resolution.
Kiln accounts for the frame's sub-pixel shift when choosing those samples and fitting the wall to them.
The first reading can take several frames while the depth copy starts. See the [wall example](../modding/scene-textures-and-surfaces.md#hang-a-picture-on-a-rough-wall-since-10).

| SurfaceReading.State | Meaning |
|---|---|
| Pending | Waiting for a frame or for the graphics card to finish. |
| Hit | `Position` is the centre ray's intersection with a fitted plane, `Normal` its unit normal toward the viewer, `Distance` metres from the camera. `Protrusion` measures the highest sample above that plane. `DepthBias` measures how far the proposed picture falls behind the closest obstruction along the view axis, in metres. |
| Miss | Every sample was sky. |
| Unknown | Read `Detail`. The rectangle must fit on screen, have a visible centre and enough distinct samples to fit a plane. A missing camera or depth copy times out after two seconds. |

`Frame` identifies the present sampled. Thin relief can fall between samples. Characters and props count and a
mixed patch can tilt the fitted plane. Only what the depth buffer shows can be measured. Nothing is saved or sent
over the network. The client's version alone matters. A 1.0 client works with a 33.x server. A 33.x client gets
no reading from a newer server. A shorter native table gives `Unknown`. The two C calls at 480 and 488 are
`surface_probe(owner, area, &handle)` and `surface_probe_read(owner, handle, &result)` (NULL result releases).
The mod's end or a client world change clears the readings. A device loss ends pending work with a reason.

**When it draws.** Surfaces draw in Kiln's overlay pass after the game's frame, before world faces and before Kiln's
windows, every overlay frame while live, in `Priority` then creation order. Projection uses the rendered-frame camera
from `camera/VisualFrameReady` (stamped to match the same present as the scene and depth copy; falling back to
`ClientPlayerInput.camera` when unavailable — not yet seen in a real game). A surface whose texture is not Ready
(`NoTexture`), which is behind the camera or wholly off one side of the screen (`OutOfView`), which has no camera this
frame (`NoCamera`, a menu) or is `Hidden` is skipped for that frame and says so in `LastFrame`. `Frame` is the present
count of the last frame that drew it.

**Upscaling and frame generation.** Upscalers (DLSS, FSR) add no camera delay. The game has no built-in frame
generation. Next to external frame-generation injectors (Streamline, OptiScaler), Kiln's overlay defaults to off; if
forced on (`KILN_UI_OVERLAY=1`), an interpolated frame has no `VisualFrameReady` of its own and shows an intermediate
viewpoint, so surfaces on generated frames can be off by up to half a frame. Driver-level frame generation runs on the
already-presented picture after Kiln's overlay is drawn on it.

**Overrides.** Each `OverrideSurface` edit gets the surface and the pass so far and returns the pass to use. Edits apply
in registration order, in managed code on the thread that draws, updates or (un)registers, never in the overlay's frame.
Registering or disposing an override re-submits every live surface; each re-submission replaces the native record in the
same step (`replaces`), so a frame never shows a surface twice or not at all. An edit that throws, returns null, returns a
value out of range is skipped for that surface and logged once (mod and surface named). An edit may
not draw, update or override surfaces itself (`InvalidOperationException`). `EffectivePass` is what was drawn.

**Placement changes.** `Update` registers the surface again with the new placement and pass: the new native record takes
the old one's place in the same step. A moving surface calls `Update` when it moves.

**Ownership and lifetime.** A surface belongs to the mod that drew it; an override to the mod that registered it.
`Dispose` ends a draw at once (`Ended`, `Released`). The mod's unload ends its draws (`OwnerUnloaded`) and removes its
overrides (the other surfaces are re-submitted without them). The native record also ends when the client world it was
made in stops or another starts (`WorldChanged`): menu -> host A -> menu -> join B gives every surface of A `Ended`;
draw again in the new world (the draw's own `Update`, or a new `DrawSurface`; another mod's override change never makes
an ended draw again). Disposing the render texture leaves the draw live but `NoTexture`, also across override changes.
Native keeps up to 256 ended records per owner for `surface_info`; older ones answer `NOT_FOUND`, which the managed side
reads as `Released`.

**Refusals.** Out of range values throw `ArgumentOutOfRangeException` before any native call: a centre beyond 1e9 m, a
non-finite or zero `Right`/`Up`, parallel axes, a size not in (0, 65,536] m, a depth bias out of 0..1000, a per-metre
bias out of 0..1, a texture coordinate beyond 1e6. A null argument throws `ArgumentNullException`, a disposed texture
`ObjectDisposedException`. Where surfaces cannot work at all (a server, the overlay off, an older kiln.render, a texture
without a native image) `DrawSurface` still returns a `SurfaceDraw`, `Unavailable`, whose `Detail` says why.

**Status.** `Render.SurfaceStats` (null without kiln.render's surfaces) has `Available`, `Live`, `Drawn` (last frame),
`DepthLive` and `Frames`, and `Detail` when off.

## C table (kiln.render, appended at 312)

```c
KilnResult surface_create(KilnOwner owner, const KilnRenderSurface* in, KilnHandle* out);     // 128-byte record
KilnResult surface_info(KilnHandle surface, KilnRenderSurfaceInfo* out);                       // 160 bytes
KilnResult surface_release(KilnHandle surface);
KilnResult surface_clear(KilnOwner owner);
KilnResult surface_status(KilnRenderSurfaceStatus* out);                                       // 160 bytes
```

`in->replaces` names a live surface of the same owner that ends `REPLACED` when the new one is made (else
`NOT_FOUND`, and nothing is made). `texture` is a kiln.render texture handle of any owner. A refused create on an
unavailable backend still returns `OK` with an `UNAVAILABLE` record so `surface_info` can say why. Results: `OK`,
`INVALID_ARGUMENT`, `NOT_FOUND`, `REVOKED` (the owner is retiring). Callers probe the members by the header's size and
non-null pointers; the version stays 9.

## Held

| Capability | Ask | Why held | What qualifying needs |
|---|---|---|---|
| `render.surface_shader` | replace the overlay SceneSurface program | the overlay has a different set layout and push block from the game-frame mesh pass | a validated overlay program and pipeline per output format |
| `render.model_texture` | bind a render texture to a material slot of one model instance | a render instance carries no material or texture of its own (group, transparency, dissolve, mask and view mask only); textures come from the model's material table, so an override would mutate shared material data | a per-instance material redirect with generation-pinned images, restoration on LOD, streaming and teardown, and no shared material mutation |

## Remaining real-client observations

- Under FSR and DLSS, foreground edges crossing a `Tested` picture should be much steadier. Check a character or
  lantern against the picture while standing still and walking. Also check a picture close to a slanted wall at a
  grazing angle, and alignment with the `VisualFrameReady` camera during turns, aiming and camera shake. The 4×4
  filter has not yet been seen in a real game.
- Switch to anti-aliasing without an upscaler pass. Once the last usable depth copy expires, `Tested` surfaces should
  disappear (`LastFrame = NoDepth`) and `TestedOrPlain` surfaces should draw untested.
- `Crosshair.TryGet` on world pillars, props and displaced stone walls in a running client.
- Whether a world capture publishes one present after the copy (the copy recorded on the present thread) or two.
- A world capture with the HUD visible on screen showing no HUD pixels.

## Retained meshes in scene colour (since 1.0)

The [mesh example](../modding/scene-textures-and-surfaces.md#draw-your-model-before-the-hud-since-10)
uses the v9 tail at 512 and 520. Check the size through `mesh_read` and both
function pointers. Pass zero to `mesh_draw` for a new handle or the owning
handle for a full replacement. Read with that owner and a sized
`KilnRenderMeshState`. A null result pointer ends the draw. The native vertex
has three position, two UV and four tint floats. Indices are unsigned 32-bit
triangle lists. The caller retains its input buffers.

Kiln borrows a graph image each frame. The CPU projects indexed vertices through
the current view, removes symmetric temporal jitter for completed colour and
checks the mapped range before copying. The pass loads single-sample RGBA16F and
blends premultiplied source over it. It never writes history. The recorder leaves
the game at least 128 handles and 8 MiB beyond another 64 KiB upload. A pressure
failure skips that frame. A graph close releases the last private references
through the game's deferred GPU queue. The overlay and the native UI registry
have no part in this draw.

Set `stage` to one stage bit, or zero for Auto. Depth is off (0), tested (1),
or tested with an opaque write (2). Motion needs a depth test. A move-only
request updates the pose and keeps the same image. Compare requested and
effective stage and depth, half depth, motion and the reason on each read.
Auto takes the first compatible early stage, ending with AA. Choose
completed colour explicitly and turn depth off for that stage. A colour draw consumes
the frame even if a later contribution fails.

Before AA the scene still uses its jittered projection and pre-exposure.
Only a matched primary view, viewport and single-sample image qualify.
Reverse-Z rejects fragments below the sampled value. Opaque writes use a
separate depth attachment pass with greater-or-equal testing. Half depth
needs the original water call to return and a matching second effects call.
Motion uses previous minus current UV. A cut, resize, new model, missing
consecutive pose or a gap of at least 200 ms leaves motion untouched.

A Vulkan test exercised the stock shaders, wall test, motion, depth writes,
ground light and cooked programs on a private image.
The game, visible HUD ordering and upscaler combinations still need observation.

## Kept pictures (since 1.0)

`mesh_texture` (608), `mesh_texture_read` (616) and `work_read` (624) follow `view_room`; check
`header.size` through `work_read`. A render texture that a mesh shows is a **kept picture**: beside Kiln's own copy for the
overlay, each due world capture is copied into an image that belongs to the game's graph. No processor sees the pixels.

- **One picture, one description.** Colour, depth where it is wanted, view and projection, exposure, the game's frame number
  and the size used are published together, as the newest finished picture. A reader never gets this frame's number with
  the last frame's camera. `KilnRenderMeshTexture` carries it.
- **Size used.** The copy uses the image's top left part: texel for texel where the game's picture fits, else the whole side.
  Dynamic resolution and an upscaler change may alter it from one picture to the next without a new image.
- **Order.** In the upscaler's pass Kiln declares the image as a compute shader's output, as the game's FSR 3 branch does with
  its own, flushes, resolves the views, makes sure its executor is linked, and only then adds the command. The game's own
  tracker moves the image to a sampled layout before the mesh. At the start of a frame Kiln publishes the newest recorded
  copy whose frame the game reports complete. A draw later in the copying frame still sees the previous finished picture.
- **Storage.** Models sharing a texture share the finished image. Kiln keeps up to one further slot per frame in flight
  for pending copies. Each slot uses four bytes per pixel for colour and another four if depth is requested, at the
  texture's full size. With two frames in flight a 1024 by 512 picture uses up to 6 MiB for colour or 12 MiB with depth,
  before alignment and the overlay's own images. A busy slot is never overwritten to force a capture.
- **Given up.** A command that never reaches the game's list, a cancelled one, a view that does not resolve, a new device or
  world: the picture is dropped and the one before it stays, or none after a new device or world.
- **Exposure.** The copy clamps linear colour to zero through one and stores sRGB in RGBA8. The mesh can adjust for a change
  in exposure when both values are known. Clipped highlights stay clipped. `AfterScene` keeps the captured exposure.
- **Materials.** A cooked program samples the same binding 0 and gets the used size in the last frame value, so UV zero to one
  is the picture. Depth and motion passes need no program of their own.
- **Second views.** The upscaler pass of another view than the player's never feeds a face, a surface or a texture of the
  player's view. Only a call its owner has checked has its picture taken, for the textures that view feeds, and it needs no
  upscaler.
- **Nothing for nobody.** Without a mesh that shows a texture: no link, no image, no copy and no read of the frame.
- **Camera.** The game writes a frame's matrices when its scene draw ends. Until then a new picture has no camera
  (`has_camera` 0).
- **Files.** `scene_picture_core.h` (the rules, no game call), `scene_picture.cpp`, `faces_depth.cpp` (the pass),
  `render_texture.cpp` (the copy); sigdb `client.d/scene-picture.json`; `managed/services/Kiln.Ui/MeshTexture.cs`. Tests:
  `scene_picture_test.sh`, `faces_depth_gate_test.sh`, `render_texture_test.sh`, `mesh_draw_test.sh`,
  `scene_picture_sigdb_test.py`, `MeshTextureTests.cs`. Not yet seen in a real game.

## Mesh materials (since 1.0)

Check the v9 table size through `mesh_material` at 528 and its pointer. Pass the
mesh owner, handle and a sized `KilnRenderMaterial`. Kind 0 restores stock,
1 projects light and 2 cooks a vertex and a fragment program. A program is
private to this handle. Repeating the same code changes parameters without
invalidating the pipeline. Check `detail` immediately and `mesh_read` later.
For an [example](../modding/scene-textures-and-surfaces.md#project-light-or-animate-a-material)
see the flag animation.

The local-to-world, view and projection matrices produce clip XYZW before the
vertex stage. Locations 0 through 4 contain clip, UV, linear RGBA tint, XYZW
parameters and frame data (exposure, projection elements 10 and 14, reserved).
The vertex stage preserves clip and emits UV and tint plus flat parameters and
frame data. Set 0 has sampled RGBA8 at binding 0 and matching scene depth at
binding 1 only for Test. Both use bounded texel reads. The fragment stage
receives filtered linear colour multiplied by tint. Its only output is
premultiplied RGBA16F over scene colour. It cannot change coverage, read
another image, write storage or emit depth or motion.

Each array has four slots in order. Zero is a no-op. The native numbers match
the managed enums.

| Vertex | UV operation | Fragment | RGB operation |
|---|---|---|---|
| 1 | Add XY | 16 | Multiply by XYZ |
| 2 | Scale by ZW | 17 | Add XYZ |
| 3 | Exchange U and V | 18 | Invert |
| 4 | Flip U | 19 | Linear luminance |
| 5 | Flip V | 20 | Mix toward XYZ by W |
| 6 | Replace with (1 − V, U) | 21 | Cycle to GBR |
| | | 22 | Fade by view depth gap times W, Test only |
| | | 23 | Divide by exposure |

UV clamps to the picture after interpolation. Mix and fade weights saturate
at zero and one. Exposure multiplies final RGB, with one after AA. Ground
light uses empty stages, RGB gain and positive W reach in view Z. It multiplies
the existing scene by one plus the masked, attenuated gain and keeps alpha.
It requires early Test. This effect has no game shadow or material inputs.
Both custom modes require motion and depth writes off because the stock
opaque passes would sample the original UVs.

# World faces: translucent faces in the world, tested against the scene (since 0.2.0-dev.32.16)

Client only. A mod hands Kiln a batch of flat four-sided faces (voxel sides, a building preview, an area mark, a
selection box) with a colour and alpha each, and Kiln's overlay draws them at every frame until the batch ends. Unlike
`WorldDraw`'s shapes, the faces can be tested against the game's scene depth: a face behind terrain, a wall or a
character is hidden (or dimmed), one in front is drawn over the picture. Batches are drawn on the GPU (one draw a batch),
so tens of thousands of faces cost far less than the same shapes drawn through `RenderDraw` each frame.

World captures (the world's picture before the HUD) and textured surfaces tested against the scene's depth are in
[scene-textures-and-surfaces.md](scene-textures-and-surfaces.md) (since 0.2.0-dev.33.3).

Faces tested against the scene's depth follow GreeneyeDS' [Town Portals](https://github.com/Greeneye0/town-portals-enshrouded)
(MIT, repository `town-portals-enshrouded`), whose portal planes first did it for an Enshrouded mod. Kiln's code is its own:
the depth is read at the game's upscaler pass through Kiln's sigdb names, per game build. See [CREDITS.md](../../../CREDITS.md).

| Layer | Where |
|---|---|
| C# | `managed/services/Kiln.Ui/WorldFaces.cs` (`Render.CreateFaces`, `WorldFaceBatch`, `WorldFace`, `WorldFaceOptions`, `WorldFaceDepth`, `WorldCellSide`, `WorldFaceBatchState`, `WorldFaceBatchReason`, `WorldFaceShown`, `WorldFaceStats`) |
| C table | `native/core/abi/services/kiln_render.h` (`kiln.render` v7: `faces_*`, appended at 248, 304 bytes), registered by `kiln-ui.dll` |
| Native | `native/services/ui/faces.cpp` (the batches' GPU buffers, the overlay's draw, the depth copies), `faces_depth.cpp` (the depth tap on the game's upscaler pass), `faces_core.h` (records, limits, budget, culling and depth math; no Vulkan calls), `shaders/faces.vert`, `faces.frag`, `faces_depth.comp` (`gen_faces.sh` makes `faces_spv.h`) |
| sigdb | `sigdb/symbols/client.d/world-faces.json`: feature `ui.world_faces.depth` (with the upscaler swap's names in `client.d/upscale.json`) |
| Capabilities | `ui.world_faces` (native and managed), `ui.world_faces.depth` (sigdb feature, lowered by the service): `sigdb/capabilities/ui.json` |
| Tests | `native/services/ui/tests/faces_test.sh` (layouts, arguments, limits, ends, the frame plan and budget, culling, the depth math, the tap's command and layout checks, the rows); `tools/sigport/tests/test_world_faces_depth.py` (the names on every client build, the feature's exact scope); `managed/tests/Kiln.Ui.Tests/WorldFacesTests.cs` |

## C#
```csharp
using System.Numerics;
using Kiln;

WorldFaceBatch? preview;

void ShowPlan(WorldPosition corner, IEnumerable<(int X, int Y, int Z)> cells)
{
    if (!Render.FacesAvailable) return;            // capability ui.world_faces; Capabilities.Why says why not
    const float cell = 0.5f;                       // the mod's own cell size
    var faces = new List<WorldFace>();
    foreach (var (x, y, z) in cells)
        foreach (var side in Enum.GetValues<WorldCellSide>())
            faces.Add(WorldFace.CellSide(new Vector3(x, y, z) * cell, cell, side, new Color(80, 200, 255, 90)));
    var options = new WorldFaceOptions
    {
        Origin = corner,                           // faces are metres from here
        Depth = WorldFaceDepth.TestedOrPlain,      // tested when the frame has the scene depth, else drawn plain
        OccludedAlpha = 0.25f,                     // a quarter of the alpha where the scene covers a face
        CullBackFaces = true,
    };
    if (preview is null)
    {
        preview = Render.CreateFaces(faces.ToArray(), options, "Building plan");   // Detail says why when not Live
        return;
    }
    var result = preview.SetFaces(faces.ToArray());
    if (result == WorldFaceBatchReason.None) result = preview.SetOptions(options);   // moving or hiding: no face copy
    if (result != WorldFaceBatchReason.None) Log.Warn($"plan not shown: {result}: {preview.Detail}");
}

void HidePlan() { if (preview is { } p) _ = p.SetOptions(p.Options with { Hidden = true }); }
void Done() { preview?.Dispose(); preview = null; }
```

- A face is `Corner + a * EdgeU + b * EdgeV` (a, b in 0..1): a parallelogram, metres from the batch's origin (within
  65,536 m of it). Its front is the side `cross(EdgeU, EdgeV)` points to; `CullBackFaces` keeps only fronts.
  `WorldFace.CellSide(min, size, side, colour)` gives a cube's side facing out (x east, y up, z north), for any cell size.
- `WorldFace` is laid out as kiln.render's `KilnRenderFace` (40 bytes): `CreateFaces` and `SetFaces` pass the span
  without a copy on the C# side; kiln.render copies it once.
- Colours are as the overlay writes them, like `RenderDraw`'s colours; faces are alpha blended and write no depth, so
  translucent faces of one batch blend in their order.

### Depth
`WorldFaceOptions.Depth`:

| Mode | A frame with the scene depth | A frame without it |
|---|---|---|
| `Tested` (default) | tested: hidden (or dimmed) where the scene is nearer | not drawn (`Shown` = `NoDepth`) |
| `TestedOrPlain` | tested | drawn over the picture untested |
| `Plain` | never tested | drawn over the picture |

`DepthBias` (metres, default 0.02) and `DepthBiasPerMetre` (default 0.001: 1 mm per metre of distance) let a face lie a
little behind the scene and still count as in front: a face on a surface (a voxel's side on the terrain) stays visible.
`OccludedAlpha` (0..1, default 0) is the share of a face's alpha kept where the scene covers it: 0 hides it there, 0.3
shows it faintly through walls.

The scene depth is there when:
- the game build has the sigdb feature `ui.world_faces.depth` (all four supported client builds do) and Kiln's links on
  the upscaler pass went in (`Render.FaceDepthAvailable`);
- the game's anti-aliasing upscales: FSR 3, DLSS/DLAA or the game's third upscaler. With an anti-aliasing setting that
  does not upscale there is no upscaler pass and no depth; `Render.FaceStats`' `DepthDetail` says so.

The links are installed only when the first batch that wants depth is made (`Tested` or `TestedOrPlain`): nothing is
hooked for a player whose mods never ask. The links stay in for the session, but they leave the game's pass as it is
(no declare, flush, command or copy) whenever no batch that draws wants depth (all released, hidden, empty or `Plain`);
the first frame or two after one appears again can be without depth. A face is tested against the depth of the latest frame the game finished
recording before Kiln's overlay frame began (the same frame, or the one before when the game records a frame ahead): on
a fast turn the depth's edge can lag a frame behind.

### When world faces cannot draw: the fallback
Where `Render.FacesAvailable` is false (a dedicated server, Kiln's overlay off, an older Kiln) a batch is `Unavailable` and
its `Detail` says why. A mod that needs its shapes anyway draws them with `RenderDraw.FillPolygon` in a
`RenderFrameEvent` (`WorldDraw.ToScreen` gives each corner's pixel): plain over the picture, never tested against the
scene, and costly past a few thousand faces. Shaper draws its previews this way when world faces are off.

### Game menus
Faces draw also while a game menu covers the world (unlike `RenderFrameEvent.World`). Hide a batch (`Hidden`) while
`RenderFrameEvent.PlayHudShown` is false, or whenever the mod's own state says so.

## Refusals and ends
`Render.CreateFaces` never returns null. A batch is `Live`, `Ended` (disposed, the mod unloaded, the client world it was
made in stopped or another started), `Failed` (a limit at creation) or `Unavailable` (no world faces here); `Reason` and
`Detail` say why. `SetFaces` returns `None` when taken, `FaceLimit` when the mod's or the total face limit refused it (the
old faces stay; also `LastRefusal`), or the reason the batch is not live. `Shown` says what the last overlay frame did:
`All`, `Waiting` (no frame yet), `Hidden`, `Empty`, `OutOfView` (every face outside the view or behind the camera),
`Budget`, `NoDepth`, `NoCamera`, `Ended`, `Gpu` (its GPU buffer could not be made; tried again next frame). `Drawn`,
`DepthTested` and `Frame` say how much and when. Arguments out of range throw (`ArgumentOutOfRangeException` for a count
over 131,072 or an option out of its range, `ArgumentException` for a face with a value that is not finite or lies beyond
65,536 m of the origin); `CreateFaces` during the mod's unload throws `InvalidOperationException`.

## The budget and the limits
| Limit | Value |
|---|---|
| Faces in a batch | 131,072 (`Render.MaxFacesPerBatch`) |
| Live batches / faces per mod | 64 / 262,144 |
| Live batches / faces in all | 512 / 524,288 |
| Faces drawn per overlay frame, all batches | 131,072 |

Each overlay frame takes the live, visible batches by `Priority` (higher first), then the older first, until the frame's
budget is used: a batch the budget cuts draws its first faces only (`Shown` = `Budget`). The highest priority is drawn
last (on top). A batch whose bounds are outside the view or behind the camera is skipped whole and costs nothing on the
GPU. Faces are uploaded once per `SetFaces`; moving, hiding or re-prioritising a batch (`SetOptions`) copies nothing.

## Lifetime
Owner-scoped. `Dispose` ends one batch; the mod's unload ends all of its own. Every batch also ends when the client world
it was made in stops or another starts (one made before any world takes the next). An ended batch keeps its state and
reason for reading; its GPU buffer goes once no overlay frame in flight uses it. Batches outlive the game's graphics
device: their buffers are made again on the new one.

## C (native plugins)
Appended to `kiln.render` in v7 (after v6's render textures); check
`header.size >= offsetof(KilnRenderApi, faces_status) + sizeof(void*)`. Every function works on any thread.

| Function | What |
|---|---|
| `faces_create(owner, batch, faces, count, out)` | a new batch of `count` faces (0..131,072; `faces` may be NULL when 0) with `KilnRenderFaceBatch` options. `KILN_OK` with a handle also when refused or unavailable (`faces_info` says why); `KILN_ERR_INVALID_ARGUMENT` (out or batch NULL, a short record, an unknown flag or depth mode, `reserved` not 0, a value out of range, a bad face, count too high), `KILN_ERR_REVOKED` (the owner is retiring) |
| `faces_set(handle, faces, count)` | replaces all faces. `KILN_ERR_UNAVAILABLE`: over a face limit (`refusal` FACE_LIMIT, the old faces stay) or not live |
| `faces_options(handle, batch)` | replaces flags, origin, depth mode, bias and priority. `KILN_ERR_UNAVAILABLE`: not live |
| `faces_info(handle, out)` | `KilnRenderFaceInfo`: `state`, `reason`, `refusal`, `faces`, `drawn`, `why_not` (`KILN_RENDER_FACES_SHOWN_*`), `tested`, `version`, `frame`, `detail` |
| `faces_release(handle)`, `faces_clear(owner)` | end one; end all of an owner's and forget them (call it at unload) |
| `faces_status(out)` | `KilnRenderFacesStatus`: available, depth, depth_live, counts, drawn, budget, the depth copy's size and count, frames, `detail`, `depth_detail` |

`KilnRenderFace` = `{float corner[3], edge_u[3], edge_v[3]; uint32_t rgba}` (40 bytes, `0xRRGGBBAA`).
`KilnRenderFaceBatch` = `{size, flags (HIDDEN 1, CULL_BACK 2), double origin[3], depth_mode (TESTED 0, TESTED_OR_PLAIN 1,
PLAIN 2), occluded_alpha (0..1), depth_bias (0..1000 m), depth_bias_rel (0..1), int32 priority, reserved[3]}` (64 bytes).

```c
const KilnRenderApi* r = api->service(S(KILN_RENDER_SERVICE), 1);
if (r && r->header.size >= offsetof(KilnRenderApi, faces_status) + sizeof(void*)) {
    KilnRenderFace f = {{0, 0, 0}, {1, 0, 0}, {0, 0, 1}, 0x50C8FF5Au};   /* a 1 m square, its front facing down */
    KilnRenderFaceBatch b = {sizeof b};
    b.origin[0] = 100; b.origin[1] = 20; b.origin[2] = -40;
    b.depth_mode = KILN_RENDER_DEPTH_TESTED_OR_PLAIN;
    b.depth_bias = 0.02f;
    KilnHandle batch = 0;
    r->faces_create(owner, &b, &f, 1, &batch);
}
/* at unload */
r->faces_clear(owner);
```

## How the depth is read
The game's scene depth (R32 float, reverse Z with finite planes, at the render size) is read where the game's upscaler
pass reads it. When a batch first asks for depth, kiln.render puts two links on the game's render code (sigdb feature
`ui.world_faces.depth`, `client.d/world-faces.json` with the upscaler swap's names): after the game records its upscaler
pass, Kiln declares the depth texture with the use the game's FSR 3 branch gives it (so the game's own barrier tracker
knows), flushes the barriers and writes a small command of its own into the pass's command stream; when the game's
render-command executor reaches that command, Kiln records a compute copy of the depth into its own image in the frame's
command buffer and passes every other command on to the game. Kiln's overlay then reads the copy in the faces' fragment
shader. Every read of the game's memory, every call into the game and Kiln's recording of the copy run under a fault guard: a
fault in any of it stops the tap for the session (`ui.world_faces.depth` says why) and the faces draw as their
depth mode says without depth. The capture names are checked on every supported client build
(`test_world_faces_depth.py`); a build without them has the feature off and the faces draw untested.

## Not here
- **Faces under the game's HUD or lit by the game's lights**: faces are Kiln's overlay, over the game's picture (and
  under Kiln's windows), unlit, with the colour given.
- **Depth without an upscaler**: with anti-aliasing that does not upscale the game has no upscaler pass, where Kiln reads
  the depth; such a frame has none.
- **Hiding over game menus by itself**: the mod decides (above).

## Not yet verified
Host tests and static reads only. No running game client has drawn a face: the overlay draw, the depth tap's links and
command, the compute copy's barriers, whether the copy lines up with the picture (render size, jitter, a frame's lag) and
the cost per frame are unverified until the owner plays with it.

# Render textures: frame capture into a texture, images on world planes (since 0.2.0-dev.32.14)

Client only. A mod keeps GPU pictures of its own (`Render.CreateTexture`), fills them with captures of the picture the
game presents (once, or again at an interval), and draws them anywhere an image draws: in a window, on the HUD, over a
four-cornered screen area (`RenderDraw.ImageQuad`) or on a plane at a world position (`WorldDraw.Image`). Pixels can also
be read back on the CPU (8-bit sRGB RGBA) to save or send them. Built for portal and camera mods: a portal that shows
what its far end looked like, a photo mode, a minimap snapshot, a security camera that refreshes every few seconds.

World captures (the world's picture before the HUD) and textured surfaces tested against the scene's depth are in
[scene-textures-and-surfaces.md](scene-textures-and-surfaces.md) (since 0.2.0-dev.33.3).

Built after GreeneyeDS' [Town Portals](https://github.com/Greeneye0/town-portals-enshrouded) 2.0.4 (MIT, repository
`town-portals-enshrouded`): its snapshot of a portal's far side (taken on the GPU, kept as a picture, drawn in the
portal's shape over the world) is the use this API serves. Kiln's code is its own: no game memory, hook or function is
used, only Vulkan in Kiln's overlay. See [CREDITS.md](../../../CREDITS.md).

| Layer | Where |
|---|---|
| C# | `managed/services/Kiln.Ui/RenderTexture.cs` (`Render.CreateTexture`, `RenderTexture`, `RenderCaptureArea`, `RenderTextureState`, `RenderTextureReason`, `RenderTextureStats`), `Render.cs` (`RenderDraw.ImageQuad`, `WorldDraw.Image`) |
| C table | `native/core/abi/services/kiln_render.h` (`kiln.render` v6: `image_quad`, `texture_*`, 248 bytes), registered by `kiln-ui.dll` |
| Native | `native/services/ui/render_texture.cpp` (Vulkan: images, blits, read-back, cleanup), `render_texture_core.h` (state, limits, budget, pixel conversion; no Vulkan calls), the capture step in `vk.cpp`'s overlay frame |
| Capabilities | `ui.render_texture` (native and managed), `ui.world_image` (managed): `sigdb/capabilities/ui.json` |
| Tests | `native/services/ui/tests/render_texture_test.sh` (limits, refusals, budget, ends, conversion), `render_host_test.cpp` (`image_quad`), `style_host_test.cpp` (texture images); `managed/tests/Kiln.Ui.Tests/RenderTextureTests.cs` |

## C#
```csharp
using Kiln;

RenderTexture? view;

void Arrived()   // the player stands at the portal's far end
{
    if (!Render.TexturesAvailable) return;          // capability ui.render_texture; Capabilities.Why says why not
    view ??= Render.CreateTexture(512, 512, "Portal view");
    view.Capture(RenderCaptureArea.Centered(1920, 1080, 512, 512));   // the middle of the screen, not stretched
}

void OnFrame(RenderFrameEvent e)
{
    if (view is not { State: RenderTextureState.Ready }) return;
    // a 2 x 3 m picture standing at the portal, facing south
    e.World.Image(view.Image, portalCenter, Vector3.UnitX, Vector3.UnitY, 2, 3, Color.White);
}
```

`Render.CreateTexture(width, height, displayName?)` (1..4096 a side, any thread) never returns null. Where render
textures do not work the texture is `Unavailable`, past a limit `Failed`, and `Detail` says why in words. It belongs to the
calling mod. `DisplayName` is the name given or `Render texture WxH`.

| Member | What |
|---|---|
| `Capture(area?, readBack)` | one capture at Kiln's next overlay frame the budget has room for; replaces a waiting or repeating one. Returns `None` (queued) or the refusal |
| `CaptureEvery(interval, area?, readBack)` | the same, again every `interval` (16 ms to 1 hour) until `StopCapturing`, another request or the end |
| `StopCapturing()` | cancels the waiting or repeating capture; the picture already in it stays |
| `Image` | the `UiImage` to draw (Kiln's: its `Dispose` does nothing). Draws the newest completed capture; nothing before the first or after the end |
| `State`, `Reason`, `LastRefusal`, `Detail` | `Waiting`, `Ready`, `Ended`, `Failed`, `Unavailable`; why; the last request's refusal; the reason in words (never null) |
| `Captures`, `Frame`, `Pending`, `Repeating`, `Covered` | completed captures, the overlay frame of the last one, a capture waits, a repeat is on, Kiln's screen pass drew over the captured frame |
| `PixelsReady`, `ReadPixels()`, `TryReadPixels(span)` | the last capture's pixels when it was asked with `readBack`: width x height x 4 bytes, 8-bit sRGB RGBA, rows top down, alpha 255 |
| `Dispose()` | ends it now; the GPU image goes once no frame in flight uses it |

`RenderCaptureArea(X0, Y0, X1, Y1)` is the part of the presented picture, in 0..1 of its width and height (top left 0, 0),
stretched over the whole texture; `Whole` is all of it, and `Centered(pictureW, pictureH, textureW, textureH)` the largest
centred part with the texture's aspect ratio (use `e.Width` and `e.Height` of a `RenderFrameEvent` for the picture).

`Render.TextureStats` gives every mod's textures together (live, pending captures, bytes, captures made, frames a capture
waited for the budget, and why textures are off); null without kiln.render v6.

### What a capture holds
The picture the game presents: its 3D view with the game's HUD and menus, and Kiln's screen effects and the blurred
backdrop behind Kiln's menus when they show (`Covered` tells). Never Kiln's own overlay: its windows, HUD lines and
render-event drawings. So a capture shows the world as the player saw it at that frame, from the player's own camera.
A mod that wants the far side of a portal captures it while the player is there (on arrival, when the portal is placed)
and keeps the texture; it cannot move the camera to take the picture (see [Not here](#not-here)).

A texture keeps the swapchain's pixel format and encoding (8-bit sRGB, HDR10 or scRGB), so it draws back as it was
captured. If the game's picture format changes (the player switches HDR on or off), the texture goes back to `Waiting`
with reason `PictureChanged` until the next capture. Read-back pixels are always 8-bit sRGB: HDR is mapped to SDR (HDR10's
PQ to linear, BT.2020 to BT.709 primaries, highlights clipped).

### Drawing on planes and quads
`RenderDraw.ImageQuad(image, a, b, c, d, tint)` draws any `UiImage` over four corners in pixels (clockwise from the top
left of the image); an overload takes each corner's texture coordinates. The texture is spread affinely over the quad's
two triangles.

`WorldDraw.Image(image, center, right, up, width, height, tint)` draws it on a plane in the world: `center`, the plane's
`right` and `up` directions (any length but zero; the image's top edge is on the `up` side) and its size in metres. The plane is split into up to 16 x 16
cells so its perspective holds; cells behind the camera are skipped. It returns false without a camera, kiln.render v6, a
usable plane or anything in front of the camera. It follows `e.World`'s rule over the game's menus (left out while a menu
covers the world, the return value unchanged) and, like every render-event drawing, it is drawn over the game's picture:
the world in front of it does not hide it. Check `Render.WorldImagesAvailable` (capability `ui.world_image`).

## Refusals and ends
| Reason | When |
|---|---|
| `NoBackend` | a dedicated server, a process without Kiln's overlay, a kiln.render older than v6 (the texture is `Unavailable`) |
| `OverlayOff` | Kiln's overlay does not draw with Vulkan in this session |
| `Unreadable` | the game's swapchain cannot be copied from: the surface offers no TRANSFER_SRC usage |
| `Format` | the swapchain's pixel format cannot be blitted on this GPU, or the asked area is empty at this size |
| `Released`, `OwnerUnloaded`, `WorldChanged`, `DeviceChanged` | ended: disposed; its mod unloaded; the client world it was made in stopped or another started; the game's graphics device went away or changed |
| `GpuMemory` | failed: its GPU image or read-back buffer could not be made |
| `OwnerLimit`, `TotalLimit`, `MemoryLimit`, `ImageLimit` | failed: 16 textures a mod, 64 in all, 128 MiB a mod or 512 MiB in all (also a read-back past it), kiln.ui's 960 images |
| `PictureChanged` | waiting: the game's picture format changed since the capture |

A refused `Capture` returns the reason and leaves the texture as it was. Argument errors (a size, an area outside 0..1 or
empty, an interval out of range) throw `ArgumentOutOfRangeException`; a disposed texture throws `ObjectDisposedException`.

## The budget
Captures run inside Kiln's overlay frame, before it draws, as GPU copies (one blit each; read-back adds one buffer copy).
They never touch the game's own rendering and never make the game wait on the CPU.

- Per overlay frame at most 4 captures and 8,294,400 destination pixels (one 3840 x 2160 picture). The oldest waiting
  capture always goes, so a large one is never starved by small ones.
- At most 62,208,000 destination pixels a second in all (thirty 1080p pictures), first come, first served: while the
  oldest waiting capture does not fit, no younger one goes, so another mod's stream of small repeating captures cannot
  keep it waiting for more than about a second.
- A repeating capture at most every 16 ms; captures that do not fit wait for the next frame (`TextureStats.Deferred`).
- Memory: 16 textures and 128 MiB a mod, 64 textures and 512 MiB in all, counted with read-back buffers.

A frame with a capture due is drawn by the overlay even when nothing else shows; between captures a texture costs nothing
per frame beyond its draws.

## Lifetime
Owner-scoped. `Dispose` ends one texture; the mod's unload ends all of its own (`CreateTexture` during the unload throws
`InvalidOperationException`). Every texture also ends when the client world it was made in stops or another starts, and when the
game's graphics device goes. An ended texture keeps its state and reason for reading; its GPU image is destroyed once no
overlay frame in flight uses it.

## C (native plugins)
Appended to `kiln.render` in v6 (after v5's mesh shapes); check `header.size >= offsetof(KilnRenderApi, texture_status) + sizeof(void*)`. Every
function works on any thread; `image_quad` only inside a frame callback.

| Function | What |
|---|---|
| `image_quad(image, xy, uv, tint)` | a kiln.ui image over four corners: `xy` 4 x (x, y) pixels, `uv` 4 x (u, v) |
| `texture_create(owner, w, h, out)` | a new texture. `KILN_OK` with a handle also when refused or unavailable (`texture_info` says why); `KILN_ERR_INVALID_ARGUMENT` (out NULL, a size out of range), `KILN_ERR_REVOKED` (the owner is retiring) |
| `texture_capture(handle, req)` | `KilnRenderCapture` (`size`, `flags` `KILN_RENDER_CAPTURE_REPEAT` / `_READBACK` / `_STOP`, `x0..y1` (all 0: the whole picture), `interval_ms`, `reserved` 0). `KILN_ERR_UNAVAILABLE`: refused, `texture_info`'s `refusal` says why |
| `texture_info(handle, out)` | `KilnRenderTextureInfo`: `state`, `reason`, size, `format` (VkFormat), `flags` (`PENDING`, `REPEATING`, `COVERED`, `PIXELS`), `refusal`, `captures`, `frame`, `detail` |
| `texture_image(handle, out)` | its kiln.ui image (borrowed, never `image_free` it); 0 once ended or failed |
| `texture_read(handle, rgba, cap, bytes)` | the read-back pixels; `KILN_ERR_BUFFER_TOO_SMALL`, `KILN_ERR_UNAVAILABLE` (none ready) |
| `texture_release(handle)`, `texture_clear(owner)` | end one; end all of an owner's and forget its ended handles (call it at unload) |
| `texture_status(out)` | `KilnRenderTextureStatus`: available, counts, bytes, captures, deferred frames, `detail` |

```c
const KilnRenderApi* r = api->service(S(KILN_RENDER_SERVICE), 1);
if (r && r->header.size >= offsetof(KilnRenderApi, texture_status) + sizeof(void*)) {
    KilnHandle tex = 0;
    if (r->texture_create(owner, 512, 512, &tex) == KILN_OK) {
        KilnRenderCapture c = {sizeof c, KILN_RENDER_CAPTURE_REPEAT, 0, 0, 0, 0, 2000, 0};   /* every 2 s */
        r->texture_capture(tex, &c);
        KilnHandle image = 0;
        r->texture_image(tex, &image);   /* draw with kiln.ui image calls or image_quad */
    }
}
/* at unload */
r->texture_clear(owner);
```

## Not here
- **A second camera** (the world drawn from another place: a live view through a portal). Town Portals does this by
  driving the game's own renderer: it moves the game's camera for a few frames behind a loading screen and, for its live
  view, renders a second camera inside the game's frame. That depends on the renderer's internal functions, its graphics
  lock and its render memory, found per client build. Kiln would need those as sigdb symbols checked on every supported
  build, which this release did not do. A capture here is always the player's own view.
- **A world-only capture** (without the game's HUD): the game's picture before its HUD is not reachable from Vulkan's
  present; it needs the same renderer work.
- **A runtime texture on a game model or material slot**, and **a portal shader or material hook**: Town Portals draws
  its portal with its own shaders in a pass it adds to the game's frame, with the scene's depth (so the world hides it).
  Kiln draws world images on its overlay, over the game's picture, with no depth.

## Not yet verified
Host tests, and one run in the game: an 8-bit SDR capture with `READBACK` and `texture_read` ran in the native Windows
client, game build 1317040 (the devbridge `screenshot`). Not checked in the game: HDR pictures, the capability's changes at
runtime, Wine and Proton, `WorldDraw.Image`, and the cost per frame.

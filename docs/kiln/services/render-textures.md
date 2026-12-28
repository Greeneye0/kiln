# Render textures: frame capture into a texture, images on world planes (since 0.2.0-dev.32.14)

Client only. A mod keeps GPU pictures of its own (`Render.CreateTexture`) and draws them anywhere an image draws: in a
window, on the HUD, over a four-cornered screen area (`RenderDraw.ImageQuad`) or on a plane at a world position
(`WorldDraw.Image`). What is in them comes from one of two places:

- **captures** of the picture the game presents, once or again at an interval,
- since 0.2.0-dev.33.42, **the mod's own picture**: a PNG file or RGBA pixels
  ([A mod's own picture](#a-mods-own-picture-since-020-dev3342)).

Pixels can also be read back on the CPU (8-bit sRGB RGBA) to save or send them. Built for portal and camera mods: a portal
that shows what its far end looked like, a photo mode, a minimap snapshot, a security camera that refreshes every few
seconds. Since 0.2.0-dev.33.42 also for picture frames, posters, signs and slideshows.

World captures (the world's picture before the HUD) and surfaces in the world that terrain and characters can cover are in
[scene-textures-and-surfaces.md](scene-textures-and-surfaces.md) (since 0.2.0-dev.33.3).

Built after GreeneyeDS' [Town Portals](https://github.com/Greeneye0/town-portals-enshrouded) 2.0.4 (MIT, repository
`town-portals-enshrouded`): its snapshot of a portal's far side (taken on the GPU, kept as a picture, drawn in the
portal's shape over the world) is the use this API serves. Kiln's code is its own: no game memory, hook or function is
used, only Vulkan in Kiln's overlay. See [CREDITS.md](../../../CREDITS.md).

| Layer | Where |
|---|---|
| C# | `managed/services/Kiln.Ui/RenderTexture.cs` (`Render.CreateTexture`, `RenderTexture`, `RenderCaptureArea`, `RenderTextureState`, `RenderTextureReason`, `RenderTextureStats`, `RenderTextureContent`, `SetPixels` / `SetPng` / `CreateTextureFromPng`), `Render.cs` (`RenderDraw.ImageQuad`, `WorldDraw.Image`) |
| C table | `native/core/abi/services/kiln_render.h` (`kiln.render` v6: `image_quad`, `texture_*`, 248 bytes; since 0.2.0-dev.33.42 also `texture_set_pixels`, `texture_set_png` and `texture_reads` at 456, 480 bytes), registered by `kiln-ui.dll` |
| Native | `native/services/ui/render_texture.cpp` (Vulkan: images, blits, uploads, read-back, cleanup), `render_texture_core.h` (state, limits, budget, mipmaps, pixel conversion; no Vulkan calls), the capture step in `vk.cpp`'s overlay frame |
| Capabilities | `ui.render_texture` (native and managed), `ui.render_texture_upload` (native and managed, since 0.2.0-dev.33.42), `ui.world_image` (managed): `sigdb/capabilities/ui.json` |
| Tests | `native/services/ui/tests/render_texture_test.sh` (`render_texture_test.cpp`: limits, refusals, budget, ends, conversion, mipmaps; `render_texture_glue_test.cpp`: the Vulkan side over a fake driver, with threads), `render_host_test.cpp` (`image_quad`), `style_host_test.cpp` (texture images); `managed/tests/Kiln.Ui.Tests/RenderTextureTests.cs` |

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
textures do not work the texture is `Unavailable`. Where its image could not be made it is `Failed`. `Detail` says why in
words. It belongs to the calling mod. `DisplayName` is the name given or `Render texture WxH`.

| Member | What |
|---|---|
| `Capture(area?, readBack)` | one capture at Kiln's next overlay frame the budget has room for; replaces a waiting or repeating one. Returns `None` (queued) or the refusal |
| `CaptureEvery(interval, area?, readBack)` | the same, again every `interval` (16 ms to 1 hour) until `StopCapturing`, another request or the end |
| `StopCapturing()` | cancels the waiting or repeating capture; the picture already in it stays |
| `Image` | the `UiImage` to draw (Kiln's: its `Dispose` does nothing). Draws the newest completed capture; nothing before the first or after the end |
| `State`, `Reason`, `LastRefusal`, `Detail` | `Waiting`, `Ready`, `Ended`, `Failed`, `Unavailable`; why; the last request's refusal; the reason in words (never null) |
| `Captures`, `Frame`, `Pending`, `Repeating`, `Covered` | completed captures, the overlay frame of the last one (or of the last picture set), a capture or a set picture waits, a repeat is on, Kiln's screen pass drew over the captured frame |
| `PixelsReady`, `ReadPixels()`, `TryReadPixels(span)` | the pixels of the last capture, or since 0.2.0-dev.33.42 of the picture the mod set, when `readBack` was asked: width x height x 4 bytes, 8-bit sRGB RGBA, rows top down. A capture's alpha is 255; a set picture comes back as it was set |
| `SetPixels(rgba, mipmaps, readBack)` | since 0.2.0-dev.33.42: puts the mod's own pixels on it: 8-bit sRGB RGBA, straight alpha, rows top down, exactly width x height x 4 bytes. Returns `None` (taken) or the refusal |
| `SetPng(png, mipmaps, readBack)` | since 0.2.0-dev.33.42: the same from a PNG file's bytes (up to 64 MiB). The PNG must be of the texture's size |
| `Content`, `MipLevels`, `MemoryBytes` | since 0.2.0-dev.33.42: what it shows now (`Empty`, `Picture`, `World`, `Pixels`); its mipmap levels (0 while it is empty, 1 without mipmaps); the memory it holds, on the graphics card and off it |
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
PQ to linear, BT.2020 to BT.709 primaries, highlights clipped). A world capture and a mod's own picture do not depend on
the game's picture format: they stay when HDR is switched on or off.

### A mod's own picture (since 0.2.0-dev.33.42)
`Render.CreateTextureFromPng` makes a texture of a PNG's size and puts the picture on it. This hangs a file on a wall:

```csharp
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Kiln;

RenderTexture? poster;
SurfaceDraw? onTheWall;

// up is (0, 1, 0) on an upright wall; right points to the right as the player looks at it
async Task HangPoster(string file, WorldPosition center, Vector3 right)
{
    if (!Render.TexturesUploadAvailable) return;          // Capabilities.Why(Render.TextureUploadCapability) says why not
    // on a worker: reading a big PNG takes a part of a second, and the game goes on meanwhile
    var picture = await Task.Run(() => Render.CreateTextureFromPng(File.ReadAllBytes(file), "Poster"));
    poster = picture;
    onTheWall = Render.DrawSurface(new SceneSurface(center, right, Vector3.UnitY, 2, 1, picture, "Poster"), SurfacePass.Default);
}
```

A [scene surface](scene-textures-and-surfaces.md) hides behind terrain, walls and characters. `poster.Image` draws the same
picture in a window or on the HUD.

A slideshow keeps one texture and sets the next picture. All its files have the same size:

```csharp
void Next(RenderTexture slides, byte[] nextPng)
{
    var refused = slides.SetPng(nextPng);                 // on a worker for big pictures
    if (refused != RenderTextureReason.None) Log.Warn($"the next slide did not go up: {refused.DisplayName()} {slides.Detail}");
}
```

**When it shows.** The picture before it stays until the new one is on the graphics card, usually at the next overlay
frame. A very big one takes a few frames to copy. A texture shows the newest request: a set ends a waiting or repeating
capture, and a later capture replaces the picture. Two sets in one frame: the second one shows.

**Colours.** 8-bit sRGB with straight alpha, on an SDR and an HDR screen alike. Its alpha counts, so cut-out pictures
work. (A capture is always opaque.)

**Mipmaps** (on unless you pass `mipmaps: false`) are smaller versions of the picture. They keep it calm when it is drawn
small or far away. They are made in linear light and weighted by alpha, so a far picture is neither too dark nor dark at its
cut-out edges. Leave them out for a picture that is always drawn at its own size.

**Threads.** Any. The copy, the PNG and the mipmaps are worked on in the call. The game and the mod's draws do not wait for
it, but the calling thread does: use a worker for big pictures.

**Memory.** 4 bytes a pixel on the graphics card, a third more with mipmaps. A texture whose picture was replaced holds
twice that, since the old one shows while the new one is copied. A 2048 x 1024 picture takes about 11 MB, and 21 MB once it
was replaced. The computer's own copy goes when the picture is on the graphics card; `readBack: true` keeps it for
`ReadPixels`. `MemoryBytes` says what a texture holds now.

**When it is refused.** A set that finds no memory returns `GpuMemory` or `MemoryLimit`, and the old picture stays. A PNG
Kiln cannot read and a picture of another size throw `ArgumentException`. The graphics card's part comes a frame later:
`LastRefusal` and `Detail` say it then.

**When the world or the graphics device changes** the texture ends like every other. Make it again and set its picture
again. Kiln keeps no copy, because that would double the memory of every picture.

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
| `GpuMemory` | failed: the graphics card had no memory for its image. As a refusal (since 0.2.0-dev.33.42): it had none for the picture a mod set, and the old one stays |
| `MemoryLimit` | a refusal (since 0.2.0-dev.33.42): the computer has no memory left for the picture a mod set |
| `ImageLimit` | failed: kiln.ui's 960 overlay images exist already |
| `OwnerLimit`, `TotalLimit` | not given since 0.2.0-dev.33.42: the number of textures and their memory are no longer refused ([The budget](#the-budget)) |
| `PictureChanged` | waiting: the game's picture format changed since the capture |

A refused `Capture`, `SetPixels` or `SetPng` returns the reason and leaves the texture as it was. Argument errors (a size, an area outside 0..1 or
empty, an interval out of range) throw `ArgumentOutOfRangeException`; a disposed texture throws `ObjectDisposedException`.

## The budget
Captures run inside Kiln's overlay frame, before it draws, as GPU copies (one blit each; read-back adds one buffer
copy). A mod's own picture is copied to the graphics card there too. They never touch the game's own rendering and never make the game
wait on the CPU.

- Per overlay frame at most 4 captures and 8,294,400 destination pixels (one 3840 x 2160 picture). The oldest waiting
  capture always goes, so a large one is never starved by small ones.
- At most 62,208,000 destination pixels a second in all (thirty 1080p pictures), first come, first served: while the
  oldest waiting capture does not fit, no younger one goes, so another mod's stream of small repeating captures cannot
  keep it waiting for more than about a second.
- A repeating capture at most every 16 ms; captures that do not fit wait for the next frame (`TextureStats.Deferred`).
- A mod's own pictures (since 0.2.0-dev.33.42) stand in the same row and count the same: one of the 4, and the pixels of the picture.
- Tested with 16 textures and 256 MiB a mod, and 64 textures and 512 MiB in all, read-back and waiting pictures included.
  Past that Kiln writes one warning a mod in its log and goes on (since 0.2.0-dev.33.42; it refused before). What still refuses: a
  side over 4096, a graphics card with no memory left, and kiln.ui's 960 overlay images.

The warning counts the picture you asked for. An empty texture costs no pixels. Three 2048 × 2048 pictures with
mipmaps take about 64 MiB together. Replacing a picture with the same number of levels keeps two images so the old
one can still draw. Read-back adds a copy of the base level. World captures use two RGBA8 images and presented
captures use one image in the display format (up to eight bytes per pixel). For the actual allocations, including
temporary upload buffers, read `MemoryBytes`. The Vulkan test drew and read back 256 MiB per mod for two mods,
replaced one picture and released both sets on a GeForce RTX 3080 Ti.

A frame with a capture or a set picture due is drawn by the overlay even when nothing else shows; between captures a
texture costs nothing per frame beyond its draws.

## Lifetime
Owner-scoped. `Dispose` ends one texture; the mod's unload ends all of its own (`CreateTexture` during the unload throws
`InvalidOperationException`). Every texture also ends when the client world it was made in stops or another starts, and when the
game's graphics device goes. An ended texture keeps its state and reason for reading; its GPU image is destroyed once no
overlay frame in flight uses it.

## C (native plugins)
Appended to `kiln.render` in v6 (after v5's mesh shapes); check `header.size >= offsetof(KilnRenderApi, texture_status) + sizeof(void*)`. The
three functions for a mod's own picture came at the table's end in 0.2.0-dev.33.42: check
`header.size >= offsetof(KilnRenderApi, texture_reads) + sizeof(void*)`. Every function works on any thread; `image_quad`
only inside a frame callback. `texture_set_pixels` and `texture_set_png` do their work in the call: use a worker for big
pictures.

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
| `texture_set_pixels(handle, rgba, size, flags)` | since 0.2.0-dev.33.42: the mod's own pixels, 8-bit sRGB RGBA, straight alpha, rows top down, exactly width x height x 4 bytes (`size`); flags `KILN_RENDER_TEXTURE_SET_MIPMAPS` / `_READBACK`. `KILN_OK`: taken, the old picture stays until this one is on the graphics card. `KILN_ERR_INVALID_ARGUMENT` (another size, an unknown flag), `KILN_ERR_NOT_FOUND` (no such texture any more), `KILN_ERR_UNAVAILABLE`: refused, `texture_info`'s `refusal` and `detail` say why |
| `texture_set_png(handle, png, size, flags)` | since 0.2.0-dev.33.42: the same from a PNG's bytes (up to 64 MiB). `KILN_ERR_INVALID_ARGUMENT` also for a PNG that cannot be read or has another size than the texture (`detail` says which) |
| `texture_reads(handle, out)` | since 0.2.0-dev.33.42: `KilnRenderTextureReads` (24 bytes): `content` (`KILN_RENDER_TEXTURE_CONTENT_EMPTY` / `_PICTURE` / `_WORLD` / `_PIXELS`), `mip_levels` (0 while it is empty, 1 without mipmaps), `memory_bytes` |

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
- **A runtime texture on a game model or material slot**, and **a portal shader or material hook**: Town Portals draws
  its portal with its own shaders in a pass it adds to the game's frame.

Two things this page's calls don't do have calls of their own since 0.2.0-dev.33.3, in
[scene textures and surfaces](scene-textures-and-surfaces.md): `CaptureWorld` and `CaptureWorldEvery` take the world without
the game's HUD, and `Render.DrawSurface` draws a texture in the world so that walls and terrain hide it. The world images of
this page (`image_quad`) lie over the game's picture, with no depth.

## Not yet verified
Host tests, and one run in the game: an 8-bit SDR capture with `READBACK` and `texture_read` ran in the native Windows
client, game build 1317040 (the devbridge `screenshot`). Not checked in the game: HDR pictures, the capability's changes at
runtime, Wine and Proton, `WorldDraw.Image`, and the cost per frame.

A mod's own picture (0.2.0-dev.33.42) ran in host tests over a fake graphics driver, not in the game yet. To look at there: a picture
close and far away, one with transparent parts, a character walking in front of it, a slideshow, HDR on and off, and what
is left after another world is loaded.

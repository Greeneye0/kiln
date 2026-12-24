# kiln.screen / ScreenEffects: full-screen effects

Colour grading, a tint, a vignette, fades and flashes, drawn over each frame the game presents. Forge: post chains (`PostChain`). Blocks:
[modding/screen-effects.md](../modding/screen-effects.md). Since 0.2.0-dev.32.2 also **the backdrop**: the world behind Kiln's menu and
windows, blurred and dimmed like behind the game's own menus ([The backdrop](#the-backdrop-since-020-dev322)).

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_screen.h` (`kiln.screen` v1) |
| Native | `native/services/screen/` → `kiln/services/kiln-screen.dll`. Client only |
| Shaders | `native/services/screen/shaders/screen.hlsl` and `backdrop.hlsl`, compiled to `shaders/build/*.spv` by `shaders/build.sh` (local `glslc`); the `.spv` are committed and embedded, so building Kiln needs no shader compiler |
| Hook | kiln.ui's pre-overlay callback (`kiln_ui.h`: `subscribe_pre_overlay`, `set_pre_overlay_demand`, `add_swapchain_usage`) |
| Managed | `managed/services/Kiln.Vfx/` (`ScreenEffects`, `ScreenEffect`, `ScreenColor`, `ScreenVignette`, `ScreenHandle`); the block is `ScreenEffectBlock` in Kiln.Blocks |
| Network | Kiln channel `kiln:screen` v1, `required: false` |
| Tests | `native/services/screen/tests/run.sh` (the effect list and its read back, the backdrop's requests), `tests/test_gpu.py` (the pass and the backdrop on a GPU), `mods/tests/screen-test` (blocks, programs, relay), `managed/tests/Kiln.Contract.Tests/ScreenEffectReadTests.cs` (the reads, client, server and host) |

## C#
```csharp
var h = ScreenEffects.Play(new ScreenEffect { Fill = "#000000", FadeIn = 1.5f });                 // fade to black, until stopped
ScreenEffects.Stop(h);                                                                            // fades out by its FadeOut; Stop(h, immediate: true)
ScreenEffects.Play(new ScreenEffect { Fill = "#ffffff", Seconds = 0, FadeOut = 0.4f });          // a flash
var cold = ScreenEffects.Play(new ScreenEffect { Temperature = -0.6f, Saturation = 0.7f, Vignette = 0.5f });
ScreenEffects.SetStrength(cold, 0.3f);                                                            // follow a value while it plays
ScreenEffects.StrengthOf(cold);                                                                   // 0.3: what it plays at, not faded; null once it has ended
ScreenEffects.ShownOf(cold);                                                                      // client: how much the last frame showed (strength x its fade)
ScreenEffects.PlayFor(player, effect);                                                            // server: that player's client
ScreenEffects.PlayNear(position, 20, effect);                                                     // server: players within 20 m
```
| Field | Range, default | What |
|---|---|---|
| `Exposure` | -8..8 stops, 0 | 1 is twice as bright |
| `Temperature` | -1..1, 0 | cold to warm, brightness kept |
| `Contrast` | 0.05..4, 1 | around mid grey |
| `Saturation` | 0..4, 1 | 0 is grey |
| `Gamma` | 0.1..5, 1 | above 1 lifts the mid tones |
| `Tint` | `"#rrggbb"` or `new ScreenColor(c, amount)` | multiplies the picture |
| `Vignette` | amount, or `{ Amount, Color, Radius, Softness }` | darker or coloured edges; radius 0 centre .. 1 corners |
| `Fill` | as `Tint` | the whole picture goes to this colour: fades, flashes |
| `Strength` | 0..1, 1 | how much of the whole effect shows |
| `FadeIn`, `Seconds`, `FadeOut` | 0..60, 0..3600 or left out, 0..60 | `Seconds` left out: until stopped |
| `Order` | int, 0 | several playing: lower first, then the older first |

The picture is decoded to linear light (Rec.709), graded in that order, and encoded back, whatever the swapchain holds: 8-bit sRGB, 10-bit HDR10
(PQ, white at 203 cd/m²) or scRGB. A value out of range throws `ArgumentException` naming the field. Up to 8 effects play at once; one more is
refused (`ScreenHandle.None`, one log line).

- **Client:** any thread. Effects of a mod stop when it unloads.
- **Server** (a dedicated server, or a hosting client's server-world tick thread): the effect goes over `kiln:screen` to Kiln clients, the whole effect in
  each message, so a client needs Kiln and not the mod. A hosting client plays its own player's, once. A joiner doesn't see what started before; a client stops
  what a server started when it leaves that server. Vanilla clients see nothing.
- **Reading back** (since 1.0): `ScreenEffects.StrengthOf(h)` is the strength it plays at, its `Strength` (1 when left out) or the last
  `SetStrength`, not faded. On a client it is kiln.screen's value, also while it fades out; for a handle from server code, the last value
  the relay sent, while `IsPlaying` says it plays (not stopped, its length not run out). `ScreenEffects.ShownOf(h)` (client only) is how
  much of it the last frame drawn showed: that strength times where its fade in or fade out stood, 0 before its first frame (its fade starts
  at the first frame that draws it); for a handle from server code on a hosting client, the host's own copy. Both are any thread and read
  null for `ScreenHandle.None`, a handle that never played, one that has ended, and where kiln.screen is not here (a dedicated server for
  `ShownOf`, kiln-screen.dll missing or switched off, where `SetStrength` does nothing); neither throws.
- **Blocks:** a status's screen effect plays on its player while it is applied, and an effect's on its target (or the players near the place): the
  program calls `kiln.Signal`, and the server relays. See [modding/screen-effects.md](../modding/screen-effects.md).

## How it draws
At each present of the game window, while an effect plays: copy the swapchain image, run one full-screen triangle over the copy with every playing
effect in one loop, write the result back into the image, and chain the work into the present by a semaphore. kiln.ui's overlay draws after it.
This is after the game's UI is in the image, so **it covers the game's UI** (HUD, menus). Passes inside the game's frame, under its UI, are later
work under the same API.

## Safety
- A present never waits for this. The pipeline, the copy and the rest are built on a thread of their own; until they exist the frames are the game's.
  Each swapchain image has two frame slots (a command buffer, its fence and what one frame records): a frame whose image's last frame is
  still on the GPU records into the other one, without waiting. Only with both on the GPU (over two swapchains of frames behind) is the frame
  left alone after at most 2 ms: it shows the game's own picture, counted as skipped in the status; with a backdrop kiln.log says so once
  (`screen: a frame went out without the backdrop behind Kiln's menu: ...`). 0.2.0-dev.33.18 and earlier had one slot per image, and a GPU a
  swapchain of frames behind (or images handed back out of order) made the backdrop flicker: those frames showed the sharp, undimmed world.
- Any failure (a pipeline or memory that can't be made, a lost device, a submit that fails, 600 frames in a row with the GPU not done, a swapchain format
  it can't read) turns it off with one line, `screen: off, the game carries on: <why>`, and the frame goes on as the game asked. Nothing retries.
- A swapchain that changes (resize, minimise, SDR to HDR) or goes: the pass stands down, and builds again for the new one when something plays.
- The images drawn on are the ones kiln.ui listed for the swapchain, so Kiln's effects and its overlay always draw on the same ones, even next
  to a frame generation mod with its own `vulkan-1.dll`. Should the list change under the pass, it builds again once for that swapchain; a second
  change turns it off.
- **Off switch:** `kiln/config/screen.json` `{"enabled": false}`. The service is then not registered, and the game's swapchain is created as the game
  asks. `KILN_UI_DISABLE=1` turns it off with the overlay.

## Cost
- **Nothing playing:** no call at all. kiln.ui's present reads one counter. Three seconds after the last effect ends, the copy of the frame is freed;
  the pipeline stays.
- **Playing:** one image copy and one full-screen draw per present, about 0.2 ms of CPU per frame, and the GPU time below (local harness, headless).
- The swapchain is created with `TRANSFER_SRC` usage (as far as the surface allows it) when kiln.screen is on, from the first swapchain.

| GPU | 1920x1080 | 2560x1440 | 3840x2160 |
|---|---|---|---|
| NVIDIA RTX 3080 Ti | 0.06 ms | 0.10 ms | 0.20 ms |
| AMD Raphael iGPU (RADV) | 1.9 ms | 3.1 ms | 6.8 ms |

## The backdrop (since 0.2.0-dev.32.2)
The world behind Kiln's menu and windows, calmed like behind the game's own tabbed menus (backpack, crafting, map). Kiln.Ui asks for it
while Kiln's menu is open (the pause menu's **Mods**, the menu key in a world, and the main menu's **Mods**: the menu is full-screen
for every way in, so the main menu's scene is calmed too, except while the game's error popup is over it), a Kiln screen that dims its
background (`UiScreenOptions.DimBackground`, on by default) or a Kiln window that takes input (`UiWindowOptions.Interactive`, on by
default) is open. HUD lines, toasts and windows that take no input have none. Windows and screens of a mod made for an older mod API than 0.2.35 never ask (a published mod cannot opt out, so they
show the world as they always did); a window can opt out, and Kiln's own windows over a game screen (the map's menu, item details) and
its developer tools do. Kiln.Ui: `UiBackdrop.cs`; [ui.md](../ui.md#the-world-behind-since-020-dev322).

- **Blurred** (the player's setting `On`, the default): the game's frosted glass, from its own data (`RenderSystemResource.frostedGlass`):
  highlights soft-clipped from 0.6 with a 0.4 shoulder (on the largest channel, so a colour keeps its hue: the sky or a fire behind the
  menu does not bloom), three halvings to an eighth of the size, a Gaussian of sigma 1.2 texels there, then less colour (saturation 0.72),
  the game's grey tint `#c0c0c0` and its menu darkener `#909090` at 112/255 multiplying (together about 0.36 in linear light), and darker
  edges (`#10141e`, 0.53 at the corners); back up to full size through two bilinear steps. The halvings, the Gaussian and the look run in
  linear light; the two steps up read the eighth already encoded (a filtered read of a picture that smooth differs from one in linear
  light by less than a step of the format).
- **Levelled** (the blur only, since 0.2.0-dev.32.11): the world behind the menu keeps a steadier brightness whatever the scene does, like
  a camera's auto exposure. Each blurred frame the eighth the blur runs on (linear light, soft-clipped) is measured on the GPU: its log2
  luminance averaged over a 16x16 grid of blocks, copied back to the CPU and read once that frame's fence has signalled (a few frames
  later, no wait). Its geometric mean moves an adapted level by `1 - exp(-dt / 0.9 s)` of the way each frame (`dt` from the frames'
  clock, so 30 and 144 fps adapt alike); the look's gain is multiplied by `(0.12 / level) ^ 0.75`, clamped to **0.6..1.6**: a usual
  daytime scene stays near 1 (the look above), a dark scene is lifted at most 1.6x so night does not turn grey, a bright one (snow, sky)
  comes down at most to 0.6x so it does not wash out. A lightning flash of a tenth of a second moves the level about a tenth of the way.
  The first frame of a backdrop is drawn unlevelled until its first measurement is back, which seeds the level at once (no slow climb);
  after the backdrop was away for over 1 s the next measurement seeds again, within that it carries on. The dim (`DimOnly`, `DIM`) is
  not levelled. If its grid or host buffer cannot be made, the blur shows unlevelled (`screen: the backdrop's exposure levelling cannot
  run (<why>): the blur shows unlevelled`). `kiln/config/screen.json` `{"backdropExposure": false}` (or `0`) turns it off (no measure
  step, the blur as before); absent or anything else leaves it on.
  The tuning is not game data and lives in one place, `native/services/screen/exposure.h` `kExposureTuning`: target log-average
  luminance **0.12** (linear, soft-clipped, SDR white 1.0), strength **0.75**, gain **0.6..1.6**, time constant **0.9 s**, re-seed after
  **1 s** away.
  With the smoothing below: the measurement reads this frame's eighth before any smoothing, the gain is applied in the look at the
  Gaussian's second step, and the smoothing then blends the levelled result. A frame that seeds the level writes the smoothing's kept
  eighth over, so the levelled picture shows at once instead of drifting in from the unlevelled first frames.
- **Dimmed only** (`DimOnly`): no kiln.screen pass at all: Kiln's menu and screens darken the world with their own plain layer, as before
  0.2.0-dev.32.2; the world stays sharp. kiln.screen's own dim (`KILN_SCREEN_BACKDROP_DIM`, for native plugins) is the frame's copy and a
  full-size step, as costly as the blur on a weak GPU (the table below), so the setting meant to save the GPU does not use it.
- **Off**: nothing behind Kiln's windows and screens, the world as it is. The stand-alone Kiln menu keeps its plain dark layer: its page
  has no panel behind its text.
- It fades in over 0.22 s from the first frame it can be drawn and out over 0.15 s (the approved design's open and close); a change of the
  setting shows at the next frame, also with the menu open.
- **Smoothed over time** (since 0.2.0-dev.32.11): the blurred eighth is kept from frame to frame and each new frame's blends into it
  by `1 - exp(-dt / 0.6 s)` (`dt` the time since the last blurred frame), so lightning, weather or a flicker in the scene behind the menu
  becomes a slow drift instead of a pulse: a one-frame flash at 60 fps shows at under 3 % of its strength, a lasting change is about
  two thirds of the way after 0.6 s and 95 % after 1.8 s. It depends on time, not on the frame rate. Each showing (the menu opens, also
  when it opens again) starts from its first frame's own blur, so the fade in is as before; so does the first blurred frame after new
  images (a resize, the game's device going away, the release 3 s after the last backdrop) and after a frame drawn dimmed only. A camera
  move behind the menu trails for a moment. The blend is in the values the eighth holds (the look and the swapchain's encoding applied,
  as the steps up read them). Only the blur is smoothed (the dim has no eighth); the game's own frame and the screen effects are as before.
  `kiln/config/screen.json` `{"backdropSmoothing": false}` (or `0`) turns it off, a number of seconds (up to 5) changes its time
  constant. Where its image or pipeline cannot be made, each frame is blurred on its own (`screen: the backdrop's smoothing cannot run
  (<why>): each frame is blurred on its own`).
- It is drawn after the screen effects (they are calmed with the picture, the game's HUD and menus too) and under Kiln's overlay.
- Every swapchain format kiln.screen reads: 8-bit sRGB (UNORM or SRGB), 10-bit HDR10 (PQ, white at 203 cd/m²) and scRGB (read with the
  same white: its 1.0 is 80 cd/m², so 203 cd/m² is 2.54). The blur and the look run in linear light and are encoded back, so HDR is right
  and both HDR swapchains look the same: a 10000 cd/m² highlight behind a menu stays under SDR white.

**The setting** `blurBehindMenus` (`On`, `DimOnly`, `Off`): Kiln's config `kiln/config/backdrop-client.json`, in game
**Settings > Kiln > Blur behind menus** (On, Dim only, Off).

**Where it steps down by itself**
- The blur's images cannot be made: dimmed only (`screen: the blur cannot run (<why>): the backdrop is dimmed only`).
- A swapchain format the GPU cannot blend into (no mandatory support for `A2R10G10B10`): the blur shows without its fade.
- Low end: kiln.screen times its own frames with a backdrop (GPU timestamps; frames with screen effects are not timed). When the fastest
  of 31 frames took longer than **3 ms**, it steps aside on that swapchain and Kiln's menus dim the world themselves with their plain
  layer, no GPU pass (`screen: the backdrop takes 4.11 ms a frame on this GPU at 3840x2160 blurred (budget 3.0 ms): Kiln's menus dim the
  game themselves`). Not to kiln.screen's dim first: it costs as much where it matters. The fastest frame, not the usual one: frames slowed
  by the game's own work running beside them do not count; a GPU held at low clocks for all 31 frames can still be taken for a slow one.
  It never steps back up on that swapchain (no flapping); the next swapchain (another size, a new window) is measured again, also when
  the slow one went while the backdrop was released.
- kiln.screen is off (`kiln/config/screen.json`, `KILN_UI_DISABLE=1`), failed, or cannot read the swapchain, or the backdrop could not
  be built (`screen: the backdrop is off, Kiln's menus dim the game themselves: <why>`; the effects go on): Kiln's plain dim.
- With frame generation (OptiScaler, Streamline) Kiln's overlay does not draw, so there is neither menu nor backdrop (as before).

**Cost.** Nothing asked: nothing, as with no effect playing. Asked: one copy of the frame (as for an effect) and either the blur's steps (a
full-size read at half size, five small steps at a half, a quarter and an eighth, one full-size write of a filtered read, and the
exposure's 16x16 measure and its 2 KB copy to the host) or one full-size step for the dim. The blur's levels are RGBA16F, 24 MB at
3840x2160 with the smoothing's kept eighth (1 MB of it; 57 MB with the copy), freed 3 s after the last backdrop
or effect; its pipelines are built once, on a thread of their own, the first time a backdrop is asked for (frames pass through meanwhile).
GPU time per frame (`tests/test_gpu.py --bench`: frames back to back, the pass's own timestamps, median; the copy included):

| GPU | | 1920x1080 | 2560x1440 | 3840x2160 |
|---|---|---|---|---|
| NVIDIA RTX 3080 Ti | blurred | 0.08 ms | 0.13 ms | 0.27 ms |
| | dimmed (`KILN_SCREEN_BACKDROP_DIM`) | 0.05 ms | 0.09 ms | 0.18 ms |
| | one screen effect, for scale | 0.07 ms | 0.10 ms | 0.22 ms |
| AMD Raphael iGPU (RADV, 2 CUs) | blurred | 1.2 ms | 2.1 ms | 4.7 ms |
| | dimmed (`KILN_SCREEN_BACKDROP_DIM`) | 1.2 ms | 2.1 ms | 4.7 ms |
| | one screen effect | 1.7 ms | 3.1 ms | 7.0 ms |

The CPU, in the present: in the runner under the validation layer about 0.4 ms a frame blurred (eight steps recorded) and 0.25 ms
dimmed, against 0.2 ms for an effect.

On an integrated GPU the cost is the frame's memory traffic and the full-size colour maths, not the blur: the blur does its sums at half
size and less, and its full-size step is a filtered read, so it costs less than one screen effect and no more than the dim. At 4K the
weakest iGPU (AMD Raphael, 2 CUs) is over the 3 ms budget, so there the backdrop steps aside to Kiln's plain dim; at 1920x1080 and
2560x1440 it blurs. A stronger iGPU (a Steam Deck's 8 CUs at 1280x800, a Radeon 780M's 12) should be well under it (not measured).

C, for a native plugin with a full-screen UI of its own:
```c
if (s->header.size >= offsetof(KilnScreenApi, backdrop_status) + sizeof(void*)) {
    KilnScreenBackdrop b = kiln_screen_backdrop_defaults();  // BLUR, the game's frosted glass; b.mode = KILN_SCREEN_BACKDROP_DIM: dimmed only
    s->backdrop(owner, &b);                                  // while it is open (KILN_ERR_UNAVAILABLE: dim it yourself)
    s->backdrop(owner, NULL);                                // when it closes: it fades out
    KilnScreenBackdropStatus st = {sizeof st};
    s->backdrop_status(&st);                                 // st.available 0: dim it yourself; st.shown, st.gpu_ms, st.reason
}
```
One backdrop shows while any owner asks, with the latest call's parameters; `stop_owner` lets go of an owner's too.

## C (native plugins)
```c
const KilnScreenApi* s = api->service((KilnStr){KILN_SCREEN_SERVICE, 11}, KILN_SCREEN_VERSION);
KilnScreenEffect e = kiln_screen_effect_defaults();
e.fill[0] = e.fill[1] = e.fill[2] = 1.0f; e.fill[3] = 0.8f; e.seconds = 0; e.fade_out = 0.5f;
uint32_t h = s->play(owner, &e);
```
`status`, `play`, `stop`, `set_strength`, `is_playing`, `stop_owner` (call it when an owner goes away); `backdrop`, `backdrop_status`
([The backdrop](#the-backdrop-since-020-dev322)); `effect_info` (below). `kiln_screen.h` has the ranges.

`effect_info` (since 1.0, appended after the backdrop's slots) reads one effect back: `strength` (what it plays at: play's, or the last
`set_strength`, clamped as they were; not faded), `shown` (how much of it the last frame drawn showed, the strength then times where its
fade stood; 0 before its first frame), `phase` (`KILN_SCREEN_PHASE_WAITING`, `FADING_IN`, `HOLDING`, `FADING_OUT`, at that frame) and
`seconds_in` (from its first frame to that one). `KILN_ERR_NOT_FOUND` once it has ended; one fading out still answers, as `is_playing` says 1.
```c
if (s->header.size >= offsetof(KilnScreenApi, effect_info) + sizeof(void*)) {
    KilnScreenEffectInfo i = {sizeof i};
    if (s->effect_info(h, &i) == KILN_OK && i.phase == KILN_SCREEN_PHASE_HOLDING) { /* i.strength, i.shown */ }
}
```

kiln.ui's pre-overlay callback is open to other native services: `subscribe_pre_overlay(owner, fn, gone, user, &handle)`. `fn` gets the frame
(`KilnUiPreOverlay`: device, queue, swapchain, image, the game's semaphores, format, colour space, usage) and either submits its own work, waiting on
those semaphores and signalling its own, or returns false having touched nothing.

## Tests
```sh
native/services/screen/tests/run.sh                        # the effect list, the frame slots, the backdrop's asks and its exposure levelling (ASan, UBSan, TSan)
native/services/screen/tests/build.sh
python3 native/services/screen/tests/test_gpu.py --device NVIDIA --validate
python3 native/services/screen/tests/test_gpu.py --device RADV --validate
```
`test_gpu.py` runs the same `pass.cpp`, `core.cpp`, `chain.cpp`, `backdrop.cpp` and `exposure.cpp` as the DLL, headless, under the Khronos validation layer with
synchronization validation: every effect and combination against a reference written in Python on five swapchain formats, the fades reaching the pixels, a
real swapchain on `VK_EXT_headless_surface` where the driver offers one (with a resize), failures made by a wrapped `vkGetDeviceProcAddr` (each turns it off
and every later frame is the game's, byte for byte), fences that read as not signalled (each image's next frame drawn on its other frame slot, blurred
with a backdrop, then frames left alone and counted, no wait over 2 ms), the GPU really behind (every submission held back until the test lets it go: each
image's next two frames drawn with no wait and its third left alone after one wait of 2 ms, also with images handed out of order, and no held
frame's fence or command buffer used again), and the cost; `tests/test_frames.cpp` (in `run.sh`) checks the slot choice on its own, with a
model of the GPU running behind that skips frames with one slot per image and none with two. The backdrop: blurred and dimmed against the Python reference of every step on the five
formats (also at an odd size), the smoothing (a one-frame flash blended in by `1 - exp(-dt / 0.6)`, 0.3 s of a change at 20, 60 and 144 fps leaving
the same share of the old picture, a 2 s gap, a new showing, a dimmed frame, the device going away and a new size each starting from their own frame,
switched off and on again), an HDR highlight on HDR10 and scRGB, the strength and the fades blended in the swapchain's own values, an effect under it, the build waiting
and the frames after it the game's byte for byte, its levels freed and built again, the low-end rule (a tiny budget: blurred, stepped aside, a new
swapchain measured again, also after an idle release), no memory for the blur (dimmed only), a format that cannot blend (no fade), a backdrop that cannot be built (off, the effects go on). The
exposure levelling: the GPU's measurement against the Python reference on the five formats, the gain of every frame against a model of the
adaptation with its read back, the clamps for night and bright snow, the same level after a second at 30 and at 144 fps, a re-seed after
the menu was away, a flash moving it only a little, switched off and on, the dim not levelled; with the smoothing, the seeding frame
written over the kept eighth and a change blended into the levelled one. `--bench` times effect, blur and
dim back to back. `mods/tests/screen-test` on a dedicated server checks the blocks and the relay; with
`fixtures/screen_client.py` connected, `/screentest relay` checks every byte the relay sends.

### Manual test
`mods/tests/screen-test` on a client; lines `screen-test:` and `screen:` in `kiln.log`.

| Key | You should see | `kiln.log` |
|---|---|---|
| Ctrl+8 | A white flash with darker corners, gone in half a second. The game's picture exactly as before after it | `screen: #N plays`, the first time `screen: building the pass for swapchain …` and `screen: first frame drawn over the game's picture` |
| Ctrl+Shift+8 | The picture turns cold and paler with blue-dark corners over a second; again: it fades back over a second | `INFO cold: #N`, `INFO cold: stopping` |
| Ctrl+Alt+8 | Fade to black over 2 s, black for 1 s, back over 2 s. The HUD goes black too | `INFO fade: #N` |
| Ctrl+Alt+9 | Slightly brighter, tinted; again: it stops at once | `PASS eight play at once`, `PASS a ninth is refused` |
| Ctrl+Alt+0, hosting | Cold for 3 s, with a flash as it starts | `INFO frozen: applied to you for 3 s` |

The backdrop, in a world (no test mod needed):

| Do | You should see | `kiln.log` |
|---|---|---|
| Open Kiln's menu (pause menu **Mods**, or the menu key) | The world and the HUD behind it blur and darken over a fifth of a second, a little darker at the edges; Kiln's menu sharp on top. Closing it, the world comes back sharp | the first time `screen: backdrop built for WxH ...` and `screen: first backdrop drawn (blurred and dimmed, ...)` |
| Kiln settings, `blurBehindMenus` `DimOnly` | At once the world behind is sharp again, darkened by Kiln's plain layer (no vignette) | |
| `blurBehindMenus` `Off` | Kiln's menu keeps its plain dark layer; behind a Kiln screen or window the world is as it is | |
| HDR on (format 64) | As in SDR: no glowing sky or fire behind the menu, the same darkness | |
| A window that takes input of a mod made for mod API 0.2.35 or later | The world blurs behind it while it is open | |
| A window of a mod made before (a Ledger built for 0.2.34), the map's right-click menu | The world (the map) stays as it is behind it | |

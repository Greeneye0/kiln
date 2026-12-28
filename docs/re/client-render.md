# Client rendering and input (for kiln.ui)

Client Steam build 26404966 (`enshrouded.exe` sha256 `ce6fdba6…`), Proton GE-Proton11-11. Static analysis (python
capstone, `.pdata`, import tables), the client's own `enshrouded.log`, EMF 0.3.3's in-game notes (`ENGINE_MAP.md`,
"the in-game console"), and the Proton files. Observed at runtime with Kiln (GE-Proton, game build
1285601, windowed 1920x1280, XWayland): see "Runtime" at the end.
Service: `native/services/ui` (`kiln.ui`), managed `Kiln.Ui`; usage `docs/kiln/ui.md`.

## Renderer
| Fact | Evidence |
|---|---|
| Vulkan, loaded at run time | No `vulkan-1`/`d3d*`/`dxgi` import. `0xfe5750` calls the engine's LoadLibrary wrapper (`0xf50990`) with `"vulkan-1.dll"`, then GetProcAddress (`0xf4c6a0`) for `"vkGetInstanceProcAddr"`; everything else comes from vkGetInstanceProcAddr / vkGetDeviceProcAddr (strings `vkGetDeviceProcAddr`, `vkCreateSwapchainKHR`, `vkAcquireNextImageKHR`, `VK_KHR_swapchain`, `VK_KHR_win32_surface`, `VK_EXT_swapchain_colorspace`). |
| Present path | `vkQueuePresentKHR` on queue family 0 ("Selected Queue Family #0 for presentation" in the log). A DXGI-interop swapchain exists only behind the command-line flag `--enable-dxgi` (`0x908ba3`: parsed into `gameApp+0x130`; "Could not create the vulkan DXGI swap chain. Attempting to create a normal Vulkan swap chain."). The user's log has no DXGI lines. |
| Formats | "Selected format R8G8B8A8_unorm (37) as default sdr unorm format", "A2B10G10R10_unorm_pack32 (64) as default hdr unorm format". EMF saw the swapchain created as 37 then recreated as 64 with HDR on; HDR is off on the user's machine (`enableHdr: false`, monitors without HDR). |
| Device | one instance; at runtime the game creates **two** devices (the swapchain belongs to the first, with 3 queue families) — the static reading said one (`VK_KHR_swapchain`), RTX 3080 Ti selected (an AMD iGPU is enumerated too), DLSS (NGX) loaded. Debug layers named in strings (`VK_LAYER_KEEN_validation`, `VK_LAYER_KHRONOS_validation`) are not enabled in the release log. |
| Window | class `L"localWindowClass"` (UTF-16 at `.rdata 0x1db9860`), created with CreateWindowExW; the surface is `vkCreateWin32SurfaceKHR(hwnd)`. Manifest: PerMonitorV2 DPI aware. |

### Under Proton
- `vulkan-1.dll` in the prefix is Wine's thin loader: every export **forwards** to `winevulkan.dll`
  (`vkQueuePresentKHR -> winevulkan.vkQueuePresentKHR`, ...; checked with pefile on GE-Proton11-11's files).
- winevulkan's `vkGetDeviceProcAddr` hands out its own exported thunks, so the functions resolved through vulkan-1
  with GetProcAddress are exactly the functions the game calls. Inline hooks on them see every call, however the game
  obtained its pointers. Windows-side Vulkan layers are not supported by Wine's vulkan-1 (EMF's
  `VK_LAYER_EMF_console` approach works on Windows only); the Steam overlay is a Linux-side layer below winevulkan
  and does not interfere (`GameOverlayRenderer64.dll` is loaded in the process too; it did not get in the way).
- **The game unloads and reloads `vulkan-1.dll` / `winevulkan.dll` during start** (same base address, fresh code), so
  hooks installed at the first load vanish. kiln.ui re-checks after every `LoadLibraryExW` whether its hooks are still
  in place (the checked export's first 16 bytes equal what its patch wrote; the loader's unload notification for
  `vulkan-1.dll` marks them gone too) and reinstalls them on fresh code.
- **CrossOver on Apple Silicon** (not a supported platform; GitHub PR 413, measured by its author on CrossOver Preview
  27.0.0.41428): two of the facts above do not hold. GetProcAddress gives a 16-byte stub per winevulkan export while
  `vkGetInstanceProcAddr` / `vkGetDeviceProcAddr` hand out the functions behind the stubs, so hooks on the exports see
  nothing of the game; and kernelbase's `LoadLibraryW` does not pass the exported `LoadLibraryExW`, so the game's load of
  `vulkan-1.dll` (its wrapper calls `LoadLibraryW`) goes unseen. Kiln finds each out by itself: it hooks the two resolvers
  as on Windows when `vkGetInstanceProcAddr(NULL, "vkCreateInstance")` is another function of `winevulkan.dll` than the
  export (`vk_resolvers.h`), and `LoadLibraryW` / `LoadLibraryA` when a load through them does not reach its hook
  (`load_hook.h`). On x86-64 Wine and Proton neither happens: in Wine 11.23, UMU-Proton 10.0-4, GE-Proton 11-7, 11-11 and
  11-16 and Proton Experimental (12-22) all 252 to 254 entries of winevulkan's resolver tables are the exported addresses,
  and both loader functions jump to or call the exported `LoadLibraryExW`. Why CrossOver differs is not known for certain;
  an ARM64EC build of Wine's libraries has exactly such 16-byte export stubs **[hyp]**.
- **A real Vulkan loader in the prefix** (a player's two reports, KR-ZK2Q: Proton Experimental 11.0-20261221 and Proton
  11.0-3, ReShade added with LeShade): a native `vulkan-1.dll` in `system32` that the prefix loads in place of Wine's.
  LeShade sets a Vulkan game up that way (`scripts_core/script_vulkan.py` at its commit `e204f2d0d5`): LunarG's runtime
  1.4.341.0 into `system32`, ReShade's layer and the override `vulkan-1=native` into the prefix's registry, no launch
  option. All 14 addresses Kiln hooked in both `kiln.log`s are exports of that loader, at the same places in the file.
  Its exports are its own trampolines, `vkGetInstanceProcAddr(NULL, "vkCreateInstance")` hands out its own export (so
  the CrossOver test says no), and `vkGetDeviceProcAddr` hands out the driver's or a layer's functions, not the
  exports. Hooks on the exports alone saw that game's instance, device and surface, never its swapchain or a present,
  and nothing of Kiln's drew. Kiln tells it by where the export of `vkCreateInstance` lies (not in `winevulkan.dll`;
  `vk_hooks.h` `WineVulkan`) and takes the Windows way below. Checked with that loader on Wine 9.0 with a software
  driver (`test-load-hook-wine.sh`, `KILN_TEST_VULKAN_LOADER`): the device's `vkCreateSwapchainKHR` and
  `vkQueuePresentKHR` differ from the exports there, and are the exports with Wine's own `vulkan-1.dll`. The same file
  (same places) is a Windows player's loader, where Kiln draws with these hooks. Not seen in the game under Wine.
  Valve's Proton brings no such loader: the `vulkan-1.dll` of Experimental 11.0-20261221 is Wine's forwarder. An older
  Proton rebuilds a newer one's prefix, loader and override gone, so that switch alone can bring the windows back.
- **Windows (Khronos loader 1.4.309, checked on a real PC 2026-11-06):** the same probe-then-reload happens at the same
  base. The loader's exports are `jmp` thunks into its own image, so "the first byte is a jump" can't tell a fresh
  image from a hooked one (0.2.0-dev.10 kept dead hooks and never saw the real device). kiln.ui hooks the loader's
  exports (`vkCreateInstance`, `vkCreateDevice`, `vkDestroyDevice`, `vkGetDeviceQueue(2)`, the swapchain functions,
  `vkQueuePresentKHR`, `vkCreateWin32SurfaceKHR`) and wraps `vkGetInstanceProcAddr` / `vkGetDeviceProcAddr`, whose
  lookups hand out Kiln's functions; those call the exports' original code, so no call passes Kiln twice. The game
  takes its device functions from `vkGetDeviceProcAddr` (the loader case above shows it), not from the exports. The
  checked export is `vkGetInstanceProcAddr` there (checking another export than the hooked one re-hooked on every load
  and recursed until the stack overflowed: the 0.2.0-dev.10 start crash). Steam's overlay is an ordinary implicit layer
  there and patches nothing. EMF warns that RTSS restores vulkan-1's code after start; not seen yet.

### How kiln.ui draws
1. `kiln_plugin_main` (before the game's entry point): IAT patches for `SetCursorPos` / `ClipCursor` (below), and an
   inline hook on `kernelbase!LoadLibraryExW`. After the call that loaded `vulkan-1.dll` returns (outside the loader
   lock), Kiln resolves and hooks `vkCreateInstance`, `vkCreateDevice`, `vkDestroyDevice`, `vkGetDeviceQueue(2)`,
   `vkCreateWin32SurfaceKHR`, `vkCreateSwapchainKHR`, `vkDestroySwapchainKHR`, `vkQueuePresentKHR`.
2. `vkCreateSwapchainKHR`: adds `VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT` (retries without it if refused; the overlay is
   then off for that swapchain), records format, colour space, extent, window.
3. `vkQueuePresentKHR`: nothing to draw → the call passes through unchanged (no ImGui frame, no submit). Otherwise:
   per-image view + framebuffer + command buffer + fence + semaphore (created once per swapchain), a render pass that
   LOADs and keeps `PRESENT_SRC_KHR`, ImGui's frame, one submit on the present queue waiting on the game's semaphores
   (stage COLOR_ATTACHMENT_OUTPUT) and signalling Kiln's, then the real present waiting on Kiln's semaphore only.
   Before the overlay, subscribers of the pre-overlay callback (kiln.screen's full-screen effects) may submit their own work the same way: it waits
   on the game's semaphores, and the overlay and the present wait on its semaphore instead. `vkCreateSwapchainKHR` adds the usage they asked for
   (`TRANSFER_SRC` for kiln.screen) where the surface supports it.
4. Swapchain recreation (resize, minimise, V-sync, SDR↔HDR) retires the old overlay target before the create attempt.
   Old resources wait once for their fences (100 ms maximum); a timeout retains them and disables overlay drawing, not
   presentation. Only outstanding image submits participate; for object lifetime Vulkan counts a submit returning
   `DEVICE_LOST` as submitted too. The game's actual `vkDestroySwapchainKHR` waits once for those draws (including
   a retained generation), up to five seconds. If the
   deadline expires, Kiln logs and forwards the destroy without proving GPU completion; timeout is not device loss.
   If a present was not enqueued due to host/device OOM, one empty submit on the same queue waits on the final
   replacement semaphore and re-signals the original game waits for a retry, without a host wait. Recovery-submit
   failure is logged once. Device loss is ambiguous and an enqueued presentation error must not get a second wait.
   A submit fence alone cannot certify consumption of its own present semaphore. Kiln reclaims older
   generations after a fenced draw on a reacquired successor image in the same swapchain chain and on the same queue
   (the [Khronos recreation pattern](https://docs.vulkan.org/samples/latest/samples/api/swapchain_recreation/README.html)).
   Without that proof it keeps the semaphores until device teardown. Active and retired semaphores are bounded to 128
   per device; if no reservation fits, drawing stops rather than recycling a pending wait. Present-error targets (`OUT_OF_DATE`/`SURFACE_LOST`) are skipped until recreated, while `VK_SUBOPTIMAL_KHR` (a Vulkan success result) keeps drawing. Cached mod images and
   face batches survive normal recreation. A format or output-transfer
   change rebuilds ImGui's pipeline (`ImGui_ImplVulkan_CreateMainPipeline`). HDR10 and floating-point scRGB select
   200-nit fragment variants for ImGui and world faces (`shaders/overlay_color.glsl`); SDR keeps the original shaders.
   The faces' pipeline cache keys on both the pass and output mode. `vkDestroyDevice` shuts the ImGui backend down.
5. ImGui's texture uploads (font atlas and images) submit asynchronously on the frame's present queue (`ImGui_ImplVulkan_KilnSetQueue`
   each frame) using a 16-slot ring (each
   slot owns an isolated `VkCommandPool`, `VkCommandBuffer`, `VkFence`, and staging `VkBuffer`/`VkDeviceMemory` retired
   only once `vkGetFenceStatus` returns `VK_SUCCESS`, without calling `vkQueueWaitIdle`). When all slots are in flight
   on a slow GPU frame, pending creates/updates stay deferred to later frames instead of blocking or disabling the
   overlay, and a destroy waits until the texture's own uploads retired; deferred uncreated textures skip draw binding
   cleanly. When the game presents from another queue of the same family, a texture whose upload is still in flight on
   the earlier queue is neither drawn nor updated until that fence signals. Device teardown/shutdown drains in-flight
   upload fences for up to 5 s (retaining still-pending resources without freeing in use if the GPU is wedged).
   Queue-family/device migration still disables drawing instead of waiting for device idle inside present. Uploads run
   at the first frame and when images or new glyphs are needed. The font atlas and images are RGBA32 (width × height × 4 bytes), with
   a host-visible staging copy. Vertex/index buffers grow to the frame's geometry, aligned to the driver's requirements;
   the descriptor pool holds 1024 sampled-image sets plus ImGui's sampler reserve. The swapchain views/framebuffers do
   not allocate another full-screen colour image. With `VK_EXT_memory_budget` and memory-properties2 available, the
   overlay preflights each memory allocation's actual size on its selected heap (host staging/draw buffers are not
   charged to unrelated VRAM; missing/zero budget data fails open). Any failed backend call unwinds to the draw boundary:
   free partial resources, stop drawing for the session, no further GPU work or idle wait. In-flight resources remain
   until the game's device teardown, including across swapchain replacement/destruction. GPU name/local-memory size
   and the explicitly requested layers seen in create infos
   are logged once; implicit layers the overlay cannot see are not guessed.

## Input
| Fact | Evidence |
|---|---|
| Raw input for mouse and keyboard, flags 0 | `0xfa9f30` ("[input] Registering raw input devices for mouse+keyboard!") builds `RAWINPUTDEVICE {page 1, usage 2, flags 0}` and `{1, 6, 0}`: no `RIDEV_NOLEGACY`, so WM_KEYDOWN/WM_CHAR/WM_MOUSEMOVE are generated as well. |
| Read in the WndProc | imports `GetRawInputData` (no `GetRawInputBuffer`), `RegisterRawInputDevices`, `DispatchMessageW`, `PeekMessageW`; no `GetAsyncKeyState` / `GetKeyState`. EMF: a subclassed WndProc that swallows messages keeps keys and the mouse from the game. |
| Cursor | imports `SetCursorPos`, `ClipCursor`, `SetCursor` (mouse look recentres / confines the cursor). |

kiln.ui subclasses the window (`SetWindowLongPtrW(GWLP_WNDPROC)`, re-applied if the game sets its own again):
- Keys: from `WM_INPUT` (RAWKEYBOARD; falls back to WM_KEYDOWN if no raw keyboard ever arrives) → the Kiln menu key
  (default Insert) → key subscribers (Kiln.Ui key bindings). A consumed key's `WM_INPUT` press and its legacy
  messages are kept from the game.
- Mouse presses (0.2.0-dev.27): the middle and side buttons and each wheel notch go the same way, as `KilnUiKey`s
  (`KILN_UI_VK_WHEEL_*` for the wheel), to the key subscribers that ask for them (`subscribe_key_ex`,
  `KILN_UI_KEYS_MOUSE`, kiln.ui v7; without one nothing of this runs). The window gets each from `WM_INPUT` (RAWMOUSE flags, `usButtonData`) and as a
  message (`WM_XBUTTON*`, `WM_MBUTTON*`, `WM_MOUSEWHEEL`, `WM_MOUSEHWHEEL`); whichever comes first is dispatched and
  the other, its twin (same input and direction at the closest message time within 50 ms, wheel deltas reconciled),
  follows its decision (`native/services/ui/mouse_press.h`). Wine 11.0 stamps a record and its message with one time
  (`server/queue.c` `queue_mouse_message`: `raw_msg.time = time` and `alloc_hardware_message(..., time, ...)`), and
  merges a queued WM_MOUSEWHEEL with the next at the same cursor position across the WM_INPUT records between them
  (`merge_mousewheel`, `find_mouse_message` skips WM_INPUT; the merged message takes the later turn's time): two
  records then one +240 message, which the reconciliation counts as the two notches it is.
  A taken press is kept from the game in both forms: a record holding only it is kept whole; one with motion or other
  buttons is handed on and kiln.ui's hook on the game's `GetRawInputData` import slot (`input_install_iat`, with the
  cursor slots) takes the taken flags out of what the game reads. The game imports no `GetRawInputBuffer`; a module
  that reads raw input through its own import gets the record unedited. Windows' message times count in system ticks
  (10 to 16 ms), so a pair split across a tick boundary may be a tick apart; not seen in this game yet: kiln.log says
  once when a pair matched only through the 50 ms tolerance.
  Which of the two forms the game's camera zoom reads was not looked up: both are kept, so either way it does not see
  a taken notch. Not verified in a real game yet (guided check `ui.mouse-bindings`).
- Capture (Kiln menu open, or an interactive Kiln window): `WM_INPUT`, key presses, characters and mouse messages
  are kept from the game (`DefWindowProc` for raw input so the system frees it); key releases always pass (nothing
  stays held); Alt+F4 passes. The game's `SetCursorPos` calls are ignored and `ClipCursor` is lifted (the game's last
  rectangle is restored when capture ends); ImGui draws the cursor.
- Every window message ImGui cares about is queued and replayed into ImGui's Win32 backend on the render thread just
  before each frame (ImGui's IO is not thread-safe; the WndProc runs on the main thread, presents on the render
  thread).
- Key presses that a module of the game's process sends (`SendInput`, `keybd_event`, both inline-hooked from
  `input_install_iat`) while a Kiln text field has the keyboard (`io.WantTextInput`) never reach that field. Each one is
  recorded before the call goes on. The next key message of its key on the window thread (`WM_KEYDOWN` or
  `WM_SYSKEYDOWN`, with a raw record or without) takes the record, and that key message and its characters are not
  queued for ImGui (`native/services/ui/text_keep.h`). Raw records play no part: one may come ahead of an earlier
  press's key message, or not at all. Characters a module types (`KEYEVENTF_UNICODE`) are text and are not recorded.
  The game and the key subscribers get all of them as before. Why: ShroudLink's client add-on (0.8.1,
  `client/src/input.rs` `press_menu_key`) subclasses the window above Kiln and taps B by scan code (the game's backpack
  key) when its MODS key (the key players know as the one for its Assistants panel) goes down. With that key on T, every
  "t" typed in the Kiln menu's search came out "tb" (HadToRegister, 31.13). Input from other programs is not sent from
  the game's process, so it types as before. Under Wine/Proton the keyboard, Steam Input and Steam's on-screen keyboard
  reach the game through the Unix-side display driver, never user32's `SendInput`, so they type as before too.
- Native subscribers of `subscribe_window_input` (kiln.ui v5, [ui.md](../kiln/ui.md#c-native-plugins)) get the key,
  button and focus-loss records on the main thread as they arrive, before any of the above.

## Runtime (GE-Proton, build 1285601, windowed 1920x1280 under XWayland)
Verified, with a synthetic absolute pointer and a virtual keyboard:
1. Hooks, device, surface and swapchain lines in kiln.log (`swapchain 1920x1280 format 44 colour space 0`), first
   overlay frame drawn, game picture intact. Draw uses the swapchain's own device (per-device tracking): assuming
   "the newest device" crashed on the first draw (second launch), fixed.
2. The HUD line (fps, 154 fps while hosting) and toasts draw; nothing drawn → presents pass through.
3. Insert opens the Kiln menu (also in the main menu, where only the native fallback window exists because the
   managed host starts with a world). The WndProc is attached from the present hook once a second, so the menu key
   works before any overlay frame.
4. Keyboard capture: while the menu or an interactive window is open the player does not move; keys typed into a
   Kiln text field reach ImGui (`InputText`), not the game; no stuck keys after closing.
5. Mouse, game pointer free (main menu, pause menu): clicks, tabs, buttons, text fields, the Keys tab's remap work.
   **Wine delivers both `WM_INPUT` and the legacy button messages** for a click; kiln.ui replays raw buttons only
   until the window has delivered a legacy button message (otherwise every click reached ImGui twice and a Button
   toggled twice — seen and fixed).
6. Mouse, in game (game holds the pointer): the click arrives, but a synthetic absolute pointer move does not reach
   the game window (no `WM_MOUSEMOVE`, no raw motion), so the cursor stays where it was. A real mouse under the
   pointer lock produces raw relative motion; kiln.ui then moves its own cursor from the raw deltas when no
   `WM_MOUSEMOVE` came for 250 ms. **Verified with a real mouse:** Kiln windows opened by a key during play (the game screen stayed Play/1) counted
   1014 `WM_MOUSEMOVE`, 2251 raw and 10 clicks in 7 s. The synthetic pointer stays without motion there (join session: 0 raw in 26 s).
7. Not verified: resize / alt-tab / minimise / fullscreen toggle, HDR (format 64, expected too bright), Windows.

## The camera
Client 26430625 (`enshrouded.exe` sha256 `5d9ef2f1…`). Static (python capstone, sigdb_check); dev.28 client observations and corrected rendered-lens path are below.
Used by kiln.render (`sigdb/symbols/client.d/render.json`, feature `render.camera`; usage `docs/kiln/render.md`).
- **Where:** `0x3af340` fills the local player's `ClientPlayerInput` each client frame on the main thread
  ([client.md](client.md), "The camera, health-bar line of sight"). With `rbp` = the client game and `r14` = the
  `ClientPlayerInput`: `[rbp+0x5c8]` is the 3C camera object (null: the block is skipped); `0x3af4e5` calls the
  camera transform (`0xe98ea0`); `0x3af4f5..0x3af55b` store `ClientPlayerInput.camera` (`keen::ecs::ClientCamera`):
  | Offset in `ClientPlayerInput` | Field | Source in the camera object |
  |---|---|---|
  | +0x20 | position, `WorldPosition` (3 x int64, 32.32 fixed point metres) | transform |
  | +0x38 | rotation, quaternion x y z w (camera space to world; +z is the view direction) | transform |
  | +0x48 | distance (third-person, camera to pivot) | +0x14a4 |
  | +0x4c | fovY | +0x20c4 |
  | +0x50 | aspect | +0x20b8 |
  | +0x54 / +0x58 | near / far | +0x20bc / +0x20c0 |
- **kiln.render's hook:** a read-only mid hook at `0x3af578` (`lea r8, [rbp+0x2c68]`, after the call at `0x3af573`),
  reached by both branches; `r14` and `rbp` are unchanged there (`r14` is read again at `0x3af5a1`). kiln.rules'
  camera check hooks `0x3af55f` (a 7-byte instruction), so the two never overlap. The pattern captures every store's
  offset and fixes it, so a build with another layout turns the feature off.
- **Corrected 2026-11 (dev.28 RE) [static] [seen]:** constructor `0x8388df..0x8388fd` sets metadata
  aspect/near/far/FOV to 1.0/0.1/100.0/60.0, but live input metadata FOV is 1.13446 radians. `+0x20c4` is
  **not the rendered FOV**, and camera_update does not recompute it every step. The historical above-pi conversion
  is a kiln.render heuristic, not an engine units contract. Use the selected renderer lens below for visual projection.
- **Spaces:** left-handed, x east, y up, z north ([models.md](models.md)); `kiln.rules` rotates (0, 0, 1) by the
  camera's quaternion for the view direction (its glide pitch), which fixes the forward axis.
- **Not in it:** `player_camera_transform` (`0x2b7900`) adds camera shake (a glider wobble) to the render camera only.
- **Frame order and threads (verified statically on client 27410447):** one thread (`0x914bf0`) runs the whole frame:
  `BeginFrame` (`0x909d20`), app update (`0x880c20`, where input writer `0x3b3ed0` / `render/client.CameraWritten`
  `0x3b4108` runs *before* the client world's update moves the camera, and the renderer then selects its post-update,
  post-shake pose `0x882177`/`0x88218e` -> `0x8822aa..0x8822d4` at `renderer + 0x46a8b8`), app render (`0x866330` ->
  `0x867a90` -> `0x868410` -> `0x866630`, which builds the scene view from `[renderer + 0x46a8b8..0x46a8ff]` at
  `0x8666e8..0x86672d` and `0x866e44..0x866ebc` -> `0x867e50` -> `0xf7df0` -> `0x12dd40` `"render_renderView"`, then
  stores the projection descriptor and hits `camera/VisualFrameReady` at `0x86740f`), and `EndFrame` (`0x10384e0` ->
  `0x10383f0` -> `0x10149c0` -> `CmdExecute` -> `vkQueuePresentKHR` `0x101563a`). Because `CameraWritten` runs before
  the client update, its pose predates that frame's movement and its FOV is fixed.
- **Final-camera overlay alignment:** `kiln.render` (`native/services/ui/render.cpp`) also observes
  `camera/VisualFrameReady` (`camera.rendered_snapshot`) on the live client world's renderer, reading its pose, aspect,
  near, far and vertical FOV and stamping the snapshot with `vk_presents()` before `EndFrame` presents. Inside
  `hk_present` (`g_presents` incremented first), `render.cpp` selects the rendered snapshot when
  `stamp + 1 == vk_presents()` and fresh, keeping `distance` from `ClientPlayerInput.camera` and falling back to it
  otherwise. Not yet seen in a real game; covered by host tests (`render_host_test.cpp`). kiln.render copies under a
  mutex; readers try the mutex once and never block the frame thread.

## Camera control and final renderer selection (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Source: dev.28 dossier chapter 03, camera REPORT/VERIFY and sessions 1/2/4/5.
VERIFY confirmed the original 13 contracts with two corrections (update-context offset and basis rows); the later
chapter **refutes the original rendered-FOV target**. `[seen]` is the dossier's coordinator-run client evidence.
These are engine seams, not an implemented camera service.

### Authoritative mode control [static] [refl] [lab]

| Program, `void(ProgramContext*)` | S / C RVA | Effect |
|---|---|---|
| actor_camera | `0x77d20` / `0x264be0` | sequence camera events → ServerCameraControl; clears lock when no lock event remains |
| server_camera_control | `0xd6ff0` / `0x2eb050` | signed game-nanosecond expiry; clears at now>=end, INT64_MAX indefinite |
| network_camera_control | `0xc3980` / `0x2d79e0` | tracked SCC offsets 0/1/0x10 → NCC offsets 0/1/2; times do not replicate |
| player_camera_control | — / `0x2b5ee0` | consumes NCC, selects local mode, prepares update context |
| animated_camera | — / `0x303560` | another local ClientCameraControl pose writer |
| player_camera_transform | — / `0x2b7900` | samples pose, then adds stock shake/extra rotation |

Reflected layouts (both builds): SCC 32 B/align 8, lock bool `+0`, CameraId u8 `+1`, unlock Time `+8`,
CameraOverride u8 `+0x10`, override-end Time `+0x18`. NCC is **3 B/align 1** `{lock,id,override}`; it contains no
pose, target, FOV, distance or profile. Override enum: None 0 / BlinkLerpSpeed 1 / CameraTransitionLerpSpeed 2.
ClientCameraControl is 56 B: active id `+0`, three delay floats `+4/+8/+0xc`, position `+0x10`, quaternion `+0x28`.
There are 46 CameraIds (0..45); BuildingFirstPerson=34, Glider=22. NCC.override enters camera update context
**+0x100, not +0x168** (C `0x2b779a`, consumed `0xec502c`).

[lab] One SCC lock write was cleared by actor_camera within eight steps. Direct tracked NCC `{1,34,2}` appeared
in the game's per-player-format snapshot, but was overwritten on later steps. Maintain any override after game
writers each step; a one-shot SCC write is not durable. Snapshot construction alone was not peer delivery (the
shared snapshot/index ABI is in [network.md](network.md)). [seen, session 4] A maintained `{1,34,2}` on a real
player moved a **vanilla** client to first-person and handed back to third-person. This proves stock mode control,
not arbitrary vanilla-client camera transport.

### Shared camera versus render-only output [static], observations [seen]

`void camera_update(Camera3C*,const CameraUpdateContext*)` C `0xec4f60` runs from the ECS program, not Present.
`void camera_transform(WorldTransform* out,const Camera3C*)` C `0xe98ea0` writes 52 meaningful bytes of 56-byte,
align-8 output: signed 32.32 XYZ `+0`, quaternion `+0x18`, scale float3 `+0x28`; padding `+0x34` untouched.
Exactly two direct call continuations: render `0x2b7a37`, input `0x3af4ea`. Render output is **before stock shake**;
shake update `0xec02e0` operates on camera `+0x1508`, then player_camera_transform adds it to the render singleton.

Corrected 2026-11: camera `+0x14b0/+0x14c0/+0x14d0` are **float4 basis rows, not three quaternions**.
Pivot `+0x1468`, offset float3 `+0x148c`, distance `+0x14a4`; negative angles `+0x1498/+0x149c/+0x14a0` rotate about
rows 1/0/2, then the matrix is converted to the output quaternion. Those angles are updated each step.

[seen] Session 1's render-only transform substitution raised render Y by 5 m while input Y stayed unchanged;
Update and both consumers ran on thread 392. Distance/height and shake were visible, but the scalar profile also
changed shared input fields: it is **not** proof of a fully visual-only profile. Session 2 saw world/camera addresses
reused across generations (STARTED 1 → STOPPING 2 → STARTED 3); pointer equality is not lifetime identity.

### Rendered vertical FOV and final snapshot [static], FOV primitive [seen]

Session 2 wrote `+0x20c4=0.698132` radians with unchanged framing: **refuted as rendered-FOV control**. Session 1's
40/75 degree writes and subjective zoom were invalid evidence. Saving/restoring that metadata can clobber settings;
the game does not refresh it on each update.

Mode evaluator C `0xe76340` reads config `+0x368` in degrees, multiplies by pi/180 and writes pose `+0x14`.
Blend `0xe85b20` accumulates this into Camera3C `+0x4c`. Camera3C is embedded at renderer `+0x467300` and exported
to clientGame `+0x5c8`; thus active mode FOV is renderer `+0x46734c`. Extraction `0x87a290` selects active/fallback
pose/lens; fallback is 65° in radians.

- **Selection MID C `0x87b9fd`**: R13=renderer, XMM6.low=selected vertical radians; original instruction
  `movss [r13+0x4672e8],xmm6`. Preserve upper lanes/registers and execute the store. Selected WorldTransform is
  renderer `+0x4672a8`. This is a register-site hook, not a guessed whole-function C++ prototype.
- **Final acquisition MID C `0x86098f`**: RSI=renderer, after descriptor stores. Read selected pose `+0x4672a8`,
  aspect `+0x4693b8`, near/far `+0x4693bc/+0x4693c0`, vertical-radian FOV `+0x4693c4`. Descriptor prefix
  `+0x4693b4` has kind=0. This captures logical unjittered geometry, not pixel TAA/postprocess distortion.
- `const WorldTransform* selected_client_pose(const ClientGame*)` C `0x3aaaf0` returns clientGame `+0x5d0`, the
  **post-shake** singleton selected by extraction. It is not the earlier transform-call result.
- `float* perspective_raw(float out[16],float fovY,float aspect,float near,float far)` C `0xf6a050`: RCX/XMM1/
  XMM2/XMM3/stack argument 5, returns out. Computes `1/tan(fovY/2)`; out[5]=vertical scale, out[0]=scale/aspect.
  It and descriptor wrapper `0xf69ae0` are inspection anchors, not qualified arbitrary-thread calls.

[seen, session 4 joined client] The corrected selection MID gave visible narrow/wide views for 0.698132/1.309
radians; releasing the request used fresh game output, without saved-lens restoration. **Final acquisition and
combined renderer-only follow/profile were still static/unseen** (C11/C9); server visual RPC/host routing was not
proved. Never call game methods or managed callbacks from these renderer MID hooks.

### Bounds, profiles and ownership [static] [refl] [data]

Camera3C total sizeof/alignment is unknown; referenced timestamp establishes only minimum extent `0x161b0`.
Do not allocate/clone/memcpy the opaque camera or renderer. Diagnostic camera regions: mode `[0x38,0x88)`,
transform `[0x1468,0x14e0)`, input metadata `[0x20b8,0x20c8)`, profile table/owner `[0x2558,0x161b0)`.
Renderer borrowed regions: world identity `[0x1d0,0x1d8)`, pose `[0x4672a8,0x4672e0)`, near/far/FOV
`[0x4672e0,0x4672ec)`, descriptor `[0x4693b4,0x4693c8)`. These are known field ranges, not sizeof contracts.
Discard pointers before return; follow poses use copied RenderTransform (176 B), not retained ECS pointers.

Optional resource methods: C `0xe75ef0` `u8 apply(Camera3C*,const CameraStatesOverrideConfig*,u32 tag,s64 now)`;
C `0xeb0250` `u8 remove(Camera3C*,u32 tag,s64 now)`, bool in AL. Apply synchronously copies configs into
`camera+0x2558+id*0x6e0`; mask `+0x16198`, owner `+0x161a0`, timestamp `+0x161a8`. **One owner, no stack.**
Caller must validate nonempty relative array, all ids<46, unique **nonzero** tag and empty existing mask. Engine
has no id bound: id>=46 overwrites mask/owner/beyond; bit selection wraps mod 64. Same-tag apply is refused even
with empty mask; remove requires matching owner/nonempty mask and resets owner=0. Never trample another owner.

CameraStatesOverrideConfig is 8 B with relative BlobArray; CameraStateConfig stride 0x6e8 (id `+0`, config `+8`),
CameraModifierConfig 0x6e0. Distance config `+0x300`, FOV `+0x368`, offset `+0x36c`; distance settings 32 B
(start/end `+4/+8`, Time `+0x10`), FOV float degrees, offset local float3/worldY `+0/+0xc`.
CombatLifetimeCameraOverride is 20 B (resource GUID `+0`, wasApplied bool `+0x10`); consumer C `0x2b5ba0`.
Fog Dragon resource `d798778e-fc58-433c-b936-50b57b703042` changes only modes 5/6/14: 10–16 m, 50°, worldY+3.
It is combat-state-driven, not a generic per-player mount profile. Actor camera spans are baked sequence events;
collector C `0x2aef70` is not a network profile receiver.

[seen, session 5] Stock camera sat inside/under the 0.3-scale Fog Dragon at 10–25 m/s, rider height 2.6 m.
Collider self-hit versus short boom/pivot is **[inferred]**, not isolated. No size-aware rendered mount profile or
collision exclusion was tested. Full configuration layouts, scratch signatures (`camera/VisualFrameReady`,
`camera/RenderPoseGetter`) and proposed profile/transport designs remain in dossier chapter 03.


## Shared water textures (clients 27234833 and 27410447)

Static client 27234833 image `598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6` and its
unmodified KFC. The RVAs below refer to this build. There was no visual observation.

- `WaterVoxelMaterialResolvedList` describes a 16-byte GUID with no standalone entries in this archive.
  `MaterialFeedbackCollectionResource` fields at +88 and +104 point to the two
  `WaterSurfaceEffectMaterialResource` rows for players and enemies. Each has two knee-height thresholds,
  nine 36-byte sound/effect records and VFX references. The lookups in `0xee4fe0` use type `0xfae9a8b8`.
- The one `RenderResources.water` field at +128 names `4ae2414d-c834-49b5-9321-0d45ae5a9b83`.
  Its `RenderWaterResource` (type `0x3d429775`, part 0) has nine image references and the float
  `causticsNormalization` at +16. Each image GUID appeared once in the 92,960 resource payloads, in that
  record itself. None has a standalone resource key. Changing those references cannot select another cooked part.
- The setup at `0x1eea40` loads the same 16-byte GUID at `0x1548070`, calls `0x10a9120` with the water
  key and stores the handle at +0x60. The refresh at `0x1fc5a0` reads that handle, resolves it at
  `0x1fc619` and compares the returned revision with +0x64. On change, it copies the float to +0x6c
  and makes nine requests to `0x18b020`. Each request uses **the same GUID**, type
  `keen::RenderTextureResource` (`0x3002d39d`) and one part from `keen::RenderWaterTexture`. Each old
  handle is released through `0x18c480`. The replacement handles go to +0x68 and +0x70 through +0x8c.
- All nine debug names match the reflected enum names with the first letter lowercased. Each part has its
  own content hash, a non-tiled, non-bindless 2D texture and a full mip chain. Four normal maps use BC5
  UNORM and the other five use BC4 UNORM. These textures can use the existing client PNG override path.
  The renderer keeps a shared set, so a replacement affects all users of the slot. The request sequence
  gives no per-lake selector or cache refresh guarantee.

Hotfix 9 client 27410447 (`189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478`)
loads the GUID from `0x15480b0` and calls `0x10a91f0` at `0x1eeb38`. The nine request sites, acquire
target, reflected names and part numbers match 27234833. The KFC indices differ, but the water record
and nine texture records are byte-identical. Each texture's content hash occurs once across all 92,960
resource payloads on each build. The archived copies lack the streamed pixel data.

[Asset guide](../kiln/services/assets.md#water-textures) lists the slots and formats. For a port, run
`python3 -I native/services/assets/tests/water_texture_test.py --exe <archived-client> --game <archive-directory>`
for each matching pair. It checks the setup, all nine acquire sites, reflected values, texture keys,
encoder format numbers, channel mappings, content sizes and mip ranges. The part numbers and owner above
are evidence for these builds. Managed code resolves both on the running client.

## Highlight groups (outlines)

Client 26430625 (`enshrouded.exe` sha256 `5d9ef2f1…`, svn 1287369). Static (python capstone, the exe's reflection,
`tools/kfc` over the game's data, the program catalog `sigdb/programs/client/`). Used by kiln.render v2's outlines
(`sigdb/symbols/client.d/outline.json`, feature `ui.world_outline`; usage [../kiln/render.md](../kiln/render.md)).
The approach (the setter, the group byte, recolouring a group at its palette conversion) was first shown by GreeneyeDS'
Quick Deposit and Find (MIT, `github.com/Greeneye0/enshrouded-quick-deposit` `src/glow.cpp`); everything below was
read again on this build.

### The groups and who uses them [refl] [data] [static]
`keen::HighlightColorIndex` (u8 enum): NoHighlight 0, InvalidState 1, ValidState 2, MutedState 3, Group1 4, Group2 5,
Group3 6, Group4 7. Each render instance carries one; the renderer colours it from the palette below.

| Group | Palette colour (RenderSystemResource `14bcd18f-…`) | Who sets it in the vanilla game |
|---|---|---|
| 0 NoHighlight | none | every model at creation: `static_render_model` (an INIT program) sets 0 on each model it makes; `dynamic_render_model` sets the entity's `HighlightColor` index or 0 when it makes a model |
| 1 InvalidState | 0xFF0000FF, red (255, 0, 0) | the building cursor: `client_cursor_entity` writes the hovered entity's `keen::ecs::HighlightColor` from `ClientCursor.highlightColorInvalid` (+0xc9, default 1) |
| 2 ValidState | 0xFFFFA378, light blue (120, 163, 255) | the same, `highlightColorValid` (+0xc8, default 2) |
| 3 MutedState | 0xFFD9D9D9, grey (217) | the same, `highlightColorMuted` (+0xca, default 3) |
| 4..6 Group1..3 | 0 (transparent: nothing shows) | nobody: no code path writes them, no template carries them |
| 7 Group4 | 0xFF0382FF, orange (255, 130, 3) | nobody in the game itself |

- `keen::Color` is 0xAABBGGRR (red in the low byte). `keen::HighlightColorPaletteSettings` (36 B): `highlightAmount` f32
  (1.0), `highlightIntensity` f32 (2.5), then the seven colours (invalid, valid, muted, group1..4) at +8..+32. It is
  `keen::RenderSystemResource.highlightColorPalette` at +0x44 (the resource is 304 B), so group g's colour sits at
  resource +0x48 + 4·g.
- The only template that carries `HighlightColor` is `ConstructionCursor` (`ed7072de-…`, the placement preview);
  no storage chest or other prop does (`kfc find-templates . --components`).
- `keen::CursorConfig.highlightHoveredEntity` (+84, a bool in the cursor's data) switches the cursor's hover highlight per
  cursor type.
- Other tools on this build: Greeneye's Quick Deposit uses group 6 (Group3) and recolours it green by redirecting the
  group-6 conversion calls; Find uses group 7 (Group4) and recolours it through the converter. The Worst Map Mod (1.5.1,
  `src/chest_glow.inl`) uses 4, 5 and 7: 7 for what it lights, 4 (red, fighting) and 5 (amber, alerted) for its copies of
  living creatures. It redirects the four conversion calls of Group1 and Group2 and answers its own two colours there while
  it has any such copy, whatever colour the call was given; it sets the group of each copy again at every pass. A call that
  is no `E8` when it loads it leaves alone, and then has no colours of its own.
  The game itself never sets 6 or 7 either. Kiln takes 4 and 5, and since 1.0 also 6 and 7 while it has seen no other tool
  set them. It watches SetGroups and reads the group bytes of the instances it looks at, while more colours are asked for
  than 4 and 5 can show, or while one of the four calls of Group1 and Group2 is redirected (looked at with the first outline
  and every 30 client steps after it). A tool that sets one gets it back at once.

### Where the group lives and how it is set [static]
- A model's handle is `keen::ecs::ModelComponent.modelHandle` (u32 = generation << 24 | index) on the entity in the client
  world. `Instance(renderer, handle, checked)` (`0xf8420`): null for 0 or a generation that does not match the slot's
  (renderer +0x1c8, one byte per slot: the instance was destroyed, the handle is stale); else renderer +0x1b0 + index ·
  0x1b0 (instances are 432 B). The group byte is the instance's +0x78 (`outline/inst.group`).
- `SetGroups(renderer, Span<u32>* handles, Span<u8>* groups)` (`0x112ad0`): per handle, Instance(checked); when the byte
  differs it is written and the instance marked dirty (`0xf85d0`, flag 2: the renderer packs the group into
  `keen::RenderInstanceData.highlightColorPaletteIndexTransparency` (+40) for the GPU). The render programs call it through
  RenderScene's forwarder (`0xf6e90`: `mov rcx, [rcx+0x98]; jmp SetGroups`, `outline/scene.renderer` = 0x98), one of a
  run of identical forwarders, which is why sigdb finds it by its callers.
- Its six callers: `dynamic_render_model` (`0x309975`), `static_render_model` (`0x319e24`), `render_voxel_model`
  (`0x315ed8`, the voxel model's `HighlightColor` or 0), `render_collection_models` (`0x3147f9`), and two functions
  outside a program (`0x38796c`, `0x38a01e`). Every one runs inside a program that holds `RenderScene` for writing
  (sys_write, not parallel), so no two of them run at once.
- `dynamic_render_model` (client, CHUNKED, every step; entities with any of ClientToggleState, Hide, HighlightColor,
  ModelDynamic, Transparency): makes or remakes the model when needed; destroys it while the entity is hidden; calls the
  setter when it made the model, when `HighlightColor` is non-zero (every step), or when Transparency differs from 0.
  A zero `HighlightColor` on an existing model does not reset its group. `static_render_model` (client, INIT; the
  entities with none of those) runs once per entity as it enters the query and sets group 0. Chests, stations and NPCs
  have ClientToggleState or ModelDynamic and are dynamic; plain props are static.
- Voxel models (`VoxelModel`, `render_voxel_model`) and the terrain are not ModelComponent instances: Kiln's outlines do
  not reach them.

### The palette [static]
Two render functions (`0x123e80`, `0x13fef0`, the render thread, once per frame each) read the palette from the
resource (rbx) and convert each colour with `ColorConvert(float4* out, u32 colour)` (`0x125b80`): `mov edx, [rbx+0x4c..0x64];
call ColorConvert`, then scale by the intensity into the frame's constants (16 bytes per group). Kiln's mid hooks sit right after
the calls for Group1 (`[rbx+0x58]`) and Group2 (`[rbx+0x5c]`) in both functions (`outline/Palette0.Group1Linear` ...
`outline/Palette1.Group2Linear`) and replace the converted colour with Kiln's (pulsed by time) while Kiln uses the group;
otherwise what the call returned passes: the game's transparent entry, or the colour of a tool that redirected the call.
Before 1.0 they sat on the calls (`outline/Palette0.Group1` ... `outline/Palette1.Group2`) and replaced edx: a redirected
call then dropped Kiln's colour, and a tool that loaded later found no `E8` to redirect. On 27410447 the four places are
RVAs `12633f`, `12639d`, `142444` and `1424ae`. On 27410447 and 27234833 the optional Group3 and Group4 taps
(`outline/Palette0.Group3` through `outline/Palette1.Group4`, feature `ui.world_outline.colors`) sit after the calls
to `0x127510`, at RVAs `1263f8`, `126454`, `14250e` and `142571`. The converter takes RCX (output) and EDX (colour);
it is the plain sRGB curve (x / 12.92 up to 0.04045, else ((x + 0.055) / 1.055)^2.4; alpha / 255), which Kiln applies itself.
The game loads the returned float4 with `movups xmm3,[rax]`. Only XMM3 changes, at `mulss xmm0,xmm3`, before the game
applies intensity. No stack argument or palette resource changes. This leaves the calls free for other tools.
A third requested colour, or a tool's model in group 4 or 5, starts these taps and the watch on SetGroups. For 6 and 7 a
redirected conversion or an observed tool group keeps that colour out of use. For 4 and 5 only a tool's model in the group
does, until 60 stage steps after the last one is gone: Kiln's colour is set after the redirect. A tool that lit an unrelated model before the watch and never changes it or redirects a
conversion cannot be identified from this setter alone.

### Through walls
The group is a property of the instance drawn with the model (`RenderInstanceData`), so the highlight is depth-tested
with it: what stands in front hides it. No palette field or instance flag draws it through walls on this build
(`keen::GpuCulling2HighlightType` None/Mesh/Model/Batch is the culling debug view). Quick Deposit draws its own
silhouettes in the UI for that. Kiln (0.2.0-dev.30.5, `OutlineOptions.ThroughWalls`) does the same in its own way: kiln.render
reads the request's entity position from its `keen::ecs::RenderTransform` (176 bytes, the first WorldTransform's three
32.32 fixed-point metres, as kiln.markers' client anchors) through kiln.world's ECS snapshot at each client Pre, and
Kiln.Ui projects a box there and draws its hull on its UI layer. The model's own bounds (the 432-byte render instance's)
were not mapped: the box is a fixed 1.2 m.

### A second instance of a creature's model [static]
Client 27410447, since 1.0 (`KILN_RENDER_OUTLINE_COPY`, feature `ui.world_outline.copies`; addresses in
`sigdb/symbols/client.d/outline.json`). No depth-free pass takes a highlight (above), so a creature's moving shape needs a
second instance that stands in front of the walls:
- The renderer makes an instance from a model GUID, which the model resource keeps at +0x18, and destroys it by handle. A
  handle whose generation no longer matches gives no instance (above), so a stale one reaches nothing.
- An instance names the animation it is skinned with at +0x130. A second instance with the same value takes the same bone
  matrices: nothing is animated twice.
- The copy's place: each point p of the source goes to eye + k (p - eye), with one factor k below 1 for the whole model.
  Every point stays on its ray from the eye, so the copy covers the same pixels, nearer. A uniform scale and a new origin
  do that, without a change to the bones. It is set before the frame's instances are packed (`render.instanceStage`) with
  the camera of that frame; making, binding and removing happen in Kiln's stage on the client step.
- Not read: whether the copy is left out of the shadow passes. It is a small model near the camera, so a small shadow is
  possible.

### Does Kiln's own silhouette follow a fast camera? [static] [host test]
Yes, by reading; nothing was changed in 1.0. `render.cpp` `snapshot()` projects with the camera the game captured at the
end of the visual frame that is being presented (its stamp is the number of the present under way), not with the one
before. Only when that capture is missing does it take the player's input camera, which can be a frame off. The host test
"visual camera alignment and fallback checks" covers both. See "Final-camera overlay alignment".

### Open (real-game checks)
- The living copy (1.0): its look close to a wall and at the near plane, its shadow, its cost with many, the end at a death.
- Four colours at once, and Quick Deposit, Find or The Worst Map Mod taking a group back.
- Hover an outlined dynamic entity (a chest) with the building cursor, then move away: does Kiln's outline come back, or
  does the cursor leave a stale ValidState on it (a zero `HighlightColor` does not reset the group, above)?
- Two palette functions: which passes they feed (both are hooked).
- A model with a non-zero `Transparency` (a prop the camera fades) goes through the setter every step (above; the group
  it is given then was not read: presumably its `HighlightColor` index or 0). With "game-first" Kiln applies its groups
  in the first slice of the step only, so such a model, when it lies in a later slice, may show no outline while it
  fades ("mods-first" applies again in each slice). Seen in the game: not yet.

## Held-weapon mesh glow (client 27410447)

Client Steam build 27410447 (`enshrouded.exe` sha256 `189a2b130a91ebcd…`, hotfix 9) and archived clients 26430625..27234833.
Static analysis (python capstone, `pefile`, KFC template/material/shader survey over all 1,516 SPIR-V modules in
`enshrouded.kfc`, verified with `spirv-val --target-env vulkan1.2 --scalar-block-layout`). Used by `kiln.render`
(`sigdb/symbols/client.d/outline.json`, feature `ui.mesh_glow`, `native/services/ui/mesh_glow*`) and `Kiln.Visuals`
(`Visuals.SetHeldGlow` / `Visuals.ClearHeldGlow`, `kiln#325`, since 0.2.0-dev.33.10).

### RenderInstanceData packing and unused bits [static] [data]
- On client 27410447: `outline/SetGroups` = `0x114190`, `outline/Instance` = `0xf99a0`, `outline/MarkDirty` = `0xf9b50`
  (`void(Renderer* rcx, void* inst rdx, uint8_t flags r8b)`), `outline/SceneSetGroups` = `0xf8410`
  (`outline/scene.renderer` = `0x98`).
- The per-instance GPU upload packer (`0x1173b0`, called on the render thread for dirty instances with flag bit `2`)
  populates a 128-byte `keen::RenderInstanceData` struct on the stack (`[rsp+0x50]`) and calls `UploadInstance` at
  `outline/InstanceUpload` = `0x117d18` (pattern starts at `0x117d01`, offset `+23`; matches uniquely on all six archived
  client builds 26430625..27410447). At the call site, `r15` is `Renderer*`, `edx` is the instance index, and `r9` points
  to the populated 128-byte `RenderInstanceData` on the stack.
- An audit of all 74 graphics pipelines and all 1,516 SPIR-V shaders in `enshrouded.kfc` confirms 23 bits in
  `RenderInstanceData` are zero-initialized by the packer and never read by any vanilla shader:
  - Member 3 (`+40`, `highlightColorPaletteIndexTransparency`): bits `0..7` hold the highlight palette index, bits `24..31`
    hold quantized transparency; **bits `8..23` (16 bits)** are unused (`RGB565`: B5 = bits `8..12`, G6 = bits `13..18`,
    R5 = bits `19..23`).
  - Member 4 (`+44`, flags): bit `0` is read by vertex/mesh shaders and left untouched; **bits `1..7` (7 bits)** are
    unused (nonlinear HDR intensity `(u / 127)^2 * 16.0`, range `0..16`, `0` = glow off).
- Because the mid-hook (`render.instanceUpload.tap_upload`) edits only the 23 unused bits of the transient stack buffer
  immediately before `UploadInstance` without touching the 432-byte CPU `RenderInstance`, vanilla highlight groups (0..7),
  transparency, dissolve, and Greeneye's groups 6/7 are completely unaffected.

### G-buffer fragment shaders [data] [static]
- All dynamic world weapon meshes draw through four distinct SPIR-V fragment shaders across 12 pipeline variants:
  `Model_GBuffer_[DoubleSided_]GpuCulling2_{Instanced,Meshlet,MeshletEmulation_Instanced}`.
- Each variant computes emissive output (`%emPhi`) and applies scene exposure compensation (`ubo[18][5]`, structurally
  identified via `FMix(1.0, exposure, _)`). `native/services/ui/mesh_glow_patch.h` structurally matches these shaders
  (verifying member 3 bits `8..23` and member 4 bits `1..7` are unread) and injects an exposure-compensated Fresnel
  core+rim glow right after `%emPhi`:
  `emissive += rgbLinear * (hdr * (0.35 + 0.65 * (1 - clamp(|dot(N, normalize(V))|, 0, 1))^2) * exposure)`.
- Tested offline across all 1,516 SPIR-V modules in `C-27410447`: 1,502 rejected in the fast preamble, 2 billboard
  G-buffer shaders rejected (`no_site`), and all 12/12 `Model_GBuffer_*GpuCulling2*` variants patched with
  `m3_off=40, m4_off=44` and passed `spirv-val --target-env vulkan1.2 --scalar-block-layout`.
- Why not `SetEmissiveFactor` or `SpecialAbilityChargeFx`? 246/336 (73%) weapon materials lack an `emissiveMap` (so
  emissive-factor scaling has no effect on unlit steel/wood), and `SpecialAbilityChargeFx` (`#259`) triggers a 10-second
  local particle burst on `Root` rather than a lasting per-mesh shader glow.

### Held-weapon ECS attachment resolution [data] [refl]
- Across all `Visuals_*` templates in `enshrouded.kfc`, 471/471 held weapons (`keen::AttachmentSlot::HandR` or `HandL`,
  covering 1H/2H melee weapons, bows, staves, wands, tools, and dual-wield daggers) carry `VisualEquipment`,
  `DespawnLink`, `SlotAttachment`, `Hide`, and `ModelComponent` (shields use `ArmL` and are excluded).
- Dual-wield daggers use a 2-hop `DespawnLink` chain (`blade -> wrapper -> player`). `native/services/ui/mesh_glow.cpp`
  observes `DespawnLink.parentEntityId` after `local_visual_equipment_hide`, records `HandR`/`HandL` after
  `slot_attachment`, and walks 1–2 hops inside an After stage on `dynamic_render_model` (which owns `RenderScene`),
  calling `outlineInstance` + `outlineMarkDirty(renderer, inst, 2)` only when a weapon's packed glow changes or clears.
- Real-game visual observation on a live Vulkan client remains unverified (unit/ASan/UBSan/`spirv-val` + 6-build sigdb
  verified).

## Whole-character overlay (client 27410447)

Used by `kiln.render` (`native/services/ui/overlay*`, `shaders/model_overlay.frag`, `ui.model_overlay`) and `Kiln.Visuals`
(`Visuals.SetOverlay`, since 1.0). Static analysis and a headless GPU run; nothing here was observed on a live client.
Addresses are evidence; code resolves them by sigdb patterns.

### The game's wet look [static] [data]
A GPU simulation with no value per character on the CPU: the instance packer (`0x1175c0`) writes `dynamicWetnessOffset`,
`weather_dynamic_wetness.gpc` updates one sample per joint (rain map, shelter height, water surface), the vertex shader
blends the samples by skin weight, and the fragment shader darkens albedo by porosity and lowers roughness. A mod can't
set it and it has no texture, so the overlay does the same two things in the same shader, after the weather.

### Instance bytes [static] [data]
`RenderInstanceData.albedoTintDefaultColors[3]` is at `+0x60`. An audit of all 1,502 shader modules (1,144 distinct)
finds that only the four G-buffer fragment shaders read these words, and only their RGB bytes; the upload copies the struct
whole. The game's own data can be nonzero there (`0xffffffff`), so the top bytes count only behind a tag Kiln wrote: the
23 glow bits, which the game leaves zero.

### Shader inputs [data]
In all four `Model_GBuffer_*GpuCulling2*` modules the last four inputs by Location are vec4 (bind-pose position,
normal.x), vec2 (normal.yz), vec3 and float (wetness); the location numbers differ between variants. Outputs 0 to 2
(albedo and AO; octahedral normal, roughness; metal, reflectance, translucency, flags) are stored by consecutive
`OpStore` in the last block. Set 4 binding 0 is the bindless `image2D[32768]`; set 2 has one sampler (linear, wrap). The
vertex and mesh shaders pass the raw bind-pose position in metres and the raw normal, and every skinned piece of a
character shares one skeleton and bind pose, so a projection in that space runs seamlessly over body and armour.

### Bindless table [static] [log]
- `bind(device, slot, texture*)` (`0x1045170`) writes the slot and a dirty bit with no lock and no atomics, so Kiln binds
  only from the thread the UI binds from.
- `AllocateBindlessRange(device, 0, count)` (`0xfea160`) returns `{base, count}`, first fit; `{0, 0}` and a log line when
  no range fits. 32,768 slots; player logs show 26,632 to 32,767 (6,136 slots) free.
- The end of frame ORs dirty bits into every frame context's pending set, so rebinding a slot with frames in flight is
  safe.
- Older supported clients (27054636 to 27234833) have the same code; 26430625 has other field offsets, which the patterns
  capture.

### Which instances [static] [data] [refl]
`RenderEquipment.modelHandles` (24, at `+0`: body parts, armour, rings, shield, main hand), written by
`render_equipment_models_ag2`; attached items are child entities with `ModelComponent`, `SlotAttachment` and `DespawnLink`
up to the character, one or two links; a plain creature has its own `ModelComponent.modelHandle` in
`dynamic_render_model`. Inventory and character-editor previews are separate instances and are not covered.


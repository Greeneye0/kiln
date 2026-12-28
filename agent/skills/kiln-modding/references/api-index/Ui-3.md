# Ui (Kiln.Ui): part 3 of 7

## PadInput `0.2.22` — The game controllers, read only: what the game's last poll of each read (the game polls XInput every frame), for a mod that follows the sticks or the triggers rather...
- `static Available { get; } -> bool` — True where Kiln reads the controllers: a game client whose Kiln has kiln.ui.input, once Kiln sees the game's XInput...
- `const Controllers = 4 -> int` — How many controllers XInput has: 0 to 3.
- `static OnTouchpad(Action<PadTouch> handler) -> IDisposable` `0.2.61` — Calls `handler` with each change of every controller's touchpad (`PadTouch.Controller` says which), in order, on the...
- `static Read(int controller = 0) -> PadState` — Controller `controller` (0 to 3) as the game's last poll read it; not `PadState.Connected` before a poll, when it is...
- `static Touchpad(int controller = 0) -> TouchpadStatus` `0.2.61` — Controller slot `controller`'s touchpad: whether touch samples come from it and why (`TouchpadStatus.Reason`).
- `const TouchpadCapability = "ui.pad_touch" -> string` `0.2.61` — The capability row of the touchpad (`PadInput.Touchpad`, `PadInput.OnTouchpad`): available while a wired DualSense...

## PadRumble `0.2.56` — The game controllers' rumble motors: a mod plays effects (both motors at a strength, for a time, optionally fading out).
- `const ActiveController = -1 -> int` — The controller the player last moved (a stick off centre, a button, a trigger).
- `static Available { get; } -> bool` — True where effects reach the motors: a game client whose Kiln has kiln.ui.input's rumble (0.2.0-dev.32.37) and an...
- `static GameRumble { get; } -> bool` — The player's "Controller rumble" setting (Settings, Kiln): Kiln turns the game's own vibration sounds into rumble.
- `static Play(int controller, float low, float high, TimeSpan duration, bool fade = false) -> RumbleHandle` — Starts an effect on `controller`: the low-frequency motor at `low` and the high-frequency one at `high` (0 to 1...
- `static State(int controller) -> PadRumbleState` — Controller `controller`'s motors as Kiln last set them, where its rumble goes (`PadRumbleState.Backend`) and why...
- `static Stop(RumbleHandle effect) -> bool` — Ends `effect` at once: its controller's motors follow its other effects, or stop.
- `static StopAll() -> int` — Ends every effect the calling mod plays; how many.
- `const UsbCapability = "ui.pad_rumble.usb" -> string` `0.2.61` — The capability row of the wired DualSense backend: available while a DualSense or DualSense Edge on USB has a...

## PadRumbleState `0.2.56` — A controller's motors as Kiln last set them (`PadRumble.State`).
- `PadRumbleState()`
- `PadRumbleState(int Controller, float Low, float High, int Effects, uint LastResult, ulong Sets)`
- `Backend { get; init; } -> PadBackend` `0.2.61` — Where this controller's rumble goes now: `PadBackend.XInput` (an Xbox controller, or one Steam Input presents as...
- `Controller { get; init; } -> int` — The logical controller slot, 0 to 3.
- `DisplayName { get; } -> string` `0.2.61` — The slot and its current rumble backend for display.
- `Effects { get; init; } -> int` — The effects playing on this controller now (every mod's and Kiln's own).
- `High { get; init; } -> float` — The high-frequency motor (the right, light one), 0 to 1.
- `LastResult { get; init; } -> uint` — The last XInput or USB write result for this controller: 0 (ERROR_SUCCESS), 1167 (ERROR_DEVICE_NOT_CONNECTED: no...
- `Low { get; init; } -> float` — The low-frequency motor (the left, heavy one), 0 to 1: the strongest effect's value (0 when idle).
- `Reason { get; init; } -> string` `0.2.61` — What Kiln knows of this controller slot, in a sentence (never null): the controller there, or why rumble does not...
- `Sets { get; init; } -> ulong` — How many times Kiln set this controller's motors since the game started.

## PadState `0.2.22` — One game controller as the game's last poll of it read it (`PadInput.Read`), before Kiln hid a kept or owned button from the game.
- `PadState()`
- `PadState(int Controller, bool Connected, PadButtons Buttons, Vector2 LeftStick, Vector2 RightStick, float LeftTrigger, float RightTrigger)`
- `Buttons { get; init; } -> PadButtons` — The buttons held.
- `Connected { get; init; } -> bool` — The game's last poll of it succeeded.
- `Controller { get; init; } -> int` — The controller, 0 to 3: XInput's user index, and for a wired DualSense (since 1.0.0) the lowest one no XInput...
- `Hidden { get; init; } -> PadButtons` — The buttons the game reads as up now although they are held: owned, kept by a key listener or binding, or everything...
- `IsDown(PadButtons buttons) -> bool` — Every one of `buttons` is held (false for `PadButtons.None`).
- `LeftStick { get; init; } -> Vector2` — The left stick, -1 to 1 each way (right and up positive), XInput's dead zone (7849 of 32767, radially) taken out...
- `LeftTrigger { get; init; } -> float` — The left trigger, 0 to 1: 0 under a pull of 30 of 255, above 0 from there (when `PadButtons.LT` is held).
- `Owned { get; init; } -> PadButtons` — The buttons an owning key listener (`KeyListenFlags.Own`) owns now.
- `Packet { get; init; } -> uint` — XInput's packet number of the poll (it changes when the controller's state does).
- `PolledAtMs { get; init; } -> ulong` — When the game last polled it, in milliseconds since the PC started (GetTickCount64); 0 before any poll.
- `Polls { get; init; } -> ulong` — The game's polls of this controller since Kiln started (0: never polled; the state is then empty).
- `RawSticks { get; init; } -> (short LeftX, short LeftY, short RightX, short RightY)` — XInput's own stick values (-32768 to 32767), before the dead zone.
- `RawTriggers { get; init; } -> (byte Left, byte Right)` — XInput's own trigger values (0 to 255).
- `RightStick { get; init; } -> Vector2` — The right stick, likewise (dead zone 8689).
- `RightTrigger { get; init; } -> float` — The right trigger, likewise.

## PadTouch `0.2.61` — One change of a controller's touchpad, for `PadInput.OnTouchpad`: the click pressed or released, a finger put down, moved or lifted, or a release Kiln made...
- `PadTouch(int Controller, bool Clicked, bool ClickDown, IReadOnlyList<TouchContact> Fingers, string DisplayName)`
- `ClickDown { get; init; } -> bool` — The click went down in this change (it is never merged into another sample).
- `Clicked { get; init; } -> bool` — The touchpad is pressed down (its click) after this change.
- `ClickUp { get; init; } -> bool` — The click came up in this change.
- `Controller { get; init; } -> int` — The controller slot it came from, 0 to 3 (as `PadInput.Read` and `PadRumble` number them).
- `DisplayName { get; init; } -> string` — The change in words ("controller 0 touchpad: pressed, finger 1 at 40% from the left"); never null or empty...
- `Fingers { get; init; } -> IReadOnlyList<TouchContact>` — The contacts Kiln reads, each as it is after this change: one now (the first), with `TouchContact.Active` false when...
- `Gap { get; init; } -> bool` — Changes before this one were dropped: Kiln keeps 256 and this mod's handlers fell that far behind (a long frame).
- `Reset { get; init; } -> bool` — A release Kiln made, not the player: the game window lost the front, the world changed, or the controller was...
- `Sequence { get; init; } -> ulong` — Its place among every controller's touchpad changes: rising, never 0.
- `TimeMs { get; init; } -> ulong` — When the controller's report was read, in milliseconds since Windows started (GetTickCount64): for how fast a finger...

## PadTrigger `1.0.0` — One of a DualSense's two adaptive triggers.
enum: L2, R2

## PadTriggerEffect `1.0.0` — An effect for `PadTriggers.Set`.
- `End { get; } -> int` — Last zone of a weapon effect, or 0 for the other kinds.
- `Equals(PadTriggerEffect other) -> bool`
- `Hz { get; } -> int` — Vibrations per second, or 0 for the other kinds.
- `Kind { get; } -> PadTriggerEffectKind` — The effect chosen by the mod.
- `static operator !=(PadTriggerEffect left, PadTriggerEffect right) -> bool`
- `static operator ==(PadTriggerEffect left, PadTriggerEffect right) -> bool`
- `static Resistance(int start, int strength) -> PadTriggerEffect` — The trigger pushes back from zone `start` on.
- `Start { get; } -> int` — First zone of the effect, 0 to 9.
- `Strength { get; } -> int` — The strength of the effect, 1 to 8.
- `static Vibration(int start, int strength, int hz) -> PadTriggerEffect` — The trigger vibrates from zone `start` on.
- `static Weapon(int start, int end, int strength) -> PadTriggerEffect` — The trigger pushes back from zone `start` to zone `end`, then gives way, like the trigger of a gun.

## PadTriggerEffectKind `1.0.0` — The kind of effect on an adaptive trigger.
enum: None, Resistance, Weapon, Vibration

## PadTriggers `1.0.0` — Sets effects on the adaptive triggers of a DualSense or DualSense Edge that is connected by USB, and reports the effect that the game requests.
- `const GameCapability = "ui.pad_triggers.game" -> string` — The capability of `PadTriggers.OnGameEffect`: available when Kiln can read the requested effect in this game build.
- `static OnGameEffect(Action<GameTriggerChange> handler) -> IDisposable` — Calls `handler` for each change of the effect that the game requests, and of the player's setting for adaptive triggers.
- `static Set(int controller, PadTrigger trigger, PadTriggerEffect effect, TimeSpan duration) -> TriggerHandle` — Starts an effect on a trigger.
- `static State(int controller = 0) -> PadTriggerState` — Says whether effects reach the triggers of a controller slot, why (`PadTriggerState.Reason`), and which trigger...
- `static Stop(TriggerHandle effect) -> bool` — Ends an effect.
- `static StopAll() -> int` — Ends all trigger effects of the calling mod, and returns their number.
- `static TryGet(TriggerHandle handle, out int controller, out PadTrigger trigger, out PadTriggerEffect effect, out TimeSpan duration) -> bool` — Reads back a live effect, even while another effect plays or the controller is unplugged.
- `const UsbCapability = "ui.pad_triggers.usb" -> string` — The capability of `PadTriggers.Set`: available while a wired DualSense is connected that Kiln can use.

## PadTriggerState `1.0.0` — The state of a controller's adaptive triggers, from `PadTriggers.State`.
- `PadTriggerState()`
- `PadTriggerState(int Controller, bool Available, bool L2, bool R2, int Effects)`
- `Available { get; init; } -> bool` — True: a wired DualSense is in this slot, and effects reach its triggers.
- `Controller { get; init; } -> int` — The controller slot, 0 to 3.
- `DisplayName { get; } -> string` — The state as text, for example "controller 0 triggers: ready".
- `Effects { get; init; } -> int` — The number of effects of all mods on both triggers, including those that wait behind a newer one.
- `L2 { get; init; } -> bool` — True: L2 plays an effect.
- `R2 { get; init; } -> bool` — True: R2 plays an effect.
- `Reason { get; init; } -> string` — Says why effects reach the triggers or not, for example because the DualSense is connected over Bluetooth or left to...

## PhotoReading `1.0.0` — The result of taking or checking a photo of the player's view.
- `Body { get; } -> bool` — The last check saw the local body hide call.
- `DisplayName { get; } -> string` — A readable name for this state, never null.
- `ElapsedMilliseconds { get; } -> uint` — Milliseconds since the photo began, frozen when it ends.
- `Equipment { get; } -> bool` — The last check saw the local equipment hide call.
- `Frame { get; } -> ulong` — The primary frame copied, or zero before recording.
- `Frames { get; } -> uint` — Consecutive ready frames.
- `Generation { get; } -> ulong` — The accepted request number, or zero for no request.
- `ReadyMilliseconds { get; } -> uint` — How long the view has stayed ready in milliseconds.
- `State { get; } -> PhotoState` — The result of the request or the last progress check.
- `Unequipped { get; } -> bool` — A client query confirmed no equipment was linked to the player.

## PhotoState `1.0.0` — The progress of one local photo.
enum: Idle, Settling, Recorded, Ready, Busy, Unavailable, TimedOut, Cancelled, NoWorldSource

## PlayDisplayHolder `0.2.80` — One active hold hiding the game's play display (`GameHud.PlayDisplay`).
- `PlayDisplayHolder(string Owner, DateTimeOffset? Until, bool HideKilnOverlay, string? Reason)`
- `DisplayName { get; } -> string` — Short label for logs and diagnostics; never null.
- `HideKilnOverlay { get; init; } -> bool` — Whether this hold also hides Kiln's own play-time overlays.
- `Owner { get; init; } -> string` — Id of the mod holding it (`"kiln"` for Kiln's own holds).
- `Reason { get; init; } -> string?` — Optional diagnostic label supplied by the holder, or null.
- `Until { get; init; } -> DateTimeOffset?` — UTC wall time when this hold's timeout expires, or null when it has no timeout.

## PlayDisplayHoldOptions `0.2.80` — Options for `GameHud.HidePlayDisplay`: a disposable hold that hides the game's whole play display (all play HUD parts including the floating stamina ring, prompts...
- `HideKilnOverlay { get; init; } -> bool` — Also hide Kiln's own play-time overlays (mod HUD lines, `RenderFrameEvent` overlays, `Ui.Frame` callbacks...
- `Reason { get; init; } -> string?` — Optional short diagnostic label shown in `GameHud.PlayDisplay` readback (for example, `"intro-cutscene"`).
- `Timeout { get; init; } -> TimeSpan?` — Maximum time this hold stays active before releasing automatically.

## PlayDisplayState `0.2.80` — Current state of the whole play-display hold (`GameHud.PlayDisplay`).
- `PlayDisplayState(bool IsHidden, bool KilnOverlayHidden, DateTimeOffset? HiddenUntil, IReadOnlyList<PlayDisplayHolder> Holders)`
- `HiddenUntil { get; init; } -> DateTimeOffset?` — UTC wall time when the last hold expires if every active hold has a timeout; null when visible or when any active...
- `Holders { get; init; } -> IReadOnlyList<PlayDisplayHolder>` — The active holds in acquisition order.
- `IsHidden { get; init; } -> bool` — True while at least one live hold is hiding the game's play display.
- `KilnOverlayHidden { get; init; } -> bool` — True while at least one live hold also asked for `PlayDisplayHoldOptions.HideKilnOverlay`.
- `static readonly Visible -> PlayDisplayState` — Empty state: nothing is hiding the play display.

## PlayerAmmo `0.2.71` — The list of ammunition the game shows for the local player's item in hand, in the game's own order: the arrows for a bow, the spells for a staff or wand, the bait for...
- `Contains(ItemId item) -> bool` — Whether the list has a row of `item`.
- `Count { get; } -> int` — The number of rows.
- `GetEnumerator() -> IEnumerator<AmmoEntry>`
- `Held { get; } -> ItemId` — The item in hand the list was built for (the bow, the staff); default when the hand is empty or not known.
- `IndexOf(ItemId item) -> int` — The place of `item`'s row, or -1 when the list does not have it.
- `Kind { get; } -> AmmoKinds` — Which list: one of `AmmoKinds`; `AmmoKinds.None` when the item in hand takes no list (a sword, empty hands) or the...
- `Known { get; } -> bool` — False when Kiln has no list to give: the row `ui.ammo.list` is off (a dedicated server, an unmeasured game build...
- `Revision { get; } -> ulong` — Changes whenever any list, the item in hand or the session changes; 0 when not `PlayerAmmo.Known`.
- `Selected { get; } -> AmmoEntry?` — The row the game marks chosen (`PlayerAmmo.SelectedIndex`); null for none.
- `SelectedIndex { get; } -> int` — The place of the row the game marks chosen, -1 for none: the item the weapon uses (the arrow on the string, the...
- `this[int index] { get; } -> AmmoEntry` — The row at a place: what `play.SelectAmmo(index)` picks.
- `Truncated { get; } -> bool` — The game lists more rows than the 128 here (every place `GameInputPlayer.SelectAmmo` reaches is here).

## PlayerBar `0.2.56` — One of the local player's own HUD bars.
enum: Health, Mana, Stamina, Focus

## PlayerBarAnchor `0.2.56` — Where and how the game drew one of the player's bars in the latest UI frame.
- `Bar { get; init; } -> PlayerBar` — Which bar.
- `CanvasPosition { get; init; } -> Vector2` — The bar's top-left corner in the game's UI canvas units.
- `CanvasSize { get; init; } -> Vector2` — The bar's width and height in canvas units (at the current resolution, UI scale and HUD layout).
- `DisplayName { get; } -> string` — The bar's name for tools and logs ("Health", "Mana", "Stamina", "Focus").
- `Frame { get; init; } -> ulong` — The UI frame the rectangle is from (0 = never drawn); compare with `PlayerBars.Frame`.
- `GameTickSpacing { get; init; } -> float` — The game's own tick spacing for this bar in this frame, in value units (the mana bar: the selected spell's mana...
- `HasScreenRect { get; init; } -> bool` — True when `PlayerBarAnchor.ScreenPosition` and `PlayerBarAnchor.ScreenSize` hold window pixels.
- `IsVisible { get; init; } -> bool` — True when the game drew the bar in the latest completed UI frame.
- `Max { get; init; } -> int` — The bar's max as the HUD drew it (the bar's full width).
- `ScreenPosition { get; init; } -> Vector2` — The bar's top-left corner in window pixels (the frame's viewport origin + canvas x pixels per unit, as...
- `ScreenSize { get; init; } -> Vector2` — The bar's width and height in window pixels.
- `Shield { get; init; } -> int` — The shield (absorb) drawn on this bar in that frame, in health points; 0 for none.
- `TickSpacing { get; init; } -> float` — The tick spacing drawn, in the bar's value units; 0 = no ticks (also when a mod's spacing was finer than max / 512).
- `TickSpacingSet { get; init; } -> bool` — True when a mod's `PlayerBars.SetTickSpacing` drew this bar's ticks.
- `Value { get; init; } -> int` — The bar's value as the HUD drew it.
- `WasSeen { get; init; } -> bool` — True when the bar was drawn at least once since the client world started; the rectangle is then the last one drawn.

## PlayMenuEntry `1.0.0` — An entry above Play or a tile on Play Selection.
- `Active { get; } -> bool` — Whether the entry remains registered.
- `Description { get; } -> string` — Second line of a tile.
- `DisplayName { get; } -> string` — Text on the button or tile.
- `Dispose() -> void` — Remove the entry and stop the callback.
- `Order { get; } -> int` — Lower numbers appear first.
- `Picture { get; } -> NativeUiPicture?` — Optional picture supplied by the mod.
- `Slide { get; } -> uint` — Zero-based intro slide for a tile.

## Render — Render events, the game's camera and frame diagnostics (client).
- `static Available { get; } -> bool` — Render events and drawing work in this process (a game client with Kiln's overlay).
- `static Camera { get; } -> RenderCamera` — The latest camera.
- `static CameraAvailable { get; } -> bool` — The game's camera is found on this build (world drawing works).
- `static CreateFaces(ReadOnlySpan<WorldFace> faces, WorldFaceOptions? options = null, string? displayName = null) -> WorldFaceBatch` `0.2.44` — A batch of world faces for the calling mod (since 0.2.0-dev.32.16), drawn at every frame until it is disposed.
- `static CreateRings(ReadOnlySpan<WorldRing> rings, WorldRingOptions? options = null, string? displayName = null) -> WorldRingBatch` `0.2.73` — A batch of rings on the scene for the calling mod (since 0.2.0-dev.33.27), drawn at every frame until it is disposed.
- `static CreateTexture(int width, int height, string? displayName = null) -> RenderTexture` `0.2.42` — A render texture of `width` x `height` pixels (1..4096 each) for the calling mod (since 0.2.0-dev.32.14).
- `static CreateTextureFromPng(ReadOnlySpan<byte> png, string? displayName = null, bool mipmaps = true, bool readBack = false) -> RenderTexture` `0.2.82` — A render texture with a PNG on it: as large as the picture, filled as `RenderTexture.SetPng` fills one.
- `static CreateView(WorldPosition eye, ViewOpening opening, RenderViewOptions? options = null) -> RenderView` `1.0.0` — `Render.CreateView` through an opening: every point of the picture belongs on the opening, however the eye stands to...
- `static CreateView(WorldPosition position, Quaternion rotation, RenderViewOptions? options = null) -> RenderView` `1.0.0` — A second view of the world for the calling mod: the game's own renderer draws the terrain, the buildings, the sky...
- `static DrawMesh(ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, Matrix4x4 transform, ReadOnlySpan<byte> picture = default(ReadOnlySpan<byte>), int width = 0, int height = 0, int priority = 0, string? displayName = null, MeshStage stage = MeshStage.AfterScene, MeshDepth depth = MeshDepth.Off, bool motion = false) -> SceneMesh` `1.0.0` — Draws an indexed model inside the player's frame before the HUD.
- `static DrawSurface(SceneSurface surface, SurfacePass pass) -> SurfaceDraw` `0.2.61` — Draws `surface` with `pass` for the calling mod (since 0.2.0-dev.33.3), at every frame until the result is disposed.
- `static FaceDepthAvailable { get; } -> bool` `0.2.44` — `Render.FaceDepthCapability` is available now.
- `const FaceDepthCapability = "ui.world_faces.depth" -> string` `0.2.44` — The game's scene depth for world faces (`WorldFaceDepth.Tested`): the sigdb feature that finds the game's upscaler...
- `static FacesAvailable { get; } -> bool` `0.2.44` — `Render.FacesCapability` is available now.
- `const FacesCapability = "ui.world_faces" -> string` `0.2.44` — World faces (`Render.CreateFaces`): available on a game client once Kiln's overlay draws with Vulkan on the game's...
- `static FaceStats { get; } -> WorldFaceStats?` `0.2.44` — Every mod's world faces together, the scene depth's state, and why they are off; null without kiln.render v7.
- `static FieldOfViewIsHorizontal { get; set; } -> bool` — Calibration: read the camera's field of view as horizontal instead of vertical.
- `const FrameCostCapability = "render.work_time" -> string` `1.0.0` — The game's own time stamps, for `FrameCost.Graphics`: the sigdb feature that finds them.
- `static GpuFrames { get; } -> GpuFrameClock` `0.2.45` — The game's GPU frame clock now (`GpuFrameClock`): Available with the game's numbers, or not with the reason in...
- `static GpuFramesAvailable { get; } -> bool` `0.2.45` — `Render.GpuFramesCapability` is available now.
- `const GpuFramesCapability = "render.gpu_frames" -> string` `0.2.45` — The game's GPU frame clock (`Render.GpuFrames`): the sigdb feature that finds the game's frame counters on this...
- `static HandlerBudgetMs { get; set; } -> double` — Milliseconds a `RenderFrameEvent` handler may take per frame (0.1 to 100, default 2).
- `const MaxFacesPerBatch = 131072 -> int` `0.2.44` — Faces a batch holds at most (131,072).
- `const MeshTextureCapability = "render.scene_picture" -> string` `1.0.0` — A mesh can show a render texture's picture of the world (`SceneMesh.SetTexture`): the sigdb feature that finds how...
- `static MeshTexturesAvailable { get; } -> bool` `1.0.0` — `Render.MeshTextureCapability` is available now.
- `static OverrideSurface(Func<SceneSurface, SurfacePass, SurfacePass> edit) -> IDisposable` `0.2.61` — Edits the pass of every scene surface, every mod's, before Kiln hands it to the overlay (since 0.2.0-dev.33.3)...
- `static ProbeSurface(SceneSurface area) -> SurfaceProbe` `1.0.0` — Measures the visible scene across the proposed picture in a following frame, without drawing or sampling the texture.
- `static ReadFrameCost() -> FrameCost` `1.0.0` — What the newest finished frame cost: the graphics card's work for the whole frame and Kiln's processor time by part.
- `static RingsAvailable { get; } -> bool` `0.2.73` — Rings on the scene (`Render.CreateRings`) work on this client: `Render.FacesAvailable` and `Render.FaceDepthAvailable`.
- `const SecondViewCapability = "render.second_view" -> string` `1.0.0` — A second view of the world (`Render.CreateView`): the sigdb feature that finds how the game makes, steps and draws...
- `static SecondViewsAvailable { get; } -> bool` `1.0.0` — `Render.SecondViewCapability` is available now.
- `static Stats { get; } -> RenderStats` — Frame diagnostics.
- `static SurfaceDepthAvailable { get; } -> bool` `0.2.61` — `Render.SurfaceDepthCapability` is available now.
- `const SurfaceDepthCapability = "render.surface_depth" -> string` `0.2.61` — Scene surfaces tested against the game's scene depth (`WorldFaceDepth.Tested`): the depth world faces read...
- `const SurfacePassCapability = "render.surface_pass" -> string` `0.2.61` — Scene surfaces (`Render.DrawSurface`): available on a game client once Kiln's overlay draws with Vulkan on the...
- `static SurfacesAvailable { get; } -> bool` `0.2.61` — `Render.SurfacePassCapability` is available now.
- `static SurfaceStats { get; } -> SceneSurfaceStats?` `0.2.61` — Every mod's scene surfaces together and why they are off; null without kiln.render's scene surfaces.
- `const TextureCapability = "ui.render_texture" -> string` `0.2.42` — Render textures and frame capture (`Render.CreateTexture`): available on a game client once Kiln's overlay draws...
- `static TexturesAvailable { get; } -> bool` `0.2.42` — `Render.TextureCapability` is available now.
- `static TextureStats { get; } -> RenderTextureStats?` `0.2.42` — Every mod's render textures together, and why they are off; null without kiln.render v6.
- `static TexturesUploadAvailable { get; } -> bool` `0.2.82` — `Render.TextureUploadCapability` is available now.
- `const TextureUploadCapability = "ui.render_texture_upload" -> string` `0.2.82` — A mod's own pictures on render textures (`RenderTexture.SetPixels`, `RenderTexture.SetPng`...
- `static ViewRoom { get; } -> ViewRoom` `1.0.0` — Room for a second view of the world, as it is now (`ViewRoom`).
- `const ViewRoomCapability = "render.scene_views" -> string` `1.0.0` — The sigdb feature behind `Render.ViewRoom`: Kiln found every start-up number a second view of the world needs on...
- `static WatchTerrain(Vector3 minimum, Vector3 maximum, bool refresh = true, int capacityBytes = 8388608, string? displayName = null) -> TerrainRegion` `1.0.0` — Watches half-metre terrain samples as the client meshes a box.
- `static WorldCaptureAvailable { get; } -> bool` `0.2.61` — `Render.WorldCaptureCapability` and `Render.TextureCapability` are available now (a frame without an upscaler pass...
- `const WorldCaptureCapability = "render.capture_world" -> string` `0.2.61` — World captures (`RenderTexture.CaptureWorld`): the picture of the world before the game's HUD, read where the game's...
- `const WorldImageCapability = "ui.world_image" -> string` `0.2.42` — Images on planes in the world (`WorldDraw.Image`) and four-cornered image draws (`RenderDraw.ImageQuad`)...
- `static WorldImagesAvailable { get; } -> bool` `0.2.42` — `Render.WorldImageCapability` is available now.

## RenderCamera — The game's camera: where it is, where it looks, its lens.
- `RenderCamera()` — A camera for tests and tools.
- `RenderCamera(WorldPosition position, Quaternion rotation, float fovY, float near = 0.1, float distance = 0)` — A camera for tests and tools.
- `AgeMs { get; } -> uint` — Milliseconds since the game last wrote the camera.
- `Aspect { get; } -> float` — The game's own aspect value (projection uses the screen's width / height).
- `Distance { get; } -> float` — Distance of the third-person camera from what it looks at (the character), metres.
- `Far { get; } -> float` — The far plane's distance, in metres.
- `Forward { get; } -> Vector3` — The view direction (unit vector, world space).
- `FovY { get; } -> float` — Vertical field of view in radians.
- `Frame { get; } -> ulong` — Camera writes since the game started (one per client frame).
- `Heading { get; } -> double` — Compass heading of the view in degrees: 0 north (+z), 90 east (+x), 180 south, 270 west.
- `Near { get; } -> float` — The near plane's distance, in metres.
- `Pitch { get; } -> double` — Degrees above the horizon (negative: looking down).
- `Pivot { get; } -> WorldPosition` — What the camera looks at: `RenderCamera.Position` + `RenderCamera.Forward` x `RenderCamera.Distance` (about the...
- `Position { get; } -> WorldPosition` — Where the camera is, in world metres.
- `Project(WorldPosition p, float width, float height, out Vector2 screen, out float depth) -> bool` — Pixels of a world point on a `width` x `height` screen.
- `Right { get; } -> Vector3` — The camera's right direction (unit vector, world space).
- `Rotation { get; } -> Quaternion` — Turns camera space into world space.
- `ToCameraSpace(WorldPosition p) -> (double X, double Y, double Z)` — A world point in camera space (x right, y up, z forward; metres).
- `Up { get; } -> Vector3` — The camera's up direction (unit vector, world space).
- `Valid { get; } -> bool` — A camera was written in the last half second (in game).

## RenderCaptureArea `0.2.42` — The part of the game's presented picture a capture copies, in 0..1 of its width and height (top left is 0, 0), stretched over the whole texture.
- `RenderCaptureArea()`
- `RenderCaptureArea(float X0, float Y0, float X1, float Y1)`
- `static Centered(float pictureWidth, float pictureHeight, int textureWidth, int textureHeight) -> RenderCaptureArea` — The largest part of a `pictureWidth` x `pictureHeight` picture with the texture's aspect ratio (`textureWidth` x...
- `static Whole { get; } -> RenderCaptureArea` — The whole picture.
- `X0 { get; init; } -> float` — Left edge, 0..1.
- `X1 { get; init; } -> float` — Right edge, 0..1, more than `X0`.
- `Y0 { get; init; } -> float` — Top edge, 0..1.
- `Y1 { get; init; } -> float` — Bottom edge, 0..1, more than `Y0`.

## RenderDraw — Immediate-mode drawing in pixels (origin top left, y down) for a `RenderFrameEvent` handler.
- `Arrow(Vector2 tip, float angle, float size, Color color) -> void` — A filled arrow head at `tip` pointing along `angle` (radians, 0 = right, pi/2 = down), `size` pixels long.
- `CharacterPreview(UiCharacterPreview preview, float x0, float y0, float x1, float y1, Color? tint = null) -> void` `0.2.35` — A character preview stretched over the rectangle through its kiln.ui image handle, or nothing before a completed...
- `Circle(float x, float y, float radius, Color color, float thickness = 1, int segments = 0) -> void` — A circle outline; `segments` 0 = automatic.
- `FillCircle(float x, float y, float radius, Color color, int segments = 0) -> void` — A filled circle; `segments` 0 = automatic.
- `FillPolygon(ReadOnlySpan<Vector2> points, Color color) -> void` — A filled convex polygon (3..4096 points, clockwise on screen).
- `FillRect(float x0, float y0, float x1, float y1, Color color, float rounding = 0) -> void` — A filled rectangle from (x0, y0) to (x1, y1).
- `FillTriangle(Vector2 a, Vector2 b, Vector2 c, Color color) -> void` — A filled triangle through three points.
- `GameText(float x, float y, string text, GameTextStyle style, float size = 0, TextAlign align = TextAlign.Left) -> void` `0.2.35` — Text at (x, y) in a named game style.
- `Image(UiImage image, float x0, float y0, float x1, float y1, Color? tint = null) -> void` — An image (`Ui.LoadImage`, a PNG in your mod, or an item's icon from `Ui.ItemImage`) stretched over the rectangle.
- `ImageCentered(UiImage image, float x, float y, float width = 0, float height = 0, Color? tint = null) -> void` — An image centred on (x, y), `width` x `height` pixels (0 = its own size).
- `ImagePart(UiImage image, float x0, float y0, float x1, float y1, float u0, float v0, float u1, float v1, Color? tint = null) -> void` `0.2.8` — Part of an image over the rectangle (since 0.2.0-dev.29.16): (`u0`, `v0`) to (`u1`, `v1`) in texture coordinates...
- `ImageQuad(UiImage image, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color? tint = null) -> void` `0.2.42` — An image over any four-cornered area (since 0.2.0-dev.32.14): its top left, top right, bottom right and bottom left...
- `ImageQuad(UiImage image, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 uvD, Color? tint = null) -> void` `0.2.42` — `RenderDraw.ImageQuad` with each corner's texture coordinates (0..1 across the image): part of an image on the quad.
- `ImageTrimmed(UiImage image, float x0, float y0, float x1, float y1, Color? tint = null) -> void` `0.2.8` — An image over the rectangle like `RenderDraw.Image`, but only its art (since 0.2.0-dev.29.16): the transparent...
- `Line(Vector2 a, Vector2 b, Color color, float thickness = 1) -> void` — A line from `a` to `b` in pixels.
- `Line(float x0, float y0, float x1, float y1, Color color, float thickness = 1) -> void` — A line from (x0, y0) to (x1, y1) in pixels.
- `MeasureText(string text, float size = 0) -> (float Width, float Height)` — The size in pixels of `text` at `size` (0 = the overlay's font size); (0, 0) outside the handler.
- `Polyline(ReadOnlySpan<Vector2> points, Color color, float thickness = 1, bool closed = false) -> void` — Connected lines through `points` (2..4096).
- `Rect(float x0, float y0, float x1, float y1, Color color, float thickness = 1, float rounding = 0) -> void` — A rectangle outline from (x0, y0) to (x1, y1).
- `Strikethrough() -> UiDraw.PopScope` `1.0.0` — Struck-through text until the scope ends: `using (draw.Strikethrough()) draw.Text(20, 20, "Sold out");`.
- `Text(float x, float y, string text, Color? color = null, float size = 0, TextAlign align = TextAlign.Left, TextStyle style = TextStyle.Shadow, bool middle = false) -> void` — Text at (x, y): the top left corner, the top centre (`TextAlign.Center`) or the top right.
- `Triangle(Vector2 a, Vector2 b, Vector2 c, Color color, float thickness = 1) -> void` — A triangle outline through three points.

## RenderFrameEvent — Posted on the Kiln event bus once per presented frame of the game client, while anything subscribes to it (Forge: `RenderGuiEvent` / `RenderLevelStageEvent`).
- `Camera { get; } -> RenderCamera` — The camera the game renders with this frame (`RenderCamera.Valid` expires 500 ms after the last write, or is false...
- `Capturing { get; } -> bool` — A Kiln screen or window has the mouse and keyboard.
- `DeltaSeconds { get; } -> float` — Seconds since the previous frame (at most 0.25).
- `Draw { get; } -> RenderDraw` — Drawing in pixels, under Kiln's windows and over the game's picture, the game's menus included.
- `Fps { get; } -> float` — Frames per second, smoothed over about half a second.
- `Frame { get; } -> ulong` — Overlay frames since the game started.
- `Height { get; } -> float` — Screen height in pixels (`RenderFrameEvent.Width` is the width).
- `MenuOpen { get; } -> bool` — The Kiln menu is open.
- `PlayHud { get; } -> RenderDraw` `0.2.35` — Drawing in pixels like `RenderFrameEvent.Draw`, but only on the game's play HUD: it draws nothing while one of the...
- `PlayHudShown { get; } -> bool` `0.2.35` — True when the game's play HUD shows this frame: no known game menu covers the world, so `RenderFrameEvent.PlayHud`...
- `Scale { get; } -> float` — UI scale (DPI); multiply your own pixel sizes by it.
- `Screen { get; } -> GameScreen` — The game's screen (main menu, in game, map, ...): the one read for this frame (since 0.2.0-dev.31; read again at...
- `Width { get; } -> float` — Screen size in pixels.
- `World { get; } -> WorldDraw` — Drawing at world positions with `RenderFrameEvent.Camera`.
- `WorldOverMenus { get; } -> WorldDraw` `0.2.17` — Drawing at world positions like `RenderFrameEvent.World`, but also while a game menu (map, inventory, crafting, ...)...

## RenderStats — `Render.Stats`: handlers, frames posted, the time all handlers took (last frame and the slowest), handlers turned off, and the camera's state.
- `RenderStats()`
- `RenderStats(int Handlers, long Frames, double LastFrameMs, double MaxFrameMs, int Disabled, bool Camera, bool CameraValid, long CameraFrames)`
- `Camera { get; init; } -> bool` — The game's camera is found on this build (`Render.CameraAvailable`).
- `CameraFrames { get; init; } -> long` — Camera writes seen since the game started.
- `CameraValid { get; init; } -> bool` — A camera was written lately (`RenderCamera.Valid`).
- `Disabled { get; init; } -> int` — How many handlers were turned off (over budget, stalls or exceptions).
- `Frames { get; init; } -> long` — Frames posted to them.
- `Handlers { get; init; } -> int` — How many `RenderFrameEvent` handlers are subscribed.
- `LastFrameMs { get; init; } -> double` — The time all handlers took in the last frame, in milliseconds.
- `MaxFrameMs { get; init; } -> double` — The longest time all handlers took in one frame, in milliseconds.

## RenderTexture `0.2.42` — A picture Kiln keeps on the GPU for a mod (since 0.2.0-dev.32.14), filled by captures of the game's presented frame: the 3D view with the game's HUD and menus, and...
- `CancelCameraPhoto(ulong generation) -> CameraPhotoReading` `1.0.0` — Stop just this generation.
- `CancelPhoto() -> PhotoReading` `1.0.0` — Stop this texture's photo immediately and keep the previous picture.
- `Capture(RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` — Asks for one capture of `area` (default: the whole picture) at Kiln's next overlay frame (a frame the budget has...
- `CaptureAtRevision(CameraLease lease, ulong revision, bool hideLocal = true, RenderCaptureArea? area = null, bool readBack = false) -> CameraPhotoReading` `1.0.0` — Start a pre-HUD photo of your applied local VisualOnly camera.
- `CaptureEvery(TimeSpan interval, RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` — Like `RenderTexture.Capture`, again every `interval` (16 ms to one hour) until `RenderTexture.StopCapturing`...
- `CapturePhoto(RenderCaptureArea? area = null, bool readBack = false) -> PhotoReading` `1.0.0` — Take one pre-HUD picture while hiding this player's body and equipment on their own screen for up to three seconds.
- `Captures { get; } -> long` — Captures completed into it.
- `CaptureWorld(RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` `0.2.61` — Asks for one capture of the world before the game draws its HUD (and before Kiln's overlay, mods' UI included)...
- `CaptureWorldEvery(TimeSpan interval, RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` `0.2.61` — Like `RenderTexture.CaptureWorld`, again every `interval` (16 ms to one hour) until `RenderTexture.StopCapturing`...
- `Content { get; } -> RenderTextureContent` `0.2.82` — What the texture shows now: Empty, a capture's Picture or World, or the mod's own Pixels (`RenderTexture.SetPixels`...
- `Covered { get; } -> bool` — Kiln's screen pass (its effects, the blurred backdrop behind Kiln's menus) drew over the last captured frame.
- `Detail { get; } -> string` — Why, in words; empty when nothing is wrong.
- `DisplayName { get; } -> string` — The name given at creation, or "Render texture WxH".
- `Dispose() -> void` — Ends the texture now; its GPU image goes once no frame in flight uses it.
- `Frame { get; } -> ulong` — The overlay frame (present count) of the last completed capture; 0 before the first.
- `Height { get; } -> int` — Height in pixels (1..4096), fixed at creation.
- `Image { get; } -> UiImage` — The image to draw: Kiln's (its Dispose does nothing), the same object for the texture's life.
- `LastRefusal { get; } -> RenderTextureReason` — Why the last capture asked for, or the last picture set, was refused (None: it was not).
- `MemoryBytes { get; } -> long` `0.2.82` — The memory it holds now, in bytes: on the graphics card, for read-back, and for a picture on its way.
- `MipLevels { get; } -> int` `0.2.82` — The picture's mip levels: 0 while it holds nothing, 1 without mipmaps (a capture's picture has none), the chain's...
- `Pending { get; } -> bool` — A capture, or a picture the mod set, waits for one of Kiln's overlay frames.
- `PixelsReady { get; } -> bool` — The pixels of the picture it shows can be read (`RenderTexture.ReadPixels`; asked with readBack).
- `ReadCameraPhoto() -> CameraPhotoReading` `1.0.0` — Read the most recent admitted camera photo and the displayed picture's stamp.
- `ReadPhoto() -> PhotoReading` `1.0.0` — Read the last photo's result without starting a capture or hiding anything.
- `ReadPixels() -> byte[]?` — The pixels of the picture it shows (asked with readBack): `RenderTexture.Width` x `RenderTexture.Height` x 4 bytes...
- `Reason { get; } -> RenderTextureReason` — Why the texture is in its state (None when Ready or freshly Waiting).
- `Repeating { get; } -> bool` — A repeating capture is on (`RenderTexture.CaptureEvery`).
- `SetPixels(ReadOnlySpan<byte> rgba, bool mipmaps = true, bool readBack = false) -> RenderTextureReason` `0.2.82` — Puts your mod's own picture on the texture: 8-bit sRGB RGBA, straight alpha, rows top down, exactly...
- `SetPng(ReadOnlySpan<byte> png, bool mipmaps = true, bool readBack = false) -> RenderTextureReason` `0.2.82` — Puts a PNG on the texture, as `RenderTexture.SetPixels` puts pixels on it.
- `State { get; } -> RenderTextureState` — The current state, also after disposal.
- `StopCapturing() -> void` — Cancels the waiting or repeating capture; the picture already in it stays.
- `TryReadPixels(Span<byte> rgba) -> bool` — `RenderTexture.ReadPixels` into `rgba` (at least `RenderTexture.Width` x `RenderTexture.Height` x 4 bytes); false...
- `Width { get; } -> int` — Width in pixels (1..4096), fixed at creation.
- `WorldCapture { get; } -> bool` `0.2.61` — The picture the texture holds now comes from a world capture (`RenderTexture.CaptureWorld`): the world before the...

## RenderTextureContent `0.2.82` — What a `RenderTexture` shows now (`RenderTexture.Content`).
enum: Empty, Picture, World, Pixels

## RenderTextureReason `0.2.42` — Why a `RenderTexture` is in its state, or why a capture (`RenderTexture.Capture`) or a picture (`RenderTexture.SetPixels`, `RenderTexture.SetPng`) was refused.
enum: None, NoBackend, OverlayOff, Unreadable, Format, Released, OwnerUnloaded, WorldChanged, DeviceChanged, GpuMemory, OwnerLimit, TotalLimit, MemoryLimit, PictureChanged, ImageLimit, NoWorldSource `0.2.61`, PhotoBusy `1.0.0`

## RenderTextureReasons `0.2.61` — Readable names of `RenderTextureReason` values.
- `static DisplayName(this RenderTextureReason reason) -> string` — A short readable name of `reason` for logs and UIs; never null or empty (a value this Kiln does not know reads...

## RenderTextureState `0.2.42` — A `RenderTexture`'s state.
enum: Waiting, Ready, Ended, Failed, Unavailable

## RenderTextureStats `0.2.42` — `Render.TextureStats`: the render textures of every mod.
- `RenderTextureStats()`
- `RenderTextureStats(bool Available, int Live, int Pending, long Bytes, long Captures, long Deferred, string Detail)`
- `Available { get; init; } -> bool` — Textures and captures work now (`Render.TextureCapability`'s native side).
- `Bytes { get; init; } -> long` — Graphics memory the textures hold, with their read-back buffers and the buffers pictures go through.
- `Captures { get; init; } -> long` — Captures recorded since the game started (pictures mods set are not counted).
- `Deferred { get; init; } -> long` — Overlay frames in which a due capture or picture had to wait for the budget.
- `Detail { get; init; } -> string` — Why render textures are off, in words; empty when they work.
- `Live { get; init; } -> int` — Live textures, all mods.
- `Pending { get; init; } -> int` — Textures with a capture, or since 0.2.0-dev.33.42 a picture a mod set, waiting for one of Kiln's overlay frames.

## RenderView `1.0.0` — A second view of the world, drawn by the game's own renderer from another place while the player plays on (`Render.CreateView`).
- `DisplayName { get; } -> string` — The name given at creation, or "Second view WxH".
- `Dispose() -> void` — Ends the view and its texture now.
- `Hidden { get; set; } -> bool` — Whether it is hidden: kept, and nothing is done for it (`RenderViewOptions.Hidden`).
- `LookThrough(WorldPosition eye, ViewOpening opening, bool cut = false) -> string?` — Looks through an opening: every point of the picture then belongs on the opening, however the eye stands to it.
- `Move(WorldPosition position, Quaternion rotation, bool cut = false) -> string?` — Moves the eye.
- `Opening { get; } -> ViewOpening?` — The opening it looks through, or null (`RenderView.LookThrough`).
- `Options { get; } -> RenderViewOptions` — What it was asked for last (`RenderView.Update`).
- `Read() -> RenderViewReading` — How it is now.
- `ReadCost() -> RenderViewCost` — What its last measured drawing cost, from the game's own time stamps, beside the whole frame.
- `Texture { get; } -> RenderTexture` — Where its pictures arrive.
- `Update(RenderViewOptions options) -> string?` — Changes what it is asked for.

## RenderViewCost `1.0.0` — What the last measured drawing of a second view cost (`RenderView.ReadCost`).
- `RenderViewCost()`
- `RenderViewCost(bool Ready, long Frame, TimeSpan? Graphics, int CommandLists, FrameCost WholeFrame, string Detail)`
- `CommandLists { get; init; } -> int` — How many of the frame's stamped command lists belong to the drawing.
- `Detail { get; init; } -> string` — Why a number is missing, in words; empty when none is.
- `Frame { get; init; } -> long` — The game's number of the frame it was drawn in, the count of `Render.GpuFrames`.
- `Graphics { get; init; } -> TimeSpan?` — The graphics card's work for the drawing, from the game's own time stamps.
- `Ready { get; init; } -> bool` — A drawing has been measured.
- `WholeFrame { get; init; } -> FrameCost` — The newest finished frame as `Render.ReadFrameCost` gives it.

## RenderViewFeatures `1.0.0` — What the game draws in a second view of the world (`RenderViewQuality.Features`).
enum: None, Shadows, Fog, Occlusion, Grass, GrassMovement, ContactShadows, Bloom, Water, Reflections, Snow, BouncedLight, WorldDistance, Standard

## RenderViewLevel `1.0.0` — One of the game's own steps of quality.
enum: Low, Medium, High, Ultra

## RenderViewOptions `1.0.0` — Everything a second view of the world is asked for besides its place.
- `BudgetMilliseconds { get; init; } -> float` — Milliseconds of graphics time the view may take on average for each of the game's frames, 0.05..1000.
- `DisplayName { get; init; } -> string?` — A name for logs and tools, or null.
- `Every { get; init; } -> int` — One drawing in this many of the game's frames, 1..600.
- `FarPlane { get; init; } -> float` — Metres from the eye to the last thing drawn; 0: the game's own.
- `FieldOfViewDegrees { get; init; } -> float` — The lens, up and down, 1.2..169 degrees.
- `Fixed { get; init; } -> bool` — Keep `RenderViewOptions.Scale` and `RenderViewOptions.Every` as they are asked for, whatever that costs.
- `Height { get; init; } -> int` — Pixels down of the view's texture, 256..4096.
- `Hidden { get; init; } -> bool` — Keep the view and do nothing for it: it costs no frame time.
- `NearPlane { get; init; } -> float` — Metres from the eye to the first thing drawn; 0: the game's own.
- `Quality { get; init; } -> RenderViewQuality` — How it is drawn.
- `Scale { get; init; } -> float` — The largest part of the texture's width and height that is drawn, 0.01..1.
- `Width { get; init; } -> int` — Pixels across of the view's texture, 256..4096.

## RenderViewQuality `1.0.0` — How a second view of the world is drawn.
- `CoarseDetail { get; init; } -> float` — Metres up to which it has the one after that, at least `RenderViewQuality.FineDetail`.
- `Features { get; init; } -> RenderViewFeatures` — What is drawn at all.
- `FineDetail { get; init; } -> float` — Metres up to which it has the next one, at least `RenderViewQuality.FinestDetail`.
- `FinestDetail { get; init; } -> float` — Metres from the eye up to which the terrain has its finest shape.
- `Fog { get; init; } -> RenderViewLevel` — The fog's step.
- `LightShadows { get; init; } -> int` — Shadows of lamps and fires, 0 (none) ..
- `Occlusion { get; init; } -> int` — The step of the ambient occlusion, 0 (cheapest) ..
- `OcclusionScale { get; init; } -> float` — The ambient occlusion's part of the picture's width and height, 0.25..1.
- `Reflections { get; init; } -> RenderViewLevel` — The step of the reflections.
- `ShadowMaps { get; init; } -> int` — Shadow maps, from near to far, 1..6.
- `ShadowQuality { get; init; } -> int` — How soft the edges of shadows are, 0 (cheapest) ..
- `ShadowSize { get; init; } -> int` — Pixels a side of one shadow map, 256..4096.
- `Water { get; init; } -> RenderViewLevel` — The water's step.

## RenderViewReading `1.0.0` — A second view of the world as it is now, and its last drawing (`RenderView.Read`).
- `Age { get; init; } -> long?` — The game's frames since the last drawing, or null before the first one.
- `AspectRatio { get; init; } -> float` — Width over height of the last drawing.
- `AverageTime { get; init; } -> TimeSpan?` — The same spread over all of the game's frames; null when it is not known.
- `Detail { get; init; } -> string` — The same in words.
- `DisplayName { get; } -> string` — A short name for the state, for a log line or a debug window.
- `Drawings { get; init; } -> long` — Drawings so far.
- `DrawingTime { get; init; } -> TimeSpan?` — Graphics time of one drawing, the average of the last ones; null when it is not known.
- `Every { get; init; } -> int` — One drawing in this many of the game's frames, in use now.
- `FarPlane { get; init; } -> float` — Metres to the last thing drawn.
- `Features { get; init; } -> RenderViewFeatures` — What it is drawn with now.
- `FieldOfViewDegrees { get; init; } -> float` — The lens of the last drawing, up and down.
- `LensShift { get; init; } -> Vector2` — Where the lens' middle lies in the picture: zero in its middle, one at its right and upper edge.
- `NearPlane { get; init; } -> float` — Metres to the first thing drawn.
- `Position { get; init; } -> WorldPosition` — Where the eye was in the last drawing.
- `Reason { get; init; } -> ViewRoomReason` — What is in the way, if anything.
- `RecordTime { get; init; } -> TimeSpan` — Processor time on the game's own thread for the last drawing: recording it.
- `Rotation { get; init; } -> Quaternion` — How the camera stood in the last drawing.
- `Scale { get; init; } -> float` — The part of the texture's width and height that is drawn, in use now.
- `Skipped { get; init; } -> long` — Times it was its turn and it could not be drawn.
- `State { get; init; } -> RenderViewState` — How far it is.
- `StepTime { get; init; } -> TimeSpan` — Processor time on the game's own thread for the last drawing: stepping the view's scene.
- `TimesMade { get; init; } -> int` — How often the game made it: once more after each world and each change that needs another scene.
- `UsedHeight { get; init; } -> int` — Pixels down of the last drawing.
- `UsedWidth { get; init; } -> int` — Pixels across of the last drawing.

## RenderViewState `1.0.0` — How far a second view of the world is (`RenderView.Read`).
enum: Waiting, Making, Loading, Live, Ended

## RumbleHandle `0.2.56` — An effect `PadRumble.Play` started: pass it to `PadRumble.Stop`.
- `RumbleHandle()`
- `RumbleHandle(ulong Value)`
- `IsValid { get; } -> bool` — The handle names an effect that was started (it may have ended since).
- `Value { get; init; } -> ulong` — kiln.ui.input's handle of the effect (0: none).

## SavedWindowPlacement `0.2.61` — What Kiln keeps for a window that remembers its placement (`UiWindow.RememberedPlacement`, since 0.2.0-dev.33.3): the window's point (`SavedWindowPlacement.PivotX`...
- `SavedWindowPlacement(float X, float Y, float PivotX, float PivotY, float Width, float Height)`
- `DisplayName { get; } -> string` — A short description for logs and tooltips, never null or empty ("Saved placement: centre at 50%, 40%, 640 x 480").
- `Height { get; init; } -> float` — The height it had, in pixels at UI scale 1.
- `PivotX { get; init; } -> float` — The remembered point of the window, as a fraction of its width (0.5 = the centre).
- `PivotY { get; init; } -> float` — The remembered point of the window, as a fraction of its height (0.5 = the centre).
- `Width { get; init; } -> float` — The width it had, in pixels at UI scale 1 (an `UiWindowOptions.AutoResize` window is not given it back: it follows...
- `X { get; init; } -> float` — The pivot point, as a fraction of the viewport's width.
- `Y { get; init; } -> float` — The pivot point, as a fraction of the viewport's height.

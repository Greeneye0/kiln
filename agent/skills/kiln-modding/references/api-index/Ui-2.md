# Ui (Kiln.Ui): part 2 of 4

## KeyBinding — One registered key binding (Forge: a KeyMapping).
- `Category { get; } -> string` — Groups bindings in the Kiln menu (default: the mod's name).
- `Consume { get; set; } -> bool` — Keep the key from the game when it matches (default true).
- `Default { get; } -> KeyChord` — The key the binding was registered with: its default on that key's device (a "Pad:" chord the controller's, any...
- `Description { get; } -> string` — What the key does, as the Keys page shows it.
- `Dispose() -> void` — Removes the binding.
- `Enabled { get; set; } -> bool` — False: the binding does not fire.
- `Id { get; } -> string` — The id the binding was registered under ("mymod.toggle").
- `IsDown { get; } -> bool` — Held right now (Forge: isDown()): its keyboard key or mouse input, or its controller button (either one).
- `Key { get; } -> KeyChord` — The key in use (the player's choice from keybinds.json, else `KeyBinding.Default`): its keyboard key or mouse input...
- `KeyboardKey { get; } -> KeyChord` `0.2.59` — The keyboard key or mouse input in use (the Keys page's Keyboard column), never a controller button; None when there...
- `OnGameScreens { get; set; } -> bool` — A key that types something (a letter, digit, punctuation or Space, without Ctrl or Alt) fires only during play or...
- `OnPress { get; set; } -> Action?` — Runs on key press (the game's main thread).
- `OnRelease { get; set; } -> Action?` — Runs on key release.
- `PadKey { get; } -> KeyChord` `0.2.59` — The controller button in use (a "Pad:" chord: the Keys page's Controller column); None when there is none.
- `TakePresses() -> int` — Presses since the last call (Forge: consumeClick()); counts even without `KeyBinding.OnPress`.
- `WhileCapturing { get; set; } -> bool` — Also fire while the Kiln menu is open (default false).

## KeyBindings — Key bindings: register, remap, persist (`<configDir>/keybinds.json`: kiln/config or the profile's configDir).
- `static All { get; } -> IReadOnlyList<KeyBinding>` — Every registered binding.
- `static FilePath { get; } -> string?` — The path of keybinds.json (the profile's config folder when one is active, else kiln/config); null when it cannot be...
- `static Find(string id) -> KeyBinding?` — The binding with this id, or null.
- `static Rebind(string id, KeyChord key) -> bool` — Sets the key of `id` and saves keybinds.json, like `KeyBindings.Rebind` with a chord already parsed.
- `static Rebind(string id, string key) -> bool` — Sets the key of `id` and saves keybinds.json.
- `static Register(string id, string defaultKey, Action? onPress, string? description = null, string? category = null) -> KeyBinding` — Registers `id` ("mymod.toggle") with `defaultKey` ("F8", "Ctrl+K").
- `static Reset(string id) -> void` — Puts `id` back on its default key (and nothing on the other device) and saves keybinds.json.

## KeyChord — A key with modifiers, written like "F8", "Ctrl+K", "Shift+Alt+F2", "Insert", "Numpad5", "Backquote", "Key223", or a mouse input (since 0.2.0-dev.27): "Mouse4"...
- `KeyChord()`
- `KeyChord(uint VirtualKey, KeyMods Mods)`
- `IsNone { get; } -> bool` — True for `KeyChord.None`: no key.
- `IsPad { get; } -> bool` `0.2.14` — A game controller's button (with the pad's shoulder buttons or triggers held): "Pad:LB+A".
- `Mods { get; init; } -> KeyMods` — The modifiers held with it.
- `static readonly None -> KeyChord` — No key (the default value); written "None".
- `static Parse(string text) -> KeyChord` — Parses "Ctrl+Shift+F8" like `KeyChord.TryParse`.
- `static TryParse(string? text, out KeyChord chord) -> bool` — Parses "Ctrl+Shift+F8"; false for an unknown key name.
- `VirtualKey { get; init; } -> uint` — The Windows virtual-key code of the key (the mouse buttons and the wheel have codes too, described above); 0 for none.

## KeyInput `0.2.11` — Key and mouse presses as they come, for a mod that reads them itself (its own "press a key" field, a key it handles by state, a shortcut layer of its own).
- `static Listen(Func<KeyPress, bool> onKey, KeyListenFlags flags = KeyListenFlags.Mouse) -> KeyListener` — Calls `onKey` for every key press and release Kiln's overlay gets, and with `KeyListenFlags.Mouse` (the default) for...
- `static PressCode(uint virtualKey, uint scanCode) -> uint` — The code a binding stores for a press of `virtualKey` with `scanCode`, as the Kiln menu's Keys page saves it: a...

## KeyListener `0.2.11` — A listener made by `KeyInput.Listen`.
- `Disown(uint virtualKey = 0, int controller = 0) -> int` `0.2.22` — Gives up the press of `virtualKey` (0: every press the listener owns), without a call: its repeats and release reach...
- `Dispose() -> void` — Stops the listener: once it returns, no new press reaches it.
- `Mouse { get; } -> bool` — It gets the mouse inputs of `KeyListenFlags.Mouse` as well.
- `Ok { get; } -> bool` — True when the listener gets presses.
- `Own { get; } -> bool` `0.2.22` — It owns the presses it keeps (`KeyListenFlags.Own`).
- `Owns(uint virtualKey, int controller = 0) -> bool` `0.2.22` — It owns the press of `virtualKey` (on `controller`, for a controller's button) now: pressed, kept, not yet released.
- `Pad { get; } -> bool` `0.2.14` — It gets a game controller's buttons (`KeyListenFlags.Pad`) as well.
- `Pointer { get; } -> bool` `0.2.22` — It gets the left and right mouse buttons (`KeyListenFlags.Pointer`).
- `Reason { get; } -> string?` — Why it gets none (no Kiln overlay here: a dedicated server, or kiln-ui.dll did not load); null when `KeyListener.Ok`.

## KeyListenFlags `0.2.11` — What a key listener gets besides keyboard keys.
enum: None, Mouse, Pad `0.2.14`, Own `0.2.22`, Pointer `0.2.22`

## KeyMods — Modifier keys of a binding.
enum: None, Ctrl, Shift, Alt, PadLB `0.2.14`, PadRB `0.2.14`, PadLT `0.2.14`, PadRT `0.2.14`

## KeyOwnEnd `0.2.22` — Why a press a listener owned (`KeyListenFlags.Own`) ended without its release (`KeyPress.Ended`).
enum: None, Focus, World, Lost

## KeyPress `0.2.11` — One press or release of a key or a mouse input, as Kiln's overlay got it from the game's window (before the game sees it).
- `KeyPress()`
- `KeyPress(uint VirtualKey, uint ScanCode, KeyMods Mods, bool Down, bool Repeat, bool TextInput, bool Captured)`
- `Captured { get; init; } -> bool` — Kiln's overlay has the input now (the Kiln menu or a Kiln screen is open).
- `Chord { get; } -> KeyChord` — The press as the Kiln menu's Keys page saves it: `KeyPress.Code` with `KeyPress.Mods`.
- `Code { get; } -> uint` — The code a binding stores for this press (`KeyInput.PressCode`): a punctuation key is the key at that place of a US...
- `Controller { get; init; } -> int` `0.2.22` — For a game controller's button (`KeyPress.IsPad`) of an owning listener: the controller, 0 to 3 (XInput's user...
- `Down { get; init; } -> bool` — A press (true) or a release.
- `Ended { get; init; } -> KeyOwnEnd` `0.2.22` — Not `KeyOwnEnd.None`: this is no real release but the end of ownership of a press the listener owned...
- `IsMouse { get; } -> bool` — A mouse input: the middle or a side button, or a notch of the wheel.
- `IsPad { get; } -> bool` `0.2.14` — A game controller's button (`KeyListenFlags.Pad`).
- `IsPointer { get; } -> bool` `0.2.22` — The left (0x01) or right (0x02) mouse button, which only an owning listener gets (`KeyListenFlags.Pointer`).
- `Leaked { get; init; } -> bool` `0.2.22` — The game saw this owned press go down after all (Alt+F4, which always reaches the game, or a mouse record Kiln could...
- `Mods { get; init; } -> KeyMods` — Ctrl, Shift and Alt held at the time.
- `Owned { get; init; } -> bool` `0.2.22` — This repeat or release (or `KeyPress.Ended`) belongs to a press the listener owns (`KeyListenFlags.Own`): nobody...
- `Position { get; init; } -> Vector2?` `0.2.22` — For the left and right buttons (`KeyPress.IsPointer`): the cursor in the game window's client pixels at the press...
- `Repeat { get; init; } -> bool` — The auto-repeat of a held key.
- `ScanCode { get; init; } -> uint` — The key's scan code (0x100 set for an extended key); 0 for the mouse and for a key sent without one.
- `TextInput { get; init; } -> bool` — A Kiln text field has the keyboard (the player is typing in Kiln's overlay).
- `VirtualKey { get; init; } -> uint` — The Windows virtual-key code; for the mouse (`KeyListenFlags.Mouse`) 0x04 middle, 0x05 Mouse4, 0x06 Mouse5, and...

## MarkerShape — Marker shapes for `WorldDraw.Marker`.
enum: Diamond, Circle, Square, Triangle, Cross

## MenuEntry — An entry in one of the game's menus, drawn by the game's own entry renderer (its look and sounds, mouse, keyboard and gamepad navigation), right above the menu's...
- `Attention { get; set; } -> bool` — The game's attention marker next to the label (pause menu only).
- `Dispose() -> void` — Takes the entry out of the menu (also done when the owning mod unloads).
- `Location { get; } -> MenuLocation` — The menu the entry is in.
- `OnClick { get; set; } -> Action` — Runs on the game's UI thread after the frame in which the player chose the entry, as the owning mod.
- `Order { get; } -> int` — Where the entry sits: lower first (see `Menus.Add`).
- `Text { get; set; } -> UiText` — The label (any thread; per language).
- `Visible { get; set; } -> bool` — False hides the entry from the menu without removing it.

## MenuLocation — Where an entry goes.
enum: MainMenu, PauseMenu

## ModStatus — One mod's status lines, as `StatusLines.All` reads them.
- `ModStatus(string ModId, string Name, string Version, IReadOnlyList<string> Lines)`
- `Lines { get; init; } -> IReadOnlyList<string>` — The mod's status lines, in the order it added them.
- `ModId { get; init; } -> string` — The mod's id.
- `Name { get; init; } -> string` — The mod's name.
- `Version { get; init; } -> string` — The mod's version.

## OutlineOptions `0.2.13` — How `World.Outline` outlines an entity.
- `Color { get; init; } -> Color` — The outline's colour.
- `Duration { get; init; } -> TimeSpan?` — How long the outline lasts; null (the default) = until you dispose it, your mod unloads, the entity despawns or the...
- `GlowIntensity { get; init; } -> float` `0.2.41` — How strongly the through-walls silhouette glows: its fill, edge and halo are drawn at this share of...
- `Priority { get; init; } -> int` — Among mods' outlines on the same entity the highest priority shows; on a tie the newest.
- `Pulse { get; init; } -> bool` — The colour breathes (a 1.2 s period, 40 % to 100 % brightness).
- `Silhouette { get; init; } -> SilhouetteShape` `0.2.41` — The through-walls silhouette's shape (only with `OutlineOptions.ThroughWalls`; no effect without it).
- `ThroughWalls { get; init; } -> bool` `0.2.14` — Also seen through walls (default false; client only, like the outline).

## OutlineReason `0.2.13` — Why an outline waits or ended (`WorldOutline.Reason`).
enum: None, Pending, Outshone, NoModel, SwitchedOff, Removed, Despawned, WorldEnded, Expired, ModUnloaded, Failed

## OutlineState `0.2.13` — Where an outline stands (`WorldOutline.State`; `WorldOutline.Reason` says why).
enum: Waiting, Shown, GameHighlight, Ended

## PadButtons `0.2.22` — A game controller's buttons as bits (`PadState.Buttons`): bit `code - 0x200` of the `KeyChord` codes of "Pad:" chords (kiln_ui.h KILN_UI_VK_PAD_*), the triggers as...
enum: None, Up, Down, Left, Right, Start, Back, LeftStick, RightStick, LB, RB, A, B, X, Y, LT, RT

## PadInput `0.2.22` — The game controllers, read only: what the game's last poll of each read (the game polls XInput every frame), for a mod that follows the sticks or the triggers rather...
- `static Available { get; } -> bool` — True where Kiln reads the controllers: a game client whose Kiln has kiln.ui.input and saw the game load XInput.
- `const Controllers = 4 -> int` — How many controllers XInput has: 0 to 3.
- `static Read(int controller = 0) -> PadState` — Controller `controller` (0 to 3) as the game's last poll read it; not `PadState.Connected` before a poll, when it is...

## PadRumble `0.2.56` — The game controllers' rumble motors: a mod plays effects (both motors at a strength, for a time, optionally fading out).
- `const ActiveController = -1 -> int` — The controller the player last moved (a stick off centre, a button, a trigger); controller 0 before any moved, and...
- `static Available { get; } -> bool` — True where effects reach the motors: a game client whose Kiln has kiln.ui.input's rumble (0.2.0-dev.32.37) and an...
- `static GameRumble { get; } -> bool` — The player's "Controller rumble" setting (Settings, Kiln): Kiln turns the game's own vibration sounds into rumble.
- `static Play(int controller, float low, float high, TimeSpan duration, bool fade = false) -> RumbleHandle` — Starts an effect on `controller`: the low-frequency motor at `low` and the high-frequency one at `high` (0 to 1...
- `static State(int controller) -> PadRumbleState` — Controller `controller`'s motors as Kiln last set them (zeros, `UInt32.MaxValue` as the last result, where rumble is...
- `static Stop(RumbleHandle effect) -> bool` — Ends `effect` at once: its controller's motors follow its other effects, or stop.
- `static StopAll() -> int` — Ends every effect the calling mod plays; how many.

## PadRumbleState `0.2.56` — A controller's motors as Kiln last set them (`PadRumble.State`).
- `PadRumbleState()`
- `PadRumbleState(int Controller, float Low, float High, int Effects, uint LastResult, ulong Sets)`
- `Controller { get; init; } -> int` — The controller, 0 to 3 (XInput's user index).
- `Effects { get; init; } -> int` — The effects playing on this controller now (every mod's and Kiln's own).
- `High { get; init; } -> float` — The high-frequency motor (the right, light one), 0 to 1.
- `LastResult { get; init; } -> uint` — XInputSetState's last answer for this controller: 0 (ERROR_SUCCESS), 1167 (ERROR_DEVICE_NOT_CONNECTED: no controller...
- `Low { get; init; } -> float` — The low-frequency motor (the left, heavy one), 0 to 1: the strongest effect's value (0 when idle).
- `Sets { get; init; } -> ulong` — How many times Kiln set this controller's motors since the game started.

## PadState `0.2.22` — One game controller as the game's last poll of it read it (`PadInput.Read`), before Kiln hid a kept or owned button from the game.
- `PadState()`
- `PadState(int Controller, bool Connected, PadButtons Buttons, Vector2 LeftStick, Vector2 RightStick, float LeftTrigger, float RightTrigger)`
- `Buttons { get; init; } -> PadButtons` — The buttons held.
- `Connected { get; init; } -> bool` — The game's last poll of it succeeded.
- `Controller { get; init; } -> int` — The controller, 0 to 3 (XInput's user index).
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

## Render — Render events, the game's camera and frame diagnostics (client).
- `static Available { get; } -> bool` — Render events and drawing work in this process (a game client with Kiln's overlay).
- `static Camera { get; } -> RenderCamera` — The latest camera.
- `static CameraAvailable { get; } -> bool` — The game's camera is found on this build (world drawing works).
- `static CreateFaces(ReadOnlySpan<WorldFace> faces, WorldFaceOptions? options = null, string? displayName = null) -> WorldFaceBatch` `0.2.44` — A batch of world faces for the calling mod (since 0.2.0-dev.32.16), drawn at every frame until it is disposed.
- `static CreateTexture(int width, int height, string? displayName = null) -> RenderTexture` `0.2.42` — A render texture of `width` x `height` pixels (1..4096 each) for the calling mod (since 0.2.0-dev.32.14).
- `static FaceDepthAvailable { get; } -> bool` `0.2.44` — `Render.FaceDepthCapability` is available now.
- `const FaceDepthCapability = "ui.world_faces.depth" -> string` `0.2.44` — The game's scene depth for world faces (`WorldFaceDepth.Tested`): the sigdb feature that finds the game's upscaler...
- `static FacesAvailable { get; } -> bool` `0.2.44` — `Render.FacesCapability` is available now.
- `const FacesCapability = "ui.world_faces" -> string` `0.2.44` — World faces (`Render.CreateFaces`): available on a game client once Kiln's overlay draws with Vulkan on the game's...
- `static FaceStats { get; } -> WorldFaceStats?` `0.2.44` — Every mod's world faces together, the scene depth's state, and why they are off; null without kiln.render v7.
- `static FieldOfViewIsHorizontal { get; set; } -> bool` — Calibration: read the camera's field of view as horizontal instead of vertical.
- `static GpuFrames { get; } -> GpuFrameClock` `0.2.45` — The game's GPU frame clock now (`GpuFrameClock`): Available with the game's numbers, or not with the reason in...
- `static GpuFramesAvailable { get; } -> bool` `0.2.45` — `Render.GpuFramesCapability` is available now.
- `const GpuFramesCapability = "render.gpu_frames" -> string` `0.2.45` — The game's GPU frame clock (`Render.GpuFrames`): the sigdb feature that finds the game's frame counters on this...
- `static HandlerBudgetMs { get; set; } -> double` — Milliseconds a `RenderFrameEvent` handler may take per frame (0.1 to 100, default 2).
- `const MaxFacesPerBatch = 131072 -> int` `0.2.44` — Faces a batch holds at most (131,072).
- `static Stats { get; } -> RenderStats` — Frame diagnostics.
- `const TextureCapability = "ui.render_texture" -> string` `0.2.42` — Render textures and frame capture (`Render.CreateTexture`): available on a game client once Kiln's overlay draws...
- `static TexturesAvailable { get; } -> bool` `0.2.42` — `Render.TextureCapability` is available now.
- `static TextureStats { get; } -> RenderTextureStats?` `0.2.42` — Every mod's render textures together, and why they are off; null without kiln.render v6.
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
- `Capture(RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` — Asks for one capture of `area` (default: the whole picture) at Kiln's next overlay frame (a frame the budget has...
- `CaptureEvery(TimeSpan interval, RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` — Like `RenderTexture.Capture`, again every `interval` (16 ms to one hour) until `RenderTexture.StopCapturing`...
- `Captures { get; } -> long` — Captures completed into it.
- `Covered { get; } -> bool` — Kiln's screen pass (its effects, the blurred backdrop behind Kiln's menus) drew over the last captured frame.
- `Detail { get; } -> string` — Why, in words; empty when nothing is wrong.
- `DisplayName { get; } -> string` — The name given at creation, or "Render texture WxH".
- `Dispose() -> void` — Ends the texture now; its GPU image goes once no frame in flight uses it.
- `Frame { get; } -> ulong` — The overlay frame (present count) of the last completed capture; 0 before the first.
- `Height { get; } -> int` — Height in pixels (1..4096), fixed at creation.
- `Image { get; } -> UiImage` — The image to draw: Kiln's (its Dispose does nothing), the same object for the texture's life.
- `LastRefusal { get; } -> RenderTextureReason` — The last capture request's refusal (None: accepted).
- `Pending { get; } -> bool` — A capture waits for one of Kiln's overlay frames.
- `PixelsReady { get; } -> bool` — The last capture's pixels can be read (`RenderTexture.ReadPixels`; asked with readBack).
- `ReadPixels() -> byte[]?` — The last capture's pixels (asked with readBack): `RenderTexture.Width` x `RenderTexture.Height` x 4 bytes of 8-bit...
- `Reason { get; } -> RenderTextureReason` — Why the texture is in its state (None when Ready or freshly Waiting).
- `Repeating { get; } -> bool` — A repeating capture is on (`RenderTexture.CaptureEvery`).
- `State { get; } -> RenderTextureState` — The current state, also after disposal.
- `StopCapturing() -> void` — Cancels the waiting or repeating capture; the picture already in it stays.
- `TryReadPixels(Span<byte> rgba) -> bool` — `RenderTexture.ReadPixels` into `rgba` (at least `RenderTexture.Width` x `RenderTexture.Height` x 4 bytes); false...
- `Width { get; } -> int` — Width in pixels (1..4096), fixed at creation.

## RenderTextureReason `0.2.42` — Why a `RenderTexture` is in its state, or why a capture was refused (`RenderTexture.Capture`).
enum: None, NoBackend, OverlayOff, Unreadable, Format, Released, OwnerUnloaded, WorldChanged, DeviceChanged, GpuMemory, OwnerLimit, TotalLimit, MemoryLimit, PictureChanged, ImageLimit

## RenderTextureState `0.2.42` — A `RenderTexture`'s state.
enum: Waiting, Ready, Ended, Failed, Unavailable

## RenderTextureStats `0.2.42` — `Render.TextureStats`: the render textures of every mod.
- `RenderTextureStats()`
- `RenderTextureStats(bool Available, int Live, int Pending, long Bytes, long Captures, long Deferred, string Detail)`
- `Available { get; init; } -> bool` — Textures and captures work now (`Render.TextureCapability`'s native side).
- `Bytes { get; init; } -> long` — GPU and read-back memory the textures hold.
- `Captures { get; init; } -> long` — Captures recorded since the game started.
- `Deferred { get; init; } -> long` — Overlay frames in which a due capture had to wait for the budget.
- `Detail { get; init; } -> string` — Why render textures are off, in words; empty when they work.
- `Live { get; init; } -> int` — Live textures, all mods.
- `Pending { get; init; } -> int` — Captures waiting for one of Kiln's overlay frames.

## RumbleHandle `0.2.56` — An effect `PadRumble.Play` started: pass it to `PadRumble.Stop`.
- `RumbleHandle()`
- `RumbleHandle(ulong Value)`
- `IsValid { get; } -> bool` — The handle names an effect that was started (it may have ended since).
- `Value { get; init; } -> ulong` — kiln.ui.input's handle of the effect (0: none).

## ScreenChangedEvent — Posted on Kiln's event bus when the game screen changes (Forge: ScreenEvent.Opening / Closing).
- `ScreenChangedEvent(GameScreen previous, GameScreen current)`
- `Current { get; } -> GameScreen` — The screen after the change.
- `KindChanged { get; } -> bool` — The kind opened (`ScreenChangedEvent.Current`.Kind) when it differs from the previous one.
- `Previous { get; } -> GameScreen` — The screen before the change.

## ScreenKind — What kind of screen the player looks at (a summary of `GameUiState` and `HudScreen`).
enum: None, Title, MainMenu, Loading, Cinematic, Credits, InGame, PauseMenu, Settings, Inventory, Map, Journal, Character, Crafting, SkillTree, Storage, Dialog, Chat, Other

## SilhouetteReason `0.2.41` — Why a through-walls silhouette was not drawn as asked in the latest overlay frame (`WorldOutline.SilhouetteReason`).
enum: None, NotThroughWalls, OutlineNotShown, ShapePending, NoMeshShape, MeshUnavailable, NotInView

## SilhouetteShape `0.2.41` — The shape of a through-walls silhouette (`OutlineOptions.Silhouette`, `WorldOutline.SilhouetteShown`).
enum: Auto, Box, Mesh

## SlotButton `0.2.12` — A mouse button on a slot.
enum: Left, Right, Pad `0.2.14`

## SlotClick `0.2.12` — A click on a slot the game drew.
- `SlotClick(SlotButton Button, SlotModifiers Modifiers, VisibleSlot Slot, GameScreen Screen, bool Taken)`
- `Button { get; init; } -> SlotButton` — The button that was pressed.
- `Holder { get; } -> EntityId` — The entity whose inventory holds the slot (the player, a chest), when the game's models said.
- `Item { get; } -> ItemId` — The item in the slot (`VisibleSlot.Item`); 0 for an empty slot.
- `ItemEntity { get; } -> EntityId` — The item entity (weapons, tools, armour, cans).
- `Level { get; } -> int` `0.2.14` — The item's level as the game drew the slot (`VisibleSlot.Level`).
- `Modifiers { get; init; } -> SlotModifiers` — The modifier keys held with it.
- `Pad { get; init; } -> KeyChord?` `0.2.14` — The controller chord pressed, for a `SlotClickOptions.Pad` click (`SlotButton.Pad`); null for a mouse click.
- `Pointer { get; init; } -> Vector2?` `0.2.13` — Where the button went down, in the overlay's pixels: the space `UiDraw` draws in and `UiDraw.Pointer` reports, with...
- `Rarity { get; } -> ItemRarity?` `0.2.14` — The item's rarity as the game drew the slot (`VisibleSlot.Rarity`).
- `Screen { get; init; } -> GameScreen` — The game screen the click was on.
- `Slot { get; init; } -> VisibleSlot` — The slot that was clicked, as the game drew it.
- `Taken { get; init; } -> bool` — True when Kiln kept the press from the game (`SlotClickOptions.Take`).

## SlotClickOptions `0.2.12` — Which clicks a handler gets (`Inventory.OnClick`).
- `Button { get; init; } -> SlotButton` — The mouse button.
- `Modifiers { get; init; } -> SlotModifiers` — Held exactly (None: a plain click).
- `Pad { get; init; } -> KeyChord?` `0.2.14` — A game controller's button or combination instead of a mouse click (`KeyChord.Parse("Pad:LS")`, `"Pad:LB+A"`...
- `Take { get; init; } -> bool` — The game never sees the press (no pick-up, no move).

## SlotMark `0.2.12` — A mark on a slot: drawn over the game's slot, in this player's game only.
- `SlotMark()`
- `SlotMark(Color Color, SlotMarkStyle Style = SlotMarkStyle.Border, float Thickness = 3)`
- `Color { get; init; } -> Color` — The mark's colour (use alpha for `SlotMarkStyle.Fill`).
- `Deconstruct(out Color Color, out SlotMarkStyle Style, out float Thickness) -> void`
- `Equals(SlotMark other) -> bool`
- `static operator !=(SlotMark left, SlotMark right) -> bool`
- `static operator ==(SlotMark left, SlotMark right) -> bool`
- `Style { get; init; } -> SlotMarkStyle` — How the mark is drawn.
- `Thickness { get; init; } -> float` — The line width of a border, and the gap of a corner square, in pixels at UI scale 1 (at least 1 pixel is drawn).

## SlotMarkStyle `0.2.12` — How a mark is drawn on a slot.
enum: Border, Fill, Corner

## SlotModifiers `0.2.12` — Modifier keys held with a click (exact: Ctrl alone is not Ctrl+Shift).
enum: None, Ctrl, Shift, Alt

## StatusLine — A status line of a mod (see `StatusLines`).
- `Dispose() -> void` — Removes the line.
- `Id { get; } -> string` — The line's name within its mod: giving the same one again replaces the line.
- `ModId { get; } -> string` — The mod that added it ("kiln" for Kiln's own).
- `Text { get; } -> IReadOnlyList<string>` — The lines this entry reports right now (a source runs now, on the calling thread).

## StatusLines — Persistent status lines of mods.
- `static Add(Func<string?> source, string? id = null) -> StatusLine` — Adds a line whose text `source` computes whenever someone looks.
- `static All() -> IReadOnlyList<ModStatus>` — Every mod that has lines, in load order, with the lines as of now.
- `static Lines(string modId) -> IReadOnlyList<string>` — The mod's lines now (in the order it added them); empty when it has none.
- `static Remove(string id) -> bool` — Removes the calling mod's line `id`; false when it has none.
- `static Set(string id, string? text) -> StatusLine?` — Sets the text of line `id` of the calling mod, creating it (it stays until changed).
- `static Summary() -> string` — The status as text, one block per mod: `mod-id 1.2.0` and its lines indented.
- `static WriteToLog(Logger? log = null) -> void` — Writes `StatusLines.Summary` into the log (one line per status line, tagged "status").

## TextAlign — Text alignment for `RenderDraw.Text` and its game-style overload.
enum: Left, Center, Right

## TextStyle — Text look for `RenderDraw.Text`.
enum: Plain, Shadow, Outline

## ToastKind — The kind of a `Hud.Toast` message, which sets its look.
enum: Info, Success, Warning, Error

## ToolInput `0.2.44` — Tool input sessions: a mod holds keys, mouse buttons, the wheel, the hotbar and game actions back from the game while one of its tools is in use, and gets them itself.
- `static Available { get; } -> bool` — Sessions can begin here (capability `ui.tool_input`).
- `static Begin(ToolInputOptions options) -> ToolInputSession` — Begins a session with `options`: from now until it ends, what they name is the mod's and not the game's.
- `static HotbarAvailable { get; } -> bool` — `ToolInputOptions.Hotbar` works here (capabilities `ui.tool_input` and `client.actionbar_hold`).

## ToolInputEnd `0.2.44` — Why a tool input session ended (`ToolInputSession.Ended`).
enum: None, Closed, GameMenu, Death, World, Unloaded

## ToolInputOptions `0.2.44` — What `ToolInput.Begin` holds back from the game and hands to the mod.
- `Chords { get; init; } -> IReadOnlyCollection<KeyChord>` — Presses taken only with exactly these modifiers (Ctrl+Z, Shift+R); the same key with other modifiers goes on to the...
- `DisplayName { get; init; } -> string?` — A name for kiln.log and the refusals of other sessions; null or empty: the mod's id.
- `HoldActions { get; init; } -> IReadOnlyCollection<GameAction>` — The game's own actions held released at every input sample, whatever the player bound them to (capability...
- `Hotbar { get; init; } -> bool` — The game's action bar (hotbar) keeps its slot, whatever the player bound to change it: the wheel, the slot keys, a...
- `Keys { get; init; } -> IReadOnlyCollection<uint>` — Keyboard keys taken with any modifiers, as `KeyPress.Code` gives them (the Keys page's codes: letters and digits are...
- `OnEnd { get; init; } -> Action<ToolInputEnd>?` — Once, when the session ends, with the reason, on the thread that ended it (as the mod; not for...
- `OnKey { get; init; } -> Action<KeyPress>?` — A taken key or button: its press, repeats and release (`KeyPress.Owned` for the repeats and the release...
- `OnWheel { get; init; } -> Action<ToolInputWheel>?` — A taken notch of the wheel.
- `Pointer { get; init; } -> bool` — The left and right mouse buttons over the game's view go to `ToolInputOptions.OnKey` (press, release, with...
- `Wheel { get; init; } -> bool` — The wheel's notches go to `ToolInputOptions.OnWheel` (with the modifiers held), not to the game.

## ToolInputSession `0.2.44` — A tool input session (`ToolInput.Begin`).
- `Active { get; } -> bool` — It began and has not ended.
- `DisplayName { get; } -> string` — Its name: `ToolInputOptions.DisplayName`, else the mod's id.
- `Dispose() -> void` — Ends the session (`ToolInputEnd.Closed`); nothing after it.
- `Ended { get; } -> ToolInputEnd` — Why it ended; `ToolInputEnd.None` while active or when it never began.
- `IsDown(uint code) -> bool` — A key or button the session took (`ToolInputOptions.Keys`, `ToolInputOptions.Chords`, `ToolInputOptions.Pointer`) is...
- `Ok { get; } -> bool` — The session began.
- `Reason { get; } -> string?` — Why it did not begin; null when `ToolInputSession.Ok`.

## ToolInputWheel `0.2.44` — One notch of the mouse wheel a session took (`ToolInputOptions.Wheel`).
- `ToolInputWheel()`
- `ToolInputWheel(int Delta, bool Horizontal, KeyMods Mods)`
- `Delta { get; init; } -> int` — +1 for a notch up (or right, `Horizontal`), -1 for down (or left).
- `Horizontal { get; init; } -> bool` — A tilt of the wheel (left or right) rather than a turn.
- `Mods { get; init; } -> KeyMods` — Ctrl, Shift and Alt held at the notch.

## TooltipColor `0.2.12` — A tooltip line's colour: the game's own palette (the rarity colours of the detail's header), a positive and a negative colour, and a muted one.
enum: Default, Positive, Negative, Common, Uncommon, Rare, Epic, Legendary, Unique, Muted

## TooltipLine `0.2.12` — One line in the game's item detail view: its text, colour, and whether it uses the game's smaller detail text size.
- `TooltipLine()`
- `TooltipLine(UiText Text, TooltipColor Color = TooltipColor.Default, bool Small = false)`
- `Color { get; init; } -> TooltipColor` — The line's colour.
- `Deconstruct(out UiText Text, out TooltipColor Color, out bool Small) -> void`
- `Equals(TooltipLine other) -> bool`
- `static operator !=(TooltipLine left, TooltipLine right) -> bool`
- `static operator ==(TooltipLine left, TooltipLine right) -> bool`
- `Small { get; init; } -> bool` — True to use the game's smaller detail text size.
- `Text { get; init; } -> UiText` — The line's text.

## TooltipPlace `0.2.12` — Where a tooltip line goes in the game's item detail view.
enum: End, AfterStats

## Ui — Kiln's overlay: windows, per-frame drawing, the Kiln menu; the game's screens (`Screens`), entries in its menus (`Menus`), crafting menus (`Crafting`) and full mod...
- `static AddConfigPage(string modId, Action<UiDraw> draw) -> IDisposable` — Adds a page to the Kiln menu's config tab for `modId` (the seam for the config registry: a config editor registers...
- `static Available { get; } -> bool` — The overlay exists in this process (a game client with a supported renderer).
- `static CanConfirm { get; } -> bool` `0.2.35` — The game's own confirmation dialog can ask the player now (capability `ui.confirm`): a game client on the build Kiln...
- `static CanOpenEntityScreen(EntityScreenKind screen) -> bool` `0.2.35` — True when `Ui.OpenEntityScreen` can ask the game for `screen` now (capability `ui.entity_screens`): a game client on...
- `const CharacterPreviewCapability = "ui.character_preview" -> string` `0.2.35` — The local-character preview's capability: available on a game client whose build has every engine site the preview...
- `static Confirm(string title, string body, string yes, string no, CancellationToken cancellationToken = default(CancellationToken)) -> Task<bool>` `0.2.35` — Asks the player a yes/no question in the game's own confirmation dialog (the window the game uses for its...
- `const ConfirmCapability = "ui.confirm" -> string` `0.2.35` — The game's own confirmation dialog for a mod's question (`Ui.Confirm`).
- `static ConfirmUnavailableReason { get; } -> string` `0.2.35` — Why `Ui.CanConfirm` is false, in plain words; empty when it is true.
- `static CreateCharacterPreview(int width, int height) -> UiCharacterPreview` `0.2.35` — Creates a session/local-player-bound character preview (each dimension 1..4096).
- `static EntityScreenNavAvailable { get; } -> bool` `0.2.44` — True when `Ui.OpenEntityScreenSession` can open a session now (capability `ui.entity_screens.nav`): a game client on...
- `const EntityScreenNavCapability = "ui.entity_screens.nav" -> string` `0.2.44` — The capability of `Ui.OpenEntityScreenSession`: a navigation session over an NPC's or a station's crafting screen.
- `static EntityScreenNavUnavailableReason { get; } -> string` `0.2.44` — Why `Ui.EntityScreenNavAvailable` is false, in plain words; empty when it is true.
- `const EntityScreensCapability = "ui.entity_screens" -> string` `0.2.35` — The capability of `Ui.OpenEntityScreen`: the game's screens about an entity.
- `static EntityScreenUnavailableReason(EntityScreenKind screen) -> string` `0.2.35` — Why `Ui.CanOpenEntityScreen` is false for `screen`, in plain words; empty when it is true.
- `static FindWindow(string modId, string placementId) -> UiWindowHandle?` `0.2.23` — A window of `modId` that accepts docks (`UiWindowOptions.AcceptDock`), by its `UiWindowOptions.PlacementId` (else...
- `static Frame -> Action<UiDraw>?` — Every overlay frame (render thread).
- `static ItemIconsAvailable { get; } -> bool` `0.2.7` — Whether `Ui.ItemImage` draws the game's icons here (a game client whose overlay draws, with this Kiln's kiln.ui and...
- `static ItemImage(ItemId item) -> UiImage?` `0.2.7` — The game's own icon of `item` as an image for `UiDraw.Image`, `UiDraw.ImageButton` and `RenderDraw.Image` (since...
- `static ItemImageAsShown(ItemId item) -> UiImage?` `0.2.34` — `Ui.ItemImage` of the item the game shows for `item` (`Items.ShownAs`; since 0.2.0-dev.32.1): for an item as a slot...
- `static LoadFont(byte[] ttf) -> UiFontFile?` `0.2.8` — A TrueType or OpenType font (TTF or OTF) for your own windows (a theme's `UiThemeSpec.Font`, or `UiDraw.ModFont`).
- `static LoadFont(string path) -> UiFontFile?` `0.2.8` — A font file (absolute, or relative to the calling mod's folder); null when it is missing (see `Ui.LoadFont`).
- `static LoadImage(byte[] png) -> UiImage?` — A PNG (8-bit RGBA/RGB/grey, up to 4096x4096) as an image for Kiln windows; null when it is not a PNG or there is no...
- `static LoadImage(string path) -> UiImage?` — A PNG file (absolute, or relative to the calling mod's folder).
- `static MenuOpen { get; set; } -> bool` — The Kiln menu (mods, network, keys).
- `static OpenEntityScreen(EntityId target, EntityScreenKind screen, CancellationToken cancellationToken = default(CancellationToken)) -> Task<EntityScreenOpenResult>` `0.2.35` — Opens one of the game's own screens about an entity for the local player: `screen` about `target`, the screen the...
- `static OpenEntityScreenSession(EntityId target, EntityScreenKind screen, IReadOnlyList<EntityScreenNavEntry> entries, int selected = 0, CancellationToken cancellationToken = default(CancellationToken)) -> Task<EntityScreenSessionResult>` `0.2.44` — Opens `screen` about `target` (as `Ui.OpenEntityScreen`) with the mod's own `entries` in the screen's top navigation...
- `static OpenScreens { get; } -> IReadOnlyList<UiScreen>` — The screens open now, the top one last.
- `static OpenWheel(IReadOnlyList<string> entries, Action<int>? onResult = null, UiWheelOptions? options = null) -> UiWheel?` — Opens a radial wheel (`UiWheel`) with `entries`; `onResult` gets the chosen index or -1 (render thread).
- `static Screen(UiText title, Action<UiDraw> draw, UiScreenOptions? options = null) -> UiScreen` — A full screen drawn by `draw` every frame while open (closed at first).
- `static Status { get; } -> UiStatus` — Overlay diagnostics.
- `static Window(string title, Action<UiDraw> draw, UiWindowOptions? options = null) -> UiWindow` — Creates a window drawn by `draw` every frame while open.

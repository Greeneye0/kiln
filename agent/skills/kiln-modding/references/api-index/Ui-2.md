# Ui (Kiln.Ui): part 2 of 5

## KeyChord — A key with modifiers, written like "F8", "Ctrl+K", "Shift+Alt+F2", "Insert", "Numpad5", "Backquote", "Key223", or a mouse input (since 0.2.0-dev.27): "Mouse4"...
- `KeyChord()`
- `KeyChord(uint VirtualKey, KeyMods Mods)`
- `IsNone { get; } -> bool` — True for `KeyChord.None`: no key.
- `IsPad { get; } -> bool` `0.2.14` — A game controller's button (optionally with shoulders, triggers or stick clicks held).
- `Mods { get; init; } -> KeyMods` — The modifiers held with it.
- `static readonly None -> KeyChord` — No key (the default value); written "None".
- `static Parse(string text) -> KeyChord` — Parses "Ctrl+Shift+F8" like `KeyChord.TryParse`.
- `static TryParse(string? text, out KeyChord chord) -> bool` — Parses "Ctrl+Shift+F8"; false for an unknown key name.
- `VirtualKey { get; init; } -> uint` — The Windows virtual-key code of the key (the mouse buttons and the wheel have codes too, described above); 0 for none.

## KeyContext `0.2.63` — One mutually exclusive choice, such as which map tool is active.
- `Active { get; set; } -> string?` — Which value can fire now, or null to activate none.
- `Follows { get; } -> string?` `1.0.0` — The value Kiln sets `KeyContext.Active` from: the name a data pack writes in its key's `context.of` ("game.screen")...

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
enum: None, Ctrl, Shift, Alt, PadLB `0.2.14`, PadRB `0.2.14`, PadLT `0.2.14`, PadRT `0.2.14`, PadLS `0.2.63`, PadRS `0.2.63`

## KeyOwnEnd `0.2.22` — Why a press a listener owned (`KeyListenFlags.Own`) ended without its release (`KeyPress.Ended`).
enum: None, Focus, World, Lost

## KeyPress `0.2.11` — One press or release of a key or a mouse input, as Kiln's overlay got it from the game's window (before the game sees it).
- `KeyPress()`
- `KeyPress(uint VirtualKey, uint ScanCode, KeyMods Mods, bool Down, bool Repeat, bool TextInput, bool Captured)`
- `Captured { get; init; } -> bool` — Kiln's overlay has the input now (the Kiln menu or a Kiln screen is open).
- `Chord { get; } -> KeyChord` — The press as the Kiln menu's Keys page saves it: `KeyPress.Code` with `KeyPress.Mods`.
- `Code { get; } -> uint` — The code a binding stores for this press (`KeyInput.PressCode`): a punctuation key is the key at that place of a US...
- `Controller { get; init; } -> int` `0.2.22` — For a game controller's button (`KeyPress.IsPad`) the controller, 0 to 3 (XInput's user index).
- `Down { get; init; } -> bool` — A press (true) or a release.
- `Ended { get; init; } -> KeyOwnEnd` `0.2.22` — Not `KeyOwnEnd.None`: this is no real release but the end of ownership of a press the listener owned...
- `IsMouse { get; } -> bool` — A mouse input: the middle or a side button, or a notch of the wheel.
- `IsPad { get; } -> bool` `0.2.14` — A game controller's button (`KeyListenFlags.Pad`).
- `IsPointer { get; } -> bool` `0.2.22` — The left (0x01) or right (0x02) mouse button, which only an owning listener gets (`KeyListenFlags.Pointer`).
- `Leaked { get; init; } -> bool` `0.2.22` — The game saw this owned press go down after all (Alt+F4, which always reaches the game, or a mouse record Kiln could...
- `Mods { get; init; } -> KeyMods` — Ctrl, Shift and Alt held at the time, or the held shoulders, triggers and stick clicks on a controller.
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

## ModIcon `1.0.0` — The picture a mod shows in Kiln's menus and the launcher: its own icon, or the default emblem of its engine (`ModIcons`).
- `Emblem { get; } -> string` — The emblem family of the mod's engine: `kiln`, `shroudforge`, `eml`, `xhl` or `other`.
- `IsDefault { get; } -> bool` — True when the picture is the default emblem.
- `Path { get; } -> string?` — The mod's own icon file when it is the picture; null when the default emblem shows (no icon, a missing file, one...
- `Png { get; } -> ReadOnlyMemory<byte>` — The picture as PNG bytes (the mod's file as it is, or the emblem's 256 x 256 sRGB master): give them to...

## ModIcons `1.0.0` — Which picture a mod shows: its own icon when it can be read, else the default emblem of its engine.
- `const Convention = "mod-icon.png" -> string` — The file name of a mod's icon in every framework: `mod-icon.png` at the root of the mod's folder (no manifest...
- `static Default(string engine) -> ModIcon` — The default emblem of `engine` (see `ModIcons.EmblemOf`).
- `static EmblemOf(string engine) -> string` — The emblem family of an engine kind (the Mods page's engines: `kiln`, `native`, `plugin`, `shroudforge`, `eml`...
- `static Emblems { get; } -> IReadOnlyList<string>` — The emblem families, in the order of the design's sheet.
- `static For(string engine, string? folder) -> ModIcon` — The picture of the mod of engine `engine` in `folder` (a mod folder; a file, for engines whose mod is one DLL, has...
- `static Image(ModIcon icon) -> UiImage?` — `icon` as an image to draw (a `UiRowContent.Icon`, `UiDraw.NineSliceImage`, `UiKit.ModPicture`): the same image...
- `const MaxBytes = 2097152 -> int` — The largest icon file read, in bytes; a larger one shows the emblem.
- `const MaxEdge = 1024 -> int` — The longest side read, in px; a larger icon shows the emblem.
- `static Of(string modId) -> ModIcon` — The picture of the Kiln mod `modId` (`Mods.Get`, loaded or not); the Kiln emblem for an id Kiln never saw.
- `const SafeSize = 214 -> int` — The middle square that holds the icon's silhouette (21 px free on each side).
- `const Size = 256 -> int` — An icon's side in px: 256 x 256, sRGB, straight alpha.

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

## PadBackend `0.2.61` — Where a controller's rumble (and touchpad) goes (`PadRumbleState.Backend`).
enum: None, XInput, DualSenseUsb

## PadBackends `0.2.61` — `PadBackend`'s names for players.
- `static DisplayName(this PadBackend backend) -> string` — The backend's name for a player ("XInput", "wired DualSense", "none"); never null.

## PadButtons `0.2.22` — A game controller's buttons as bits (`PadState.Buttons`): bit `code - 0x200` of the `KeyChord` codes of "Pad:" chords (kiln_ui.h KILN_UI_VK_PAD_*), the triggers as...
enum: None, Up, Down, Left, Right, Start, Back, LeftStick, RightStick, LB, RB, A, B, X, Y, LT, RT

## PadInput `0.2.22` — The game controllers, read only: what the game's last poll of each read (the game polls XInput every frame), for a mod that follows the sticks or the triggers rather...
- `static Available { get; } -> bool` — True where Kiln reads the controllers: a game client whose Kiln has kiln.ui.input and saw the game load XInput.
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

## Render — Render events, the game's camera and frame diagnostics (client).
- `static Available { get; } -> bool` — Render events and drawing work in this process (a game client with Kiln's overlay).
- `static Camera { get; } -> RenderCamera` — The latest camera.
- `static CameraAvailable { get; } -> bool` — The game's camera is found on this build (world drawing works).
- `static CreateFaces(ReadOnlySpan<WorldFace> faces, WorldFaceOptions? options = null, string? displayName = null) -> WorldFaceBatch` `0.2.44` — A batch of world faces for the calling mod (since 0.2.0-dev.32.16), drawn at every frame until it is disposed.
- `static CreateRings(ReadOnlySpan<WorldRing> rings, WorldRingOptions? options = null, string? displayName = null) -> WorldRingBatch` `0.2.73` — A batch of rings on the scene for the calling mod (since 0.2.0-dev.33.27), drawn at every frame until it is disposed.
- `static CreateTexture(int width, int height, string? displayName = null) -> RenderTexture` `0.2.42` — A render texture of `width` x `height` pixels (1..4096 each) for the calling mod (since 0.2.0-dev.32.14).
- `static DrawSurface(SceneSurface surface, SurfacePass pass) -> SurfaceDraw` `0.2.61` — Draws `surface` with `pass` for the calling mod (since 0.2.0-dev.33.3), at every frame until the result is disposed.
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
- `static OverrideSurface(Func<SceneSurface, SurfacePass, SurfacePass> edit) -> IDisposable` `0.2.61` — Edits the pass of every scene surface, every mod's, before Kiln hands it to the overlay (since 0.2.0-dev.33.3)...
- `static RingsAvailable { get; } -> bool` `0.2.73` — Rings on the scene (`Render.CreateRings`) work on this client: `Render.FacesAvailable` and `Render.FaceDepthAvailable`.
- `static Stats { get; } -> RenderStats` — Frame diagnostics.
- `static SurfaceDepthAvailable { get; } -> bool` `0.2.61` — `Render.SurfaceDepthCapability` is available now.
- `const SurfaceDepthCapability = "render.surface_depth" -> string` `0.2.61` — Scene surfaces tested against the game's scene depth (`WorldFaceDepth.Tested`): the depth world faces read...
- `const SurfacePassCapability = "render.surface_pass" -> string` `0.2.61` — Scene surfaces (`Render.DrawSurface`): available on a game client once Kiln's overlay draws with Vulkan on the...
- `static SurfacesAvailable { get; } -> bool` `0.2.61` — `Render.SurfacePassCapability` is available now.
- `static SurfaceStats { get; } -> SceneSurfaceStats?` `0.2.61` — Every mod's scene surfaces together and why they are off; null without kiln.render's scene surfaces.
- `const TextureCapability = "ui.render_texture" -> string` `0.2.42` — Render textures and frame capture (`Render.CreateTexture`): available on a game client once Kiln's overlay draws...
- `static TexturesAvailable { get; } -> bool` `0.2.42` — `Render.TextureCapability` is available now.
- `static TextureStats { get; } -> RenderTextureStats?` `0.2.42` — Every mod's render textures together, and why they are off; null without kiln.render v6.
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
- `CaptureWorld(RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` `0.2.61` — Asks for one capture of the world before the game draws its HUD (and before Kiln's overlay, mods' UI included)...
- `CaptureWorldEvery(TimeSpan interval, RenderCaptureArea? area = null, bool readBack = false) -> RenderTextureReason` `0.2.61` — Like `RenderTexture.CaptureWorld`, again every `interval` (16 ms to one hour) until `RenderTexture.StopCapturing`...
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
- `WorldCapture { get; } -> bool` `0.2.61` — The picture the texture holds now comes from a world capture (`RenderTexture.CaptureWorld`): the world before the...

## RenderTextureReason `0.2.42` — Why a `RenderTexture` is in its state, or why a capture was refused (`RenderTexture.Capture`).
enum: None, NoBackend, OverlayOff, Unreadable, Format, Released, OwnerUnloaded, WorldChanged, DeviceChanged, GpuMemory, OwnerLimit, TotalLimit, MemoryLimit, PictureChanged, ImageLimit, NoWorldSource `0.2.61`

## RenderTextureReasons `0.2.61` — Readable names of `RenderTextureReason` values.
- `static DisplayName(this RenderTextureReason reason) -> string` — A short readable name of `reason` for logs and UIs; never null or empty (a value this Kiln does not know reads...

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

## SavedWindowPlacement `0.2.61` — What Kiln keeps for a window that remembers its placement (`UiWindow.RememberedPlacement`, since 0.2.0-dev.33.3): the window's point (`SavedWindowPlacement.PivotX`...
- `SavedWindowPlacement(float X, float Y, float PivotX, float PivotY, float Width, float Height)`
- `DisplayName { get; } -> string` — A short description for logs and tooltips, never null or empty ("Saved placement: centre at 50%, 40%, 640 x 480").
- `Height { get; init; } -> float` — The height it had, in pixels at UI scale 1.
- `PivotX { get; init; } -> float` — The remembered point of the window, as a fraction of its width (0.5 = the centre).
- `PivotY { get; init; } -> float` — The remembered point of the window, as a fraction of its height (0.5 = the centre).
- `Width { get; init; } -> float` — The width it had, in pixels at UI scale 1 (an `UiWindowOptions.AutoResize` window is not given it back: it follows...
- `X { get; init; } -> float` — The pivot point, as a fraction of the viewport's width.
- `Y { get; init; } -> float` — The pivot point, as a fraction of the viewport's height.

## SceneSurface `0.2.61` — Where a render texture's picture shows in the world (`Render.DrawSurface`): a flat four-cornered surface around `Center`, `Width` along `Right` and `Height` along `Up`.
- `SceneSurface(WorldPosition Center, Vector3 Right, Vector3 Up, float Width, float Height, RenderTexture Texture, string DisplayName)`
- `Center { get; init; } -> WorldPosition` — The surface's centre (world metres, within 1e9 of 0).
- `DisplayName { get; init; } -> string` — The name given, or "Scene surface".
- `Height { get; init; } -> float` — Metres along `Up`, above 0 and at most 65,536.
- `Right { get; init; } -> Vector3` — The texture's +x direction in the world (any length but 0; not parallel to `Up`).
- `Texture { get; init; } -> RenderTexture` — The render texture whose newest picture it shows (any mod's; nothing while it has none).
- `Up { get; init; } -> Vector3` — The texture's top direction in the world (any length but 0).
- `Width { get; init; } -> float` — Metres along `Right`, above 0 and at most 65,536.

## SceneSurfaceStats `0.2.61` — `Render.SurfaceStats`: the scene surfaces of every mod.
- `SceneSurfaceStats()`
- `SceneSurfaceStats(bool Available, int Live, int Drawn, bool DepthLive, long Frames, string Detail)`
- `Available { get; init; } -> bool` — Surfaces draw now (`Render.SurfacePassCapability`'s native side).
- `DepthLive { get; init; } -> bool` — The last overlay frame had the scene depth.
- `Detail { get; init; } -> string` — Why surfaces or their depth are off, in words; empty when nothing is.
- `DisplayName { get; } -> string` — "Scene surfaces".
- `Drawn { get; init; } -> int` — Surfaces drawn in the last overlay frame.
- `Frames { get; init; } -> long` — Overlay frames that drew surfaces.
- `Live { get; init; } -> int` — Live surfaces, all mods.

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
- `static Remove(string id) -> bool` — Removes the calling mod's line `id`; false when it has none, and for a late call (your mod has unloaded; since 1.0)...
- `static Set(string id, string? text) -> StatusLine?` — Sets the text of line `id` of the calling mod, creating it (it stays until changed).
- `static Summary() -> string` — The status as text, one block per mod: `mod-id 1.2.0` and its lines indented.
- `static WriteToLog(Logger? log = null) -> void` — Writes `StatusLines.Summary` into the log (one line per status line, tagged "status").

## SurfaceDraw `0.2.61` — A `SceneSurface` drawn with a `SurfacePass` for a mod (since 0.2.0-dev.33.3), by Kiln's overlay at every frame while it lives: under world faces, Kiln's windows and...
- `DepthTested { get; } -> bool` — The last frame tested it against the scene depth.
- `Detail { get; } -> string` — Why, in words; empty when nothing is wrong.
- `DisplayName { get; } -> string` — The surface's name (`SceneSurface.DisplayName`).
- `Dispose() -> void` — Ends the draw now.
- `EffectivePass { get; } -> SurfacePass` — The pass drawn: `SurfaceDraw.Pass` after every `Render.OverrideSurface` edit.
- `Frame { get; } -> ulong` — The overlay frame (present count) that last drew it; 0 before the first.
- `LastFrame { get; } -> SurfaceDrawOutcome` — What the last overlay frame did with it.
- `Pass { get; } -> SurfacePass` — The pass the mod asked for.
- `Reason { get; } -> SurfaceDrawReason` — Why it is in its state (None while live).
- `State { get; } -> SurfaceDrawState` — The current state, also after disposal.
- `Surface { get; } -> SceneSurface` — Where it draws (the last `SurfaceDraw.Update`'s).
- `Update(SceneSurface surface, SurfacePass pass) -> SurfaceDrawReason` — Registers the surface again with a new placement and pass: the new native record replaces the old in the same step...

## SurfaceDrawOutcome `0.2.61` — What Kiln's last overlay frame did with a live `SurfaceDraw`.
enum: Drawn, Waiting, Hidden, NoTexture, OutOfView, NoDepth, NoCamera, Ended, Gpu

## SurfaceDrawOutcomes `0.2.61` — Display names of `SurfaceDrawOutcome`.
- `static DisplayName(this SurfaceDrawOutcome outcome) -> string` — A short, readable name of the outcome.

## SurfaceDrawReason `0.2.61` — Why a `SurfaceDraw` is in its state.
enum: None, NoBackend, OverlayOff, Released, OwnerUnloaded, WorldChanged, Replaced

## SurfaceDrawReasons `0.2.61` — Display names of `SurfaceDrawReason`.
- `static DisplayName(this SurfaceDrawReason reason) -> string` — A short, readable name of the reason.

## SurfaceDrawState `0.2.61` — A `SurfaceDraw`'s state.
enum: Live, Ended, Unavailable

## SurfaceDrawStates `0.2.61` — Display names of `SurfaceDrawState`.
- `static DisplayName(this SurfaceDrawState state) -> string` — A short name of the state for logs and tools.

## SurfacePass `0.2.61` — How a `SceneSurface` draws (`Render.DrawSurface`): its tint, how it meets the scene's depth and its texture coordinates.
- `SurfacePass(Color Tint, WorldFaceDepth Depth, Vector4 UvTransform, string DisplayName)`
- `static Default { get; } -> SurfacePass` — The whole texture as captured, tested against the scene's depth.
- `Depth { get; init; } -> WorldFaceDepth` — How the surface meets the scene (`WorldFaceDepth.Tested`: a part behind terrain, a wall or a character is not drawn...
- `DepthBias { get; init; } -> float` — Metres a part may lie behind the scene and still count as in front, 0..1000 (default 0.02: a surface on a wall stays...
- `DepthBiasPerMetre { get; init; } -> float` — Plus this share of the part's distance, 0..1 (default 0.001: 1 mm per metre).
- `DisplayName { get; init; } -> string` — The name given, or "Surface pass".
- `Hidden { get; init; } -> bool` — Kept but not drawn (no overlay frame is drawn for it).
- `Priority { get; init; } -> int` — The drawing order among surfaces (higher later: on top), then the order of creation.
- `Tint { get; init; } -> Color` — Multiplies each texel, alpha included (`Color.White`: as captured).
- `UvTransform { get; init; } -> Vector4` — Texture coordinates: X, Y scale and Z, W offset (a corner's 0..1 position times the scale plus the offset; (1, 1, 0...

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

# Ui (Kiln.Ui): part 2 of 6

## HudPanelOptions `0.2.57` — The default placement and drawing options of a mod's own HUD panel.
- `Anchor { get; init; } -> HudAnchor` — Where the panel's pivot sits on the viewport before adding the offsets.
- `Height { get; init; } -> float` — Height at scale 1, in `HudPanelOptions.Units`.
- `MaxScale { get; init; } -> float` — Largest player scale.
- `MinScale { get; init; } -> float` — Smallest player scale.
- `OffsetX { get; init; } -> float` — Distance right of the anchor in `HudPanelOptions.Units`.
- `OffsetY { get; init; } -> float` — Distance below the anchor in `HudPanelOptions.Units`.
- `PivotX { get; init; } -> float?` — Horizontal pivot on the panel, from 0 (left) to 1 (right).
- `PivotY { get; init; } -> float?` — Vertical pivot on the panel, from 0 (top) to 1 (bottom).
- `PlayHudOnly { get; init; } -> bool` — Hide during play when `GameScreen.CoversWorld` is true.
- `Preview { get; init; } -> Action<UiDraw>?` — Optional sample drawn on the render thread during arrangement.
- `Resizable { get; init; } -> bool` — Whether a player can change the uniform scale.
- `Title { get; init; } -> string?` — Label for a layout editor.
- `Units { get; init; } -> HudPanelUnits` — Units for both dimensions and offsets.
- `Width { get; init; } -> float` — Width at scale 1, in `HudPanelOptions.Units`.

## HudPanelSnapshot `0.2.57` — One entry in `Hud.Panels`.
- `Defaults { get; } -> HudPanelLayout` — The layout restored by a reset.
- `GamePart { get; } -> GameHudPart?` `0.2.59` — The game's own HUD part this entry arranges, or null for a mod's panel and a line box.
- `HasPreview { get; } -> bool` — Whether a preview callback is available to Kiln.
- `Id { get; } -> string` — Stable local id.
- `IsPreview { get; } -> bool` — Whether Kiln selected a preview instead of ordinary drawing this frame.
- `IsVisible { get; } -> bool` — Whether the normal renderer should draw the panel this frame.
- `Layout { get; } -> HudPanelLayout` — The current authored layout including pending edits, before fitting to the display.
- `LineGroup { get; } -> HudAnchor?` — The original anchor of a shared HUD-line box, or null for a self-drawn panel.
- `MaxScale { get; } -> float` — Maximum user multiplier.
- `MinScale { get; } -> float` — Minimum user multiplier.
- `ModId { get; } -> string` — Stable owner id.
- `ModName { get; } -> string` — The owner's display name.
- `Placement { get; } -> UiPlacement?` — Last placement in window units, or null if unmeasured.
- `Rect { get; } -> UiRect` — Measured display pixels.
- `Resizable { get; } -> bool` — Whether the editor may change the scale.
- `Scale { get; } -> float` — Effective display pixels per unit, or zero if unmeasured.
- `Title { get; } -> string` — Editor label, falling back to the panel id.
- `Units { get; } -> HudPanelUnits?` — Panel units.

## HudPanelUnits `0.2.57` — The units of a HUD panel's dimensions and offsets.
enum: UiPixels, Canvas1080

## HudScreen — keen::HudScreenType (reflected enum of client 26404966): the screen open in game.
enum: Invalid, InGame, SystemMenu, SettingsMenu, InGameMenu, Map, Journal, Character, PlayerCrafting, Backpack, SkillTree, SkillTreeRespec, FlameAltar, AltarUpgrade, FlameUpgrade, AltarDeactivate, AltarReskill, AltarItemPickup, LoreReading, Signpost, LogicEditor, ReadOnlyLootChest, StorageChest, Collection, FeedingStation, StationBasedCrafting, NpcDialog, NpcCrafting, FactoryCrafting, BlueprintMultiTool, BlueprintMultiToolMaterialCatalog, OvergrowthMultiTool, DecayMultiTool, ScrewdriverMultiToolBuildingMode, ScrewdriverMultiToolGraphManager, ScrewdriverMultiToolEntityConfig, TerraformingSideMenu, NpcSummonerMenu, UserFeedback, TwitchDrops, RedeemCommerceProducts, CommerceProductChest, ItemTinting, TextChat, Social, ShroudForge, CharacterCustomization, Rename, TakeScreenshot, InfoPopup, NewCommerceUnlock, NoUi, TechGallery, YcPlayground

## HudValue `0.2.3` — The HUD pairs a provider can replace.
enum: Health, Stamina, Mana

## InventoryPanelOptions `0.2.12` — Options of a panel beside the game's inventory screens (`Inventory.AddPanel`).
- `Interactive { get; init; } -> bool` — Buttons in the panel take the mouse while it is over the panel (the game does not see those clicks).
- `Screens { get; init; } -> InventoryScreens` — The screens it shows on (both by default).
- `Side { get; init; } -> InventoryPanelSide` — Where the panel sits beside the slots.
- `Style { get; init; } -> UiStyle` — The panel's look; `UiStyle.Player` by default (the game's look unless the player chose another).
- `Theme { get; init; } -> UiTheme?` — Your own theme for the panel (`Themes.Define`), over `InventoryPanelOptions.Style`.
- `When { get; init; } -> Func<InventoryScreen, bool>?` — Show only when this returns true (e.g. chests only once their entity is known); null = always.
- `Width { get; init; } -> float` — Width in pixels at scale 1 (height fits the contents).

## InventoryPanelSide `0.2.12` — Where a panel sits beside the game's slots.
enum: Right, Left, Below

## InventoryScreen `0.2.12` — One of the game's inventory screens, open now (`Inventory.Screen`).
- `InventoryScreen()`
- `InventoryScreen(InventoryScreenKind Kind, HudScreen Hud, EntityId Container)`
- `Container { get; init; } -> EntityId` — On a chest screen: the chest's entity (the game's play.target; for a chest the server sent, the server's id of it).
- `Hud { get; init; } -> HudScreen` — The game's screen (Backpack, InGameMenu, StorageChest, CommerceProductChest).
- `Kind { get; init; } -> InventoryScreenKind` — Backpack or chest.
- `static Of(GameScreen screen) -> InventoryScreen?` — The inventory screen of a game screen, or null (any other screen: the play view, a station, the map...).

## InventoryScreenChangedEvent `0.2.12` — Posted on Kiln's event bus when one of the game's inventory screens opens, closes or changes (another chest, the chest's entity named a frame late).
- `InventoryScreenChangedEvent(InventoryScreen? previous, InventoryScreen? current)`
- `Current { get; } -> InventoryScreen?` — The screen after the change; null when none is open.
- `Previous { get; } -> InventoryScreen?` — The screen before the change; null when none was open.

## InventoryScreenKind `0.2.12` — Which of the game's inventory screens is open.
enum: Backpack, Chest

## InventoryScreens `0.2.12` — The inventory screens a panel shows on.
enum: Backpack, Chest, All

## KeyAssignment `0.2.63` — One slot in a binding's immutable `KeyBinding.Assignments` snapshot.
- `Default { get; } -> KeyChord` — The mod's current default.
- `Id { get; } -> string` — Stable slot ID, e.g. "keyboard", "keyboard.num" or "controller".
- `IsController { get; } -> bool` — The pad column, even when the slot is empty.
- `IsOverridden { get; } -> bool` — True for a player choice, even if it matches the current default.
- `Key { get; } -> KeyChord` — The effective chord, including `KeyChord.None` for a cleared slot.

## KeyBinding — One registered key binding (Forge: a KeyMapping).
- `Assignments { get; } -> IReadOnlyList<KeyAssignment>` `0.2.63` — Read-only snapshot in column order, primary first in each column.
- `Category { get; } -> string` — Groups bindings in the Kiln menu (default: the mod's name).
- `Consume { get; set; } -> bool` — Keep the key from the game when it matches (default true).
- `Context { get; } -> KeyContext?` `1.0.0` — The selector the last `KeyBinding.SetContext` restricted this action to (the same instance), or null: never...
- `ContextLabel { get; set; } -> UiText?` `1.0.0` — Optional short text that says when this shortcut works ("While gliding", "World map").
- `ContextValue { get; } -> string?` `1.0.0` — The value of `KeyBinding.Context` this action fires for (the `value` the last `KeyBinding.SetContext` took, as...
- `Default { get; } -> KeyChord` — The key the binding was registered with: its default on that key's device (a "Pad:" chord the controller's, any...
- `Description { get; } -> string` — What the key does, as the Keys page shows it.
- `Dispose() -> void` — Removes the binding.
- `Enabled { get; set; } -> bool` — False: the binding does not fire.
- `Help { get; set; } -> UiText?` `0.2.63` — Optional help text shown in the Keys page's Binding Inspector while this binding is selected (for example...
- `Id { get; } -> string` — The id the binding was registered under ("mymod.toggle").
- `IsDown { get; } -> bool` — Held right now (Forge: isDown()): its keyboard key or mouse input, or its controller button (either one).
- `Key { get; } -> KeyChord` — The key in use (the player's choice from keybinds.json, else `KeyBinding.Default`): its keyboard key or mouse input...
- `KeyboardKey { get; } -> KeyChord` `0.2.59` — The first assigned keyboard key or mouse input in column order, never a controller button; None when there is none.
- `OnGameScreens { get; set; } -> bool` — A key that types something (a letter, digit, punctuation or Space, without Ctrl or Alt) fires only during play or...
- `OnPress { get; set; } -> Action?` — Runs on key press (the game's main thread).
- `OnRelease { get; set; } -> Action?` — Runs on key release.
- `PadKey { get; } -> KeyChord` `0.2.59` — The first assigned controller button in column order; None when there is none.
- `SetContext(KeyContext? context, string? value = null) -> void` `0.2.63` — Restrict this action to one value of a shared selector.
- `TakePresses() -> int` — Presses since the last call (Forge: consumeClick()); counts even without `KeyBinding.OnPress`.
- `WhileCapturing { get; set; } -> bool` — Also fire while the Kiln menu is open (default false).
- `WindowOnly { get; } -> bool` `1.0.0` — A window key (`KeyBindings.RegisterWindowKey`): it fires only while one of its mod's windows or screens has the...

## KeyBindings — Key bindings: register, remap, persist (`<configDir>/keybinds.json`: kiln/config or the profile's configDir).
- `static All { get; } -> IReadOnlyList<KeyBinding>` — Every registered binding.
- `static FilePath { get; } -> string?` — The path of keybinds.json (the profile's config folder when one is active, else kiln/config); null when it cannot be...
- `static Find(string id) -> KeyBinding?` — The binding with this id, or null.
- `static HintKey(KeyBinding binding) -> string?` `1.0.0` — The keyboard legend of `binding`'s key for a `UiHint.Key` ("Ctrl+S": its caps), or null when it is unbound or on a...
- `static Rebind(string id, KeyChord key) -> bool` — Sets the key of `id` and saves keybinds.json, like `KeyBindings.Rebind` with a chord already parsed.
- `static Rebind(string id, string key) -> bool` — Sets the key of `id` and saves keybinds.json.
- `static RebindSlot(string id, string slot, string key) -> bool` `0.2.63` — Set one registered slot.
- `static Register(string id, string defaultKey, Action? onPress, string? description = null, string? category = null) -> KeyBinding` — Registers `id` ("mymod.toggle") with `defaultKey` ("F8", "Ctrl+K").
- `static RegisterClickModifier(string id, string defaultKey, string? description = null, string? category = null) -> KeyBinding` `0.2.63` — Register just the held part of a fixed left-click gesture.
- `static RegisterSlots(string id, string defaultKey, IReadOnlyDictionary<string, string> additionalKeys, Action? onPress, string? description = null, string? category = null) -> KeyBinding` `0.2.63` — Register one action with extra defaults.
- `static RegisterWindowKey(string id, string defaultKey, string? description = null, string? category = null) -> KeyBinding` `1.0.0` — Registers a window key: a shortcut of your mod's windows (`defaultKey` "R", "Ctrl+S") that the player sees and can...
- `static Reset(string id) -> void` — Puts `id` back on all its current defaults and saves keybinds.json.
- `static ResetSlot(string id, string slot) -> bool` `0.2.63` — Inherit this slot's current and future defaults again.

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
- `Controller { get; init; } -> int` `0.2.22` — For a game controller's button (`KeyPress.IsPad`) the controller, 0 to 3, as `PadInput.Read` numbers them.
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

## LocalSilhouetteState `1.0.0` — Progress of the local outline.
enum: Inactive, NotInPlay, NotInvisible, PoseUnavailable, WaitingForPose, WaitingForModels, NoModels, NoCamera, OutOfView, WaitingForDraw, Drawn, RendererUnavailable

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

## MeshDepth `1.0.0` — How a mesh interacts with scene depth.
enum: Off, Test, TestAndWrite

## MeshReading `1.0.0` — A snapshot of one retained model in the calling mod's scene.
- `Depth { get; } -> MeshDepth` — Requested interaction with scene depth.
- `Detail { get; } -> string` — Why the triangles or a contribution were skipped or the request ended.
- `Drawn { get; } -> bool` — True after recording the triangles.
- `Effective { get; } -> MeshStage` — The stage that received the triangles, or None.
- `EffectiveDepth { get; } -> MeshDepth` — The depth operation that actually ran.
- `Frame { get; } -> ulong` — The game frame in which Kiln attempted this revision, or zero before an attempt.
- `Generation { get; } -> ulong` — The accepted model revision, starting at one.
- `HalfDepth { get; } -> bool` — Whether the second effects pass also received opaque half-resolution depth.
- `Motion { get; } -> bool` — Whether this frame received motion from a continuous previous pose.
- `MotionRequested { get; } -> bool` — Whether motion was requested.
- `Priority { get; } -> int` — Lower priorities draw first within the same stage.
- `Requested { get; } -> MeshStage` — The requested stage.

## MeshRgbOp `1.0.0` — An operation on linear picture colour times vertex tint.
enum: Multiply, Add, Invert, Grayscale, Mix, Cycle, DepthFade, CancelExposure

## MeshStage `1.0.0` — Where an owned model joins the player's frame.
enum: None, BeforeWater, BeforeEffects, BeforeGlow, BeforeAA, AfterScene, Auto

## MeshTextureReading `1.0.0` — Which picture of the world a mesh shows.
- `Detail { get; } -> string` — What is missing, in words.
- `DisplayName { get; } -> string` — A readable name for the state, never null.
- `Exposure { get; } -> float` — The game's exposure of that frame, or zero when it is not known.
- `Frame { get; } -> long` — The game's number of the frame the picture was captured in, the count of `Render.GpuFrames`.
- `Height { get; } -> int` — Pixels down that the picture used, from the image's top edge.
- `Projection { get; } -> Matrix4x4?` — View to clip matrix the picture was taken with, or null when it is not known.
- `Session { get; } -> uint` — The client's world number the picture was captured in.
- `State { get; } -> MeshTextureState` — What the mesh shows.
- `Texture { get; } -> RenderTexture?` — The texture set with `SceneMesh.SetTexture`, or null for none.
- `View { get; } -> Matrix4x4?` — World to view matrix the picture was taken with, or null when it is not known.
- `Width { get; } -> int` — Pixels across that the picture used, from the image's left edge.

## MeshTextureState `1.0.0` — What a mesh shows of the texture set with `SceneMesh.SetTexture`.
enum: None, Waiting, Shown

## MeshUvOp `1.0.0` — An operation on the model's UV coordinates before interpolation.
enum: Offset, Scale, Swap, FlipU, FlipV, QuarterTurn

## MeshVertex `1.0.0` — A vertex of a model placed in the player's scene.
- `MeshVertex()` — Makes a vertex.
- `MeshVertex(Vector3 position, Vector2 uv, Vector4 tint)` — Makes a vertex.
- `Position { get; } -> Vector3` — Local position in metres.
- `Tint { get; } -> Vector4` — Per-vertex linear colour and opacity.
- `Uv { get; } -> Vector2` — Texture coordinates, clamped at the edges.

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

## NativeUiDraw `1.0.0` — Live drawing context handed to a `NativePanel.AddPass` callback on the game client's main (UI) thread (`ClientMainThreadAttribute`).
- `BeginBox(float x, float y, float width, float height, ulong key = 0) -> UiRect` — Opens a positioned child widget box and returns its laid-out rectangle in UI units.
- `BeginLayer(string name, bool fullScreen = true, int layerOrder = 22) -> bool` — Opens a game UI layer and its named root widget.
- `BeginScroll(ulong stateKey, float x, float y, float width, float height, float scrollSpeed, ref float offset) -> bool` — Opens a native scroll area inside the given rectangle.
- `Button(float x, float y, float width, float height, string label, NativeUiWidgetFlags flags = NativeUiWidgetFlags.None) -> bool` — Draws the game's stone dialog button and returns true in the frame it was clicked.
- `CanvasHeight { get; } -> float` — UI canvas height in game UI units (typically 1080).
- `CanvasWidth { get; } -> float` — UI canvas width in game UI units (typically 1920).
- `EndBox() -> void` — Closes the innermost box opened by `NativeUiDraw.BeginBox`.
- `EndLayer() -> void` — Closes the innermost open layer opened by `NativeUiDraw.BeginLayer`.
- `EndScroll() -> void` — Closes the innermost scroll area opened by `NativeUiDraw.BeginScroll`.
- `FancyBox(float x, float y, float width, float height, int style = 8, float alpha = 1) -> void` — Draws the game's dialog frame box (`ui.fancyBox`; style 8 is the full framed box).
- `Frame { get; } -> ulong` — The current UI frame counter.
- `Image(float x, float y, float width, float height, NativeUiImageRef image, Color? tint = null, float brightness = 1) -> void` — Draws an existing game UI picture by its 16-byte asset reference.
- `Image(float x, float y, float width, float height, NativeUiImageRef image, float u0, float v0, float u1, float v1, Color? tint = null, float brightness = 1) -> void` — Draws a cropped sub-UV region of an existing game UI picture.
- `Image(float x, float y, float width, float height, NativeUiPicture image, Color? tint = null, float brightness = 1) -> void` — Draws your picture's newest fully uploaded frame.
- `Image(float x, float y, float width, float height, uint imageId, Color? tint = null, float brightness = 1) -> void` — Draws an existing game UI picture by its resolved UI image id.
- `IsDrawingPass { get; } -> bool` — True when the game UI context is currently in its drawing pass (as opposed to a layout/input pass).
- `IsTextDialog { get; } -> bool` — True when executing inside the game's text input dialog.
- `KeyHint(KeyChord key, string label, bool dividerBefore = false) -> bool` — Draws a key-hint row (and optional vertical divider) inside the pass.
- `MeasureText(string text, float width, NativeUiTextStyle? style = null) -> Vector2` — Measures wrapped text without drawing it.
- `NineSlice(float x, float y, float width, float height, NativeUiImageRef image, float left, float top, float right, float bottom, Color color, float brightness = 1) -> void` — Draws an existing game nine-slice picture with unstretched borders (`ui.nineSlice`).
- `Part { get; } -> NativeUiPart` — The game UI part currently running.
- `Phase { get; } -> NativeUiPhase` — Whether this callback runs before or after the game's content in `NativeUiDraw.Part`.
- `PixelsPerUnit { get; } -> float` — Display pixels per game UI unit this frame (0 if unknown).
- `PopDrawOrder() -> void` — Restores the innermost draw-order override pushed by `NativeUiDraw.PushSubLayer`, `NativeUiDraw.PushDrawKey`, or...
- `PushDrawKey(ushort drawKey) -> bool` — Pushes an explicit 16-bit UI draw sort key (`(layerOrder << 8) | subLayer`) with a fresh draw batch.
- `PushSubLayer(byte subLayer) -> bool` — Pushes a game UI sub-layer byte for subsequent drawing calls.
- `PushUnderLayer(string targetLayer, uint windowId = 0) -> bool` — Shifts subsequent draws just under a live named game UI layer (for example `"minimapHudLayer"`).
- `Rect(float x, float y, float width, float height, Color color, float brightness = 1) -> void` — Draws a solid coloured rectangle in the game's UI draw list.
- `ReleaseTextInput() -> void` — Explicitly releases the game's text-input keyboard flags and closes any open virtual keyboard.
- `SetTextFieldValue(string text) -> bool` — Replaces the live text inside the active native text field and moves the cursor to the end (for example on Tab...
- `Slider(float x, float y, float width, float height, string label, float min, float max, ref float value, ref int state, NativeUiWidgetFlags flags = NativeUiWidgetFlags.None) -> bool` — Draws a Settings-style slider row; returns true when `value` changed.
- `Text(float x, float y, float width, float height, string text, NativeUiTextStyle? style = null) -> void` — Draws styled text inside the given rectangle using the game's label renderer.
- `TextField(NativeUiTextFieldOptions options, ref string text) -> NativeUiTextEvent` — Draws a native text field with the game's keyboard and gamepad virtual-keyboard handling, updating `text` and...
- `Toggle(float x, float y, float width, float height, string label, ref bool value, string offLabel = "Off", string onLabel = "On", NativeUiWidgetFlags flags = NativeUiWidgetFlags.None) -> bool` — Draws a Settings-style two-choice toggle row; returns true when `value` changed.
- `TryColor(string path, out Color color) -> bool` — Reads a UI colour such as `menu.fancyBox.frameColor`.
- `TryImage(string path, out NativeUiImageRef image) -> bool` — Copies a game image reference such as `primitives.separatorLineHorizontal.image`.
- `TryMetric(string path, out float units) -> bool` — Reads a floating-point UI measurement such as `menu.fancyBox.frame.border.left` or `fontSizes.small`.
- `TryResolveImage(NativeUiImageRef image, out uint imageId) -> bool` — Resolves an existing 16-byte game UI image reference to its numeric UI image id.
- `TrySize(string path, out Vector2 size) -> bool` — Reads two dimensions in game UI units, for example `preGame.playSelectTopRowTileSize`.
- `TryStyle(string path, out NativeUiTextStyle style) -> bool` — Reads a game text style such as `namedStyles.defaultStyleOutline` from this frame's UI bundle.

## NativeUiImageRef `1.0.0` — An existing 16-byte game UI image asset reference (`UiImageReference`).
- `NativeUiImageRef()` — Creates an image reference from 16 raw asset-id bytes.
- `NativeUiImageRef(ReadOnlySpan<byte> bytes)` — Creates an image reference from 16 raw asset-id bytes.
- `CopyTo(Span<byte> destination) -> void` — Copies the 16 raw bytes into `destination`.
- `Equals(NativeUiImageRef other) -> bool`
- `static FromGuid(Guid id) -> NativeUiImageRef` — Creates an image reference from a `Guid`'s 16 raw bytes.
- `IsEmpty { get; } -> bool` — True when all 16 bytes are zero.
- `static operator !=(NativeUiImageRef left, NativeUiImageRef right) -> bool` — Inequality operator.
- `static operator ==(NativeUiImageRef left, NativeUiImageRef right) -> bool` — Equality operator.

## NativeUiList `1.0.0` — A live retained native UI draw list registered by `NativePanel.AddList`.
- `Active { get; } -> bool` — True while this recorded list has not been disposed.
- `CommandCount { get; } -> int` — Number of recorded commands currently stored natively.
- `Dispose() -> void` — Removes this recorded list.
- `Handle { get; } -> ulong` — Native handle (0 if registration was refused as a late call).
- `Order { get; } -> int` — Sort order among passes and lists in the same part and phase (lower runs first).
- `Part { get; } -> NativeUiPart` — The UI part this recorded list replays in.
- `Phase { get; } -> NativeUiPhase` — Before or after the game's content.
- `Update(Action<NativeUiListBuilder> build) -> bool` — Atomically replaces the recorded commands.

## NativeUiListBuilder `1.0.0` — Builds a retained native UI command list (`NativePanel.AddList` and `NativeUiList.Update`).
- `BeginBox(float x, float y, float width, float height, ulong key = 0) -> NativeUiListBuilder` — Records opening a positioned child box.
- `BeginLayer(string name, bool fullScreen = true, int layerOrder = 22) -> NativeUiListBuilder` — Records opening a game UI layer and named root widget.
- `EndBox() -> NativeUiListBuilder` — Records closing the innermost box.
- `EndLayer() -> NativeUiListBuilder` — Records closing the innermost layer.
- `FancyBox(float x, float y, float width, float height, int style = 8, float alpha = 1) -> NativeUiListBuilder` — Records a game dialog frame box (`ui.fancyBox`).
- `Image(float x, float y, float width, float height, NativeUiImageRef image, Color? tint = null, float brightness = 1, float u0 = 0, float v0 = 0, float u1 = 0, float v1 = 0) -> NativeUiListBuilder` — Records drawing an existing game UI image by its 16-byte reference (with optional sub-UVs).
- `Image(float x, float y, float width, float height, NativeUiPicture image, Color? tint = null, float brightness = 1) -> NativeUiListBuilder` — Records a reference to the live picture.
- `Image(float x, float y, float width, float height, uint imageId, Color? tint = null, float brightness = 1) -> NativeUiListBuilder` — Records drawing an existing game UI image by its numeric id.
- `KeyHint(KeyChord key, string label, bool dividerBefore = false) -> NativeUiListBuilder` — Records a key-hint row.
- `NineSlice(float x, float y, float width, float height, NativeUiImageRef image, float left, float top, float right, float bottom, Color color, float brightness = 1) -> NativeUiListBuilder` — Records a nine-slice game picture.
- `PopDrawOrder() -> NativeUiListBuilder` — Records popping the innermost draw-order override.
- `PushDrawKey(ushort drawKey) -> NativeUiListBuilder` — Records pushing an explicit 16-bit draw key.
- `PushSubLayer(byte subLayer) -> NativeUiListBuilder` — Records pushing a sub-layer byte.
- `PushUnderLayer(string targetLayer, uint windowId = 0) -> NativeUiListBuilder` — Records shifting draws under a live named layer.
- `Rect(float x, float y, float width, float height, Color color, float brightness = 1) -> NativeUiListBuilder` — Records a solid coloured rectangle.
- `Text(float x, float y, float width, float height, string text, NativeUiTextStyle? style = null) -> NativeUiListBuilder` — Records styled text.

## NativeUiPart `1.0.0` — A part of the game's own UI where a `NativePanel` pass or recorded list runs.
enum: Play, SpatialHud, Map, MapFilter, Skills, TextDialog, MainMenu, Loading, AirborneHints

## NativeUiPass `1.0.0` — A live native UI pass registered by `NativePanel.AddPass`.
- `Active { get; } -> bool` — True while this pass is registered and its owner is active.
- `Dispose() -> void` — Unregisters this pass.
- `Handle { get; } -> ulong` — Native handle (0 if registration was refused as a late call).
- `Order { get; } -> int` — Sort order among passes in the same part and phase (lower runs first).
- `Part { get; } -> NativeUiPart` — The UI part this pass runs in.
- `Phase { get; } -> NativeUiPhase` — Before or after the game's content.

## NativeUiPassInfo `1.0.0` — One registered native UI pass or recorded list returned by `NativePanel.Passes`.
- `NativeUiPassInfo(NativeUiPart Part, NativeUiPhase Phase, int Order, ulong Handle, ulong Owner, bool IsRecordedList, int CommandCount, bool Disabled)`
- `CommandCount { get; init; } -> int` — Commands in the recorded list, 0 for a callback.
- `Disabled { get; init; } -> bool` — True once Kiln stopped it because its callback failed.
- `DisplayName { get; } -> string` — Short readable description for diagnostics and tools; never null.
- `Handle { get; init; } -> ulong` — The registration's number while the game runs.
- `IsRecordedList { get; init; } -> bool` — True for a recorded list, false for a callback.
- `Order { get; init; } -> int` — Its place among the passes of the same part and phase, lower first.
- `Owner { get; init; } -> ulong` — The number of the mod that registered it.
- `Part { get; init; } -> NativeUiPart` — The panel or screen of the game it draws in.
- `Phase { get; init; } -> NativeUiPhase` — Before or after the game draws that part.

## NativeUiPhase `1.0.0` — When a pass or recorded list runs relative to the game's own content in a `NativeUiPart`.
enum: Before, After

## NativeUiPicture `1.0.0` — An owned, updatable RGBA8 picture for the game UI and Kiln's overlay.
- `Active { get; } -> bool` — True until disposal or owner retirement.
- `DisplayName { get; } -> string` — Image dimensions for diagnostics.
- `Dispose() -> void` — Forgets the pixels.
- `Height { get; } -> int` — Height in pixels.
- `Overlay { get; } -> UiImage?` — The current overlay image, made on first access.
- `Update(ReadOnlySpan<byte> rgba) -> bool` — Copies the latest tightly packed RGBA8 frame.
- `Width { get; } -> int` — Width in pixels.

## NativeUiStatus `1.0.0` — Live status and timing counters for `NativePanel` (`kiln.ui.native`).
- `NativeUiStatus()`
- `NativeUiStatus(bool Available, bool Hooked, bool HintGuard, bool DrawOrder, bool TextField, bool ToggleOption, int ActivePasses, int ActiveLists, ulong CallbackRuns, ulong ListReplays, ulong CallbackNanoseconds, ulong ListNanoseconds, ulong Faults, ulong AutoClosed, ulong HintsRestored, string Reason)`
- `ActiveLists { get; init; } -> int` — Recorded lists registered now, by all mods.
- `ActivePasses { get; init; } -> int` — Callbacks registered now, by all mods.
- `AutoClosed { get; init; } -> ulong` — Boxes, layers, scroll areas and draw orders a callback left open and Kiln closed.
- `Available { get; init; } -> bool` — Native passes work on this game build.
- `CallbackNanoseconds { get; init; } -> ulong` — Time spent in callbacks since the game started.
- `CallbackRuns { get; init; } -> ulong` — How often callbacks have run since the game started.
- `DrawOrder { get; init; } -> bool` — A pass can choose what it is drawn over or under.
- `Faults { get; init; } -> ulong` — Callbacks that failed and were stopped.
- `HintGuard { get; init; } -> bool` — Key hints a pass adds are taken out again after it.
- `HintsRestored { get; init; } -> ulong` — Passes after which Kiln took added key hints out again.
- `Hooked { get; init; } -> bool` — At least one part of the game's UI is hooked now, which happens with the first pass in it.
- `ListNanoseconds { get; init; } -> ulong` — Time spent drawing recorded lists since the game started.
- `ListReplays { get; init; } -> ulong` — How often recorded lists have been drawn since the game started.
- `Reason { get; init; } -> string` — Why it is unavailable or limited, in plain words.
- `TextField { get; init; } -> bool` — A pass can show the game's text field.
- `ToggleOption { get; init; } -> bool` — A pass can show the game's on/off option.

## NativeUiTextAlign `1.0.0` — Horizontal text alignment for `NativeUiDraw.Text` and `NativeUiListBuilder.Text`.
enum: Left, Center, Right

## NativeUiTextEvent `1.0.0` — Outcome reported by `NativeUiDraw.TextField` for the current frame.
enum: None, Cancelled, Confirmed, Changed

## NativeUiTextFieldFlags `1.0.0` — Options flags for `NativeUiDraw.TextField`.
enum: None, Password, Inline, ReleaseFocus

## NativeUiTextFieldOptions `1.0.0` — Configuration for `NativeUiDraw.TextField`.
- `CancelLabel { get; init; } -> string?` — Optional label for the cancel button in dialog mode.
- `ConfirmLabel { get; init; } -> string?` — Optional label for the confirm button in dialog mode.
- `Flags { get; init; } -> NativeUiTextFieldFlags` — Text field mode and keyboard release flags.
- `Height { get; init; } -> float` — Height in UI units (inline mode).
- `MaxChars { get; init; } -> int` — Maximum UTF-8 byte length accepted (1..1023, default 255).
- `Title { get; init; } -> string` — Dialog title or inline field label.
- `Width { get; init; } -> float` — Width in UI units (dialog width when positive; box width in inline mode).
- `X { get; init; } -> float` — X coordinate in UI units (inline mode).
- `Y { get; init; } -> float` — Y coordinate in UI units (inline mode).

## NativeUiTextStyle `1.0.0` — Styling for text drawn in the game's own UI (`NativeUiDraw.Text`).
- `NativeUiTextStyle()` — Creates a default left-aligned white text style.
- `Align { get; init; } -> NativeUiTextAlign` — Horizontal alignment inside the text box.
- `Alpha { get; init; } -> float` — Opacity multiplier in 0..1 (defaults to 1).
- `Color { get; init; } -> Color` — Text colour (defaults to opaque white).
- `Equals(NativeUiTextStyle other) -> bool`
- `static operator !=(NativeUiTextStyle left, NativeUiTextStyle right) -> bool`
- `static operator ==(NativeUiTextStyle left, NativeUiTextStyle right) -> bool`
- `Variant { get; init; } -> int` — Game label variant (0 = normal, 3 = bold value text).

## NativeUiWidgetFlags `1.0.0` — State flags for native buttons, sliders and toggles.
enum: None, Highlighted, Disabled

## OutlineColors `1.0.0` — How many outline colours can show at once now (`World.OutlineColors`).
- `OutlineColors()`
- `OutlineColors(int Room, int Used, int Wanted, int TakenByOthers, string Why)`
- `Room { get; init; } -> int` — Different colours that can show at once now: up to 4, fewer while other tools use the game's highlight groups, 0...
- `TakenByOthers { get; init; } -> int` — Highlight groups another tool uses now.
- `Used { get; init; } -> int` — Colours that show now, of every mod.
- `Wanted { get; init; } -> int` — Different colours every mod's outlines ask for now.
- `Why { get; init; } -> string` — Why there are never more than two on this version of the game, or why there are none; empty otherwise.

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

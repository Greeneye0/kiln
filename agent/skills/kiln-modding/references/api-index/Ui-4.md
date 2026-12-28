# Ui (Kiln.Ui): part 4 of 7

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

## SceneMesh `1.0.0` — A retained, client-local model.
- `ClearMaterial() -> string?` — Return to the stock textured model.
- `ClearTexture() -> string?` — Goes back to the picture the model was drawn with.
- `DisplayName { get; } -> string` — The mod's name for this model.
- `Dispose() -> void` — Removes the draw.
- `Move(Matrix4x4 transform, bool cut = false) -> bool` — Changes the pose while keeping the uploaded picture, geometry and stage.
- `ProjectLight(Vector3 gain, float reach) -> string?` — Project the model's picture onto nearby visible geometry.
- `Read() -> MeshReading` — Returns the latest status without waiting for a frame.
- `ReadTexture() -> MeshTextureReading` — Which picture of the world the model shows, with the camera and the frame it was captured in.
- `SetMaterial(ReadOnlySpan<MeshUvOp> vertex, ReadOnlySpan<MeshRgbOp> fragment, Vector4 parameters) -> string?` — Cook a vertex and fragment program for just this model.
- `SetTexture(RenderTexture texture) -> string?` — Shows a texture's picture of the world on this model in place of its own picture.
- `Update(ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, Matrix4x4 transform, ReadOnlySpan<byte> picture = default(ReadOnlySpan<byte>), int width = 0, int height = 0, int priority = 0, MeshStage stage = MeshStage.AfterScene, MeshDepth depth = MeshDepth.Off, bool motion = false) -> bool` — Replaces this model and its picture and resets the material to stock.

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

## ShapeOutline `1.0.0` — A model's shape shown at a place in this player's world (`World.ShapeOutline`).
- `Active { get; } -> bool` — It is still there: `ShapeOutline.State` is below `ShapeOutlineState.Removed`.
- `Color { get; } -> Color` — Its colour now.
- `Dispose() -> void` — Takes the shape away.
- `Model { get; } -> GameModelRef` — The model it shows.
- `MoveTo(WorldPosition position, Quaternion? rotation = null, float? scale = null) -> bool` — Puts the shape somewhere else, every frame if you like.
- `Position { get; } -> WorldPosition` — Where the model's origin (usually its foot) is.
- `Pulse { get; } -> bool` — Whether its colour breathes now.
- `Rotation { get; } -> Quaternion` — How the model is turned.
- `Scale { get; } -> float` — How large the model is drawn; 1 is its own size.
- `SetColor(Color color, bool? pulse = null) -> bool` — Gives the shape another colour, every frame if you like.
- `State { get; } -> ShapeOutlineState` — Whether it was drawn in the latest frame, and if not, why.

## ShapeOutlineOptions `1.0.0` — How `World.ShapeOutline` draws a model's shape.
- `Color { get; init; } -> Color` — The colour; its alpha must be above 0.
- `Duration { get; init; } -> TimeSpan?` — How long the shape stays; null (the default) = until you dispose it, your mod unloads or the player leaves the world.
- `GlowIntensity { get; init; } -> float` — How strongly the shape glows, as a share of `ShapeOutlineOptions.Color`'s alpha: above 0 and at most 1 (the default).
- `Pulse { get; init; } -> bool` — The colour breathes (a 1.2 s period, 40 % to 100 % brightness).
- `Rotation { get; init; } -> Quaternion` — How the model is turned; default: not at all.
- `Scale { get; init; } -> float` — How large the model is drawn: above 0, 1 (the default) is its own size.

## ShapeOutlineState `1.0.0` — Where a shape stands (`ShapeOutline.State`).
enum: Reading, Shown, NotInView, NoModel, NoShape, SwitchedOff, Unavailable, Removed, WorldEnded, Expired, ModUnloaded

## SilhouetteReason `0.2.41` — Why a through-walls silhouette was not drawn as asked in the latest overlay frame (`WorldOutline.SilhouetteReason`).
enum: None, NotThroughWalls, OutlineNotShown, ShapePending, NoMeshShape, MeshUnavailable, NotInView, CreatureDead `1.0.0`, LiveUnavailable `1.0.0`, NoLiveRoom `1.0.0`

## SilhouetteShape `0.2.41` — The shape of a through-walls silhouette (`OutlineOptions.Silhouette`, `WorldOutline.SilhouetteShown`).
enum: Auto, Box, Mesh, Live `1.0.0`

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

## SlotCorner `1.0.0` — Where a sign goes inside an inventory slot.
enum: TopLeft, TopRight, BottomLeft, BottomRight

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

## SlotSign `1.0.0` — A tinted game icon in the corner of an item slot.
- `SlotSign(NativeUiImageRef image)`
- `Corner { get; init; } -> SlotCorner` — Where to draw it.
- `Image { get; } -> NativeUiImageRef` — The game's UI image reference.
- `Tint { get; init; } -> Color` — The sign's colour.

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
- `Brightness { get; } -> float?` `1.0.0` — The brightness multiplier used on the last draw (0 black to 1 unchanged), or null without an estimate.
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
- `LightFrom { get; init; } -> RenderTexture?` `1.0.0` — An optional full-view `RenderTexture.CaptureWorldEvery` with read-back.
- `LightGain { get; init; } -> float` `1.0.0` — How bright white paint is under the `SurfacePass.LightFrom` estimate, 1..16 (default 1).
- `Priority { get; init; } -> int` — The drawing order among surfaces (higher later: on top), then the order of creation.
- `Tint { get; init; } -> Color` — Multiplies each texel, alpha included (`Color.White`: as captured).
- `UvTransform { get; init; } -> Vector4` — Texture coordinates: X, Y scale and Z, W offset (a corner's 0..1 position times the scale plus the offset; (1, 1, 0...

## SurfaceProbe `1.0.0` — One request to measure the visible scene under a picture.
- `Area { get; } -> SceneSurface` — The proposed rectangle, unchanged.
- `DisplayName { get; } -> string` — The picture's name.
- `Dispose() -> void` — Releases the reading or cancels the request.
- `Read() -> SurfaceReading` — Reads without waiting.

## SurfaceProbeState `1.0.0` — What the depth samples across a proposed picture say.
enum: Pending, Hit, Miss, Unknown

## SurfaceReading `1.0.0` — One frame's reading across the proposed picture.
- `DepthBias { get; } -> float` — Largest difference in camera depth in metres where the proposed rectangle falls behind the scene.
- `Detail { get; } -> string` — Why the state is Unknown, empty otherwise.
- `DisplayName { get; } -> string` — The state in words.
- `Distance { get; } -> float` — Metres from the camera to Position.
- `Frame { get; } -> ulong` — The present count at the time of the reading, zero before sampling.
- `Normal { get; } -> Vector3` — Unit normal of the fitted plane toward the viewer.
- `Position { get; } -> WorldPosition` — Point on the fitted plane along the ray through the picture's centre, in world metres.
- `Protrusion { get; } -> float` — Metres the highest sample stands out along Normal above the fitted plane.
- `State { get; } -> SurfaceProbeState` — Whether the probe is waiting, hit, missed or could not tell.

## TerrainChunk `1.0.0` — A complete grid used by the client's terrain mesher.
- `AgeMilliseconds { get; } -> ulong` — Elapsed milliseconds from the worker copy to this snapshot.
- `Origin { get; } -> Vector3` — World position in metres of the first sample.
- `Samples { get; } -> ReadOnlyMemory<ushort>` — Material in the low byte and density in the high byte.
- `SizeX { get; } -> int` — Number of samples along X.
- `SizeY { get; } -> int` — Number of samples along Y.
- `SizeZ { get; } -> int` — Number of samples along Z.

## TerrainRegion `1.0.0` — A client-local watch on the terrain mesher.
- `DisplayName { get; } -> string` — The mod's name for this region.
- `Dispose() -> void` — Stops watching and releases this mod's storage.
- `Read() -> TerrainSnapshot` — Copies the current revision without asking the game for more terrain.
- `Update(Vector3 minimum, Vector3 maximum, bool refresh = true) -> bool` — Starts a fresh revision, including when the bounds are unchanged.

## TerrainSnapshot `1.0.0` — One private copy of a terrain watch, including any skipped reads.
- `CapacityBytes { get; } -> int` — Storage reserved for this watch, including chunk headers and padding.
- `Chunks { get; } -> IReadOnlyList<TerrainChunk>` — Latest whole grids touching the box.
- `Detail { get; } -> string` — Why the watch ended, is waiting or can only observe passively.
- `LastOmission { get; } -> string` — Most recent reason for skipping data, empty when nothing has been skipped.
- `Maximum { get; } -> Vector3` — Requested upper corner in world metres.
- `Minimum { get; } -> Vector3` — Requested lower corner in world metres.
- `Omitted { get; } -> ulong` — Failed reads, malformed grids and chunks that did not fit in this revision.
- `Refreshed { get; } -> bool` — The renderer accepted the refresh for this revision.
- `RefreshRequested { get; } -> bool` — Whether the mod asked the client to remesh this box.
- `Revision { get; } -> ulong` — Changes with the requested box or terrain source.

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

## TouchContact `0.2.61` — The first touchpad contact in a `PadTouch`.
- `TouchContact(int Id, bool Active, float X, string DisplayName)`
- `Active { get; init; } -> bool` — A finger is on the pad.
- `DisplayName { get; init; } -> string` — The contact in words ("finger 1 at 40% from the left", "finger 1 lifted"); never null or empty, including when...
- `Id { get; init; } -> int` — The contact's place in the controller's report: 0 the first (the only one Kiln reads now).
- `X { get; init; } -> float` — Where the finger is across the pad: 0 the left edge, 1 the right edge.

## TouchpadStatus `0.2.61` — A controller slot's touchpad, from `PadInput.Touchpad`.
- `TouchpadStatus(bool Available, string Reason, string DisplayName)`
- `Available { get; init; } -> bool` — Touch samples come from this controller slot now: a wired DualSense (or DualSense Edge) Kiln drives is there.
- `Backend { get; init; } -> PadBackend` — What is at the slot: `PadBackend.DualSenseUsb` when samples come, `PadBackend.XInput` for an XInput controller (it...
- `Contacts { get; init; } -> int` — How many contacts each sample fills: 1 now (the first; a second is not confirmed on a real controller yet), 0 when...
- `Controller { get; init; } -> int` — The controller slot, 0 to 3.
- `DisplayName { get; init; } -> string` — The slot's touchpad in words ("controller 0 touchpad: ready"); never null or empty, including when initialized or...
- `Reason { get; init; } -> string` — Why the touchpad is or is not available, in a sentence; never null (empty when initialized with null).
- `Samples { get; init; } -> ulong` — How many touch samples this slot published since the game started.

## TriggerHandle `1.0.0` — Identifies an effect for `PadTriggers.Stop`.
- `TriggerHandle()`
- `TriggerHandle(ulong Value)`
- `IsValid { get; } -> bool` — True: an effect was started.
- `Value { get; init; } -> ulong` — kiln.ui.input's handle, 0 when no effect was started.

## Ui — Kiln's overlay: windows, per-frame drawing, the Kiln menu; the game's screens (`Screens`), entries in its menus (`Menus`), crafting menus (`Crafting`) and full mod...
- `static AddConfigPage(string modId, Action<UiDraw> draw) -> IDisposable` — Adds a page to the Kiln menu's config tab for `modId` (the seam for the config registry: a config editor registers...
- `static AddMenuSection(string modId, UiMenuSection section) -> UiMenuSectionHandle` `1.0.0` — Adds a section of `modId` to the Kiln menu's rail, under its "Mods" caption between Conflicts and Developer: a row...
- `static AddSettingsActions(string modId, UiSettingsActions actions) -> IDisposable` `1.0.0` — Adds a row of action buttons under `modId`'s settings in the Kiln menu (Settings, then the mod): for actions that...
- `static Available { get; } -> bool` — The overlay exists in this process (a game client with a supported renderer).
- `static CanConfirm { get; } -> bool` `0.2.35` — The game's own confirmation dialog can ask the player now (capability `ui.confirm`): a game client on the build Kiln...
- `static CanOpenEntityScreen(EntityScreenKind screen) -> bool` `0.2.35` — True when `Ui.OpenEntityScreen` can ask the game for `screen` now (capability `ui.entity_screens`): a game client on...
- `const CharacterPreviewCapability = "ui.character_preview" -> string` `0.2.35` — The local-character preview's capability: available on a game client whose build has every engine site the preview...
- `const CharacterPreviewEntityCapability = "ui.character_preview.entity" -> string` `0.2.63` — Client support for previews of equipped characters.
- `static Confirm(string title, string body, string yes, string no, CancellationToken cancellationToken = default(CancellationToken)) -> Task<bool>` `0.2.35` — Asks the player a yes/no question in the game's own confirmation dialog (the window the game uses for its...
- `const ConfirmCapability = "ui.confirm" -> string` `0.2.35` — The game's own confirmation dialog for a mod's question (`Ui.Confirm`).
- `static ConfirmUnavailableReason { get; } -> string` `0.2.35` — Why `Ui.CanConfirm` is false, in plain words; empty when it is true.
- `static CreateCharacterPreview(int width, int height) -> UiCharacterPreview` `0.2.35` — Creates a session/local-player-bound character preview (each dimension 1..4096).
- `static CreateEntityPreview(EntityId subject, int width, int height) -> UiCharacterPreview` `0.2.63` — Preview a live client entity with its resolved equipment.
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
- `static OpenMenuSection(string modId, string? sectionId = null, string? target = null) -> bool` `1.0.0` — Opens the Kiln menu on a section of `modId` (`Ui.AddMenuSection`): the one with `sectionId`, or with none the mod's...
- `static OpenScreens { get; } -> IReadOnlyList<UiScreen>` — The screens open now, the top one last.
- `static OpenServerWindow(string modId, string windowId) -> bool` `1.0.0` — Opens the Kiln menu on its Server section with the offered server window identified by `modId` and `windowId` chosen...
- `static OpenSettings(string? modId = null) -> bool` `1.0.0` — Opens the Kiln menu on its Settings section: with no `modId` (or a blank one) on the directory of owners, with one...
- `static OpenWheel(IReadOnlyList<string> entries, Action<int>? onResult = null, UiWheelOptions? options = null) -> UiWheel?` — Opens a radial wheel (`UiWheel`) with `entries`; `onResult` gets the chosen index or -1 (render thread).
- `static OpenWheelTree(IReadOnlyList<UiWheelEntry> entries, Action<UiWheelPick>? onResult = null, UiWheelOptions? options = null) -> UiWheel?` `1.0.0` — Opens a radial wheel whose entries can have entries of their own (since 1.0): pointing at an entry with...
- `static Screen(UiText title, Action<UiDraw> draw, UiScreenOptions? options = null) -> UiScreen` — A full screen drawn by `draw` every frame while open (closed at first).
- `static SelectedServerWindow { get; } -> (string ModId, string WindowId)?` `1.0.0` — The server window currently chosen on the Kiln menu's Server page as `(ModId, WindowId)` (what `Ui.OpenServerWindow`...
- `static Status { get; } -> UiStatus` — Overlay diagnostics.
- `static WheelRingsEnabled { get; } -> bool` `1.0.0` — Whether a wheel shows its entries' sub-entries as outer rings: the player's switch (the launcher's Settings...
- `static Window(string title, Action<UiDraw> draw, UiWindowOptions? options = null) -> UiWindow` — Creates a window drawn by `draw` every frame while open.

## Ui.AmmoList `0.2.15` — The HUD's ammunition (arrows) and spell lists: rows a mod adds or puts in place of the game's, and picks of rows the game cannot equip itself (`AmmoList.Picked`).
- `static Available { get; } -> bool` — Whether `AmmoList.Provide` works on this game build (capability `ui.ammo.list`)...
- `const ListCapability = "ui.ammo.list" -> string` — The capability row of `AmmoList.Provide`: the game build's list builder is measured.
- `const PickCapability = "ui.ammo.pick" -> string` — The capability row of `AmmoList.Picked`: the build's pick of a list row is measured, so Kiln can keep the game from...
- `static Picked -> Action<AmmoListPick>?` — One of this mod's rows that the game cannot equip itself (the item is not in the backpack) was selected: the game...
- `static PicksAvailable { get; } -> bool` — Whether `AmmoList.Picked` works on this game build (capability `ui.ammo.pick`).
- `static Provide(AmmoListKind kinds, Func<AmmoListContext, IReadOnlyList<AmmoListRow>> rows, AmmoListOptions? options = null) -> AmmoListProvider` — Adds rows to the lists in `kinds` (or puts them in place of the game's rows, `AmmoListOptions.Mode`) until the...

## Ui.Crafting — The game's crafting menus: `Ui.Crafting.Current`, `AddPanel`, `AddTab`, `AddSubcategory`, `AddSubcategoryTo`, `Tabs`.
- `static AddPanel(UiText title, Action<UiDraw, CraftingScreen> draw, CraftingPanelOptions? options = null) -> IDisposable` — A panel drawn next to every open crafting menu (or those `CraftingPanelOptions.When` picks), with the menu's...
- `static AddSubcategory(uint workshop, int tab, UiText label, IEnumerable<uint> recipes) -> CraftingMenuAddition?` — A new subcategory with its own label at the end of tab `tab` of `workshop`'s crafting menu.
- `static AddSubcategoryTo(CraftingMenuAddition tab, UiText label, IEnumerable<uint> recipes) -> CraftingMenuAddition?` `0.2.71` — A new subcategory (a heading with its own list) at the end of `tab`, a tab a mod added with `Crafting.AddTab`...
- `static AddTab(uint workshop, UiText label, IEnumerable<uint> recipes, int iconFromTab = -1) -> CraftingMenuAddition?` — A new tab in the crafting menu of `workshop` (keen::WorkshopId; 0 = the player's own crafting), with one subcategory...
- `static Current { get; } -> CraftingScreen?` — The crafting menu open now (station or own, workshop, selected recipe), or null.
- `static Describe(uint workshop = 0) -> string` — The menu configuration and Kiln's additions as JSON (0 = every workshop).
- `static FocusPanel(IDisposable panel) -> bool` `1.0.0` — Gives the keyboard and the controller to `panel` (what `Crafting.AddPanel` returned) while the game's crafting or...
- `static MenuAvailable { get; } -> bool` — The menu extension works on this build (kiln.craftmenu: the client's kiln.content).
- `static PanelFocused(IDisposable panel) -> bool` `1.0.0` — Whether `panel` has the keyboard and the controller now (`Crafting.FocusPanel`).
- `static ReturnFocus() -> void` `1.0.0` — Gives the keyboard and the controller back to the game's screen from whichever panel has them (none: nothing).
- `static Tabs(uint workshop, string? language = null) -> IReadOnlyList<CraftingMenuTab>` `0.2.71` — The tabs of `workshop`'s crafting menu (0: the player's own crafting) as the menu shows them once it rebuilds its...

## Ui.DamageNumbers `0.2.51` — Intercept, recolour, reword or hide the game client's floating damage numbers, or read live floating numbers each frame (screen position, age, metadata).
- `static Available { get; } -> bool` — True when this client build supports intercepting and reading floating damage numbers.
- `const Capability = "ui.damage_numbers" -> string` — The sigdb / capability row name (`ui.damage_numbers`).
- `static CopyLive(List<DamageNumberSnapshot> destination) -> ulong` — Copies the live floating damage numbers from the last completed game UI frame into `destination` (clearing it first)...
- `static Hidden { get; set; } -> bool` — Gets or sets whether the game's own floating damage numbers are hidden globally while still firing...
- `static LabelsAvailable { get; } -> bool` `0.2.53` — True when this runtime supports hiding and editing floating hit-modifier labels (`DamageNumbers.LabelsHidden`...
- `static LabelsHidden { get; set; } -> bool` `0.2.53` — Gets or sets whether the game's floating hit-modifier labels (`DamageLabel`: Critical, Effective, Backstab Damage...
- `static Live { get; } -> IReadOnlyList<DamageNumberSnapshot>` — Live floating damage numbers from the last completed game UI frame (screen position, age, scale, alpha, text...
- `const MaxLabelTextBytes = 128 -> int` `0.2.53` — Maximum UTF-8 bytes of a custom hit-modifier label's text.
- `const MaxTextBytes = 128 -> int` — Maximum UTF-8 bytes of a damage number's text.
- `static Subscribe(Action<DamageNumberEvent> handler, int order = 0) -> IDisposable` — Registers a per-number handler invoked once on the UI thread when each floating damage number first draws, in...
- `static UnavailableReason { get; } -> string` — Why `DamageNumbers.Available` is false, or empty string when true.

## Ui.EnemyBars `0.2.53` — Suppress Enshrouded's overhead hostile health bars and level badges globally or per enemy, and read each enemy's live projected screen/canvas anchor coordinates (even...
- `static Available { get; } -> bool` — True when running on a game client whose overhead health-widget hooks resolved cleanly (`EnemyBars.Capability`).
- `const Capability = "ui.enemy_bars" -> string` — The capability row: `ui.enemy_bars`.
- `static ClearHidden() -> void` — Releases every per-entity hide hold registered by your mod (does not change `EnemyBars.Hidden`).
- `static CopyLive(List<EnemyBarSnapshot> destination) -> ulong` — Copies the most recent frame's enemy bar snapshots into `destination` (cleared first) and returns the native UI...
- `static Hidden { get; set; } -> bool` — Globally hides the game's overhead hostile health bars and level badges for your mod (without touching the player's...
- `static Hide(EntityId entity) -> void` — Hides the game's overhead bar and level badge for `entity` across gated overhead widget kinds...
- `static IsHidden(EntityId entity) -> bool` — True when `entity` currently has an active per-entity hide hold from any mod.
- `static Live { get; } -> IReadOnlyList<EnemyBarSnapshot>` — All enemy bar snapshots published during the most recent UI frame (convenience allocation; prefer...
- `static Show(EntityId entity) -> void` — Releases your mod's per-entity hide hold on `entity` (other mods' holds and global `EnemyBars.Hidden` stays in effect).
- `static TryGetAnchor(EntityId entity, out EnemyBarSnapshot? snapshot) -> bool` — Looks up the latest projected screen/canvas anchor and status snapshot for `entity` without allocating a list.
- `static UnavailableReason { get; } -> string` — Plain-word reason why `EnemyBars.Available` is false; empty when available.

## Ui.GameCompass `0.2.41` — A mod's marks on the game's own compass, the strip of bearings at the top of the play HUD (Kiln's own compass strip is another thing: Markers).
- `static Available { get; } -> bool` — Marks can show here (capability `ui.game_compass`): a game client whose compass Kiln found, with kiln-core's...
- `const Capability = "ui.game_compass" -> string` — The capability row: `ui.game_compass`.
- `static Clear() -> void` — Takes all of your mod's marks away (unloading the mod does too).
- `static Get(string id) -> GameCompassMark?` `0.2.71` — Your mod's mark `id` as `GameCompass.Set` kept it, or null when there is none (never set, refused, removed, or your...
- `static Remove(string id) -> bool` — Takes your mod's mark `id` away; false when there was none.
- `static Set(string id, GameCompassMark mark) -> GameHudResult` — Adds or replaces your mod's mark `id`.
- `static TryPlace(RenderFrameEvent frame, WorldPosition position, out GameCompassPlace place) -> bool` — Where `position` sits on the game's compass in `frame`, to draw a mark of your own there: false while marks cannot...
- `static UnavailableReason { get; } -> string` — Why `GameCompass.Available` is false, in plain words; empty when it is true.

## Ui.GameHints `0.2.41` — A mod's entries in the game's own key-hint bar, the row of key caps and controller glyphs at the bottom of the game's menu screens (the inventory, a chest, a crafting...
- `static Available { get; } -> bool` — Entries can show here (capability `ui.game_hints`): a game client whose hint bar Kiln found, with kiln-core's...
- `const Capability = "ui.game_hints" -> string` — The capability row: `ui.game_hints`.
- `static Clear() -> void` — Takes all of your mod's entries away (unloading the mod does too).
- `static Get(string id) -> GameHint?` `0.2.71` — Your mod's entry `id` as `GameHints.Set` kept it, or null when there is none (never set, refused, removed, or your...
- `const MaxShown = 8 -> int` — Entries shown in one bar at most (every mod together).
- `static Remove(string id) -> bool` — Takes your mod's entry `id` away; false when there was none.
- `static Set(string id, GameHint hint) -> GameHudResult` — Adds or replaces your mod's entry `id`.
- `static UnavailableReason { get; } -> string` — Why `GameHints.Available` is false, in plain words; empty when it is true.

## Ui.GameHud `0.2.59` — The game's own HUD parts (the vitals, the hotbar, the compass, ...): read where each one is drawn, and hide one while your mod needs the space.
- `const Capability = "ui.game_hud_parts" -> string` — The capability row for moving, hiding and reading the parts: `ui.game_hud_parts`.
- `static Hide(GameHudPart part) -> IDisposable` — Hides the game's `part` for your mod until you dispose the handle or your mod unloads.
- `static HidePlayDisplay(PlayDisplayHoldOptions? options = null) -> IDisposable` `0.2.80` — Hides everything the game draws while playing (all play HUD parts including the floating stamina ring, interaction...
- `static Parts { get; } -> IReadOnlyList<GameHudPartInfo>` — A copy of every part, in `GameHudPart` order: where the game laid it out and where it is drawn now.
- `static PartsAvailable { get; } -> bool` — The parts can be read, moved and hidden here (capability `ui.game_hud_parts`): a game client whose HUD scopes Kiln...
- `static PlayDisplay { get; } -> PlayDisplayState` `0.2.80` — Current state of the whole play-display hold: whether it is hidden, whether Kiln's own play-time overlays are hidden...
- `static PlayDisplayAvailable { get; } -> bool` `0.2.80` — The whole play display can be hidden here (capability `ui.game_hud_play_hide`): a game client whose PlayStateUi...
- `const PlayDisplayCapability = "ui.game_hud_play_hide" -> string` `0.2.80` — The capability row for hiding the whole play display: `ui.game_hud_play_hide`.
- `static PlayDisplayUnavailableReason { get; } -> string` `0.2.80` — Why `GameHud.PlayDisplayAvailable` is false, in plain words; empty when it is true.
- `static ScaleAvailable { get; } -> bool` — The parts can be scaled here too (capability `ui.game_hud_scale`); when false a layout's scale is kept but the game...
- `const ScaleCapability = "ui.game_hud_scale" -> string` — The capability row for scaling the parts: `ui.game_hud_scale`.
- `static TryGetPart(GameHudPart part, out GameHudPartInfo? info) -> bool` — One part, or false while `GameHud.Parts` is empty.
- `static UnavailableReason { get; } -> string` — Why `GameHud.PartsAvailable` is false, in plain words; empty when it is true.

## Ui.GameScreenRows `0.2.43` — A mod's rows on the game's own screens, drawn with the game's own widgets: value rows (a label and a value, with an optional next value) in a screen's stat list...
- `static Available { get; } -> bool` — Rows can show on at least one screen (`GameScreenRows.Screens`).
- `static CapabilityOf(HudScreen screen) -> string` — The capability row of `screen`: `ui.screen_rows.FlameAltar` for `HudScreen.FlameAltar`.
- `const CapabilityPrefix = "ui.screen_rows." -> string` — The start of every screen's capability row: `ui.screen_rows.`, then the screen's name.
- `static Clear() -> void` — Takes all of your mod's rows away (unloading the mod does too).
- `static Get(string id) -> GameScreenRow?` `0.2.71` — Your mod's row `id` as `GameScreenRows.Set` kept it, or null when there is none (never set, refused, removed, or...
- `static IsAvailable(HudScreen screen) -> bool` — Rows can show on `screen` (`GameScreenRows.Support`).
- `const MaxRows = 8 -> int` — Rows of one kind on one screen at most, for your mod (a screen shows this many of a kind, every mod together).
- `const MaxTextBytes = 128 -> int` — UTF-8 bytes of a label, value, next value or tooltip at most.
- `static Remove(string id) -> bool` — Takes your mod's row `id` away (from the next UI frame on); false when there was none.
- `static Screens { get; } -> IReadOnlyList<GameScreenRowSupport>` — The game's screens Kiln knows rows for on this game build, and what each takes now.
- `static Set(string id, GameScreenRow row) -> GameHudResult` — Adds or replaces your mod's row `id`.
- `static Support(HudScreen screen) -> GameScreenRowSupport` — What `screen` takes now; never null (a screen Kiln knows no rows for is not `GameScreenRowSupport.Available`, with...
- `static UnavailableReason { get; } -> string` — Why `GameScreenRows.Available` is false, in plain words; empty when it is true.

## Ui.Inventory `0.2.12` — The game's own inventory slots (backpack, chests, stations): marks and clicks; panels beside the backpack and chest screens, and which of them is open with the...
- `static AddChestButton(string caption, Action<InventoryScreen> handler) -> IDisposable` `0.2.17` — Adds a native game entry to the storage chest's action row, not a Kiln overlay panel.
- `static AddPanel(UiText title, Action<UiDraw, InventoryScreen> draw, InventoryPanelOptions? options = null) -> IDisposable` — A Kiln panel docked beside the game's backpack and chest screens while they are open (Kiln.Ui's widgets, the...
- `const ChestButtonCapability = "ui.chest.buttons" -> string` `0.2.17` — A game-drawn button in the storage chest's own action row.
- `static ClearMarks() -> void` — Removes every mark of your mod.
- `const ClickCapability = "ui.slots.click" -> string` — The capability row of `Inventory.OnClick`.
- `static Hovered { get; } -> VisibleSlot?` — The slot under the cursor in the game's latest UI frame (null: none, or not known).
- `static Mark(EntityId item, SlotMark mark) -> void` — Marks the item's slot wherever the game draws it (backpack, chest, hotbar) until `Inventory.Unmark` or your mod unloads.
- `const MarkCapability = "ui.slots.inspect" -> string` — The capability row of marks and `Inventory.Hovered` (the slot inspection).
- `static MarkOf(EntityId item) -> SlotMark?` `0.2.71` — Your mod's mark on the item (`Inventory.Mark`), or null when your mod has none on it (never marked...
- `static MarkWhen(Func<VisibleSlot, SlotMark?> rule) -> IDisposable` — A rule asked for each slot the game drew, every overlay frame (render thread: keep it a lookup). null = no mark.
- `static OnClick(SlotClickOptions options, Action<SlotClick> handler) -> IDisposable` — Calls `handler` (on the client's main thread, after the next UI frame) for each click matching `options` on a slot...
- `static OnPointedChanged(Action<VisibleSlot?> handler) -> UiValueRegistration` `1.0.0` — Called after the game UI frame on entering, changing or leaving an occupied slot.
- `const PanelCapability = "ui.inventory.panels" -> string` — The capability row of `Inventory.AddPanel` (where the slots are drawn, the chest's entity).
- `static Pointed { get; } -> VisibleSlot?` `1.0.0` — The occupied slot under the pointer, or the last drawn focused slot while using a pad.
- `static Screen { get; } -> InventoryScreen?` — The game's backpack or chest screen open now, or null (any thread).
- `static ScreenChanged -> Action<InventoryScreen?, InventoryScreen?>?` — (previous, current) on the game's UI thread right after the UI frame in which a backpack or chest screen opened...
- `static Selected { get; } -> VisibleSlot?` `0.2.14` — The slot the game's own selection is on in its latest UI frame, on a screen with a pointer (the backpack and...
- `static SignWhen(Func<VisibleSlot, SlotSign?> rule) -> NativeUiPass` `1.0.0` — A sign for each occupied slot, chosen by item, inventory page and slot index or other slot data.
- `const TintCapability = "ui.slots.tint" -> string` `0.2.17` — Native background colour rules for the game's own inventory slots.
- `static TintWhen(Func<UiItemView, Color?> rule, ItemId item = default(ItemId)) -> IDisposable` `0.2.17` — Changes the game's own slot background, not an overlay mark.
- `static Unmark(EntityId item) -> void` — Removes your mod's mark from the item's slots (see `Inventory.Mark`).

## Ui.Layouts `1.0.0` — The player's UI layouts: where windows and the pieces of the HUD sit, how big they are and which HUD pieces are hidden, each saved under a name (F10 > HUD > Layouts).
- `static All { get; } -> IReadOnlyList<UiLayoutInfo>` — The saved layouts, oldest first.
- `static Applied -> Action<UiLayoutInfo?>?` — After a layout was put in place, by the player or a mod: that layout, or null when the last one was taken back...
- `static Available { get; } -> bool` — Whether layouts can be saved and used here: a game client with Kiln's overlay.
- `static CanUndo { get; } -> bool` — Whether `Layouts.Undo` has something to take back in this profile.
- `static Find(string name) -> UiLayoutInfo?` — The layout with this name (upper and lower case count as the same), or null.
- `static LastUsed { get; } -> UiLayoutInfo?` — The layout this profile used last, or null.
- `static Remove(string name) -> UiLayoutResult` — Removes a saved layout.
- `static Rename(string name, string newName) -> UiLayoutResult` — Gives a layout another name.
- `static Save(string name) -> UiLayoutInfo?` — Saves the present arrangement under a name.
- `static SaveCode(string text) -> UiLayoutInfo?` — Saves the layout of a code as a new one.
- `static ToCode(string name) -> string?` — A layout as a short text to share ("KILNUI1:...").
- `static TryReadCode(string text, out UiLayoutInfo? layout, out string? reason) -> bool` — Reads what a layout code holds, without saving or changing anything.
- `static Undo() -> UiLayoutResult` — Puts back what was there before the last `Layouts.Use`, by a mod or by the player.
- `static Use(string name) -> UiLayoutResult` — Puts a layout in place, all at once and without a restart.

# Ui (Kiln.Ui): part 3 of 6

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
- `static CreateTextureFromPng(ReadOnlySpan<byte> png, string? displayName = null, bool mipmaps = true, bool readBack = false) -> RenderTexture` `1.0.0` — A render texture with a PNG on it: as large as the picture, filled as `RenderTexture.SetPng` fills one.
- `static DrawMesh(ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, Matrix4x4 transform, ReadOnlySpan<byte> picture = default(ReadOnlySpan<byte>), int width = 0, int height = 0, int priority = 0, string? displayName = null, MeshStage stage = MeshStage.AfterScene, MeshDepth depth = MeshDepth.Off, bool motion = false) -> SceneMesh` `1.0.0` — Draws an indexed model inside the player's frame before the HUD.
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
- `static ProbeSurface(SceneSurface area) -> SurfaceProbe` `1.0.0` — Measures the visible scene across the proposed picture in a following frame, without drawing or sampling the texture.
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
- `static TexturesUploadAvailable { get; } -> bool` `1.0.0` — `Render.TextureUploadCapability` is available now.
- `const TextureUploadCapability = "ui.render_texture_upload" -> string` `1.0.0` — A mod's own pictures on render textures (`RenderTexture.SetPixels`, `RenderTexture.SetPng`...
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
- `Content { get; } -> RenderTextureContent` `1.0.0` — What the texture shows now: Empty, a capture's Picture or World, or the mod's own Pixels (`RenderTexture.SetPixels`...
- `Covered { get; } -> bool` — Kiln's screen pass (its effects, the blurred backdrop behind Kiln's menus) drew over the last captured frame.
- `Detail { get; } -> string` — Why, in words; empty when nothing is wrong.
- `DisplayName { get; } -> string` — The name given at creation, or "Render texture WxH".
- `Dispose() -> void` — Ends the texture now; its GPU image goes once no frame in flight uses it.
- `Frame { get; } -> ulong` — The overlay frame (present count) of the last completed capture; 0 before the first.
- `Height { get; } -> int` — Height in pixels (1..4096), fixed at creation.
- `Image { get; } -> UiImage` — The image to draw: Kiln's (its Dispose does nothing), the same object for the texture's life.
- `LastRefusal { get; } -> RenderTextureReason` — Why the last capture asked for, or the last picture set, was refused (None: it was not).
- `MemoryBytes { get; } -> long` `1.0.0` — The memory it holds now, in bytes: on the graphics card, for read-back, and for a picture on its way.
- `MipLevels { get; } -> int` `1.0.0` — The picture's mip levels: 0 while it holds nothing, 1 without mipmaps (a capture's picture has none), the chain's...
- `Pending { get; } -> bool` — A capture, or a picture the mod set, waits for one of Kiln's overlay frames.
- `PixelsReady { get; } -> bool` — The pixels of the picture it shows can be read (`RenderTexture.ReadPixels`; asked with readBack).
- `ReadCameraPhoto() -> CameraPhotoReading` `1.0.0` — Read the most recent admitted camera photo and the displayed picture's stamp.
- `ReadPhoto() -> PhotoReading` `1.0.0` — Read the last photo's result without starting a capture or hiding anything.
- `ReadPixels() -> byte[]?` — The pixels of the picture it shows (asked with readBack): `RenderTexture.Width` x `RenderTexture.Height` x 4 bytes...
- `Reason { get; } -> RenderTextureReason` — Why the texture is in its state (None when Ready or freshly Waiting).
- `Repeating { get; } -> bool` — A repeating capture is on (`RenderTexture.CaptureEvery`).
- `SetPixels(ReadOnlySpan<byte> rgba, bool mipmaps = true, bool readBack = false) -> RenderTextureReason` `1.0.0` — Puts your mod's own picture on the texture: 8-bit sRGB RGBA, straight alpha, rows top down, exactly...
- `SetPng(ReadOnlySpan<byte> png, bool mipmaps = true, bool readBack = false) -> RenderTextureReason` `1.0.0` — Puts a PNG on the texture, as `RenderTexture.SetPixels` puts pixels on it.
- `State { get; } -> RenderTextureState` — The current state, also after disposal.
- `StopCapturing() -> void` — Cancels the waiting or repeating capture; the picture already in it stays.
- `TryReadPixels(Span<byte> rgba) -> bool` — `RenderTexture.ReadPixels` into `rgba` (at least `RenderTexture.Width` x `RenderTexture.Height` x 4 bytes); false...
- `Width { get; } -> int` — Width in pixels (1..4096), fixed at creation.
- `WorldCapture { get; } -> bool` `0.2.61` — The picture the texture holds now comes from a world capture (`RenderTexture.CaptureWorld`): the world before the...

## RenderTextureContent `1.0.0` — What a `RenderTexture` shows now (`RenderTexture.Content`).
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
- `DisplayName { get; } -> string` — The mod's name for this model.
- `Dispose() -> void` — Removes the draw.
- `Move(Matrix4x4 transform, bool cut = false) -> bool` — Changes the pose while keeping the uploaded picture, geometry and stage.
- `ProjectLight(Vector3 gain, float reach) -> string?` — Project the model's picture onto nearby visible geometry.
- `Read() -> MeshReading` — Returns the latest status without waiting for a frame.
- `SetMaterial(ReadOnlySpan<MeshUvOp> vertex, ReadOnlySpan<MeshRgbOp> fragment, Vector4 parameters) -> string?` — Cook a vertex and fragment program for just this model.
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

## ShapeOutline `1.0.0` — A model's shape shown at a place in this player's world (`World.OutlineShape`).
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

## ShapeOutlineOptions `1.0.0` — How `World.OutlineShape` draws a model's shape.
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

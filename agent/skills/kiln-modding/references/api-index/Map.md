# Map (Kiln.Map)

## Map `0.2.33` — The game's world map on this client: whether it is open, its view (centre, zoom, conversions between the screen and the world) and the clicks on it.
- `static AddLayer(MapLayerOptions options, MapLayerDrawHandler draw) -> MapLayer` `0.2.49` — Adds a layer owned by the calling mod: Kiln calls `draw` each frame the map shows it.
- `static Available { get; } -> bool` — The map view is read on this client (capability `map.view`).
- `static CanControl(MapOperation operation) -> bool` `0.2.39` — `operation` is available on this game build and Kiln.
- `static CanSetZoomSteps { get; } -> bool` `0.2.41` — `Map.SetZoomSteps` works here (capability `map.zoom`).
- `static CanvasesAvailable { get; } -> bool` `0.2.61` — Map canvases draw on this client and game version (capability `map.canvas`).
- `static CanvasesUnavailableReason { get; } -> string` `0.2.61` — Why `Map.CanvasesAvailable` is false, in plain words; "" when it is true.
- `static CanvasRotationAvailable { get; } -> bool` `1.0.0` — A map canvas can be turned (`MapCanvasView.Rotation`) on this client and game version (capability...
- `static CanvasRotationUnavailableReason { get; } -> string` `1.0.0` — Why `Map.CanvasRotationAvailable` is false, in plain words; "" when it is true.
- `static Card { get; } -> MapCard?` `1.0.0` — The hover card the map showed in its last frame, with the texts as the player reads them (a name a mod gave the...
- `static CardAvailable { get; } -> bool` `1.0.0` — The world map's hover card can be read here (capability `map.card`).
- `static CardUnavailableReason { get; } -> string` `1.0.0` — Why `Map.CardAvailable` is false, in plain words; "" when it is true.
- `static CenterOn(WorldPosition position, int? zoomStep = null, MapScreen screen = default(MapScreen)) -> Task<MapControlResult>` `0.2.39` — Centres the map that shows on `position` with the map's own focus, the one the game's map uses to show a marker: the...
- `static ClearSelection() -> MapControlResult` `1.0.0` — Selects nothing on the open map and closes the selected marker's menu.
- `static Clicked -> Action<MapClick>?` — A click with any mouse button on the open map (on its visible part), on the game's main thread after the click.
- `static Close() -> Task<MapControlResult>` `0.2.39` — Closes the map that shows now, with the game's own close: as if the player pressed Escape (the game's close sound...
- `static Close(MapScreen screen) -> Task<MapControlResult>` `0.2.39` — Closes the map only while `screen` still shows (a handle from `Map.State` or a click's `MapView.Screen`): once the...
- `static ControlUnavailableReason(MapOperation operation) -> string` `0.2.39` — Why `operation` is not available here ("" when it is).
- `static CursorPosition { get; } -> WorldPosition?` `0.2.47` — The current foreground game-window pointer on the open map, in world metres (height zero), or null outside the...
- `static DrawCanvas(MapCanvasView view) -> MapCanvas` `0.2.61` — Shows a part of the game's world map in a rectangle of the HUD, owned by the calling mod: from the next UI frame of...
- `static Filters { get; } -> IReadOnlyList<MapFilterState>?` `1.0.0` — The world map's marker filters as the player has them now, in the game's order; also with the map closed.
- `static FiltersAvailable { get; } -> bool` `1.0.0` — `Map.Filters` can be read here (capability `map.filters`).
- `static FiltersUnavailableReason { get; } -> string` `1.0.0` — Why `Map.FiltersAvailable` is false, in plain words; "" when it is true.
- `static GameMarkersAvailable { get; } -> bool` `0.2.40` — This game build's map hover is read here: `MapView.GameMarker` names the game's marker under the cursor while the...
- `static GameMarkersUnavailableReason { get; } -> string` `0.2.40` — Why `Map.GameMarkersAvailable` is false ("" when it is true).
- `static HideTerrainAvailable { get; } -> bool` `1.0.0` — A layer's `MapLayerOptions.HidesTerrain` works on this client and game version (capability `map.hide_terrain`).
- `static HideTerrainUnavailableReason { get; } -> string` `1.0.0` — Why `Map.HideTerrainAvailable` is false, in plain words; "" when it is true.
- `static Hold() -> MapHold` `1.0.0` — Holds the open world map while the calling mod drags something over it: the map does not move, zoom or glide, a...
- `static HoldAvailable { get; } -> bool` `1.0.0` — `Map.Hold` works on this client and game version (capability `map.hold`).
- `static HoldUnavailableReason { get; } -> string` `1.0.0` — Why `Map.HoldAvailable` is false, in plain words; "" when it is true.
- `static IsButtonDown(MapButton button) -> bool` `1.0.0` — The player pressed `button` on the open map and has not let it go: true from the press until what `Map.Released`...
- `static IsHeld { get; } -> bool` `1.0.0` — A mod (any) holds the world map now.
- `static IsOpen { get; } -> bool` — The game's world map is open now (the M screen or the in-game menu's map tab).
- `static LayersAvailable { get; } -> bool` `0.2.49` — Map layers draw on this client and game version (capability `map.layers`).
- `static LayersUnavailableReason { get; } -> string` `0.2.49` — Why `Map.LayersAvailable` is false, in plain words; "" when it is true.
- `static LimitPan(MapWorldBounds bounds) -> IDisposable` `0.2.61` — Keeps the world map inside `bounds`, owned by the calling mod: from the map's next frame on, whatever moves the map...
- `static MarkerSelectionAvailable { get; } -> bool` `1.0.0` — `Map.PointAt`, `Map.Select` and `Map.Selection` work on this client and game version (capability `map.select`).
- `static MarkerSelectionUnavailableReason { get; } -> string` `1.0.0` — Why `Map.MarkerSelectionAvailable` is false, in plain words; "" when it is true.
- `const MaxZoomSteps = 32 -> int` `0.2.41` — The largest number of scales `Map.SetZoomSteps` takes.
- `static Open(MapScreenKind kind = MapScreenKind.Standalone) -> Task<MapControlResult>` `0.2.39` — Opens the map as the game's own UI asks for a screen: `MapScreenKind.Standalone` as the map key opens it...
- `static OpenMenu(MapMenuTab tab) -> Task<MapControlResult>` `0.2.63` — Opens the in-game menu directly on `tab` from the game's HUD.
- `static PanBounds { get; } -> MapWorldBounds?` `0.2.61` — The bounds the world map keeps to now: the intersection of every live limit (every mod's), or null with none (or...
- `static PanLimitOf(IDisposable limit) -> MapWorldBounds?` `1.0.0` — The bounds `limit` keeps the world map in now: a `Map.LimitPan` answer, as kiln.map holds it (the map keeps to the...
- `static PanLimitsAvailable { get; } -> bool` `0.2.61` — Pan limits act on this client and game version (capability `map.pan_bounds`).
- `static PanLimitsUnavailableReason { get; } -> string` `0.2.61` — Why `Map.PanLimitsAvailable` is false, in plain words; "" when it is true.
- `static PlayerArrows { get; } -> IReadOnlyList<MapPlayerArrow>?` `1.0.0` — The player arrows as the world map draws them now, this player's and the others', built by the game's own function...
- `static PlayerArrowsAvailable { get; } -> bool` `1.0.0` — `Map.PlayerArrows` can be read here (capability `map.players`).
- `static PlayerArrowsUnavailableReason { get; } -> string` `1.0.0` — Why `Map.PlayerArrowsAvailable` is false, in plain words; "" when it is true.
- `static PlayerArrowTint { get; } -> MapArrowTint?` `1.0.0` — The tint the player arrows have now, every mod's together (white: the game's own look), or null where tints do not...
- `static PlayerArrowTintAvailable { get; } -> bool` `1.0.0` — `Map.TintPlayerArrows` works on this client and game version (capability `map.arrow_tint`).
- `static PlayerArrowTintUnavailableReason { get; } -> string` `1.0.0` — Why `Map.PlayerArrowTintAvailable` is false, in plain words; "" when it is true.
- `static PointAt(MapMarkerPick marker) -> MapPointer` `1.0.0` — Makes the open map show its hover card for one marker as if the cursor were on it, for example for the row the...
- `static Released -> Action<MapRelease>?` `1.0.0` — The mouse button of a `Map.Clicked` came up, on the game's main thread, after that click and exactly once: also when...
- `static Select(MapMarkerPick marker) -> MapControlResult` `1.0.0` — Selects a marker or a free place (`MapMarkerPick.Place`) on the open map as a click there does: the map opens the...
- `static Selection { get; } -> MapSelection?` `1.0.0` — What the open world map has selected now, and which of its menus is open; null while the map is not open or where...
- `static SetZoomSteps(params float[] scales) -> IDisposable` `0.2.41` — Gives the map other zoom steps than the game's (its own are 2, 4, 8 and 16 on the measured builds, in the game's...
- `static State { get; } -> MapState` `0.2.39` — The map's screen state of the last UI frame (see `MapState`).
- `static SwitchTab(MapMenuTab tab, MapScreen screen = default(MapScreen)) -> Task<MapControlResult>` `0.2.39` — Switches the in-game menu (also the map key's map) to `tab`, as the game's own tab keys do; with `screen` only while...
- `static TintPlayerArrows(MapArrowTint tint) -> IDisposable` `1.0.0` — Tints the player arrows on the world map until the handle is disposed or the mod unloads.
- `static View { get; } -> MapView?` — The map's view now, in the game window's client pixels, or null while it is not open (or not `Map.Available`).
- `static ZoomSteps { get; } -> IReadOnlyList<float>?` `1.0.0` — The calling mod's zoom steps: the scales of its newest `Map.SetZoomSteps` while that call's handle is held, as it...

## MapActionRequest `0.2.33` — A map action as the server got it: who asked, and the click's context.
- `MapActionRequest(string Action, string Mod, EntityId Player, string PlayerName, ulong AccountId, WorldPosition Position, MapMarkerRef? Marker, string? Argument)`
- `AccountId { get; init; } -> ulong` — The game's account id of the player (0 when unknown).
- `Action { get; init; } -> string` — The action's id.
- `Argument { get; init; } -> string?` — The entry's `MapMenuEntry.Argument`, or null.
- `FindGround(double fromHeight = 1500) -> WorldPosition?` — The first downward air-to-solid voxel crossing below `fromHeight`, down to Y=-200.
- `FindGroundAsync(double fromHeight = 1500, TimeSpan? timeout = null) -> Task<WorldPosition?>` — `MapActionRequest.FindGround`, with a load and retries when the column is unresolved.
- `Height { get; init; } -> double?` — The height the client knew there (a marker's), or null.
- `Hosted { get; init; } -> bool` — The game is hosted by the player who asked: client and server are this process.
- `Marker { get; init; } -> MapMarkerRef?` — The Kiln marker that was under the cursor, or null.
- `Mod { get; init; } -> string` — The mod the action is of (the one that registered it, and whose entry asked).
- `OfferCheck { get; init; } -> bool` `0.2.45` — Kiln asks whether to offer the action to this player (`MapActions.Offer`), not to run it: there is no click yet, so...
- `Player { get; init; } -> EntityId` — The player who asked: the sender's own player entity on the server world (from its connection, never from the message).
- `PlayerName { get; init; } -> string` — The player's name.
- `Position { get; init; } -> WorldPosition` — The clicked world position (height 0 unless `MapActionRequest.Height` is known).
- `SteamId { get; init; } -> ulong` `0.2.50` — The asking player's SteamID64, 0 when unknown (kiln.players cannot say, or the player has no entry yet).
- `TimeLeft { get; } -> TimeSpan` — How long the client still waits for the answer (its limit is 10 seconds from the request, less a second's margin for...

## MapActionResult `0.2.33` — A map action's answer.
- `MapActionResult(MapActionStatus Status, string? Reason)`
- `static Done(string? message = null) -> MapActionResult` — Done, with an optional message for the player.
- `static Fail(string reason) -> MapActionResult` — Failed, with the reason.
- `Message { get; init; } -> string?` — A line the action sends back with an ok (shown by the mod's `MapMenuEntry.OnResult`), or null.
- `Ok { get; } -> bool` — It ran (`MapActionStatus.Ok`).
- `Reason { get; init; } -> string?` — Why it was refused or failed, in words for the player; null when ok.
- `static Refuse(string reason) -> MapActionResult` — Refused, with the reason the player sees.
- `Status { get; init; } -> MapActionStatus` — Ok, refused or failed.

## MapActions `0.2.33` — Map actions: the server half of a map menu entry.
- `static FindHandler(string mod, string id) -> NamedCodeInfo?` `1.0.0` — The map action `id` that the mod `mod` declares on this server (`MapActions.Handle`): whose it is...
- `static FindOfferProvider(string mod, string id) -> NamedCodeInfo?` `1.0.0` — The offer provider (`MapActions.OfferProvider`) that the mod `mod` holds for its offer `id`: whose it is, never the...
- `static Handle(string id, MapPermission permission, Func<MapActionRequest, MapActionResult> handler) -> IDisposable` — Declares the map action `id` of the calling mod on the server: `permission` is checked first, then `handler` runs...
- `static Handle(string id, MapPermission permission, Func<MapActionRequest, Task<MapActionResult>> handler) -> IDisposable` — Like `MapActions.Handle` for a handler that waits (a teleport): its task's result is the answer (the 10-second limit...
- `static Handlers { get; } -> IReadOnlyList<NamedCodeInfo>` `1.0.0` — Every map action declared on this server (`MapActions.Handle`), by mod id, then id (ordinal): every mod's...
- `const MaxActionsPerMod = 64 -> int` — Not used since 0.2.0-dev.32.17: Kiln does not limit how many map actions a mod declares.
- `const MaxArgumentBytes = 512 -> int` — The most UTF-8 bytes of `MapMenuEntry.Argument`: the size of that field in the request a player's game sends...
- `static MenuTrigger { get; } -> MapTrigger?` `0.2.45` — The trigger this server sends for Kiln's map menu (`MapActions.SetMenuTrigger`), or null: none is held.
- `static Offer(string id, MapOffer offer) -> IDisposable` `0.2.45` — Offers the calling mod's map action `id` as an entry in the map menus of its players.
- `static OfferProvider(string id, Func<MapActionRequest, IReadOnlyList<MapOffer>?> children) -> IDisposable` `0.2.45` — Adds a submenu to the calling mod's offer `id`, made on the server each time a player opens a menu where the offer...
- `static OfferProviders { get; } -> IReadOnlyList<NamedCodeInfo>` `1.0.0` — Every offer provider held on this server (`MapActions.OfferProvider`), by mod id, then offer id (ordinal): every...
- `static Offers { get; } -> IReadOnlyDictionary<string, MapOffer>` `1.0.0` — The calling mod's offers (`MapActions.Offer`) still held, by the id each was offered under, each the `MapOffer` it...
- `static RefreshOffers(EntityId? player = null) -> void` `0.2.45` — Checks every offer's permission again and sends what changed, for `player` or, with null, for every player.
- `static Run(string id, MapClick click, string? argument = null) -> Task<MapActionResult>` — Runs the calling mod's map action `id` on the server with `click`'s context.
- `static SetMenuTrigger(MapTrigger trigger) -> IDisposable` `0.2.45` — Sets what opens Kiln's map menu in this server's players' games, where no mod in that game moved the game's own map...

## MapActionStatus `0.2.33` — How a map action ended.
enum: Ok, Refused, Failed

## MapArrowTint `1.0.0` — A tint for the world map's player arrows (`Map.TintPlayerArrows`): the game's picture times this colour, so white is the game's own look and an alpha below 255 makes...
- `MapArrowTint(Color? Own = null, Color? Others = null)`
- `Others { get; init; } -> Color?` — The other players' arrows, all of them, or null.
- `Own { get; init; } -> Color?` — This player's arrow, or null.

## MapButton `0.2.33` — A mouse button on the map.
enum: Left, Right, Middle, Back, Forward

## MapCanvas `0.2.61` — A mod's map canvas (`Map.DrawCanvas`): the game's world map drawn into a rectangle of the HUD.
- `DisplayName { get; } -> string` — The canvas's name for players and logs (the view's).
- `Dispose() -> void` — Removes the canvas: no UI frame that starts after this returns draws it.
- `IsDisposed { get; } -> bool` — The canvas is gone: disposed, or its mod unloaded.
- `Ready { get; } -> bool` — The game submitted terrain for this canvas in the last UI frame.
- `Reason { get; } -> string` — Why `MapCanvas.Ready` is false, in plain words; "" when it is true.
- `const RoundPieces = 25 -> int` `1.0.0` — The most pieces a `MapCanvasShape.Round` canvas draws the map in, each a full map draw cut to its piece: the...
- `Status { get; } -> MapCanvasStatus` `1.0.0` — Whether the canvas is drawn, and if not, why: `MapCanvasStatus.Drawn` exactly while `MapCanvas.Ready` is true.
- `UiCanvasSize { get; } -> Vector2?` — The size of the game's UI canvas in UI units at the canvas's last draw (the space `MapCanvasView.Clip` is in: 1920 x...
- `Update(MapCanvasView view) -> void` — Shows another part of the world, moves the rectangle or renames the canvas, from the next UI frame on (for example...
- `View { get; } -> MapCanvasView` — The view as set last (`Map.DrawCanvas`, `MapCanvas.Update`).

## MapCanvasShape `1.0.0` — The outline a map canvas cuts the map to (`MapCanvasView.Shape`).
enum: Rectangle, Round

## MapCanvasStatus `1.0.0` — Whether a map canvas is drawn, and if not, why (`MapCanvas.Status`): the value a mod acts on.
enum: Drawn, Unavailable, NoFrame, NotPlaying, ScreenCovered, Hidden, MapNotReady, Faulted, OffScreen, NotDrawPass, DrawLimit, RotationUnavailable, NotMade, Disposed, ModUnloaded, Unknown

## MapCanvasView `0.2.61` — What a map canvas shows and where (`Map.DrawCanvas`, `MapCanvas.Update`).
- `MapCanvasView(MapWorldBounds World, UiRect Clip, string DisplayName)`
- `AllScreens { get; init; } -> bool` — Also drawn while a game screen is open over the HUD (inventory, map, menus).
- `Clip { get; init; } -> UiRect` — Where on the HUD: top-left corner and size in the game's UI units (the space the game lays its HUD out in: 1920 x...
- `DisplayName { get; init; } -> string` — The name for players and logs.
- `Rotation { get; init; } -> double` `1.0.0` — The compass bearing at the top of the canvas, in degrees clockwise from north: 0 (the default) is north up, 90 puts...
- `Shape { get; init; } -> MapCanvasShape` `1.0.0` — The outline the map is cut to: `MapCanvasShape.Rectangle` (the default) or `MapCanvasShape.Round`, the circle...
- `ToUi(WorldPosition position) -> Vector2` — Where a world position shows on the HUD, in UI units (its height is ignored).
- `ToUi(double x, double z) -> Vector2` — Where the world point (`x`, `z`) shows on the HUD, in UI units (north up: a larger z is higher, a smaller y).
- `UnitsPerMetre { get; } -> double` — UI units per world metre the canvas draws at: the smaller of the rectangle's width over the world's width and its...
- `Visible { get; init; } -> bool` — Drawn (the default) or kept but not drawn.
- `VisibleWorld { get; } -> MapWorldBounds` — The world the rectangle shows: `MapCanvasView.World`, widened about its centre on the axis where the rectangle is...
- `World { get; init; } -> MapWorldBounds` — The world to show, metres (x east, z north; finite, with an area).

## MapCard `1.0.0` — The world map's hover card (`Map.Card`): the texts the game shows beside the marker under the cursor, in the player's language.
- `MapCard(MapMarkerEntry Marker, string Title, string Text)`
- `Marker { get; init; } -> MapMarkerEntry` — The marker the card is about.
- `Text { get; init; } -> string` — The lines under it, "" with none.
- `Title { get; init; } -> string` — Its title: for a quest marker the name the map gives the pin.

## MapClick `0.2.33` — A click on the world map: which button, where in the world, the marker under the cursor if any, and the map's view at the time.
- `MapClick(MapButton Button, KeyMods Mods, Vector2 Pixel, WorldPosition Position, MapMarkerRef? Marker, MapView View)`
- `Button { get; init; } -> MapButton` — The mouse button.
- `Height { get; init; } -> double?` — The ground's height there when it is known (the marker's height on a marker), else null: the map is a view from...
- `Marker { get; init; } -> MapMarkerRef?` — The Kiln marker under the cursor, or null.
- `Mods { get; init; } -> KeyMods` — Ctrl, Shift and Alt held at the press.
- `OnGround { get; } -> bool` — The click was on no Kiln marker (`MapClick.Marker` null).
- `OpenedMenu { get; init; } -> bool` — Kiln's map menu took this click: a plain right-click the game did not get (a mod cancelled or moved the game's map...
- `Pixel { get; init; } -> Vector2` — The cursor in the game window's client pixels.
- `Position { get; init; } -> WorldPosition` — The world position under the cursor (height 0: see `MapClick.Height`); on a marker, the cursor's position, not the...
- `ReachedGame { get; init; } -> bool` — The game got this press as without Kiln.
- `View { get; init; } -> MapView` — The map's view at the press.

## MapControlRefusal `0.2.39` — Why a map control did nothing.
enum: None, Unavailable, NotOpen, StaleScreen, StaleSession, Busy, InputHeld, NotSeen, Closing, NotInGame, NotOnClient, WrongThread, QueueFull, NotOnMap `1.0.0`

## MapControlResult `0.2.39` — The end of a map control: done, or refused with the reason (nothing happened then).
- `MapControlResult(MapOperation Operation, MapControlRefusal Refusal, string Message)`
- `Message { get; init; } -> string` — What happened, or why not, in words (never null).
- `Ok { get; } -> bool` — It was done.
- `Operation { get; init; } -> MapOperation` — What was asked.
- `Reason { get; } -> string?` — Why not (the message, else the refusal), or null when it was done.
- `Refusal { get; init; } -> MapControlRefusal` — `MapControlRefusal.None` when it was done.

## MapCustomPin `1.0.0` — One player-editable custom map pin stored per character by Kiln (`MapCustomPins.Pins`).
- `MapCustomPin(string Id, string ModId, string KindId, string KindDisplayName, MarkerIcon FallbackIcon, WorldPosition Position, string Note, Color Color, bool ShowOnCompass = false, bool ShowInWorld = false)`
- `Color { get; init; } -> Color` — The pin's colour.
- `DisplayName { get; } -> string` — Display label: the pin's `MapCustomPin.Note` when non-blank, else `MapCustomPin.KindDisplayName`, else `"Custom pin"`.
- `FallbackIcon { get; init; } -> MarkerIcon` — The game map icon, saved with the pin: what it is drawn with while its kind is not registered.
- `Id { get; init; } -> string` — The pin's own id, unchanged for as long as the pin exists.
- `KindDisplayName { get; init; } -> string` — The kind's player-facing name, saved with the pin.
- `KindId { get; init; } -> string` — The kind's id within that mod.
- `ModId { get; init; } -> string` — The mod that registered the pin's kind.
- `Note { get; init; } -> string` — The player's note; empty when there is none.
- `Position { get; init; } -> WorldPosition` — Where the pin stands in the world.
- `ShowInWorld { get; init; } -> bool` — Whether this pin shows as a world label.
- `ShowOnCompass { get; init; } -> bool` — Whether this pin shows on Kiln's compass strip.

## MapCustomPinChangedEvent `1.0.0` — Notification raised by `MapCustomPins.Changed`.
- `MapCustomPinChangedEvent(MapCustomPinChangeKind Kind, string CharacterKey, MapCustomPin? Pin)`
- `CharacterKey { get; init; } -> string` — The active character storage key.
- `Kind { get; init; } -> MapCustomPinChangeKind` — What changed.
- `Pin { get; init; } -> MapCustomPin?` — The affected pin, or null for `MapCustomPinChangeKind.Loaded`.

## MapCustomPinChangeKind `1.0.0` — What changed in `MapCustomPinChangedEvent`.
enum: Added, Updated, Removed, Loaded

## MapCustomPinKind `1.0.0` — A registered custom map pin kind (`MapCustomPins.Kinds`).
- `MapCustomPinKind(string ModId, string Id, string DisplayName, MarkerIcon FallbackIcon, Color DefaultColor, bool ShowOnCompass, bool ShowInWorld, bool HasCustomIcon)`
- `DefaultColor { get; init; } -> Color` — The colour a new pin of this kind starts with.
- `DisplayName { get; init; } -> string` — Player-facing name shown in menus and the pin window.
- `FallbackIcon { get; init; } -> MarkerIcon` — The game map icon used where the custom picture is not.
- `FullId { get; } -> string` — Canonical key `{ModId}:{Id}`.
- `HasCustomIcon { get; init; } -> bool` — Whether the mod supplied its own picture for the open map.
- `Id { get; init; } -> string` — The kind's id within that mod.
- `ModId { get; init; } -> string` — The mod that registered the kind.
- `ShowInWorld { get; init; } -> bool` — Whether a new pin of this kind shows as a world label.
- `ShowOnCompass { get; init; } -> bool` — Whether a new pin of this kind shows on Kiln's compass strip.

## MapCustomPinKindSpec `1.0.0` — Definition of a mod's custom map pin kind (`MapCustomPins.RegisterKind`): pins the player places, edits and keeps.
- `MapCustomPinKindSpec(string Id, string DisplayName, MarkerIcon FallbackIcon)`
- `DefaultColor { get; init; } -> Color` — The colour new pins of this kind start with.
- `DisplayName { get; init; } -> string` — Player-facing name shown in menus and the pin window (must not be blank).
- `FallbackIcon { get; init; } -> MarkerIcon` — A game map icon from `Icons` (`MarkerIcon.Id` non-zero) used on the native map, when no custom PNG is supplied, and...
- `IconPath { get; init; } -> string?` — Optional path to a PNG file (absolute or relative to the mod folder) for the custom map icon.
- `IconPng { get; init; } -> byte[]?` — Optional PNG bytes for the custom map icon drawn on the open map.
- `Id { get; init; } -> string` — Stable kind id within the calling mod: 1 to 64 characters of `A-Z a-z 0-9 _ . : -`.
- `ShowInWorld { get; init; } -> bool` — Whether new pins of this kind show as world labels by default.
- `ShowOnCompass { get; init; } -> bool` — Whether new pins of this kind show on Kiln's compass strip by default.

## MapCustomPins `1.0.0` — Mod-defined custom map pin kinds that players can place, edit (with notes) and remove on the world map, kept by Kiln in `kiln/data/custom-pins/`.
- `static ActiveCharacter { get; } -> string?` — The active pin storage key (world + character on hosted games and Kiln servers; character key on a server without...
- `static Available { get; } -> bool` — True on a game client (false on a dedicated server).
- `static Changed -> Action<MapCustomPinChangedEvent>?` — Raised when a custom pin is added, updated, removed, or loaded for a character.
- `static FindKind(string modId, string kindId) -> MapCustomPinKind?` — Looks up a registered kind by mod id and kind id, or null if not currently registered.
- `static Get(string pinId) -> MapCustomPin?` — Reads one custom pin of the active character by id, or null.
- `static Kinds { get; } -> IReadOnlyList<MapCustomPinKind>` — All currently registered custom pin kinds across loaded mods.
- `const MaxNoteBytes = 256 -> int` — Maximum UTF-8 byte length of a custom pin note.
- `static OpenCreateWindow(MapCustomPinKind kind, WorldPosition position) -> bool` — Opens Kiln's small place-pin window for `kind` at `position`.
- `static OpenEditWindow(string pinId) -> bool` — Opens Kiln's small edit/remove window for `pinId` (works even when the pin's mod is not loaded).
- `static Pins { get; } -> IReadOnlyList<MapCustomPin>` — All custom pins of the active character (including pins whose defining mod is currently not loaded).
- `static Place(MapCustomPinKind kind, WorldPosition position, string note = "", Color? color = null, bool? showOnCompass = null, bool? showInWorld = null) -> MapCustomPin?` — Places a new custom pin of `kind` for the active character, saves it atomically, and draws it on the map/markers.
- `static RegisterKind(MapCustomPinKindSpec spec) -> IDisposable` — Registers a custom pin kind for the calling mod.
- `static Remove(string pinId) -> bool` — Removes a custom pin of the active character (including pins whose defining mod is absent).
- `static Update(string pinId, string? note = null, Color? color = null, WorldPosition? position = null, bool? showOnCompass = null, bool? showInWorld = null) -> MapCustomPin?` — Updates an existing custom pin of the active character (including pins whose defining mod is absent).

## MapEntryState `0.2.33` — Whether an entry shows, and whether it can be chosen.
- `MapEntryState()`
- `MapEntryState(bool Visible, bool Enabled, string? Reason)`
- `static Disabled(string reason) -> MapEntryState` — Shown greyed out with `reason`.
- `Enabled { get; init; } -> bool` — It can be chosen (a disabled entry shows greyed, with `Reason` as its tooltip).
- `static Hidden { get; } -> MapEntryState` — Not shown at all.
- `Reason { get; init; } -> string?` — Why it is disabled, shown to the player; null when enabled.
- `static Shown { get; } -> MapEntryState` — Shown and enabled.
- `Visible { get; init; } -> bool` — It shows in the menu.

## MapFilterState `1.0.0` — One row of the world map's marker filters: a marker type and whether the player has it switched on.
- `MapFilterState(MarkerIcon Icon, string DisplayName, int Section, bool On)`
- `DisplayName { get; init; } -> string` — The name of a mod's own type (`MapMarkerTypes`), or one made from the game's type name ("Well Plant"), never null or...
- `Icon { get; init; } -> MarkerIcon` — The marker type, the same ids as `Icons`.
- `On { get; init; } -> bool` — The player has it switched on.
- `Section { get; init; } -> int` — The section of the filter menu it is in: the game's own number, which only says what belongs together.

## MapFog `0.2.41` — The explored map (the game's fog of war) on this client: read it, reveal a disc of it, and scale the range the game reveals round the player.
- `static CanRead { get; } -> bool` — The explored map can be read here (capability `map.fog`).
- `static CanReveal { get; } -> bool` — `MapFog.Reveal` and `MapFog.ScaleDiscoveryRange` work here (capability `map.fog.reveal`).
- `static CanSetLook { get; } -> bool` `1.0.0` — `MapFog.SetLook` works on this client and game version (capability `map.fog_look`).
- `static DiscoveryRangeScale { get; } -> float` — The scale of the game's discovery range in force (1: the game's own; see `MapFog.ScaleDiscoveryRange`).
- `static GameLook { get; } -> MapFogLook` `1.0.0` — How the game itself shows the unexplored area: a dark grey, fully opaque.
- `static Grid { get; } -> MapFogGrid?` — The explored map's grid now, or null without a client world (the main menu, loading) or where it is not read...
- `static Look { get; } -> MapFogLook?` `1.0.0` — How the world map shows the unexplored area now, every mod's look together (both values set), or null where looks do...
- `const MaxRangeScale = 64 -> float` — The largest `MapFog.ScaleDiscoveryRange` scale.
- `const MaxReadSide = 4096 -> int` — The largest side of one `MapFog.Read`, in texels.
- `const MaxRevealRadius = 512 -> double` — The largest `MapFog.Reveal` radius in metres (one disc, one call of the game's discover; a larger area is several...
- `const MinRangeScale = 0.0625 -> float` — The smallest `MapFog.ScaleDiscoveryRange` scale.
- `static Read() -> MapFogMask?` — A copy of the whole explored map now (a few hundred KB at most), or null without a client world.
- `static Read(WorldPosition center, double radius) -> MapFogMask?` — A copy of the square of the explored map round a disc (the texels it touches), or null without a client world.
- `static Read(int column, int row, int width, int height) -> MapFogMask?` — A copy of the texels of columns [`column`, + `width`) and rows [`row`, + `height`) of `MapFog.Grid` (texels off the...
- `static Reveal(WorldPosition center, double radius) -> Task<MapFogRevealResult>` — Reveals a disc of the explored map with the game's own discover, as the player walking there would: the player's...
- `static ScaleDiscoveryRange(float scale) -> IDisposable` — Scales the range the game reveals round the local player at each step (the game's own discovery range times `scale`)...
- `static SetLook(MapFogLook look) -> IDisposable` `1.0.0` — Changes how the world map shows the unexplored area, until the handle is disposed or the mod unloads: only the...
- `static SetLookUnavailableReason { get; } -> string` `1.0.0` — Why `MapFog.CanSetLook` is false, in plain words; "" when it is true.
- `static UnavailableReason { get; } -> string` — Why reading or revealing is not available here ("" when both are).
- `static WorldExtent { get; } -> Vector2?` `0.2.47` — The unrounded explored-map extent, X east and Y north in metres, or null before a current-session native extent is...

## MapFogGrid `0.2.41` — The explored map's grid: square texels of `MapFogGrid.TexelMetres`, `MapFogGrid.Width` east by `MapFogGrid.Height` south, row 0 at the map's north edge (as the map...
- `MapFogGrid(ulong Session, double TexelMetres, double WorldDepth, int Width, int Height, int TileTexels)`
- `CenterOf(int column, int row) -> WorldPosition` — The world position at the middle of a texel (height 0).
- `Contains(int column, int row) -> bool` — The texel is on the grid.
- `Height { get; init; } -> int` — Texels south (rows).
- `Session { get; init; } -> ulong` — The client session it is of.
- `TexelMetres { get; init; } -> double` — Metres a texel's side.
- `TexelOf(WorldPosition position) -> (int Column, int Row)` — The texel a world position lies in (it may be outside the grid: see `MapFogGrid.Contains`).
- `TileTexels { get; init; } -> int` — Texels a tile's side.
- `Width { get; init; } -> int` — Texels east (columns).
- `WorldDepth { get; init; } -> double` — Metres the map covers north: row 0's north edge is at Z = this.

## MapFogLook `1.0.0` — How the world map shows the unexplored area (`MapFog.SetLook`).
- `MapFogLook(Color? Color = null, float? Opacity = null)`
- `Color { get; init; } -> Color?` — Its colour (the alpha is not used: that is `Opacity`), or null.
- `Opacity { get; init; } -> float?` — From 0 (the terrain shows everywhere) to 1 (the game's), or null.

## MapFogMask `0.2.41` — A copy of the explored map (or of a part of it) at one moment: one byte a texel, 0 unexplored to 255 explored (the game paints soft edges).
- `Column { get; } -> int` — The grid column of this copy's first column.
- `ExploredFraction(byte threshold = 64) -> double` — The share of this copy's texels at least `threshold`, from 0 to 1.
- `const ExploredThreshold = 64 -> byte` — The value at or above which `MapFogMask.IsExplored` counts a texel explored by default (a quarter: Worst Map's...
- `Grid { get; } -> MapFogGrid` — The grid it is of.
- `Height { get; } -> int` — Rows in this copy.
- `IsExplored(WorldPosition position, byte threshold = 64) -> bool` — The texel under a world position is at least `threshold` (default `MapFogMask.ExploredThreshold`).
- `Row { get; } -> int` — The grid row of this copy's first row.
- `Texels { get; } -> ReadOnlySpan<byte>` — The texels, row by row (north first), `MapFogMask.Width` bytes a row.
- `this[int column, int row] { get; } -> byte` — The texel at a grid column and row; 0 outside this copy.
- `ValueAt(WorldPosition position) -> byte` — The texel under a world position (0 outside this copy).
- `Width { get; } -> int` — Columns in this copy.

## MapFogPlacement `0.2.49` — Where a map layer draws against the explored-map fog.
enum: BelowFog, AboveFog

## MapFogRefusal `0.2.41` — Why a `MapFog.Reveal` did nothing.
enum: None, Unavailable, NotInWorld, StaleSession, NotSeen, NotOnClient, WrongThread, QueueFull

## MapFogRevealResult `0.2.41` — The end of a `MapFog.Reveal`: painted, or refused with the reason (nothing was painted then).
- `MapFogRevealResult(MapFogRefusal Refusal, string Message)`
- `Message { get; init; } -> string` — What happened, or why not, in words (never null).
- `Ok { get; } -> bool` — The game painted the disc.
- `Reason { get; } -> string?` — Why not (the message, else the refusal), or null when it was painted.
- `Refusal { get; init; } -> MapFogRefusal` — `MapFogRefusal.None` when the game painted the disc.

## MapGameMarker `0.2.40` — One of the game's own markers on the world map: the one under the game's mouse cursor in a frame (`MapView.GameMarker`).
- `DisplayName { get; } -> string` — The marker's name for players, never null or empty: the game's own text of `MapGameMarker.NameTag` in the game's...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `MapGameMarker.DisplayName` came from.
- `Height { get; } -> double?` — The marker's height (`MapGameMarker.Position`'s y) when the game keeps one, else null (the game keeps 0 for a marker...
- `Icon { get; } -> MarkerIcon` — Its marker type, the same ids as `Icons` (`MarkerIconInfo.Icon`).
- `MarkerId { get; } -> uint` — The game's id of the marker (a hash the game keeps with it; 0 for some).
- `NameTag { get; } -> uint` — The game's text tag of the marker's name, or 0 when the entry names none.
- `Position { get; } -> WorldPosition` — Where the game keeps the marker, metres, with its height (`WorldPosition.Y`; 0 where the game keeps none: see...

## MapGameMarkerAction `0.2.41` — What a `MapGameMarkerRule` does.
enum: Hide, Show, Retype

## MapGameMarkerDetail `0.2.47` — A game-map marker with its entity identity and a nonempty display name, from the same native snapshot.
- `DisplayName { get; } -> string` — Never null or empty: localized game text, catalog name, then a derived readable name.
- `Entity { get; } -> EntityId` — The associated entity, or `EntityId.None` when it has none.
- `Marker { get; } -> MapGameMarkerRow` — The game's original row and any presentation rules applied to it.

## MapGameMarkerRow `0.2.41` — One of the game's own markers on its map at the last client step, as the game wrote it, with what the rules did to it.
- `MapGameMarkerRow(MarkerIcon Type, MarkerIcon ShownAs, MapGameMarkerVisibility Visibility, WorldPosition Position, uint LocaId)`
- `DisplayName { get; } -> string` — Its name for players: the game's text of `MapGameMarkerRow.LocaId`, else its type's...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `MapGameMarkerRow.DisplayName` comes from.
- `LocaId { get; init; } -> uint` — The game's text id of its name (0: none); `MapGameMarkerRow.DisplayName` reads it.
- `Position { get; init; } -> WorldPosition` — Where it is.
- `Removed { get; init; } -> bool` — A rule took it off the map (`MapGameMarkerAction.Hide`, or a hidden marker no `MapGameMarkerAction.Show` rule keeps).
- `Retyped { get; init; } -> bool` — A `MapGameMarkerAction.Retype` rule draws it as `MapGameMarkerRow.ShownAs`.
- `ShownAs { get; init; } -> MarkerIcon` — The type it is drawn as (`MapGameMarkerRow.Type` unless `MapGameMarkerRow.Retyped`; `MarkerIcon.None` when...
- `ShownByRule { get; init; } -> bool` — A hidden marker a `MapGameMarkerAction.Show` rule draws.
- `Type { get; init; } -> MarkerIcon` — The type the game wrote.
- `TypeDisplayName { get; } -> string` — The name of its type ("Well Plant"): the game's text where it has one, else made from its icon's name.
- `Visibility { get; init; } -> MapGameMarkerVisibility` — The game's visibility of it.

## MapGameMarkerRule `0.2.41` — A rule for one type of the game's own map markers: `MapGameMarkerRule.Hide`, `MapGameMarkerRule.Show` or `MapGameMarkerRule.Retype`.
- `Action { get; } -> MapGameMarkerAction` — What it does.
- `DrawAs { get; } -> MarkerIcon` — `MapGameMarkerAction.Retype`: the type whose icon is drawn; else `MarkerIcon.None`.
- `static Hide(MarkerIcon type) -> MapGameMarkerRule` — The type's markers are not drawn on the map.
- `static Retype(MarkerIcon type, MarkerIcon drawAs) -> MapGameMarkerRule` — The type's markers are drawn with `drawAs`'s icon (a type of `Icons`).
- `static Show(MarkerIcon type, MapGameMarkerVisibility showAs = MapGameMarkerVisibility.Hint) -> MapGameMarkerRule` — The type's markers the game hides are drawn too, with `showAs`'s look (it needs `MapGameMarkers.CanShowHidden`...
- `ShowAs { get; } -> MapGameMarkerVisibility` — `MapGameMarkerAction.Show`: the look a hidden marker is drawn with.
- `Type { get; } -> MarkerIcon` — The marker type it is for (the game's type id, as `Icons` lists them).
- `TypeDisplayName { get; } -> string` — The name of `MapGameMarkerRule.Type` for players ("Well Plant"): the game's text where it has one, else made from...

## MapGameMarkers `0.2.41` — The game's own markers on its world map, on this client: rules that hide a type, draw it with another type's icon or show the markers the game hides, and the game's...
- `static Available { get; } -> bool` — `MapGameMarkers.Current` works here (capability `markers.game_rows`); the running build's visibility bytes are...
- `static CanShowHidden { get; } -> bool` — `MapGameMarkerAction.Show` rules draw the hidden markers here (capability `markers.game_hidden`).
- `static CanWatchHidden { get; } -> bool` `1.0.0` — `MapGameMarkers.WatchHidden` works here (capability `markers.game_hidden`).
- `static ClearMarkerRules(string group = "") -> void` `1.0.0` — Drops this mod's set of rules of that name (`MapGameMarkers.SetMarkerRules`); its other sets stay.
- `static ClearRules() -> void` — Drops this mod's rules: the game's own markers come back at the next client step.
- `static Current { get; } -> IReadOnlyList<MapGameMarkerRow>` — The game's own markers on the map list at the last client step, as the game wrote them, with what the rules did...
- `static Details { get; } -> IReadOnlyList<MapGameMarkerDetail>` `0.2.47` — The same native snapshot with entity identities and nonempty display names.
- `static KnowledgeOf(EntityId entity) -> MapGameMarkerVisibility?` `1.0.0` — What this character knows of an entity's marker: not found yet (`MapGameMarkerVisibility.Hidden`, only while a mod...
- `static MarkerLooksAvailable { get; } -> bool` `1.0.0` — A rule's picture, colour, fade and size show here (capability `markers.marker_looks`).
- `static MarkerLooksUnavailableReason { get; } -> string` `1.0.0` — Why a rule's picture, colour, fade and size do not show here ("" when they do).
- `static MarkerRulesAvailable { get; } -> bool` `1.0.0` — `MapGameMarkers.SetMarkerRules` works here: hiding a marker and giving it a title.
- `static MarkerRulesShowing { get; } -> IReadOnlyList<MapMarkerRuleHit>` `1.0.0` — The rules of all mods that change a marker of the map now, marker by marker, the first rule first, with what each...
- `static MarkerRulesUnavailableReason { get; } -> string` `1.0.0` — Why `MapGameMarkers.SetMarkerRules` is refused here ("" when it works).
- `const MaxMarkerRules = 4096 -> int` `1.0.0` — The most rules one set may have (`MapGameMarkers.SetMarkerRules`).
- `const MaxRules = 256 -> int` — The most rules one mod may set.
- `static RulesAvailable { get; } -> bool` — Nonempty `MapGameMarkers.SetRules` works here: the rows, their per-build visibility translation, the shared...
- `static RulesUnavailableReason { get; } -> string` — Why nonempty rules (including Retype) are refused here, or "" when available.
- `static SetMarkerRules(IEnumerable<MapMarkerRule> rules, string group = "") -> MapMarkerRuleSet` `1.0.0` — Sets this mod's rules for single markers of the game, in place of the set of the same name it had, from the next...
- `static SetRules(IEnumerable<MapGameMarkerRule> rules) -> IDisposable` — Sets this mod's rules (replacing its earlier ones; none: `MapGameMarkers.ClearRules`), from the next client step...
- `static SetRules(params MapGameMarkerRule[] rules) -> IDisposable` — Sets this mod's rules (replacing its earlier ones; none: `MapGameMarkers.ClearRules`), from the next client step...
- `static UnavailableReason { get; } -> string` — Why the read-only rows are not available here ("" when they are).
- `static WatchHidden() -> IDisposable` `1.0.0` — While the handle is held, `MapGameMarkers.Current` and `MapGameMarkers.Details` also list the markers this character...

## MapGameMarkerVisibility `0.2.41` — The game's visibility of one of its map markers.
enum: Hidden, Hint, Visible, Completed

## MapGameMenu `0.2.33` — The game's own menu on the world map: the "(Waypoint)" popup a right-click opens on empty map (Send Ping, Create Marker, Set Waypoint) and the one it opens on a marker.
- `static Opening -> Action<MapGameMenuOpening>?` — A press the game's map menu is about to get, on the visible map: the right button (with the modifiers of...
- `static Rebind(MapTrigger trigger) -> MapGameMenuBinding` — Moves the game's map menu to `trigger` for as long as the returned binding is held (and the mod is loaded): a...
- `static SetBy { get; } -> string?` — The id of the mod whose trigger applies now (`MapGameMenu.Trigger`), or null.
- `static Trigger { get; } -> MapTrigger?` — The trigger the game's map menu opens on now, or null: no mod asked, the game gets every right-click as without Kiln.

## MapGameMenuBinding `0.2.33` — A trigger a mod gave the game's map menu (`MapGameMenu.Rebind`).
- `Dispose() -> void` — Takes the trigger back.
- `Ok { get; } -> bool` — It was registered (it may still be overridden by a newer one: `MapGameMenu.SetBy`).
- `Reason { get; } -> string?` — Why not, or null.
- `Trigger { get; } -> MapTrigger` — The trigger this binding asks for.

## MapGameMenuOpening `0.2.33` — A press the game's map menu is about to get (`MapGameMenu.Opening`): cancel it and the game never sees that press, so its menu does not open.
- `Cancel() -> void` — The game does not get this press: its map menu does not open, and where the press is a plain right-click Kiln's own...
- `Cancelled { get; } -> bool` — A handler cancelled it (also one before this handler).
- `CancelledBy { get; } -> string?` — The id of the mod whose handler cancelled it first, or null.
- `Click { get; } -> MapClick` — The press: the button, the modifiers, the world position, the Kiln marker under the cursor and the view.

## MapHold `1.0.0` — The world map held by `Map.Hold`.
- `Dispose() -> void` — Ends it.
- `IsAlive { get; } -> bool` — `MapHold.State` is not `MapHoldState.Ended`: end the drag when it turns false.
- `Reason { get; } -> string` — Why it ended ("the map is not open", "the map closed ..."), in plain words; "" while `MapHold.IsAlive`.
- `State { get; } -> MapHoldState` — What it does now, read from kiln.map at the call.

## MapHoldState `1.0.0` — What a `MapHold` does now.
enum: Ended, Waiting, Active

## MapLayer `0.2.49` — A mod's layer on the game's world map (`Map.AddLayer`).
- `ClearLayer() -> void` — Forgets every key of the layer and starts its next tile generation: Supply calls made with an older generation are...
- `DisplayName { get; set; } -> string` — The layer's name for players.
- `Dispose() -> void` — Removes the layer.
- `Fog { get; set; } -> MapFogPlacement` — Under the explored-map fog or over it.
- `HidesTerrain { get; set; } -> bool` `1.0.0` — The map draws no terrain picture while this layer is visible (`MapLayerOptions.HidesTerrain`).
- `IsDisposed { get; } -> bool` — The layer is gone: disposed, or its mod unloaded.
- `Opacity { get; set; } -> float` — 0 (invisible) to 1 (the pixels' own alpha); clamped to 0..1.
- `ReleaseTile(ulong key) -> void` — Forgets one key: `MapLayerFrame.DrawTile` says Missing from now on; Kiln recycles the GPU image once the GPU is done...
- `SortOrder { get; set; } -> int` — Lower draws under higher, within one fog placement.
- `Stats { get; } -> MapLayerStats` — The layer's tiles now (all zero once disposed, or where map layers do not draw).
- `Supply(ulong generation, ulong key, int width, int height, ReadOnlySpan<byte> rgba8, int stride = 0) -> MapSupplyResult` — Copies the pixels of `key` (the span may be reused at once) and queues them for upload.
- `Visible { get; set; } -> bool` — On or off: an off layer is not drawn and its handler is not called; its tiles stay.

## MapLayerDrawHandler `0.2.49` — A map layer's draw handler: on the game's main thread, in its UI frame, each time the map draws while it shows the layer (the map can draw more than once a frame).
- `Invoke(MapLayerFrame frame) -> void`

## MapLayerFrame `0.2.49` — What a layer's draw handler gets: the map's view in this frame and `MapLayerFrame.DrawTile`.
- `DrawTile(ulong key, MapWorldBounds bounds) -> MapTileResult` — Draws the tile `key` over `bounds` this frame: Kiln projects it onto the map, cuts it at the edge of the visible map...
- `Generation { get; } -> ulong` — The layer's tile generation now (from 1): pass it to `MapLayer.Supply` with the pixels painted for this frame.
- `InMenuTab { get; } -> bool` — The in-game menu's map tab, not the M map.
- `Layer { get; } -> MapLayer` — The layer being drawn.
- `PixelsPerMetre { get; } -> double` — Screen pixels per world metre now (0 when not known): for choosing a level of detail.
- `View { get; } -> MapView` — The map's view in this frame (the same type as `Map.View`).
- `VisibleWorld { get; } -> MapWorldBounds` — The part of the world the visible map shows now, in metres.

## MapLayerOptions `0.2.49` — How a new map layer looks (`Map.AddLayer`).
- `MapLayerOptions(string DisplayName)`
- `DisplayName { get; init; } -> string` — The layer's name for players, e.g. "Roads": shown wherever a mod or Kiln lists layers.
- `Fog { get; init; } -> MapFogPlacement` — Under the explored-map fog (the default) or over it.
- `HidesTerrain { get; init; } -> bool` `1.0.0` — While the layer is visible the map draws no terrain picture under it, for a map of another place (a dungeon's own).
- `Opacity { get; init; } -> float` — 0 (invisible) to 1 (the default: the pixels' own alpha): multiplies every pixel's alpha.
- `SortOrder { get; init; } -> int` — Within one fog placement, a lower number draws first (under higher numbers); equal numbers draw the older layer first.
- `Visible { get; init; } -> bool` — On (the default) or off: an off layer is not drawn and its handler is not called; its tiles stay.

## MapLayerStats `0.2.49` — A layer's tiles (`MapLayer.Stats`).
- `MapLayerStats(int Tiles, int Pending, long GpuBytes, long Uploaded, long Evicted)`
- `Evicted { get; init; } -> long` — Tiles evicted so far.
- `GpuBytes { get; init; } -> long` — GPU bytes the tiles hold.
- `Pending { get; init; } -> int` — Tiles waiting for upload.
- `Tiles { get; init; } -> int` — Tiles held (ready or pending).
- `Uploaded { get; init; } -> long` — Tiles uploaded so far.

## MapMarkerEntry `1.0.0` — One entry of the world map's marker list as it was read: the game's own marker, a Kiln marker or a free place the player clicked.
- `DisplayName { get; } -> string` — Its name for players, never null or empty: a mod's own type's name, the game's text of `MapMarkerEntry.NameTag`...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `MapMarkerEntry.DisplayName` came from.
- `Icon { get; } -> MarkerIcon` — Its marker type, the same ids as `Icons`.
- `IsPlace { get; } -> bool` — Not a marker: a free place on the map the player clicked.
- `MarkerId { get; } -> uint` — The game's id of the marker, 0 for some (a Kiln marker has none).
- `NameTag { get; } -> uint` — The game's number of its name's text, or 0: the same number as `MapGameMarkerRow.LocaId` and a rule's...
- `Position { get; } -> WorldPosition` — Where it is, metres (height 0 where the game keeps none).

## MapMarkerKind `0.2.33` — What kind of map marker a `MapMarkerRef` is.
enum: Kiln

## MapMarkerLook `1.0.0` — What a `MapMarkerRule` changes on a marker.
enum: None, Hide, DrawAs, Texture, Title, Color, Opacity, Size, KeepIcon

## MapMarkerPick `1.0.0` — Which marker of the world map is meant: the nearest one to `Position` within `MapMarkerPick.Radius` that fits `MapMarkerPick.Icon` and `MapMarkerPick.MarkerId`.
- `MapMarkerPick(WorldPosition Position)`
- `Icon { get; init; } -> MarkerIcon?` — Only a marker of this type, or null for any.
- `IsPlace { get; init; } -> bool` — Not a marker but the free place at `MapMarkerPick.Position`, as when the player clicks where the map has no marker.
- `MarkerId { get; init; } -> uint` — Only the marker with this id (`MapGameMarker.MarkerId`), or 0 for any.
- `const MaxRadius = 1000 -> double` — The largest `MapMarkerPick.Radius`, metres.
- `static Of(MapGameMarker marker) -> MapMarkerPick` — The marker the cursor was on (`MapView.GameMarker`).
- `static Of(MapMarkerEntry marker) -> MapMarkerPick` — A marker or a free place read from the map (`Map.Selection`, `Map.Card`).
- `static Place(WorldPosition position) -> MapMarkerPick` — The free place at `position` (`MapMarkerPick.IsPlace`), for `Map.Select`.
- `Position { get; init; } -> WorldPosition` — Where to look, or the place, metres (`WorldPosition.Y` is not used).
- `Radius { get; init; } -> double` — How far from `MapMarkerPick.Position` the marker may be, metres: more than 0, at most `MapMarkerPick.MaxRadius`.

## MapMarkerRef `0.2.33` — A marker under the cursor: a Kiln.Markers marker on the map (`MarkerSpec.Id` and the mod that set or sent it).
- `MapMarkerRef(string Id, string Owner, MarkerSource Source, MarkerIcon Icon, WorldPosition Position)`
- `Icon { get; init; } -> MarkerIcon` — Its map icon.
- `Id { get; init; } -> string` — The marker's id (`MarkerSpec.Id`), unique within `Owner`.
- `IsOwnedBy(string modId) -> bool` — The marker belongs to the mod `modId`.
- `Kind { get; init; } -> MapMarkerKind` — What kind of marker it is (Kiln markers only: the game's own marker under the cursor is `MapView.GameMarker`, since...
- `Owner { get; init; } -> string` — The id of the mod the marker belongs to (its namespace in Kiln.Markers: the mod that set it on this client, or the...
- `Position { get; init; } -> WorldPosition` — Where the map shows it (a marker that follows an entity: where it was at the click).
- `Source { get; init; } -> MarkerSource` — Set on this client (`MarkerSource.Local`) or sent by the server (`MarkerSource.Received`).

## MapMarkerRule `1.0.0` — A rule for single markers of the game's map: which markers it is for (`MapMarkerRule.Entity`, `MapMarkerRule.Near`, `MapMarkerRule.Type`, `MapMarkerRule.NameTag`...
- `Changes { get; } -> MapMarkerLook` — What this rule changes.
- `Color { get; init; } -> Color?` — Its colour (the alpha is not used: that is `MapMarkerRule.Opacity`), or null for the game's.
- `DrawAs { get; init; } -> MarkerIcon` — It is drawn with this type's picture: one of `Icons` or a mod's own (`MapMarkerTypeHandle.Icon`), as...
- `Entity { get; init; } -> EntityId` — The marker of this entity (`MapGameMarkerDetail.Entity`); `EntityId.None`: any.
- `Hide { get; init; } -> bool` — The marker is not drawn.
- `KeepIcon { get; init; } -> bool` — It keeps its own type's picture where the game shows the one of a quest or a rumour instead.
- `NameTag { get; init; } -> uint` — The markers with this name: the game's text id of it, the same number as `MapGameMarker.NameTag` and...
- `Near { get; init; } -> WorldPosition?` — The markers within `MapMarkerRule.Radius` metres of this place, as the map shows it (the height does not count)...
- `Opacity { get; init; } -> float?` — How see-through it is: 0 cannot be seen, 1 is as the game draws it.
- `Priority { get; init; } -> int` — With several rules for one marker the higher number counts first (then the newest set, then the later rule of a set).
- `Radius { get; init; } -> float` — The distance for `MapMarkerRule.Near` in metres, above 0.
- `Size { get; init; } -> float?` — Its size as a multiple of the game's, above 0.
- `Texture { get; init; } -> Guid` — It is drawn with this picture: the id of a UI texture of the game or of a mod's content (`MarkerIconInfo.Texture` is...
- `Title { get; init; } -> string?` — The name in its tooltip: one line, at most 128 bytes of UTF-8.
- `Type { get; init; } -> MarkerIcon` — The markers of this type, as the game wrote it (`MapGameMarkerRow.Type`); `MarkerIcon.None`: any.
- `When { get; init; } -> IReadOnlyCollection<MapGameMarkerVisibility>?` — The markers this character knows this well: one or more of them.

## MapMarkerRuleHit `1.0.0` — One rule that changes one marker of the map now (`MapGameMarkers.MarkerRulesShowing`).
- `MapMarkerRuleHit(string ModId, string ModName, string Group, int Index, MapMarkerLook Gives, EntityId Entity, MarkerIcon Type, WorldPosition Position, uint NameTag)`
- `DisplayName { get; } -> string` — The marker's name in the game, without any rule's title: the game's text of `MapMarkerRuleHit.NameTag`, else its type's.
- `Entity { get; init; } -> EntityId` — The marker's entity, or `EntityId.None` when it has none.
- `Gives { get; init; } -> MapMarkerLook` — What of the marker's look comes from this rule: less than the rule changes when a rule before it already gave a part.
- `Group { get; init; } -> string` — The name of the set it is in (`MapGameMarkers.SetMarkerRules`).
- `Index { get; init; } -> int` — Its place in that set, from 0.
- `ModId { get; init; } -> string` — The mod whose rule it is; "kiln" when no mod's.
- `ModName { get; init; } -> string` — That mod's name for players.
- `NameTag { get; init; } -> uint` — The game's text id of its name (0: none), the same number as `MapGameMarkerRow.LocaId`.
- `Position { get; init; } -> WorldPosition` — Where the marker is.
- `Type { get; init; } -> MarkerIcon` — The type the game wrote.

## MapMarkerRuleSet `1.0.0` — A mod's set of rules for single markers (`MapGameMarkers.SetMarkerRules`).
- `Dispose() -> void` — Drops the set, if it is still there.
- `Group { get; } -> string` — The set's name ("" by default).
- `IsAlive { get; } -> bool` — `MapMarkerRuleSet.State` is `MapMarkerRuleSetState.Active`.
- `Reason { get; } -> string` — Why it is over, in plain words; "" while `MapMarkerRuleSet.IsAlive`.
- `State { get; } -> MapMarkerRuleSetState` — Whether its rules count, and else why not any more.

## MapMarkerRuleSetState `1.0.0` — What became of a `MapMarkerRuleSet`.
enum: Active, Removed, Replaced, WorldEnded, ModUnloaded

## MapMarkerTypeFilterEvent `1.0.0` — A mod's type was turned on or off in the map's filter (`MapMarkerTypes.FilterChanged`).
- `MapMarkerTypeFilterEvent(MapMarkerTypeInfo Type, bool On, bool ByPlayer)`
- `ByPlayer { get; init; } -> bool` — The player did it in the filter; false: a mod did (`MapMarkerTypes.SetOn`).
- `On { get; init; } -> bool` — Whether it was turned on.
- `Type { get; init; } -> MapMarkerTypeInfo` — The type, as it is now.

## MapMarkerTypeHandle `1.0.0` — A registered marker type's handle (`MapMarkerTypes.Register`).
- `Dispose() -> void` — Takes the type away, if this is still its newest handle.
- `Icon { get; } -> MarkerIcon` — What `MarkerSpec.Icon` and `MapMarkerRule.DrawAs` take.
- `Type { get; } -> MapMarkerTypeInfo?` — The type as it is now, or null once it is gone (disposed, registered again, its mod unloaded).

## MapMarkerTypeInfo `1.0.0` — A registered marker type as it is now (`MapMarkerTypes.All`).
- `MapMarkerTypeInfo(string ModId, string Id, string DisplayName, MarkerIcon Icon, MarkerIcon Base, Guid Texture, float Size, bool InFilter, bool Listed, int Section, bool AboveFog, Color? DotColor, bool On)`
- `AboveFog { get; init; } -> bool` — Its markers show where the map is still covered, too.
- `Base { get; init; } -> MarkerIcon` — The game's type it behaves like.
- `DisplayName { get; init; } -> string` — Its name for players.
- `DotColor { get; init; } -> Color?` — The colour of its dot on a zoomed-out map, or null for the base type's.
- `FullId { get; } -> string` — `{ModId}:{Id}`.
- `Icon { get; init; } -> MarkerIcon` — Its number as a marker type: what `MarkerSpec.Icon` and `MapMarkerRule.DrawAs` take.
- `Id { get; init; } -> string` — Its id within that mod.
- `InFilter { get; init; } -> bool` — The map's filter should list it.
- `Listed { get; init; } -> bool` — The map's filter lists it now (a player's map has been opened, and the list had room).
- `ModId { get; init; } -> string` — The mod whose type it is.
- `On { get; init; } -> bool` — The filter has it on: its markers are drawn.
- `Section { get; init; } -> int` — Its section of the filter, 1 to 4, or 0 for the base type's.
- `Size { get; init; } -> float` — Its size as a multiple of the base type's.
- `Texture { get; init; } -> Guid` — Its picture, or `Guid.Empty` for the base type's.

## MapMarkerTypes `1.0.0` — Marker types of a mod's own on this client's world map, each with its own picture, size and name, in the map's filter next to the game's.
- `static All { get; } -> IReadOnlyList<MapMarkerTypeInfo>` — Every registered type of all mods, the oldest first.
- `static Available { get; } -> bool` — Mods' types are drawn and listed here (capability `markers.types`).
- `static FilterChanged -> Action<MapMarkerTypeFilterEvent>?` — A mod's type was turned on or off, by the player in the map's filter or by a mod.
- `static Find(MarkerIcon icon) -> MapMarkerTypeInfo?` — The mod's type with this number, or null: a type of the game is not found here.
- `static Find(string modId, string id) -> MapMarkerTypeInfo?` — A mod's type by its id, or null.
- `const MaxTypes = 64 -> int` — The most types there can be at one time, of all mods together.
- `static Register(MapMarkerTypeSpec spec) -> MapMarkerTypeHandle` — Registers a marker type, or changes the one this mod registered with that id, until the handle is disposed or the...
- `static SetOn(MarkerIcon icon, bool on) -> bool` — Turns a mod's type on or off, as the player does in the map's filter: its markers are drawn or not, and the choice...
- `static UnavailableReason { get; } -> string` — Why mods' types do not work here ("" when they do).

## MapMarkerTypeSpec `1.0.0` — A mod's own marker type for `MapMarkerTypes.Register`.
- `MapMarkerTypeSpec(string Id, string DisplayName, MarkerIcon Base)`
- `AboveFog { get; init; } -> bool` — Its markers show where the map is still covered, too.
- `Base { get; init; } -> MarkerIcon` — The game's marker type it behaves like (`Icons`).
- `DisplayName { get; init; } -> string` — Its name for players, on one line, at most 128 bytes of UTF-8: the tooltip of its markers that have no text of their...
- `DotColor { get; init; } -> Color?` — The colour of the dot it shrinks to when the map is zoomed out (the alpha is not used), or null for the base type's.
- `Id { get; init; } -> string` — Its id within the mod: 1 to 64 characters of `A-Z a-z 0-9 _ . : -`.
- `InFilter { get; init; } -> bool` — The map's filter lists it.
- `Section { get; init; } -> int` — The section of the filter it is in: 1 to 4 in the game's order, or 0 for the base type's.
- `Size { get; init; } -> float` — Its size as a multiple of the base type's, above 0.
- `StartsOn { get; init; } -> bool` — Whether the filter has it on for a player who has not chosen yet.
- `Texture { get; init; } -> Guid` — Its picture: the id of a UI texture of the game or of a mod's content (`MarkerIconInfo.Texture` is one).

## MapMenu `0.2.33` — Kiln's menu at a right-click on the world map.
- `static Add(MapMenuEntry entry) -> MapMenuRegistration` — Adds a static entry for the calling mod.
- `static AddProvider(MapScope scope, Func<MapClick, IEnumerable<MapMenuEntry>?> entries) -> MapMenuRegistration` — Adds a provider for the calling mod: `entries` is called each time the menu opens on a spot in `scope`, with the...
- `static Close() -> void` — Closes Kiln's map menu if it is open.
- `static IsOpen { get; } -> bool` — Kiln's map menu is open now.
- `const MaxEntries = 128 -> int` — Not used since 0.2.0-dev.32.17: Kiln does not limit how many entries one menu shows.
- `const MaxEntriesPerMod = 32 -> int` — Not used since 0.2.0-dev.32.17: Kiln does not limit how many entries a mod shows in one menu.
- `const MaxRegistrationsPerMod = 64 -> int` — Not used since 0.2.0-dev.32.17: Kiln does not limit how many registrations a mod holds.
- `static ServerTrigger { get; } -> MapTrigger?` `0.2.45` — What the server this game is in set to open Kiln's map menu (`MapActions.SetMenuTrigger`), or null: it set none (or...

## MapMenuEntry `0.2.33` — One entry of Kiln's map menu.
- `MapMenuEntry(string Label, Action<MapClick>? OnSelect = null)`
- `Action { get; init; } -> string?` — A map action of the same mod to run on the server with the click when the entry is chosen (`MapActions.Handle`)...
- `Argument { get; init; } -> string?` — A string for `MapMenuEntry.Action` (`MapActionRequest.Argument`; at most 512 UTF-8 bytes).
- `Children { get; init; } -> IReadOnlyList<MapMenuEntry>?` — A submenu: choosing the entry opens these (its `MapMenuEntry.OnSelect` and `MapMenuEntry.Action` are not used).
- `Group { get; init; } -> string?` — The heading it is shown under (default: the mod's name).
- `Label { get; init; } -> string` — The text shown, any length (not empty unless `MapMenuEntry.LabelKey` is set); `MapMenuEntry.LabelKey` takes its...
- `LabelKey { get; init; } -> string?` — A key of the mod's locale files (`ModContext.Locale`): the text in the game's language is shown instead of...
- `OnResult { get; init; } -> Action<MapActionResult>?` — The action's answer (main thread).
- `OnSelect { get; init; } -> Action<MapClick>?` — Runs when the player chooses it, with the click (main thread).
- `Order { get; init; } -> int` — Its place within its group, smaller first (then the order entries were added).
- `Scope { get; init; } -> MapScope` — Where it applies (default anywhere).
- `State { get; init; } -> Func<MapClick, MapEntryState>?` — Asked when the menu opens (main thread): shown, hidden, or disabled with a reason.

## MapMenuRegistration `0.2.33` — A registration in Kiln's map menu (`MapMenu.Add`, `MapMenu.AddProvider`).
- `Dispose() -> void` — Removes it.
- `Ok { get; } -> bool` — It was added.
- `Reason { get; } -> string?` — Why not, or null.

## MapMenuTab `0.2.39` — A tab of the game's in-game menu (the tabbed screen the map is one tab of).
enum: None, Map, Journal, Crafting, Inventory, Character, Skills, Social, Other

## MapOffer `0.2.45` — An entry a server offers in its players' map menus (`MapActions.Offer`).
- `MapOffer(string Label)`
- `Argument { get; init; } -> string?` — The text the map action gets as `MapActionRequest.Argument` when this entry is chosen.
- `Children { get; init; } -> IReadOnlyList<MapOffer>?` — A submenu: choosing the offer opens these instead of running the action.
- `Group { get; init; } -> string?` — The heading it is shown under (default: the offering mod's name).
- `Label { get; init; } -> string` — The text shown.
- `LabelKey { get; init; } -> string?` — A key of the offering mod's locale files (`ModContext.Locale`).
- `Order { get; init; } -> int` — Its place among the entries of its heading, or of its submenu for a child: smaller first, then the order the offers...
- `Scope { get; init; } -> MapScope` — Where it applies (default anywhere).

## MapOperation `0.2.39` — A map control operation.
enum: Close, Open, SwitchTab, CenterOn, OpenMenu `0.2.63`, Select `1.0.0`, ClearSelection `1.0.0`

## MapPermission `0.2.33` — Who may run a map action: the check runs on the server before the handler, on the tick thread.
- `MapPermission(MapPermission original)`
- `static Admin { get; } -> MapPermission` — Server admins only (Kiln.Permissions: `Permissions.IsAdmin` of the player).
- `static AllOf(params MapPermission[] all) -> MapPermission` — Allowed when every one of `all` allows (the first refusal's reason).
- `static AnyOf(params MapPermission[] any) -> MapPermission` — Allowed when any one of `any` allows (else the first refusal's reason).
- `static AnyPlayer { get; } -> MapPermission` — Every player.
- `abstract Check(MapActionRequest request) -> string?` — Null when `request` may run, else the reason the player sees.
- `static Custom(Func<MapActionRequest, string?> check) -> MapPermission` — The mod's own check: `check` returns null to allow, else the reason.
- `static MarkerOwner(Func<MapActionRequest, EntityId?> ownerOf) -> MapPermission` — The owner of the marker the click was on: `ownerOf` says who owns it (the mod knows: a base's owner, its own...
- `static Node(string node) -> MapPermission` — Players who hold the permission node `node` (Kiln.Permissions; register it with `Permissions.Register`).

## MapPinSize `1.0.0` — The size of the player's own pins on this client's world map: the pins the player placed.
- `static Available { get; } -> bool` — `MapPinSize.SetScale` works here (capability `markers.map_pin_size`).
- `static Scale { get; } -> double` — The scale in force, of whichever mod set it: a multiple of the game's size.
- `static SetScale(double scale) -> IDisposable` — Sets this mod's size for the player's own pins, in place of one it set before, until the handle is disposed or the...
- `static UnavailableReason { get; } -> string` — Why the pins' size cannot be changed here ("" when it can).

## MapPlayerArrow `1.0.0` — One player arrow of the world map, where the game draws it.
- `MapPlayerArrow(WorldPosition Position, bool IsOwn, bool AtMarker, Vector2 MarkerOffset)`
- `AtMarker { get; init; } -> bool` — Not where the player is: the small arrow the game draws beside a marker the player is counted at.
- `IsOwn { get; init; } -> bool` — This player's.
- `MarkerOffset { get; init; } -> Vector2` — With `AtMarker`: how far beside the marker, in the game's UI units, y down; else 0.
- `Position { get; init; } -> WorldPosition` — Where it is, metres; beside a marker, the marker's place.

## MapPointer `1.0.0` — A marker a mod points at (`Map.PointAt`).
- `Dispose() -> void` — Takes the card away.
- `IsAlive { get; } -> bool` — `MapPointer.State` is not `MapPointerState.Ended`.
- `Marker { get; } -> MapMarkerPick` — The marker pointed at.
- `Reason { get; } -> string` — Why it ended ("the map is not open", "the map closed ..."), in plain words; "" while `MapPointer.IsAlive`.
- `State { get; } -> MapPointerState` — What it does now, read from kiln.map at the call.

## MapPointerState `1.0.0` — What a `MapPointer` does now.
enum: Ended, Waiting, Active

## MapRect `0.2.33` — A rectangle: `MapRect.X`, `MapRect.Y` its top-left corner.
- `MapRect()`
- `MapRect(float X, float Y, float Width, float Height)`
- `Bottom { get; } -> float` — The bottom edge.
- `Center { get; } -> Vector2` — The centre.
- `Contains(Vector2 point) -> bool` — `point` is inside (the right and bottom edges are outside).
- `Height { get; init; } -> float` — The height.
- `IsEmpty { get; } -> bool` — The rectangle has an area.
- `Right { get; } -> float` — The right edge.
- `Width { get; init; } -> float` — The width.
- `X { get; init; } -> float` — The left edge.
- `Y { get; init; } -> float` — The top edge.

## MapRelease `1.0.0` — The end of a press on the world map (`Map.Released`).
- `MapRelease(MapClick Click, MapReleaseCause Cause, WorldPosition? Position)`
- `Button { get; } -> MapButton` — The mouse button.
- `Cause { get; init; } -> MapReleaseCause` — Why it is over.
- `Click { get; init; } -> MapClick` — The click it ends, as `Map.Clicked` gave it.
- `Position { get; init; } -> WorldPosition?` — Where on the map the cursor was then (height 0), or null when it was not on the map, or when the player did not let...

## MapReleaseCause `1.0.0` — Why a press on the world map is over (`MapRelease`).
enum: LetGo, MapClosed, FocusLost

## MapScope `0.2.33` — Where a map menu entry applies: empty ground, any marker, the registering mod's own markers, another mod's markers, markers with an icon, or anywhere.
- `static AnyMarker { get; } -> MapScope` — Any marker, whoever's it is.
- `static Anywhere { get; } -> MapScope` — Anywhere on the map: empty ground and every marker.
- `static Ground { get; } -> MapScope` — Empty ground: no marker under the cursor.
- `Icon { get; } -> MarkerIcon` — The icon of `MapScope.MarkerIcon`.
- `IdPrefix { get; } -> string?` — The id prefix of `MapScope.OwnMarkers` and `MapScope.MarkersOf`, or null.
- `static MarkerIcon(MarkerIcon icon) -> MapScope` — Markers drawn with the map icon `icon` (any mod's).
- `static MarkersOf(string modId, string? idPrefix = null) -> MapScope` — The markers of the mod `modId`, optionally only those whose id starts with `idPrefix`.
- `Matches(MapClick click, string? modId) -> bool` — Whether a click at `click` is in this scope for the mod `modId` (the mod that registered it: "own" markers are its).
- `static OwnMarkers(string? idPrefix = null) -> MapScope` — The registering mod's own markers (set by it on this client, or sent by its server half), optionally only those...

## MapScreen `0.2.39` — A handle of one showing of the map (or of the in-game menu): the client session and Kiln's counter of screens.
- `MapScreen()`
- `MapScreen(ulong Session, ulong Generation)`
- `Generation { get; init; } -> ulong` — Kiln's number of that showing (0: none).
- `IsNone { get; } -> bool` — This is `MapScreen.None`.
- `static None { get; } -> MapScreen` — No screen: a control given it acts on whatever shows when Kiln acts.
- `Session { get; init; } -> ulong` — The client session it showed in.

## MapScreenKind `0.2.39` — How the game shows its world map.
enum: None, Standalone, MenuTab

## MapScreenMenu `1.0.0` — The menu the world map itself has open.
enum: None, MarkerList, Filters, Marker, PinEditor, Other

## MapSelection `1.0.0` — What the open world map has selected (`Map.Selection`).
- `MapSelection(MapMarkerEntry? Marker, MapScreenMenu Menu)`
- `Marker { get; init; } -> MapMarkerEntry?` — The selected marker or free place, or null with none.
- `Menu { get; init; } -> MapScreenMenu` — The map's menu that is open.

## MapState `0.2.39` — The map's screen state of the last UI frame: whether the map shows and how, the in-game menu's tab, the map's centre and zoom, and the screen's handle.
- `MapState(bool IsOpen, MapScreenKind Screen, MapMenuTab Tab, MapScreen Handle)`
- `CanZoom { get; init; } -> bool` — This game build's zoom steps are read here: `MapState.ZoomStep` while the map shows, and `Map.CenterOn` takes a zoom...
- `Center { get; init; } -> WorldPosition?` — The world position at the middle of the map (height 0), or null while it does not show.
- `Closing { get; init; } -> bool` — The map's menu is closing (Escape, its key, or `Map.Close`) and fades out.
- `Frame { get; init; } -> ulong` — The UI frame this is of (0: none yet).
- `Handle { get; init; } -> MapScreen` — The screen that shows (the map, else the in-game menu); `MapScreen.None` before the first UI frame.
- `InGame { get; init; } -> bool` — The game's InGame HUD shows (no screen over the game).
- `IsOpen { get; init; } -> bool` — The map shows.
- `Screen { get; init; } -> MapScreenKind` — How it shows.
- `Tab { get; init; } -> MapMenuTab` — The in-game menu's tab while the tabbed menu shows (also on another tab than the map), else `MapMenuTab.None`.
- `TabDisplayName { get; } -> string` — The menu's tab as words for players ("Map", "Journal", ...; "No menu" without one).
- `Zoom { get; init; } -> double?` — The map's zoom (the game's UI units per metre), or null while it does not show.
- `ZoomStep { get; init; } -> int?` — The map's zoom step: 0 is its widest view, `MapState.ZoomStepCount` - 1 its closest (Kiln orders the game's steps by...
- `ZoomStepCount { get; init; } -> int?` — How many zoom steps the map has (the game's zoom buttons step through them), or null as for `MapState.ZoomStep`.

## MapSupplyReason `0.2.49` — Why `MapLayer.Supply` deferred or refused.
enum: None, BadSize, BadStride, TooLarge, NotReady, OutOfMemory, LayerRemoved, BadKey, Stale, ShortBuffer, Busy

## MapSupplyResult `0.2.49` — `MapLayer.Supply`'s answer.
- `MapSupplyResult()`
- `MapSupplyResult(MapSupplyStatus Status, MapSupplyReason Reason)`
- `Accepted { get; } -> bool` — `MapSupplyResult.Status` is `MapSupplyStatus.Accepted`.
- `Reason { get; init; } -> MapSupplyReason` — Why it was deferred or refused (`MapSupplyReason.None` when accepted).
- `Status { get; init; } -> MapSupplyStatus` — Accepted, Deferred or Refused.

## MapSupplyStatus `0.2.49` — What `MapLayer.Supply` did.
enum: Accepted, Deferred, Refused

## MapTerrain `1.0.0` — The terrain heights the game's world map is drawn from, in metres, on a game client: the world's own ground as the game ships it (one height a metre), not caves...
- `static Available { get; } -> bool` — Whether the heights can be read here: a game client whose map data Kiln found in the expected form.
- `static HeightAt(double x, double z) -> float?` — The terrain height at world position (`x`, `z`) in metres, the scale of `WorldPosition.Y` (the launcher's admin map...
- `const MaxGridCells = 16777216 -> int` — The most heights one `MapTerrain.ReadHeights` returns (4096 x 4096).
- `static ReadHeights(MapWorldBounds area, int columns, int rows) -> float[]?` — The heights over `area` as a grid of `columns` x `rows` cells, row by row from the north-west (the order of an...
- `static UnavailableReason { get; } -> string` — Why `MapTerrain.Available` is false, in plain words; "" when it is true.
- `static World { get; } -> MapWorldBounds` — The world the heights cover: x (east) and z (north) from 0 to 10,240 m.

## MapTileResult `0.2.49` — What `MapLayerFrame.DrawTile` did with a tile.
enum: Drawn, Pending, Missing

## MapTrigger `0.2.33` — When the game's own map menu opens (`MapGameMenu.Rebind`), or Kiln's in a server's players' games (`MapActions.SetMenuTrigger`, since 0.2.0-dev.32.17): the right...
- `IsNever { get; } -> bool` — The game's map menu never opens from the mouse.
- `Matches(MapButton button, KeyMods mods) -> bool` — A press of `button` with `mods` is this trigger.
- `Mods { get; } -> KeyMods?` — The modifiers held with the right button, or null for `MapTrigger.Never`.
- `static Never { get; } -> MapTrigger` — Never: the game's map menu does not open from the mouse at all.
- `static RightClick { get; } -> MapTrigger` — A plain right-click (no Ctrl, Shift or Alt).
- `static RightClickWith(KeyMods mods) -> MapTrigger` — A right-click with exactly `mods` held (e.g. `KeyMods.Shift`).

## MapView `0.2.33` — The game's world map as one frame showed it on this client: where the world is on the screen, the part of it that shows, the zoom, and conversions between the game...
- `AgeMilliseconds { get; } -> long` — How old the view was when it was read, in milliseconds.
- `Center { get; } -> WorldPosition` — The world position at the middle of `MapView.Visible` (height 0).
- `ClientSize { get; } -> Vector2` — The game window's client size the pixels are of.
- `Frame { get; } -> ulong` — The game UI frame this view is of (it counts up while the game runs).
- `GameCursor { get; } -> WorldPosition?` — The world position under the game's own mouse cursor as the game kept it that frame, or null (a controller drives...
- `GameMarker { get; } -> MapGameMarker?` `0.2.40` — The game's own map marker under the game's mouse cursor in that frame (the one its hover card names), or null: no...
- `HasVisibleFrame { get; } -> bool` — `MapView.Visible` is the map's own frame (feature `map.view.clip`).
- `InMenuTab { get; } -> bool` — The map is the in-game menu's map tab (true) or the map screen M opens (false).
- `IsOnMap(Vector2 pixel) -> bool` — `pixel` shows the map: inside `MapView.Visible` and inside the world.
- `IsVisible(WorldPosition world) -> bool` — `world` shows on the map now (inside `MapView.Visible`).
- `MetresPerPixel { get; } -> double` — Metres per client pixel at this zoom.
- `MetresToPixels(double metres) -> float` — The distance on the screen, in client pixels, of `metres` on the map at this zoom.
- `PixelsPerMetre { get; } -> double` — Client pixels per metre at this zoom.
- `Screen { get; } -> MapScreen` `0.2.39` — The map's screen this view is of: a handle that `Map.Close` and the other map controls check, so they do nothing...
- `ScreenToWorld(Vector2 pixel) -> WorldPosition` — The world position under `pixel` (client pixels), anywhere on the plane, also off the map (height 0).
- `TryScreenToWorld(Vector2 pixel, out WorldPosition world) -> bool` — The world position under `pixel` when it is on the map: inside `MapView.Visible` and inside the world.
- `Visible { get; } -> MapRect` — Where the map shows, client pixels (the map's frame; the whole `MapView.WorldRect` where the game build gave Kiln no...
- `WorldDepth { get; } -> double` — Metres the map covers from south to north (z).
- `WorldRect { get; } -> MapRect` — The whole world on the screen, client pixels: its left edge is x 0 and its right edge `MapView.WorldWidth`; its...
- `WorldToScreen(WorldPosition world) -> Vector2` — The client pixel where `world` is on the map (its height is ignored).
- `WorldWidth { get; } -> double` — Metres the map covers from west to east (x).
- `Zoom { get; } -> double` — The game's zoom: its UI units per metre (larger is closer).

## MapWorldBounds `0.2.49` — An axis-aligned rectangle of the world in metres: x grows east, z grows north (the numbers of `WorldPosition` and `MapView`).
- `MapWorldBounds()`
- `MapWorldBounds(double MinX, double MinZ, double MaxX, double MaxZ)`
- `Depth { get; } -> double` — North to south, metres.
- `Intersects(MapWorldBounds other) -> bool` — The two rectangles overlap (edges that only touch do not).
- `IsValid { get; } -> bool` — All four edges are finite and the rectangle has an area.
- `MaxX { get; init; } -> double` — The east edge.
- `MaxZ { get; init; } -> double` — The north edge.
- `MinX { get; init; } -> double` — The west edge.
- `MinZ { get; init; } -> double` — The south edge.
- `Width { get; } -> double` — East to west, metres.

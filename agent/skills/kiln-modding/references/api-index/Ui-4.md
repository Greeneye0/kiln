# Ui (Kiln.Ui): part 4 of 6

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
- `const PanelCapability = "ui.inventory.panels" -> string` — The capability row of `Inventory.AddPanel` (where the slots are drawn, the chest's entity).
- `static Screen { get; } -> InventoryScreen?` — The game's backpack or chest screen open now, or null (any thread).
- `static ScreenChanged -> Action<InventoryScreen?, InventoryScreen?>?` — (previous, current) on the game's UI thread right after the UI frame in which a backpack or chest screen opened...
- `static Selected { get; } -> VisibleSlot?` `0.2.14` — The slot the game's own selection is on in its latest UI frame, on a screen with a pointer (the backpack and...
- `const TintCapability = "ui.slots.tint" -> string` `0.2.17` — Native background colour rules for the game's own inventory slots.
- `static TintWhen(Func<UiItemView, Color?> rule, ItemId item = default(ItemId)) -> IDisposable` `0.2.17` — Changes the game's own slot background, not an overlay mark.
- `static Unmark(EntityId item) -> void` — Removes your mod's mark from the item's slots (see `Inventory.Mark`).

## Ui.Menus — Entries in the game's own menus (Forge: adding buttons in ScreenEvent.Init): `Ui.Menus.Add`.
- `static Add(MenuLocation where, UiText text, Action onClick, int order = 0) -> MenuEntry?` — Adds an entry to the main menu or the pause menu.
- `static AddToBoth(UiText text, Action onClick, int order = 0) -> (MenuEntry? Main, MenuEntry? Pause)` — Adds the same entry to the main menu and the pause menu.
- `static Available { get; } -> bool` — The game-menu entries work on this build (features ui.main_menu / ui.system_menu).
- `static KilnEntryVisible { get; set; } -> bool` — Kiln's own "Mods" entry (both menus; opens the Kiln menu).

## Ui.PlayerBars `0.2.56` — The local player's own HUD bars: each bar's rectangle as the game laid it out this frame (canvas units and window pixels), whether the game drew it, its value and...
- `static Available { get; } -> bool` — True on a game client whose bar hooks resolved and installed (`PlayerBars.Capability`).
- `const Capability = "ui.player_bars" -> string` — The capability row of the anchors and tick spacing: `ui.player_bars`.
- `static ClearTickSpacing(PlayerBar bar) -> void` — Drops your mod's tick spacing for `bar`: another mod's, or the game's own, applies.
- `static CopyAll(Span<PlayerBarAnchor> destination) -> ulong` — Copies the four bars into `destination`, indexed by `PlayerBar` (as many as fit), and returns the UI frame they are...
- `const CueCapability = "ui.focus_full_cue" -> string` — The capability row of `PlayerBars.PlayFocusFullCue`: `ui.focus_full_cue`.
- `static Frame { get; } -> ulong` — The latest completed UI frame the service saw (0 before the first).
- `static GetTickSpacing(PlayerBar bar) -> float?` — The tick spacing a mod set for `bar` (the one that applies), or null when the game's own applies...
- `static PlayFocusFullCue() -> void` — Plays the HUD's own focus-full cue: queues the HUD event the game posts when focus reaches its max, so the focus bar...
- `static SetTickSpacing(PlayerBar bar, float spacing) -> void` — Draws the game's own tick marks across `bar` at every multiple of `spacing` (in the bar's value units; 0 = no ticks...
- `static TryGet(PlayerBar bar, out PlayerBarAnchor anchor) -> bool` — Reads one bar's latest anchor without allocating.
- `static UnavailableReason { get; } -> string` — Plain-word reason why `PlayerBars.Available` is false; empty when available.

## Ui.Screens — The game's screens (client): `Ui.Screens.Current`, `Ui.Screens.Changed`.
- `static Available { get; } -> bool` — The game-UI integration runs on this build (feature ui.screens).
- `static Changed -> Action<GameScreen, GameScreen>?` — (previous, current) on the game's UI thread right after the UI frame in which the screen changed, in the main menu too.
- `static Current { get; } -> GameScreen` — The screen kiln.ui reads from the game's UI (any thread).
- `static UiTick -> Action<GameScreen>?` — Every game UI frame on the game's UI thread (menus included).

## Ui.ShieldBars `0.2.56` — Shields (absorbs, temporary health) drawn on health bars: a segment of the shield's own colour right after the current health, proportional to the remaining pool.
- `static Available { get; } -> bool` — True on a game client that draws shields on the local player's own HUD health bar (the bar's fields are measured on...
- `static Clear(EntityId entity) -> void` — Takes your mod's shield off `entity` (others' stay).
- `static ClearAll() -> void` — Takes every shield your mod set off.
- `static readonly DefaultColor -> Color` — The shield colour when none is given: a pale ice blue (#AADCFF).
- `static Get(EntityId entity) -> int` — The shield `entity` shows on this side, in health points (every mod's and status's, and on a joined client its...
- `const MaxEntities = 4096 -> int` — Entities with a shield a server sends and a joined client keeps at most.
- `static OverheadAvailable { get; } -> bool` — True on a game client that draws shields on over-head health bars (other players, creatures; capability...
- `static Set(EntityId entity, int amount, Color? color = null) -> void` — Shows a shield of `amount` health points on `entity`'s health bars, in `color` (null: `ShieldBars.DefaultColor`); 0...
- `static TryGet(EntityId entity, out int amount, out Color color) -> bool` — The shield `entity` shows on this side and its colour; false for none.
- `static UnavailableReason { get; } -> string` — Plain-word reason why `ShieldBars.Available` is false; empty when it is true.

## Ui.Themes `0.2.8` — Themes for mods' own windows, and the ones mods offer the player (docs/kiln/ui.md "Looks and themes").
- `static Define(string name, UiThemeSpec spec) -> UiTheme` — Defines (or, for a name this mod defined before, changes in place) a theme: the base look's palette with the spec's...
- `static Offered { get; } -> IReadOnlyList<UiTheme>` — The themes mods offer to the player now (Kiln's Look setting lists them).
- `static Player { get; } -> UiPlayerLook` — The player's look setting (kiln.json `ui`).

## Ui.Tooltip `0.2.12` — Lines and stat numbers inside the game's own item detail view, on this client.
- `static AddInstanceLines(ItemId item, UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) -> UiValueRegistration` `0.2.54` — Adds lines as `Tooltip.AddLines` does, to a provider that reads the exact item it is drawn for...
- `static AddInstanceLines(UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) -> UiValueRegistration` `0.2.54` — Adds lines for every item to a provider that reads the exact item.
- `static AddInstanceValues(ItemId item, UiTooltipValuesProvider provider) -> UiValueRegistration` `0.2.54` — Multiplies the stat numbers as `Tooltip.AddValues` does, for a provider that reads the exact item it is drawn for...
- `static AddInstanceValues(UiTooltipValuesProvider provider) -> UiValueRegistration` `0.2.54` — Multiplies the stat numbers of every item for a provider that reads the exact item.
- `static AddLines(ItemId item, UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) -> UiValueRegistration` — Adds lines for `item` (default: every item) to the game's item detail view, at `place`, and to Kiln's "Item details"...
- `static AddLines(UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) -> UiValueRegistration` — Adds lines for every item.
- `static AddValues(ItemId item, UiTooltipValuesProvider provider) -> UiValueRegistration` — Multiplies the power and armour of `item` (default: every item) by the provider's factor where the game's item...
- `static AddValues(UiTooltipValuesProvider provider) -> UiValueRegistration` — Multiplies the stat numbers of every item.
- `static InGame { get; } -> bool` — True while lines are drawn into the game's item detail view (false: they show in Kiln's "Item details" window only...
- `const LinesCapability = "ui.tooltip.lines" -> string` — The row of drawing lines into the game's item detail view.
- `static Providers { get; } -> IReadOnlyList<UiTooltipProviderInfo>` `1.0.0` — Every provider `Tooltip` holds now, every mod's and Kiln's: the lines (`Tooltip.AddLines`...
- `static ProvidersOf(ItemId item) -> IReadOnlyList<UiTooltipProviderInfo>` `1.0.0` — The providers `Tooltip` holds now for `item` as they were added (`ItemId` 0: the every-item ones), lines and stat...
- `const ValuesCapability = "ui.tooltip.values" -> string` — The row of `Tooltip.AddValues`.

## Ui.Values `0.2.3` — Values in the game's own UI: replace what the game draws for an item's detail number and bar, a slot's bar, the held item's indicator and the local player's HUD pairs.
- `static CloseTooltipDetails() -> void` — Closes the details window.
- `const DetailCapability = "ui.values.detail" -> string` — The capability rows.
- `static GemForgeCandidates() -> GemForgeCandidatesResult` `0.2.5` — Copies the latest completed GEMS grid snapshot.
- `const GemForgeCandidatesCapability = "ui.gemforge.inspect" -> string` `0.2.5` — The read-only Gem Forge snapshot capability.
- `static HeldBar(UiBarProvider provider) -> UiValueRegistration` — Replaces the held item's indicator pair (raw fuel units; Max above 0).
- `const HeldCapability = "ui.values.held" -> string` — The capability rows.
- `static Hud(HudValue vital, UiBarProvider provider) -> UiValueRegistration` — Replaces one of the local player's HUD pairs (Current/Max in the vital's units; Max above 0).
- `const HudCapability = "ui.values.hud" -> string` — The capability rows.
- `static InstanceItemBar(ItemId item, UiBarProvider provider) -> UiValueRegistration` `0.2.54` — Replaces the number and bar of `item`'s detail view as `Values.ItemBar` does, for a provider that reads the exact...
- `static ItemBar(ItemId item, UiBarProvider provider) -> UiValueRegistration` — Replaces the number and bar of `item`'s detail view (`ItemId` 0: every item).
- `static ItemDetail(EntityId entity, ItemId item = default(ItemId), int? level = null, ItemRarity? rarity = null) -> UiItemDetailResult` `0.2.14` — Starts capture on first use and reads a completed panel for this CLIENT presentation entity (for example...
- `static ItemDetail(ItemId item, int? level = null, ItemRarity? rarity = null) -> UiItemDetailResult` `0.2.14` — Reads the most recently inspected matching variant in this client session, optionally constrained by level and rarity.
- `const ItemDetailCapability = "ui.item_detail" -> string` `0.2.14` — Passive capture of the game's item-detail text and computed numbers, not on-demand computation or drawing.
- `static OpenTooltipDetails() -> UiTooltipOpenResult` — Opens the details window on the last inspected item's lines (a frozen snapshot, refreshed only by its Refresh button).
- `static Providers { get; } -> IReadOnlyList<UiValueProviderInfo>` `1.0.0` — Every value provider held now, every mod's and Kiln's: the bars (`Values.ItemBar`, `Values.InstanceItemBar`...
- `static ProvidersOf(UiValueKind kind, ItemId item = default(ItemId)) -> IReadOnlyList<UiValueProviderInfo>` `1.0.0` — The value providers held now for `kind` and `item` as they were registered (`ItemId` 0: the every-item ones; the...
- `static SlotBar(ItemId item, UiBarProvider provider) -> UiValueRegistration` — Replaces the bar on `item`'s inventory slots (0: every item).
- `const SlotCapability = "ui.values.slot" -> string` — The capability rows.
- `static Slots() -> VisibleSlotsResult` — The slots of the latest completed UI frame (a copy).
- `const SlotsCapability = "ui.slots.inspect" -> string` — The capability row of `Values.Slots` and `Values.SubscribeSlots`.
- `static SubscribeGemForgeCandidates(Action<GemForgeCandidatesResult> onFrame) -> UiValueRegistration` `0.2.5` — Calls onFrame after each UI frame on the client's main thread, including unavailable frames.
- `static SubscribeSlots(Action<VisibleSlotsResult> onFrame) -> UiValueRegistration` — Calls `onFrame` once per completed UI frame, on the game client's main thread right after the frame.
- `const TooltipCapability = "ui.values.tooltip_lines" -> string` — The capability row of the tooltip lines and the details window.
- `static TooltipLines(ItemId item, UiTooltipProvider provider) -> UiValueRegistration` — Adds lines for `item` (0: every item) to Kiln's "Item details" window.

## Ui.World `0.2.13` — The game's world as this player's client draws it: outlines on entities with the game's own highlight (`World.Outline`).
- `static ClearOutlines() -> void` — Takes every outline of your mod away (their handles end with `OutlineReason.Removed`).
- `static DefaultOutlineColor { get; } -> Color` — The colour of an outline whose options name none: gold, (255, 196, 64).
- `const MeshSilhouetteCapability = "ui.world_outline.mesh" -> string` `0.2.41` — The capability row of `SilhouetteShape.Mesh` silhouettes (and of `SilhouetteShape.Auto`'s model shape): a sigdb...
- `static MeshSilhouettesAvailable { get; } -> bool` `0.2.41` — Kiln draws through-walls silhouettes in the model's shape in this process: the row `World.MeshSilhouetteCapability`...
- `static Outline(EntityId entity, OutlineOptions? options = null) -> WorldOutline` — Outlines `entity`'s model with the game's own highlight, in this player's game, until you dispose the handle, your...
- `const OutlineCapability = "ui.world_outline" -> string` — The capability row of `World.Outline`: a sigdb feature of the game client (kiln.render's palette hooks); kiln.render...
- `static OutlinesAvailable { get; } -> bool` — Outlines work in this process: the row `World.OutlineCapability` is on and kiln.render has its outline functions (v2).
- `static ThroughWallsAvailable { get; } -> bool` `0.2.14` — Kiln draws through-walls silhouettes in this process: the row `World.ThroughWallsCapability` is on.
- `const ThroughWallsCapability = "ui.world_outline.through_walls" -> string` `0.2.14` — The capability row of `OutlineOptions.ThroughWalls`: `World.OutlineCapability` on, kiln.render v3 (the entity's...

## UiArt `1.0.0` — Kiln's names for the game's UI art (`UiGameLook.Art`); `UiGameLook.ArtAt` takes any other field of the game's UI configuration.
enum: FrameFull, Frame, FrameSimple, FrameMinimal, PanelShape, PanelShapeFull, PanelPattern, Button, ButtonGlow, ButtonOrnament, ButtonDestructive, ButtonPlain, ButtonPlainGlow, ButtonPlainDestructive, ToggleOn, ToggleOff, ToggleGlow, SliderKnob, SliderLine, ScrollThumb, ScrollTrack, TabGlow, TabBand, RowBand, GradientRight, GradientBottom, InnerGlow, GlowSmall, GlowLarge, Separator, SeparatorLeft, Hairline, HairlineVertical, RoundedBox, RoundedOutline, Circle, CircleOutline, Diamond, Triangle, SoftGlow, Slot, SlotOutline, Card, CardOutline, Headline, ProgressTrack, ProgressBar, HoldRing, HoldFill, Attention

## UiArtState `1.0.0` — Where a piece of the game's art is (`UiGameArt.State`).
enum: Missing, Loading, Ready, Failed

## UiBarEdit `0.2.3` — What a provider changes; a null field keeps the value.
- `UiBarEdit(float? Fraction = null, uint? Current = null, uint? Max = null, UiLabelEdit? Label = null)`
- `Current { get; init; } -> uint?` — The current number; null keeps it.
- `Fraction { get; init; } -> float?` — The bar's fill, 0 to 1; null keeps it.
- `Label { get; init; } -> UiLabelEdit?` — What to do with the label (detail bars only); null keeps it.
- `Max { get; init; } -> uint?` — The maximum number; null keeps it.
- `static readonly None -> UiBarEdit` — Changes nothing.

## UiBarProvider `0.2.3` — A value provider.
- `Invoke(in UiValueContext context, in UiItemView item, UiBarValue accumulated) -> UiProviderDecision`

## UiBarValue `0.2.3` — A value as the game would draw it after the earlier providers.
- `UiBarValue(float Fraction, uint Current, uint Max, UiText? LabelOverride)`
- `Current { get; init; } -> uint` — The current number, in the units of the kind (`UiValueKind`).
- `Fraction { get; init; } -> float` — How full the bar is, 0 to 1.
- `LabelOverride { get; init; } -> UiText?` — The label.
- `Max { get; init; } -> uint` — The maximum number, in the units of the kind.

## UiBody `1.0.0` — An inspector's scrolling body (`UiKit.BeginBody`): its text column from `UiBody.X0` to `UiBody.X1` and where its first line goes (`UiBody.Top`, scrolled), in screen...
- `UiBody()`
- `UiBody(float X0, float X1, float Top)`
- `Top { get; init; } -> float` — The first line's top, the scroll included: lay the body out down from here.
- `Width { get; } -> float` — The text column's width in pixels.
- `X0 { get; init; } -> float` — The text column's left edge.
- `X1 { get; init; } -> float` — The text column's right edge (the rail is right of it).

## UiButtonKind `1.0.0` — Which stone a button is (`UiDraw.ActionButton`).
enum: Primary, Secondary, Destructive, DestructivePlain

## UiCardContent `1.0.0` — A card's content (`UiDraw.Card`): an image, a small capitals caption over a title, a second line.
- `Caption { get; init; } -> string?` — The small capitals caption ("WORLD"); null or empty: none.
- `Height { get; init; } -> float` — The card's height in UI units; 0: it fits its content.
- `Image { get; init; } -> UiImage?` — The picture (`Ui.LoadImage`, an item's icon); null: none.
- `Subtitle { get; init; } -> string?` — The second line; null or empty: none.
- `Title { get; init; } -> string?` — The title.

## UiCharacterPreview `0.2.35` — A disposable character preview for Kiln UI/render callbacks, bound to the current client session and local player.
- `Detail { get; } -> string` — A non-null diagnostic; empty when nothing is wrong.
- `DisplayName { get; } -> string` `0.2.61` — A nonempty label for the chosen subject.
- `Dispose() -> void` — Ends the handle immediately; backend resources retire only when their last use completes.
- `Frame { get; } -> ulong` — The last completed backend frame; 0 before a frame exists.
- `Height { get; } -> int` — The latest requested height in pixels, 1..4096.
- `Reason { get; } -> uint` — Native reason code (0 none, 1 no backend, 2 released, 3 binding changed, 4 the mod has unloaded, 5 backend failed).
- `Resize(int width, int height) -> void` — Queues a size (each dimension 1..4096).
- `Rotation { get; set; } -> float` `0.2.51` — The character's yaw rotation in radians (0 = default front-facing view).
- `Session { get; } -> ulong` — The client session this preview was created in; never rebinds.
- `State { get; } -> UiCharacterPreviewState` — The current state, also after disposal.
- `Subject { get; } -> EntityId?` `0.2.63` — The requested client entity, or null for a local preview.
- `Width { get; } -> int` — The latest requested width in pixels, 1..4096.

## UiCharacterPreviewState `0.2.35` — A character preview's state.
enum: Waiting, Ready, Ended, Failed, Unavailable

## UiChildFlags — Flags of `UiDraw.BeginChild`.
enum: None, Border, Padding, AutoHeight, FrameStyle, NavFlattened

## UiColorSlot — A colour of the current look (`UiDraw.PushColor`).
enum: Text, TextDisabled, WindowBg, ChildBg, Border, FrameBg, FrameBgHovered, FrameBgActive, Button, ButtonHovered, ButtonActive, Header, HeaderHovered, HeaderActive, Separator, ScrollbarBg, ScrollbarGrab, NavCursor, CheckMark, SliderGrab, TitleBg `0.2.8`, TitleBgActive `0.2.8`, PopupBg `0.2.8`, Tab `0.2.8`, TabHovered `0.2.8`, TabSelected `0.2.8`, TableHeaderBg `0.2.8`, TextSelectedBg `0.2.8`

## UiColumnSizing `0.2.60` — How a `UiTableColumn` takes its width.
enum: Stretch, Fixed

## UiCursor — Where the next widget goes (`UiDraw.Cursor`).
- `UiCursor()`
- `UiCursor(float X, float Y, float ScreenX, float ScreenY, float AvailWidth, float AvailHeight, float WindowX, float WindowY, float WindowWidth, float WindowHeight, float FontSize, float LineHeight, float ScrollY, float ScrollMaxY)`
- `AvailHeight { get; init; } -> float` — The height left in the current window or child region, from the cursor.
- `AvailWidth { get; init; } -> float` — The width left in the current window or child region, from the cursor.
- `FontSize { get; init; } -> float` — The current font size in pixels, the UI scale applied.
- `LineHeight { get; init; } -> float` — The height of one text line plus the item spacing, in pixels.
- `ScreenX { get; init; } -> float` — The same position's x in screen pixels.
- `ScreenY { get; init; } -> float` — The same position's y in screen pixels.
- `ScrollMaxY { get; init; } -> float` — The largest vertical scroll position.
- `ScrollY { get; init; } -> float` — The vertical scroll position.
- `WindowHeight { get; init; } -> float` — The current window's (or child region's) height in pixels.
- `WindowWidth { get; init; } -> float` — The current window's (or child region's) width in pixels.
- `WindowX { get; init; } -> float` — The current window's (or child region's) left edge in screen pixels.
- `WindowY { get; init; } -> float` — The current window's (or child region's) top edge in screen pixels.
- `X { get; init; } -> float` — Where the next widget goes, x, window-local (scrolling included).
- `Y { get; init; } -> float` — Where the next widget goes, y, window-local (scrolling included).

## UiDockChange `0.2.23` — A window's dock changed (`UiWindow.DockChanged`).
- `ByPlayer { get; } -> bool` — The player did it: dragged it away with Shift held (undocked), or dropped it beside its old target (docked again).
- `DockedTo { get; } -> UiWindowHandle?` — The window it is docked to now; null: it is no longer docked.
- `Offset { get; } -> float` — The offset along the shared edge, pixels at UI scale 1 (for an undock: the one it had).
- `Side { get; } -> DockSide` — The side of the dock (for an undock: the side it had).

## UiDraw — Immediate-mode drawing inside a Kiln window or a frame handler (a small wrapper over Dear ImGui).
- `ActionButton(string label, UiButtonKind kind = UiButtonKind.Primary, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A button in the game's look: the gold-trimmed stone for the main action (`UiButtonKind.Primary`), the plain stone...
- `BeginChild(string id, float width = 0, float height = 0) -> bool` — A scrolling region (call `UiDraw.EndChild` always).
- `BeginChild(string id, float width, float height, UiChildFlags flags, UiWindowFlags windowFlags = UiWindowFlags.None) -> bool` — A child region (call `UiDraw.EndChild` always).
- `BeginControlledTab(string label, bool select) -> bool` `0.2.17` — A tab of a tab bar (`UiDraw.BeginTabBar`) that code can select: with `select` it becomes the selected tab (from this...
- `BeginGamePanel(string id, UiPanelStyle style, float width = 0, float height = 0) -> bool` `1.0.0` — A panel in the game's look (a child region: `style`'s surface, pattern and frame), `width` x `height` UI units (0...
- `BeginTab(string label) -> bool` — A tab of the tab bar; true while it is the selected one (then draw its contents and call `UiDraw.EndTab`).
- `BeginTabBar(string id) -> bool` — Starts a tab bar; true when it is shown (then add tabs with `UiDraw.BeginTab` and end it with `UiDraw.EndTabBar`).
- `BeginTable(string id, params string[] columns) -> bool` — A table; returns false when hidden (then skip the rows).
- `BeginTableWith(string id, UiTableOptions? options, params UiTableColumn[] columns) -> bool` `0.2.60` — `UiDraw.BeginTableWith` with `options` (null: the defaults), for a table without Kiln's header row...
- `BeginTableWith(string id, params UiTableColumn[] columns) -> bool` `0.2.60` — A table with described columns; returns false when hidden (then skip the rows).
- `Button(string label, float width = 0, float height = 0) -> bool` — A button; true on the frame it is clicked.
- `ButtonHeld(UiMouseButton button = UiMouseButton.Left) -> bool` `0.2.13` — `button` is held down now (pressed in an earlier frame or this one, not yet released), wherever the pointer is.
- `Capturing { get; } -> bool` — Kiln captures mouse and keyboard right now.
- `Card(string id, in UiCardContent card, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A card (an image, a small capitals caption over a title, a second line).
- `CellAlign(TextAlign align, float width) -> void` `0.2.60` — Moves the cursor so the next widget, `width` pixels wide, sits at the left, centre or right of the space left on the...
- `CharacterPreview(UiCharacterPreview preview, float width = 0, float height = 0) -> void` `0.2.35` — Draws a character preview through its kiln.ui image, or nothing before a frame exists.
- `Checkbox(string label, ref bool value) -> bool` — A check box; true on the frame `value` was toggled.
- `CheckOption(string label, ref bool value, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A check box in the game's look with `label` after it.
- `CloseScreen() -> void` — Closes the `UiScreen` being drawn (inside its draw callback).
- `CollapsingHeader(string label, bool defaultOpen = false) -> bool` — A header that folds what follows it; true while it is open.
- `ColorPicker(string id, ref Color color, ReadOnlySpan<Color> swatches = default(ReadOnlySpan<Color>), float size = 0) -> bool` `0.2.54` — A colour picker: a square to pick saturation (left to right) and brightness (top to bottom), a bar beside it to pick...
- `Combo(string label, ref int index, IReadOnlyList<string> items) -> bool` — A drop-down list; true when `index` changed.
- `CurrentScreen { get; } -> UiScreen?` — The `UiScreen` being drawn, if any.
- `Cursor { get; } -> UiCursor` — Where the next widget goes and the space left.
- `DefaultFocus() -> void` — The widget drawn last gets the gamepad / keyboard focus when its window appears.
- `DeltaSeconds { get; } -> float` — Seconds since the previous overlay frame.
- `DragSource(string kind, string payload, string? preview = null) -> bool` `0.2.13` — Makes the widget drawn last a drag source (Dear ImGui's drag and drop): press it and move, and while the button is...
- `DrawRect(UiLayer layer, float x0, float y0, float x1, float y1, Color color, float rounding = 0, float thickness = 0) -> void` — A rectangle on `layer` (screen pixels).
- `DrawRect(float x0, float y0, float x1, float y1, Color color, float rounding = 0, bool filled = true) -> void` — A rectangle between two corners in screen pixels, over everything: filled, or only its outline.
- `DrawText(UiLayer layer, float x, float y, string text, Color color, float size = 0, float wrap = 0) -> void` — Text on `layer` at (x, y) screen pixels; size 0 = the current font size; wrap > 0 wraps at that width.
- `DrawText(float x, float y, string text, Color? color = null, float size = 0) -> void` — Text at (`x`, `y`) screen pixels, over everything.
- `Dropdown(string label, ref int index, IReadOnlyList<string> choices, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A drop-down in the game's look: the chosen one of `choices` in a sunken box with a chevron; a click, A or Enter...
- `DropTarget(string kind) -> string?` `0.2.13` — Makes the widget drawn last a drop target for payloads of `kind` (Dear ImGui's drag and drop): the payload's text on...
- `EndChild() -> void` — Ends a child region begun with `BeginChild`; call it whether or not the region was shown.
- `EndGamePanel() -> void` `1.0.0` — Ends a panel `UiDraw.BeginGamePanel` returned true for.
- `EndTab() -> void` — Ends a tab that `UiDraw.BeginTab` returned true for.
- `EndTabBar() -> void` — Ends a tab bar that `UiDraw.BeginTabBar` returned true for.
- `EndTable() -> void` — Ends a table that `UiDraw.BeginTable` or `UiDraw.BeginTableWith` returned true for.
- `FocusKeyboardHere(int offset = 0) -> void` — The keyboard goes to the next widget (a text field: type into it at once).
- `FocusRing(float x0, float y0, float x1, float y1) -> void` `1.0.0` — The focus outline (gold, outside the rectangle) around (`x0`, `y0`)-(`x1`, `y1`) screen pixels, for rows a page...
- `Font(UiFont font) -> UiDraw.FontChoice` — Text drawn inside the scope uses `font` at the current size: `using (ui.Font(UiFont.GameBold)) ui.Text("MODS");`.
- `FontSize(float size) -> UiDraw.FontScope` — Text drawn inside the scope uses `size` pixels at UI scale 1 (the scale applies on top)...
- `FrameNumber { get; } -> ulong` — Overlay frames since start.
- `HasBlockWidgets { get; } -> bool` `0.2.17` — Whether this Kiln has the calls below (kiln.ui.blocks); without it they fall back to the plain ones and a tab or...
- `HasLayout { get; } -> bool` — This kiln.ui has the layout calls in this file (version 3).
- `Height { get; } -> float` — Screen height in pixels (`UiDraw.Width` is the width).
- `HeldMods { get; } -> KeyMods` — The modifier keys held now: Ctrl, Shift and Alt as Dear ImGui's io has them this frame (`KeyCtrl`, `KeyShift`...
- `HintBar(IReadOnlyList<UiHint> hints) -> int` `1.0.0` — A row of hints (the shell's footer, a dialog's foot), each the last-used device's key caps or controller glyph and...
- `Id(string id) -> UiDraw.IdScope` — Scopes widget ids (needed when the same label appears twice).
- `Image(UiImage image, float width = 0, float height = 0) -> void` — Draws an image (`Ui.LoadImage`, or an item's icon from `Ui.ItemImage`); 0 = its own size (scaled by `UiDraw.Scale`).
- `ImageButton(string id, UiImage image, float width = 0, float height = 0) -> bool` — An image as a button; true when clicked.
- `ImageButtonTrimmed(string id, UiImage image, float width, float height) -> bool` `0.2.8` — An image as a button, like `UiDraw.ImageButton`, showing only its art, fitted inside the image's box (see...
- `ImagePart(UiImage image, float width, float height, float u0, float v0, float u1, float v1) -> void` `0.2.8` — Draws part of an image (since 0.2.0-dev.29.16): the rectangle (`u0`, `v0`) to (`u1`, `v1`) in texture coordinates...
- `ImageTrimmed(UiImage image, float width, float height) -> void` `0.2.8` — Draws only an image's art (since 0.2.0-dev.29.16), otherwise like `UiDraw.Image`: the transparent margin around it...
- `InfoLine(string text, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — The design's tooltip surface with `text` drawn in the layout at the cursor (an inspector line beside a form), not as...
- `InfoTip(string text, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — The design's tooltip (the pop-up surface with a gold-brown edge and a tail) with `text`, over the widget drawn last...
- `InputMultiline(string label, ref string value, int maxBytes = 4096, float width = -1, float height = 0) -> bool` — A multi-line text field (at most `maxBytes` UTF-8 bytes).
- `InputText(string label, ref string value, int maxBytes = 256) -> bool` — A one-line text field editing `value` (at most `maxBytes` UTF-8 bytes).
- `ItemActive { get; } -> bool` `0.2.67` — The widget drawn last is in use right now: a button held down (by the mouse, or Space / A / Cross while it has the...
- `ItemClicked(UiMouseButton button = UiMouseButton.Left) -> bool` — True on the frame `button` went down over the widget drawn last: `if (ui.Button("Item"))` answers a left click...
- `ItemHovered { get; } -> bool` — The mouse is over the widget drawn last.
- `ItemIcon(ItemId item, float size = 0) -> void` `0.2.7` — Draws the game's own icon of `item` (since 0.2.0-dev.29.15), `size` pixels square (0: 64 times `UiDraw.Scale`), as...
- `ItemIconAsShown(ItemId item, float size = 0) -> void` `0.2.34` — Draws the icon the game shows for `item` (since 0.2.0-dev.32.1): `UiDraw.ItemIcon` of `Items.ShownAs`.
- `ItemIconTrimmed(ItemId item, float size) -> void` `0.2.8` — Draws the game's own icon of `item` like `UiDraw.ItemIcon`, but only its art (since 0.2.0-dev.29.16): the game's...
- `ItemIconTrimmedAsShown(ItemId item, float size) -> void` `0.2.34` — `UiDraw.ItemIconTrimmed` of the item the game shows for `item` (`Items.ShownAs`; since 0.2.0-dev.32.1), as...
- `ItemSlotTile(string id, UiImage? icon, Color? rarity = null, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — The game's item slot with `icon` in it (an item's icon from `Ui.ItemImage`, or an image; null: empty), its shape and...
- `KeyHint(UiHintAction action, string label) -> bool` `1.0.0` — One key cap or controller glyph for `action` (the device the player used last: see `UiWidgets.Input`) and `label`...
- `KeyPressed(KeyBinding binding) -> bool` `1.0.0` — True once for every press of `binding`'s key since the last call (`KeyBinding.TakePresses`): a window key...
- `KeyPressed(UiKey key, bool repeat = false, bool claim = false) -> bool` — `key` went down this frame (only while Kiln has the input).
- `LastItem { get; } -> UiItem` — The rectangle and state of the widget drawn last.
- `LastItemState { get; } -> UiItemState` `0.2.17` — The edit state of the widget drawn last; `UiItemState.None` on a Kiln without kiln.ui.blocks.
- `LastWidget { get; } -> UiWidgetState` `1.0.0` — The game-look widget drawn last (after a `UiScrollList`: the list): what it did this frame...
- `ListCaption(string caption, string? trailing = null) -> void` `1.0.0` — A section caption: inside a `UiScrollList`, the next row's place with the divider's look at its foot (`caption` in...
- `ListRow(string id, in UiRowContent row, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A library row (82 units: the icon in a 56-unit slot, the name, a second line, a right-aligned text and a state...
- `Look(UiStyle style) -> UiDraw.LookScope` — Switches the look (the player's, the game's, Kiln's) for the windows begun inside the scope...
- `MeasureHintBar(IReadOnlyList<UiHint> hints) -> (float Width, float Height)` `1.0.0` — The size in pixels `UiDraw.HintBar` draws `hints` with at the cursor: every hint, with the key caps or controller...
- `MeasureStyledText(string text, GameTextStyle style, float size = 0) -> (float Width, float Height)` `1.0.0` — The size in pixels `UiDraw.StyledText` draws `text` at; (0, 0) outside a draw callback or without kiln.ui.theme.
- `MeasureText(string text, float size = 0) -> (float Width, float Height)` — The size in pixels of `text` at `size` (0 = the current font size).
- `MeasureText(string text, float size, float wrap) -> (float Width, float Height)` — The size of `text` in the current font (size 0 = current size), wrapped at `wrap` when > 0.
- `MenuOpen { get; } -> bool` — The Kiln menu is open (input belongs to Kiln).
- `Meter(string id, float fraction, string? label = null, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — A progress bar in the game's look (its loading-bar art) filled to `fraction` (0 to 1) with `label` after it ("3 /...
- `ModFont(UiFontFile font) -> UiDraw.FontChoice` `0.2.8` — Text drawn inside the scope uses a mod's font at the current size.
- `NextColumn() -> bool` — Moves to the next cell of the row; false when that column is not visible.
- `NextItemWidth(float width) -> void` — The width of the next widget (pixels; negative = the rest of the line minus that much).
- `NextRow() -> void` — Starts a new table row (after `UiDraw.BeginTable` or `UiDraw.BeginTableWith`).
- `NineSlice(UiGameArt art, float x0, float y0, float x1, float y1, Color? tint = null, UiLayer layer = UiLayer.Window, UiNineSliceOptions? options = null) -> bool` `1.0.0` — Draws a piece of the game's art over (x0, y0)-(x1, y1) screen pixels on `layer`: in nine pieces with its own border...
- `NineSliceImage(UiImage image, float x0, float y0, float x1, float y1, UiNineSliceOptions options, Color? tint = null, UiLayer layer = UiLayer.Window) -> bool` `1.0.0` — `UiDraw.NineSlice` for a mod's own image (`Ui.LoadImage`): give its border in `options`.
- `OuterWindowRect { get; } -> (float X, float Y, float Width, float Height)` `1.0.0` — Position and size of the window being drawn, in pixels, also inside a child region: inside `UiKit.BeginBody`...
- `Palette { get; } -> UiPalette` `0.2.8` — The colours of the look in use here (the player's outside any `UiDraw.Look`): draw your own shapes and text to match it.
- `PlaceNextWidget(float x0, float y0, float x1, float y1) -> void` `1.0.0` — The next game-look widget fills (`x0`, `y0`)-(`x1`, `y1`) screen pixels instead of going at the cursor, for a page...
- `Pointer { get; } -> Vector2?` `0.2.13` — The pointer (the mouse cursor) now, in the overlay's pixels: the space `UiDraw.DrawRect`, `UiDraw.DrawText`...
- `Progress(float fraction, string? overlay = null, float width = -1, float height = 0) -> void` — A progress bar for `fraction` (0 to 1, clamped) with optional text over it.
- `PushColor(UiColorSlot slot, Color color) -> UiDraw.PopScope` — A colour of the current look until the scope ends: `using (ui.PushColor(UiColorSlot.Text, gold)) ...`.
- `PushVar(UiStyleVar var, float x, float y = 0) -> UiDraw.PopScope` — A spacing or rounding of the current look until the scope ends (y is ignored for one-value vars).
- `RepeatButton(string label, float width = 0, float height = 0) -> bool` `0.2.67` — A button (as `UiDraw.Button`) that repeats while it is held: true on the frame it is pressed, then again as a held...
- `Row(params string[] cells) -> void` — Starts a row and fills its cells with `cells` as text.
- `SameLine(float offset = 0, float spacing = -1) -> void` — Puts the next widget on the same line.
- `Scale { get; } -> float` — UI scale: pixels per unit of the look in effect here; multiply your own pixel sizes by it.
- `ScrollHere(float ratio = 0.5) -> void` — Scrolls the current window so the cursor sits at `ratio` (0 top, 0.5 middle, 1 bottom).
- `SearchField(string id, ref string text, string placeholder = "", UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A search box in the game's look: the magnifier, `placeholder` while it is empty, and an "X" inside its right end...
- `SectionDivider(string caption, string? trailing = null) -> void` `1.0.0` — A section caption in gold capitals, the diamond-tipped rule, and `trailing` in muted type at its right end; an empty...
- `Selectable(string label, bool selected = false) -> bool` — A selectable row that fills the line's width; true on the frame it is clicked.
- `Selectable(string label, bool selected, float width, float height = 0, UiSelectableFlags flags = UiSelectableFlags.None) -> bool` — A selectable row of a size (0 = the rest of the line / one text line).
- `Separator() -> void` — A horizontal line.
- `Separator(string text) -> void` — A horizontal line with `text` in it.
- `SetCursor(float x, float y) -> void` — Moves the next widget to (x, y), window-local like `UiCursor.X`.
- `SetNextItemOpen(bool open) -> void` `0.2.17` — Opens or closes the next `UiDraw.TreeNode` this frame, whatever the player did before.
- `ShowFocus() -> void` `1.0.0` — Shows the keyboard and controller focus now (the gold outline on the focused widget), as a d-pad or arrow press...
- `Slider(string label, ref float value, float min, float max) -> bool` — A slider for a float between `min` and `max`; true on the frame `value` changed.
- `Slider(string label, ref int value, int min, int max) -> bool` — A slider for an integer between `min` and `max`; true on the frame `value` changed.
- `SmallButton(string label) -> bool` — A small button (no frame padding, fits a line of text); true on the frame it is clicked.
- `Space(float width, float height) -> void` — Empty space.
- `Spacing() -> void` — A small vertical gap.
- `StateBadge(string text, UiTone tone, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — A state badge: `tone`'s glyph and `text` in its colour on a tinted ground ("On", "Needs restart").
- `Strikethrough() -> UiDraw.PopScope` `1.0.0` — Struck-through text until the scope ends: `using (ui.Strikethrough()) ui.Text("Sold out");`.
- `StyledText(float x, float y, string text, GameTextStyle style, float size = 0, TextAlign align = TextAlign.Left, UiLayer layer = UiLayer.Window) -> void` `1.0.0` — Text in one of the game's or Kiln's text styles (`GameTextStyle.Ui*`: the design's type scale at the UI scale and...
- `TableSort() -> UiTableSort?` `1.0.0` — A sortable table's current sort: the sorted column and its direction, and whether it is new this frame...
- `TabStrip(string id, IReadOnlyList<string> labels, ref int selected, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — Tabs in the game's look: `labels` as letter-spaced capitals over a rule, the chosen one in ink with the gold rule...
- `Text(Color color, string text) -> void` — A line of text in `color`.
- `Text(string text) -> void` — A line of text.
- `TextBox(string label, ref string text, string placeholder = "", int maxBytes = 256, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A one-line text field in the game's look editing `text` (at most `maxBytes` UTF-8 bytes, 2..65536), with...
- `TextDisabled(string text) -> void` — A line of text in the look's disabled (greyed) colour.
- `TextField(string label, ref string value, int maxBytes, UiTextFieldFlags flags = UiTextFieldFlags.None, float width = 0, float height = 0) -> bool` `0.2.17` — A text field editing `value` (at most `maxBytes` UTF-8 bytes, 2..65536), with `flags` and a size in pixels (0: the...
- `TextWrapped(string text) -> void` — Text that wraps at the right edge of the window.
- `Theme(UiTheme theme) -> UiDraw.LookScope` `0.2.8` — Switches to a mod's theme for the windows begun (and the text drawn) inside the scope...
- `Toggle(string label, ref bool value, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — The game's switch, with `label` after it (a label of only an id, "##sound", shows the state's word: On / Off in the...
- `TokenLook() -> UiTokenScope` `1.0.0` — Until the scope ends, plain ImGui widgets drawn here take Kiln's game look from the tokens in effect: opaque...
- `TokenOverride(UiTokenOverride changes) -> UiTokenScope` `1.0.0` — Until the scope ends, `changes` replace the tokens in effect for what this callback draws (Kiln's widgets...
- `Tooltip(string text) -> void` — Shows `text` as a tooltip while the previous widget is hovered.
- `TreeNode(string label) -> bool` — A tree node; call `UiDraw.TreePop` when it returns true.
- `TreePop() -> void` — Ends a `UiDraw.TreeNode` that returned true.
- `ValueRow(string key, string value, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — A key and value pair over a hairline (the key in the secondary colour on the left, the value right-aligned), as a...
- `ValueSlider(string label, ref float value, UiSliderScale scale, float step = 0, string format = "", UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A slider in the game's look over `scale`'s track (`UiSliderScale.Log`, `UiSliderScale.Piecewise`): the knob sits...
- `ValueSlider(string label, ref float value, float min, float max, float step = 0, string format = "", UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A slider in the game's look from `min` to `max` in steps of `step` (0: continuous), with the value as text after it...
- `Width { get; } -> float` — Screen size in pixels.
- `WindowMovedByUser { get; } -> bool` `0.2.23` — The player holds the current window to drag it this frame (also while the pointer stays still), as Dear ImGui has...
- `WindowRect { get; } -> (float X, float Y, float Width, float Height)` — Position and size of the current window in pixels.
- `WindowResizedByUser { get; } -> bool` `0.2.23` — The player holds one of the current window's resize grips or borders this frame.

## UiDraw — Immediate-mode drawing inside a Kiln window or a frame handler (a small wrapper over Dear ImGui).
- `ActionButton(string label, UiButtonKind kind = UiButtonKind.Primary, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A button in the game's look: the gold-trimmed stone for the main action (`UiButtonKind.Primary`), the plain stone...
- `BeginChild(string id, float width = 0, float height = 0) -> bool` — A scrolling region (call `UiDraw.EndChild` always).
- `BeginChild(string id, float width, float height, UiChildFlags flags, UiWindowFlags windowFlags = UiWindowFlags.None) -> bool` — A child region (call `UiDraw.EndChild` always).
- `BeginControlledTab(string label, bool select) -> bool` `0.2.17` — A tab of a tab bar (`UiDraw.BeginTabBar`) that code can select: with `select` it becomes the selected tab (from this...
- `BeginGamePanel(string id, UiPanelStyle style, float width = 0, float height = 0) -> bool` `1.0.0` — A panel in the game's look (a child region: `style`'s surface, pattern and frame), `width` x `height` UI units (0...
- `BeginTab(string label) -> bool` — A tab of the tab bar; true while it is the selected one (then draw its contents and call `UiDraw.EndTab`).
- `BeginTabBar(string id) -> bool` — Starts a tab bar; true when it is shown (then add tabs with `UiDraw.BeginTab` and end it with `UiDraw.EndTabBar`).
- `BeginTable(string id, params string[] columns) -> bool` — A table; returns false when hidden (then skip the rows).
- `BeginTableWith(string id, UiTableOptions? options, params UiTableColumn[] columns) -> bool` `0.2.60` — `UiDraw.BeginTableWith` with `options` (null: the defaults), for a table without Kiln's header row...
- `BeginTableWith(string id, params UiTableColumn[] columns) -> bool` `0.2.60` — A table with described columns; returns false when hidden (then skip the rows).
- `Button(string label, float width = 0, float height = 0) -> bool` — A button; true on the frame it is clicked.
- `ButtonHeld(UiMouseButton button = UiMouseButton.Left) -> bool` `0.2.13` — `button` is held down now (pressed in an earlier frame or this one, not yet released), wherever the pointer is.
- `Capturing { get; } -> bool` — Kiln captures mouse and keyboard right now.
- `Card(string id, in UiCardContent card, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A card (an image, a small capitals caption over a title, a second line).
- `CellAlign(TextAlign align, float width) -> void` `0.2.60` — Moves the cursor so the next widget, `width` pixels wide, sits at the left, centre or right of the space left on the...
- `CharacterPreview(UiCharacterPreview preview, float width = 0, float height = 0) -> void` `0.2.35` — Draws a character preview through its kiln.ui image, or nothing before a frame exists.
- `Checkbox(string label, ref bool value) -> bool` — A check box; true on the frame `value` was toggled.
- `CheckOption(string label, ref bool value, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A check box in the game's look with `label` after it.
- `CloseScreen() -> void` — Closes the `UiScreen` being drawn (inside its draw callback).
- `CollapsingHeader(string label, bool defaultOpen = false) -> bool` — A header that folds what follows it; true while it is open.
- `ColorPicker(string id, ref Color color, ReadOnlySpan<Color> swatches = default(ReadOnlySpan<Color>), float size = 0) -> bool` `0.2.54` — A colour picker: a square to pick saturation (left to right) and brightness (top to bottom), a bar beside it to pick...
- `Combo(string label, ref int index, IReadOnlyList<string> items) -> bool` — A drop-down list; true when `index` changed.
- `CurrentScreen { get; } -> UiScreen?` — The `UiScreen` being drawn, if any.
- `Cursor { get; } -> UiCursor` — Where the next widget goes and the space left.
- `DefaultFocus() -> void` — The widget drawn last gets the gamepad / keyboard focus when its window appears.
- `DeltaSeconds { get; } -> float` — Seconds since the previous overlay frame.
- `DragSource(string kind, string payload, string? preview = null) -> bool` `0.2.13` — Makes the widget drawn last a drag source (Dear ImGui's drag and drop): press it and move, and while the button is...
- `DrawRect(UiLayer layer, float x0, float y0, float x1, float y1, Color color, float rounding = 0, float thickness = 0) -> void` — A rectangle on `layer` (screen pixels).
- `DrawRect(float x0, float y0, float x1, float y1, Color color, float rounding = 0, bool filled = true) -> void` — A rectangle between two corners in screen pixels, over everything: filled, or only its outline.
- `DrawText(UiLayer layer, float x, float y, string text, Color color, float size = 0, float wrap = 0) -> void` — Text on `layer` at (x, y) screen pixels; size 0 = the current font size; wrap > 0 wraps at that width.
- `DrawText(float x, float y, string text, Color? color = null, float size = 0) -> void` — Text at (`x`, `y`) screen pixels, over everything.
- `Dropdown(string label, ref int index, IReadOnlyList<string> choices, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A drop-down in the game's look: the chosen one of `choices` in a sunken box with a chevron; a click, A or Enter...
- `DropTarget(string kind) -> string?` `0.2.13` — Makes the widget drawn last a drop target for payloads of `kind` (Dear ImGui's drag and drop): the payload's text on...
- `EndChild() -> void` — Ends a child region begun with `BeginChild`; call it whether or not the region was shown.
- `EndGamePanel() -> void` `1.0.0` — Ends a panel `UiDraw.BeginGamePanel` returned true for.
- `EndTab() -> void` — Ends a tab that `UiDraw.BeginTab` returned true for.
- `EndTabBar() -> void` — Ends a tab bar that `UiDraw.BeginTabBar` returned true for.
- `EndTable() -> void` — Ends a table that `UiDraw.BeginTable` or `UiDraw.BeginTableWith` returned true for.
- `FocusKeyboardHere(int offset = 0) -> void` — The keyboard goes to the next widget (a text field: type into it at once).
- `FocusRing(float x0, float y0, float x1, float y1) -> void` `1.0.0` — The focus outline (gold, outside the rectangle) around (`x0`, `y0`)-(`x1`, `y1`) screen pixels, for rows a page...
- `Font(UiFont font) -> UiDraw.FontChoice` — Text drawn inside the scope uses `font` at the current size: `using (ui.Font(UiFont.GameBold)) ui.Text("MODS");`.
- `FontSize(float size) -> UiDraw.FontScope` — Text drawn inside the scope uses `size` pixels at UI scale 1 (the scale applies on top)...
- `FrameNumber { get; } -> ulong` — Overlay frames since start.
- `HasBlockWidgets { get; } -> bool` `0.2.17` — Whether this Kiln has the calls below (kiln.ui.blocks); without it they fall back to the plain ones and a tab or...
- `HasLayout { get; } -> bool` — This kiln.ui has the layout calls in this file (version 3).
- `Height { get; } -> float` — Screen height in pixels (`UiDraw.Width` is the width).
- `HeldMods { get; } -> KeyMods` — The modifier keys held now: Ctrl, Shift and Alt as Dear ImGui's io has them this frame (`KeyCtrl`, `KeyShift`...
- `HintBar(IReadOnlyList<UiHint> hints) -> int` `1.0.0` — A row of hints (the shell's footer, a dialog's foot), each the last-used device's key caps or controller glyph and...
- `Id(string id) -> UiDraw.IdScope` — Scopes widget ids (needed when the same label appears twice).
- `Image(UiImage image, float width = 0, float height = 0) -> void` — Draws an image (`Ui.LoadImage`, or an item's icon from `Ui.ItemImage`); 0 = its own size (scaled by `UiDraw.Scale`).
- `ImageButton(string id, UiImage image, float width = 0, float height = 0) -> bool` — An image as a button; true when clicked.
- `ImageButtonTrimmed(string id, UiImage image, float width, float height) -> bool` `0.2.8` — An image as a button, like `UiDraw.ImageButton`, showing only its art, fitted inside the image's box (see...
- `ImagePart(UiImage image, float width, float height, float u0, float v0, float u1, float v1) -> void` `0.2.8` — Draws part of an image (since 0.2.0-dev.29.16): the rectangle (`u0`, `v0`) to (`u1`, `v1`) in texture coordinates...
- `ImageTrimmed(UiImage image, float width, float height) -> void` `0.2.8` — Draws only an image's art (since 0.2.0-dev.29.16), otherwise like `UiDraw.Image`: the transparent margin around it...
- `InfoLine(string text, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — The design's tooltip surface with `text` drawn in the layout at the cursor (an inspector line beside a form), not as...
- `InfoTip(string text, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — The design's tooltip (the pop-up surface with a gold-brown edge and a tail) with `text`, over the widget drawn last...
- `InputMultiline(string label, ref string value, int maxBytes = 4096, float width = -1, float height = 0) -> bool` — A multi-line text field (at most `maxBytes` UTF-8 bytes).
- `InputText(string label, ref string value, int maxBytes = 256) -> bool` — A one-line text field editing `value` (at most `maxBytes` UTF-8 bytes).
- `ItemActive { get; } -> bool` `0.2.67` — The widget drawn last is in use right now: a button held down (by the mouse, or Space / A / Cross while it has the...
- `ItemClicked(UiMouseButton button = UiMouseButton.Left) -> bool` — True on the frame `button` went down over the widget drawn last: `if (ui.Button("Item"))` answers a left click...
- `ItemHovered { get; } -> bool` — The mouse is over the widget drawn last.
- `ItemIcon(ItemId item, float size = 0) -> void` `0.2.7` — Draws the game's own icon of `item` (since 0.2.0-dev.29.15), `size` pixels square (0: 64 times `UiDraw.Scale`), as...
- `ItemIconAsShown(ItemId item, float size = 0) -> void` `0.2.34` — Draws the icon the game shows for `item` (since 0.2.0-dev.32.1): `UiDraw.ItemIcon` of `Items.ShownAs`.
- `ItemIconTrimmed(ItemId item, float size) -> void` `0.2.8` — Draws the game's own icon of `item` like `UiDraw.ItemIcon`, but only its art (since 0.2.0-dev.29.16): the game's...
- `ItemIconTrimmedAsShown(ItemId item, float size) -> void` `0.2.34` — `UiDraw.ItemIconTrimmed` of the item the game shows for `item` (`Items.ShownAs`; since 0.2.0-dev.32.1), as...
- `ItemSlotTile(string id, UiImage? icon, Color? rarity = null, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — The game's item slot with `icon` in it (an item's icon from `Ui.ItemImage`, or an image; null: empty), its shape and...
- `KeyHint(UiHintAction action, string label) -> bool` `1.0.0` — One key cap or controller glyph for `action` (the device the player used last: see `UiWidgets.Input`) and `label`...
- `KeyPressed(KeyBinding binding) -> bool` `1.0.0` — True once for every press of `binding`'s key since the last call (`KeyBinding.TakePresses`): a window key...
- `KeyPressed(UiKey key, bool repeat = false, bool claim = false) -> bool` — `key` went down this frame (only while Kiln has the input).
- `LastItem { get; } -> UiItem` — The rectangle and state of the widget drawn last.
- `LastItemState { get; } -> UiItemState` `0.2.17` — The edit state of the widget drawn last; `UiItemState.None` on a Kiln without kiln.ui.blocks.
- `LastWidget { get; } -> UiWidgetState` `1.0.0` — The game-look widget drawn last (after a `UiScrollList`: the list): what it did this frame...
- `ListCaption(string caption, string? trailing = null) -> void` `1.0.0` — A section caption: inside a `UiScrollList`, the next row's place with the divider's look at its foot (`caption` in...
- `ListRow(string id, in UiRowContent row, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A library row (82 units: the icon in a 56-unit slot, the name, a second line, a right-aligned text and a state...
- `Look(UiStyle style) -> UiDraw.LookScope` — Switches the look (the player's, the game's, Kiln's) for the windows begun inside the scope...
- `MeasureHintBar(IReadOnlyList<UiHint> hints) -> (float Width, float Height)` `1.0.0` — The size in pixels `UiDraw.HintBar` draws `hints` with at the cursor: every hint, with the key caps or controller...
- `MeasureStyledText(string text, GameTextStyle style, float size = 0) -> (float Width, float Height)` `1.0.0` — The size in pixels `UiDraw.StyledText` draws `text` at; (0, 0) outside a draw callback or without kiln.ui.theme.
- `MeasureText(string text, float size = 0) -> (float Width, float Height)` — The size in pixels of `text` at `size` (0 = the current font size).
- `MeasureText(string text, float size, float wrap) -> (float Width, float Height)` — The size of `text` in the current font (size 0 = current size), wrapped at `wrap` when > 0.
- `MenuOpen { get; } -> bool` — The Kiln menu is open (input belongs to Kiln).
- `Meter(string id, float fraction, string? label = null, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — A progress bar in the game's look (its loading-bar art) filled to `fraction` (0 to 1) with `label` after it ("3 /...
- `ModFont(UiFontFile font) -> UiDraw.FontChoice` `0.2.8` — Text drawn inside the scope uses a mod's font at the current size.
- `NextColumn() -> bool` — Moves to the next cell of the row; false when that column is not visible.
- `NextItemWidth(float width) -> void` — The width of the next widget (pixels; negative = the rest of the line minus that much).
- `NextRow() -> void` — Starts a new table row (after `UiDraw.BeginTable` or `UiDraw.BeginTableWith`).
- `NineSlice(UiGameArt art, float x0, float y0, float x1, float y1, Color? tint = null, UiLayer layer = UiLayer.Window, UiNineSliceOptions? options = null) -> bool` `1.0.0` — Draws a piece of the game's art over (x0, y0)-(x1, y1) screen pixels on `layer`: in nine pieces with its own border...
- `NineSliceImage(UiImage image, float x0, float y0, float x1, float y1, UiNineSliceOptions options, Color? tint = null, UiLayer layer = UiLayer.Window) -> bool` `1.0.0` — `UiDraw.NineSlice` for a mod's own image (`Ui.LoadImage`): give its border in `options`.
- `Palette { get; } -> UiPalette` `0.2.8` — The colours of the look in use here (the player's outside any `UiDraw.Look`): draw your own shapes and text to match it.
- `PlaceNextWidget(float x0, float y0, float x1, float y1) -> void` `1.0.0` — The next game-look widget fills (`x0`, `y0`)-(`x1`, `y1`) screen pixels instead of going at the cursor, for a page...
- `Pointer { get; } -> Vector2?` `0.2.13` — The pointer (the mouse cursor) now, in the overlay's pixels: the space `UiDraw.DrawRect`, `UiDraw.DrawText`...
- `Progress(float fraction, string? overlay = null, float width = -1, float height = 0) -> void` — A progress bar for `fraction` (0 to 1, clamped) with optional text over it.
- `PushColor(UiColorSlot slot, Color color) -> UiDraw.PopScope` — A colour of the current look until the scope ends: `using (ui.PushColor(UiColorSlot.Text, gold)) ...`.
- `PushVar(UiStyleVar var, float x, float y = 0) -> UiDraw.PopScope` — A spacing or rounding of the current look until the scope ends (y is ignored for one-value vars).
- `RepeatButton(string label, float width = 0, float height = 0) -> bool` `0.2.67` — A button (as `UiDraw.Button`) that repeats while it is held: true on the frame it is pressed, then again as a held...
- `Row(params string[] cells) -> void` — Starts a row and fills its cells with `cells` as text.
- `SameLine(float offset = 0, float spacing = -1) -> void` — Puts the next widget on the same line.
- `Scale { get; } -> float` — UI scale: pixels per unit of the look in effect here; multiply your own pixel sizes by it.
- `ScrollHere(float ratio = 0.5) -> void` — Scrolls the current window so the cursor sits at `ratio` (0 top, 0.5 middle, 1 bottom).
- `SearchField(string id, ref string text, string placeholder = "", UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A search box in the game's look: the magnifier, `placeholder` while it is empty, and an "X" inside its right end...
- `SectionDivider(string caption, string? trailing = null) -> void` `1.0.0` — A section caption in gold capitals, the diamond-tipped rule, and `trailing` in muted type at its right end; an empty...
- `Selectable(string label, bool selected = false) -> bool` — A selectable row that fills the line's width; true on the frame it is clicked.
- `Selectable(string label, bool selected, float width, float height = 0, UiSelectableFlags flags = UiSelectableFlags.None) -> bool` — A selectable row of a size (0 = the rest of the line / one text line).
- `Separator() -> void` — A horizontal line.
- `Separator(string text) -> void` — A horizontal line with `text` in it.
- `SetCursor(float x, float y) -> void` — Moves the next widget to (x, y), window-local like `UiCursor.X`.
- `SetNextItemOpen(bool open) -> void` `0.2.17` — Opens or closes the next `UiDraw.TreeNode` this frame, whatever the player did before.
- `ShowFocus() -> void` `1.0.0` — Shows the keyboard and controller focus now (the gold outline on the focused widget), as a d-pad or arrow press...
- `Slider(string label, ref float value, float min, float max) -> bool` — A slider for a float between `min` and `max`; true on the frame `value` changed.
- `Slider(string label, ref int value, int min, int max) -> bool` — A slider for an integer between `min` and `max`; true on the frame `value` changed.
- `SmallButton(string label) -> bool` — A small button (no frame padding, fits a line of text); true on the frame it is clicked.
- `Space(float width, float height) -> void` — Empty space.
- `Spacing() -> void` — A small vertical gap.
- `StateBadge(string text, UiTone tone, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — A state badge: `tone`'s glyph and `text` in its colour on a tinted ground ("On", "Needs restart").
- `StyledText(float x, float y, string text, GameTextStyle style, float size = 0, TextAlign align = TextAlign.Left, UiLayer layer = UiLayer.Window) -> void` `1.0.0` — Text in one of the game's or Kiln's text styles (`GameTextStyle.Ui*`: the design's type scale at the UI scale and...
- `TableSort() -> UiTableSort?` `1.0.0` — A sortable table's current sort: the sorted column and its direction, and whether it is new this frame...
- `TabStrip(string id, IReadOnlyList<string> labels, ref int selected, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — Tabs in the game's look: `labels` as letter-spaced capitals over a rule, the chosen one in ink with the gold rule...
- `Text(Color color, string text) -> void` — A line of text in `color`.
- `Text(string text) -> void` — A line of text.
- `TextBox(string label, ref string text, string placeholder = "", int maxBytes = 256, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A one-line text field in the game's look editing `text` (at most `maxBytes` UTF-8 bytes, 2..65536), with...
- `TextDisabled(string text) -> void` — A line of text in the look's disabled (greyed) colour.
- `TextField(string label, ref string value, int maxBytes, UiTextFieldFlags flags = UiTextFieldFlags.None, float width = 0, float height = 0) -> bool` `0.2.17` — A text field editing `value` (at most `maxBytes` UTF-8 bytes, 2..65536), with `flags` and a size in pixels (0: the...
- `TextWrapped(string text) -> void` — Text that wraps at the right edge of the window.
- `Theme(UiTheme theme) -> UiDraw.LookScope` `0.2.8` — Switches to a mod's theme for the windows begun (and the text drawn) inside the scope...
- `Toggle(string label, ref bool value, UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — The game's switch, with `label` after it (a label of only an id, "##sound", shows the state's word: On / Off in the...
- `TokenLook() -> UiTokenScope` `1.0.0` — Until the scope ends, plain ImGui widgets drawn here take Kiln's game look from the tokens in effect: opaque...
- `TokenOverride(UiTokenOverride changes) -> UiTokenScope` `1.0.0` — Until the scope ends, `changes` replace the tokens in effect for what this callback draws (Kiln's widgets...
- `Tooltip(string text) -> void` — Shows `text` as a tooltip while the previous widget is hovered.
- `TreeNode(string label) -> bool` — A tree node; call `UiDraw.TreePop` when it returns true.
- `TreePop() -> void` — Ends a `UiDraw.TreeNode` that returned true.
- `ValueRow(string key, string value, UiWidgetOptions options = default(UiWidgetOptions)) -> UiWidgetResult` `1.0.0` — A key and value pair over a hairline (the key in the secondary colour on the left, the value right-aligned), as a...
- `ValueSlider(string label, ref float value, UiSliderScale scale, float step = 0, string format = "", UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A slider in the game's look over `scale`'s track (`UiSliderScale.Log`, `UiSliderScale.Piecewise`): the knob sits...
- `ValueSlider(string label, ref float value, float min, float max, float step = 0, string format = "", UiWidgetOptions options = default(UiWidgetOptions)) -> bool` `1.0.0` — A slider in the game's look from `min` to `max` in steps of `step` (0: continuous), with the value as text after it...
- `Width { get; } -> float` — Screen size in pixels.
- `WindowMovedByUser { get; } -> bool` `0.2.23` — The player holds the current window to drag it this frame (also while the pointer stays still), as Dear ImGui has...
- `WindowRect { get; } -> (float X, float Y, float Width, float Height)` — Position and size of the current window in pixels.
- `WindowResizedByUser { get; } -> bool` `0.2.23` — The player holds one of the current window's resize grips or borders this frame.

## UiDraw.FontChoice — The scope `UiDraw.Font` returns; dispose it to go back to the earlier font.
- `FontChoice()`
- `FontChoice(bool pushed)`
- `Dispose() -> void` — Ends the font scope, if it was pushed.
- `Pushed { get; } -> bool` — True when the font was pushed; false when it is not loaded or kiln.ui is older than v4.

## UiDraw.FontScope — The scope `UiDraw.FontSize` returns; dispose it to go back to the earlier size.
- `FontScope()`
- `FontScope(bool pushed)`
- `Dispose() -> void` — Ends the font size scope.

## UiDraw.IdScope — The scope `UiDraw.Id` returns; dispose it to leave the id scope.
- `Dispose() -> void` — Ends the id scope.

## UiDraw.LookScope — Ends a `UiDraw.Look` or `UiDraw.Theme`.
- `Dispose() -> void` — Ends the look, if it is still the one on top.

## UiDraw.PopScope — Ends a `UiDraw.PushColor` (kind 1), `UiDraw.PushVar` (kind 2) or `UiDraw.Strikethrough` (kind 3).
- `PopScope()`
- `PopScope(int kind)`
- `Dispose() -> void` — Takes the colour or spacing off again.

## UiEase `1.0.0` — An easing curve of Kiln's game look (`UiTokens.Ease`).
enum: Standard, Close, Linear, Press

## UiFace `1.0.0` — A face of the game's UI font (Harmonique Display).
enum: Regular, Bold, Italic, BoldItalic

## UiFont — A font for `UiDraw.Font` (kiln.ui v4).
enum: Default, Game, GameBold, GameItalic `1.0.0`, GameBoldItalic `1.0.0`

## UiFontFile `0.2.8` — A mod's font (`Ui.LoadFont`) for its own windows: `using (ui.ModFont(font)) ...` or a theme's `UiThemeSpec.Font`.
- `Bytes { get; } -> int` — The size of its file in bytes.
- `Dispose() -> void` — Frees the font.

## UiGameArt `1.0.0` — One of the game's UI textures, read from the player's own game files at run time (`UiGameLook.Art`, `UiGameLook.ArtAt`).
- `Border { get; } -> (float Left, float Top, float Right, float Bottom)` — The configuration's nine-slice border, left, top, right and bottom, as fractions of the texture; all 0 for a plain...
- `Height { get; } -> int` — Its height in pixels (when ready).
- `Image { get; } -> UiImage?` — The picture as an image, for every place that takes one: a list row's or a card's icon (`UiRowContent.Icon`...
- `Path { get; } -> string` — The field of the game's UI configuration it comes from.
- `State { get; } -> UiArtState` — Whether it draws now.
- `Width { get; } -> int` — Its width in pixels (when ready).

## UiGameLook `1.0.0` — The foundation of Kiln's game-look UI: tokens, the one UI scale, the game's UI art and sounds.
- `static Art(UiArt art) -> UiGameArt?` — A piece of the game's UI art by Kiln's name.
- `static ArtAt(string path) -> UiGameArt?` — Any texture field of the game's UI configuration by its path, a UiTexture or a UiNineSliceTexture...
- `static ArtPaths(string? prefix = null) -> IReadOnlyList<string>` — The dotted paths of the game's UI configuration's texture fields this build declares: the names `UiGameLook.ArtAt`...
- `static Available { get; } -> bool` — Whether kiln.ui.theme is here (a game client whose overlay draws, with this Kiln's kiln.ui).
- `static PadGlyph(UiPadFamily family, UiPadButton button) -> UiGameArt?` — The game's own picture of a controller button for a family: what its hint bars show.
- `static PlaySound(UiSound sound) -> bool` — Plays one of the game's own UI sounds on its Ui scene (the player's UI volume applies).
- `static Preload() -> void` — Starts reading the game's UI configuration, Kiln's art and sounds now (a menu's first open), so the first frames...
- `static Scale { get; } -> UiScaleInfo` — The one UI scale: the game's own pixels per UI unit times the player's Kiln size.
- `static Tokens { get; } -> UiTokens` — The tokens in effect (any thread; inside a draw callback with its `UiDraw.TokenOverride`).

## UiGlyphFamily `1.0.0` — A family of controller glyphs (`UiWidgetInput.Glyphs`).
enum: Auto, Xbox, PlayStation, Switch

## UiHint `1.0.0` — One entry of a hint bar (`UiDraw.HintBar`): "A Select", "B Back".
- `UiHint()`
- `UiHint(UiHintAction Action, string Label, string? Key = null, bool Disabled = false)`
- `Action { get; init; } -> UiHintAction` — The action whose key cap or controller glyph is drawn.
- `Deconstruct(out UiHintAction Action, out string Label, out string? Key, out bool Disabled) -> void`
- `Disabled { get; init; } -> bool` — Shown dimmed: the action is not available now.
- `Equals(UiHint other) -> bool`
- `Key { get; init; } -> string?` — The keyboard legend: "+" separates key caps ("Ctrl+F" draws [Ctrl][F]), and an arrow (U+2190 to U+2193) is drawn as...
- `Label { get; init; } -> string` — The words after it; null or empty: this hint belongs to the next one in the bar ([Q][E] Sections).
- `static operator !=(UiHint left, UiHint right) -> bool`
- `static operator ==(UiHint left, UiHint right) -> bool`

## UiHintAction `1.0.0` — What a key cap or controller glyph stands for (`UiDraw.KeyHint`, `UiHint`).
enum: Confirm, Back, Alt, Search, Previous, Next, LeftTrigger, RightTrigger, Move, Scroll, Menu, View

## UiImage — A PNG image for Kiln windows (`UiDraw.Image`); Dispose frees it (also when the owning mod unloads).
- `Dispose() -> void` — Frees the image.
- `Height { get; } -> int` — The image's height in pixels.
- `Item { get; } -> ItemId?` `0.2.7` — The item whose game icon this image draws (`Ui.ItemImage`), or null for a mod's own picture.
- `Width { get; } -> int` — The image's width in pixels.

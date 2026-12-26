# Ui (Kiln.Ui): part 5 of 6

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

## UiInputDevice `1.0.0` — The device the player used last (`UiWidgetInput.Device`).
enum: KeyboardMouse, Gamepad

## UiItem — The widget drawn last (`UiDraw.LastItem`), in screen pixels.
- `UiItem()`
- `UiItem(float MinX, float MinY, float MaxX, float MaxY, bool Hovered, bool Active, bool Focused, bool Clicked, bool Visible, bool Edited, bool Activated, bool Deactivated)`
- `Activated { get; init; } -> bool` — It became active this frame.
- `Active { get; init; } -> bool` — It is held: the mouse is down on it, or a text field is being edited.
- `Clicked { get; init; } -> bool` — The left button went down over it this frame.
- `Deactivated { get; init; } -> bool` — It stopped being active this frame.
- `Edited { get; init; } -> bool` — Its value changed this frame.
- `Focused { get; init; } -> bool` — It has the gamepad or keyboard navigation focus.
- `Height { get; } -> float` — The widget's height in pixels.
- `Hovered { get; init; } -> bool` — The mouse is over it.
- `MaxX { get; init; } -> float` — The widget's right edge.
- `MaxY { get; init; } -> float` — The widget's bottom edge.
- `MinX { get; init; } -> float` — The widget's left edge.
- `MinY { get; init; } -> float` — The widget's top edge.
- `Visible { get; init; } -> bool` — It is not clipped away.
- `Width { get; } -> float` — The widget's width in pixels.

## UiItemDetailLine `0.2.14` — A constructed game text line, in display order.
- `UiItemDetailLine(string Text, float? Value)`
- `Text { get; init; } -> string` — The line's text, in the language at capture time.
- `Value { get; init; } -> float?` — The computed stat number of a stat's first text row; null otherwise.

## UiItemDetailResult `0.2.14` — Ok when a game panel was captured.
- `UiItemDetailResult(bool Ok, string? Reason, UiItemDetailSnapshot? Snapshot)`
- `Ok { get; init; } -> bool` — True when a panel was captured.
- `Reason { get; init; } -> string?` — Why not; null when `UiItemDetailResult.Ok`.
- `Snapshot { get; init; } -> UiItemDetailSnapshot?` — The captured panel; null when not `UiItemDetailResult.Ok`.

## UiItemDetailSnapshot `0.2.14` — An owned copy of the last completed panel for this item/variant.
- `UiItemDetailSnapshot(ItemId Item, EntityId Entity, int Level, ItemRarity? Rarity, ulong Session, ulong Frame, ulong CaptureMs, IReadOnlyList<UiItemDetailLine> Lines)`
- `CaptureMs { get; init; } -> ulong` — When it was captured, on the `Environment.TickCount64` clock.
- `Entity { get; init; } -> EntityId` — The client entity of the item the panel was captured for.
- `Frame { get; init; } -> ulong` — The game UI frame of the capture.
- `Item { get; init; } -> ItemId` — The item's id.
- `Level { get; init; } -> int` — The item's level.
- `Lines { get; init; } -> IReadOnlyList<UiItemDetailLine>` — The panel's text lines in display order.
- `Rarity { get; init; } -> ItemRarity?` — The item's rarity, when known.
- `Session { get; init; } -> ulong` — The client session of the capture.

## UiItemPicker `1.0.0` — A searchable item picker in the game's look: a search box over a list of the game's items (and mods' new ones) with their icons and names in the player's language...
- `Count { get; } -> int` — How many items the search and the filter leave.
- `Draw(UiDraw ui, string id, string? placeholder = null, float rowUnits = 64) -> UiItemPickerResult` — Draws the picker at the cursor into the space left: the search box (`placeholder` while empty; null: "Search items"...
- `Filter { get; set; } -> Func<GameItemEntry, bool>?` — Which items it offers (null: every named item, `GameItemCatalog.Named`).
- `GroupByCategory { get; set; } -> bool` — The rows are grouped under their categories' captions (the default); false: one list by name, the category as each...
- `Picked { get; } -> ItemId` — The item picked last (`UiItemPickerResult.Picked`), `ItemId` 0 before any.
- `Search { get; set; } -> string` — The search box's text (set it to search from code).
- `Select(ItemId item) -> void` — Selects `item` (when it is listed) and scrolls it into view at the next `UiItemPicker.Draw`: the item your setting...
- `Selection { get; } -> GameItemEntry?` — The selected row's item (the keys, the d-pad and clicks move it), or null.
- `Shown { get; } -> IReadOnlyList<GameItemEntry>` — The items listed now (the search and the filter applied), in their order.

## UiItemPickerResult `1.0.0` — What `UiItemPicker.Draw` saw this frame.
enum: None, Moved, Picked

## UiItemState `0.2.17` — What the widget drawn last is doing (`UiDraw.LastItemState`).
enum: None, Active, Deactivated, DeactivatedAfterEdit, Edited

## UiItemView `0.2.3` — What the game drew the value for, copied for the callback.
- `UiItemView()`
- `UiItemView(uint Flags, EntityId LocalPlayer, EntityId ClientEntity, EntityId ServerEntity, ItemId Item, EntityId InventoryPage, byte SlotIndex, uint Fuel, uint FuelMax, uint UnitsPerCharge, uint Durability, uint DurabilityMax, uint Count, uint Level, ItemRarity Rarity, GameScreen Screen)`
- `ClientEntity { get; init; } -> EntityId` — The item's entity in the client's world (flag 1); none for a plain stack and a synthetic detail.
- `Count { get; init; } -> uint` — How many items are in the stack.
- `Durability { get; init; } -> uint` — The raw durability.
- `DurabilityMax { get; init; } -> uint` — The raw maximum durability.
- `Flags { get; init; } -> uint` — What the game drew the value for, as bit flags: 1 a client entity, 2 a proven server entity, 4 a real inventory...
- `Fuel { get; init; } -> uint` — The item's fuel in raw fuel units (for water: the water held).
- `FuelMax { get; init; } -> uint` — The most fuel the item holds, in raw fuel units.
- `InventoryPage { get; init; } -> EntityId` — The inventory page entity of the slot (flag 4: a real slot).
- `Item { get; init; } -> ItemId` — The item's id.
- `Level { get; init; } -> uint` — The item's level.
- `LocalPlayer { get; init; } -> EntityId` — The local player's entity.
- `Rarity { get; init; } -> ItemRarity` — The item's rarity.
- `Screen { get; init; } -> GameScreen` — The game screen the value was drawn on.
- `ServerEntity { get; init; } -> EntityId` — The item's server entity (flag 2) in a detail view of the local player's or the open container's items, for a...
- `SlotIndex { get; init; } -> byte` — The slot's index on its page (flag 4: a real slot).
- `UnitsPerCharge { get; init; } -> uint` — Raw fuel units per charge: the detail view's divisor, at least 1.

## UiKey — Keys for `UiDraw.KeyPressed` (keyboard and gamepad).
enum: Tab, Left, Right, Up, Down, PageUp, PageDown, Home, End, Enter, Escape, Backspace, F, GamepadLB, GamepadRB, GamepadX, GamepadY, GamepadStart, GamepadBack, GamepadLT `1.0.0`, GamepadRT `1.0.0`, GamepadB `1.0.0`, A `1.0.0`, B `1.0.0`, C `1.0.0`, D `1.0.0`, E `1.0.0`, G `1.0.0`, H `1.0.0`, I `1.0.0`, J `1.0.0`, K `1.0.0`, L `1.0.0`, M `1.0.0`, N `1.0.0`, O `1.0.0`, P `1.0.0`, Q `1.0.0`, R `1.0.0`, S `1.0.0`, T `1.0.0`, U `1.0.0`, V `1.0.0`, W `1.0.0`, X `1.0.0`, Y `1.0.0`, Z `1.0.0`, GamepadDpadUp `1.0.0`, GamepadDpadDown `1.0.0`, GamepadDpadLeft `1.0.0`, GamepadDpadRight `1.0.0`

## UiKit `1.0.0` — The drawing kit Kiln's own menu pages are made of, for a mod's window or screen that should look exactly like them: the list "book" beside a framed inspector, the...
- `UiKit()` — A kit; start it each frame with `UiKit.Begin`.
- `At(float x, float y) -> void` — The cursor at (`x`, `y`) screen pixels in the current window or child region (its scroll included): the next widget...
- `Badge(float right, float cy, string text, UiTone tone, float maxWidth = 0) -> float` — A state badge (`UiDraw.StateBadge`) whose right edge is at `right`, centred on `cy`, sized to its words at the...
- `BadgeWidth(string text) -> float` — The width in pixels `UiKit.Badge` gives a badge with `text` (its glyph, padding and words at the player's text...
- `Begin(UiDraw ui) -> UiKit` — Starts a frame in a window or screen of your own: the window's game-look scale (`UiDraw.Scale`), the tokens in...
- `Begin(UiDraw ui, UiMenuPageContext page) -> UiKit` — Starts a frame of your section in Kiln's menu (`Ui.AddMenuSection`): the shell's scale and its navigation state...
- `BeginBody(string id, float x0, float x1, float top, float bottom) -> UiBody` — Starts an inspector's scrolling body, as Kiln's Commands detail: a region from `top` to `bottom` whose text column...
- `BookFoot(UiRect foot, string? counter) -> float` — A book's foot (`UiKit.BookLayout`): the hairline over it and `counter` on its left in muted type ("12-19 of 46"...
- `BookHead(UiRect book, string title, string? counter = null, UiTone? counterTone = null) -> float` — The book's head: the screen title in capitals (46 units) and a counter on its right (a plain warm caption, or a...
- `BookLayout(UiRect book) -> (UiRect Search, UiRect List, UiRect Foot)` — The parts of a book under its `UiKit.BookHead`, as Kiln's Mods and Commands pages place them: the search line (a...
- `ButtonAt(float x, float y, string label, UiButtonKind kind = UiButtonKind.Secondary, UiWidgetOptions options = default(UiWidgetOptions), float maxWidth = 0) -> bool` — A game button (`UiDraw.ActionButton`) with its top left at (`x`, `y`) screen pixels in its own size...
- `ButtonHeight(bool compact = false) -> float` — The game button's height in pixels: the theme's (`UiMetric.ButtonHeight`), 40 units `compact`.
- `ButtonSize(string label, bool compact = false, float minUnits = 0) -> (float Width, float Height)` — The size in pixels `UiDraw.ActionButton` gives a button with `label` (the part before "##"): the label in the...
- `ContentArea { get; } -> UiRect` — The space left in the current window or child region at the cursor, in screen pixels (where your page's layout goes).
- `static CountText(long count) -> string` — A count for a slot's corner (`UiKit.ItemSlot`), short enough for a slot (five characters below 1,000 trillion), in...
- `Diamond(float cx, float cy, float size, Color fill) -> void` — The design's small diamond, `size` pixels across (the game's art, or a square).
- `Divider(float x0, float x1, float y, string caption, string? trailing = null) -> float` — A gold caption in capitals with the diamond-tipped rule across (`x0`, `x1`) at `y` and a muted note at its right end...
- `Draw { get; } -> UiDraw` — The draw callback's `UiDraw` of this frame (`UiKit.Begin`).
- `EmptyState(UiRect area, string title, string? hint = null, string? action = null, UiWidgetOptions actionOptions = default(UiWidgetOptions)) -> bool` — The empty state of a list (Kiln's Mods and Commands pages): `title` in the subsection style, a hint under it (null...
- `EndBody(float end) -> void` — Ends `UiKit.BeginBody`: the body scrolls as far as `end` (the bottom of what you drew, in the same scrolled pixels...
- `FillShown(in UiWidgetState row) -> bool` — The cream focus fill shows on this row (it has the focus and navigation shows): draw its text in `UiToken.FocusInk`...
- `Fit(string text, GameTextStyle style, float size, float width) -> string` — `text`, or its start and "..." when it is wider than `width` pixels.
- `Focus(float x0, float y0, float x1, float y1) -> void` — The focus outline (gold, outside the rectangle) around a hand-drawn control, only while keyboard or controller...
- `Hit(string id, float x0, float y0, float x1, float y1, bool focusNow = false, bool disabled = false) -> (bool Clicked, UiItem Item)` — A clickable area over (`x0`, `y0`)-(`x1`, `y1`) screen pixels that draws nothing itself (you draw the row, then...
- `Icon(string path, float x, float y, float size, Color tint) -> bool` — A white-mask icon of the game's UI art by its configuration's field path ("icons.genericIcons.settings"...
- `IconOr(string path, float x, float y, float size, Color tint) -> void` — `UiKit.Icon`, or Kiln's own emblem in its place (a diamond in a diamond, tinted) when this game build has no such...
- `InspectorFootBottom(UiRect inspector) -> float` — Where the inspector's foot buttons end (screen pixels): `UiKit.InspectorFootUnits` over its bottom.
- `static InspectorFootUnits { get; } -> float` — Units from the inspector's bottom edge to its foot buttons' bottom (`UiKit.InspectorFootBottom`): more than the...
- `InspectorTop(UiRect inspector, UiImage? picture, string caption, string heading) -> float` — `UiKit.InspectorTop` with a picture of yours in the motif instead of a game icon: an item's icon (`Ui.ItemImage`)...
- `InspectorTop(UiRect inspector, string iconPath, string caption, string heading) -> float` — The inspector's head: the motif (the game icon at `iconPath`, or Kiln's emblem, over a warm rule), a gold caption in...
- `ItemSlot(float x0, float y0, float x1, float y1, UiImage? icon, bool selected, in UiItem item, Color? rarity = null, string? corner = null, bool disabled = false) -> bool` — The game's item slot over (`x0`, `y0`)-(`x1`, `y1`) screen pixels, drawn only: `UiDraw.ItemSlotTile`'s look, from...
- `LastButton { get; } -> UiRect` — The rectangle of the last `UiKit.ButtonAt` in screen pixels.
- `LastStepper { get; } -> UiRect` — The rectangle (screen pixels) of the `UiKit.Stepper` drawn last, from its [-] button's left to its [+] button's...
- `LineHeight(GameTextStyle style, float size = 0) -> float` — The height a line of `style` at `size` units (0: the style's) takes in a stack of rows, in pixels: the face's line...
- `LinesIn(float height, GameTextStyle style, float size = 0, float lineGap = 1.3) -> int` — How many lines of a `UiKit.Paragraph` in `style` at `size` units fit in `height` pixels (0 when not one): give it as...
- `Measure(string? text, GameTextStyle style, float size = 0) -> (float Width, float Height)` — The size of styled text in pixels ((0, 0) for null or empty text).
- `ModPicture(string modId, float x, float y, float size) -> bool` — The picture of Kiln mod `modId` (`ModIcons.Of`: its icon, or the Kiln emblem), `size` pixels square at (`x`, `y`)...
- `NavVisible { get; set; } -> bool` — Keyboard or controller navigation shows: a focused row draws the cream focus fill (`UiKit.FillShown`) and...
- `Pair(float x0, float x1, float y, string key, string value, UiToken valueInk = UiToken.Ink, float height = 42) -> float` — A key on the left (secondary colour) and a value on the right over a hairline, `height` units tall (style.css...
- `Paragraph(float x, float y, float width, string? text, GameTextStyle style, float size = 0, UiToken? ink = null, int maxLines = 2147483647, float lineGap = 1.3) -> float` — A paragraph wrapped at `width` pixels from (`x`, `y`); answers its height in pixels.
- `RangeText(UiScrollList list) -> string` — The range counter of a list in the player's language, as Kiln's lists show it: "12-19 of 46" for the rows in view...
- `Rect(float x0, float y0, float x1, float y1, Color color, float thickness = 0) -> void` — A rectangle filled with `color`, or its outline `thickness` pixels wide.
- `RowInk(in UiWidgetState row, UiToken normal = UiToken.Ink) -> UiToken` — The colour token for text you draw over a row (`UiKit.FillShown`): `normal` on the plain row; on the cream focus...
- `Rule(float x0, float x1, float y, UiToken token = UiToken.Rule, float alpha = 1) -> void` — A hairline (one unit, at least one pixel) across (`x0`, `x1`) at `y`.
- `Scale { get; } -> float` — Pixels per UI unit this frame.
- `ScrollRail(float x, float y0, float y1, float scroll, float scrollMax) -> void` — The thin scroll rail with the game's gold thumb at `x` (its left) beside a region you scroll yourself, from `y0` to...
- `static SectionGapUnits { get; } -> float` — Units between an inspector's paragraph and its next `UiKit.Divider`.
- `Split(UiRect area) -> (UiRect Book, UiRect Inspector)` — Kiln's split of a work area: the list book on the left and the framed inspector on the right (1.46 : 0.87 with a...
- `Stepper(string id, float x, float y, ref long value, long min, long max, UiStepperOptions options = default(UiStepperOptions)) -> bool` — The amount stepper at (`x`, `y`) screen pixels: a [-] button, the amount on a sunken plate, a [+] button.
- `StepperWidth(string text, UiStepperOptions options = default(UiStepperOptions)) -> float` — The width in pixels a `UiKit.Stepper` takes with `text` on its plate (the amount as it will show), for laying out...
- `Text(float x, float y, string? text, GameTextStyle style, float size = 0, UiToken? ink = null, TextAlign align = TextAlign.Left, UiLayer layer = UiLayer.Window) -> void` — Styled text in the game's type (`UiDraw.StyledText`) at (`x`, `y`) screen pixels, its top; `size` in units (0: the...
- `TextGrow { get; } -> float` — How much the player's text scale grows rows that hold text: 1 at 100 % and below, 1.4 at 140 %.
- `Tile(float x0, float y0, float x1, float y1, bool selected, in UiItem item) -> bool` — A boxed record tile drawn by hand (Kiln's Conflicts and Server records): the panel ground, hover and selected...
- `Tip(float x, float y, string text, float right) -> void` — A tip with `text` whole, over everything, its top left at (`x`, `y`) and kept left of `right`: the name a row had to...
- `TokenColor(UiToken token, float alpha = 1) -> Color` — A colour token's colour, its alpha times `alpha` (0 to 1).
- `Tokens { get; } -> UiTokens` — The tokens in effect when the frame began (`UiGameLook.Tokens`).
- `U(float units) -> float` — `units` UI units in pixels.

## UiLabelEdit `0.2.3` — A label edit: `UiLabelMode.Set` needs a `Text`, the other modes take none.
- `UiLabelEdit(UiLabelMode Mode, UiText? Text = null)`
- `Mode { get; init; } -> UiLabelMode` — What to do with the label.
- `Text { get; init; } -> UiText?` — The text for `UiLabelMode.Set`; null for the other modes.

## UiLabelMode `0.2.3` — What a provider does with the label of the detail bar.
enum: Keep, Set, Clear, Game

## UiLayer — Where `UiDraw.DrawRect` draws.
enum: Window, Background, Foreground

## UiLetterBoard `1.0.0` — Text entry with a controller: the design's letter board for a search or a short text, drawn into the current window (a dialog of your own: open it when a controller...
- `UiLetterBoard(int maxBytes = 100)` — A board for texts of at most `maxBytes` UTF-8 bytes (1 to 65536; the design's search takes 100, its greeting 80).
- `Backspace() -> bool` — Takes the last character off (a whole one: an accented letter or an emoji typed on a keyboard too).
- `Capitals { get; set; } -> bool` — The letter keys type capitals (the default; Shift or LT switches).
- `Clear() -> bool` — Empties the text.
- `Close() -> void` — Closes the board without an answer (your window closed it another way): Escape and B are the window's again from the...
- `const Columns = 8 -> int` — Keys to a row.
- `Draw(UiDraw ui, string submitLabel) -> UiLetterBoardResult` — Draws the board into the current window at the cursor: the text, the keys and the actions, with `submitLabel` on the...
- `IsOpen { get; } -> bool` — The board is showing: `UiLetterBoard.Open` was called or it was drawn, and it has not answered...
- `static Letters { get; } -> string` — The board's keys in order, row by row (`UiLetterBoard.Columns` to a row): A to Z, 0 to 9, then . , ! ?.
- `MaxBytes { get; } -> int` — The longest text in UTF-8 bytes.
- `Open(string text = "") -> void` — Starts with `text`; the next `UiLetterBoard.Draw` puts the focus on the first key.
- `Press(char key) -> bool` — One of the board's keys (a letter types in the board's case, see `UiLetterBoard.Capitals`) or a space.
- `Text { get; set; } -> string` — The text.

## UiLetterBoardResult `1.0.0` — What `UiLetterBoard.Draw` saw this frame.
enum: None, Changed, Submitted, Cancelled

## UiListRange `1.0.0` — A run of rows of a `UiScrollList` (`UiScrollList.Visible`): `foreach (var i in list.Visible) ...` visits `UiListRange.First` to `UiListRange.Last`; an empty run...
- `Contains(int row) -> bool` — Whether `row` is in the run.
- `Count { get; } -> int` — How many rows: `UiListRange.Last` - `UiListRange.First` + 1, or 0.
- `First { get; } -> int` — The first row, -1 when the run is empty.
- `GetEnumerator() -> UiListRange.Enumerator` — The rows in order, for `foreach`.
- `Last { get; } -> int` — The last row (inclusive), -1 when the run is empty.

## UiListRange.Enumerator `1.0.0` — Visits the rows of a `UiListRange` (no allocation).
- `Current { get; } -> int` — The row.
- `MoveNext() -> bool` — Moves to the next row; false after the last.

## UiLook `0.2.8` — The player's choice of look for Kiln's UI (kiln.json `ui.look`).
enum: Game, Translucent, Kiln, Theme

## UiMenuPageContext `1.0.0` — What your page knows about the Kiln menu and tells it, this frame (`UiMenuSection.Draw`, `UiMenuSection.Back`).
- `Close() -> void` — Closes the Kiln menu (after this frame): a row that opens a window of your own.
- `Content { get; } -> UiRect` — The area your page draws in, in screen pixels: the work area right of the rail, inside the panel's padding when...
- `FirstShown { get; } -> bool` — True on the first frame the section shows after the menu opened on it, the player switched to it, or...
- `Focused(string key) -> void` — Tells the shell that the control `key` has the focus: remembered for this section and route, asked for again when...
- `Gamepad { get; } -> bool` — The player used a controller last (draw its glyphs, a larger focus).
- `HoldKeys() -> void` — A text field or a key capture of your page has the keyboard this frame: the shell leaves Q / E, LB / RB and Back to it.
- `ModalUp { get; } -> bool` — A confirmation of Kiln is up over your page this frame and has the input: act on no key or button you read yourself.
- `ModId { get; } -> string` — The mod the section belongs to (the id given to `Ui.AddMenuSection`).
- `NavVisible { get; } -> bool` — Keyboard or controller navigation is in use: focused rows draw their focus fill.
- `PopToRoot() -> void` — Back to your page's root route.
- `Push(string route) -> void` — Goes one level deeper in your page (a detail view); Back pops it.
- `Route { get; } -> string` — Your page's route: "" at its root, else what it pushed last (`UiMenuPageContext.Push`).
- `Scale { get; } -> float` — Pixels per UI unit (the game's pixels per unit times the player's Kiln size).
- `SectionId { get; } -> string` — The section's `UiMenuSection.Id` (`"main"` when none was given).
- `U(float units) -> float` — `units` UI units in pixels.
- `WantsDefaultFocus() -> bool` — True once when the shell wants your page's default control focused (nothing remembered, or that control is gone).
- `WantsFocus(string key) -> bool` — True once when the shell wants the control `key` focused (the one your page reported with...

## UiMenuSection `1.0.0` — A section a mod adds to the Kiln menu's rail (`Ui.AddMenuSection`): a row with your icon and `UiMenuSection.Title` under the rail's "Mods" caption, and your page in...
- `Back { get; init; } -> Func<UiMenuPageContext, bool>?` — B / Esc / the Back hint, asked before the shell's own steps: answer true when the press closed something of your...
- `Badge { get; init; } -> Func<int>?` — A small number at the rail row's end (things waiting for the player), 0 for none.
- `Draw { get; init; } -> Action<UiDraw, UiMenuPageContext>?` — Draws your page, every frame it is shown.
- `Hidden { get; init; } -> Action?` — Your page stopped being shown: another section, the menu closed, or the section was removed.
- `Hints { get; init; } -> Func<IReadOnlyList<UiHint>>?` — Your page's hints for the hint bar this frame, left to right (Search, a page action ...).
- `Icon { get; init; } -> ModIcon?` — The picture on the rail row; null: your mod's icon (`ModIcons.Of`).
- `Id { get; init; } -> string?` — Tells your sections apart (`Ui.OpenMenuSection`); never shown to the player.
- `Open { get; init; } -> Func<string, bool>?` — Shows a place in your page that `Ui.OpenMenuSection` named (its `target`): push a route, select a row.
- `Order { get; init; } -> int` — Where the row goes among the mods' sections: lower first; the same order in the order they were added.
- `Panel { get; init; } -> bool` — True (the default): Kiln draws the page's surface (the panel of Kiln's own pages) and gives your drawing its padding...
- `Title { get; init; } -> string` — The row's words on the rail, in the player's language (a word or two: the rail is narrow and a longer title is cut...

## UiMenuSectionHandle `1.0.0` — The answer of `Ui.AddMenuSection`: Dispose removes the section.
- `Added { get; } -> bool` — True when the section was added (it shows until Dispose or your mod unloads).
- `Dispose() -> void` — Removes the section (nothing when it was refused or is already gone).
- `RefusedReason { get; } -> string?` — Why the section was not added, in a sentence; null when it was.

## UiMetric `1.0.0` — A size of Kiln's game look in UI units (pixels at 1920x1080 and scale 1; times `UiScaleInfo.Scale` on screen).
enum: Space1, Space2, Space3, Space4, Space5, Space6, PanelPadding, Gutter, RailGap, OuterInset, SidebarWidth, SidebarRow, LibraryRow, PropertyRow, HeaderHeight, FooterHeight, ControlHeight, ButtonHeight, FocusWidth, FocusOffset, KeycapRadius, CornerRadius, ScrollMinThumb, CutFade, ListIcon, ScrollbarWidth, FrameEdge, ButtonEdge, SelectedBar, WorkMaxWidth, Hairline

## UiMotion `1.0.0` — A motion token: durations in milliseconds, travel in UI units.
enum: OpenMs, CloseMs, SectionMs, HoverMs, PressMs, NoticeInMs, NoticeHoldMs, NoticeOutMs, HoverSoundMs, OpenTravel, SectionTravel, PressTravel, NoticeTravel

## UiMouseButton — A mouse button for `UiDraw.ItemClicked`.
enum: Left, Right, Middle

## UiNineSliceOptions `1.0.0` — How `UiDraw.NineSlice` and `UiDraw.NineSliceImage` cut and draw an image.
- `Border { get; init; } -> (float Left, float Top, float Right, float Bottom)` — Where the source is cut, as fractions of the source: left, top, right, bottom.
- `Edge { get; init; } -> (float Left, float Top, float Right, float Bottom)` — How thick each border is drawn, in pixels.
- `FlipX { get; init; } -> bool` — Mirrored left to right.
- `FlipY { get; init; } -> bool` — Mirrored top to bottom.
- `NoCenter { get; init; } -> bool` — Only the border: a frame over something else.
- `Scale { get; init; } -> float` — With no `UiNineSliceOptions.Edge`: drawn pixels per source pixel (0 = 1).
- `Source { get; init; } -> (float U0, float V0, float U1, float V1)` — The source rectangle in the image, 0 to 1 (all 0: the whole image).
- `Stretch { get; init; } -> bool` — One piece, ignoring any border: a tinted mask, a gradient, a glow.

## UiPadButton `1.0.0` — A controller button by its position, as the game names them (`UiGameLook.PadGlyph`).
enum: FaceBottom, FaceRight, FaceLeft, FaceTop, ShoulderLeft, ShoulderRight, TriggerLeft, TriggerRight, View, Menu, Dpad, DpadUp, DpadDown, DpadLeft, DpadRight, DpadVertical, DpadHorizontal, LeftStick, LeftStickPress, LeftStickVertical, LeftStickHorizontal, RightStick, RightStickPress, RightStickVertical, RightStickHorizontal

## UiPadFamily `1.0.0` — A controller family whose button pictures `UiGameLook.PadGlyph` draws.
enum: Current, Xbox, PlayStation, Switch

## UiPalette `0.2.8` — The colours of a look by role (`UiDraw.Palette`): draw your own shapes and text in the look in use.
- `UiPalette()`
- `UiPalette(Color Text, Color TextMuted, Color WindowBackground, Color PanelBackground, Color FrameBackground, Color Border, Color Accent, Color Button, Color Header, Color Attention, Color Warning, Color Ok)`
- `Accent { get; init; } -> Color` — Check marks, slider grabs, the chosen tab's line, the focus outline, a held button (`UiThemeRole.Accent`).
- `Attention { get; init; } -> Color` — A status colour for your own drawing (`UiThemeRole.Attention`).
- `Border { get; init; } -> Color` — Outlines, separators, table lines (`UiThemeRole.Border`).
- `Button { get; init; } -> Color` — Buttons (`UiThemeRole.Button`).
- `FrameBackground { get; init; } -> Color` — Text fields, check boxes, slider tracks, idle tabs (`UiThemeRole.FrameBackground`).
- `Header { get; init; } -> Color` — Chosen and hovered rows, collapsing headers (`UiThemeRole.Header`).
- `Ok { get; init; } -> Color` — A status colour: fine (`UiThemeRole.Ok`).
- `PanelBackground { get; init; } -> Color` — Child regions and tiles, the chosen tab, table headers (`UiThemeRole.PanelBackground`).
- `Text { get; init; } -> Color` — Text (`UiThemeRole.Text`).
- `TextMuted { get; init; } -> Color` — Disabled and secondary text (`UiThemeRole.TextMuted`).
- `this[UiThemeRole role] { get; } -> Color` — The colour of `role`.
- `Warning { get; init; } -> Color` — A status colour: a problem (`UiThemeRole.Warning`).
- `WindowBackground { get; init; } -> Color` — Windows, title bars and pop-ups (`UiThemeRole.WindowBackground`).

## UiPanelStyle `1.0.0` — How a panel is drawn (`UiDraw.BeginGamePanel`).
enum: Plain, Framed, Book

## UiPlacement `0.2.20` — Where a Kiln screen or window was drawn last (`UiScreen.Placement`, `UiWindow.Placement`).
- `Bottom { get; init; } -> float` — The bottom edge, as a fraction of the viewport's height.
- `Equals(UiPlacement other) -> bool`
- `Height { get; init; } -> float` — The height in pixels at UI scale 1.
- `Left { get; init; } -> float` — The left edge, as a fraction of the viewport's width.
- `static operator !=(UiPlacement left, UiPlacement right) -> bool`
- `static operator ==(UiPlacement left, UiPlacement right) -> bool`
- `Right { get; init; } -> float` — The right edge, as a fraction of the viewport's width.
- `Top { get; init; } -> float` — The top edge, as a fraction of the viewport's height.
- `Width { get; init; } -> float` — The width in pixels at UI scale 1.
- `X { get; init; } -> float` — The centre, as a fraction of the viewport's width.
- `Y { get; init; } -> float` — The centre, as a fraction of the viewport's height.

## UiPlayerLook `0.2.8` — The player's look setting (`Themes.Player`; read only: the player chooses).
- `UiPlayerLook()`
- `UiPlayerLook(UiLook Look, string? ThemeId, float Background, float Opacity, float Scale)`
- `Background { get; init; } -> float` — The translucent look's window background opacity (0.1 to 1).
- `Look { get; init; } -> UiLook` — The look.
- `Opacity { get; init; } -> float` — Kiln's whole overlay, text included (0.3 to 1).
- `Scale { get; init; } -> float` — The overlay's size on top of the display's scale (0.75 to 1.5).
- `ThemeId { get; init; } -> string?` — With `UiLook.Theme`: the theme's `UiTheme.Id`, else null.

## UiProviderDecision `0.2.3` — A provider's answer.
- `UiProviderDecision(bool Ok, string? Reason, UiBarEdit Edit)`
- `Edit { get; init; } -> UiBarEdit` — What to change; `UiBarEdit.None` changes nothing.
- `Ok { get; init; } -> bool` — True to commit the edit (or pass the value on with `UiBarEdit.None`); false to refuse.
- `static readonly Pass -> UiProviderDecision` — Change nothing.
- `Reason { get; init; } -> string?` — Why it refused; null when `UiProviderDecision.Ok`.
- `static Refuse(string reason) -> UiProviderDecision` — Refuse, saying why (for the log and the event).
- `static Replace(UiBarEdit edit) -> UiProviderDecision` — Commit `edit`.

## UiRect `0.2.3` — A rectangle (game UI units or pixels, as the property says).
- `UiRect()`
- `UiRect(float X, float Y, float Width, float Height)`
- `Height { get; init; } -> float` — The height.
- `Width { get; init; } -> float` — The width.
- `X { get; init; } -> float` — The left edge.
- `Y { get; init; } -> float` — The top edge.

## UiRowContent `1.0.0` — A library row's content (`UiDraw.ListRow`): an icon, the name, a second line, a right-aligned text and a state badge.
- `Badge { get; init; } -> string?` — The state badge's words (On, Off, Error, Needs restart); null or empty: no badge.
- `Chevron { get; init; } -> bool` — A ">" at the right end: the row opens something.
- `Height { get; init; } -> float` — The row's height in UI units; 0: the list's row height (outside a list: the library row, 82 units).
- `Icon { get; init; } -> UiImage?` — The icon: a mod's icon, an image of the mod's own (`Ui.LoadImage`) or an item's icon (`Ui.ItemImage`); null: none.
- `SmallIcon { get; init; } -> bool` — The icon at text height (a compact list), not in the 56-unit slot.
- `Subtitle { get; init; } -> string?` — The second line (author and engine); null or empty: one line.
- `Title { get; init; } -> string?` — The name.
- `Tone { get; init; } -> UiTone` — The badge's tone.
- `Trailing { get; init; } -> string?` — Right-aligned text (the installed version); null or empty: none.

## UiScaleInfo `1.0.0` — The one UI scale of Kiln's game look (`UiGameLook.Scale`).
- `UiScaleInfo()`
- `UiScaleInfo(float Scale, float PixelsPerUnit, float GameScale, float PlayerScale, float TextScale, float CanvasWidth, float CanvasHeight, bool FromGame)`
- `CanvasHeight { get; init; } -> float` — The game's canvas height in UI units.
- `CanvasWidth { get; init; } -> float` — The game's canvas width in UI units.
- `FromGame { get; init; } -> bool` — True when read from the game's UI this second; false: min(width / 1920, height / 1080).
- `GameScale { get; init; } -> float` — The game's UI-scale setting as a factor (above 1: the game draws its UI larger).
- `PixelsPerUnit { get; init; } -> float` — The game's own pixels per UI unit (its 1920x1080 canvas and UI-scale setting).
- `PlayerScale { get; init; } -> float` — Kiln's own size setting.
- `Scale { get; init; } -> float` — Pixels per UI unit: the game's pixels per unit times the player's Kiln size.
- `TextScale { get; init; } -> float` — The player's text-scale step.

## UiScreen — A full screen of a mod: a menu with lists, buttons, sliders, text fields and images.
- `Close() -> void` — Closes the screen, if it is open.
- `Closed -> Action?` — Runs (as the owning mod, on the thread that closed it) when the screen closes.
- `Dispose() -> void` — Removes the screen (also done when the owning mod unloads).
- `IsOpen { get; } -> bool` — The screen is open now.
- `MoveTo(float x, float y, float pivotX = 0.5, float pivotY = 0.5) -> void` `0.2.20` — Moves the screen: the point (`pivotX`, `pivotY`) of the screen (0.5, 0.5 = its centre; 0, 0 = its top left corner)...
- `Open() -> void` — Opens the screen (does nothing when it is open, removed, or the overlay does not draw).
- `Opened -> Action?` — Runs when the screen opens.
- `Options { get; } -> UiScreenOptions` — The options the screen was created with.
- `Placement { get; } -> UiPlacement?` `0.2.20` — Where the screen was drawn last (fractions of the viewport, sizes at UI scale 1); null before its first frame, and...
- `Resize(float width, float height) -> void` `0.2.20` — Resizes the screen to `width` x `height` pixels at UI scale 1 (the units of `UiScreenOptions.Width`), at most the...
- `Title { get; set; } -> UiText` — The title shown in the title bar.
- `Toggle() -> void` — Opens the screen if it is closed, closes it if it is open.

## UiScreenKey `0.2.3` — The part of the game screen a presentation identity names: no frame number, language or thread.
- `UiScreenKey()`
- `UiScreenKey(GameUiState State, HudScreen Hud, byte Crafting, uint Station)`
- `Crafting { get; init; } -> byte` — The game's crafting state byte of the screen; 0 when no crafting menu is open.
- `Hud { get; init; } -> HudScreen` — The open game screen (see `GameScreen.Hud`).
- `State { get; init; } -> GameUiState` — The game's top-level UI state.
- `Station { get; init; } -> uint` — The `keen::WorkshopId` of the crafting menu's station; 0 for the player's own crafting.

## UiScreenOptions — Options of a `UiScreen`.
- `ClassicLook { get; init; } -> bool` `1.0.0` — Draws the screen as Kiln drew screens before 0.2.0-dev.32.2, as it still draws those of mods made for an older mod...
- `CloseButton { get; init; } -> bool` — A close button (X) in the title bar.
- `CloseOnEscape { get; init; } -> bool` — Escape closes the screen (the top one first).
- `DimBackground { get; init; } -> bool` — Darken the game behind the screen.
- `FullScreen { get; init; } -> bool` — The whole display: no title bar, not movable or resizable, no frame (Width and Height are ignored).
- `Height { get; init; } -> float` — Size in pixels at UI scale 1, centred on the screen (or at `UiScreenOptions.Position`).
- `PlacementId { get; init; } -> string?` `0.2.20` — The id the remembered placement is kept under, unique among your mod's screens; null = the title in English...
- `Position { get; init; } -> (float X, float Y)?` `0.2.20` — Where the screen opens: its centre, as a fraction of the viewport (0..1, as `UiWindowOptions.Position`); null = the...
- `RememberPlacement { get; init; } -> bool` `0.2.20` — Kiln remembers where the player left the screen (and its size, when `UiScreenOptions.Resizable`), per mod and...
- `Resizable { get; init; } -> bool` — Whether the player can resize the screen.
- `Style { get; init; } -> UiStyle` — The screen's look; `UiStyle.Player` by default (the game's look unless the player chose another; before...
- `Theme { get; init; } -> UiTheme?` `0.2.8` — Your own theme for the screen (`Themes.Define`), over `UiScreenOptions.Style`.
- `TitleBar { get; init; } -> bool` — Whether the screen has a title bar.
- `TitleMark { get; init; } -> UiTitleMark?` `1.0.0` — The picture at the start of the title row when the window wears the game look's frame: `UiTitleMark.OwnerIcon` (the...
- `Width { get; init; } -> float` — Size in pixels at UI scale 1, centred on the screen (or at `UiScreenOptions.Position`).

## UiScrollList `1.0.0` — A virtualised scroll list in Kiln's game look (the Mods library, the Settings directory): the game's gold thumb on its dark rail, fades at a cut edge, the wheel and...
- `UiScrollList()` — A list with nothing selected.
- `AtBottom { get; } -> bool` — The last row's bottom is in view (no fade at the bottom).
- `AtTop { get; } -> bool` — The first row's top is in view (no fade at the top).
- `Begin(UiDraw ui, string id, int count, float rowUnits) -> bool` — Starts the list: `count` rows of `rowUnits` UI units each (82: the library row) in the space left in the current...
- `Captions { get; } -> IReadOnlyList<int>` — The caption rows, ascending.
- `Count { get; } -> int` — The row count the last `UiScrollList.Begin` had.
- `End() -> void` — Ends a list `UiScrollList.Begin` returned true for (the rail, the fades, the selection's keys).
- `Fits { get; } -> bool` — Every row fits: no rail.
- `Focused { get; } -> bool` — The list has keyboard or controller focus.
- `FullyVisible { get; } -> UiListRange` — The rows fully in view.
- `IsCaption(int row) -> bool` — Whether `row` is a section caption (`UiScrollList.SetCaptions`).
- `Reveal() -> void` — The next `UiScrollList.Begin` scrolls `UiScrollList.Selected` fully into view.
- `RowHeight { get; } -> float` — One row's height in pixels.
- `Scroll { get; } -> float` — The scroll offset in UI units (kept per id across frames and sections).
- `Scrolled { get; } -> bool` — The list moved this frame.
- `ScrollMax { get; } -> float` — The largest scroll offset in UI units.
- `ScrollToTop() -> void` — The next `UiScrollList.Begin` starts at the first row and selects it (the search or a filter changed).
- `Selected { get; set; } -> int` — The selected row, -1 for none.
- `SelectionMoved { get; } -> bool` — `UiScrollList.Selected` changed this frame (keys, a click, free scrolling): refresh what shows the selection.
- `SetCaptions(IEnumerable<int>? rows) -> void` — Names the rows that are section captions (`UiDraw.ListCaption`): the arrows, the d-pad, free scrolling and...
- `Visible { get; } -> UiListRange` — The rows in view, partly visible ones included: draw these.

## UiSelectableFlags — Flags of the sized `UiDraw.Selectable`.
enum: None, SpanAllColumns, AllowDoubleClick, Disabled, AllowOverlap, Highlight

## UiSettingsAction `1.0.0` — One button of a mod's action row in Settings (`UiSettingsActions`).
- `UiSettingsAction(string label, Action onClick)` — A button with `label` that runs `onClick`.
- `Enabled { get; init; } -> Func<bool>?` — Asked each frame the row is drawn: false shows the button disabled (nothing to restore yet).
- `Kind { get; init; } -> UiButtonKind` — Which stone: `UiButtonKind.Primary` (gold) for the row's main action, the plain stone (`UiButtonKind.Secondary`, the...
- `Label { get; } -> string` — The button's words.
- `OnClick { get; } -> Action` — What the button does (see the constructor).

## UiSettingsActions `1.0.0` — A mod's row of action buttons under its settings in the Kiln menu (`Ui.AddSettingsActions`; plate 17 of the design)...
- `Buttons { get; init; } -> IReadOnlyList<UiSettingsAction>` — The buttons, left to right.
- `Caption { get; init; } -> string?` — The row's caption; null: "\<mod name> actions".
- `Description { get; init; } -> string?` — One line saying what the buttons do; null: none.
- `Status { get; init; } -> Func<string?>?` — Asked each frame the row is drawn: a short status line under the buttons ("Nearby lanterns .

## UiSliderScale `1.0.0` — How a `UiDraw.ValueSlider`'s track maps to its values: linear, logarithmic (each tenfold the same length of track: 1, 10, 100, 1,000 at quarters), or piecewise...
- `DisplayName { get; } -> string` — The scale's kind in words ("Linear", "Logarithmic", "Piecewise"), for a log line or a tip.
- `static Linear(float min, float max) -> UiSliderScale` — The ordinary slider from `min` to `max`.
- `static Log(float min, float max) -> UiSliderScale` — A logarithmic track from `min` to `max` (both above 0): every tenfold takes the same length of track, so 1..100,000...
- `Max { get; } -> float` — The value at the track's right end.
- `Min { get; } -> float` — The value at the track's left end.
- `static Piecewise(IReadOnlyList<(float Position, float Value)> points) -> UiSliderScale` — A track through `points`: each a place of the track (0 to 1) and the value shown there, linear between two.
- `Points { get; } -> IReadOnlyList<(float Position, float Value)>` — The points of the scale: each place of the track (0 at the left end, 1 at the right) and the value shown there, both...
- `ToPosition(float value) -> float` — The place of the track (0 to 1) that shows `value` (0 below `UiSliderScale.Min` or NaN, 1 above `UiSliderScale.Max`...
- `ToValue(float position) -> float` — The value the track shows at `position` (0 to 1; outside: the end's value).

## UiSortDirection `1.0.0` — Which way a sortable table's column sorts (`UiDraw.TableSort`).
enum: Ascending, Descending

## UiSound `1.0.0` — One of the game's own UI sounds (`UiGameLook.PlaySound`).
enum: Hover, Focus, Click, Confirm, Back, Cancel, Error, Open, Close, Tab, Pane, Toggle, Slider, Notice, TextEnter, TextDelete, SideIn, SideOut

## UiStatus — Diagnostics of the overlay (`Ui.Status`).
- `UiStatus()`
- `UiStatus(bool Hooked, bool Device, bool Swapchain, bool Window, uint Width, uint Height, uint Format, long Presents, long FramesDrawn, double FrameMs, float Scale, string Error)`
- `Device { get; init; } -> bool` — The game's Vulkan device has been seen.
- `Error { get; init; } -> string` — The last overlay error; empty when there is none.
- `Format { get; init; } -> uint` — The Vulkan format (`VkFormat`) of the swapchain.
- `FrameMs { get; init; } -> double` — CPU time of the last overlay frame in milliseconds (the UI, the callbacks, recording and submitting).
- `FramesDrawn { get; init; } -> long` — Presents the overlay drew into.
- `Height { get; init; } -> uint` — The swapchain's height in pixels.
- `Hooked { get; init; } -> bool` — The Vulkan hooks are installed.
- `Presents { get; init; } -> long` — Game presents seen.
- `Scale { get; init; } -> float` — The UI scale (DPI).
- `Swapchain { get; init; } -> bool` — A swapchain of the game window exists.
- `Width { get; init; } -> uint` — The swapchain's width in pixels.
- `Window { get; init; } -> bool` — The game window's message handling is hooked.

## UiStepper `1.0.0` — The stepper's arithmetic (`UiKit.Stepper`), for a mod that steps an amount its own way (a key of its own, a pad shortcut): the next value, whether a way is open, the...
- `static CanStep(long value, bool up, long min, long max) -> bool` — A step that way changes `value`: false at that end of `min`..`max` (the stepper dims that button).
- `static Next(long value, bool up, long min, long max, long step = 0, UiStepSize size = UiStepSize.Normal) -> long` — The value one press makes from `value`, kept in `min`..`max`.
- `static RoundStep(long value) -> long` — The round step at `value` (its size): 1 below 10, 5 below 100, 50 below 1,000, 500 below 10,000, then 5,000...
- `static SizeOf(KeyMods mods, float leftTrigger, float rightTrigger) -> UiStepSize` — The step size the keys and triggers held now ask for: Ctrl or both triggers (pulled past half) a hundred, Shift or...

## UiStepperOptions `1.0.0` — How a `UiKit.Stepper` steps and looks: `new() { Step = 5, Tip = "Crafts to keep" }`.
- `Compact { get; init; } -> bool` — The smaller buttons (40 units tall, as a compact `UiDraw.ActionButton`), for an inspector.
- `Disabled { get; init; } -> bool` — Neither button takes input (both dimmed) and the amount is drawn muted.
- `PlateWidth { get; init; } -> float` — The plate's least width in UI units (0: 128); it grows to its text.
- `Step { get; init; } -> long` — One step (above 0).
- `Text { get; init; } -> string?` — The text on the plate between the buttons ("1.2k", "3 stacks").
- `Tip { get; init; } -> string?` — The words of the tip over both buttons (what the amount is); Kiln adds the big-step keys to it.

## UiStepSize `1.0.0` — How far one press of a `UiKit.Stepper` goes: one step, ten, or a hundred.
enum: Normal, Big, Huge

## UiStyle — The look of a Kiln window or screen.
enum: Kiln, Game, Player `0.2.8`

## UiStyleVar — A spacing or rounding of the current look (`UiDraw.PushVar`); pixels (multiply by `UiDraw.Scale`), the `Align` ones 0..1.
enum: WindowPadding, FramePadding, ItemSpacing, ItemInnerSpacing, FrameRounding, FrameBorderSize, ChildRounding, ChildBorderSize, SelectableTextAlign, ButtonTextAlign, ScrollbarSize, WindowBorderSize

## UiTableColumn `0.2.60` — A column of a table (`UiDraw.BeginTableWith`).
- `UiTableColumn(string Name, float Width = 0, UiColumnSizing Sizing = UiColumnSizing.Stretch, TextAlign HeaderAlign = TextAlign.Left, bool NoResize = false)`
- `HeaderAlign { get; init; } -> TextAlign` — Where the header sits in its column: left (the default), centre or right.
- `Name { get; init; } -> string` — The header text; ImGui's "##" id rule applies (the text after "##" is not shown).
- `NoResize { get; init; } -> bool` — The player cannot drag this column's edge.
- `Sizing { get; init; } -> UiColumnSizing` — How the column takes its width: `UiColumnSizing.Stretch` (the default) or `UiColumnSizing.Fixed`.
- `Sortable { get; init; } -> bool` `1.0.0` — False: the player cannot sort by this column (an actions column, say) - its header carries no sort arrow and...
- `Width { get; init; } -> float` — Fixed: the width in UI units (pixels at UI scale 1, times `UiDraw.Scale`), 0 = fits its header and cells.

## UiTableOptions `0.2.60` — How `UiDraw.BeginTableWith` draws a table.
- `HeaderRow { get; init; } -> bool` — Kiln draws the header row from the columns' names (the default).
- `Sortable { get; init; } -> bool` `1.0.0` — Sortable headers: the player clicks one to sort the table by it and clicks it again to reverse the direction (Dear...

## UiTableSort `1.0.0` — A sortable table's current sort (`UiDraw.TableSort`).
- `UiTableSort()`
- `UiTableSort(int Column, UiSortDirection Direction, bool Changed)`
- `Changed { get; init; } -> bool` — True on every read in the frame the table first answers this sort - the player clicked a header, or this is the...
- `Column { get; init; } -> int` — The sorted column's index, in the `UiTableColumn` order the table was begun with.
- `Direction { get; init; } -> UiSortDirection` — Which way the column sorts.

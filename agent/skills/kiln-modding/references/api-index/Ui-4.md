# Ui (Kiln.Ui): part 4 of 4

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
enum: Tab, Left, Right, Up, Down, PageUp, PageDown, Home, End, Enter, Escape, Backspace, F, GamepadLB, GamepadRB, GamepadX, GamepadY, GamepadStart, GamepadBack

## UiLabelEdit `0.2.3` — A label edit: `UiLabelMode.Set` needs a `Text`, the other modes take none.
- `UiLabelEdit(UiLabelMode Mode, UiText? Text = null)`
- `Mode { get; init; } -> UiLabelMode` — What to do with the label.
- `Text { get; init; } -> UiText?` — The text for `UiLabelMode.Set`; null for the other modes.

## UiLabelMode `0.2.3` — What a provider does with the label of the detail bar.
enum: Keep, Set, Clear, Game

## UiLayer — Where `UiDraw.DrawRect` draws.
enum: Window, Background, Foreground

## UiLook `0.2.8` — The player's choice of look for Kiln's UI (kiln.json `ui.look`).
enum: Game, Translucent, Kiln, Theme

## UiMouseButton — A mouse button for `UiDraw.ItemClicked`.
enum: Left, Right, Middle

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
- `Width { get; init; } -> float` — Size in pixels at UI scale 1, centred on the screen (or at `UiScreenOptions.Position`).

## UiSelectableFlags — Flags of the sized `UiDraw.Selectable`.
enum: None, SpanAllColumns, AllowDoubleClick, Disabled, AllowOverlap, Highlight

## UiSortDirection `upcoming` — Which way a sortable table's column sorts (`UiDraw.TableSort`).
enum: Ascending, Descending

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
- `Sortable { get; init; } -> bool` `upcoming` — False: the player cannot sort by this column (an actions column, say) - its header carries no sort arrow and...
- `Width { get; init; } -> float` — Fixed: the width in UI units (pixels at UI scale 1, times `UiDraw.Scale`), 0 = fits its header and cells.

## UiTableOptions `0.2.60` — How `UiDraw.BeginTableWith` draws a table.
- `HeaderRow { get; init; } -> bool` — Kiln draws the header row from the columns' names (the default).
- `Sortable { get; init; } -> bool` `upcoming` — Sortable headers: the player clicks one to sort the table by it and clicks it again to reverse the direction (Dear...

## UiTableSort `upcoming` — A sortable table's current sort (`UiDraw.TableSort`).
- `UiTableSort()`
- `UiTableSort(int Column, UiSortDirection Direction, bool Changed)`
- `Changed { get; init; } -> bool` — True on every read in the frame the table first answers this sort - the player clicked a header, or this is the...
- `Column { get; init; } -> int` — The sorted column's index, in the `UiTableColumn` order the table was begun with.
- `Direction { get; init; } -> UiSortDirection` — Which way the column sorts.

## UiText — A text in several languages: Kiln shows the one for the game's text language (exact key like "pt-br", then the primary language "pt", then "en", then "*").
- `UiText(IReadOnlyDictionary<string, string> texts)` — A text per language: the keys are language keys ("en", "pt-br") or `*` for any language.
- `UiText(string text)` — A text that is the same in every language.
- `For(string languageKey) -> string` — The text for a game language key ("de-de", "en-us"; see `GameLanguage`).
- `static implicit operator UiText(string text) -> UiText` — A plain string as a text for every language.
- `Languages { get; } -> IReadOnlyCollection<string>` — The languages given ("en", "de", "*", ...).
- `static Of(params (string Language, string Text)[] texts) -> UiText` — `UiText.Of(("en", "Mods"), ("de", "Mods"), ("fr", "Mods"))`.

## UiTextFieldFlags `0.2.17` — How `UiDraw.TextField` behaves.
enum: None, EnterReturns, ReadOnly, Multiline, Password `0.2.30`

## UiTheme `0.2.8` — A mod's theme (`Themes.Define`): give it to your windows (`UiWindowOptions.Theme`, `UiScreenOptions.Theme`, `CraftingPanelOptions.Theme`) or use it inside your own...
- `Base { get; } -> UiStyle` — What it starts from (`UiStyle.Game` or `UiStyle.Kiln`).
- `DisplayName { get; } -> UiText` — Its name in Kiln's Look list.
- `Dispose() -> void` — Removes the theme (its windows fall back to the player's look; a player who picked it sees the game's look until it...
- `Id { get; } -> string` — `<mod id>:<name>`: what kiln.json's `ui.theme` names when the player picks it.
- `IsDisposed { get; } -> bool` — Removed (disposed, or its mod unloaded).
- `Name { get; } -> string` — The name given to `Themes.Define`.
- `OfferedToPlayer { get; } -> bool` — Listed in Kiln's Look setting (`UiThemeSpec.OfferToPlayer`), on a game client whose overlay draws.

## UiThemeRole `0.2.8` — A colour role of a look (`UiPalette`, `UiThemeSpec.Roles`).
enum: Text, TextMuted, WindowBackground, PanelBackground, FrameBackground, Border, Accent, Button, Header, Attention, Warning, Ok

## UiThemeSpec `0.2.8` — A theme's definition (`Themes.Define`).
- `Background { get; init; } -> float?` — The windows' background opacity, 0..1 (null: the base's).
- `Base { get; init; } -> UiStyle` — What it starts from: `UiStyle.Game` (the game's look, default) or `UiStyle.Kiln`.
- `Colors { get; init; } -> Dictionary<UiColorSlot, Color>` — Single colours (with alpha), set after the roles.
- `Font { get; init; } -> UiFontFile?` — Its windows' text (`Ui.LoadFont`; null: the base's font, the game's for the game look).
- `Name { get; init; } -> UiText?` — Its name in Kiln's Look list (per language); null: the name given to `Themes.Define`.
- `OfferToPlayer { get; init; } -> bool` — Lists it in Kiln's Look setting, where the player may pick it for all of Kiln's UI.
- `Roles { get; init; } -> Dictionary<UiThemeRole, Color>` — Colours by role over the base's (the alpha is ignored: `UiThemeSpec.Background` is the windows' opacity).
- `Rounding { get; init; } -> float?` — Every corner (windows, frames, panels, pop-ups, grabs, tabs), pixels at scale 1 (null: the base's).
- `Vars { get; init; } -> Dictionary<UiStyleVar, (float X, float Y)>` — Spacings and sizes in pixels at UI scale 1 (Kiln applies the scale); the `Align` ones 0..1.

## UiTooltipDecision `0.2.3` — A tooltip-lines provider's answer: Ok with the lines to add (at most 16 per detail view, all providers together; a provider whose lines do not fit adds none), or not...
- `UiTooltipDecision(bool Ok, string? Reason, IReadOnlyList<UiText> Lines)`
- `Lines { get; init; } -> IReadOnlyList<UiText>` — The lines to add.
- `static readonly None -> UiTooltipDecision` — No lines.
- `Ok { get; init; } -> bool` — True to add `Lines`; false to add none.
- `Reason { get; init; } -> string?` — Why it refused; null when `UiTooltipDecision.Ok`.
- `static Refuse(string reason) -> UiTooltipDecision` — Refuse, saying why (for the log).
- `static With(params UiText[] lines) -> UiTooltipDecision` — These lines.

## UiTooltipLines `0.2.12` — A tooltip-lines provider's answer: Ok with the lines to add (at most 16 per detail view, all providers of Ui.Tooltip and Ui.Values.TooltipLines together; a provider...
- `UiTooltipLines(bool Ok, string? Reason, IReadOnlyList<TooltipLine> Lines)`
- `Lines { get; init; } -> IReadOnlyList<TooltipLine>` — The lines to add.
- `static readonly None -> UiTooltipLines` — No lines.
- `Ok { get; init; } -> bool` — True to add `Lines`; false to add none.
- `Reason { get; init; } -> string?` — Why it refused; null when `UiTooltipLines.Ok`.
- `static Refuse(string reason) -> UiTooltipLines` — Refuse, saying why (for the log).
- `static With(params TooltipLine[] lines) -> UiTooltipLines` — These lines.

## UiTooltipLinesProvider `0.2.12` — A provider of lines for the game's item detail view.
- `Invoke(in UiValueContext context, in UiItemView item) -> UiTooltipLines`

## UiTooltipOpenResult `0.2.3` — The details window was opened: Ok with the snapshot's session and source frame, or not Ok ("no tooltip": no item detail with lines in this session; "viewport too small").
- `UiTooltipOpenResult(bool Ok, string? Reason, ulong Session, ulong SourceFrame)`
- `Ok { get; init; } -> bool` — True when the window was opened.
- `Reason { get; init; } -> string?` — Why not; null when `UiTooltipOpenResult.Ok`.
- `Session { get; init; } -> ulong` — The session of the snapshot it shows.
- `SourceFrame { get; init; } -> ulong` — The game UI frame the snapshot was collected at.

## UiTooltipPanelChangedEvent `0.2.3` — Kiln's details window opened or closed (also closed by a world change or a provider change).
- `UiTooltipPanelChangedEvent(bool open, ulong session, ulong sourceFrame, ItemId item, string? reason)`
- `Item { get; } -> ItemId` — The item the window is about.
- `Open { get; } -> bool` — True when the window opened, false when it closed.
- `Reason { get; } -> string?` — Why it closed or could not open; null when opened or closed by a call.
- `Session { get; } -> ulong` — The session of the snapshot it shows.
- `SourceFrame { get; } -> ulong` — The game UI frame the snapshot was collected at.

## UiTooltipProvider `0.2.3` — A tooltip-lines provider.
- `Invoke(in UiValueContext context, in UiItemView item) -> UiTooltipDecision`

## UiTooltipProviderInfo `upcoming` — One provider of `Tooltip` as Kiln.Ui holds it now (`Tooltip.Providers`, `Tooltip.ProvidersOf`): lines or a stat factor, for which item and where, and whose it is...
- `DisplayName { get; init; } -> string` — Whose and what it adds, for a player or an admin: "\<holder>: \<what>", the holder being the mod's name (its id when...
- `Handle { get; init; } -> ulong` — The registration's native handle, as `UiValueRegistration.Handle`: a mod tells its own registrations apart by it.
- `Instance { get; init; } -> bool` — Added with AddInstanceLines or AddInstanceValues: told the exact item's server entity.
- `Item { get; init; } -> ItemId` — The item it was registered for; `ItemId` 0 for every item.
- `Kind { get; init; } -> UiTooltipProviderKind` — What it gives: lines, or a factor for the detail's power and armour numbers.
- `Mine { get; init; } -> bool` — The mod whose code reads added it (the same mod load).
- `Mod { get; init; } -> string?` — The id of the loaded mod that added it; null for Kiln's own.
- `Place { get; init; } -> TooltipPlace` — Where its lines go, as added; `TooltipPlace.End` for a stat factor.

## UiTooltipProviderKind `upcoming` — What a provider of `Tooltip` gives (`UiTooltipProviderInfo.Kind`).
enum: Lines, Values

## UiTooltipScale `0.2.12` — A tooltip-values provider's answer: Ok with a factor the detail's stat numbers are multiplied by (finite, 0 to 1000; providers multiply in order), or not Ok (the...
- `UiTooltipScale(bool Ok, string? Reason, float Factor)`
- `static By(float factor) -> UiTooltipScale` — Multiply the numbers by `factor`.
- `Factor { get; init; } -> float` — What the stat numbers are multiplied by: finite, 0 to 1000.
- `static readonly None -> UiTooltipScale` — No change (factor 1).
- `Ok { get; init; } -> bool` — True to apply `Factor`; false to leave the numbers.
- `Reason { get; init; } -> string?` — Why it refused; null when `UiTooltipScale.Ok`.
- `static Refuse(string reason) -> UiTooltipScale` — Refuse, saying why (for the log).

## UiTooltipValuesProvider `0.2.12` — A provider of a factor for the power and armour numbers of the game's item detail view (see `Tooltip.AddValues`), on this client only.
- `Invoke(in UiValueContext context, in UiItemView item) -> UiTooltipScale`

## UiValueChangedEvent `0.2.3` — A value shown by the game's UI changed (also a game value changing while every provider passes).
- `UiValueChangedEvent(UiValueIdentity identity, UiBarValue? before, UiBarValue? after, ulong frame, UiValueChangeKind changeKind)`
- `After { get; } -> UiBarValue?` — The value shown now; null for `UiValueChangeKind.Removed`.
- `Before { get; } -> UiBarValue?` — The value shown before; null for `UiValueChangeKind.Added`.
- `ChangeKind { get; } -> UiValueChangeKind` — How the value changed.
- `Frame { get; } -> ulong` — The completed game UI frame it was published at.
- `Identity { get; } -> UiValueIdentity` — What the value is a value of.

## UiValueChangeKind `0.2.3` — How a published value changed.
enum: Added, Updated, Removed, Evicted

## UiValueContext `0.2.3` — Where a provider call happens.
- `UiValueContext()`
- `UiValueContext(UiValueKind Kind, ulong Session, ulong Frame, ulong ClientStep)`
- `ClientStep { get; init; } -> ulong` — The client world's step.
- `Frame { get; init; } -> ulong` — The game UI frame (see above for what it is by kind).
- `Kind { get; init; } -> UiValueKind` — Which value of the game's UI is asked for.
- `Session { get; init; } -> ulong` — The session of the call (see `UiValueIdentity.Session`).

## UiValueIdentity `0.2.3` — A presentation identity (what `UiValueChangedEvent` keys on).
- `UiValueIdentity()`
- `UiValueIdentity(UiValueKind Kind, ulong Session, EntityId LocalPlayer, UiScreenKey Screen, EntityId InventoryPage, byte SlotIndex, EntityId ClientEntity, ItemId Item, bool SyntheticGroup)`
- `ClientEntity { get; init; } -> EntityId` — The item's entity in the client's world; none when there is none.
- `InventoryPage { get; init; } -> EntityId` — The inventory page entity of the slot; none for a HUD value.
- `Item { get; init; } -> ItemId` — The item's id; 0 for a HUD value.
- `Kind { get; init; } -> UiValueKind` — Which value of the game's UI it is.
- `LocalPlayer { get; init; } -> EntityId` — The local player's entity.
- `Screen { get; init; } -> UiScreenKey` — The part of the game screen it was shown on.
- `Session { get; init; } -> ulong` — The session the identity was published in: it changes when every value is forgotten (`UiValuesResetEvent`).
- `SlotIndex { get; init; } -> byte` — The slot's index on its page.
- `SyntheticGroup { get; init; } -> bool` — True for a synthetic detail (built for an item id alone); its page, slot and entity are empty.

## UiValueKind `0.2.3` — Which value of the game's UI a provider replaces.
enum: Detail, Slot, Held, Health, Stamina, Mana

## UiValueProviderChange `0.2.3` — How a value provider's registration changed.
enum: Added, Removed, Faulted

## UiValueProviderChangedEvent `0.2.3` — A value provider was registered, removed, or removed for its faults.
- `UiValueProviderChangedEvent(UiValueKind kind, ItemId item, string mod, UiValueProviderChange change)`
- `Change { get; } -> UiValueProviderChange` — What happened to the registration.
- `Item { get; } -> ItemId` — The provider's item filter (`ItemId` 0: every item).
- `Kind { get; } -> UiValueKind` — The kind of value the provider replaces.
- `Mod { get; } -> string` — The id of the mod that registered it ("kiln" for Kiln's own).

## UiValueProviderInfo `upcoming` — One value provider of `Values` as Kiln.Ui holds it now (`Values.Providers`, `Values.ProvidersOf`): what it replaces, for which item, and whose it is, never the provider.
- `DisplayName { get; init; } -> string` — Whose and what it replaces, for a player or an admin: "\<holder>: \<what>", the holder being the mod's name (its id...
- `Handle { get; init; } -> ulong` — The registration's native handle, as `UiValueRegistration.Handle`: a mod tells its own registrations apart by it.
- `Instance { get; init; } -> bool` — An `Values.InstanceItemBar`: told the exact item's server entity.
- `Item { get; init; } -> ItemId` — The item it was registered for; `ItemId` 0 for every item (and for the held and HUD kinds, which take no item).
- `Kind { get; init; } -> UiValueKind` — Which value it replaces: `UiValueKind.Detail` (`Values.ItemBar`, `Values.InstanceItemBar`, `Values.TooltipLines`)...
- `Mine { get; init; } -> bool` — The mod whose code reads registered it (the same mod load).
- `Mod { get; init; } -> string?` — The id of the loaded mod that registered it; null for Kiln's own.
- `TooltipLines { get; init; } -> bool` — A `Values.TooltipLines` provider (lines for Kiln's "Item details" window) rather than a bar.

## UiValueProviderRefusedEvent `0.2.3` — A value provider refused (Ok false, or its label did not fit the text budget).
- `UiValueProviderRefusedEvent(UiValueKind kind, string mod, ulong frame, string reason)`
- `Frame { get; } -> ulong` — The game UI frame in which it refused.
- `Kind { get; } -> UiValueKind` — The kind of value the provider replaces.
- `Mod { get; } -> string` — The id of the mod that registered the provider ("kiln" for Kiln's own).
- `Reason { get; } -> string` — The provider's reason, cut at 256 characters.

## UiValueRegistration `0.2.3` — A registration of `Values`.
- `Dispose() -> void` — Removes the registration.
- `Handle { get; } -> ulong` — The native handle (0 when refused).
- `Ok { get; } -> bool` — True when the registration was accepted.
- `Reason { get; } -> string?` — Why it was refused; null when `UiValueRegistration.Ok`.

## UiValuesResetEvent `0.2.3` — Every published value was forgotten at once (instead of a Removed per identity).
- `UiValuesResetEvent(UiValuesResetReason reason, ulong oldSession, ulong newSession)`
- `NewSession { get; } -> ulong` — The session that began.
- `OldSession { get; } -> ulong` — The session that ended (`UiValueIdentity.Session` of the forgotten values).
- `Reason { get; } -> UiValuesResetReason` — Why they were forgotten.

## UiValuesResetReason `0.2.3` — Why the published values were forgotten at once.
enum: World, Capability, Registry

## UiWheel — A radial wheel in the middle of the screen: one or more entries, 8 per page (the mouse wheel turns the page).
- `static Available { get; } -> bool` — The wheel exists in this process (a game client whose kiln.ui has it).
- `const Cancelled = -1 -> int` — The result of a wheel that was cancelled or closed.
- `Close() -> void` — Ends the wheel without a pick: `UiWheel.Result` completes with `UiWheel.Cancelled` and the result callback does not run.
- `Dispose() -> void` — Closes the wheel (the same as `UiWheel.Close`).
- `Entries { get; } -> IReadOnlyList<string>` — The labels of the first ring, as given.
- `const HoldAlt = 18 -> uint` — Generic virtual-key codes for `UiWheelOptions.HoldKey`.
- `const HoldCtrl = 17 -> uint` — Generic virtual-key codes for `UiWheelOptions.HoldKey`.
- `HoldKey { get; } -> uint` — The key held while the wheel is open; 0 for none (`UiWheelOptions.HoldKey`).
- `const HoldShift = 16 -> uint` — Generic virtual-key codes for `UiWheelOptions.HoldKey`.
- `static IsAnyOpen { get; } -> bool` — Some wheel (any mod's) is open now.
- `IsOpen { get; } -> bool` — The wheel is still showing.
- `static IsValidHoldKey(uint vk) -> bool` — A hold key is 0 or a keyboard key's generic virtual-key code (no mouse buttons, no VK_LSHIFT-style codes).
- `Items { get; } -> IReadOnlyList<UiWheelEntry>` `upcoming` — The first ring's entries: the objects the wheel was opened with (since 1.0).
- `const MaxEntries = 64 -> int` — The former entry-count limit, no longer enforced.
- `const MaxRings = 3 -> int` `upcoming` — How many rings a wheel has at most: an entry, its children and their children (since 1.0).
- `static PageCount(int entries) -> int` — How many pages `entries` entries make (8 per page).
- `const PageEntries = 8 -> int` — How many entries a page of the wheel shows.
- `Picked { get; } -> Task<UiWheelPick>` `upcoming` — Completes with the chosen entry and its path, or `UiWheelPick.None` when the player cancelled or the wheel was...
- `Result { get; } -> Task<int>` — Completes with the index of the chosen entry, or `UiWheel.Cancelled` when the player cancelled or the wheel was...
- `Title { get; } -> string?` — The title shown in the middle of the wheel; null for none (`UiWheelOptions.Title`).

## UiWheelEntry `upcoming` — An entry of a `UiWheel` that can have entries of its own (since 1.0).
- `Children { get; init; } -> IReadOnlyList<UiWheelEntry>` — The entries this one opens, in order; empty for an entry the player can pick.
- `DisplayName { get; } -> string` — The label, or "Wheel entry" for an empty one; never null or empty.
- `Label { get; init; } -> string` — What the wheel shows (cut at 256 bytes).

## UiWheelOptions — Options of a `UiWheel`.
- `HoldKey { get; init; } -> uint` — 0, or a keyboard key's generic virtual-key code that the player holds while the wheel is open (`UiWheel.HoldShift`...
- `Title { get; init; } -> string?` — Shown in the middle of the wheel (cut at 64 bytes); null = none.

## UiWheelPick `upcoming` — How a `UiWheel` ended (`UiWheel.Picked`, `Ui.OpenWheelTree`; since 1.0).
- `DisplayName { get; init; } -> string` — The names along `UiWheelPick.Path` ("Pets / Wolf / Call"), or "Cancelled"; never null or empty.
- `Entry { get; init; } -> UiWheelEntry?` — The entry the player chose (the object the wheel was opened with), or null when the wheel was cancelled or closed.
- `IsCancelled { get; } -> bool` — The wheel was cancelled or closed: there is no `UiWheelPick.Entry`.
- `static None { get; } -> UiWheelPick` — The cancelled result: no entry, an empty path.
- `Path { get; init; } -> IReadOnlyList<int>` — Where `UiWheelPick.Entry` is: its index in the first ring, then in that entry's children, and so on (`[0, 2, 1]`).

## UiWindow — A Kiln window (Forge: a Screen).
- `ContentScale { get; set; } -> float` `0.2.60` — The window's `UiWindowOptions.ContentScale` now: the multiplier on `UiDraw.Scale` and what follows it inside the...
- `DisplayName { get; } -> string` `0.2.61` — The visible title without its note or hidden ID.
- `Dispose() -> void` — Removes the window for good (also done when the owning mod unloads).
- `DockChanged -> Action<UiDockChange>?` `0.2.23` — The window's dock changed: your `UiWindow.DockTo` / `UiWindow.Undock` (on the thread that called it), or the...
- `DockedTo { get; } -> UiWindowHandle?` `0.2.23` — The window this one is docked to (`UiWindow.DockTo`); null when it is not docked.
- `DockTo(UiWindowHandle target, DockSide side, float offset = 0) -> void` `0.2.23` — Docks this window to `target` (another window, also another mod's, that accepts docks: `Ui.FindWindow`), on `side`...
- `Hide() -> void` — Closes the window (`UiWindow.Open` = false).
- `MoveTo(float x, float y, float pivotX = 0.5, float pivotY = 0.5) -> void` `0.2.20` — Moves the window: the point (`pivotX`, `pivotY`) of the window (0.5, 0.5 = its centre; 0, 0 = its top left corner)...
- `Open { get; set; } -> bool` — Shown right now.
- `Options { get; } -> UiWindowOptions` — The options the window was created with.
- `Placement { get; } -> UiPlacement?` `0.2.20` — Where the window was drawn last (fractions of the viewport, sizes at UI scale 1); null before its first frame.
- `RememberedPlacement { get; } -> SavedWindowPlacement?` `0.2.61` — What Kiln remembers for this window (`UiWindowOptions.RememberPlacement`), read from Kiln's store now, before the...
- `Resize(float width, float height) -> void` `0.2.20` — Resizes the window to `width` x `height` pixels at UI scale 1, at most the viewport; ImGui's minimum window size...
- `Show() -> void` — Opens the window (`UiWindow.Open` = true).
- `Title { get; set; } -> string` — The window's title.
- `TitleNote { get; set; } -> string?` `0.2.60` — A muted suffix after the title, for a state the title should not carry itself ("Restart needed"): in the game's...
- `Toggle() -> void` — Opens the window if it is closed, closes it if it is open.
- `Undock() -> void` `0.2.23` — Takes the window out of its dock (it stays where it is).

## UiWindowFlags — Window flags for child regions.
enum: None, NoScrollbar, NoScrollWithMouse, NoBackground, AlwaysVerticalScrollbar

## UiWindowHandle `0.2.23` — A window of some mod that accepts docks (`UiWindowOptions.AcceptDock`), by its mod's id and its placement id (`Ui.FindWindow`): what `UiWindow.DockTo` takes.
- `Available { get; } -> bool` — Such a window exists now: its mod is loaded, the window was made and not removed, and it accepts docks.
- `Equals(UiWindowHandle? other) -> bool` — The same mod and placement id.
- `ModId { get; } -> string` — The id of the mod whose window it is.
- `Open { get; } -> bool` — That window is open now (false when it is not `UiWindowHandle.Available`).
- `static operator !=(UiWindowHandle? left, UiWindowHandle? right) -> bool` — Not the same mod and placement id.
- `static operator ==(UiWindowHandle? left, UiWindowHandle? right) -> bool` — The same mod and placement id (both null: true), like `UiWindowHandle.Equals`: each `Ui.FindWindow` makes a new...
- `Placement { get; } -> UiPlacement?` — Where that window was drawn last (`UiWindow.Placement`); null when it is not `UiWindowHandle.Available` or before...
- `PlacementId { get; } -> string` — The window's placement id (`UiWindowOptions.PlacementId`, else its title when it was made).

## UiWindowOptions — Options of a Kiln window.
- `AcceptDock { get; init; } -> bool` `0.2.23` — Other windows, also other mods' ones, may dock to this one (`UiWindow.DockTo`): only a window that accepts docks is...
- `AutoResize { get; init; } -> bool` — The window grows and shrinks with its contents.
- `BackgroundAlpha { get; init; } -> float?` — Background opacity (0..1), null = the theme's.
- `ContentScale { get; init; } -> float` `0.2.60` — A multiplier on the scale of what the window's callback lays out and draws, on top of the player's UI scale: inside...
- `DisplayName { get; } -> string` `0.2.61` — A description for settings and logs, available before the window has a title.
- `FirstUsePivot { get; init; } -> (float X, float Y)?` `0.2.61` — The point of the window that `UiWindowOptions.Position` places, as fractions of the window (0, 0 = its top left...
- `Height { get; init; } -> float` — Initial size in pixels at scale 1 (0 = fit the contents).
- `Interactive { get; init; } -> bool` — While open, Kiln takes mouse and keyboard from the game (a screen).
- `Movable { get; init; } -> bool` `0.2.72` — Whether the player can move the window.
- `PlacementId { get; init; } -> string?` `0.2.20` — The id the remembered placement is kept under, unique among your mod's windows; null = the window's title when it...
- `Position { get; init; } -> (float X, float Y)?` — Initial position as a fraction of the screen (0..1), placing its `UiWindowOptions.FirstUsePivot` (default centre).
- `RememberPivot { get; init; } -> (float X, float Y)?` `0.2.61` — The point of the window that Kiln remembers and puts back (with `UiWindowOptions.RememberPlacement`), as fractions...
- `RememberPlacement { get; init; } -> bool` `0.2.20` — Kiln remembers where the player left the window (and its size, unless `UiWindowOptions.AutoResize`), per mod and...
- `Resizable { get; init; } -> bool` `0.2.72` — Whether the player can resize the window.
- `StartOpen { get; init; } -> bool` — Whether the window is open when it is created.
- `Style { get; init; } -> UiStyle` `0.2.8` — The window's look: `UiStyle.Player` (the default: the look the player chose for Kiln's UI), `UiStyle.Game` or...
- `Theme { get; init; } -> UiTheme?` `0.2.8` — Your own theme for the window (`Themes.Define`), over `UiWindowOptions.Style`.
- `TitleBar { get; init; } -> bool` — Whether the window has a title bar.
- `Width { get; init; } -> float` — Initial size in pixels at scale 1 (0 = fit the contents).

## VisibleSlot `0.2.3` — One slot draw of a frame.
- `VisibleSlot(uint Occurrence, EntityId InventoryPage, byte SlotIndex, ItemId Item, uint Count, EntityId ClientEntity, EntityId ServerEntity, uint ViewFlags, UiRect? OuterUi, UiRect? InnerUi, IReadOnlyList<byte> NativeState, uint Availability, UiRect? OuterPixels, UiRect? InnerPixels)`
- `Availability { get; init; } -> uint` — Bit flags of what this record holds: 1 the outer rectangle, 2 the inner, 4 the native state, 8 the viewport, 16 a...
- `ClientEntity { get; init; } -> EntityId` — The item's entity in the client's world; none for an empty slot or a plain stack.
- `Count { get; init; } -> uint` — How many items are in the stack.
- `Holder { get; init; } -> EntityId` — The client entity whose inventory holds the page (the player, a chest).
- `HolderFlags { get; init; } -> uint` — Bit flags of the holder: 1 known, 2 the local player, 4 `VisibleSlot.PageOrdinal` set, 8 proven to be the server's...
- `HolderSerial { get; init; } -> ulong` — Kiln's lifetime serial of the holder in this process; a destroyed and recreated holder gets a new one, never reused.
- `InnerPixels { get; init; } -> UiRect?` — The inner rectangle in pixels; null until the pixel mapping is verified.
- `InnerUi { get; init; } -> UiRect?` — The slot's inner rectangle in the game's UI units; null when the game gave none usable.
- `InventoryPage { get; init; } -> EntityId` — The inventory page entity the slot is on.
- `Item { get; init; } -> ItemId` — The item's id; 0 for an empty slot.
- `Level { get; init; } -> int` `0.2.14` — The item's level as the game drew the slot (0 for an empty slot, an item without levels, or a Kiln without the value).
- `NativeState { get; init; } -> IReadOnlyList<byte>` — The slot record's 16 state bytes.
- `Occurrence { get; init; } -> uint` — The draw order of this slot in the frame; not an identity.
- `OuterPixels { get; init; } -> UiRect?` — The outer rectangle in pixels; null until the pixel mapping is verified.
- `OuterUi { get; init; } -> UiRect?` — The slot's outer rectangle in the game's UI units; null when the game gave none usable.
- `PageOrdinal { get; init; } -> uint` — The page's position among the holder's pages, in the game's model order (not proven to be the saved inventory's page...
- `Rarity { get; init; } -> ItemRarity?` `0.2.14` — The item's rarity as the game drew the slot (the value its tooltip shows), captured on the game's main/UI thread and...
- `ServerEntity { get; init; } -> EntityId` — The item's entity in the server's world for a slot of a proven holder; none otherwise (see above).
- `SlotIndex { get; init; } -> byte` — The slot's index on its page.
- `ViewFlags { get; init; } -> uint` — The game's flags of the item view the slot was drawn from.

## VisibleSlotsResult `0.2.3` — A slots read: Ok false with a reason when there is no frame yet, the frame is older than 1000 ms, or it had more than 4096 slot draws (no partial list); for a late...
- `VisibleSlotsResult(bool Ok, string? Reason, VisibleSlotsSnapshot? Snapshot)`
- `Ok { get; init; } -> bool` — True when a frame was read.
- `Reason { get; init; } -> string?` — Why not; null when `VisibleSlotsResult.Ok`.
- `Snapshot { get; init; } -> VisibleSlotsSnapshot?` — The frame's slots; null when not `VisibleSlotsResult.Ok`.

## VisibleSlotsSnapshot `0.2.3` — One completed frame's slots.
- `VisibleSlotsSnapshot(ulong Session, ulong Frame, ulong CaptureMs, EntityId LocalPlayer, GameScreen Screen, UiRect ViewportPixels, float PixelsPerUnit, uint TransformFlags, IReadOnlyList<VisibleSlot> Slots)`
- `CaptureMs { get; init; } -> ulong` — When the frame was captured, on the `Environment.TickCount64` clock.
- `Frame { get; init; } -> ulong` — The game UI frame the slots were drawn in.
- `LocalPlayer { get; init; } -> EntityId` — The local player's entity.
- `PixelsPerUnit { get; init; } -> float` — Pixels per game UI unit.
- `Screen { get; init; } -> GameScreen` — The game screen of the frame.
- `Session { get; init; } -> ulong` — The client session the frame belongs to.
- `Slots { get; init; } -> IReadOnlyList<VisibleSlot>` — The slots drawn in the frame, in draw order.
- `TransformFlags { get; init; } -> uint` — Bit flags of the unit-to-pixel transform: 8 the viewport numbers are sane, 16 the pixel mapping is verified.
- `ViewportPixels { get; init; } -> UiRect` — The viewport in pixels.

## WorldCellSide `0.2.44` — A side of an axis-aligned cell, for `WorldFace.CellSide` (x east, y up, z north).
enum: West, East, Down, Up, South, North

## WorldDraw — Drawing at world positions (metres) with the frame's camera.
- `Box(WorldPosition center, Vector3 size, Color color, float thickness = 2) -> void` — A box of `size` metres centred on `center`.
- `Box(WorldPosition min, WorldPosition max, Color color, float thickness = 2) -> void` — The edges of an axis-aligned box between two corners.
- `Circle(WorldPosition center, double radius, Color color, float thickness = 2, int segments = 48) -> void` — A level ring of `radius` metres around `center` (on the ground at its height).
- `DistanceTo(WorldPosition p) -> double` — Metres from the camera.
- `Icon(WorldPosition p, UiImage image, float size = 32, Color? tint = null) -> bool` — An image centred on `p`, `size` pixels wide (times the UI scale; the height follows the image).
- `Image(UiImage image, WorldPosition center, Vector3 right, Vector3 up, float width, float height, Color? tint = null) -> bool` `0.2.42` — An image on a flat rectangle in the world (since 0.2.0-dev.32.14): centred on `center`, `width` metres along `right`...
- `Label(WorldPosition p, string text, Color? color = null, float size = 0, float offsetY = 14, TextStyle style = TextStyle.Outline) -> bool` — Text centred above `p`, raised by `offsetY` pixels (times the UI scale).
- `Line(WorldPosition a, WorldPosition b, Color color, float thickness = 2) -> void` — A line between two world points, cut where it passes behind the camera.
- `Marker(WorldPosition p, Color color, float size = 10, MarkerShape shape = MarkerShape.Diamond, bool outline = true) -> bool` — A marker of `size` pixels (times the UI scale) at `p`.
- `Ready { get; } -> bool` — The camera is known this frame.
- `ToScreen(WorldPosition p, out Vector2 screen) -> bool` — Pixels of `p`; false when it is behind the camera or there is no camera.
- `ToScreenClamped(WorldPosition p, float margin, out Vector2 screen, out float angle) -> bool` — Like `WorldDraw.ToScreen`, but a point off screen or behind the camera is placed on the screen's edge (inset by...

## WorldFace `0.2.44` — One flat four-sided face of a `WorldFaceBatch`: the parallelogram `Corner + a * EdgeU + b * EdgeV` for a and b in 0..1, in metres relative to the batch's origin...
- `WorldFace()` — A face from a corner and two edges (metres, relative to the batch's origin).
- `WorldFace(Vector3 corner, Vector3 edgeU, Vector3 edgeV, Color color)` — A face from a corner and two edges (metres, relative to the batch's origin).
- `static CellSide(Vector3 min, float size, WorldCellSide side, Color color) -> WorldFace` — The `side` of the cube from `min` to `min` + `size` on each axis (metres from the batch's origin), its front facing...
- `Color { get; } -> Color` — The face's colour and alpha.
- `Corner { get; } -> Vector3` — The corner the edges start from (metres from the batch's origin).
- `EdgeU { get; } -> Vector3` — The first edge (metres).
- `EdgeV { get; } -> Vector3` — The second edge (metres).
- `Equals(WorldFace other) -> bool` — Same corner, edges and colour.
- `static operator !=(WorldFace a, WorldFace b) -> bool` — Not the same corner, edges or colour.
- `static operator ==(WorldFace a, WorldFace b) -> bool` — Same corner, edges and colour.

## WorldFaceBatch `0.2.44` — A set of translucent faces in the world for a mod (since 0.2.0-dev.32.16), drawn by Kiln's overlay at every frame while it lives, under Kiln's windows and...
- `DepthTested { get; } -> bool` — The last frame's faces were tested against the scene depth.
- `Detail { get; } -> string` — Why, in words; empty when nothing is wrong.
- `DisplayName { get; } -> string` — The name given at creation, or "World faces".
- `Dispose() -> void` — Ends the batch now; its GPU buffer goes once no frame in flight uses it.
- `Drawn { get; } -> int` — Faces drawn in the last overlay frame.
- `FaceCount { get; } -> int` — Faces in the batch (0 once it ended).
- `Frame { get; } -> ulong` — The overlay frame (present count) that last drew some of it; 0 before the first.
- `LastRefusal { get; } -> WorldFaceBatchReason` — The last `WorldFaceBatch.SetFaces`' refusal (None: taken).
- `Options { get; } -> WorldFaceOptions` — The options last taken (`WorldFaceBatch.SetOptions`).
- `Reason { get; } -> WorldFaceBatchReason` — Why the batch is in its state (None while live).
- `SetFaces(ReadOnlySpan<WorldFace> faces) -> WorldFaceBatchReason` — Replaces all of the batch's faces (an empty span empties it); the native side copies them.
- `SetOptions(WorldFaceOptions options) -> WorldFaceBatchReason` — Replaces where and how the batch draws (moving or hiding it costs no face copy).
- `Shown { get; } -> WorldFaceShown` — What the last overlay frame did with it.
- `State { get; } -> WorldFaceBatchState` — The current state, also after disposal.

## WorldFaceBatchReason `0.2.44` — Why a `WorldFaceBatch` is in its state, or why a change was refused.
enum: None, NoBackend, OverlayOff, Released, OwnerUnloaded, WorldChanged, OwnerLimit, TotalLimit, FaceLimit

## WorldFaceBatchState `0.2.44` — A `WorldFaceBatch`'s state.
enum: Live, Ended, Failed, Unavailable

## WorldFaceDepth `0.2.44` — How a `WorldFaceBatch` meets the game's scene (`WorldFaceOptions.Depth`).
enum: Tested, TestedOrPlain, Plain

## WorldFaceOptions `0.2.44` — Where and how a `WorldFaceBatch` draws.
- `CullBackFaces { get; init; } -> bool` — Draw each face only from its front (`WorldFace`).
- `Depth { get; init; } -> WorldFaceDepth` — How the faces meet the scene (default `WorldFaceDepth.Tested`).
- `DepthBias { get; init; } -> float` — Metres a face may lie behind the scene and still count as in front, 0..1000 (default 0.02: a face on a surface stays...
- `DepthBiasPerMetre { get; init; } -> float` — Plus this share of the face's distance, 0..1 (default 0.001: 1 mm per metre).
- `Hidden { get; init; } -> bool` — Kept but not drawn.
- `OccludedAlpha { get; init; } -> float` — The share of a face's alpha kept where the scene covers it, 0..1 (default 0: hidden there).
- `Origin { get; init; } -> WorldPosition` — The world position the faces are relative to (metres, within 1e9 of 0).
- `Priority { get; init; } -> int` — The frame budget's order (higher first) and the drawing order (higher on top).

## WorldFaceShown `0.2.44` — What Kiln's last overlay frame did with a live `WorldFaceBatch`.
enum: All, Waiting, Hidden, Empty, OutOfView, Budget, NoDepth, NoCamera, Ended, Gpu

## WorldFaceStats `0.2.44` — `Render.FaceStats`: the world faces of every mod.
- `WorldFaceStats()`
- `WorldFaceStats(bool Available, bool Depth, bool DepthLive, int Batches, int Faces, int Drawn, int Budget, int DepthWidth, int DepthHeight, long DepthFrames, long Frames, string Detail, string DepthDetail)`
- `Available { get; init; } -> bool` — Batches draw now (`Render.FacesCapability`'s native side).
- `Batches { get; init; } -> int` — Live batches, all mods.
- `Budget { get; init; } -> int` — Faces an overlay frame draws at most, all batches.
- `Depth { get; init; } -> bool` — The scene depth can be read on this game build (`Render.FaceDepthCapability`'s native side).
- `DepthDetail { get; init; } -> string` — Why the last frame had no scene depth; empty when it had.
- `DepthFrames { get; init; } -> long` — Copies of the scene depth made since the game started.
- `DepthHeight { get; init; } -> int` — The last depth copy's height.
- `DepthLive { get; init; } -> bool` — The last overlay frame had the scene depth.
- `DepthWidth { get; init; } -> int` — The last depth copy's width (the game's render width).
- `Detail { get; init; } -> string` — Why batches do not draw, in words; empty when they do.
- `Drawn { get; init; } -> int` — Faces drawn in the last overlay frame.
- `Faces { get; init; } -> int` — Faces in them.
- `Frames { get; init; } -> long` — Overlay frames that drew faces.

## WorldOutline `0.2.13` — An outline on an entity's model in this player's game (`World.Outline`).
- `Active { get; } -> bool` — `WorldOutline.State` is not `OutlineState.Ended`: it shows or may show later.
- `ColorShared { get; } -> bool` — More than two colours are in use at once, and this one shows with the nearest other colour (the game has two...
- `Dispose() -> void` — Takes the outline away (kiln.render gives the entity's highlight back at the next client step).
- `Entity { get; } -> EntityId` — The outlined entity (in the client's world: the server's id of a replicated entity).
- `Options { get; } -> OutlineOptions` — The options it was asked with.
- `Reason { get; } -> OutlineReason` — Why it waits or ended (`OutlineReason.None` while shown).
- `SilhouetteReason { get; } -> SilhouetteReason` `0.2.41` — Why the silhouette was not drawn as `OutlineOptions.Silhouette` asks in the latest overlay frame...
- `SilhouetteShown { get; } -> SilhouetteShape?` `0.2.41` — The through-walls silhouette drawn in the latest overlay frame: `SilhouetteShape.Mesh` or `SilhouetteShape.Box`...
- `State { get; } -> OutlineState` — Where it stands now (asked of kiln.render at each read); `OutlineState.Ended` after `WorldOutline.Dispose`.

## WorldRing `upcoming` — One ring of a `WorldRingBatch`: the line where a ball around `WorldRing.Center` meets what the game drew.
- `WorldRing()` — A ring.
- `WorldRing(Vector3 center, float radius, Color color, float width = 2, float fill = 0)` — A ring.
- `Center { get; } -> Vector3` — The ball's centre, relative to the batch's origin.
- `Color { get; } -> Color` — The line's colour and alpha.
- `Equals(WorldRing other) -> bool` — Same centre, radius, width, fill and colour.
- `Fill { get; } -> float` — The share of the alpha given to the surface inside the ball.
- `static operator !=(WorldRing a, WorldRing b) -> bool` — Different values.
- `static operator ==(WorldRing a, WorldRing b) -> bool` — Equal values.
- `Radius { get; } -> float` — The ball's radius in metres.
- `Width { get; } -> float` — The line's width in screen pixels.

## WorldRingBatch `upcoming` — A set of rings on the scene for a mod (since 0.2.0-dev.33.27), drawn by Kiln's overlay at every frame while it lives, under Kiln's windows: brush outlines, reach and...
- `CanDraw { get; } -> bool` — Nothing keeps it from drawing, as far as the last overlay frame shows: it is live, and that frame had a camera, the...
- `Detail { get; } -> string` — Why it is not live, or why the last frame could not draw it (no scene depth, no pipeline for rings), in words; empty...
- `DisplayName { get; } -> string` — The name given at creation, or "World rings".
- `Dispose() -> void` — Ends the batch now.
- `Drawn { get; } -> int` — Rings drawn in the last overlay frame.
- `Frame { get; } -> ulong` — The overlay frame (present count) that last drew some of it; 0 before the first.
- `LastRefusal { get; } -> WorldFaceBatchReason` — The last `WorldRingBatch.SetRings`' refusal (None: taken).
- `Options { get; } -> WorldRingOptions` — The options last taken (`WorldRingBatch.SetOptions`).
- `Reason { get; } -> WorldFaceBatchReason` — Why the batch is in its state (None while live).
- `Rings { get; } -> IReadOnlyList<WorldRing>` — The rings last taken (`WorldRingBatch.SetRings`), or those given at creation: also after the batch ended, and for a...
- `SetOptions(WorldRingOptions options) -> WorldFaceBatchReason` — Replaces where and how the batch draws (moving or hiding it costs no copy of the rings).
- `SetRings(ReadOnlySpan<WorldRing> rings) -> WorldFaceBatchReason` — Replaces all of the batch's rings (an empty span empties it); the native side copies them.
- `Shown { get; } -> WorldFaceShown` — What the last overlay frame did with it: NoDepth without the scene depth, Gpu where the game's graphics device could...
- `State { get; } -> WorldFaceBatchState` — The current state, also after disposal.

## WorldRingOptions `upcoming` — Where and how a `WorldRingBatch` draws.
- `Hidden { get; init; } -> bool` — Kept but not drawn.
- `Origin { get; init; } -> WorldPosition` — The world position the rings are relative to (metres, within 1e9 of 0).
- `Priority { get; init; } -> int` — The frame budget's order (higher first) and the drawing order (higher on top), together with world faces.

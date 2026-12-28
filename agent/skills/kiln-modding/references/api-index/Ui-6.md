# Ui (Kiln.Ui): part 6 of 6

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

## UiTitleMark `1.0.0` — The picture at the start of the title row of a window or screen in the game's look (`UiWindowOptions.TitleMark`, `UiScreenOptions.TitleMark`): `UiTitleMark.OwnerIcon`...
- `Icon { get; } -> ModIcon?` — The mod picture this mark draws when it is one (`UiTitleMark.Of`), else null.
- `Image { get; } -> UiImage?` — The image this mark draws when it is one (`UiTitleMark.Of`); null for `UiTitleMark.OwnerIcon`...
- `static implicit operator UiTitleMark(UiImage? image) -> UiTitleMark` — `UiTitleMark.Of`: `TitleMark = Ui.LoadImage("mark.png")`; a null image is Kiln's mark.
- `IsKilnMark { get; } -> bool` — True for `UiTitleMark.KilnMark`.
- `IsOwnerIcon { get; } -> bool` — True for `UiTitleMark.OwnerIcon`.
- `static KilnMark { get; } -> UiTitleMark` — Kiln's own mark, the title row's picture before 0.2.0-dev.32.37: what a mod that has an icon sets to keep it.
- `static Of(ModIcon icon) -> UiTitleMark` — A mod's picture (`ModIcons.Of`, `ModIcons.For`, `ModIcons.Default`), its image looked up each frame as...
- `static Of(UiImage? image) -> UiTitleMark` — Any image of yours (`Ui.LoadImage`, `Ui.ItemImage`, `UiGameArt.Image`, another mod's `ModIcons.Image`), fitted into...
- `static OwnerIcon { get; } -> UiTitleMark` — The default: the window's mod's own icon (its manifest's `icon`, else `ModIcons.Convention` in its folder...

## UiToken `1.0.0` — A colour token of Kiln's game look (`UiTokens`).
enum: Ink, Sub, Muted, Panel, PanelDark, ListTop, ListBottom, Field, Rail, Bar, Edge, FieldEdge, Rule, Hover, HoverControl, Selected, SelectedBar, Trim, Gold, TabRule, FocusFill, FocusInk, FocusSub, Ember, Ok, Info, Warn, Bad, Pattern, ButtonLabel, DestructiveLabel, Destructive, Scrim, Tooltip, TooltipEdge, Keycap, KeycapInk, KeycapShade, CaptionGold, SliderFill, Placeholder, Divider, Toast, ToastEdge, Badge, ScrollThumb

## UiTokenOverride `1.0.0` — Token changes for `UiDraw.TokenOverride`: only what is set here changes; the rest stays.
- `UiTokenOverride()` — An empty override.
- `SetColor(UiToken token, Color color) -> UiTokenOverride` — Sets a colour token.
- `SetMetric(UiMetric metric, float units) -> UiTokenOverride` — Sets a size, in UI units (0 or more).
- `SetMotion(UiMotion motion, float value) -> UiTokenOverride` — Sets a motion token.
- `SetType(GameTextStyle style, UiTypeToken type) -> UiTokenOverride` — Sets one of Kiln's type styles (`GameTextStyle.Ui*`); other styles are ignored.
- `TryGetColor(UiToken token, out Color color) -> bool` — The colour `UiTokenOverride.SetColor` gave `token` in this override, the last one set.
- `TryGetMetric(UiMetric metric, out float units) -> bool` — The size `UiTokenOverride.SetMetric` gave `metric` in this override, in UI units, the last one set.
- `TryGetMotion(UiMotion motion, out float value) -> bool` — The value `UiTokenOverride.SetMotion` gave `motion` in this override, the last one set (the player's reduced motion...
- `TryGetType(GameTextStyle style, out UiTypeToken type) -> bool` — The type `UiTokenOverride.SetType` gave `style` in this override, the last one set.

## UiTokens `1.0.0` — The tokens in effect: Kiln's design with the player's text scale and motion setting, and inside a draw callback a `UiDraw.TokenOverride` in force.
- `Ease(UiEase ease, float elapsedMs, float durationMs) -> float` — The eased progress (0 to 1) of a transition `elapsedMs` into `durationMs` on `ease`'s curve; 1 when the duration is...
- `Metric(UiMetric metric) -> float` — A size in UI units.
- `Motion(UiMotion motion) -> float` — A motion token: milliseconds or UI units.
- `Overridden { get; } -> bool` — A `UiDraw.TokenOverride` is in effect.
- `ReducedMotion { get; } -> bool` — The player turned animation off: draw changes at once.
- `Revision { get; } -> uint` — Changes whenever the player's settings change.
- `SoundsOff { get; } -> bool` — The player turned Kiln's UI sounds off.
- `TextScale { get; } -> float` — The player's text-scale step: 0.8, 1.0, 1.2 or 1.4.
- `this[UiToken token] { get; } -> Color` — A colour token.
- `TypeOf(GameTextStyle style) -> UiTypeToken` — The type style of one of Kiln's text styles (`GameTextStyle.UiScreenTitle` to `GameTextStyle.UiPlaceholder`)...

## UiTokenScope `1.0.0` — A scope of `UiDraw.TokenOverride` or `UiDraw.TokenLook`; Dispose ends it.
- `Dispose() -> void` — Ends the scope.
- `Pushed { get; } -> bool` — True when the scope took effect; false without kiln.ui.theme or outside a draw callback.

## UiTone `1.0.0` — The tone of a state badge or a list row's badge: a colour token, a glyph, and the words given.
enum: Neutral, Ok, Info, Warn, Bad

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

## UiTooltipProviderInfo `1.0.0` — One provider of `Tooltip` as Kiln.Ui holds it now (`Tooltip.Providers`, `Tooltip.ProvidersOf`): lines or a stat factor, for which item and where, and whose it is...
- `DisplayName { get; init; } -> string` — Whose and what it adds, for a player or an admin: "\<holder>: \<what>", the holder being the mod's name (its id when...
- `Handle { get; init; } -> ulong` — The registration's native handle, as `UiValueRegistration.Handle`: a mod tells its own registrations apart by it.
- `Instance { get; init; } -> bool` — Added with AddInstanceLines or AddInstanceValues: told the exact item's server entity.
- `Item { get; init; } -> ItemId` — The item it was registered for; `ItemId` 0 for every item.
- `Kind { get; init; } -> UiTooltipProviderKind` — What it gives: lines, or a factor for the detail's power and armour numbers.
- `Mine { get; init; } -> bool` — The mod whose code reads added it (the same mod load).
- `Mod { get; init; } -> string?` — The id of the loaded mod that added it; null for Kiln's own.
- `Place { get; init; } -> TooltipPlace` — Where its lines go, as added; `TooltipPlace.End` for a stat factor.

## UiTooltipProviderKind `1.0.0` — What a provider of `Tooltip` gives (`UiTooltipProviderInfo.Kind`).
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

## UiTypeToken `1.0.0` — A type style of Kiln's type scale (one of the `GameTextStyle.Ui*` styles).
- `UiTypeToken()`
- `UiTypeToken(float Size, float Tracking, float LineHeight, UiFace Face, bool Uppercase, UiToken Color)`
- `Color { get; init; } -> UiToken` — The colour token of its text.
- `Face { get; init; } -> UiFace` — The game font's face.
- `LineHeight { get; init; } -> float` — Its line advance, times the size.
- `Size { get; init; } -> float` — Its size in UI units at text scale 1.
- `Tracking { get; init; } -> float` — Its letter spacing, in em.
- `Uppercase { get; init; } -> bool` — Drawn in capitals.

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

## UiValueProviderInfo `1.0.0` — One value provider of `Values` as Kiln.Ui holds it now (`Values.Providers`, `Values.ProvidersOf`): what it replaces, for which item, and whose it is, never the provider.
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
- `Items { get; } -> IReadOnlyList<UiWheelEntry>` `1.0.0` — The first ring's entries: the objects the wheel was opened with (since 1.0).
- `const MaxEntries = 64 -> int` — The former entry-count limit, no longer enforced.
- `const MaxRings = 3 -> int` `1.0.0` — How many rings a wheel has at most: an entry, its children and their children (since 1.0).
- `static PageCount(int entries) -> int` — How many pages `entries` entries make (8 per page).
- `const PageEntries = 8 -> int` — How many entries a page of the wheel shows.
- `Picked { get; } -> Task<UiWheelPick>` `1.0.0` — Completes with the chosen entry and its path, or `UiWheelPick.None` when the player cancelled or the wheel was...
- `Result { get; } -> Task<int>` — Completes with the index of the chosen entry, or `UiWheel.Cancelled` when the player cancelled or the wheel was...
- `Title { get; } -> string?` — The title shown in the middle of the wheel; null for none (`UiWheelOptions.Title`).

## UiWheelEntry `1.0.0` — An entry of a `UiWheel` that can have entries of its own (since 1.0).
- `Children { get; init; } -> IReadOnlyList<UiWheelEntry>` — The entries this one opens, in order; empty for an entry the player can pick.
- `DisplayName { get; } -> string` — The label, or "Wheel entry" for an empty one; never null or empty.
- `Label { get; init; } -> string` — What the wheel shows (cut at 256 bytes).

## UiWheelOptions — Options of a `UiWheel`.
- `HoldKey { get; init; } -> uint` — 0, or a keyboard key's generic virtual-key code that the player holds while the wheel is open (`UiWheel.HoldShift`...
- `Title { get; init; } -> string?` — Shown in the middle of the wheel (cut at 64 bytes); null = none.

## UiWheelPick `1.0.0` — How a `UiWheel` ended (`UiWheel.Picked`, `Ui.OpenWheelTree`; since 1.0).
- `DisplayName { get; init; } -> string` — The names along `UiWheelPick.Path` ("Pets / Wolf / Call"), or "Cancelled"; never null or empty.
- `Entry { get; init; } -> UiWheelEntry?` — The entry the player chose (the object the wheel was opened with), or null when the wheel was cancelled or closed.
- `IsCancelled { get; } -> bool` — The wheel was cancelled or closed: there is no `UiWheelPick.Entry`.
- `static None { get; } -> UiWheelPick` — The cancelled result: no entry, an empty path.
- `Path { get; init; } -> IReadOnlyList<int>` — Where `UiWheelPick.Entry` is: its index in the first ring, then in that entry's children, and so on (`[0, 2, 1]`).

## UiWidgetInput `1.0.0` — The input facts Kiln's widgets read this frame (`UiWidgets.Input`): the last device, the glyph family hints draw, the triggers and the right stick.
- `UiWidgetInput()`
- `UiWidgetInput(UiInputDevice Device, UiGlyphFamily Glyphs, UiGlyphFamily GlyphSetting, bool Live, bool PadConnected, bool PointerMoved, bool TextActive, float LeftTrigger, float RightTrigger, Vector2 RightStick, PadButtons PadHeld, ulong Frame, ulong DeviceFrame)`
- `Device { get; init; } -> UiInputDevice` — The device the player used last.
- `DeviceFrame { get; init; } -> ulong` — The overlay frame `Device` last changed.
- `Frame { get; init; } -> ulong` — The overlay frame this snapshot is of (0: never filled).
- `Glyphs { get; init; } -> UiGlyphFamily` — The controller family hints draw (never `UiGlyphFamily.Auto`).
- `GlyphSetting { get; init; } -> UiGlyphFamily` — The player's setting (Settings, Kiln); `UiGlyphFamily.Auto` by default.
- `LeftTrigger { get; init; } -> float` — The left trigger, 0 to 1.
- `Live { get; init; } -> bool` — Kiln's input layer filled this snapshot this frame; false: the defaults (keyboard, Xbox glyphs, nothing held).
- `PadConnected { get; init; } -> bool` — A controller is connected.
- `PadHeld { get; init; } -> PadButtons` — The controller buttons held now.
- `PointerMoved { get; init; } -> bool` — The mouse pointer moved this frame.
- `RightStick { get; init; } -> Vector2` — The right stick, -1 to 1 each way after the dead zone (right and up positive).
- `RightTrigger { get; init; } -> float` — The right trigger, 0 to 1.
- `TextActive { get; init; } -> bool` — A text field has the keyboard.

## UiWidgetOptions `1.0.0` — How a game-look widget is drawn (the last argument of `UiDraw.ActionButton`, `UiDraw.Toggle`, `UiDraw.ValueSlider` and the others)...
- `Compact { get; init; } -> bool` — The smaller size, for dense forms and tool windows.
- `DefaultFocus { get; init; } -> bool` — Takes keyboard and controller focus when its window appears: a dialog's safe choice.
- `Disabled { get; init; } -> bool` — Drawn at 0.48 alpha, takes no input and is skipped by keyboard and controller navigation.
- `Error { get; init; } -> string?` — The error state's message line, drawn under the widget with a 1-unit red edge on it; null or empty: none.
- `Invalid { get; init; } -> bool` — The error state (the red edge) without a message line.
- `NoFindKeys { get; init; } -> bool` — `UiDraw.SearchField` only: Ctrl+F and Y / Triangle do not focus this field (another search on the page takes them).
- `NudgeButtons { get; init; } -> bool` — `UiDraw.ValueSlider` only: a - and a + button at the ends of its track, one step each and repeating while held (as a...
- `Repeat { get; init; } -> bool` — `UiDraw.ActionButton` only: held down (the mouse on it, Space or A / Cross), it answers true again and again as a...
- `Selected { get; init; } -> bool` — Tabs, rows, cards and slots: the selected one (the subdued band, kept while focus moves).
- `Width { get; init; } -> float` — The widget's width in UI units (pixels at 1920x1080, times `UiScaleInfo.Scale` on screen).

## UiWidgetResult `1.0.0` — What a game-look widget did this frame (`UiWidgetState.Result`, and the passive widgets' answer).
enum: None, Clicked, Changed, Hovered, Focused, Active, GestureBegin, GestureEnd, Submitted, Cancelled

## UiWidgets `1.0.0` — Kiln's game-look widgets outside a draw callback: whether they are here, and the input facts they draw by.
- `static Available { get; } -> bool` — Whether kiln.ui.widgets is here (a game client whose overlay draws, with this Kiln's kiln.ui).
- `static Input { get; } -> UiWidgetInput` — This frame's input facts: the device the player used last, the controller glyph family, the triggers and the right...

## UiWidgetState `1.0.0` — The game-look widget drawn last (`UiDraw.LastWidget`; after a scroll list: the list).
- `UiWidgetState()`
- `UiWidgetState(UiWidgetResult Result, float MinX, float MinY, float MaxX, float MaxY, uint Id)`
- `Active { get; } -> bool` — It is held: a press, a drag, typing, an open drop-down.
- `Cancelled { get; } -> bool` — Esc / B dropped an edit or closed a drop-down.
- `Changed { get; } -> bool` — Its value changed this frame.
- `Clicked { get; } -> bool` — It was activated this frame.
- `Committed { get; init; } -> bool` — A slider's value is the one to send now (`UiDraw.ValueSlider`, either overload): a drag let go, a key or the d-pad...
- `Focused { get; } -> bool` — It has keyboard or controller focus.
- `GestureBegin { get; } -> bool` — A gesture (one Undo step) started this frame.
- `GestureEnd { get; } -> bool` — The gesture ended this frame: save the value it left.
- `Height { get; } -> float` — Its height in pixels.
- `HighlightedChoice { get; init; } -> int?` — The 0-based choice index currently highlighted inside an open `UiDraw.Dropdown` pop-up this frame (via mouse hover...
- `Hovered { get; } -> bool` — The pointer is over it.
- `Id { get; init; } -> uint` — Its Dear ImGui id; 0 for a passive widget without one.
- `MaxX { get; init; } -> float` — Its right edge.
- `MaxY { get; init; } -> float` — Its bottom edge (without the error line).
- `MinX { get; init; } -> float` — Its left edge, screen pixels.
- `MinY { get; init; } -> float` — Its top edge (without the error line).
- `Result { get; init; } -> UiWidgetResult` — What it did this frame (also its hover, focus and active state).
- `Submitted { get; } -> bool` — Enter in a field, or a slider's typed value committed.
- `Width { get; } -> float` — Its width in pixels.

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
- `Backdrop { get; init; } -> bool` `1.0.0` — While the window takes the mouse and keys (`UiWindowOptions.Interactive`), the world behind Kiln's windows is...
- `BackgroundAlpha { get; init; } -> float?` — Background opacity (0..1), null = the theme's.
- `ClassicLook { get; init; } -> bool` `1.0.0` — Draws the window as Kiln drew windows before 0.2.0-dev.32.2, as it still draws those of mods made for an older mod...
- `ContentScale { get; init; } -> float` `0.2.60` — A multiplier on the scale of what the window's callback lays out and draws, on top of the player's UI scale: inside...
- `DisplayName { get; } -> string` `0.2.61` — A description for settings and logs, available before the window has a title.
- `FirstUsePivot { get; init; } -> (float X, float Y)?` `0.2.61` — The point of the window that `UiWindowOptions.Position` places, as fractions of the window (0, 0 = its top left...
- `Height { get; init; } -> float` — Initial size in pixels at scale 1 (0 = fit the contents).
- `HudMouse { get; init; } -> bool` `1.0.0` — With `UiWindowOptions.Interactive` false, let the player use this panel in play with the shared HUD key.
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
- `TitleMark { get; init; } -> UiTitleMark?` `1.0.0` — The picture at the start of the title row when the window wears the game look's frame: `UiTitleMark.OwnerIcon` (the...
- `Width { get; init; } -> float` — Initial size in pixels at scale 1 (0 = fit the contents).

## ViewRoom `1.0.0` — Room for a second view of the world on this client (`Render.ViewRoom`).
- `Detail { get; init; } -> string` — What is in the way, in words a player understands.
- `DisplayName { get; } -> string` — A short name for the state, for a log line or a debug window.
- `FailedRequests { get; init; } -> int` — How many eligible requests stayed empty, including retries skipped to protect memory or avoid waiting.
- `FogRoom { get; init; } -> bool` — The fog has room for a second view's own fog.
- `MovedBytes { get; init; } -> long` — The total bytes requested in successful retries from general memory since startup, including blocks already returned.
- `MovedRequests { get; init; } -> int` — How many requests succeeded on the second try since startup.
- `NextStart { get; init; } -> int` — The latest request, including edits made after startup.
- `Previews { get; init; } -> int` — The character previews of mods that hold one of the renderer's scenes.
- `Reason { get; init; } -> ViewRoomReason` — What is in the way, if anything.
- `Requested { get; init; } -> int` — The second views this start was asked to make room for (`limits.sceneViews`).
- `Room { get; init; } -> int` — The second views that can be there at the same time now, `ViewRoom.Views` of them included.
- `Scenes { get; init; } -> int` — Scene capacity including the game's own two.
- `State { get; init; } -> ViewRoomState` — Whether a second view can be there now.
- `TaskQueues { get; init; } -> int` — The game's task queues in this world.
- `TaskQueuesInUse { get; init; } -> int` — How many of the task queues are in use now.
- `TerrainBytes { get; init; } -> long` — The memory the second views' own terrain takes now, in bytes.
- `Views { get; init; } -> int` — The second views that are there: being made, live, or not yet given back by the game.
- `ViewsPerFrame { get; init; } -> int` — The most views the game draws in one frame, its own included.

## ViewRoomReason `1.0.0` — What is in the way of a second view of the world (`ViewRoom`).
enum: None, NeedsRestart, Unsupported, Layout, NoWorld, Scenes, TaskQueues, DrawLimit, GraphicsCard, SwitchedOff, Memory

## ViewRoomState `1.0.0` — Whether a second view of the world can be there (`ViewRoom`).
enum: None, Waiting, Ready, Off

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
- `Color { get; } -> Color` `1.0.0` — The colour it asks for now: the options' colour, or the last `WorldOutline.SetColor`.
- `ColorShared { get; } -> bool` — More colours are in use than can show at once (`World.OutlineColors`), and this one shows with the nearest other...
- `Dispose() -> void` — Takes the outline away (kiln.render gives the entity's highlight back at the next client step).
- `Entity { get; } -> EntityId` — The outlined entity (in the client's world: the server's id of a replicated entity).
- `Options { get; } -> OutlineOptions` — The options it was asked with; `WorldOutline.SetColor` doesn't change them (`WorldOutline.Color` and...
- `Pulse { get; } -> bool` `1.0.0` — Whether its colour breathes now: the options' `OutlineOptions.Pulse`, or the last `WorldOutline.SetColor`.
- `Reason { get; } -> OutlineReason` — Why it waits or ended (`OutlineReason.None` while shown).
- `SetColor(Color color, bool? pulse = null) -> bool` `1.0.0` — Gives the running outline another colour, every frame if you like.
- `ShownColor { get; } -> Color?` `1.0.0` — The colour its model shows now, null while the outline doesn't show.
- `SilhouetteReason { get; } -> SilhouetteReason` `0.2.41` — Why the silhouette was not drawn as `OutlineOptions.Silhouette` asks in the latest overlay frame...
- `SilhouetteShown { get; } -> SilhouetteShape?` `0.2.41` — The through-walls silhouette drawn in the latest overlay frame: `SilhouetteShape.Mesh`, `SilhouetteShape.Box` or...
- `State { get; } -> OutlineState` — Where it stands now (asked of kiln.render at each read); `OutlineState.Ended` after `WorldOutline.Dispose`.

## WorldRing `0.2.73` — One ring of a `WorldRingBatch`: the line where a ball around `WorldRing.Center` meets what the game drew.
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

## WorldRingBatch `0.2.73` — A set of rings on the scene for a mod (since 0.2.0-dev.33.27), drawn by Kiln's overlay at every frame while it lives, under Kiln's windows: brush outlines, reach and...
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

## WorldRingOptions `0.2.73` — Where and how a `WorldRingBatch` draws.
- `Hidden { get; init; } -> bool` — Kept but not drawn.
- `Origin { get; init; } -> WorldPosition` — The world position the rings are relative to (metres, within 1e9 of 0).
- `Priority { get; init; } -> int` — The frame budget's order (higher first) and the drawing order (higher on top), together with world faces.

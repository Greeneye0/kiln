# The mod API: the game UI, HUD and keys

Part of the mod API guides ([api.md](api.md) is the index). Here: menus, screens, HUD, key bindings, presses as they come,
looks and themes, item icons, values in the game's own UI, the game's inventory slots, tooltip lines, outlines, render textures, world faces. Signatures
are the common ones; the XML docs and the generated API reference ([docs-map.md](docs-map.md)) have the rest.

## Game UI, HUD, keys
`Ui.Menus.Add(MenuLocation.MainMenu|PauseMenu, text, onClick)`, `Ui.Screen(title, ui => { ... }, options)` →
`Open/Close/Toggle`, `Ui.Crafting.AddTab / AddSubcategoryTo / AddSubcategory / Tabs / AddPanel`, `Ui.Screens.Current`, `Hud.Show(id, text)`,
`Hud.Toast(text)`, `KeyBindings.Register(id, "F8", action, description)`, `UiText.Of(("en", ...), ("de", ...))`.
Key names: `F8`, `Ctrl+K`, `Shift+Alt+F2`, `Numpad5`, `None`; dev.27+ also the mouse: `Mouse4`, `Mouse5`, `MouseMiddle`,
`WheelUp`, `WheelDown`, `WheelLeft`, `WheelRight` with modifiers (`Ctrl+WheelUp`, `Shift+Mouse4`; one press per notch, a
notch has no release). Left and right click cannot be bound (`Parse` throws, `TryParse` is false, as it is for every
mouse name on a Kiln before dev.27). A taken press is kept from the game (Ctrl+WheelUp does not zoom the camera).
dev.28+: every key has a name that reads back (`Key223` for a key with no name, `Oem8`, `IntlBackslash`); punctuation
names such as `Backquote` mean the key at that place on any layout. dev.29.3+: one press never fires `OnPress` twice.
dev.27+: with many entries the pause menu scrolls (`ui.menu_scroll`); where a menu cannot scroll (the main menu) and
more than 3 mods add entries, theirs are listed on Kiln's Mods page instead, where `OnClick` runs the same way (the
player's `modEntries` setting decides). Don't assume your entry is drawn in the game's menu. dev.29+: the pause menu's
Auto shows every mod's entry whenever it can scroll.

**Crafting tabs with headings (dev.33.23+, mod API 0.2.71, Kiln.Ui; not yet seen in a real game).** For a tab of your own
with a heading per list ("Spells — Evocation"): `var tab = Ui.Crafting.AddTab(workshop, "Spells", [], iconFromTab: 1)`, then
`Ui.Crafting.AddSubcategoryTo(tab, "Evocation", recipeIds)` per heading (a tab with no recipes of its own shows only its
headings; disposing the tab takes them along). Don't aim at a mod's tab by index with `AddSubcategory`: an index past the
game's tabs counts mods' tabs in add order and moves when one comes or goes. `-1` is the last tab at the call, mods'
included; an index that isn't there gives null and a kiln.log warning (never another tab). `Ui.Crafting.Tabs(workshop,
language)` reads the menu back (`CraftingMenuTab`: `Index`, `Group`, `DisplayName`, `Mod`, `IsGame`, `Subcategories`), any
thread. Page `docs/kiln/ui.md` "Crafting menus".

**Presses as they come (dev.29.19+, Kiln.Ui; not yet seen in a mod in a real game).** For a mod's own "press a key"
field or shortcut layer; an action the player should remap stays a `KeyBindings.Register` binding.
`KeyInput.Listen(p => ..., KeyListenFlags.Mouse)` (the default flag adds the middle and side buttons and the wheel)
returns a `KeyListener` (`Ok`, `Reason`, `Mouse`, `Dispose()`; it also ends at unload). The handler gets every
`KeyPress` (`Down`, `Repeat`, `Captured`, `TextInput`, `Mods`, `IsMouse`, `Code`, `Chord`) on the game's window thread
before the game: keep it short, return true to keep the press from the game. Where there is no overlay (a dedicated
server) the listener is not `Ok`, with a `Reason`; it never throws for that. `KeyInput.PressCode(vk, scan)` and
`p.Chord.ToString()` are what the Keys page stores. Don't read Kiln's internals (`KilnText`, `UiNative`, `KeyNames`) by
reflection: `KilnLanguage` and `KeyInput` are the public members for them (`docs/kiln/ui.md`, the XHL-Core table).

**Tool input sessions (dev.32.16+, Kiln.Ui, client only; not yet tried in a real game).** For a tool that takes keys while
the player uses it (a wand, a brush): `ToolInput.Begin(new ToolInputOptions { Keys = [...], Chords = [...], Wheel = true,
Pointer = true, Hotbar = true, HoldActions = [GameAction.PrimaryAttack, GameAction.SecondaryAttack], OnKey = p => ...,
OnWheel = w => ..., OnEnd = why => ... })` returns a `ToolInputSession` (`Ok`, `Reason`, `Active`, `Ended`, `IsDown(code)`,
`Dispose()`). Only what you name is kept from the game and given to you; movement, camera, jump and glider pass through.
`Hotbar` keeps the action bar on its slot (row `client.actionbar_hold`, `ToolInput.HotbarAvailable`); `HoldActions` keeps
game actions released (`client.game_input`). It ends once with a `ToolInputEnd` (`Closed`, `GameMenu`, `Death`, `World`,
`Unloaded`); one session at a time. Guard `ToolInput.Available` (row `ui.tool_input`). Page `docs/kiln/ui.md` "Tool input
sessions".

**The pointer and drag and drop (dev.30.3+, Kiln.Ui; not yet seen in a real game).** In a draw callback: `ui.Pointer`
(`Vector2?`, overlay pixels, `DrawRect`'s space), `ui.ButtonHeld(UiMouseButton.Left)`, and ImGui's drag and drop:
`ui.DragSource("stack", payload, preview)` right after a widget, `ui.DropTarget("stack")` right after another (the payload
text once, on release; else null). Kinds are the mod's own; payloads are text up to 4096 bytes. `SlotClick.Pointer` is
the press position in the same pixels (`Ui.Inventory.OnClick`). Page `docs/kiln/ui.md`.

**The HUD's ammunition and spell lists (dev.30.6+, mod API 0.2.15, Kiln.Ui; not yet seen in a real game).**
`Ui.AmmoList.Provide(AmmoListKind.Arrow | AmmoListKind.Spell, ctx => rows, new AmmoListOptions { Mode = AmmoListMode.Append })`
returns an `AmmoListProvider` (`Refresh()`, `Dispose()`; it also ends at unload). The provider runs on the game's UI
thread when the list's `AmmoListContext` changes (`Kind`, `Held`, `GameRows`, `Session`, `Revision`) and returns
`AmmoListRow(item, count)` rows in its order; `Replace` hides the game's rows (and since dev.31.21 keeps its last rows and
the cursor over the game's new build until Kiln publishes for it, at most 1 s, GitHub #151). `Ui.AmmoList.Picked += pick => ...` gets
a selection wish (`AmmoListPick`: `Kind`, `Item`, `Count`) for this mod's rows the backpack does not hold: send it to the
server half, which validates it and swaps the stack in. Since dev.31.23 the cursor stays on that row until the swap
arrives (the game's selection sync no longer puts it back on the equipped item for that time), at most 1 s, either mode;
`kiln.json` `"ui": {"ammoTrace": true}` traces each pick in kiln.log (docs/kiln/ui.md, "Tracing a pick of the list"). Rows `ui.ammo.list` and `ui.ammo.pick` (`Available`,
`PicksAvailable`); test kit `kiln.AmmoList`. Page `docs/kiln/ui.md`.

**Looks (dev.29.16+; the game look dev.32.2+; not yet seen in a real game).** `UiStyle.Player` (the look the player chose) is the
default for `Ui.Window`, `Ui.Screen` and crafting panels. Since mod API 0.2.35 a window of a mod built for it is drawn in the game's
look ([below](#mod-windows-in-the-games-look-and-uikit-dev322-uikit-dev329)); a theme of your own or `Style = UiStyle.Kiln` opts out
of the frame, and an older mod keeps the look it had. `ui.Palette` reads the look's colours by role.
`Ui.Themes.Define(name, new UiThemeSpec { ... })` makes a theme for windows that keep their own look (`Theme =` on their options, or
`using (ui.Theme(theme))`); `UiThemeSpec.OfferToPlayer = true` lets the player pick it for Kiln's UI. A mod never restyles other
windows. `Ui.LoadFont(path)` and `ui.ModFont(font)` give your windows a font. Wiki
[looks](https://frostdev.io/kiln/wiki/ui-looks); page `docs/kiln/ui.md`.

**Item icons and names (dev.29.15+; not yet seen on screen).** `Ui.ItemImage(id)`, `ui.ItemIcon(...)`,
`Ui.ItemIconsAvailable` draw the icon the game draws for an item (a new item shows its base item's icon until its own is
served); dev.29.16+ `ItemIconTrimmed`, `ImageTrimmed`, `ImagePart`. A server has no icons. The overlay holds up to 960
images. Crafting panels show at production stations only with `CraftingPanelOptions.AtFactories`; there read
`CraftingScreen.Station`, not `Workshop`.

**Values in the game's own UI (dev.28+, client; not confirmed in a real game).** `Ui.Values` replaces the numbers and bars
the game draws for an item (`ItemBar`, `SlotBar`, `HeldBar`) and the local player's health, stamina and mana (`Hud`):
the picture only, never the values. `InstanceItemBar` (dev.32.35+) is `ItemBar` for a provider that reads the exact item
(`UiItemView.ServerEntity`, see the tooltip entry below). `Ui.Values.Slots()` / `SubscribeSlots` read the slots drawn each frame;
dev.29.11+ `GemForgeCandidates()` the forge's GEMS list. Rows `ui.values.*`, `ui.slots.inspect`.

**Graphics (dev.29.18+, client).** `kiln/state/graphics.json` (schema `schema/state-graphics.schema.json`) says what
Kiln's graphics tools and the upscaler behind the game's FSR 3 do. Mods have no managed call for it; native plugins read
`graphics_status` in kiln_ui.h.
`Ui.Available` is false on a dedicated server. dev.20+: `WindowBlock`, `HudLineBlock`, `KeyBindingBlock` and the equivalent
JSON sections bind config and safe `game.*` values without draw code: [blocks.md](blocks.md#ui-as-data).
dev.20+: `StatusLines.Add(() => cachedText)` / `Set("state", text)` report mod status when asked, including on servers.
A source may run on a worker: use a tick-produced snapshot, never game state or tick-held locks. dev.21+: the menu and the
dashboard never wait for a source. They show the lines read last and refresh on a worker, so a new line appears a moment later.
**Placing screens and windows (0.2.0-dev.31.11+, mod API 0.2.20; tested offline, not yet seen in a game).** Positions are
fractions of the viewport (0..1) of the centre unless a pivot says otherwise; sizes are pixels at UI scale 1.
`UiScreenOptions.Position` = where a screen opens (null: the middle, as before). `screen.MoveTo(x, y, pivotX = 0.5f,
pivotY = 0.5f)` / `screen.Resize(w, h)` (also on `UiWindow`; any thread) apply once on the next frame it draws (ImGui
`Always` for that frame); on a closed screen they wait for its next open, on a removed or `FullScreen` one they do
nothing. `screen.Placement` (`UiPlacement`: `X`, `Y`, `Width`, `Height`, `Left`, `Top`, `Right`, `Bottom`) is where it was
drawn last. `RememberPlacement = true` (+ optional `PlacementId`, default the title) keeps the player's place and size per
mod and id in `ui-placement.json` beside `keybinds.json` (config folder), across game starts. Precedence: MoveTo/Resize >
remembered > options; everything Kiln places stays inside the viewport. Beside another mod's screen:
`MoveTo(other.Right, other.Y, pivotX: 0)` with the other's `Placement` shared through `Mods.Send`. Tests:
`kiln.UiPlacement.Frame(screen)`, `PlayerPlaces`, `Remembered`, `Restart` (docs/kiln/ui.md "Placing screens and windows").
**Docking windows (0.2.0-dev.31.16+, mod API 0.2.23, GitHub issue 149; tested offline, not yet seen in a game).** Prefer
it over `Mods.Send` + `MoveTo` for two windows that stay together. The target opts in with `UiWindowOptions.AcceptDock =
true` (+ `PlacementId`); another mod gets `Ui.FindWindow(modId, placementId)` (a `UiWindowHandle`, null when that window
is not there or does not accept docks; a name, so it survives the target's reload, compared by name also with `==`:
`Available`, `Open`, `Placement`) and calls `window.DockTo(handle, DockSide.Left/Right/Top/Bottom, offset = 0)` (offset:
pixels at UI scale 1 along the shared edge), `Undock()`, `DockedTo`, event `DockChanged` (`UiDockChange`: `DockedTo`,
`Side`, `Offset`, `ByPlayer`). Kiln moves the pair together in the same frame on the render thread (drag of either one,
a resize of the shared edge, `MoveTo` of either), keeps it inside the viewport (a dock that becomes active uses the
other side when it does not fit; a group too big for it keeps the target inside), Shift+drag moves one alone and undocks
it (`ByPlayer`), a drop within 16 px of the old side (or the side it was shown on) docks again; a docked window opened
while its existing target is closed waits up to 250 ms for it (one key press for both: no flash), and a window already
shown never jumps when the other one opens. `DockTo` throws for itself and for loops. A remembering docked window keeps
the player's own position, not the dock's. Only windows (not `UiScreen`) dock. Call `DockTo` when the window opens (the
other mod may load later). `ui.WindowMovedByUser` / `WindowResizedByUser`: the player drags or resizes the current
window this frame; `ui.HeldMods` (`KeyMods`, ImGui's io this frame, cleared on focus loss) is the Shift/Ctrl/Alt state:
no `KeyInput` listener needed. Tests: `kiln.UiPlacement.FrameWindows()`, `PlayerDrags(window, x, y, shift)`. Samples:
`mods/samples/DockBook` + `DockNotes` (docs/kiln/ui.md "Docking windows").
dev.22+: `new UiScreenOptions { FullScreen = true }` is a whole-display screen (no title bar, not movable); draw your own
layout with `ui.FontSize(36)`, `ui.BeginChild(id, w, h, UiChildFlags.NavFlattened)`, `ui.Cursor` / `ui.SetCursor`, `ui.LastItem`,
`ui.Selectable(label, selected, width, height)`, `ui.DrawRect(UiLayer.Window, ...)`, `ui.PushColor` / `PushVar` and
`ui.KeyPressed(UiKey.Tab, claim: true)` (docs/kiln/ui.md "Layout for full screens"); `ui.HasLayout` is false on an older kiln.ui.
The Kiln menu (Insert, the MODS entries) lists every engine's mods; `Ui.AddConfigPage` pages show inline in its details.
A UI `command` runs in this game's registry; it does not send chat to a joined server. Use `castAbility` / `applyEffect`
with the same mod on the server for server-side actions. Old callbacks, queued edits and commands cannot outlive their mod load.

**dev.20+ game text:** `Texts.Get/GetPlain(tag)` in `Kiln.Content` resolves English loca. A server needs a client catalog
from the same game build (`kiln catalog build --side client`, local `kiln/catalog/client.json`). `Texts.Status` explains a
missing catalog; `Preload` loads ahead of time. dev.21+: while another thread loads the catalog (`Preload`, or a first call),
`Texts.Get` returns `null` at once instead of waiting; `Texts.Status` says "still loading". Catalogs contain game data and
must not ship in a mod.

## Mod HUD panels (dev.32.38+, mod API 0.2.57)

Client, `Kiln.Ui`. See `docs/kiln/ui.md` under "Mod HUD panels" for separate panel and editor examples.

- For a HUD you draw yourself, register `Hud.Panel(id, new HudPanelOptions { Width = 180, Height = 40 })`
  in `OnLoad`. Keep the handle and the id stable. Set `panel.Visible` when content changes, check
  `panel.IsVisible` in `RenderFrameEvent` and draw at `panel.Rect` in pixels. Multiply local sizes by
  `panel.Scale` once. `HudPanelUnits.Canvas1080` uses viewport height / 1080 on both axes, including offsets.
  The default `UiPixels` follows UI scale. The panel works without an editor. Registration requests no frames.
  Supply `Preview` for hidden or conditional content during arrangement. Draw it on `UiLayer.Background` using
  the handle's geometry even though `IsVisible` is false. Kiln calls it as its owner before editor screens.
- An editor mod opens its own screen, obtains the single `Hud.BeginArrangement()` session if available and
  edits fresh `Hud.Panels` snapshots. `MoveTo` uses the top left in pixels, `Resize` an absolute multiplier.
  The session's `Reset` stages defaults. `Apply` saves per profile in `_hud-layout.json` with a deferred write.
  `Cancel` or disposal drops the draft. Dispose in the editor mod's screen close callback.
- A `LineGroup` snapshot represents all `Hud.Show` and `HudLineBlock` lines at one original anchor across mods.
  During arrangement Kiln measures a label-sized rectangle for covered or empty groups without drawing a
  label or calling covered providers. EMF's Lua lines and the game's own HUD are separate.

## Mod windows in the game's look and UiKit (dev.32.2+, UiKit dev.32.9+)
Kiln.Ui, client. Normal API since 1.0.0 (before it, opt in once with `<NoWarn>$(NoWarn);KILNX033</NoWarn>`). A mod built with this kit asks for mod API 0.2.35 (the widget set) or 0.2.37 (`UiKit`), so an older Kiln refuses to
load it instead of failing at the first call. Pages: `docs/kiln/modding/game-look-ui.md` (the guide), `docs/kiln/modding/ui-kit.md`,
`docs/kiln/modding/mod-icons.md`; `docs/kiln/kiln-menu.md` shows players the menu. Not yet seen in a real game with a mod's own page.
- **The window.** A `Ui.Window` or `Ui.Screen` of a mod built for 0.2.35 or later gets the game's frame, a title row with a close
  button, a solid reading surface, the world dimmed and blurred behind it (`UiWindowOptions.Backdrop = false` keeps it sharp,
  `TitleBar = false` drops the title row) and the player's UI scale. dev.32.37+: the title row shows the mod's own icon
  (`UiWindowOptions.TitleMark` / `UiScreenOptions.TitleMark`, default `UiTitleMark.OwnerIcon`; Kiln's mark when the
  mod has no icon; a default change, no rebuild needed); `TitleMark = UiTitleMark.KilnMark` keeps Kiln's mark, `UiTitleMark.Of(image)` or a `UiImage` shows any
  image while it lives (Kiln does not own it), `UiTitleMark.Of(ModIcons.Of(id))` another mod's picture. Plain ImGui drawn inside takes the look's colours and font:
  `ui.TokenLook()`. Leave `Style` at `UiStyle.Player` and define no theme: a custom `UiThemeSpec` takes the frame away. A screen's
  width and height are capped at the display since 0.2.37, so a 1560 x 860 page still fits at the largest Kiln size.
- **The pieces.** Sizes are UI units (pixels at 1920 x 1080, times `ui.Scale`). `UiGameLook` gives the tokens (`UiToken`, `UiMetric`),
  the game's text styles (`GameTextStyle.UiScreenTitle` to `UiPlaceholder`, `ui.StyledText`), its art (`UiGameLook.ArtAt(path)`,
  `ui.NineSlice`) and controller glyphs; `UiGameLook.ArtPaths(prefix)` (since 0.2.0-dev.33.23) lists the art paths this
  build declares, so a mod asks instead of hardcoding names; `ui.TokenOverride` changes a token for one window. The widget
  set: `ui.ActionButton`, `Toggle`, `CheckOption`, `ValueSlider`, `Dropdown`, `TextBox`, `SearchField`, `TabStrip`, `KeyHint`,
  `HintBar`, `ListRow` with `UiScrollList`,
  `Card`, `ItemSlotTile`, `ValueRow`, `StateBadge`, `InfoTip`, `InfoLine`, `Meter`, `SectionDivider`, `FocusRing`, `BeginGamePanel` /
  `EndGamePanel`, with `UiWidgetOptions` and `ui.LastWidget`. Check `UiWidgets.Available` (false on a dedicated server); keep a plain
  ImGui path for it.
- **Your mod in Kiln's menu.** A `mod-icon.png` (256 x 256 sRGB PNG, transparent, at the mod root; or the manifest's `icon`) shows on
  the Mods and Settings pages and in the launcher; `ModIcons.Of(modId)` gives the picture for a window of your own. A typed config
  becomes a Settings form with no code; `Ui.AddSettingsActions(modId, new UiSettingsActions { ... })` adds a row of buttons under it.
  `Ui.AddMenuSection(modId, new UiMenuSection { Title, Draw, ... })` (mod API 0.2.36) adds a page of your own to the menu's rail: two
  per mod, refused with a reason on the handle (`Added`, `RefusedReason`) and never thrown; `Ui.OpenMenuSection(modId)` opens it.
  `Ui.OpenSettings(modId)` opens the menu's **Settings** section on your mod's settings form (the directory with no mod
  named; false when the mod has nothing in Settings or the overlay is unavailable). `await Ui.Confirm(title, body, yes, no, token)` asks a yes or no (the safe choice focused). `Ui.OpenEntityScreen`,
  `Ui.CreateCharacterPreview` and `Ui.CharacterPreviewCapability` open the game's own screens and draw a character (check their
  capabilities first). Since 0.2.0-dev.32.30, `UiCharacterPreview.Rotation` gets or sets the preview's yaw angle in radians from
  any thread without invalidating `Ready` (non-finite values throw `ArgumentOutOfRangeException`).
- **`UiKit` (mod API 0.2.37): a page that looks like Kiln's own.** Keep one `UiKit` per window and start it at the top of each frame:
  `var k = _kit.Begin(ui)` (in a menu section: `Begin(ui, page)`, which takes the shell's scale and navigation state). Then lay
  the page out in `k.ContentArea`: `k.Split(area)` gives the list book and the framed inspector; `BookHead`, `BookLayout` (search,
  list, foot), `BookFoot` with `RangeText(list)`; `InspectorTop(info, icon or picture, caption, heading)` and `InspectorFootBottom`;
  `Divider`, `Pair`, `Paragraph`, `Text` (the game's type styles; `Measure`, `Fit`, `LineHeight`, `Tip`); `Hit` (a clickable area
  with the game's hover and focus sounds) and `Tile` for rows drawn by hand; `ItemSlot` (draw only, for drag and drop; `CountText`);
  `EmptyState`, `Badge`, `Focus`, `Icon`, `ModPicture`; `U(units)`, `Scale`, `Tokens` and `NavVisible`. Rows are `ui.ListRow` in a
  `UiScrollList`. A row's icon is any `UiImage` (`Ui.ItemImage(item)`, `ModIcons.Image(icon)`, `UiGameArt.Image`): the images Kiln
  gives are Kiln's, so ask again each frame. `ui.MeasureHintBar(hints)` measures the hint bar for a foot that also holds a message.
- **Rules Kiln's pages follow.** A row shows a `DisplayName`, never an id or a debug name and never an id line under a name (an id
  only on hover or in a raw view). A choice is a `Dropdown`, `Toggle`, `ValueSlider`, item slots or a list to pick from, not a text
  field the player types an id, an enum or a time into. A state is a badge with words, not a colour alone. Every action is a widget or
  a `k.Hit` area so the d-pad reaches it, and focus visuals show only while `k.NavVisible`. Use the tokens' metrics and colours, not
  numbers of your own.
- **Never ship the game's art.** The font, UI textures, sounds and glyphs are read from the player's own game while it runs; where
  one cannot be read, the kit draws Kiln's flat fallback.
- The signatures of `UiKit`, the widget set and the game look are in [api-index/](api-index/INDEX.md); how to use them is in the
  pages above. Sample (the repository's UI preview): `tools/ui-preview/Kiln.Ui.Preview/KitSample.cs`.

A panel with a list (client; the screen made and the key registered in `OnLoad`):
```csharp
private readonly UiScrollList _list = new();          // one per list, kept across frames
private readonly List<string> _homes = new() { "Harbour", "Ridge" };

public override void OnLoad()
{
    var screen = Ui.Screen("Homes", ui =>
    {
        if (!_list.Begin(ui, "homes", _homes.Count, 60)) return;
        foreach (var i in _list.Visible)                  // only the rows on screen
            if (ui.ListRow("home" + i, new UiRowContent { Title = _homes[i] }, new() { Selected = i == _list.Selected }))
                _list.Selected = i;
        _list.End();
    });
    KeyBindings.Register("mymod.homes", "F8", () => screen.Toggle(), "My homes");
}
```

## The game's key-hint bar and compass (dev.32.13+)
Kiln.Ui, client only. Key hints were seen in the game with keyboard and mouse; controller buttons not yet. Page:
`docs/kiln/services/game-hud.md`.
- **Key hints.** Check `Ui.GameHints.Available` (capability `ui.game_hints`; off on client 26430625), then
  `Ui.GameHints.Set(id, new GameHint(label) { Key = ..., Pad = ..., Binding = ..., Screens = [HudScreen.StorageChest], When = s => ..., Order = 0 })`.
  The game draws the entry like its own (its key cap or controller glyph, your label) before its own entries, on the screen's main
  bar. Since 0.2.0-dev.33.40 the cap should match the key or button your `Binding` uses. An entry with no key for the device in
  use shows its label without a cap. At most `Ui.GameHints.MaxShown` (8) from every mod; the bar doesn't wrap, so use one or two per screen. `When` runs as your mod on the UI thread
  each UI frame; one that throws takes its entry off. `Set` returns `GameHudResult` (`Ok`, `Reason`) and never throws for a refusal;
  `Remove(id)`, `Clear()`, unload removes all. The entry only shows a key: handle the key with a `KeyBinding`.
- **Compass marks.** Check `Ui.GameCompass.Available` (`ui.game_compass`, also needs kiln.render and `render.camera`), then
  `Ui.GameCompass.Set(id, new GameCompassMark(position) { Color, Glyph = GameCompassGlyph.Star, Image, Size = 24, MaxDistance, Label })`.
  Kiln draws it over the game's compass at its bearing from the camera's pivot, on the play HUD only. Draw your own with
  `Ui.GameCompass.TryPlace(frame, position, out place)` inside a `RenderFrameEvent` handler. Kiln's own compass strip is
  Kiln.Markers, a different thing.

## Rows on the game's own screens (dev.32.15+)
Kiln.Ui, client only; not yet seen in a running game. Page: `docs/kiln/services/game-screen-rows.md`; sample `AltarRows`.
- **Ask the screen first.** `Ui.GameScreenRows.Support(HudScreen.FlameAltar)` (never null) says `Available` (with
  `UnavailableReason`), `ValueRows`, `NextValues`, `ActionRows`, `Tooltips`, `ValuePlaces`, `ActionPlaces`, `MaxRows` and its
  `Capability` (`ui.screen_rows.<screen>`); `Ui.GameScreenRows.Screens` lists every screen Kiln knows rows for on this build
  (today `FlameAltar` and `AltarUpgrade`). Screens are sigdb data: there is no per-screen API.
- **Value row:** `Ui.GameScreenRows.Set(id, new GameScreenRow(HudScreen.FlameAltar, label) { Value = s => "40 m", Next = s => "50 m", Place = GameScreenRowPlace.Before, Order = 0, When = s => ... })`.
  The game draws it in the screen's stat list like its own block; `Next` (optional) after the game's upgrade arrow. `Value`,
  `Next` and `When` run as your mod on the UI thread every UI frame while the screen shows; one that throws takes the row off.
- **Action row:** `new GameScreenRow(HudScreen.FlameAltar, "Do it") { OnPress = s => ... }`: one of the game's menu entries
  on that screen; `OnPress` runs as your mod on the UI thread after the frame it was pressed. No value on an action row.
  The game knows entries by place: a press in the frame a row comes or moves is dropped, and a row going from before the
  game's entries can pass that frame's press to the entry moving up. Prefer `Place = After` and no flickering `When` on actions.
  `AltarUpgrade` takes action rows after its Upgrade button only (`ActionPlaces` is `After`; `Place = Before` is refused there).
- `Set` returns `GameHudResult` (`Ok`, `Reason`) and never throws for a refusal (unknown or unavailable screen, a kind, place,
  next value or tooltip the screen lacks, value plus action, a label empty or over 128 UTF-8 bytes, a ninth row of a kind).
  `Remove(id)`, `Clear()`, unload removes all. Rows show one frame after their screen opens. Native: `kiln.ui.screenrows` v1.

## Floating damage numbers
Kiln.Ui (dev.32.30+), client only; not yet seen in a running game. Page: `docs/kiln/services/damage-numbers.md`.
- **Change text/colour or hide per hit.** Check `Ui.DamageNumbers.Available` (capability `ui.damage_numbers`), then
  `Ui.DamageNumbers.Subscribe(ev => { ev.Text = ...; ev.Color = ...; ev.Hide = ...; }, order: 0)`. Runs once on the UI
  thread on a number's first draw with hit metadata (`Target`, `Part`, `Attacker`, `Source`, `ImpactId`, `Amount`,
  `HealthChange`, `Flags`, `DamageTypes`, `HasDamageType`, `WeaponCategory`, `AttackCategory`, `Reaction`, `WorldPosition`,
  `OriginalText`, `IsImmune`, `IsResourceChange`, `IsCritical`, `IsWeakspot`, etc.). Five consecutive faults isolate the
  handler; dispose or unload to unregister.
- **Hide globally.** `Ui.DamageNumbers.Hidden = true` suppresses all game-drawn numbers while still firing `Subscribe`
  handlers and tracking `Live` snapshots (reverts automatically on mod unload).
- **Read live numbers.** `Ui.DamageNumbers.Live` and `Ui.DamageNumbers.CopyLive(dest)` return per-frame double-buffered
  `DamageNumberSnapshot` entries (`ScreenPosition`, `CanvasPosition`, `AgeSeconds`, `DurationSeconds`, `Alpha`, `Scale`,
  `Text`, `Color`, `Hidden`, `WorldPosition`, and hit metadata). Native: `kiln.ui.damagenumbers` v1.

## Enemy health bars
Kiln.Ui (dev.32.34+), client only; not yet seen in a running game. Page: `docs/kiln/services/enemy-bars.md`.
- **Hide hostile bars & level badges globally.** Check `Ui.EnemyBars.Available` (capability `ui.enemy_bars`), then set
  `Ui.EnemyBars.Hidden = true`. Owned per mod without changing saved HUD settings; leaves friendly/tamed widgets and the
  separate top-of-screen boss banner untouched, and reverts on mod unload.
- **Hide per enemy.** `Ui.EnemyBars.Hide(entity)` / `Show(entity)` / `ClearHidden()` / `IsHidden(entity)` hide any named
  entity refcounted across mods; reverts on mod unload or world stop/disconnect.
- **Read live anchors while hidden.** `Ui.EnemyBars.Live`, `Ui.EnemyBars.CopyLive(dest)`, and
  `Ui.EnemyBars.TryGetAnchor(entity, out snapshot)` return `EnemyBarSnapshot` (`ScreenPosition`, `CanvasPosition`,
  `Alpha`, `Scale`, `Health`, `MaxHealth`, `Level`, `Kind`, `IsHiddenByMod`, `IsHiddenByGame`, `IsVisible`, `IsHostile`,
  `IsClamped`, `DisplayName`), recorded before suppression skips drawing. Native: `kiln.ui.enemybars` v1.

Since 0.2.0-dev.33.25 `UiWindowOptions.Movable` and `Resizable` say whether the player may move or resize a window.
## The game's own HUD parts
Kiln.Ui (dev.33.1+), client only; seen in a game on one build (read, hide, arrange), the saved layout as a difference from the game's place not yet. Page: `docs/kiln/ui.md`, "The game's own HUD parts".
- **Read where a part is.** Check `Ui.GameHud.PartsAvailable` (capability `ui.game_hud_parts`), then `Ui.GameHud.Parts` or
  `Ui.GameHud.TryGetPart(GameHudPart.Hotbar, out var p)`: `p.ScreenRect` is where the game draws it now in pixels, with the
  player's layout applied (null when Kiln cannot tell); `p.GameRect` is the game's own place in UI units. Reading keeps Kiln's
  hooks wanted for five seconds, so read again each time. The list is empty until the next UI frame after the first read.
- **Hide a part.** `var h = Ui.GameHud.Hide(GameHudPart.Compass);` and `h.Dispose()` to show it again. The handle belongs to your
  mod and goes when it unloads. An open arrangement shows hidden parts.
- **Arrange the parts.** Each seen part is a `Hud.Panels` entry (`ModId` `@kiln`, id `game-<name>`, `GamePart` set) that
  `HudArrangement` moves, scales, hides and resets like a mod's panel. `Buffs` and `Shroud` follow `Vitals` and `Compass`, and
  `Oxygen` follows `Hotbar`.
- **Hide the whole play display** (33.37+). Keep the hold until the cutscene ends (`scene` is its task):
  ```csharp
  if (!Ui.GameHud.PlayDisplayAvailable) return;
  using var hold = Ui.GameHud.HidePlayDisplay();
  await scene;
  ```

## Also new in dev.33
Client only. Each has its own capability or refusal: read it in the XML docs before relying on it. Most were tried only in
tests, not in a running game ([versions.md](versions.md)).
- `Ui.OpenSettings()` (33.11+): opens Kiln's settings at your mod; false when it cannot.
- Map: `Map.DrawCanvas`, `Map.LimitPan` (33.3+), `Map.OpenMenu(MapMenuTab.Inventory)` (33.7+, the game's menu at a tab).
- World: `Render.DrawSurface(surface, pass)` (33.3+, a render texture on a rectangle in the world, hidden by walls).
- `Ui.CreateEntityPreview(subject, width, height)` (33.7+, a creature or player drawn in your window).
- Input: `GameInput.OnSampleWith` (33.18+, also while the game window is not in front), `PadInput.OnTouchpad` (33.3+),
  `KeyBindings.RegisterSlots` (33.7+, extra slots named `keyboard.name` or `controller.name`), `Ui.Inventory.MarkOf` (33.23+),
  `GameInputAmmo.AmmoOf(kind)` (33.23+, the arrows, spells or bait the player can pick for the item in hand).
```csharp
var keys = KeyBindings.RegisterSlots("cast", "F", new Dictionary<string, string> { ["keyboard.second"] = "G" }, () => Cast());
```

## The player's own HUD bars
Kiln.Ui (dev.32.37+), client only; not yet seen in a running game. Page: `docs/kiln/services/player-bars.md`.
- **Where each bar is.** `Ui.PlayerBars.TryGet(PlayerBar.Focus, out var a)` / `CopyAll(span)` (value structs, no
  allocation) give `PlayerBarAnchor`: `CanvasPosition`/`CanvasSize`, `ScreenPosition`/`ScreenSize` (window pixels when
  `HasScreenRect`), `IsVisible` (drawn in the latest UI frame), `WasSeen`, `Value`, `Max`, `Frame`, `DisplayName`. Bars:
  `Health`, `Mana`, `Stamina`, `Focus`. Capability `ui.player_bars`.
- **Tick marks.** `Ui.PlayerBars.SetTickSpacing(bar, spacing)` draws the game's own ticks every `spacing` value units
  (0 = none; more than 512 ticks on the bar = none); per mod, most recent wins, cleared on unload; written only while the
  game draws the bar. Natively only mana has ticks, and there are no major ticks.
  `ClearTickSpacing`, `GetTickSpacing`; anchors report `TickSpacing` and the game's `GameTickSpacing` (mana: spell cost).
- **HUD focus-full sound.** `Ui.PlayerBars.PlayFocusFullCue()` (capability `ui.focus_full_cue`) posts the HUD's own
  focus-full event (the sound only); presentation only. The bar's full pulse follows its value: no call triggers it.
- **Weapon glow and sound when focus fills.** `Abilities.SpecialAbility` (Kiln.Abilities): `SpecialAbilityFullEvent`,
  `CopyRecent(span, ref cursor)`, `FireLocal()` (client: the local player) and `Fire(entity, world)`; makes the game's own
  test pass, changes no game state. Capability `abilities.special_full`. Page: `docs/kiln/services/special-ability.md`.
  A mod composes "ready at my cost" from these: focus crossing the cost (`PlayerBarAnchor.Value` or `CombatChangedEvent`)
  + `FireLocal()` + `PlayFocusFullCue()` (recipe: player-bars.md "A ready cue at your own cost").
  Native: `kiln.ui.playerbars` v1, `kiln.special_ability` v1; gameFunctions tap `abilities.specialAbilityUpdate.chargeCheck`.

## The game's inventory slots, item detail and outlines (dev.30+)
Kiln.Ui, client only. Everything here happens in one player's game: the server and other players see nothing unless your mod
sends a message (`Network`). A click is a wish, never authority: send the item's id to your server half and check there. Page
`docs/kiln/ui.md` "The game's inventory slots"; samples `SlotMarks`. Not yet seen in a real game.
```csharp
// Ctrl+click marks an item; the game never sees the press (no pick-up)
Ui.Inventory.OnClick(new SlotClickOptions { Modifiers = SlotModifiers.Ctrl }, click =>
{
    if (click.ItemEntity.Value == 0) return;                    // an empty slot, or a plain stack (no item entity)
    Ui.Inventory.Mark(click.ItemEntity, new SlotMark(new Color(235, 60, 50)));
});
using var tint = Ui.Inventory.MarkWhen(s => s.Rarity == ItemRarity.Legendary ? new SlotMark(Color.Red, SlotMarkStyle.Fill) : null);
using var panel = Ui.Inventory.AddPanel("Auto Loot", (ui, screen) =>          // docked beside the backpack or chest slots
{
    if (ui.Button("Salvage marked")) channel.SendToServer(new SalvageRequest(screen.Container.Value));
}, new InventoryPanelOptions { Screens = InventoryScreens.Chest, Width = 240 });
Ui.Tooltip.AddLines(myItem, (in UiValueContext c, in UiItemView v) =>          // lines in the game's own item view
    UiTooltipLines.With(new TooltipLine("+12 % fire damage", TooltipColor.Positive)));
Ui.Tooltip.AddValues(myItem, (in UiValueContext c, in UiItemView v) => UiTooltipScale.By(1.25f));   // scales its numbers
```
- **`Ui.Inventory`**: `OnClick(options, handler)` (`Button`, exact `Modifiers`, `Take` keeps the press from the game, `Pad` for
  a controller press on the `Selected` slot), `Mark` / `Unmark` / `ClearMarks` and `MarkWhen(rule)` (a mark follows the item;
  `SlotMark(Color, Style = Border/Fill/Corner, Thickness)`), `Hovered`, `Selected` (30.5, the controller's focus),
  `AddPanel(title, draw, options)`, `Screen` and `ScreenChanged` (an `InventoryScreen`: `Kind`, `Hud`, `Container`, the
  chest's entity, which is the server's id for a chest the server sent). `InventoryScreens` is `Backpack`, `Chest` or `All`.
  Marks and clicks work on the backpack, the inventory menu, chests, stations and NPC crafting, never the play view's
  hotbar for clicks. Rows `ui.slots.click`, `ui.slots.inspect`, `ui.inventory.panels`, `ui.screens`.
  They do not reach a crafting screen's recipe list (the game draws its entries as plain icons, not item slots; checked
  dev.32.12): use `Ui.Crafting.Current.Recipe` with `Ui.Crafting.AddPanel`, or `AddTab` / `AddSubcategory`.
  dev.31.9+ (#117; read from the game's code, not yet seen in a game): marks under the game's item menu (right-click a
  slot) and other popups are left out (row `ui.popups`), and `GameScreen.PopupOpen` (`Ui.Screens.Current`, `UiTick`) is
  true while one is open, for a mod that draws over the game's screens itself. dev.33.23+ (#360, same caveat): marks under
  the game's floating item tooltip at a chest or the Character screen are left out too (row `ui.item_viewer_popup`); the
  tooltip does not make `PopupOpen` true. No API for the tooltip's rectangle.
- **The item's identity.** `SlotClick.ItemEntity` / `VisibleSlot.ClientEntity` is this game's entity, only for items with an
  item entity of their own (weapons, tools, armour, cans); a plain stack has none. `VisibleSlot.ServerEntity` (30.5) is the
  server's id for the local player's slots and the open container. `VisibleSlot.Rarity` and `Level` (30.5; also on
  `SlotClick`) are what the slot's tooltip shows, so a `MarkWhen` rule can tell a Legendary staff from an Uncommon one
  without `Items.Read`. `SlotClick.Pointer` is the press position in `UiDraw`'s pixels.
- **`Ui.Tooltip`** draws lines into the game's **own** item detail view (`TooltipPlace.End` or `TooltipPlace.AfterStats`; colours
  `TooltipColor`: the rarity colours, `Positive`, `Negative`, `Muted`) and scales the item's power and armour where the view
  computes them (`AddValues`: the main number, its breakdown by damage type and the perk rows' shares, in the full view and
  a container's compact popup; block, parry, crit chance and flat stats stay; a picture on this client only). Since 0.2.0-dev.32.30, compact hover popups also draw `TooltipPlace.AfterStats` lines before
  `TooltipPlace.End` lines (same order as the full item detail panel). Lines also list in Kiln's Item details window, which is
  the fallback where the game's view cannot take them. 16 lines per view for all providers. Rows `ui.values.tooltip_lines`,
  `ui.tooltip.lines`, `ui.tooltip.values`. Which item a provider is shown: `AddLines` / `AddValues` (and `Ui.Values.TooltipLines`, `ItemBar` and the other bars) know
  the item's type only. `AddInstanceLines` / `AddInstanceValues` and `Ui.Values.InstanceItemBar(item, provider)` (the
  detail view's number and bar; same arguments as `ItemBar`) (dev.32.35+) also get
  `UiItemView.ServerEntity` (flag 2): the server's id of an item in the local player's or the open container's inventory
  that the last UI frame drew (read its synced values with `InstanceData.Synced(v.ServerEntity)`); it is `EntityId.None` for
  another holder's item, a plain stack and a synthetic detail (flag 16, a recipe): a provider needing the instance passes
  then. It needs the `ui.slots.inspect` row; registering an instance provider brings its capture in (a little work in every
  UI frame), so use it only when the provider reads the item's own data, and register it when that data exists. On an older
  Kiln it registers as a plain provider and ServerEntity stays None. A slot bar is never given it. TestKit:
  `FakeUiItem.ServerEntity { get; init; }` with `KilnHarness.UiValues.DetailLines` (instance lines only) and
  `Draw(0, ...)` (`InstanceItemBar` only).
- **`Ui.Values.ItemDetail(entity | item, level?, rarity?)`** (30.5, row `ui.item_detail`) reads the text and numbers the game
  built for an item panel the player **has inspected**: `UiItemDetailResult` (`Ok`, `Reason`, `Snapshot` with `Lines`). It
  computes nothing: an uninspected item answers `Ok = false`. Any thread; presentation data, never gameplay authority.
  Pass a `VisibleSlot.ClientEntity`, never a server entity.
- **Controller keys** (30.5): `KeyBindings.Register("fav.mark", "Pad:LS", ...)`. Names `Pad:A` `B` `X` `Y` `LB` `RB` `LT`
  `RT` `LS` `RS` `Start` `Back` `Up` `Down` `Left` `Right`, and combinations with a shoulder or trigger held (`Pad:LB+A`).
  They never mix with Ctrl, Shift or Alt; an older Kiln's `KeyChord.TryParse` says false. `KeyChord.IsPad`.
- **Key contexts** (`KeyContext`, `binding.SetContext(context, value)`): the binding fires only while
  `context.Active == value`; `SetContext(null)` makes it global again. 1.0+: `binding.Context` (the same `KeyContext`
  instance) and `binding.ContextValue` read it back, null when none; any thread. Page `docs/kiln/ui.md` "Contexts and clicks".
- **Controller rumble** (dev.32.37+, mod API 0.2.56, Kiln.Ui, client only; not yet tried in a real game): `PadRumble.Play(
  PadRumble.ActiveController, low: 0.8f, high: 0.3f, TimeSpan.FromMilliseconds(250), fade: true)` returns a `RumbleHandle`
  (default = refused or not available; `IsValid`). `low` = the heavy left motor, `high` = the light right one, 0..1 (clamped);
  `TimeSpan.Zero` plays until `PadRumble.Stop(handle)` (not with `fade`). `ActiveController` (-1) = the controller the player
  last moved; else 0..3. Effects on one controller mix (each motor at the strongest); `StopAll()` ends this mod's; they end at
  unload. `PadRumble.State(c)` (`Low`, `High`, `Effects`, `LastResult`, `Sets`), `Available`, `GameRumble` (the player's
  "Controller rumble" setting, read only; it does not gate your effects). XInput only: an Xbox pad, or a PlayStation pad with
  Steam Input on (shown to the game as an Xbox pad); a DirectInput pad gets nothing (`State(c).LastResult` 1167). Calls never
  wait for the pad (writes on Kiln's thread); motors pause while the game is not in front, stop on exit and on a crash. The game's own vibration sounds:
  `Audio.OnGamepadVibration` (Kiln.Audio, `quests-talents-sounds.md`). Docs: `docs/kiln/ui.md` "Controller rumble".
- **Adaptive triggers** (1.0.0+, client only, wired DualSense or DualSense Edge on USB; seen in the game on a DualSense,
  also through this C# API): `PadTriggers.Set(controller, PadTrigger.R2, effect, duration)` returns a `TriggerHandle` (default =
  refused, or no backend; a valid one can still wait for a controller: ask `State(c)`). Effects: `PadTriggerEffect.Resistance(start 0..9, strength 1..8)`, `.Weapon(start 0..8, end
  start+1..9, strength)`, `.Vibration(start, strength, hz 1..255)`. `TimeSpan.Zero` holds until stopped, mod unload or world change. `TryGet(handle, out slot, out side, out effect, out duration)` reads the live request. The
  newest effect on a trigger plays and the one before it comes back, so to replace one, `Set` the new effect first
  and `Stop` the old handle after it (the other order lets the trigger go loose for a moment). `StopAll()`,
  `State(c)` (`Available`, `Reason`, `L2`, `R2`). `PadTriggers.OnGameEffect(c => ...)` (always `None` while the player
  uses mouse and keyboard): which effect the
  game requests (`c.Effect`, a `GameTriggerEffect` such as `BowCharging`, `SpellFire`, `FishingReelIn`), first the last one Kiln
  knew (can be an old `None` for one step; no call before the game's first request), then each change, on the UI thread; `c.Enabled` = the player's setting, which your mod must respect itself. The game gives no
  strength and no trigger. Throws `KilnUnavailableException` when `ui.pad_triggers.game` is off. Tests:
  `kiln.Input.SetGameTrigger(...)`. Docs: `docs/kiln/modding/windows-content-and-controller.md` "Adaptive triggers".
- **Outlines** (30.3+): `Ui.World.Outline(entity, new OutlineOptions { Color, Pulse, Priority, Duration, ThroughWalls = true })`
  lights an entity's model with the game's highlight and returns a `WorldOutline` to dispose. `ThroughWalls` (30.5, row
  `ui.world_outline.through_walls`, `Ui.World.ThroughWallsAvailable`) adds Kiln's own silhouette that shows through walls;
  asking while the row is off throws `KilnUnavailableException`. Since 0.2.0-dev.32.13 the silhouette has the model's own
  (convex) shape: `OutlineOptions.Silhouette` = `SilhouetteShape.Auto` (default: the model's hull, the box until it is
  known), `Box` or `Mesh` (only the model's shape; row `ui.world_outline.mesh`, `Ui.World.MeshSilhouettesAvailable`,
  else `KilnUnavailableException`); `GlowIntensity` (0..1] scales its halo, fill and edge. `WorldOutline.SilhouetteShown`
  (Mesh, Box, Live or null) and `SilhouetteReason` say what the last frame drew and why not. Client only.
  Since 1.0 (not yet seen in a running game): `outline.SetColor(color, pulse)` recolours a running outline, every frame if
  you like (`Color`, `Pulse`, `ShownColor` read it). Up to four colours at once: `Ui.World.OutlineColors` (`Room`, `Used`,
  `Wanted`, `TakenByOthers`, `Reason`). `SilhouetteShape.Live` = a creature's moving shape through walls (at most 32, each
  costs like one more creature; `Ui.World.LiveSilhouettesAvailable`; drawn as Auto where it can't be).
  `Ui.World.ShapeOutline(GameModelRef, position, ShapeOutlineOptions)` shows a model's shape where the game draws nothing
  (`MoveTo`, `SetColor`, `State`; guard with `Ui.World.ShapeOutlinesAvailable`). `docs/kiln/render.md`.

## Visual overrides and transmog (Kiln.Visuals, dev.32.30+)
Add `<KilnServices>Visuals</KilnServices>` (page: `docs/kiln/services/visuals.md`). Visual overrides change what an actor wears or
glides with visually on players and NPCs without modifying inventory or stats.
- **Capabilities & replication.** Guard appearance overrides with `Visuals.Available` (`Visuals.EquipmentCapability`,
  `visuals.equipment`) and glider overrides with `Visuals.GliderAvailable` (`Visuals.GliderCapability`, `visuals.glider`). Check
  `Visuals.SyncCapability` (`visuals.sync`) when you need to know whether `kiln:visuals` v1 client sync is active. Vanilla joined
  clients already see weapon, shield, and glider overrides via game state replication; armour slots and dyes replicate to joined
  Kiln clients over `kiln:visuals`.
- **Slots, priority, and flags.** `VisualSlot` covers `Head`, `UpperBody`, `Arms`, `LowerBody`, `Feet`, `Shield`, `MainHand`, and
  `Glider`. Build entries with `VisualOverride.Show(slot, item, dye, flags, priority)`, `VisualOverride.Hide(slot, priority)`, or
  `VisualOverride.Clear(slot)`. Within each `(entity, slot)`, higher `Priority` wins across mods, and equal priorities break
  deterministically by native owner id. `VisualOverrideFlags` supports `ApplyWhenEmpty`, `ClearDye`, and `PreserveAnimationSets`
  (for instance, keeping fist/weapon animations when replacing or hiding held gear).
- **What a player is seen in (1.0+).** `Visuals.Seen(player, slot)` returns `SeenGear`: `State` (`Unknown` = can't be read now,
  `Empty` = nothing there, `OnBody`, `OwnEntity`), `Item`, `Entity`, and `AttachTo` + `AttachSlot`, the pair to give `Vfx.PlayOn` for
  every slot. `SeenGearChangedEvent` (`Player`, `Slot`, `Before`, `Now`) is how to play a loop on an open glider wing: play when
  `Now.IsShown`, stop when not. Server and client. One certain piece: `seen.Is("Armor_T0_Fur_Chest")` (internal name, id,
  `"my-mod:item"` or the name players see), the same on a joined client, where `Items.Get` and `Items.Lookup` are null; for a worn
  piece `player.Equipment?[slot].Is(...)`. Lasting loops belong in each player's game (`Client.Post`): a joiner doesn't see a loop the
  server started. A full example: `modding/worn-effects.md`.
- **World actors vs. client previews.** Server tick-thread code calls `Visuals.Set(entity, ...)` / `Visuals.Clear(entity, slot)` /
  `Visuals.ClearAll(entity)` (single entry or `ReadOnlySpan<VisualOverride>`), and any thread can read the winning entry via
  `Visuals.Effective(entity, slot)` (watch server-authoritative changes with `Visuals.EffectiveChanged`). Client UIs (such as
  wardrobe or dye pickers) can preview unconfirmed looks locally from any thread with `Visuals.SetLocalPreview`,
  `Visuals.ClearLocalPreview`, and `Visuals.ClearAllLocalPreview`; local previews always win locally over synced server overrides
  regardless of `Priority`, do not replicate over the network, clear automatically on disconnect/world change, and are reflected
  inside `UiCharacterPreview`. All overrides owned by a mod are cleared automatically when that mod unloads.
- **Colours (dev.32.35+).** Guard with `Visuals.ColorsAvailable` (`visuals.colors`). `VisualColors(c0, c1, c2)` (three `Color`s,
  `VisualColors.All(c)`) are the piece's three tint colours. Per slot: `VisualOverride.Recolor(slot, colors, priority)` keeps the
  worn piece and changes its colours, `Show(...) with { Colors = colors }` swaps and colours; works in `Set` and
  `SetLocalPreview`; not on `Hide` or `Glider` (`ArgumentException`). Per item (server tick thread, needs
  `saves.instance_data`): `Visuals.SetItemColors(item, colors)` / `ClearItemColors(item)` / `ItemColors(item)`; the colours follow
  the item between players and chests, through saves, and go when it is destroyed. Precedence: local try-on > any mod's override
  (any priority) > item colours > the worn dye. Kiln clients only (`kiln:visuals2`); trim without a tint channel keeps its
  colour; the equipment screen and `UiCharacterPreview` show the dye, not the colours. No cost or limit policy: mods add their own.
  Pick colours with `ui.ColorPicker(id, ref color, swatches)` (a square and a hue bar, no text field; `docs/kiln/ui.md`).

## Native backpack scrolling (dev.32.30+)
Client capability `ui.backpack_scroll` automatically adds native vertical scrolling to the backpack grid above the action bars when
an `InventorySetup` mod enlarges the player backpack past the game's vanilla 128-slot panel limit (up to 512 items). There is no C#
API to call. Players can disable it via `"ui": { "backpackScroll": false }` in the game folder's `kiln.json` or
`KILN_BACKPACK_SCROLL=0` (`KILN_BACKPACK_SCROLL=1` overrides `kiln.json`), and Kiln's crash guard writes
`kiln/state/backpack-scroll.trying` (auto-disabling to `.off` if rendering faults within 48 frames).

## Render textures and world images (dev.32.14+)
Kiln.Ui, client only; not yet seen in a running game. Page: `docs/kiln/services/render-textures.md`.
- **Capture into a texture.** Check `Render.TexturesAvailable` (capability `ui.render_texture`), then
  `var t = Render.CreateTexture(512, 512, "Portal view")` (1..4096 a side; never null: `Unavailable` or `Failed` with
  `t.Detail` saying why). `t.Capture(RenderCaptureArea.Centered(e.Width, e.Height, 512, 512))` copies the game's presented
  picture (its 3D view with the game's HUD and menus, never Kiln's overlay) at Kiln's next overlay frame;
  `t.CaptureEvery(TimeSpan.FromSeconds(2))` repeats (16 ms .. 1 h) until `StopCapturing`. Both return `RenderTextureReason.None`
  or the refusal (`OverlayOff`, `Unreadable`, `Format`, a limit). Draw `t.Image` anywhere a `UiImage` draws once
  `t.State == RenderTextureState.Ready`. `readBack: true` plus `t.ReadPixels()` gives 8-bit sRGB RGBA bytes (HDR mapped to SDR).
- **It is always the player's own view.** No second camera, no world-only (pre-HUD) picture, no texture on a game model or
  material: capture when the player is where the picture should come from (a portal mod: on arrival) and keep the texture.
- **Images on world planes.** In a `RenderFrameEvent` handler, `e.World.Image(t.Image, center, right, up, widthM, heightM, tint)`
  draws on a plane in the world (split into cells for perspective; drawn over the game's picture, the world does not hide it;
  left out over the game's menus like the rest of `e.World`). `e.Draw.ImageQuad(image, a, b, c, d)` draws over any four
  screen corners. Check `Render.WorldImagesAvailable` (`ui.world_image`).
- **Limits and lifetime.** 16 textures and 128 MiB a mod, 64 and 512 MiB in all; at most 4 captures and one 4K picture
  of pixels per frame, thirty 1080p pictures a second. Textures are the mod's: `Dispose`, unload, and a change of client
  world end them (`State == Ended`, `Reason` says which). `Render.TextureStats` counts every mod's.

## World faces (dev.32.16+)
Kiln.Ui, client only; not yet seen in a running game. Page: `docs/kiln/services/world-faces.md`.
- **Translucent faces in the world, hidden by the scene.** Check `Render.FacesAvailable` (capability `ui.world_faces`), then
  `var b = Render.CreateFaces(faces, new WorldFaceOptions { Origin = corner, Depth = WorldFaceDepth.TestedOrPlain })`
  (never null: `Unavailable` or `Failed` with `b.Detail` saying why). A `WorldFace` is `(corner, edgeU, edgeV, colour)` in
  metres from the origin; `WorldFace.CellSide(min, cellSize, WorldCellSide.Up, colour)` gives a voxel's side facing out.
  Drawn at every frame until `Dispose`, under Kiln's windows; one GPU draw a batch.
- **Depth.** `Tested` hides faces where terrain, walls or characters are nearer (not drawn in a frame without depth),
  `TestedOrPlain` falls back to plain, `Plain` never tests. `OccludedAlpha` dims instead of hiding; `DepthBias` (0.02 m)
  and `DepthBiasPerMetre` keep faces on a surface visible. The depth exists only with an upscaling anti-aliasing (FSR 3,
  DLSS/DLAA): `Render.FaceDepthAvailable` (`ui.world_faces.depth`) and `Render.FaceStats?.DepthDetail` say.
- **Changes.** `b.SetFaces(span)` replaces the faces (returns `WorldFaceBatchReason.None` or `FaceLimit` / why not live);
  `b.SetOptions(b.Options with { Hidden = true })` moves or hides without a copy. Faces draw over game menus too: hide the
  batch while `RenderFrameEvent.PlayHudShown` is false if it should not.
- **Limits.** 131,072 faces a batch; 64 batches and 262,144 faces a mod, 512 and 524,288 in all; 131,072 faces drawn a
  frame, by `Priority` (`b.Shown == WorldFaceShown.Budget` when cut). Ends with `Dispose`, the mod's unload or a change of
  client world. Where faces are off, draw with `RenderDraw.FillPolygon` in a `RenderFrameEvent` instead.
- **Rings on the scene (dev.33.27+).** `var r = Render.CreateRings([new WorldRing(Vector3.Zero, radius, colour, width: 3, fill: 0.1f)],
  new WorldRingOptions { Origin = at })` draws the line where a ball around `at` meets what the game drew, so a brush or
  reach circle lies on ground, slopes and walls. Characters, furniture and grass inside the ball are painted too. `width` is in
  screen pixels. Move it with `SetOptions`, change it with `SetRings`; `Options` and `Rings` read back. It needs the scene
  depth (an upscaler on): `Render.RingsAvailable`, and while `!r.CanDraw` (`r.Detail` says why) draw a stand-in, such as
  `WorldDraw.Circle`. Costs graphics time for every pixel the ball covers: keep big rings few.

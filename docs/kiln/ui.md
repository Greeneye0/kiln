# Kiln.Ui: overlay windows, HUD, toasts, key bindings, the Kiln menu

The client-side UI for mods (Forge: Screens, GUI overlays, toasts, KeyMappings, the Mods screen). Native: `kiln.ui`
(`native/core/abi/services/kiln_ui.h`), which draws Dear ImGui 1.93 into the game's Vulkan presents and takes the game
window's input, and hooks the game's own UI (its screens, its main and pause menus, its crafting menus). Managed:
`managed/services/Kiln.Ui`. RE: `docs/re/client-render.md` (overlay, input), `docs/re/game-ui.md` (the game's UI).
Samples: `mods/samples/UiSample` (overlay), `mods/samples/MenuButtons` (game menus, a screen, crafting),
`mods/samples/ValueBars` (values in the game's own UI), `mods/samples/SlotMarks` (marks and clicks on the game's slots). Test:
`mods/tests/ui-test`. On a dedicated server `Ui.Available` is false and every call does nothing (a `side: both` mod may
call it freely).

**Native owner retirement.** `owner_revoke` cancels an owner's frame, key, window-input, pointer, screen, UI-tick and
frame-tick subscriptions, removes its menu entries, and closes its wheel without calling it. Those subscribe/add/open
calls return `KILN_ERR_REVOKED` for a retired owner. Retirement does not wait for callbacks already admitted: native
code must unsubscribe before revoking its owner and unloading. Pre-overlay subscriptions, module-scoped demand/capture,
and theme/font/image allocations are not covered by this cleanup.

| Forge | Kiln |
|---|---|
| `ScreenEvent.Init` + `addRenderableWidget` (buttons in the title / pause screen) | `Ui.Menus.Add(MenuLocation.MainMenu / PauseMenu, text, onClick)` (native entries, the game's renderer) |
| `Minecraft.screen`, `ScreenEvent.Opening/Closing` | `Ui.Screens.Current`, `Ui.Screens.Changed`, `ScreenChangedEvent` |
| a `Screen` subclass + `setScreen` | `Ui.Screen(title, draw, options)` → `Open()` / `Close()`; Escape closes |
| container screens (`AbstractContainerScreen`), `ScreenEvent.Render` | `Ui.Crafting.AddPanel`, `Ui.Crafting.AddTab` / `AddSubcategory`, `Ui.Crafting.Current` |
| GUI overlays, toasts, KeyMappings, the Mods screen | `Hud`, `Hud.Toast`, `KeyBindings`, the Kiln menu (Insert, and the game menus' **Mods** entry) |
| `Component.translatable` | `UiText` (per-language texts; the game's language) |

**As data.** A window, a HUD line and a key binding can also be blocks (`WindowBlock`, `HudLineBlock`, `KeyBindingBlock`, or `windows`,
`hudLines`, `keyBindings` in `blocks/*.json`): rows bound to the mod's config and to a few read-only game values, buttons that run a command, set a
value, cast an ability or open a window, with no draw code. They sit on this API (`Ui.Window` / `Ui.Screen`, `Hud`, `KeyBindings`, `Ui.Menus`) and
change nothing in it: [modding/ui-blocks.md](modding/ui-blocks.md). What they cannot do (text fields, tables, tabs, images, free drawing) is what
this page is for.

## The game's own UI
Mods load in the game's menu (docs/kiln/modding/lifecycle.md), so `OnLoad` can add menu entries before any world
exists. Everything here is client only; players without Kiln are unaffected.

### Entries in the main menu and the pause menu
```csharp
var screen = Ui.Screen("My mod", DrawScreen);                       // below
var (main, pause) = Ui.Menus.AddToBoth(UiText.Of(("en", "My mod"), ("de", "Mein Mod")), screen.Open);
var e = Ui.Menus.Add(MenuLocation.PauseMenu, "Teleport home", () => Client.Post(GoHome), order: 5);
e.Attention = true;      // the game's attention marker (pause menu)
e.Visible = false;       // hide for now; e.Text = "…" relabels; e.Dispose() removes it
```
- The entries are drawn **by the game's own menu-entry renderer**, right above the game's Settings entry: the game's
  look, sounds, hover, and its mouse, keyboard and gamepad navigation. Lower `order` first; Kiln's own **Mods** entry
  (opens the Kiln menu) has order 1000 (`Ui.Menus.KilnEntryVisible = false` hides it).
- **Kiln's own entry, footer line and notices are the player's too.** A player can make Kiln quiet for good (accessibility:
  fewer things in the game's menus and on screen once Kiln is set up): **Show Kiln in the game's menus and notices**, in the
  game under **Settings > Kiln** and in the Kiln launcher under **Settings > Game & Kiln > Kiln in the game**; both write
  `"ui": {"kilnMenusAndNotices": false}` in `kiln/kiln.json` (on by default; read again while the game runs; anything but a JSON
  `false`, or no key, means on). The key is named for all it covers, not for the entry alone. With it off:
  - **Quiet** (what only tells the player Kiln is there): Kiln's **Mods** entry in the main menu and the pause menu; Kiln's line
    in the main menu's footer ("Kiln <version> - N Mods Loaded"; it needs Kiln's own `mainMenuFooter` setting on too); the
    **What's new** window after mod updates (hidden, not read: unlike `modChangelogs` off, the updates stay unseen while the switch
    is off and their notes show at the first start with it back on; they are on each mod's page in the Kiln menu meanwhile).
    `KilnQuiet` and `KilnNotice` in Kiln.Ui decide this in one place: a notice that only
    tells the player something asks `KilnQuiet.Shown`; one that asks something of them, or says what is broken or off, never does.
  - **Always shows** (the player must act, or it says what is wrong): the toast for mods that did not start (and a package's
    refusal); a server's refusal of this client; the do-not-save warning of a kiln-sfi start (the banner, and the line at the
    bottom of the main menu); the toast that the pause menu's scrolling was turned off after a crash; a ShroudForge mod's refused
    change in a joined world; the toast that ShroudForge's key also does something else (`shroudforge.md` "Shortcut"). The notices of kiln.ui, the native core and the launcher do not read the switch at all: a broken
    install, the prompt for a game build Kiln has not checked, the crash guard's and the overlay's reasons.
  - **The entry's precedence.** It shows only while the player's setting is on **and** no mod hid it: the player's off always
    hides it, and `KilnEntryVisible = true` never shows an entry the player hid (it only takes back your own hide, never another
    mod's; your mod's unload takes its hide back too). Kiln's attention marker (pause menu) is a flag of its own: it is kept
    while the entry is hidden and shows again with it, and the do-not-save warning it stands for has its banner and its line at
    the bottom of the main menu, which always show. Mods' own entries (`Ui.Menus.Add`) are not touched by the switch.
  - **The way back.** The Kiln menu's key (Insert unless the player changed it) opens the menu with the entry hidden, and the
    switch is on its **Settings > Kiln** page. There is no controller button for the menu, so a player on a controller alone
    turns it back on in the launcher (no new binding: the launcher toggle is enough).
- `onClick` runs on the game's UI thread (the main thread) after the frame in which the player chose the entry, as
  the owning mod. Keep it short; open a screen, toggle something, or `Client.Post` work to the client world.
- Labels follow the game's text language (`UiText`; `GameLanguage.Current` = "de-de", ...): exact key, primary
  language, `en`, then `*`. A plain string is the same text for every language.
- `Ui.Menus.Add` returns null where the menus are not hooked (dedicated server, an unsupported game build).
- Another loader may route the game's Settings entry through its own code (ShroudForge's native runtime does in the
  main menu, also when Kiln hosts it). The entries are drawn before that entry all the same, and `kiln.log` says once
  through which module it is drawn (`ui: the main menu's Settings entry is drawn through ...`).
- The game's menus do not scroll: every entry before Settings pushes the game's own entries down, and with enough of
  them Quit leaves the screen. So the player's Kiln setting `modEntries` (`kiln/config/menus-client.json`; in game
  **Settings > Kiln**, before 0.2.0-dev.32.2 the Mods page's **Kiln settings**) decides when mods' entries are drawn: `Auto` (the default: every one in the pause
  menu while it can scroll, below, wrapped or not; otherwise as `Few`), `Few` (a menu draws them while it has at most
  3 visible ones, else none of them), `Always` (every one, as before 0.2.0-dev.27) or `Never`.
- **The pause menu scrolls (an experiment, feature `ui.menu_scroll`).** When its entries (the game's, Kiln's and the
  mods', from the first to Quit) are taller than the menu's column at this resolution and UI scale, kiln.ui wraps the
  column in the game's own scroll view (the one the credits use: mouse wheel, clipping, following the keyboard and
  gamepad focus); when they fit it draws the menu exactly as the game does. This holds in every `modEntries` mode:
  with SET and Kiln, the game's 13 entries plus Kiln's Mods, Creative and SET tools already put Quit below a 1280x720
  or 1920x1080 screen. The height comes from the game's own layout: Kiln opens and closes empty frames of no size
  before the menu's first entry, right after it (one row's height) and after its last, and decides for the next
  frames (the layout read is two frames old). A bottom frame below the column is not laid out where it is drawn (the
  owner's 1920x1080 dev build read 978 of 1020 with Quit below the screen), so it counts only when it is at least the
  entries' count times a row; else the entries' count times a row decides, and the old count rule may wrap too. The
  menu leans to scrolling: it wraps when the entries are taller than the column minus one row, and unwraps only 12 UI
  units below that (a row is about 60), so it never flips back and forth; two readings that disagree keep it a scroll
  view for the rest of the game. The game's own spacer and build number below Quit do not count. Until a height has
  been read (the first frames of a game, or a game build where it never reads) it scrolls once it has more than 3
  mods' entries, as dev.27 and dev.28 did. Begin and end sit at the column's own
  open and close in the game's builder (`native/services/ui/menu_scroll.h`). The blocks Kiln fills for the scroll
  view (its parameters, its scrollbar, the frame builders) are laid out as the game's own list scroll view lays them
  out on the running build (since 0.2.0-dev.32.16, sigdb captures: `docs/kiln/sigport.md`, "Game values come from the
  build"); a missing capture, or a block larger than Kiln's room for it, keeps scrolling off (`ui: the pause menu
  cannot scroll: ...` in kiln.log). A crash guard keeps
  `kiln/state/menu-scroll.trying` on the disk while Kiln's calls in the menu (the height frames, the scroll view) run
  and have not yet drawn 48 frames each in that start (a wrong nesting would have ended the game by then). The frames
  add up over the start's openings of the menu: the marker goes 8 frames after the menu closes, at the end of the frame
  in which the player chose Quit to Desktop, when the game destroys a world in order, and at an exit with code 0, and
  it is written again at the next opening until the 48 are reached. A world stop during a UI frame clears it once
  that frame finishes. A failed deletion is retried every 8 UI frames and at orderly world stops or exit; a new trial
  cancels the pending deletion before its calls. So only a game that ends in (or within a few
  frames of) Kiln's calls leaves it; a start that finds it (or cannot read it) keeps scrolling and the height frames
  off (`kiln/state/menu-scroll.off`, naming the Kiln version and game build, written before the marker goes;
  another version or build tries once more; delete the file to try again) and tells the player with a toast. A fault
  in Kiln's own calls closes what it opened, in order, and turns scrolling off; when even that fails the game ends on
  purpose with a kiln.log line, rather than a moment later in its own menu code. kiln.log says when it is on
  (`ui: the pause menu can scroll`), what it read (`ui: the pause menu's entries: <entries> of <space> UI units`,
  then each change: `... are taller than its space ...: it scrolls`, `... fit its space ...: drawn as the game draws
  it`), the scroll view's sizes (`ui: the pause menu scrolls: ...`) and when it switched itself off and why. The main
  menu does not scroll. Kiln's own **Mods** entry is always drawn. Every mod's entry of the menu the player can open
  where they are (the main menu, or the pause menu in a world) is listed on the Mods page under **Menu entries**;
  choosing one there closes the Kiln menu and runs the entry's `onClick` exactly as the menu would (on the UI thread
  after the next frame). Nothing changes for a mod: `Ui.Menus.Add` returns the entry as before, whether a menu draws
  it or not. `Few`'s 3 is the setting's limit, not a measured fit: the pause menu does not depend on it, and the main
  menu (which does not scroll) can still lose its last entries on a small screen; the guided client check
  `MenuRowsLeaveQuitOnScreen` asks how many entries fit before Quit leaves the screen.

### Kiln's line in the main menu's footer (since 0.2.0-dev.29.11)
At the bottom of the main menu the game draws its footer: the build number and the legal line. Kiln adds its own line
right above the build number: Kiln's mark, then **Kiln &lt;version&gt; - &lt;N&gt; Mods Loaded** ("1 Mod Loaded").
- **The text** is drawn by the game itself (its footer's font, size, colour, alignment and safe-area padding: kiln.ui
  builds the line exactly as the game builds its build-number line). The mark is a picture, which the game's text cannot
  hold: the overlay draws it in the gap at the start of the line, sized to the line, at the place the game laid the line
  out. Without the overlay (`KILN_UI_OVERLAY=0`, the overlay's crash guard) the line has no gap and no mark.
- **The version** is the release version of the runtime (`0.2.0-dev.29.11`), without the `+<date>.<commit>` build
  suffix; a local build shows the version it was built with.
- **N** counts every mod that loaded this start, of every engine Kiln runs, as Kiln's Mods page counts them (its rows
  whose state is Loaded): Kiln mods, native DLL mods, native plugins that are not Kiln's own, chain DLLs, and the mods of
  EMF, EML, XHL, ShroudForge, SET, Greeneye, Flame, Shroudtopia, Enshwick, shroudlink and Ember. Kiln's own services
  and plugins are not mods; a mod switched off, waiting, failed or not loaded does not count. Kiln.Ui reads the list
  again every 2 seconds while the title or the main menu shows, so a mod that an engine starts late is counted too.
- **XHL-Core.** XHL-Core 2.1.0 draws its own line at this place: a green "All mods loaded", or a red line about a
  problem ("XHL: Game updated · Click to view", "Mod conflict detected. Click to view") that opens XHL-Core's
  diagnostics when clicked. With XHL-Core in the game, **Kiln's line names it**: "Kiln 0.2.0-dev.29.19 with XHL-Core -
  N Mods Loaded" (key `native.footer.xhl`, in every language Kiln has). XHL-Core's green line is left out (Kiln's line
  says XHL-Core runs); **its red line is drawn under Kiln's** while XHL-Core reports a problem, in XHL-Core's words,
  colour and language, and it opens XHL-Core's diagnostics on a click, with the keyboard or with a pad, as without Kiln.
  Nothing else of XHL-Core changes (its plugins, its Insert menu, its other hooks); it installs as it always did,
  whether it starts before Kiln or after, and Kiln notices its patches when they come late.
  How: Kiln runs its own copy of the game's footer function, made from the exe file at start, whose window call and
  build-number call go through Kiln. They call the game's functions, or, while XHL-Core reports a problem, the targets
  XHL-Core patched into the game's footer, so XHL-Core draws its line and takes its clicks itself. Kiln knows XHL-Core
  by the export `XhlNativeGameBuild` of the module behind the patched call, and reads only its startup state (one
  number, found by the shape of XHL-Core's state getter, not by an address); where that state cannot be found, XHL-Core's
  line is always drawn, green or red, so a warning is never hidden (docs/re/game-ui.md "The main menu's footer").
  kiln.log: `ui: the main menu's footer: XHL-Core's footer line is at ...`, then `... XHL-Core reports a problem` or
  `... reports no problem` whenever that changes.
- **The setting** `mainMenuFooter` (on by default; Kiln's config `kiln/config/menus-client.json`, in game **Settings >
  Kiln**) hides it: the game's footer is then drawn as it always was, with XHL-Core's line (green or red) where
  XHL-Core is installed.
- **Fail safe.** On a game build where the footer's code does not match (feature `ui.menu_footer` off), when the copy
  cannot be made or checked, when another module changed the footer's code in a way other than a patched call, before
  Kiln.Ui has counted the mods, or after a fault in Kiln's line, the game's own footer function runs (with XHL-Core's
  line where it is installed). Each of these is one kiln.log line (`ui: the main menu's footer ...`).
- Native: `KilnUiApi.menu_footer(mods, flags)` ([services/ui.md](services/ui.md)); Kiln.Ui calls it, a native mod need
  not.

### Which screen is open

Since 0.2.0-dev.32.15, all 54 HUD screen names (`Invalid` through `YcPlayground`) are read through the running game's
`keen::HudScreenType` reflection. Their `HudScreen` values are stable Kiln identifiers, not numbers to send to game
memory. If a screen cannot be named unambiguously, `Ui.Screens.Current` returns `GameScreen.None`, and its value-change
identity is not published, and `Ui.Inventory` draws no slot marks on it. The log explains the missing mapping once per session; menus outside play do not need the
in-game screen enum. The enum lookup is local to the screen being read, not a new prerequisite of the broad
`ui.screens` feature; other reflected screen names remain usable when one name is missing.

```csharp
var s = Ui.Screens.Current;           // GameScreen: Kind, State (keen::UiState), Hud (keen::HudScreenType), Crafting, Language
if (s.Kind == ScreenKind.MainMenu) …
Ui.Screens.Changed += (before, now) => Log.Info($"{before.Kind} -> {now.Kind}");   // game UI thread, menus included
Events.On<ScreenChangedEvent>(e => …);                                             // event bus, tick thread, next step
```
`ScreenKind`: None, Title, MainMenu, Loading, Cinematic, Credits, InGame, PauseMenu, Settings, Inventory, Map, Journal,
Character, Crafting, SkillTree, Storage, Dialog, Chat, Other. `GameScreen.StationWorkshop` is the workshop id of the
crafting station the player uses (0 when none). In the menu with tabs the kind is the screen the player opened (`Map` with
the map key) and stays so on every tab: ask [`Map.State.Tab`](services/map.md) for the tab (a data pack: [`game.menuTab`](modding/ui-blocks.md#values)). The event observes only: the game's change has already happened (no cancel).
`GameScreen.PopupOpen` (since 0.2.0-dev.31.9, mod API 0.2.19, GitHub issue 117) is true while one of the game's own
popups is open over its UI in the frame the screen is of: the item menu a right-click on an inventory slot opens, a
drop-down, a context menu, or the game's error popup. Kiln's overlay draws above the game's UI; step aside while it is
true if you draw over the game's screens (`Ui.Inventory` marks already do). Opening or closing a popup is not a screen
change: read it from `Ui.Screens.Current`, on `Ui.Screens.UiTick` or in a draw callback. False on a screen read longer
ago and where capability `ui.popups` is off. Read from the game's code, not yet seen in a running game. The game's floating
item tooltip (the item details beside the slot the pointer rests on, at a chest) does not count as a popup: it shows
whenever the pointer is on an item (since 0.2.0-dev.33.23 Kiln reads it too, for `Ui.Inventory` marks only).

### Custom screens
```csharp
var screen = Ui.Screen(UiText.Of(("en", "Waypoints"), ("de", "Wegpunkte")), ui =>
{
    if (ui.BeginChild("list", 240 * ui.Scale, 300 * ui.Scale))
    {
        foreach (var w in _points) if (ui.Selectable(w.Name, w == _sel)) _sel = w;
    }
    ui.EndChild();
    ui.SameLine();
    ui.Slider("Radius", ref _radius, 1, 100);
    ui.InputText("Name", ref _name, 64);
    ui.Combo("Icon", ref _icon, IconNames);
    if (_image != null) ui.Image(_image, 64, 64);                  // Ui.LoadImage("icons/pin.png") (PNG)
    if (ui.Button("Save")) Client.Post(Save);
    if (ui.Button("Close")) ui.CloseScreen();
}, new UiScreenOptions { Style = UiStyle.Game, Width = 640, Height = 480 });
KeyBindings.Register("mymod.waypoints", "F6", screen.Toggle);       // a key opens it too; so can a chat command
```
- While a screen is open it has the mouse and keyboard (the game's input pauses; key and mouse releases still reach
  the game, so nothing stays held), the background darkens (`DimBackground`), and **Escape closes the top screen**
  (`CloseOnEscape`). `Opened` / `Closed` events; `IsOpen`; `Ui.OpenScreens`.
- Looks: `UiStyle.Player` (the default since 0.2.0-dev.29.16: the look the player chose for Kiln's UI, the game's unless
  they changed it), `UiStyle.Game` (the game's menu colours and **the game's own UI font**, which Kiln reads from the game's
  resources at run time and never ships) or `UiStyle.Kiln` (Kiln's ember theme, branding/palette.json), or a mod's own
  theme (`Theme = ...`, [Looks and themes](#looks-and-themes-020-dev2916)). Inside any window:
  `using (ui.Look(UiStyle.Game)) { … }`.
- Widgets: everything in `UiDraw` (below) plus `Image` / `ImageButton` (PNG via `Ui.LoadImage`, or an item's icon via
  `Ui.ItemImage`; `ImageTrimmed` / `ImageButtonTrimmed` without its margin, `ImagePart` for part of it), `ItemIcon`
  ([Item icons and names](#item-icons-and-names); `ItemIconTrimmed` without the icon's margin), `Combo`,
  `InputMultiline`, `Space`, `WindowRect`, `CloseScreen`.
- Open from the game's menus (`Ui.Menus`), a key binding, a command or code (any thread).
- `FullScreen = true`: the whole display, no title bar, not movable or resizable (Width/Height are ignored); draw your own
  title and layout with the calls in "Layout for full screens". Escape still closes it.
- Where it opens: centred by default; `Position`, `MoveTo` / `Resize` and `RememberPlacement` since 0.2.0-dev.31.11
  ([Placing screens and windows](#placing-screens-and-windows-since-020-dev3111-mod-api-0220)).
- Screens are Kiln overlay windows (ImGui), not game widgets. Gamepad: while Kiln has the input the game sees an idle
  pad (XInputGetStateEx and XInputGetState hooked) and the pad drives ImGui's navigation (d-pad / left stick move, A
  activates, LB/RB switch tabs, B goes back like Escape: from the pause menu's Mods entry the pause menu is back). A
  button held as Kiln lets go of the input (its menu, a screen or the wheel closes) reaches the game only after it is
  let go; one held as Kiln takes the input (the A that chose the Mods entry) does nothing in Kiln's screens until it is
  let go. Native menu entries use the game's own pad navigation. Under Proton the mouse works wherever the game leaves
  the pointer free (main menu, pause menu, crafting and inventory menus); see "Windows" below for in-game pointer lock.

### Placing screens and windows (since 0.2.0-dev.31.11, mod API 0.2.20)
A mod can say where its screen or window opens, move and resize it while it is open, and have Kiln remember where the
player put it (GitHub issue 146). The same units as `UiWindowOptions.Position` always had:

- a **position** is a fraction of the viewport, 0..1 on each axis (0 = the left or top edge, 1 = the right or bottom
  edge), and places the window's **centre** unless a pivot names another point of it (0, 0 = its top left corner);
- a **size** is pixels at UI scale 1 (the units of `Width` / `Height`; Kiln multiplies by `ui.Scale`).

| Member | What it does |
|---|---|
| `UiScreenOptions.Position` | where the screen's centre opens; null (the default) = the middle, as before. Applied each time it opens |
| `UiScreen.MoveTo(x, y, pivotX = 0.5f, pivotY = 0.5f)`, `UiWindow.MoveTo(...)` | puts the pivot point at (x, y), once |
| `UiScreen.Resize(width, height)`, `UiWindow.Resize(...)` | sets the size, once; a resize alone keeps the top left corner |
| `UiScreen.Placement`, `UiWindow.Placement` | a `UiPlacement` (`X`, `Y` = the centre, `Width`, `Height`, `Left`, `Top`, `Right`, `Bottom`): where it was drawn last; null before its first frame (always for a `FullScreen` screen), kept while it is closed |
| `UiScreenOptions.RememberPlacement`, `UiWindowOptions.RememberPlacement` | Kiln keeps where the player left it, across opens and game starts |
| `UiScreenOptions.PlacementId`, `UiWindowOptions.PlacementId` | the id it is remembered under, unique among your mod's screens (or windows); null = the title (a screen's in English). A window's `PlacementId` (else its title when made) also names it to ImGui since 0.2.0-dev.33.4, so its saved place and size are the same in every game start whatever other mods loaded ([window ids](services/ui-layout-and-client-views.md#window-ids)) |

- **Once, on the next frame.** `MoveTo` and `Resize` are applied on the next frame the screen or window is drawn, with
  ImGui's `Always` condition for that frame only; after it the player can drag and resize it again (unless the window
  is [locked](#windows-the-player-cannot-move-or-resize-since-020-dev3325-mod-api-0272)). Any thread. A later
  call replaces one not yet applied.
- **On a closed screen** (or a hidden window) the call waits and is applied on the first frame after it next opens, so
  `screen.MoveTo(...); screen.Open();` and `screen.Open(); screen.MoveTo(...);` do the same. It is for that open only:
  the next open starts from the remembered placement or the options again (call it in `Opened` to keep it; a
  [locked window](#windows-the-player-cannot-move-or-resize-since-020-dev3325-mod-api-0272) keeps your last call). On a removed
  screen or window, and on a `FullScreen` screen, the calls do nothing (bad values still throw).
- **Precedence.** An explicit `MoveTo` / `Resize` wins over the remembered placement, which wins over the options
  (`Position`, `Width`, `Height`). A remembered placement is applied whenever the screen or window appears. While nothing
  is remembered, a screen's options and a remembering window's options apply whenever it appears (since
  0.2.0-dev.33.14; before, a remembering window's options applied with `FirstUseEver`, so imgui.ini's place won once it had
  one); an `AutoResize` window's `Width` and `Height` still apply only the first time (its size is its content's), and a
  window that does not remember keeps `FirstUseEver`, as before.
- **Kept on the screen.** Kiln keeps the whole rect inside the current viewport when it places by a position (the option,
  a remembered placement, `MoveTo`; a window whose size is not known yet: its pivot point), and caps a size from
  `Resize` or a remembered placement at the viewport, so a screen saved on a bigger monitor or at another resolution
  cannot open off-screen. Since 0.2.0-dev.32.9 a screen's `Width` and `Height` are capped at the viewport too (a screen
  sized for 1080p at a 150 % Kiln size, or on a small display, fits; a window's are used as given). ImGui's own
  minimum window size and any size constraints still apply on top (they are applied inside `Begin`). Without
  `Position` or a remembered placement a screen opens centred at its size, exactly as before 0.2.0-dev.31.11.
- **Remembered sizes** apply only where the player can resize: a `Resizable` screen, a window that is not `AutoResize`
  and has `Resizable` on (the default). The position applies to every remembering screen and every remembering window
  with `Movable` on (the default).
- **Where it is kept.** `ui-placement.json` in Kiln's config folder, beside `keybinds.json` (the active profile's config
  folder when the launcher runs one, else `kiln/config`), per mod id, then `screens` or `windows`, then the id: `x`, `y`
  (the centre, fractions) and `width`, `height` (pixels at UI scale 1). Kiln writes it about a second after a change (at
  most once a second while the player drags a window), and at once when the mod unloads (also when the game quits and
  unloads every mod), as a whole new file put in place; a write that fails is tried again at the next of these. A file that is not JSON is kept aside as
  `ui-placement.json.bad` with a warning in the log, and every screen and window starts from its options; an entry that
  is not a placement (a missing or non-number field, a size of 0 or less) is skipped; a key given twice counts once (the
  last one). A file Kiln cannot read (locked by another program, no permission) is left as it is for that game start,
  with a warning; so is a file a newer Kiln wrote (a higher `version`, after going back from a beta), whose placements
  Kiln still uses as far as it reads them. Delete an entry, or the file, to forget it. A window or screen a mod opened from
  its own thread, a timer or the rest of an `await` was kept under `kiln` before 1.0; it opens at that place until the mod's
  own entry exists, and is written under the mod from then on (with `alsoUnderKiln`: clearing it clears the old entry too).
- **Clear UI placement** (since 0.2.0-dev.33.14): a player clears what Kiln remembers for one mod from that mod's form in
  Kiln's Settings (the button shows only while something is remembered, and asks first). Every remembering screen and
  window of the mod, open or closed, goes back to its options on the next frame it draws (a window without `Position`:
  the viewport's centre), and is not remembered again until the player moves or resizes it (an `AutoResize` window: moves
  it), so the cleared place does not come straight back. A window without `Position` that stays closed until the game
  restarts opens where imgui.ini last had it, and is remembered there again; give a remembering window a `Position` to
  have it come back to a place of yours.

Grimoire (F3) opening beside Better Spells (Shift+F3) when both are loaded:
```csharp
// Better Spells: tells Grimoire where its screen is whenever that changes (Mods.Send works from any thread)
UiPlacement? sent = null;
_screen = Ui.Screen("Better Spells", ui =>
{
    if (_screen!.Placement != sent && Mods.IsLoaded("grimoire")) Mods.Send("grimoire", "betterspells.placement", sent = _screen.Placement);
    DrawSpells(ui);
}, new UiScreenOptions { Resizable = true, RememberPlacement = true });
_screen.Closed += () => Mods.Send("grimoire", "betterspells.placement", sent = null);
KeyBindings.Register("betterspells.open", "Shift+F3", _screen.Toggle);

// Grimoire: opens with its left edge on Better Spells' right edge while that is open, else where the player left it
Context.Messages.On("betterspells.placement", m => _beside = m.Payload as UiPlacement?);
_screen = Ui.Screen("Grimoire", DrawGrimoire, new UiScreenOptions { Resizable = true, RememberPlacement = true });
KeyBindings.Register("grimoire.open", "F3", () =>
{
    if (!_screen.IsOpen && _beside is { } b) _screen.MoveTo(b.Right, b.Y, pivotX: 0);  // this open only
    _screen.Toggle();
});
```
Kiln clamps the move, so a Better Spells screen at the right edge puts Grimoire as far right as still fits. Placement
needs nothing new in kiln.ui (the managed side uses the window position, size and rect slots it already had). Tested
without a game, not yet seen in a running game. In the test kit: `KilnHarness.UiPlacement`
([unit tests](modding/unit-tests.md#ui-placement)). For two windows that stay together, use
[docking](#docking-windows-since-020-dev3116-mod-api-0223) instead: no messages, no lag.

### Windows the player cannot move or resize (since 0.2.0-dev.33.25, mod API 0.2.72)
A panel your mod places itself (docked at a screen edge, following another window) can keep the player from dragging or
resizing it. Both options are on by default, so existing windows do not change. They are set when you make the window
(to change one later, make the window again); `window.Options` reads them back. They are for the windows your own client
code makes with `Ui.Window`: a [server window](services/server-ui.md) is a page of the Kiln menu, and a data pack's window
has no such options.

| Option | When false |
|---|---|
| `UiWindowOptions.Movable` | the player can't drag the window (ImGui's `NoMove`). Each time it appears it goes where your mod put it last with `MoveTo`, else to `Position`, else to the screen's centre |
| `UiWindowOptions.Resizable` | the player can't resize it and the corner grip is gone (ImGui's `NoResize`). Each time it appears it has the size your mod gave it last with `Resize`, else `Width` and `Height` (0 = fit the contents as it appears); an `AutoResize` window follows its contents as before |

```csharp
_window = Ui.Window("Build palette", DrawPalette, new UiWindowOptions { Width = 320, Height = 600, Movable = false, Resizable = false });
_window.MoveTo(1, 0.5f, pivotX: 1);  // your own calls still place it: here, its right edge on the screen's
```

- **Your own calls still work.** `MoveTo`, `Resize` and docking move and size a locked window, before and after it opens.
  A `Resize` alone keeps the top left corner until the window next appears, so for a window you place by another point
  (`pivotX: 1`), call `MoveTo` again after it. Kiln does not remember these calls for the next game start.
- **A size larger than the screen.** `Width` and `Height` are used as given (`Resize` is kept to the screen), and the
  player cannot make a locked window smaller: choose a size that fits small screens too.
- **What the player left before.** A player may have dragged or resized the window under an older version of your mod.
  A locked window does not use that: the locked half comes from your mod, over ImGui's saved place (imgui.ini) and over a
  remembered one, so it cannot stay stuck. The other half is as before: a window they can move but not resize opens where
  they left it, at your size; one they can resize but not move opens at your place, at their size.
- **Nothing is thrown away.** With `RememberPlacement`, Kiln leaves the locked half in `ui-placement.json` as it was, so
  when a later version unlocks the window their old place or size is back (`RememberedPlacement` reads the file as it is).
  If nothing was remembered yet, a window locked one way saves the place or size it was first drawn with for that half, and
  a window locked both ways writes nothing there. Without `RememberPlacement` the place and size are ImGui's (imgui.ini),
  which follows what is on the screen.
- **One lock only.** With `Movable` off and `Resizable` on, a resize from the left or top edge moves that edge, as
  resizing does; the window is back at your place the next time it appears.
- **Dock groups** behave as before: a drag or resize of another window of the group still moves a locked window with it.
  The player cannot take hold of the locked window itself, so they cannot drag or Shift-drag it out of its dock;
  a Shift-drag of the window it is docked to still parts the two.
- **Clear UI placement** does not move a locked window from where your mod put it.

Not yet seen in a real game (unit tests only).

### Changing a window's title (since 0.2.0-dev.33.2)
A window can show a state in its title ("Perennial Crops - Restart Needed to Apply Some Changes" while a change waits for
the next game start; GitHub issue 270, thanks Fuzen777) without becoming a new window: `UiWindow.Title` has a setter
since 0.2.0-dev.33.2 (read-only before), any thread, applied the next frame the window is drawn.

| Member | What it does |
|---|---|
| `UiWindow.Title` (get, set) | the title; a null title throws `ArgumentNullException` |
| `UiWindow.TitleNote` (get, set) | a muted suffix after the title, drawn by Kiln: in the game's look, in the title row after the caption in its style and the muted colour; in another look the title bar reads "Title · note". Null or empty (the default): none |

The window keeps what it had: its placement id (`UiWindowOptions.PlacementId`, else the title it was made with, so a retitled
window still finds its remembered place and size), its dock (`Ui.FindWindow` also looks under that id) and its open state.
Kiln's own windows change theirs the same way when the language changes.
```csharp
_window = Ui.Window("Perennial Crops", Draw, new UiWindowOptions { RememberPlacement = true });
// ... when a change waits for the next game start:
_window.TitleNote = "restart needed";   // "PERENNIAL CROPS  RESTART NEEDED" in the title row, the note muted
// ... and when it is applied:
_window.TitleNote = null;
_window.Title = "Perennial Crops 2";    // a new title, the same window, the same place
```

### Table columns (since 0.2.0-dev.33.2)
`ui.BeginTable(id, "Item", "Count")` makes every column the same share of the width with ImGui's own left-aligned header
row. With column descriptions since 0.2.0-dev.33.2 (GitHub issue 276, thanks Fuzen777: Streamlined Logistics' Categories tab
has two check box columns, a name and three numbers) each column says how wide it is and where its header sits:

| Member | What it does |
|---|---|
| `ui.BeginTableWith(id, params UiTableColumn[] columns)` | a table of described columns; Kiln draws the header row |
| `ui.BeginTableWith(id, UiTableOptions? options, params UiTableColumn[] columns)` | the same with options: `UiTableOptions.HeaderRow = false` leaves out Kiln's header row, for a table whose first row you draw yourself (`NextRow`, `NextColumn`) |
| `new UiTableColumn(Name, Width = 0, Sizing = UiColumnSizing.Stretch, HeaderAlign = TextAlign.Left, NoResize = false)` | one column. `Fixed`: `Width` UI units wide (times `ui.Scale`; 0 = fits its header and cells). `Stretch`: `Width` is a weight against the other stretching columns (0 = 1). `HeaderAlign`: left, centre or right. `NoResize`: the player cannot drag its edge |
| `ui.CellAlign(TextAlign align, float width)` | moves the cursor so the next widget, `width` pixels wide, sits at the left, centre or right of its cell |

`BeginTable(id, params string[])` is unchanged (the described columns have a name of their own, `BeginTableWith`, so code
that takes `ui.BeginTable` as a method group keeps compiling). A header that is not left (centre or right) has the header row drawn by
Kiln as plain cells without ImGui's header background; with every header left it is ImGui's own row, as before.
```csharp
if (ui.BeginTableWith("cats",
        new UiTableColumn("Shown", 56, UiColumnSizing.Fixed, TextAlign.Center, NoResize: true),
        new UiTableColumn("Name"),                                   // takes what the others leave
        new UiTableColumn("Cost", 90, UiColumnSizing.Fixed, TextAlign.Right)))
{
    foreach (var c in _cats)
    {
        ui.NextRow();
        ui.NextColumn();
        ui.CellAlign(TextAlign.Center, ui.Cursor.FontSize + 8);     // a check box, about a line high, in the middle
        ui.Checkbox("##shown" + c.Id, ref c.Shown);
        ui.NextColumn();
        ui.Text(c.Name);
        ui.NextColumn();
        var cost = c.Cost.ToString();
        ui.CellAlign(TextAlign.Right, ui.MeasureText(cost).Width);
        ui.Text(cost);
    }
    ui.EndTable();
}
```

### Sortable table headers (since 1.0)
A table's columns can sort: `UiTableOptions.Sortable` gives the headers Dear ImGui's sort arrows — the player clicks one
to sort the table by that column and clicks it again to reverse the direction. The rows are yours to sort:
`ui.TableSort()` answers the table's current sort between the table's begin and end, and you order your rows by it.

| Member | What it does |
|---|---|
| `UiTableOptions.Sortable` | sortable headers; default false. Sorting uses Dear ImGui's header row, so every header must be left (`UiTableColumn.HeaderAlign`): a table whose header is not left has Kiln's own plain-cell row, which carries no sort |
| `UiTableColumn.Sortable` | false: the player cannot sort by this column (an actions column, say) — its header carries no arrow and clicking it does nothing; true by default |
| `ui.TableSort()` | the current sort as a `UiTableSort` (`Column`, `Direction`, `Changed`), null when the table has no sort (below). `Column`: the sorted column's index in the columns the table was begun with. `Direction`: `UiSortDirection.Ascending` or `.Descending`. `Changed`: true on every read in the frame the table first answers this sort — the player clicked a header, or this is the table's first sort: sort your rows then, and keep the sorted order |

Call `TableSort()` between `BeginTableWith` and `EndTable` of a sortable table, as often as you like: a read has no side
effect, so two places reading the same table in a frame agree, and the next frame answers `Changed = false` until the
sort is another one. A frame you don't read loses nothing: the next read says `Changed`. Two tables drawn with the same id
in one window are one table to Dear ImGui and share one sort; each of them answers a change once.

`Changed` is about the sort, not your rows: also sort when your rows are new. The table keeps its sort when your mod is hot
reloaded or fills its rows again, and says `Changed = false` then. The example does both with one test: `_sorted` is null
until the rows were sorted, and set back to null when `_cats` changes.

A sortable table has a sort from its first frame, and the first read says `Changed`: the sort the player left it with, else
its first column whose `Sortable` is not false, ascending. The player's sort is kept across game starts with the column
widths, in a mod's windows and screens (not in a `FullScreen` screen or on a page of the Kiln menu). A sort never sits on
a column whose `Sortable` is false: when the sorted column stops sorting, the table goes to that first sort. A table without
a header the player can click (`HeaderRow` false, or a header that is not left) keeps the sort it has.

`TableSort()` answers null outside a table, for a table that is not sortable or whose every column has `Sortable = false`,
and on a kiln.ui without the sort slot (an older kiln-ui.dll), which answers no sort at all: a table asked to sort is then
drawn without sort headers rather than with headers that sort nothing. So a null from a table you began with `Sortable`
(and a column that sorts) tells you the player has no sort headers: draw your rows in your own order.

```csharp
if (ui.BeginTableWith("cats", new UiTableOptions { Sortable = true },
        new UiTableColumn("Name"),
        new UiTableColumn("Cost", 60, UiColumnSizing.Fixed)))
{
    if (ui.TableSort() is { } s && (s.Changed || _sorted == null))   // a new sort, or new rows
    {
        var up = s.Direction == UiSortDirection.Ascending;
        _sorted = s.Column == 0
            ? (up ? _cats.OrderBy(c => c.Name) : _cats.OrderByDescending(c => c.Name)).ToArray()
            : (up ? _cats.OrderBy(c => c.Cost) : _cats.OrderByDescending(c => c.Cost)).ToArray();
    }
    foreach (var c in _sorted ?? _cats)                              // null: no sort headers (an older kiln.ui)
    {
        ui.NextRow();
        ui.NextColumn();
        ui.Text(c.Name);
        ui.NextColumn();
        ui.Text(c.Cost.ToString());
    }
    ui.EndTable();
}
```

### Content scale (since 0.2.0-dev.33.2)
A window can lay itself out smaller or larger than the player's UI scale, so a whole card shrinks on a small screen at a
high UI scale (a Kiln Shaper ask): `UiWindowOptions.ContentScale` (default 1, as before) and `UiWindow.ContentScale`
(read and set, any thread, from the next frame). Inside that window's draw callback, and only there, four things follow
the player's scale times it, always the same product:

| What | Inside the window |
|---|---|
| `ui.Scale` | the look's scale times `ContentScale` (what you lay out with: `units * ui.Scale`, an image drawn at 0 size, a character preview) |
| `UiKit.Scale` | a kit begun there (`kit.Begin(ui)`) starts from `ui.Scale`: `kit.U(units)` and every kit panel and row follow |
| the unit sizes of Kiln's game-look widgets | `UiWidgetOptions.Width` and an icon's size in units are pixels at that scale |
| `ui.StyledText` and `ui.MeasureStyledText` | a given size, or the style's own, is that much larger or smaller (the type of a kit page too) |

It is put back after the window's draw: outside the callback, in another window and in the next frame nothing changes, and 1
changes nothing anywhere. A value that breaks drawing (not a finite number above 0) throws `ArgumentOutOfRangeException`;
every other value is yours (mechanism, not policy). It scales what you lay out with `Scale`: Dear ImGui's own font and
paddings (`ui.Text`, `ui.Button`), the inside of Kiln's native widgets and the window's frame and title row keep the
player's UI scale, so a window that scales is best laid out with `UiKit`, `StyledText` and `ui.Scale`, as the game-look
guide does ([modding/game-look-ui.md](modding/game-look-ui.md)).
```csharp
var card = Ui.Window("Shaper", Draw, new UiWindowOptions { ContentScale = 0.8f });  // 20 % smaller from its first frame
// later, when the player picks the compact card in the mod's settings (applied on the next frame):
card.ContentScale = compact ? 0.7f : 0.8f;
// inside Draw: kit.U(48) and 48 * ui.Scale are both 48 units at the player's scale times that
```

### Docking windows (since 0.2.0-dev.31.16, mod API 0.2.23)
A window can dock to another window, also one of another mod, and Kiln keeps the two together in every frame, on the
render thread (GitHub issue 149, thanks Fuzen777: what Grimoire and Better Spells did with messages, frame counting and
a Shift listener, a frame or two late). Windows (`UiWindow`) only; screens do not dock.

| Member | What it does |
|---|---|
| `UiWindowOptions.AcceptDock` | other windows may dock to this one; default false. Without it a window cannot be found, docked to, read or moved by another mod |
| `Ui.FindWindow(modId, placementId)` | a `UiWindowHandle` for that mod's window with that `PlacementId` (else its title when made) that accepts docks; null when there is none now |
| `UiWindowHandle.Available`, `.Open`, `.Placement`, `.ModId`, `.PlacementId` | read only; a handle is a name, looked up each time (two of the same mod and id are equal, also with `==`) |
| `UiWindow.DockTo(handle, side, offset = 0)` | docks this window on `DockSide.Left` / `Right` / `Top` / `Bottom` of that one, `offset` pixels at UI scale 1 along the shared edge (down for Left and Right, right for Top and Bottom) |
| `UiWindow.Undock()`, `UiWindow.DockedTo` | leaves the dock (stays where it is); the handle it is docked to, or null |
| `UiWindow.DockChanged` | a `UiDockChange` (`DockedTo`, `Side`, `Offset`, `ByPlayer`) whenever the dock changes |
| `UiDraw.WindowMovedByUser`, `UiDraw.WindowResizedByUser` | inside a window's draw: the player holds it to drag it, or holds a resize grip or border, this frame |

- **Together in the same frame.** Kiln draws each group of docked windows from the one that leads it this frame (the one
  the player drags or resizes, else one with a waiting `MoveTo`, else the window the others dock to, unless that one is
  just opening beside a window already on the screen: then that window) and places every other one from its
  neighbour's rect of that same frame. So a drag, a resize of the shared edge, or a `MoveTo` of either
  window moves the other with it, with no lag. Docking only moves windows, it never resizes them.
- **Both ways.** Dragging the docked window moves the window it is docked to as well: the pair moves as one. A `MoveTo`
  of the docked window moves the pair too. That is why the target has to accept docks.
- **Shift.** Holding Shift while dragging one of them, the player moves it alone: it leaves its dock (`DockChanged`
  with `ByPlayer`), and so do windows docked to it. Dropped again within 16 pixels (UI scale 1) of its old side (the
  side it asked for, or the other one it was shown on), while the two overlap along it, it docks again there, at the
  offset it was dropped at (`DockChanged`, `ByPlayer`, with that side). After your own `Undock()`, a drop does not dock
  it again.
- **Kept on the screen.** The group is kept inside the viewport (the player drags it against a wall), and a dock that
  becomes active (the window or its target opens, `DockTo`, a drop) uses the other side when the window that goes
  beside the other does not fit on its own side but fits there (a target at the right edge: the window docked Right
  opens on its left). `DockTo` does not change: the next time the dock becomes active it tries its own side first. A
  group too big for the viewport keeps the window the others dock to inside first, then as many of the windows docked
  to it as still fit: a docked window (a wide one, a far offset) never pushes the window it docks to off the screen.
  While the player holds a resize border the group is not moved (ImGui would grow the window instead); it goes back
  inside when they let go.
- **Opening.** A window docked to an open window appears beside it in its first frame, and a window others dock to
  that opens while one of them is on the screen appears beside that one: a window already shown never jumps. When the
  docked window opens while its target exists but is closed (one key press opening both, its binding first), it is not
  drawn until the target opens, a quarter of a second at most: it never shows at its own place first. With the target
  closed longer, it is drawn where it is, and the target opens beside it.
- **Closed, unloaded, back.** While the target is closed, or its mod is not loaded, the docked window is free and
  `DockedTo` stays: the dock comes back when the target opens again (beside the docked window when that is shown), also
  a reloaded mod's new window with the same `PlacementId` that accepts docks (the handle is the name). A window docked
  to nothing open is drawn exactly as before.
- **Loops.** `DockTo` refuses the window itself (`ArgumentException`) and a target that is docked to it, directly or
  through others (`InvalidOperationException`). A loop that only forms later, as mods come and go, is cut each frame:
  the newer dock is left out. A window docks to one window; several may dock to one, and chains work.
- **Remembering.** A remembering window (`RememberPlacement`) does not remember a place it only got from its dock:
  its size is kept, its position stays the player's own, so opened alone it goes back there. The window the others dock
  to remembers where the group went. Remember the dock itself, if you want to, from `DockChanged`.
- **Threads.** `DockTo`, `Undock`, `DockedTo` and the handle's members work on any thread. `DockChanged` runs as your
  mod, on the calling thread for your own calls and on the render thread for the player's (keep it short).

Grimoire docked to the right of Better Spells; both open with F3:
```csharp
// Better Spells: accepts docks, nothing else
_window = Ui.Window("Better Spells", DrawSpells, new UiWindowOptions { PlacementId = "spells", AcceptDock = true, RememberPlacement = true });
KeyBindings.Register("betterspells.open", "F3", _window.Toggle);

// Grimoire: docks when it opens (Better Spells may load after it, or not at all)
_window = Ui.Window("Grimoire", DrawGrimoire, new UiWindowOptions { PlacementId = "grimoire", RememberPlacement = true });
_window.DockChanged += c => { if (c.ByPlayer) _alone = c.DockedTo is null; };  // Shift-dragged away: leave it alone
KeyBindings.Register("grimoire.open", "F3", () =>
{
    if (!_window.Open && !_alone && _window.DockedTo is null && Ui.FindWindow("betterspells", "spells") is { } spells)
        _window.DockTo(spells, DockSide.Right);
    _window.Toggle();
});
```
The samples `mods/samples/DockBook` and `mods/samples/DockNotes` are two such mods. Native: kiln.ui's `window_state`
(see [C](#c-native-plugins)) tells Kiln.Ui before each window's `Begin` where it is and whether the player drags or
resizes it; with an older kiln-ui.dll the window the others dock to always leads, so dragging a docked window does not
move its target. In the test kit: `KilnHarness.UiPlacement.FrameWindows` and `PlayerDrags`
([unit tests](modding/unit-tests.md#ui-placement)). Tested without a game (Kiln.Ui's code over a model of ImGui's
windows, and ImGui's own drag and resize headless in kiln.ui's host tests), not yet seen in a running game.

### Crafting menus
```csharp
// A tab and a subcategory in the game's own crafting menu (drawn by the game; workshop 0 = the player's own)
Ui.Crafting.AddTab(workshop: 0, UiText.Of(("en", "Frost"), ("de", "Frost")), new[] { frostEdgeRecipe }, iconFromTab: 0);
Ui.Crafting.AddSubcategory(workshop: 0x56d94f8, tab: -1, "Kiln picks", new[] { recipeA, recipeB });
// A tab of headings (since 0.2.0-dev.33.23): no recipes of its own, one subcategory per heading ("Spells — Evocation")
var spells = Ui.Crafting.AddTab(alchemist, UiText.Of(("en", "Spells"), ("de", "Zauber")), [], iconFromTab: 1);
if (spells is not null)
{
    Ui.Crafting.AddSubcategoryTo(spells, "Evocation", evocationRecipes);
    Ui.Crafting.AddSubcategoryTo(spells, "Conjuration", conjurationRecipes);
}
// The menu's tabs as it shows them: the game's, then mods' (Index, Group, DisplayName, Mod, Subcategories)
var weapons = CraftingGroupRef.Parse(CraftingGroups.Hand.Weapons).Group;
int weaponsTab = Ui.Crafting.Tabs(workshop: 0).FirstOrDefault(t => t.Group == weapons)?.Index ?? -1;
// An info panel next to every open crafting menu (or only some: When = c => c.Workshop == …)
Ui.Crafting.AddPanel("Recipe info", (ui, c) =>
{
    ui.Text(c.Recipe != 0 ? $"recipe 0x{c.Recipe:x8}" : "no recipe selected");
    if (c.Recipe != 0 && ui.Button("Pin")) Pin(c.Recipe);
});
var now = Ui.Crafting.Current;   // CraftingScreen?: AtStation, Workshop (keen::WorkshopId), Recipe (selected), Journal
```
- Tabs and subcategories go into the game's menu configuration through kiln.content (`kiln.craftmenu`): the menu
  draws them like its own and lists the recipes the player has unlocked. They show when the menu next rebuilds its
  lists (open it again). Recipes in a Kiln subcategory are not also placed automatically (kiln.content's new
  recipes go to a matching subcategory otherwise).
- **Which tab** (since 0.2.0-dev.33.23). `AddSubcategory`'s `tab` is the tab's index in the menu as it shows: the game's
  tabs, then the tabs mods added, in the order they were added. `-1` is the last tab when you call: the workshop's last
  mod tab when it has one (the subcategory then stays in that tab and goes with it), else the game's last tab. Any other
  negative index is refused. `AddSubcategoryTo(tab, label, recipes)` puts a subcategory into a tab a mod added with
  `AddTab`, by what `AddTab` returned, wherever that tab sits; disposing the tab takes it along. Use it for your own tab:
  an index into mods' tabs moves when another mod's tab comes or goes. When a subcategory of yours goes with another
  mod's tab, kiln.log says so under your mod's name. Before 33.23 an index past the game's tabs (and `-1` after a mod's
  tab) went into the game's last tab without a word, and a mod's tab had exactly one list.
- **Headings in a mod's tab.** The game heads each list "Tab — Subcategory", except a tab's first one, which it knows by
  its place: it never reads that list's label and heads it "Unassorted", or with the tab's name alone when the tab has no
  other list. A list with no recipe to show gets no heading and takes no room. A mod's tab has its own list first (the
  `recipes` given to `AddTab`), empty when you give none, then one list per subcategory added to it: so a tab of headings
  is `AddTab(..., [], ...)` then `AddSubcategoryTo` per heading, each under its own name. `Tabs` lists the tab's own list
  only when it has recipes or the tab has nothing else. (Read in the game's code; not yet seen in a running game.)
- **Reading the menu back:** `Ui.Crafting.Tabs(workshop, language = null)` gives the tabs as the menu shows them once it
  rebuilds: `CraftingMenuTab` (`Workshop`, `Index` = what `AddSubcategory` takes, `Group` = the tab's GUID, the one
  `CraftingGroups` constants name, `Label` / `DisplayName` in the game's language or the one asked, `Mod` = the id of the
  mod that added it, null for the game's, `IsGame`, `Subcategories`) and per list a `CraftingMenuSubcategory` (`Index`,
  `Id`, `Label` / `DisplayName`, `Mod`). Additions the menu cannot show are not in it. Empty before the game's UI has
  started, for a workshop the menu does not have, and where the menu extension is off. Any thread; never waits, never
  throws. What you gave reads back from the `CraftingMenuAddition`: `Label` (and `DisplayName`, in the game's language),
  `Recipes`, `InTab` (the tab of `AddSubcategoryTo`), `Workshop`, `IsTab`.
- Limits: the game sizes its menu by the largest tab and subcategory counts in its data (15 tabs, 28 subcategories
  per tab on 26404966). An addition beyond them, a tab index that is not there, a subcategory or a disposed tab given to
  `AddSubcategoryTo` are refused: null, and one warning in kiln.log naming your mod and the tab. Nothing lands in another
  tab. An addition taken before the game's UI is up and not possible when the menu rebuilds is said once in kiln.log then,
  under your mod's name, and is not shown. `Ui.Crafting.Describe()` lists Kiln's additions as JSON.
- Panels are Kiln overlay windows in the game's look, first placed along the screen's right edge (or `Left` / `Bottom`), stacked; the player can drag them by the title (since 1.0 the spot is
  kept for good, under your mod's id and the panel's title or `CraftingPanelOptions.PlacementId`);
  their buttons take the mouse while it is over the panel, the keyboard stays the game's. They draw on the render
  thread every frame while a crafting menu is open.
- **Keyboard and controller in a panel** (since 0.2.0-dev.32.24): `Ui.Crafting.FocusPanel(panel)`
  (what `AddPanel` returned) gives the panel the keyboard and the controller while the game's screen stays open behind
  it: its window takes the focus with the gold outline shown, the d-pad and the arrows move through its widgets, A and
  Enter use them, and the game's screen gets no key or button. Esc or B gives the focus back (a drop-down, a field or a
  slider's typed number of the panel takes that press first), as do a click outside the panel, the panel not drawn
  (`When` said no), the screen closing and the panel disposed; `Ui.Crafting.ReturnFocus()` does it from code and
  `Ui.Crafting.PanelFocused(panel)` tells. False when the panel is not shown now or is not `Interactive`. Call it from a
  key or controller button of yours registered with `OnGameScreens = true` (a key or controller button works on the
  game's screens only with it):
  ```csharp
  var panel = Ui.Crafting.AddPanel("Recipe info", Draw, new CraftingPanelOptions { AtFactories = true });
  var key = KeyBindings.Register("mymod.panel", "F7", () => Ui.Crafting.FocusPanel(panel), "Use the recipe panel");
  key.OnGameScreens = true;
  ```
  While the panel has the focus, the game's own keys and your other bindings do not fire on a controller (Kiln has the
  pad); B is the way back there. Panels beside the inventory screens (`UiInventoryScreens`) are not covered yet.
- Workshop ids: `Ui.Crafting.Current.Workshop` while a station's menu is open (MenuButtons' panel shows it; the
  Workbench is 0x4da88f73), or the recipes' own workshop (kiln.content). 0 = the player's own crafting menu.
- **Production stations** (since 0.2.0-dev.29.15): a kiln's, smelter's, loom's or seed bed's screen (`HudScreen.FactoryCrafting`)
  is not the game's crafting menu but a transfer screen ([docs/re/game-ui.md](../re/game-ui.md) section 5), so Kiln's tabs and
  subcategories never show there. A panel shows there when its options ask for it: `new CraftingPanelOptions { AtFactories =
  true }` (off by default, so a panel written for crafting menus does not appear at a kiln with nothing to show; with no such
  panel nothing is drawn there at all). `Ui.Crafting.Current` is then a `CraftingScreen` with `IsFactory` true, `AtStation`
  true, `Recipe` 0, `Workshop` the workshop the game keeps for the station in use (its play data, which its crafting code
  reads as the station's; not yet seen in a game for a factory: **it may be 0 or another station's**, so do not key a factory
  panel on it alone), and `Station` the station's entity (the entity the game's screen is about, read every frame; the game's
  replicated ids are the server's, so a mod sends it to its server half, which checks the player is near it before acting).
  At a **Gem Forge's own screen** (since 1.0) a panel shows with `AtGemForge = true`: its `CraftingScreen` has `IsGemForge`
  true and `Station` the forge, `Recipe` 0. `Ui.Crafting.Current` and `GameScreen.Crafting` stay as they were there (no
  crafting menu is open). [An action of your own at the forge](services/stations.md#an-action-of-your-own-at-the-forge).
  `When = c => c.IsFactory` picks those screens among the ones a panel shows on. `Station` is `EntityId.None` on a bench's
  menu, and on a build where the constant `ui/play.target` does not resolve (kiln.log says so once; the panel still shows).

## Values in the game's own UI (dev.28)
`Ui.Values` replaces what the game itself draws for an item and for the local player: the number and bar of the item
detail view, the bar on an inventory slot, the held item's water indicator and the HUD's health, stamina and mana. It
also adds lines for an item to Kiln's **Item details** window and reads the slots the game drew. **Picture only:** the
server keeps the real values (no healing, no spending, no capacity); a player without the mod and every vanilla client
see the game unchanged. Native: in-core `kiln.ui.values` (`native/core/abi/services/kiln_ui_values.h`). Sample:
`mods/samples/ValueBars`. Guided checks: `05a-c1` to `05a-c5` in `mods/tests/client-pass/Dev28ValuesUi.cs`.

| Member | Draws | Current / Max | Edit | Row (guided check) |
|---|---|---|---|---|
| `ItemBar(item, provider)` | detail view number and bar, its label | what the game prints (water: **charges**; at most 2,147,483,647) | fraction, numbers, label | `ui.values.detail` (`05a-c1`) |
| `InstanceItemBar(item, provider)` | as `ItemBar`, for a provider that reads the exact item: it is given `UiItemView.ServerEntity` (see Identity below) and brings in the slot capture | as `ItemBar` | as `ItemBar` | `ui.values.detail`, and `ui.slots.inspect` for the entity |
| `SlotBar(item, provider)` | the slot bar (only its fraction shows) | raw fuel units | fraction, numbers | `ui.values.slot` (`05a-c1`) |
| `HeldBar(provider)` | the held item's indicator | raw fuel units | numbers, Max above 0 | `ui.values.held` (`05a-c3`) |
| `Hud(HudValue, provider)` | health / stamina / mana pair | the vital's units | numbers, Max above 0 | `ui.values.hud` (`05a-c2`) |
| `TooltipLines(item, provider)`, `OpenTooltipDetails()`, `CloseTooltipDetails()` | lines in Kiln's Item details window | – | up to 16 lines per detail view | `ui.values.tooltip_lines` (`05a-c4-viewer`) |
| `Slots()`, `SubscribeSlots(onFrame)` | (reads) the slots of the last completed UI frame | – | – | `ui.slots.inspect` (`05a-c5`) |
| `GemForgeCandidates()`, `SubscribeGemForgeCandidates(onFrame)` | (reads) the returned GEMS list, including socketed gems; [API and lifetimes](ui-gemforge.md) | – | – | `ui.gemforge.inspect` |

`item` is an `ItemId`, `default` for every item. Every row is off on a server and on a build where its game code did not
resolve. They are on in every game since 0.2.0-dev.29, subject to their dependencies, but none has been confirmed
in a real game by the checks above ([services/caps.md](services/caps.md#the-client-gate-dev28)).

These six rows exist only on a game client, never on a dedicated server. Their hooks install on first use by a mod (including a slot snapshot read), then remain installed for the process. They need a client build with a verified build record (sigdb/builds): every offset, size and stride of the game's UI memory they read is measured on that build (a capture in its code, or a value a pattern of the feature pins), and the record's holds keep off whatever Kiln has not re-checked there ([sigport.md](sigport.md#holds)). Client builds 26430625 and, since 0.2.0-dev.32.8, 27054636 and 27063612; after a game update they are off until Kiln has such a record for the new build. Slot collection continues after its last consumer leaves. Providers run synchronously with no enforced time budget: a slow or hanging provider can freeze the game.

**A provider** (`UiBarProvider`) gets the context, the item (`UiItemView`) and the value as the earlier providers left
it, and answers `UiProviderDecision.Pass`, `.Replace(new UiBarEdit(...))` (only its non-null fields change) or
`.Refuse(reason)` (the earlier value stays). Providers run in registration order; the last one that writes a field wins.
Fuel in a `UiItemView` is always raw fuel units; `UnitsPerCharge` is the detail view's divisor. A slot whose water is
0/0 is drawn full by the game and stays full when providers pass. No provider is called for a held or HUD value whose
game maximum is 0, nor without a local player. Five exceptions or invalid edits in a row remove a provider
(`UiValueProviderChangedEvent`, `Faulted`). A label edit (`UiLabelEdit`: Set, Clear, Game) is for the detail view only.

**Threads.** Providers and `SubscribeSlots` callbacks run on the **game client's main thread**, inside the game's UI
frame (detail, slot, lines) or right after its player-UI update (held, HUD): read values a tick cached, never wait,
never call server-world APIs, never keep the arguments. The events (`UiValueChangedEvent`, `UiValuesResetEvent`,
`UiValueProviderChangedEvent`, `UiValueProviderRefusedEvent`, `UiTooltipPanelChangedEvent`) reach mods **on the tick
thread at the next step**, like Kiln's other events, never inside the game's frame. `UiValueChangedEvent` reports what
was shown per presentation identity (coalesced per frame; Removed after two frames without it, held and HUD values after
two player-UI updates; one `UiValuesResetEvent` on a world change instead of a Removed per value); it is not an engine
write and its identity is not an item's lifetime.

**Text is kept for the process.** A label or a tooltip line is copied into a store that is never emptied while the game
runs (the game keeps pointers to drawn text). Each mod may hold 8 MiB of it, at most 64 new texts a second (burst 128),
4096 bytes a text, 64 KiB per call; over a limit the call is refused (the earlier value stays), nothing is evicted.
**Never make a new label every frame**: keep the label fixed and put changing numbers into Current/Max; a tooltip line
that names a number is interned once per distinct value, so keep such values few.

**Item details.** Extra text is not drawn into the game's tooltip (its layout neither wraps nor makes room for added
lines). It is collected while the game draws an item's detail view and shown in Kiln's own **Item details** window: the
pause menu's "Item details" entry or `OpenTooltipDetails()` opens it on the last inspected item, frozen until its
Refresh button (same item only) or close; a world change closes it. It wraps to its own width (words, then letters)
and scrolls by itself. Kiln adds no hotkey; a mod may (the sample uses F8).

**Slots.** `Slots()` copies the slots of the last completed UI frame (refused when older than 1000 ms or when the frame
drew more than 4096 slots): page, slot, item, count, client entity, the outer and inner rectangles in UI units, the
slot's 16 state bytes (byte 0 is only a candidate hover flag until `05a-c5`), and the page's holder with Kiln's lifetime
serial of it. Pixel rectangles stay null until `05a-c5` verified the mapping. A slot rectangle is never inventory
authority: a server decides what a slot key may do.

**Identity.** `UiItemView.ClientEntity` is the stack's client-world entity. `ServerEntity` (flag 2) is that same id, proven
to be the server's, for the **detail view** of an item, **to a provider that asked for it**: one added with
`Ui.Tooltip.AddInstanceLines`, `Ui.Tooltip.AddInstanceValues` or, for the detail view's number and bar,
`Ui.Values.InstanceItemBar` (new in the next release, GitHub issue 249). A provider added with `Ui.Tooltip.AddLines` /
`AddValues`, with `Ui.Values.TooltipLines` or as a bar (`Ui.Values.ItemBar`, `SlotBar`, `HeldBar`, `Hud`) knows the item's
type and nothing more: for it `ServerEntity` is `EntityId.None` with flag 2 off (the client entity is still there). It is set when the item sits in a slot of the **local player** or of the **open container**
(a storage chest, the chest-style transfer screen, a factory station) and the UI frame completed just before the detail was
built drew it there: the same proof as `VisibleSlot.ServerEntity` (a joined client keeps every replicated id, see
[Inventory](modding/inventory.md)), looked up by the item's entity, id and page in that frame's slot table. A provider
reads the item's synced values with `InstanceData.Synced(item.ServerEntity)` and passes when `ServerEntity.IsNone`: never
guess an instance by its `ItemId` or compare a client id by number. It stays `EntityId.None` (flag 2 off, the client entity
still there) for: any other holder's item (another player's gear, a vendor's or loot screen's stock); an item the last
completed frame did not draw (the first frame of a new screen, an item hovered on a screen that draws no slots); a plain
stack (no entity, flag 1 off); a synthetic detail (the game builds one for an item id alone, e.g. a recipe: flag 16, no slot,
count or entity); and for slot, held and HUD values, which are not detail views.
**What it costs.** The proof reads Kiln's slot capture (row `ui.slots.inspect`: three hooks that run in every UI frame, hovered
item or not). Kiln installs them when the first instance provider is registered, and they stay for the rest of the
process like every hook of this service (unregistering the last one does not take them out); a type-only provider, the
hotbar's slot bars included, never installs them, so a mod that only needs the item's type (`AddLines`, `AddValues`,
`ItemBar`, `SlotBar`) adds no per-frame work of its own. Register an instance
provider when the data it reads exists (Kiln's gear tooltip waits for a synced kept value; a game whose server keeps none
registers nothing). With that row off, its hooks not installable on this build, or a Kiln core older than the opt-in,
`ServerEntity` stays None and the provider works (it is registered as a plain one, never refused). `AddInstanceLines`,
`AddInstanceValues` and `InstanceItemBar` are additive: the existing providers are unchanged and see `ServerEntity` as None.
A slot bar is never told which item it draws: a value keyed by the item (the BigCan sample's water) shows in the detail
view only.

Limits: 128 registrations per mod (values, lines, slots and change subscriptions together; one more comes back with
`Ok` false), 16 tooltip lines per detail view (all providers together). Bad arguments throw `ArgumentException`, a row
that is off throws `KilnUnavailableException` naming it, a refusal comes back as a result. Not done: rows in the
inventory header or character sheet, pet bars, values for a chest a player only opened (`InstanceData` Holder sync
covers the holder only). Lines inside the game's own tooltip: `Ui.Tooltip` below.

**Removing one through the Gate.** `LocalUi.RemoveProvider(key, handle)` (registry `localUi`, action `provider`,
client-owned) disposes one of the calling mod's own registrations at the client's Gate turn, as its `Dispose` does:
Kiln.Ui drops it, kiln.ui.values takes it out of the game's UI, and `UiValueProviderChangedEvent` says `Removed` once.
`handle` is `UiValueRegistration.Handle` as decimal text (`reg.Handle.ToString()`): a handle is above 2^53, which a JSON
number cannot hold. The receipt is `{"removed": true}`. It takes the providers of `Ui.Values` (bars, HUD pairs, the Item
details lines) and of `Ui.Tooltip` (lines and values). Everything else is refused with nothing changed: another mod's
registration, a handle no live provider has (disposed already, its mod unloaded), a slot or Gem Forge observer, and a
native plugin's own registration (dispose those where they were made). A request without `handle` (the key-only
`LocalUi.Provider(key)` sends none) is refused `gate:range`. Registering a provider stays code. The action is enabled.
Removing a provider through the Gate still needs a check in the game.

**Reading the providers back** (API contract, section 5; since 1.0). `Ui.Values.Providers` lists every provider that
replaces what the game draws now: the bars (`ItemBar`, `InstanceItemBar`, `SlotBar`, `HeldBar`), the HUD pairs (`Hud`)
and the Item details lines (`TooltipLines`), every mod's and Kiln's, by kind, item and handle.
`Ui.Values.ProvidersOf(kind, item)` is those of one kind and item (`default`: registered for every item): which mod's
bar draws a slot's fraction, and whether another one comes after yours. Each is a `UiValueProviderInfo`: `Kind`, `Item`,
`Instance` (an `InstanceItemBar`), `TooltipLines`, the registration's `Handle`, `Mod` (null for Kiln's own), `Mine` for
the calling mod's and a `DisplayName` ("holder: what"). Never the provider. A registration the game refused (`Ok`
false), one disposed and an unloaded mod's are not there; a late call reads nothing. A provider registered in `OnLoad`
reads back at once. Any thread. `Ui.Tooltip`'s providers read back through `Ui.Tooltip.Providers` (below); the slot
and Gem Forge observers are not in it.
`Slots()` and `GemForgeCandidates()` are reads already: there is nothing of a mod's to read back.

### Lines and numbers inside the game's item detail view (Ui.Tooltip, equipment wave)
`Ui.Tooltip` draws lines into the game's **own** item detail view, and scales the numbers its stats block draws, on
this client. Native: `tooltip_lines_native` and `tooltip_values` in `kiln_ui_values.h` (since 0.2.0-dev.29.19); the game
code it uses is mapped in [../re/game-ui.md](../re/game-ui.md) and `sigdb/symbols/client.d/equip-tooltips.json`.

```csharp
Ui.Tooltip.AddLines(myItem, (in UiValueContext c, in UiItemView v) =>
    UiTooltipLines.With(new TooltipLine("+12 % fire damage", TooltipColor.Positive),
                        new TooltipLine("Ember set: 2 of 4", TooltipColor.Epic, Small: true)));
Ui.Tooltip.AddLines((in UiValueContext c, in UiItemView v) => UiTooltipLines.With(new TooltipLine("Affix: sharp")),
    TooltipPlace.AfterStats);
Ui.Tooltip.AddValues(myItem, (in UiValueContext c, in UiItemView v) => UiTooltipScale.By(1.25f));
// a provider that reads the hovered item's own synced value asks for its server entity (and so for the slot capture)
Ui.Tooltip.AddInstanceLines((in UiValueContext c, in UiItemView v) =>
    v.ServerEntity.IsNone || InstanceData.Synced(v.ServerEntity)?.Json("my-mod", "rolls") is not { } json
        ? UiTooltipLines.None
        : UiTooltipLines.With(new TooltipLine($"Rolls: {json}", TooltipColor.Muted)));
```

| Member | What it does | Row (guided check) |
|---|---|---|
| `AddLines(item, provider, place)`, `AddLines(provider, place)` | lines after the last vanilla line (`TooltipPlace.End`) or between the stats and the description (`AfterStats`), wrapped at the panel's width as the game wraps its description, in a `TooltipColor` (the game's rarity colours, `Positive`, `Negative`, `Muted`), optionally in the smaller detail size; also listed in Kiln's Item details window | needs `ui.values.tooltip_lines`; drawn in the game's view while `ui.tooltip.lines` is on (`equip.c5` to `equip.c8`) |
| `AddValues(item, provider)`, `AddValues(provider)` | the item's power and armour, where the detail view computes them (the main damage or armour number, its breakdown by damage type, the damage and armour shares of the perk rows), multiplied by the providers' factors (finite, 0 to 1000 in all) | `ui.tooltip.values` (`equip.c9`) |
| `AddInstanceLines(item, provider, place)`, `AddInstanceLines(provider, place)` | `AddLines`, for a provider that reads the exact item: it is given `UiItemView.ServerEntity` (see Identity above) and brings in the slot capture | the rows of `AddLines`, and `ui.slots.inspect` for the entity |
| `AddInstanceValues(item, provider)`, `AddInstanceValues(provider)` | `AddValues`, for a provider that reads the exact item (Kiln's own gear tooltip is one) | `ui.tooltip.values` (`equip.c9`), and `ui.slots.inspect` for the entity |
| `InGame` | true while lines are drawn into the game's view | – |
| `Providers`, `ProvidersOf(item)` (since 1.0) | the providers added now, every mod's and Kiln's, whose each is and what it adds (`UiTooltipProviderInfo`), never the provider: see "Reading them back" below | – |

How it behaves:
- **Inside the scrolled content.** A line is the last child of the detail's scrolled content list (or sits right after
  the stats block), so the panel's own layout places it under the vanilla lines and its scrollbar reaches it. Lines are
  built the way the game builds the description: same style and alignment, size "fill the width, fit the height", so
  the game wraps them; Kiln measures nothing itself.
- **Fallback, never half drawn.** Lines also go to Kiln's Item details window. They are only in that window where the
  game's view cannot take them: `ui.tooltip.lines` off or held, a game build Kiln has not measured, a detail screen that
  does not reach these places (the guided check `equip.c8` lists which do), or after a fault while drawing (one
  kiln.log line; native drawing then stays off for the session).
- **Colours.** `Common` .. `Legendary`, `Unique` and `Muted` are the palette entries the game uses for the header's
  rarity colour. `Positive` is the Uncommon colour and `Negative` the text's own colour until `equip.c7` confirms a
  better match; a later Kiln can change what they map to without an API change.
- **Values.** A picture on this client only: the server's numbers do not change and vanilla clients show the game's
  numbers. Kiln scales the item's power and armour where the client computes them for the view, so every number built
  from them follows: the main number (one number in the game's own style, not "base > scaled"), its breakdown by damage
  type, the damage and armour shares of the perk and enhancement rows, in the full view and in the small popup of a
  chest or other container. Block, parry, critical chance and flat stat numbers stay the game's (before 0.2.0-dev.33.3
  a shield's block and parry numbers were multiplied and armour was not). One factor scales both the power and the
  armour; a piece's armour (its base and its perks) is rounded once, as the server rounds it.
  Other items' compare views and anything drawn outside the detail view keep the game's numbers. Details:
  [game-ui.md, Tooltip values](../re/game-ui.md#tooltip-values).
- **Budgets and threads** are `Ui.Values`' (above): 16 lines per detail view for all line providers together, text
  kept for the process, providers on the client's main thread inside the game's UI frame, five faults in a row remove
  a provider. A `Ui.Values.TooltipLines` provider stays in Kiln's window only (and is never given `ServerEntity`).
- **On for every player** (0.2.0-dev.30: nothing is held; `equip.c5` to `equip.c9` are the guided checks a real game
  confirms). When a row is down (its sigdb feature missing on a game build, or lowered after a fault), `AddLines`
  still works (Item details window) and `AddValues` throws `KilnUnavailableException`.

**Reading them back** (API contract, section 5; since 1.0). `Ui.Tooltip.Providers` lists every provider added with
`AddLines`, `AddInstanceLines`, `AddValues` and `AddInstanceValues`, every mod's and Kiln's, by item and handle;
`Ui.Tooltip.ProvidersOf(item)` is those added for exactly that item (`default`: those added for every item, which an
item's detail shows too, so "who adds to this item's detail" is both lists). Each is a `UiTooltipProviderInfo`: `Item`,
`Kind` (`UiTooltipProviderKind`: `Lines`, or `Values`, the factor for the power and armour numbers),
`Instance` (added with an `AddInstance…` member), `Place` (the lines' place; `End` for a factor), the registration's
`Handle`, `Mod` (null for Kiln's own), `Mine` for the calling mod's and a `DisplayName` (`<holder>: <what>`, the item by
the name players see, "Ada's Tips: item detail lines of Water Bucket, after the stats"). Never the provider. A
registration the game refused (`Ok` false), one disposed or removed after five faults, and an unloaded mod's are not
there. A provider added in `OnLoad` reads back at once. Any thread; empty on a server. A late call (code of a mod that
already unloaded: its thread, a timer, an await) reads nothing and throws nothing. On a Kiln core without the item
detail slots (older than 0.2.0-dev.29.19) `AddLines` falls back to a `Ui.Values.TooltipLines` provider, which
`Ui.Values.Providers` lists.

**The tooltip probe** (for the guided client session, not for players): `"tooltipProbe": true` (or a key name) in
kiln.json, or the environment variable `KILN_TOOLTIP_PROBE=1`, draws a fixed test block through the same path, stepped
through with a key (default F3: off, short, 16 lines, long English, long German, colours, after-stats, values x2), and
writes `tooltip-probe:` lines to kiln.log (each detail's mode and identity, the sites it passed, rectangles, values).

## The game's inventory slots (0.2.0-dev.30)

`Ui.Inventory` (client only) treats the slots the game draws (backpack, the inventory menu, a chest, a crafting station or
factory, an NPC's crafting) as something your mod acts on: marks over a slot, and clicks on a slot with the item's
identity, and (since slice 2) panels beside the backpack and chest screens with the chest's entity. Sample:
`mods/samples/SlotMarks` (both sides: the client asks, its server half checks the item is the sender's, then the client
draws the mark; a "Count this chest" panel beside chests). Native: `kiln.ui.inventory` (`native/core/abi/services/kiln_ui_inventory.h`)
on `kiln.ui.values`' slot frames and kiln.ui's `subscribe_pointer_press`.

```csharp
// Ctrl+click marks an item; the game never sees the press (no pick-up)
Ui.Inventory.OnClick(new SlotClickOptions { Modifiers = SlotModifiers.Ctrl }, click =>
{
    if (click.ItemEntity.Value == 0) return;           // an empty slot, or a plain stack (no item entity)
    SendToMyServer(click.ItemEntity);                  // your mod's own message: the server half checks it, then keeps the mark
    Ui.Inventory.Mark(click.ItemEntity, new SlotMark(new Color(235, 60, 50)));   // the picture, at once
});
// watch a click without taking it from the game
Ui.Inventory.OnClick(new SlotClickOptions { Button = SlotButton.Right, Modifiers = SlotModifiers.Alt, Take = false }, c => Log.Info(c.ToString()));
// a rule per drawn slot (render thread: a lookup, nothing slow)
using var tint = Ui.Inventory.MarkWhen(s => myMarked.Contains(s.ClientEntity) ? new SlotMark(Color.Red, SlotMarkStyle.Fill) : null);
var under = Ui.Inventory.Hovered;                      // the slot under the cursor, or null (for a key binding)
```

| Member | What | Row |
|---|---|---|
| `OnClick(options, handler)` | clicks matching `Button` (Left, Right) and `Modifiers` (exactly: Ctrl alone is not Ctrl+Shift); `Take` (default) keeps the press from the game, its release still reaches it. The handler runs on the client's main thread after the next UI frame. Dispose to stop. Since 0.2.0-dev.30.5 `Pad = KeyChord.Parse("Pad:LS")` (or `"Pad:LB+A"`) makes it a controller press on the `Selected` slot instead: `SlotClick.Button` is `SlotButton.Pad` and `SlotClick.Pad` the chord; `Take` keeps that button from the game until it is let go (the buttons held for a combination still reach it); the handler runs on the client's main thread after the next game UI frame; no selected slot, or a Kiln screen with the input: no click | `ui.slots.click` |
| `Mark(item, mark)`, `Unmark(item)`, `ClearMarks()` | a mark on the item's slot wherever the game draws it (it follows the item: move it and the mark moves); `SlotMark(Color, Style = Border/Fill/Corner, Thickness = 3)` | `ui.slots.inspect` |
| `MarkWhen(rule)` | a mark from a rule asked for each drawn slot (an item mark wins) | `ui.slots.inspect` |
| `Hovered` | the slot under the cursor in the game's latest UI frame (the mouse's only) | `ui.slots.inspect` |
| `Selected` (0.2.0-dev.30.5) | the slot the game's own selection is on (a controller's: the focus of the game's UI navigation, which the d-pad and stick move), on a screen with a pointer, in a frame at most 250 ms old; with a mouse the game may move that focus with the pointer, so it can follow `Hovered` there. Not checked in a game yet: move focus between slots with the d-pad and confirm this follows it | `ui.slots.inspect` |

**The item's identity.** `SlotClick.ItemEntity` (and `VisibleSlot.ClientEntity`) is the item's entity in this game's
world. Only items with an item entity of their own have one: weapons, tools, armour, cans (the items `Items.Read` also
gives an `ItemEntity`). A plain stack (materials, consumables, ammunition: the game keeps it as an item id and a count)
has none, so a click on it says `ItemEntity` 0 with its `Item` and `SlotClick.Slot.Count`; name such a stack by `Holder`,
`SlotClick.Slot.InventoryPage`, `SlotClick.Slot.SlotIndex` and `Item`. For an item the server sent (every item in a player's, a chest's or a
station's inventory) the entity is the server's own id of it: the game creates replicated entities with the server's id
(`docs/re/network.md`, dossier chapter 05a section 6).
Since 0.2.0-dev.30.5 (mod API 0.2.14, GitHub issue 121) Kiln also says so: `VisibleSlot.ServerEntity` (and so
`SlotClick.Slot.ServerEntity`) is that id for every slot of the local player and of the open container (a storage chest,
the chest-style transfer screen, a factory station: the entity the screen is about), so it equals the server's
`InventorySlot.ItemEntity` there; `HolderFlags` bit 8 marks such a holder. It is `EntityId.None` for a plain stack and for
any other holder. `VisibleSlot.Rarity` (an `ItemRarity?`) and `Level` (also on `SlotClick`) are the item's as the game
drew the slot, the values its tooltip shows, captured on the game's main/UI thread and copied to render-thread mark
rules: a `MarkWhen` rule can tell a Legendary staff from an Uncommon one without `Items.Read`. `Rarity` is null for an empty slot.
`Holder`, `VisibleSlot.InventoryPage` and `VisibleSlot.SlotIndex` say where it was drawn. Send the id to your server half and check
there that the item is in the sender's inventory or a container they may use (Kiln.Items) before acting: a click is a wish,
never authority. Kiln Auto Loot's salvage marks work this way.

**Where the press was** (`SlotClick.Pointer`, since 0.2.0-dev.30.3, GitHub issue 107, thanks Fuzen777): the button's
position, in the overlay's pixels, the space `UiDraw` draws in and `ui.Pointer` reports (top left of the game's
picture is 0, 0). Kiln reads the press in the game window's client pixels, which are the overlay's pixels: the overlay
is drawn at the window's size, and Dear ImGui reads its own pointer the same way. It is not in UI units, as
`VisibleSlot.OuterUi` is. A mod that maps slots itself (the coordinates paragraph below) can check a click against its
own picture with it. `null` only for a `SlotClick` a test made with the constructor.

**Where clicks count (fail closed).** Only on screens with a pointer: the in-game menu (inventory tab), the backpack, the
player's crafting, a storage chest, a station, an NPC's crafting, a factory. Never in the play view: the hotbar is drawn
there but a click attacks. Only while Kiln does not have the input (no Kiln menu or screen open) and the cursor is not over
a Kiln panel. The game's latest slot frame must be this session's and at most 250 ms old. Anything missing: no event, and
the game gets the click as without Kiln. A click still waiting for its UI frame when the world is left is dropped.

**Marks** are drawn by Kiln's overlay over the game's slots, on the same screens and on the play view's hotbar, in this
player's game only. Two mods marking one item: one of the marks shows (no layering in this version).

**The game's popups** (since 0.2.0-dev.31.9, GitHub issue 117, thanks Fuzen777). The overlay draws above the game's UI, so
through 0.2.0-dev.31.8 a mark under the game's item menu (right-click an item: Equip, Salvage, Delete) sat on top of the
menu. Kiln now reads the game's popup panels (that menu, drop-downs, context menus: feature `ui.popups`) and leaves out the
mark of every slot a panel covers, for as long as it is open; the other slots keep theirs. While a panel's rectangle is not
known (its first frame) or the game's error popup shows, no mark is drawn at all. On a game build where Kiln cannot read
the popups (`ui.popups` off) marks are drawn as before. A rule (`MarkWhen`) is not asked for a covered slot. Read from the
game's code, not yet seen in a running game.

**The game's item tooltip** (since 0.2.0-dev.33.23, GitHub issue 360, thanks TerconTercon). With a chest (or another
transfer window) open, or on the Character equipment screen, the game shows the details of the item under the pointer
(or the gamepad's focus) in a floating panel beside its slot. That panel is not one of the popup panels above, so through
0.2.0-dev.33.22 the marks of the slots it covered were drawn over its text. Kiln now reads its rectangle too (feature
`ui.item_viewer_popup`, on only with `ui.popups`) and leaves out the mark of every slot it covers, even a slot it covers
only in part; the other slots keep theirs. In the first frame a tooltip shows, its size is not known yet and the marks
under it are drawn for that one frame. Where Kiln cannot read the tooltip (`ui.item_viewer_popup` off: another game
build, or its hook failed, which the row says) marks are drawn over it as before. The backpack screen without a chest
shows the item's details in a fixed panel beside the slots, which covers none. Read from the game's code (all seven
supported client builds), not yet seen in a running game.

**Coordinates.** Kiln maps the game's UI units to pixels from the game's own viewport and pixels per unit
(pixel = viewport + unit * pixels per unit), then scales the game's picture (the viewport's size in pixels) to the window
or the overlay when their sizes differ. The canvas size is in UI units (1920x1080 times the UI scale, wider or taller to
fit the window), never pixels: the mapping does not use it. Through 0.2.0-dev.30.2 Kiln scaled by the canvas instead, so
marks, clicks, `Hovered` and docked panels landed at twice the slot's position at 3840x2160 (pixels per unit times
the right place whenever the game's pixels per unit are not 1: above it at 1440p or 4K, below it at 1280x720 or a UI
scale above 1 at 1080p; GitHub issue 107). This mapping is read from the game's code, not yet confirmed in a running
game: the client checks `ui-hooks.c1` (marks on the slots at two resolutions and UI scales) and `ui-hooks.c2` (clicks on
the right slot) do that (`tools/client-checks`). Until they pass both rows say "game test pending".

**Multiplayer and vanilla.** Everything happens in one player's game: the server and other players see nothing unless your
mod sends a message. A vanilla client or server is unaffected.

**C (native plugins).** `kiln.ui.inventory` v1: `subscribe_clicks(owner, &filter, fn, user, &reg)` (`KilnUiSlotClickFilter`
`{size, button 1/3, mods, flags KUI_CLICK_TAKE}`; `fn(const KilnUiSlotClick*)` with the slot record and the screen),
`slot_at(owner, x, y, target_w, target_h, &hit)` (x < 0: the cursor), `mapping(owner, target_w, target_h, &map)` (pixel =
offset + unit * scale), `unsubscribe`. Registrations share kiln.ui.values' budget. kiln.ui's `subscribe_pointer_press` (a
size-guarded tail at byte 1040, after `chat_completion`'s slot at 1032) gives any native plugin the left and right presses
over the game's UI with a take-or-pass answer.

### Not on the recipe list (checked in 0.2.0-dev.32.12)
Marks reach the slots the game draws as item slots (`ui/ItemSlot`): the backpack, chests, a station's or an NPC's input and
output. They do not reach the recipe list of a crafting screen (the grid of recipes on the left). The game draws that grid's
entries as plain item icons, not as item slots (GreeneyeDS' RE in find-enshrouded, MIT), so `Mark`, `MarkWhen`, `Hovered`
and `OnClick` never see a recipe entry. Marking recipe entries would need a new hook on the game's icon drawing, proven on
each client build and checked in a real client, so it is not part of this release. For now, use `Ui.Crafting.Current.Recipe`
(the selected recipe) with `Ui.Crafting.AddPanel` beside the screen, or `Ui.Crafting.AddTab` / `AddSubcategory` for a
group of recipes of your own.

### Panels beside the backpack and chest screens, and the chest's entity (0.2.0-dev.30)

A mod can dock a Kiln panel (Kiln.Ui's own widgets, the player's look, KilnText) beside the game's backpack screen and a
storage chest's screen while they are open, and learns which of them is open with the chest's entity. Sample:
`mods/samples/SlotMarks` (a "Count this chest" button its server half answers). The quick path to a "Salvage" button
next to a chest.

```csharp
using var panel = Ui.Inventory.AddPanel("Auto Loot", (ui, screen) =>
{
    if (screen.Container.Value == 0) { ui.TextDisabled("..."); return; }   // the game names the chest a frame later
    if (ui.Button("Salvage marked")) channel.SendToServer(new SalvageRequest(screen.Container.Value));
}, new InventoryPanelOptions { Screens = InventoryScreens.Chest, Width = 240 });

Ui.Inventory.ScreenChanged += (before, now) => Log.Info($"{before?.Kind} -> {now?.Kind} {now?.Container}");
InventoryScreen? open = Ui.Inventory.Screen;           // Backpack or Chest, with Hud and Container; null: neither
EntityId target = Ui.Screens.Current.Target;           // the same entity on any chest-style screen (chests, factories)
```

| Member | What | Row |
|---|---|---|
| `AddPanel(title, draw, options)` | a panel drawn every overlay frame (render thread) while a screen of `options.Screens` (Backpack, Chest, All) is open and `When` says so, docked beside the slots the game drew: `Side` Right (default; to their left when there is no room), Left, Below; level with the chest's slots on a chest screen. `Width`, `Style`, `Theme`, `Interactive` (its buttons take the mouse while it is over the panel) as for crafting panels. Dispose to remove | `ui.inventory.panels` |
| `Screen` | the open `InventoryScreen(Kind, Hud, Container)` or null (any thread) | `ui.screens` |
| `ScreenChanged` | `(before, now)` on the game's UI thread after the frame in which a backpack or chest screen opened, closed or changed (another chest; the chest's entity named a frame late). `InventoryScreenChangedEvent` on the event bus for the tick thread | `ui.screens` |
| `GameScreen.Target` | the entity a chest-style screen is about: a storage chest's (StorageChest, CommerceProductChest) or a production station's (FactoryCrafting) | `ui.screens` |

**Which screens.** Backpack: the backpack screen, or the in-game menu while it draws the player's slots (not its crafting
tab, map or journal). That includes the menu's Character tab when the menu was opened on another one: a left or right
panel then stands beside the game's whole Character page (left of it, on a wide screen right of its stats box), so it does
not cover the page's buttons and numbers, and under Kiln's extra-equipment panel where the strip holds only one (with the
Full-screen Equipment Manager on, clear of its boxes for modded slots). Chest: a storage chest (HUD StorageChest) and the commerce-product chest that uses the same screen.
Not: stations and factories (use `Ui.Crafting.AddPanel` with `AtFactories`), loot chests, the play view, any other screen.

**The chest's entity.** `InventoryScreen.Container` is the entity the game's chest screen reads the other inventory from
(play data `+0x2c50` on client 26430625; `docs/re/game-ui.md`). For a chest the server sent, that is the server's id of
it, so your server half can find it: `Items.Read(chest)` for its contents, `World.Position(chest)` for where it is. Check
there that it is a container (not a player: `Players.IsPlayer`), near the sender, and one they may use, before acting. A
panel click is a wish, never authority. `EntityId.None` for the frame or two before the game names it; `ScreenChanged`
fires again when it does.

**Fail closed.** The panel is drawn only when Kiln knows where the game drew the slots this frame (the slot frame of
`ui.slots.inspect` is this session's, at most 250 ms old, of the same screen, with a usable viewport). On an unknown screen,
an unmeasured build, an older kiln-core (no `screen_view`) or a frame Kiln cannot read, there is no panel and the game's
screen is as without Kiln. Placement uses the same pixel mapping as marks: game test pending (client checks
`ui-hooks.c5` to `ui-hooks.c7`).

**C (native plugins).** `kiln.ui.inventory` v2 appends `screen_view(owner, target_w, target_h, &view)` (size-guarded at byte
40; the table is 48 bytes): `KilnUiScreenView` with `kind` (`KUI_VIEW_BACKPACK`, `KUI_VIEW_CHEST`), `hud_screen`,
`container`, the local player, `KUI_VIEW_HOLDER_MATCH` (a drawn slot's holder is the container), and the rectangles of all
drawn slots, the player's and the container's in the target's pixels. kiln.ui's `screen_target` now also answers on the
two chest screens (before 0.2.0-dev.30: factories only).

**Not in this version:** a button inside the game's chest screen where Enlarge sits (drawn by the game's own button
renderer), the game's own slot colours (marks are drawn over the slot), the gamepad's focused slot.

### Native Backpack scrolling (kiln#206)

When a mod increases backpack capacities (for example through `OnBoot` resource patches to `InventorySetup.genericSlotCount`
and `InventorySetup.availableSlotCount`), stock Kiln automatically keeps the native Backpack tab usable on builds where
feature `ui.backpack_scroll` resolves (contributed by sdfox945; `native/services/ui/backpack_scroll.{h,cpp}`,
`sigdb/symbols/client.d/backpack-scroll.json`):

- **Full slot counts (>128).** The client's local inventory model holds two 128-entry inline vectors (generic slot indices and
  item views) and the Backpack tab collects filtered views into a third 128-entry stack vector, all without an allocator.
  Kiln equips those fresh inline vectors with a bounded tagged allocator (capped at 512 items) through the game's own
  allocator vtable so the game's resize and frame-teardown paths grow and free them naturally while preserving native slot
  identities, tooltips, focus and item transfers. Vanilla inventories (<=128) stay inline and never allocate.
- **Bounded scroll viewport.** The Backpack builder draws its slot grid in a single call before separately drawing the two
  action bars. When the grid's row height exceeds the space left above the action bars, Kiln wraps only that grid draw in
  the game's own scroll view with a fixed viewport height (`ui/BackpackNodeFixedHeight`). Mouse wheel, scrollbar thumb and
  controller/keyboard focus-follow stay native, while content drag and input consumption are turned off so native item
  drag-and-drop works normally. Backpacks that fit, as well as the action-bar groups themselves, are left unwrapped.
- **Switch and crash guard.** Enabled by default; switch off with `"ui": {"backpackScroll": false}` in `kiln.json` or
  `KILN_BACKPACK_SCROLL=0` (`KILN_BACKPACK_SCROLL=1` wins over `kiln.json`; [client.md](client.md)). Guarded by the same
  48-frame trial crash guard as the scrolling pause menu (`kiln/state/backpack-scroll.trying`, `backpack-scroll.off`,
  `backpack-scroll.gave-up`): cleared once 48 wrapped frames pass, 8 UI frames after closing the backpack, on orderly world
  stop, or on normal exit; a start that finds a leftover `.trying` moves it to `.off` for that Kiln version and game build.
  Capability row: `ui.backpack_scroll`.
- **Chests with an expanded backpack (kiln#258, 0.2.0-dev.32.37; based on sdfox945's prototype).** In a transfer window
  (storage chest, trader, crafting station) whose backpack pane holds more than 128 slots, the cells outside the visible
  part of the pane draw as the game's own empty, sized placeholders (the cell you have selected always stays a full slot),
  so a 152-slot backpack beside a 128-slot chest keeps the split dialog and every cell clickable. With a controller, in a
  storage chest the right stick scrolls only the pane that has the selector; at a trader or crafting station it no longer
  scrolls the backpack while the selector is in the other pane (that pane is not routed by Kiln, so with the selector in
  the backpack it may still scroll too, as before). Feature `ui.backpack_chest_viewport` (capability row of the same
  name); off on a build where it does not resolve, and with backpack scrolling off. A storage pane past the same limit
  (a modded chest far above 128 slots) is not covered.
- **Sorting an expanded backpack (kiln#258).** The game's own sort (G) of an inventory past 128 slots works. The game's
  sort reads at most 32 inventory links in all (a backpack's rows of 8 plus 5 more of the player's, as measured), so a
  backpack up to 216 slots (27 rows) sorts whole; past that the game's own input list is full and the rows past it are
  not sorted (not tested in a game). kiln.items gives the sort's work vectors its bounded allocator (`items.sort_workspace_growth`,
  `native/services/items/sort_workspace.cpp`; `KILN_SORT_GROWTH=0` turns it off). Vanilla inventories never allocate. On
  the server, or the host of a co-op game.

## The HUD's ammunition and spell lists (0.2.0-dev.30.6)

`Ui.AmmoList` (client only; since 0.2.0-dev.30.6, mod API 0.2.15; GitHub issue 127, thanks Fuzen777) lets a mod add rows
to the list a bow's arrows or a staff's spells are picked from, or put its rows in place of the game's: a quiver mod shows
the arrows its server keeps for the player, a spell-book mod the spells it grants. Native: `kiln.ui.ammo`
(`native/core/abi/services/kiln_ui_ammo.h`, served by kiln-tools); capability rows `ui.ammo.list` (`Provide`) and
`ui.ammo.pick` (`Picked`).

```csharp
// after the game's rows: the arrows the server keeps in this player's quiver (the mod's own data)
using var quiver = Ui.AmmoList.Provide(AmmoListKind.Arrow, ctx =>
    myQuiver.Select(q => new AmmoListRow(q.Item, q.Count)).ToList());
myQuiverChanged += () => quiver.Refresh();             // Kiln cannot see the mod's own data change: ask again

// the player (or the game's automatic selection) picked a quiver row the backpack does not hold: the game did nothing
Ui.AmmoList.Picked += pick => SendToMyServer(pick.Item); // the server half checks it, then swaps the stack in

// in place of the game's spells, for both lists at once (one call per list; ctx.Kind says which)
Ui.AmmoList.Provide(AmmoListKind.Arrow | AmmoListKind.Spell, ctx => MyRows(ctx.Kind, ctx.Held, ctx.GameRows),
    new AmmoListOptions { Mode = AmmoListMode.Replace });
```

- **When the rows are asked for.** The provider runs as your mod on the game's UI thread, never inside the game's own
  code: once when the list is first built, then whenever its `AmmoListContext` changes (the held weapon `Held`, the
  game's own rows or counts `GameRows`, as the game last built them, the session) or `Refresh()` is called. Kiln copies the rows and hands the game an
  immutable snapshot, so the HUD may show the previous context's rows for one frame. Keep it a lookup.
- **Order and composition.** Rows show in the order returned. All providers of a list are composed in registration
  order; the first row of an item wins, item 0 is left out, a negative count shows as 0. A list holds 64 rows in all:
  in `Append` the mods' rows fit in what the game's rows leave (none when the game shows 64 itself); in `Replace` the
  mods have all 64. `ctx.Truncated` says Kiln cut rows at 64 (the game's own list was longer, so `GameRows` are its first
  64, or the list shown last was longer).
  `Append` (the default) shows the game's own row for an item the game already lists (with its real count) and none
  of yours in its place; since 0.2.0-dev.31.12 your row of that item is still published behind it, taking no room, so
  a pick of it reaches you once its stack has left the backpack (GitHub issue 145, below). `Replace` shows only
  the mods' rows, and one provider asking for it replaces the whole list. A provider that throws adds no rows that time;
  rows the game refuses (an item that is not an arrow, or not a spell, for that list) drop that provider's rows only.
  Both go to the mod's log.
- **Selection.** The game keeps its selection on the same item when the rows change.
- **A new build of the list in `Replace`.** When the game builds the list again (a pick swapped a stack, a shot used
  one), Kiln asks the providers at the next UI frame. Until it publishes their rows for the new build, a `Replace` list
  keeps showing the rows it showed last, with the selection on them, as if they were made for the new build, rather
  than the game's own rows and the game's selection (the equipped spell); picks of them are decided against the game's
  new rows, as below. Before 0.2.0-dev.31.21 the game's rows flashed for a frame or two in a hosted world, and on a
  dedicated server, where a swap comes back a round trip later, the cursor went back to the equipped spell (GitHub issue
  151, thanks Fuzen777). The rows stay up for at most a second; then the game's own rows show until the next
  publication, and `kiln.log` says so once (`ui.ammo: the spell list shows the game's own rows: ...`). Nothing stays
  over another weapon, player, client session or world, or once the list is cleared. An `Append` list shows the game's
  own rows in that frame, as before (its rows go in around the game's).
- **The cursor after a pick of your row.** Whenever its selection sync runs (`client_cycle_inventory_stock`, most
  frames), the game puts the cursor on the item it expects in the slot: its own pick while the server has not answered
  it, else the equipped arrow or spell. A pick Kiln takes for your row is not the game's own pick, so until your server
  half's swap reached the game the cursor went back to the equipped spell (the one before the pick) and then forward to
  the new one when the swap arrived: the picker moved, showed the previous spell for a moment, and came back. That took
  as long as the swap: about 60 to 140 ms in a hosted world in the reporter's measurements (longest in the first
  switches after a start), a network round trip more on a dedicated server. Since 0.2.0-dev.31.23 Kiln holds the
  cursor on your row from the pick until the game itself names that item (the swap arrived), the player picks a row
  that goes to the game, the list is cleared, the client session, world or player changes, or a second passes (a swap
  that never comes: then the equipped item shows, as before). This applies only while your rows are up, in either mode, and there is nothing
  to call (GitHub issue 151, thanks Fuzen777). When your new rows no longer list the item under the cursor, the list
  takes the game's own selection instead of none (with none, the HUD draws the index it drew last).
- **Picks.** A row whose item the game lists itself with stock (in `Replace` too) or the player carries is the game's
  own: it equips it as always. The row the game keeps at count 0 for a stack the player used up is not stock: since
  0.2.0-dev.30.7 a mod row of that item raises `Picked` unless the player carries it, in either mode (GitHub issue 131,
  thanks Fuzen777). The game's rows are the ones it built last: when the stack of an item your rows provide leaves the
  backpack before the game builds the list again (your server half just swapped it into storage), a pick of its row
  raises `Picked` too, rather than going to the game, which would find no stack and empty the slot. The same holds in
  the frame or two between the game's new build and Kiln's next publication of your rows, when the game's own rows
  show (`Append`) or your last rows stay up (`Replace`) (since 0.2.0-dev.31.10, GitHub issue 145, thanks Fuzen777). In `Append` (also
  `PlayerStorage.Client.ProvideAmmo`'s default) this holds since 0.2.0-dev.31.12 for a row of yours that the game's
  own row of the same item hid while the backpack held its stack: list the item while it is in the backpack too
  (a spellbook's equipped spell), and its pick after your swap reaches you. A row you list only once your own data
  shows the item again (your server's swap reached the game) is yours once the game has built its rows without the
  stack; a pick before that goes to the game, as before. With `"log_level": "debug"` in `kiln.json`, every
  pick of a provided row that goes to the game logs one line (at most 8 a second; in `Append` since 0.2.0-dev.31.12
  also a pick of your row behind the game's own), e.g. `ui.ammo: a pick of spell
  0x1a2b3c4d (a row a mod provided) went to the game: game row count 1 (list revision 221, built 16 ms, 0 client steps
  before the pick); backpack: holds it`. Any other mod row raises
  `Picked` for the mod that provided it (on the UI thread at the next UI frame; an earlier session's picks are dropped),
  and the game does nothing. `Picked` is a selection wish, not proof of a click: the game's own automatic selection (the
  weapon's current ammunition is not in a replaced list, so it selects the first or the kept row) raises it too. Kiln
  never moves an item; your server half validates the wish (the player owns the item, the weapon takes it) and ignores
  repeats.
- **The list shows again.** When the player cycles to a mod row or selects one directly, the HUD shows the list again
  for its usual time, as for the game's own rows (since 0.2.0-dev.31.12, GitHub issue 140, thanks Fuzen777). Nothing
  to call: Kiln does what the game does when the host answers its own selection, for the list the HUD shows (a spell
  row's pick while the bow's arrows show does not open the spell list), and the list hides again by itself. The game's
  automatic selection does not show it, as before. On a game build where Kiln cannot find this, picks work as before
  and `kiln.log` says once that mod rows do not show the list again.
- **Refusals.** `Provide` throws `KilnUnavailableException` when `ui.ammo.list` is off (a server, a game build Kiln has
  not measured, an older kiln-tools); subscribing to `Picked` throws it when `ui.ammo.pick` is off. `Ui.AmmoList.Available`
  and `PicksAvailable` ask first, `Capabilities.Why(Ui.AmmoList.ListCapability)` says why. Disposing the last provider of
  a list, or unloading the mod, shows the game's own list again.
- **A quiver from player storage.** Since 0.2.0-dev.30.7, a mod whose arrows or spells live in a Kiln player storage
  needs none of the above: `PlayerStorage.Client.ProvideAmmo(fullKey, AmmoKinds.Arrow | AmmoKinds.Spell)` provides the
  storage's rows from Kiln's client copy and its server half checks and equips a pick
  ([player storage](services/player-storage.md#the-client-copy-and-the-huds-ammunition-lists)).
- **Reading the list back.** Since 0.2.0-dev.33.23, `GameInput.Ammo` (Kiln.Ui) returns the list as the HUD shows it, your
  rows included, in its order: entry `[i]` is what `GameInputPlayer.SelectAmmo(i)` picks, and `play.SelectAmmoItem(item)`
  picks by item ([client game input](services/client-game-input.md)). It needs `ui.ammo.list` only.
- **Unit tests.** The test kit's `KilnHarness.AmmoList` plays the game's side (`Hold` a bow or staff with the game's
  rows, `SetGameRows`, `NewSession`, `KnownItems`), shows what the HUD would (`Shown`, `Provided`, `ModeOf`, `Selected`)
  and picks a row (`Pick`, raised at the next `Step`). Since 0.2.0-dev.33.23 `GameInput.Ammo` reads it too, and
  `Hold`, `Unhold` and `Select` also take an `AmmoKinds` (a building tool's materials, a fishing rod's bait).

### Tracing a pick of the list (testers)

Since 0.2.0-dev.31.23 `kiln.log` can follow each pick of an arrow or spell row through every step that touches the
cursor, frame by frame (GitHub issue 151). It is off by default. To turn it on, quit the game, open `kiln.json` in the
`kiln` folder next to the game's `enshrouded.exe`, add `"ammoTrace": true` to its `"ui"` section, save, and start the
game:

- **Windows:** `<Steam library>\steamapps\common\Enshrouded\kiln\kiln.json`, for example
  `C:\Program Files (x86)\Steam\steamapps\common\Enshrouded\kiln\kiln.json` (Steam: Enshrouded, Manage, Browse local
  files, then the `kiln` folder). Steam's launch options cannot set an environment variable on Windows, so use the file.
- **Linux (Steam with Proton):** the same file in the Linux Steam library, for example
  `~/.local/share/Steam/steamapps/common/Enshrouded/kiln/kiln.json`. Instead of the file you can put
  `KILN_AMMO_TRACE=1 %command%` in the game's launch options in Steam (Properties, General).

The section is at the top level of the file, not inside a `client` section. If the file has no `"ui"` section yet, add
one; a file with nothing else in it reads:

```json
{ "ui": { "ammoTrace": true } }
```

If it has one already (the launcher's Settings and Kiln's in-game Look write it), put the key inside it, for example
`"ui": { "look": "game", "ammoTrace": true }`, and keep everything else: a second `"ui"` section would replace the first.
The environment variable wins over kiln.json, and `KILN_AMMO_TRACE=0` turns the trace off. Kiln reads the switch once, at
the game's start, and `kiln/logs/kiln.log` confirms it near the top with `ui.ammo: the pick trace is on (...)`; without
that line the trace is off. The lines are info lines, so a `"log_level"` in kiln.json must stay `"info"` (the default),
`"debug"` or `"trace"`. Remove the key afterwards.

For 2 s after each pick, each step writes a line when what it saw changed. Every line has the list, the pick's number
(`#7`), the time since that pick, and the frame (how many times the HUD list has been drawn since the start):

```text
ui.ammo trace: spell #7 +0.0 ms frame 4031: pick 0x1a2b3c4d from a scroll (the game's cycle): the mod's (Picked; the game's equip kept back); cursor 0x1a2b3c4d index 3 of 9
ui.ammo trace: spell #7 +0.4 ms frame 4032: draw: index 3 of 9, 0x1a2b3c4d (the selection)
ui.ammo trace: spell #7 +16.6 ms frame 4032: sync: before 0x1a2b3c4d index 3 of 9; the game's 0x11111111 index 5 of 9; after 0x1a2b3c4d index 3 of 9 (Kiln held its pick of 16 ms ago)
ui.ammo trace: spell #7 +16.9 ms frame 4032: build: entry 0x1a2b3c4d index 3 of 9; the game's 0x11111111 index 0 of 6; exit 0x1a2b3c4d index 3 of 9; rows: the mods' of revision 40 kept over revision 41 (since 16 ms)
ui.ammo trace: spell #7 +17.0 ms frame 4032: final: before 0x1a2b3c4d index 3 of 9; the game's 0x11111111 index 5 of 9; after 0x1a2b3c4d index 3 of 9
ui.ammo trace: spell #7 +94.1 ms frame 4037: sync: before 0x1a2b3c4d index 3 of 9; the game's 0x1a2b3c4d index 3 of 9; after 0x1a2b3c4d index 3 of 9 (the game's choice is Kiln's pick: the hold ends)
```

A cursor is the item, its index (from 0) and the number of rows; `no selection (index n of m)` means the list's
selection-valid flag is off.

| Step | What it says |
|---|---|
| `pick` | The requested item; where the pick came from (`a scroll (the game's cycle)`, `a direct selection`, or `elsewhere in the game (not its scroll or direct selection)`: another input, or the game's own pick of the cursor's row); who took it: `the mod's (Picked ...)`, `the game's (its own equip)`, `the game's (no mod lists it)`, or `nobody's` (stale or unreadable rows); then the cursor after it. |
| `sync` | The game's selection sync: the cursor before it, the item the game chose, and the cursor after Kiln. `Kiln held its pick` means the game chose another item and Kiln put its pick back; `the hold ends` means the game chose Kiln's pick itself (the swap arrived). |
| `build` | One build of the list: the cursor at its `entry`; `the game's` own selection on its own rows after its build; the cursor at its `exit`; and which rows show: `the mods' (revision n)` (the current publication), `the mods' of revision p kept over revision n` (since 0.2.0-dev.31.21, at most 1 s), or `the game's own` with the reason. |
| `final` | The game's finalizer after the build: the cursor before it, the game's choice, then the cursor after Kiln. |
| `draw` | The HUD list's draw: the index it drew and that row's item; `(the selection)` or `(the remembered index: no selection)`. Without a valid selection the game draws the index it drew last, and Kiln reckons that index the same way. |

The first line where `draw` shows another item than the pick (and than the `sync` or `build` just before it) is where
the picture leaves the pick. At most 100 lines a second are written; when more wait, a line says how many were dropped.
On a game build where the HUD draw cannot be traced, `kiln.log` says so at the start and every frame number is 0.

## Outlines on entities in the world (0.2.0-dev.30.3)

`Ui.World.Outline(entity, options)` (client only, any thread) lights an entity's model with the game's own highlight:
a chest that just received items, the place of a searched item. Options: colour, pulse, priority, duration; the
returned `WorldOutline` reads its state and is disposed to end it. Two colours show at once, the game's highlight wins
unless the player's kiln.json says `"ui": {"outlines": "mods-first"}`, and there is no through-walls outline. Members,
states, limits and the C table: [render.md](render.md#outlines-since-020-dev303). Native: kiln.render v2
(`kiln_render.h`), capability `ui.world_outline`.

## Windows (immediate mode)
```csharp
var w = Ui.Window("My mod", ui =>
{
    ui.Text("hello");
    ui.Checkbox("Enabled", ref _enabled);
    ui.Slider("Range", ref _range, 1, 100);
    ui.InputText("Name", ref _name, 64);
    if (ui.Button("Apply")) Client.Post(() => Apply());   // act on the client world from the main thread
    if (ui.BeginTable("t", "Item", "Count")) { foreach (var i in _items) ui.Row(i.Name, i.Count.ToString()); ui.EndTable(); }
}, new UiWindowOptions { Width = 400, Height = 300, StartOpen = false });
w.Toggle();   // Show / Hide / Open = true; the X button closes it too
```
- `UiDraw` exposes:
  - text: `Text`, `Text(color, …)`, `TextWrapped`, `TextDisabled`, `Separator(text)`, `Tooltip`, and since 1.0
    [struck-through text](#struck-through-text-since-10);
  - widgets: `Button`, `SmallButton`, `Checkbox`, `Slider` (float/int), `InputText`, `Selectable`, `Progress`;
    `ItemClicked(UiMouseButton.Right)` right after any widget answers a right click on it (`Button` answers the left one).
    `InputText` / `InputMultiline` edit the whole value when its UTF-8 fits `maxBytes`; a value that does not fit (or
    holds a NUL) is shown cut and is never changed (`InputText` shows it read-only);
  - layout: `CollapsingHeader`, `TreeNode`/`TreePop`, `SameLine`, `Spacing`, `Id(...)` scopes, tables
    (`BeginTable`, `Row`, `NextRow`/`NextColumn`), tabs (`BeginTabBar`/`BeginTab`), `BeginChild`;
  - since 0.2.0-dev.31, mod API 0.2.17 (kiln.ui.blocks, what the richer
    [UI blocks](modding/ui-blocks.md#richer-windows-since-020-dev31) draw with): `BeginControlledTab(label, select)` (a
    tab code selects), `SetNextItemOpen(open)` (the next `TreeNode` opened or closed from code), `TextField(label, ref value, maxBytes, UiTextFieldFlags)` (`EnterReturns`, `ReadOnly`,
    `Multiline`), and `LastItemState` right after a widget (`Active`, `Edited`, `Deactivated`, `DeactivatedAfterEdit`: a
    field that lost the keyboard after an edit). `HasBlockWidgets` says whether this Kiln has them; without, they fall
    back to `BeginTab`, nothing, `InputText` and `None`;
  - since mod API 0.2.30 (Kiln 0.2.0-dev.31.33): `UiTextFieldFlags.Password`, a masked one-line field (a mask for each
    character, no copy or cut, no undo; not with `Multiline`: `ArgumentException`). Kiln zeroes its own text buffer after
    each masked draw, and kiln.ui leaves no copy of the text in Dear ImGui's state once the field lost the keyboard or was
    not drawn for a frame; the `ref string` is yours to drop. On a Kiln whose kiln-ui.dll cannot mask (an older one) the
    field is not drawn at all, never in clear (it shows a greyed note and returns false);
  - since Kiln 0.2.0-dev.33.17: `RepeatButton(label, width, height)`, a `Button` that answers true at the press and again
    while held, as a held key repeats (after the key repeat's delay, then at its rate), with the mouse, Space or A / Cross
    (Enter presses it once): a - / + stepper that keeps stepping (`if (ui.RepeatButton("+##count", 30, 0)) count++;`); on an older Kiln
    it is `Button`. `ItemActive` right after any widget: it is in use (a button held, a slider dragged, a field typed in),
    for a hold behaviour of your own; false on a Kiln without kiln.ui.blocks;
  - free drawing: `DrawText`, `DrawRect`, `MeasureText`;
  - a colour picker (since 0.2.0-dev.32.35): `ColorPicker(id, ref color, swatches, size)`, a square and a hue bar to
    point at, and since 0.2.0-dev.33.42 a box for the colour's code (see [A colour picker](#a-colour-picker-since-020-dev3235) below);
  - the mouse (since 0.2.0-dev.30.3): `Pointer`, `ButtonHeld(UiMouseButton)`, `DragSource(kind, payload)` /
    `DropTarget(kind)` (see "The pointer, held buttons and drag and drop" below);
  - frame info: `Width`/`Height`/`Scale`/`DeltaSeconds`/`MenuOpen`/`Capturing`.
- **Interactive** windows (the default) take the mouse and keyboard while open: the game stops seeing input, the
  cursor is free, and ImGui draws it. `Interactive = false` gives a panel the player only looks at.
  Add `HudMouse = true` to [let the player click it in play](#one-key-for-hud-panels-since-10).
- Under Proton the mouse works fully wherever the game leaves the pointer free (main menu, pause menu). During play the game
  holds the pointer, and under XWayland that is a pointer lock: only relative motion arrives. A real mouse works there: Kiln moves
  its cursor from the motion (seen: 1014 moves and 10 clicks in a window opened by a key during play). An absolute
  pointer (a test driver) doesn't move anything through that lock; Kiln shows the system cursor for one message when capture
  starts, to end it. If a driver still gets nothing, open the screen from the pause menu.
- **One pointer while Kiln has the mouse** (since 0.2.0-dev.32.17). The cursor Kiln draws is where every press lands
  (`ImGui`'s `MousePos`, `UiDraw.Pointer`):
  - A button message carries its button only. Its own position (where the system cursor is) never moves the press.
  - Positions in the window's client coordinates (mouse moves, an absolute raw record, the Win32 backend's fallback)
    are scaled onto the swapchain Kiln draws in. Windows makes these differ with a "System" or "System (Enhanced)"
    high-DPI override (a 2560x1440 client area for a 3840x2160 picture at 150 %). Where they are the same (the
    usual case), nothing changes.
  - While Kiln's cursor is drawn, a `WM_MOUSELEAVE` (the system cursor left the window, for example onto a second
    monitor) and the backend's system-cursor fallback no longer move Kiln's pointer away from where it is drawn.
  - After a focus loss Kiln gives Dear ImGui its pointer back. Mouse input in the same batch as the loss waits one
    frame, whether the press came before or after the loss, because Dear ImGui drops that frame's mouse buttons.
    Without a focus loss, button messages are fed immediately; raw/message twins and fast double-clicks count once.
  - A left or right press that reached the game window only as a raw input record (no button message, as when the
    system cursor was outside the window) counts once, after 100 ms without its message.
  - On Windows the system arrow is hidden as soon as a capture starts. It is restored at capture end, focus loss,
    alt-tab, or Kiln's drawing shutdown/unload, without changing the game's `ShowCursor` counter or replacing a
    cursor the game has since set. Under Wine the arrow still shows for one message, which ends XWayland's pointer lock.
  - Kiln's drawn cursor follows the look's scale (1.5 on a 4K screen; before, Dear ImGui rounded it down to 1).
  - kiln.log says, per capture: the client area, the window's DPI awareness and DPI, and the swapchain
    (`ui: pointer space: ...`); the first 8 presses, with where each landed and the message's own position
    (`ui: press N while capturing: ...`); leave, focus and activation messages; and at the end the capture's moves,
    presses (as messages and as raw records), leaves and focus losses (`ui: this capture's mouse: ...`).
- Threads: the draw callback runs on the game's **render thread** every frame while the window is open. Keep it short.
  Read state the mod keeps (copies, snapshots). Act through `Client.Post` (client world) or `Context.Scheduler.Post`
  (server world, when hosting).
- `Width`, `Height` and `Position` place a window the first time it shows (ImGui's `FirstUseEver`); since
  0.2.0-dev.31.11 `MoveTo` / `Resize` move it later and `RememberPlacement` keeps where the player left it (a remembering
  window's options apply each time it appears while nothing is remembered, since 0.2.0-dev.33.14, so the player's Clear UI
  placement in its Kiln settings brings it back to them)
  ([Placing screens and windows](#placing-screens-and-windows-since-020-dev3111-mod-api-0220)).
- `Movable = false` and `Resizable = false` (since 0.2.0-dev.33.25) keep the player from dragging or resizing a window
  ([Windows the player cannot move or resize](#windows-the-player-cannot-move-or-resize-since-020-dev3325-mod-api-0272)).
- A window belongs to its mod and goes away when the mod unloads. A draw that throws 5 times closes the window.
- **The game's look** (since 0.2.0-dev.32.2): a window or screen of a mod built for mod API 0.2.35 or later, in the
  player's look, is drawn in the game's own frame (a solid surface, the ornamented gold frame, a title row with the mod's
  icon, or Kiln's mark (`UiWindowOptions.TitleMark`, since 0.2.0-dev.32.37), and a close button), its plain ImGui takes the game look's colours and font, `ui.Scale` follows the game's UI scale, and
  the world behind is blurred while it takes input (`UiWindowOptions.Backdrop` opts out). Windows of mods built for an
  older mod API keep their 0.2.0-dev.32.1 look. The guide, with the widget set: [modding/game-look-ui.md](modding/game-look-ui.md).

### Struck-through text (since 1.0)
```csharp
using (ui.Strikethrough()) ui.TextWrapped("Gather 20 wood for the smith");   // done: crossed out
ui.Text("Light the beacon");
```
Every line drawn inside gets a bar through the middle of its small letters, in the text's own colour (a shadow or outline
gets one too), wrapped lines too, in every font, size and game style: `Text`, `TextWrapped`, `TextDisabled`, `DrawText`,
`StyledText` and `UiKit.Text`, and on the HUD `using (draw.Strikethrough())` around `RenderDraw.Text` and `GameText`.
Widgets' own labels (buttons, checkboxes, tabs, window titles) are not struck: for a done task give the box a hidden label
and write the text beside it, `ui.Checkbox("##wood", ref done); ui.SameLine();` and then the struck `Text`. Measuring a
text gives the same size. Scopes nest;
one a callback leaves open ends with it. The chat's struck words are drawn the same way.

### Layout for full screens
For pages laid out like the game's own menus (the Kiln menu uses these). Sizes are pixels; multiply your own by `ui.Scale`.
```csharp
using (ui.FontSize(36)) ui.Text("Waypoints");                         // a title: 36 px at scale 1, the game's font kept
if (ui.BeginChild("list", 320 * ui.Scale, 0, UiChildFlags.NavFlattened))  // columns the d-pad can cross
{
    foreach (var w in _points)
    {
        if (ui.Selectable("##" + w.Id, w == _sel, 0, 48 * ui.Scale)) _sel = w;   // a tall row
        var it = ui.LastItem;                                          // its rectangle, hovered/focused/...
        ui.DrawText(UiLayer.Window, it.MinX + 12, it.MinY + 8, w.Name, Color.White, 18 * ui.Scale);
    }
}
ui.EndChild();
using (ui.PushColor(UiColorSlot.Text, Color.Yellow)) ui.TextWrapped("Hint");
if (ui.KeyPressed(UiKey.Tab, claim: true)) NextTab();                  // claim: ImGui's own focus does not move too
```
- `FontSize(px)` (scope), `BeginChild(id, w, h, UiChildFlags, UiWindowFlags)` (no border unless `Border`), `NextItemWidth`,
  `Cursor` (position, space left, window rectangle, font size) and `SetCursor(x, y)`, `LastItem`, `Selectable(label,
  selected, width, height, flags)`, `FocusKeyboardHere()` (type into the next text field), `DefaultFocus()`,
  `DrawRect` / `DrawText` on a `UiLayer` (the current window, behind or over everything), `MeasureText(text, size, wrap)`,
  `PushColor(UiColorSlot, color)` / `PushVar(UiStyleVar, x, y)` (scopes), `KeyPressed(UiKey, repeat, claim)`, `HeldMods`,
  `ScrollHere(ratio)`.
- **Popup Back (since 0.2.0-dev.32.14).** If Dear ImGui closes a non-modal popup with Esc or controller B in `NewFrame`,
  `KeyPressed(UiKey.Escape)` and `KeyPressed(UiKey.GamepadB)` return false for the rest of that frame, even with
  `claim: true`. This includes `Combo` lists and mods' own `BeginPopup` windows in the shared ImGui context: draw-time
  Back handlers leave that press to the popup. The lock expires next frame. `BeginPopupModal` is not automatically
  closed by ImGui; its own Back handler still receives the press. Merely clearing navigation focus does not consume Back.
  This changes draw queries only, not window-thread key subscribers or `UiScreenOptions.CloseOnEscape`: automatic screen
  closing still happens before drawing. A screen that handles its own Back stack should set `CloseOnEscape = false`
  and handle Back in its draw callback.
- `ui.HeldMods` is the `KeyMods` (Ctrl, Shift, Alt) Dear ImGui's io has this frame, from the game window's key messages,
  whether or not Kiln has the input; a focus loss (alt-tab) clears it, so a release lost to alt-tab never leaves Shift
  held. For a Shift+drag or Shift+wheel there is no need for a `KeyInput` listener of your own.
  `ui.WindowMovedByUser` / `ui.WindowResizedByUser` (since 0.2.0-dev.31.16, mod API 0.2.23) say the player drags or resizes the
  current window this frame ([docking](#docking-windows-since-020-dev3116-mod-api-0223)).
- `ui.HasLayout` is false on an older kiln.ui: each call then falls back to the older one or does nothing.

### The pointer, held buttons and drag and drop (since 0.2.0-dev.30.3)
GitHub issue 113 (thanks Fuzen777): a two-pane item screen with drag and drop between the panes, or a "hold the button on
a cell" action.
```csharp
// where the pointer is and what is held: enough for a drag of your own
if (ui.Pointer is { } p && ui.ButtonHeld(UiMouseButton.Left))
    ui.DrawRect(p.X - 3, p.Y - 3, p.X + 3, p.Y + 3, Color.White);

// Dear ImGui's drag and drop: a source after one widget, a target after another
foreach (var s in _backpack)
{
    ui.Selectable(s.Name + "##b" + s.Slot);
    ui.DragSource("stack", s.Slot.ToString(), s.Name);       // while dragged: "Iron Bar" by the pointer
}
ui.Selectable("Chest");
if (ui.DropTarget("stack") is { } slot) Client.Post(() => MoveToChest(int.Parse(slot)));   // once, on the release
```
| Member | What |
|---|---|
| `Pointer` | the pointer now, a `Vector2` in the overlay's pixels (`DrawRect`'s space, `SlotClick.Pointer`'s); null until the overlay has seen the cursor. Whole pixels |
| `ButtonHeld(button)` | the button is down now (pressed this frame or earlier, not released), wherever the pointer is. `ItemClicked` answers a press on a widget instead |
| `DragSource(kind, payload, preview)` | after a widget, every frame: the widget can be dragged; true on the frames it is. `payload` is text, at most 4096 bytes of UTF-8 (an id, a slot, JSON); `preview` is drawn by the pointer (null: nothing). Also after a widget without an id (text, an image) |
| `DropTarget(kind)` | after a widget, every frame: the payload's text on the frame a source of that kind is released over it, else null. A matching payload hovering it highlights the widget |

- **Kinds are your mod's own.** Kiln passes Dear ImGui a hash of your mod's id and the kind, so another mod's target named
  `"stack"` never gets your payload, nor you theirs. Any text works as a kind.
- What they read is Dear ImGui's io for this frame: the window's mouse messages Kiln saw, also while Kiln does not have
  the input (the game gets those presses too). In the play view the game recentres the cursor for mouse look, so the
  pointer means something only while a pointer is shown: a Kiln screen or window, the Kiln menu, or one of the game's
  menus. A drag works inside interactive Kiln windows (they have the mouse); a panel the player only looks at
  (`Interactive = false`) gets no presses.
- A drag ends on the release: over a target of its kind the target gets the payload, over anything else nothing happens.
  If the source stops being drawn while the button is held (a list that scrolled or changed), the drag goes on with the
  payload of the last frame it was drawn, and Dear ImGui draws "..." by the pointer instead of the preview.
- On a kiln.ui older than 0.2.0-dev.30.3: `Pointer` null, `ButtonHeld` false, `DragSource` false, `DropTarget` null.
- C: kiln.ui's `pointer`, `drag_source` and `drop_target` (a size-guarded tail at byte 1056, after `chat_search`;
  [services/ui.md](services/ui.md#the-pointer-and-drag-and-drop-020-dev303)).

### A colour picker (since 0.2.0-dev.32.35)
A picker the player points at: a square for saturation (left to right) and brightness (top to bottom), a bar beside it for
the hue, a box for the colour's code (since 0.2.0-dev.33.42), and an optional row of swatches under them.
```csharp
private Color _cloak = new(176, 32, 32);
private static readonly Color[] Dyes = [new(176, 32, 32), new(32, 96, 176), new(212, 175, 55), new(40, 40, 40)];

public override void OnLoad() => Ui.Window("Cloak colour", ui =>
{
    ui.Text("Cloak");
    if (ui.ColorPicker("cloak", ref _cloak, Dyes)) Client.Post(() => Preview(_cloak));   // true in the frames it changed
});
```
- `ColorPicker(id, ref color, swatches = default, size = 0)` returns true in the frames `color` changed. `id` is unique in
  its window and nothing of it is shown (draw your own `Text` above). `size` is the square's side in pixels; 0 is about
  ten text lines, fit to the space left.
- Press and drag in the square or the bar. A drag past their edges holds the edge. The swatches pick with one click, and
  are ordinary selectable widgets, so they work with a gamepad and the keyboard too.
- **Keyboard and gamepad (since the next release).** Move the focus to the square or the bar as to any widget (Tab, or the
  D-pad until it lands there; a gold ring shows where it is). On the square the arrow keys or the D-pad move the pick one
  step (a 32nd of the way, repeating while held): left and right for saturation, up and down for brightness. On the bar
  up and down move the hue. Left and right on the bar, and a press that cannot move the pick (it is at that edge), are
  not taken: the focus moves on, so the pad is never stuck in the square, and Tab leaves at any time. A, Enter or Space
  on the square or the bar do not move the pick (only a mouse press picks under the pointer). A mouse drag in
  progress wins over the keys. The D-pad needs the next release's kiln-ui.dll (`UiKey.GamepadDpadUp`, `Down`, `Left`,
  `Right`); on an older one only the keyboard moves the pick, and the swatches work as before.
- **The box for the colour's code (since 0.2.0-dev.33.42).** Every picker has it, with nothing to change in your mod. It shows the
  colour as `#1E90FF` and takes, typed or pasted, `#1E90FF`, `1E90FF`, `#19F` (short for `#1199FF`) and `30, 144, 255`,
  in capitals or not. A click into it marks the whole text, so a pasted code takes its place.
  - Six digits count at once. A short code or three numbers count when the player presses Enter or leaves the box.
  - A text that is no colour changes nothing: `ColorPicker` returns false and `color` stays. The box gets a red frame and
    a line under it that says how to write one, until the player corrects it or picks another colour. An emptied box goes
    back to the colour.
  - With a controller, A on the box opens the [letter board](modding/game-look-ui.md#the-letter-board) in the
    picker's place. It has no `#`, which the box does not need. Done takes the code, B leaves it as it was.
- `ColorPicker` never changes the alpha (`Color.A`); a swatch gives its red, green and blue, and so does the box.
- **`ColorPickerWithAlpha(id, ref color, swatches = default, size = 0)` (since 0.2.0-dev.33.42)** is the same picker for a colour that
  may be see-through: its box also shows and takes the alpha, as two more digits (`#1E90FF80`), one more in the short form
  (`#19F8`) or a fourth number (`30, 144, 255, 128`). A code without an alpha keeps the one the colour has, and so do the
  square, the bar and the swatches.
  ```csharp
  private Color _glow = new(30, 144, 255, 128);

  public override void OnLoad() => Ui.Window("Glow", ui =>
  {
      if (ui.ColorPickerWithAlpha("glow", ref _glow)) Log.Info($"The glow is {_glow} now");
  });
  ```
- Drawn with the same `id` every frame, it keeps the hue of a pick that ends on grey or black, which the colour alone no
  longer holds.
- On a kiln.ui without the layout calls (`HasLayout` false, an older Kiln) it draws a short greyed note and returns false.
- Drawing it costs a few hundred rectangles a frame (the square's cells and the bar's stripes): fine for a few pickers in
  a window.
- Recolouring equipment with it: [services/visuals.md](services/visuals.md#colours-since-020-dev3235).

## Looks and themes (0.2.0-dev.29.16)
Kiln's own UI (the Kiln menu with its Mods, Network, Keys and Overlay sections, the creative menu, the developer windows
and console, Item details, the guided checks, talent trees, block windows, crafting panels, HUD lines, toasts, the radial
wheel and the native fallback window) is drawn in **the player's look**. It is the game's look unless the player chose
another. Mods can give their own windows a theme, and can offer a theme the player may pick for all of Kiln's UI.

### Looks
| `UiStyle` | What it is |
|---|---|
| `Player` (new, the default of `Ui.Window`, `Ui.Screen` and crafting panels) | the look the player chose in Kiln's setting `ui.look` (below): the game's (default), translucent, Kiln's ember, or a theme a mod offers |
| `Game` | the game's look: its menu colours and its UI font, both read from the game's data at run time and never shipped |
| `Kiln` | Kiln's classic ember theme (branding/palette.json) |

- **The game's colours** come from the game's UI bundle (`keen::FbUiBundle`: `menu.tabLabelHighlightColor`,
  `tabLabelIdleColor`, `tileBackgroundColor`, `basicWidgetColor`, `tabHighlightColor`, `tileHighlightOutlineColor`,
  `textTabRowBgHighlightColor`, `globalColors.attentionColor`, `warningColor`, `checkmarkGreen`), whose field offsets come
  from the game's reflection (`kiln.types`) and whose bytes come from `kiln.assets`, on a worker thread the first time a
  look needs them (with the game's font; asked again a few times, 5 s apart, while the game has not listed them yet). Until they are read, and wherever they cannot be (no `kiln.types` or
  `kiln.assets`, a build whose bundle lacks a field, a dedicated server), the game look uses a **neutral dark stand-in**
  close to the game's (greys with a soft gold accent), never the ember red. kiln.log says which (`ui: the game's UI colours
  ...`). The same holds for the font: the system font until the game's is read.
- Each look is a **palette of roles** (`UiThemeRole`): `Text`, `TextMuted`, `WindowBackground`, `PanelBackground`,
  `FrameBackground`, `Border`, `Accent`, `Button`, `Header`, `Attention`, `Warning`, `Ok`. ImGui's colours are made from it
  by one recipe per base (the game's square tiles, Kiln's rounded ember), so a theme that changes `Accent` also changes
  check marks, slider grabs, the chosen tab's line and the focus outline. `ui.Palette` gives the colours of the look in use
  where it is asked (`ui.Palette.Accent`), so a mod's own drawing (`DrawRect`, `DrawText`) can match any look; Kiln's
  pages draw with it.

### The player's setting
In `kiln/kiln.json` (the launcher's **Settings**, "Kiln's in-game look"), and in game on Kiln's menu, **Settings > Kiln**
(before 0.2.0-dev.32.2: **Mods > Kiln settings > Look**), where a change shows at once and is written back to kiln.json half a second after the last change
(a value edit that keeps the file's comments and layout, on a worker). Kiln.Ui also reads the section again when the file
changes (checked every 2 seconds), so a change in the launcher shows while the game runs.
```jsonc
"ui": {
  "look": "game",       // game | translucent | kiln | theme
  "theme": "",          // with look "theme": "<mod id>:<theme>", a theme a mod offers (Kiln's menu lists them)
  "background": 0.55,   // the translucent look's window background opacity, 0.1 to 1
  "opacity": 1,         // Kiln's whole overlay, text included, 0.3 to 1
  "scale": 1,           // the overlay's size on top of the display's scale, 0.75 to 1.5
  "language": "auto",   // Kiln's own texts: auto (the game's text language) or a tag, "zh-CN" (Kiln's language, below)
  "text_scale": 1,      // since 0.2.0-dev.32.2: the game look's text size, 0.8, 1, 1.2 or 1.4 (Settings > Kiln > Text size)
  "sounds": true,       // since 0.2.0-dev.32.2: the game's menu sounds in Kiln's UI (Interface sounds)
  "reduced_motion": false, // since 0.2.0-dev.32.2: panels and notices change at once (Reduced motion)
  "glyphs": "auto",     // since 0.2.0-dev.32.2: controller glyphs, auto | xbox | playstation | switch (Controller glyphs)
  "equipment_manager": false, // since 1.0: mods' equipment slots on a page of their own (Full-screen Equipment Manager)
  "item_icons": {       // the item icon cache (since 0.2.0-dev.31; "Item icons" below)
    "max_icons": 512,   // icons held at once, 64 to 512
    "max_mib": 48       // their pixels in MiB (RGBA8 textures on the GPU), 8 to 128
  }
}
```
- `translucent` is the game's look with the windows' backgrounds (windows, title bars, panels, the Kiln menu's backdrop
  and the dimming behind screens) at `background`; pop-ups (drop-downs, tooltips) stay at least 85 % opaque.
- `opacity` is ImGui's global alpha for every Kiln window, and the alpha of `DrawRect` / `DrawText` in them, the HUD
  lines and toasts. kiln.render's drawing (`RenderFrameEvent`) is a mod's picture of the world: it is not changed.
- `scale` multiplies the UI scale every Kiln window and `ui.Scale` use (and so the stand-alone Kiln menu, which also stays
  within the display). The Kiln page inside the game's main menu keeps the game's own scale.
- With `look: "theme"` and no such theme offered (its mod is not loaded, or not yet), the game look is used; the setting
  stays, and the theme shows once its mod offers it.
- `equipment_manager` (**Settings > Kiln > Full-screen Equipment Manager**) opens the [extra equipment slots](modding/inventory.md#extra-equipment-slots)
  of mods on a full-screen page: with the **Equipment** button in the game's menu or in Kiln's, in play with F8 (change it
  on the **Keys** page), or with a click on the box the Character page then has for each slot. Off, the slots are in a
  panel on the Character page and F8 is free. It changes at once, without a restart. If something it needs is missing on a
  game build, Kiln says so in kiln.log and on the Capabilities page (`ui.equipment_manager`), and the Character page keeps
  the panel.
- Only the top-level `ui` section is read (not a `client` section). A missing section or key is the default above; a value
  out of range is clamped, an unknown `look` is `game` (kiln.log says so).

### Kiln's language (0.2.0-dev.29.16)
Kiln's own texts (every page, window, toast and message of Kiln above, and the Mods entry and footer line kiln-ui.dll adds to
the game's menus) come from `runtime/locales/<language>.json`, shipped as `<game>/kiln/locales/`, in the format of a mod's
locales. `ui.language` picks the language: `auto` follows the game's text language, a tag forces one; in game **Mods > Kiln
settings > Language**, under Look, changes it at once. For Chinese, Japanese and Korean the overlay loads the game's own font
of that language group (never shipped); Kiln's texts are English until it is loaded, and stay English if it cannot be.
Mods' own texts are theirs (`Mod.Text`, `UiText`) and follow the game's language. For translators and Kiln's developers:
[translating-game.md](translating-game.md).

**Following Kiln's language** (`KilnLanguage`, Kiln.Api, since 0.2.0-dev.29.19). A mod whose pages sit beside Kiln's and
should read in the same language (a settings panel in the Kiln menu's style, a shared core for several mods) asks Kiln
instead of the game:
```csharp
var lang = KilnLanguage.Current;           // "zh-cn", "en-us": ui.language's tag, or the game's while it is "auto"
var text = Context.Locale.GetIn(KilnLanguage.OverlayInEnglish ? "en" : lang, "panel.title");
KilnLanguage.Changed += () => Relabel();   // another language, the English fallback switched, or a reload
```
- `Current` is a lower-case tag; `Setting` is `ui.language` as set (`"auto"` or the tag). On a dedicated server both
  follow its game language (`"en-us"`).
- `OverlayInEnglish` is true while Kiln's overlay shows its texts in English because it cannot draw `Current`'s script
  yet (the game's Chinese, Japanese, Korean or Cyrillic font is loading, or could not be loaded). Text a mod draws in the
  overlay in that language shows as boxes meanwhile; follow Kiln and show English too.
- `Changed` runs on the thread that made the change (often the overlay's render thread, or the window thread for the
  in-game setting), after the new values are in place. Keep it short. A handler that throws is logged under its mod and
  does not stop the others; a mod's handlers are dropped when it unloads.

### The game look's window frame (since 0.2.0-dev.32.2)
A `Ui.Window` or `Ui.Screen` (not full-screen) in the game's look (`UiStyle.Player` while the player's look is the game's or
the translucent one, or `UiStyle.Game`; no `Theme`) wears the frame of the approved design: a solid reading surface, the
game's ornamented gold frame (read from the player's game; a hairline where it cannot be), and a title row with Kiln's mark,
the window's title in capitals and a close button (drawn by kiln.ui.chrome, `kiln_ui_chrome.h`). Plain ImGui drawn inside
takes the design's tokens (`UiGameLook.Tokens`): colours, paddings and the controls' text size (21 units), at the game
look's scale. `BackgroundAlpha` sets the surface's opacity. `UiStyle.Kiln` or your own `Theme` keep your window as you
draw it, without the frame.

- **Ui.Scale** is the scale of the look in effect where it is read: inside a game-look window the game's own UI scale (its
  pixels per unit at its 1920x1080 canvas and its UI-scale setting, times Kiln's size), elsewhere (your `Ui.Frame` drawing,
  other looks) the display's DPI scale as before. Size your windows' contents with it, not with a scale read outside.
- **The player's setting** "Match the game's UI scale" (Kiln's config `kiln/config/game-look-client.json`,
  `matchGameUiScale`, default on; Mods page > **Kiln settings**): off sizes the game look's windows by the display's DPI
  rule as before 0.2.0-dev.32.2. Since 0.2.0-dev.32.17 everything kiln.ui draws in such a window takes the window's one
  scale: the game-look widgets (`BeginGamePanel`, `ListRow`, `ActionButton`, the `Width` in `UiWidgetOptions`) and the
  styled text turn their UI units into pixels at the window's `ui.Scale`, so a panel sized `rect.Width / ui.Scale` fills
  its rectangle with the setting on or off at any Windows display scale (before, with it off, the widgets kept the game's
  scale and such a panel came out the game's scale ÷ the DPI scale times its size). With the setting on (the default)
  the window's scale is the game's and nothing changes. Outside a game-look window the widgets keep the game look's
  scale (`UiGameLook.Scale`).
- **A Windows display-scale change** (Settings > Display > Scale, or the game window moved to a monitor with another scale)
  reaches Kiln's looks at the next overlay frame since 0.2.0-dev.32.17: `ui.Scale` and every look's fonts and sizes follow
  without a restart (before, they kept the scale the game started with).
- **Mods made for an older mod API** (below 0.2.35: `kilnBuild.api`, else the lowest version `apiVersion` admits) keep the
  look they had in 0.2.0-dev.32.1 everywhere: their windows, screens, crafting and inventory panels, config pages and
  `ui.Look(UiStyle.Game)` get the classic game look at the DPI scale, without the frame, and their `ui.Scale` is the DPI
  scale. Toasts and HUD lines take the new look for every mod (below). Rebuilding a mod on a newer SDK moves it across that
  line with no change in its code: the analyzer rule [KILN150](modding/analyzers.md#kiln150) warns a `Ui.Window` or
  `Ui.Screen` that does not say `ClassicLook` in such a build.
- `UiWindowOptions.Backdrop = false` keeps the world sharp behind a window that takes input (The world behind,
  below).
- `UiWindowOptions.TitleMark` / `UiScreenOptions.TitleMark` (since 0.2.0-dev.32.37): the picture at the start of
  the frame's title row. Default `UiTitleMark.OwnerIcon`, the mod's own icon (Kiln's mark when it has none);
  `UiTitleMark.KilnMark` keeps Kiln's mark; `UiTitleMark.Of(image)` or a `UiImage` shows any image while it lives
  ([game-look-ui.md](modding/game-look-ui.md#the-title-rows-mark-since-020-dev3237)).
- **Keeping the classic look:** `UiWindowOptions.ClassicLook = true` / `UiScreenOptions.ClassicLook = true` draws
  the window or screen exactly as an older mod's: the classic game look at the DPI scale, ImGui's own title bar, no frame,
  `ui.Scale` the DPI scale, and `ui.Look(...)` inside classic too. Use it for a window laid out in fixed pixels times
  `ui.Scale` that should not grow with the game's UI scale and the larger text. A theme on the game's base
  (`UiThemeSpec { Base = UiStyle.Game }`) is drawn in the same classic recipe, at the DPI scale and without the frame, with
  your colour changes; `ClassicLook` is that look with no theme of yours.

### Mod themes
```csharp
var frost = Ui.Themes.Define("frost", new UiThemeSpec
{
    Name = UiText.Of(("en", "Frost"), ("de", "Frost")),   // in Kiln's Look list
    Base = UiStyle.Game,                                    // or UiStyle.Kiln: what it starts from
    Roles = { [UiThemeRole.Accent] = Color.FromRgba(0x7fd4ffff), [UiThemeRole.WindowBackground] = Color.FromRgba(0x0e141cff) },
    Colors = { [UiColorSlot.Border] = Color.FromRgba(0x7fd4ff66) },   // single colours, after the roles
    Background = 0.85f,                                     // the windows' background opacity (null: the base's)
    Rounding = 6,                                           // every corner, pixels at scale 1 (null: the base's)
    Vars = { [UiStyleVar.ItemSpacing] = new(10, 8) },       // spacings, pixels at scale 1
    Font = Ui.LoadFont("fonts/Frost.ttf"),                  // its windows' text (null: the base's font)
    OfferToPlayer = true,                                   // listed in Kiln's Look setting as "Frost (My mod)"
});
var w = Ui.Window("Frost tools", Draw, new UiWindowOptions { Theme = frost });
var s = Ui.Screen("Frost", Draw, new UiScreenOptions { Theme = frost });
Ui.Crafting.AddPanel("Frost", DrawPanel, new CraftingPanelOptions { Theme = frost });
using (ui.Theme(frost)) { /* windows begun here */ }
```
- **Scope.** A theme applies only where its mod puts it: the mod's own windows, screens and crafting panels (`Theme` in
  their options), and `ui.Theme(theme)` inside its own draw callbacks. After every mod callback Kiln takes off any look the
  callback left on, so a forgotten `Dispose` never reaches another mod's window or Kiln's. **No call sets the player's
  look**: `OfferToPlayer` only lists the theme; the player picks it (Kiln's menu or kiln.json `ui.look: "theme"`,
  `ui.theme: "<mod id>:<name>"`). Kiln's own UI always uses `UiStyle.Player`.
- `Ui.Themes.Define(name, spec)`: `name` is 1-64 of `a-z 0-9 . _ -`; the theme's `Id` is `<mod id>:<name>`. Defining the
  same name again from the same mod changes the theme in place (the same `UiTheme`; windows using it follow). Owned by the
  calling mod: gone when it unloads (a window using it falls back to the player's look; a player who picked it sees the game
  look until it is offered again). `UiTheme.Dispose()` removes it earlier. Any thread. On a dedicated server, or with
  drawing off, `Define` returns a theme that draws nothing and is never offered. A theme defined from a mod's own thread, a
  timer or the rest of an `await` had the id `kiln:<name>` before 1.0; a player who picked it by that id still gets it.
- `Ui.Themes.Offered`: the themes mods offer to the player now. `Ui.Themes.Player`: the player's setting (read only).
- Roles take colours without alpha (the alpha is ignored; `Background` is the windows' opacity). `Colors` are
  `UiColorSlot`s with alpha, set after the roles. `UiColorSlot` gains `TitleBg`, `TitleBgActive`, `PopupBg`, `Tab`,
  `TabHovered`, `TabSelected`, `TableHeaderBg`, `TextSelectedBg` (also for `ui.PushColor`).
- The player's `opacity` and `scale` apply to themed windows too: they are the player's.

### Fonts
`Ui.LoadFont(byte[] ttf)` / `Ui.LoadFont(path)` (relative to the mod's folder) loads a TrueType or OpenType font (TTF or
OTF, CFF outlines too) for the mod's own windows: a theme's `Font`, or `using (ui.ModFont(font)) { ... }` around some text.
`UiFontFile` is owned by the calling mod (freed when it unloads, or by `Dispose`). It is added to the overlay's font atlas
at the next frame; until then text keeps the current font.
- **Budget** (`native/services/ui/font_budget.h`): every font shares ImGui's one font atlas, whose glyphs are made on
  demand at the sizes drawn, so a font takes **no** overlay image (the 960-image budget is untouched; the atlas's own
  textures are in ImGui's reserve of 64 descriptor sets). Kiln lets **8** mod fonts exist at once, at most **8 MiB** each and
  **24 MiB** together (the bytes stay in memory while the font lives); past that `LoadFont` returns null (kiln.log says
  why). A file that is not a TrueType/OpenType font (its first four bytes) is refused.
- The game's own font stays the game look's; `UiFont.Game` / `UiFont.GameBold` still pick it in any look.

### C (native plugins)
Appended after `image_state` (the version stays 7; check `header.size` through the member and its pointer):
`theme_create(owner, &KilnUiThemeDef, &handle)`, `theme_free(handle)`, `push_theme(handle)` (inside a frame; popped by
`pop_style`), `set_look(&KilnUiLook)` (Kiln.Ui only, from the player's setting: a native plugin's call is refused with
`KILN_ERR_UNAVAILABLE`), `look_info(&KilnUiLookInfo)` (the player's look and the palette in use), `font_load(owner, data,
len)`, `font_free(font)`, `push_font_handle(font)` (popped by `pop_font`); `push_style(KILN_UI_STYLE_PLAYER)`; roles
`KILN_UI_ROLE_*`; looks `KILN_UI_LOOK_*`. Details: [services/ui.md](services/ui.md#looks-themes-and-fonts-020-dev2916).

## Item icons and names
The game's own icon of an item, in any Kiln window, screen or crafting panel (since 0.2.0-dev.29.15), and its name in the
player's language:
```csharp
ui.ItemIcon(item, 48 * ui.Scale);                                   // the icon, 48 pixels square (0: 64 x Scale)
ui.SameLine();
ui.Text(Items.DisplayName(item) ?? "?");                            // "Holzscheite" in a German game (Kiln.Items)
var img = Ui.ItemImage(item);                                       // an image object: Image, ImageButton, RenderDraw.Image
if (img != null && ui.ImageButton("pick", img, 40 * ui.Scale, 40 * ui.Scale)) Pick(item);
```
- **What is drawn**: the picture the game's inventory and crafting menus show for the item. A game item's icon is the
  `keen::UiTextureResource` under the item's own GUID (every one of the game's 4,268 items has one: BC7, mostly 256x256 with 9
  mip levels). A new item of kiln.content shows its own PNG icon once the game shows it, its base item's (or its `icon`
  item's) before, as the game's own menus do. A retexture of an icon (assets.json) shows too. An id that is no item, and an
  icon that is still loading, draw a neutral placeholder of the same size: the layout never jumps.
- **Read at run time** from the game's resources (kiln.assets' `texture_rgba` reads that texture's pixels and decodes one
  mip level to RGBA; kiln.ui uploads it as an overlay image). Kiln ships no game art and writes the pixels nowhere.
- **Cost**: nothing until a mod draws an icon. The first draw of an item at a size loads it on a worker thread (most take
  well under a millisecond; the first frames show the placeholder). Kiln keeps the level that fits the size drawn (32, 64,
  128 or 256 pixels; a picture with no level that size, such as a mod's one-level PNG icon, is scaled down to it), by default
  at most 512 icons and 48 MiB (since 0.2.0-dev.31; 256 and 24 MiB before): past that the icons not drawn for a second are
  dropped first and read again when drawn; while every icon in the cache is drawn now, a new one waits on the placeholder
  without being read. The player sets the limits in kiln.json, `"ui": {"item_icons": {"max_icons": 64..512, "max_mib":
  8..128}}` (read again while the game runs). The MiB are the icons' pixels, which is what their textures take on the GPU (one
  level, RGBA8, a 64-pixel icon 16 KiB, a 256-pixel one 256 KiB): not the overlay's whole memory, and no frame-time budget.
  kiln.ui lets 960 overlay images exist at once: the icons, the placeholder and up to 128 icons freed in the last quarter
  second (kiln.ui destroys a freed texture at its next frame) stay under 641, so at least 319 are left for mods' own
  pictures (`Ui.LoadImage`) at any setting; while 128 were freed in the last quarter second, a new icon waits a moment rather
  than push another out. Measured: a grid of 300 icons on screen at 64 pixels (or 40 trimmed) is held whole at the defaults
  (256 held only part of it); 40-pixel trimmed icons at a UI scale of 2 read the 256 level (256 KiB each), where 48 MiB holds
  192 of them: a mod with large trimmed grids at 4K may want `max_mib` 64 or more. An icon scrolled out of its window is
  neither read nor drawn; its `ImageButton` keeps the size it has when shown (the frame padding included, since 0.2.0-dev.31). An icon shows once the overlay has uploaded it (a frame or two; at most 8 new pictures a frame); one
  the overlay could not upload stays the placeholder and is read again later. Whatever fails is tried again later, less often
  each time. A new client world (another server) drops them all. `Ui.ItemImage` returns one shared object per item: keep it
  or ask each frame; its `Dispose` does nothing.
- **Sides**: a game client whose overlay draws. On a dedicated server, and with drawing off (`KILN_UI_OVERLAY=0`, the
  overlay's crash guard), `Ui.ItemImage` is null and `ItemIcon` draws nothing; `Ui.ItemIconsAvailable` says whether icons
  draw here. Works in the main menu, in a hosted world and on a client that joined another's world: the icons come from the
  player's own game data.
- **Names**: `Items.DisplayName(item)` is the item's name in the game's text language, read from the game's own texts (also on
  a joined client and in the main menu, where `Items.Get` has no catalog); a new item's definition gives its own (its
  `Texts` for the language, else `DisplayName`). The first call reads the game's texts in the background (a fraction of a
  second): until then, and on a dedicated server (whose data has no texts), it answers the English name Kiln ships. Stations
  and recipes: `Stations.WorkshopName`, `Stations.RecipeName` ([services/stations.md](services/stations.md)).
- **As the game shows it** (since 0.2.0-dev.32.1): a building tool's slot holds the shape or brush last picked with it (the
  Construction Hammer's slot holds e.g. "Single Terrain Block"), and the game draws and names the tool there. `ItemIcon`
  draws the item it is given; for an item as a slot holds it use `ui.ItemIconAsShown(item)`, `ui.ItemIconTrimmedAsShown(item,
  size)` or `Ui.ItemImageAsShown(item)` (any image draw), which draw `Items.ShownAs(item)`. `InventorySlot.DisplayName`
  names that item; `Items.DisplayName` and `ItemInfo.DisplayName` name the item itself (the shape), as catalogs and search
  do ([display-names.md](modding/display-names.md#the-item-the-game-shows)).
- Not square (a few lore items: 360x388): the picture keeps its shape inside the square.
- **Trimmed** (since 0.2.0-dev.29.16): the game's icons sit small in the middle of a wide transparent margin, so at 32-40
  pixels the art fills only part of the box. The `...Trimmed` calls draw only the art, as large as fits:
  ```csharp
  ui.ItemIconTrimmed(item, 40 * ui.Scale);                          // the art fills 40 pixels square, centred
  ui.ImageTrimmed(img, 40 * ui.Scale, 40 * ui.Scale);               // the same through Ui.ItemImage (or your own PNG)
  if (ui.ImageButtonTrimmed("pick", img, 40 * ui.Scale, 40 * ui.Scale)) Pick(item);
  draw.ImageTrimmed(img, x0, y0, x1, y1);                           // RenderDraw (HUD layer)
  ```
  The art's bounds (pixels with alpha 16 or more) are found once, when the icon is loaded; the art keeps its aspect ratio
  and is centred, and the box taken stays the size asked for (the layout is the same as untrimmed). A trimmed icon reads a
  sharper level, so the magnified art stays crisp: the first time twice the size drawn (40 pixels reads the 128 level), and
  once a level of that item was read (since 0.2.0-dev.31) the level at which its art's longer side has the pixels drawn: art
  that fills 3/4 of its icon drawn 40 pixels wide reads the 64 level (not a larger one), art that fills 1/4 reads the 256
  level (not a stretched 128). The placeholder
  fills the box. `ItemIcon`, `Image` and `ImageButton` draw exactly as before. (Own names, not overloads: a method group
  released in dev.26 gains no overload.)
- **Part of an image** (since 0.2.0-dev.29.16): `ui.ImagePart(img, width, height, u0, v0, u1, v1)` and
  `draw.ImagePart(img, x0, y0, x1, y1, u0, v0, u1, v1)` draw the rectangle (u0, v0)-(u1, v1) of the picture, in 0..1 across it
  (a sprite sheet's cell; u1 < u0 flips it).
- Not done: icons of buffs, skills or anything that is not an item; the item's rarity frame or count (draw them yourself);
  the icon of an item on a server (no pictures there).

### Client steps (0.2.0-dev.29.15; none of this has run in a real game yet)
Run headless already: on a dedicated-server lab (server 26430253) the same mod's server half passed 8 of 8 (`iconcheck: PASS
...`): no image and `ItemIconsAvailable` false there, `Items.DisplayName` from the shipped English names, a new item's name
from its definition, `Stations.WorkshopName(0x2546ae49)` = "Charcoal Kiln" and `RecipeName` from the server's own
registries, and empty answers for a base no one has. The decoders ran on the client's real Charcoal icon offline (its 128
level, the right picture). Everything drawn, the game's texts in a language and the factory screen need a game client.

With `mods/tests/item-icons-check` deployed (`dotnet build mods/tests/item-icons-check/ItemIconsCheck.csproj -t:KilnDeploy
-p:KilnModsDir=<game>/kiln/mods`), in a hosted world (lines `iconcheck:` in kiln.log):
1. F9 (or the pause menu's **Item icons check**): the window shows the icons of Wood Logs, Charcoal, the Bronze Sword, the
   Powder Ball, the Charcoal Kiln and a Wizard chest at 32, 64 and 128 pixels, as the inventory shows them (colours right,
   not blurred at 128, no black squares); the map piece keeps its tall shape; `Unknown 0xdeadbeef` is the grey placeholder;
   `New item (this mod)` shows the Wood Logs' icon. The first opening may show placeholders for a frame or two.
2. The names next to them are in the game's language (switch the game to German: `Holzscheite`; the new item:
   `Symbolprüfscheit`); kiln.log's `iconcheck: names (de-de): ...` agrees. Hover an icon: its tooltip names it.
3. Open a workbench: the **Icon check** panel shows `AtStation True, IsFactory False` and the Workbench's workshop.
4. Open the charcoal kiln (a production station): the panel shows (it never did before; it sets `AtFactories`), with `IsFactory True`, `Station`
   the kiln's entity (in the owner's base the server's id 12205; compare with `/stationcheck show` of stations-client-check),
   and `Workshop` 0x2546ae49 (the kiln's) or 0/another station's (record which: the field is not proven for factories).
5. Join a Kiln server as a client (or leave and host again): the icons and names still draw; the panel at a kiln still shows.

## The player's character in a window (since 0.2.0-dev.32.2)
A live picture of the local player's character, in their current gear and look, in any Kiln window or on the HUD layer:
```csharp
UiCharacterPreview? preview = null;
// in your window's callback:
if (preview == null && Capabilities.Is(Ui.CharacterPreviewCapability)) preview = Ui.CreateCharacterPreview(256, 384);
if (preview != null) ui.CharacterPreview(preview);       // its requested size times ui.Scale; nothing until its first frame
// on the HUD layer: draw.CharacterPreview(preview, x0, y0, x1, y1);
// when the window closes:
preview?.Dispose();
preview = null;
```
- **Equipped villagers and NPCs** (since 0.2.0-dev.33.7) use the same drawing calls. Check
  `Ui.CharacterPreviewEntityCapability` and call `Ui.CreateEntityPreview(subject, width, height)`
  with the client entity id. NPCs with only a fixed body return `Unavailable`. Equipped characters wait for
  their gear. Despawn or id reuse ends the handle. See [model presentation](modding/model-presentation.md).
- **What is drawn**: Kiln runs its own copy of the game's character-preview renderer (the one behind the equipment and
  customization screens) inside the game's frame, with the selected character's gear and appearance and the
  full-body camera of the equipment screen. It renders into two pictures of the size you asked for (one per frame the GPU
  may still be working on), and Kiln's overlay draws the newest finished one straight from the GPU: no copy, no readback.
  No game menu opens, and the gameplay camera, input and the game's own preview are not touched.
- **The capability** `ui.character_preview` (`Capabilities.Is(Ui.CharacterPreviewCapability)`): available only on a
  measured client executable, with every required engine site qualified, once Kiln's
  overlay draws with Vulkan on the game's device; pending before the overlay's first frame. The measured builds are data:
  the sigdb definition of `ui.character_preview_backend` names each exe with the values measured there (its
  qualification, [sigport.md](sigport.md#measured-build-qualification)); a game update stays off until Kiln measured
  the new client. An unmeasured executable is refused even with the runtime's "any build" policy. Unavailable otherwise,
  and `Capabilities.Why` says why: an unmeasured executable, missing engine sites, a dedicated
  server, a hook that could not go in, the preview faulted earlier this session, or the overlay does not draw (its crash
  guard, frame generation presenting from its own queue, a lost device).
- **States** (`UiCharacterPreview.State`, with `UiCharacterPreview.Detail` saying why): `Waiting` until the first frame,
  while the character's scene and model load, after a resize (the old size is never stretched) and for a frame after the
  game's swapchain was recreated (a window resize); `Ready` while a picture is drawn; `Ended` when you disposed it or the
  session, world or local player changed (it never rebinds: create a new one); `Failed` when it cannot work this session;
  `Unavailable` for a missing backend or unsupported subject. Until the picture is `Ready` its place in the layout is
  kept.
- **Sizes and cost**: 1 to 4096 pixels each way; `UiCharacterPreview.Resize` keeps the object. No preview, no work at all.
  Each preview renders the character at most once a frame into its own pictures (two of its size, in the game's own format) and
  runs its own animation graph. Up to eight previews draw at once; more wait (`Detail` says so) until one is disposed.
  Create, resize, read and dispose on any thread; draw inside Kiln's UI and render callbacks only. Mod unload disposes a
  mod's previews.
- **Rotation** (since 0.2.0-dev.32.30): `UiCharacterPreview.Rotation` sets the character's yaw in radians (`0` is the
  default front-facing view; any finite float is accepted, NaN and infinity throw `ArgumentOutOfRangeException`). The next
  rendered frame uses the new angle without dropping `Ready`. On an older native runtime without `set_rotation`, setting
  it keeps the value in memory without failing. Any thread.
- **C** (native plugins): `kiln.preview` v2, [`native/core/abi/services/kiln_preview.h`](../../native/core/abi/services/kiln_preview.h):
  its `image` handle is a kiln.ui image for the existing image and kiln.render image calls; `status.installed` and kiln.caps'
  `ui.character_preview` row say whether it works here. `set_rotation(handle, radians)` and `create_entity(owner, subject, w, h, out)`
  are size-guarded v2 tail slots (check `header.size` through each slot before calling it).

### Not yet seen in a real game (0.2.0-dev.33.31)
**Before 0.2.0-dev.33.31 the preview never drew in a game** and stayed `Waiting`: Kiln's copy of the game's preview had a
3D scene without a size, and Kiln waited for loading work the game never waits for. The fix comes from the game's code;
nobody has seen its picture in a running game yet. If one stays `Waiting`, send the `kiln.preview: waiting gate=...` line
of `kiln.log`: `scene=` is its 3D scene's size, `scene_resource=` the scene it loaded, `recorder=` what the game's
recorder did (`not_reached`, `nothing_drawn`; `drawn` while the game still loads something; `ready` with nothing left). `format=` is the picture's pixel format.

The static checks cover 26430625 for local previews and 27054636, 27063612, 27093864, 27234833 and 27410447
for both preview sources. Host tests use a fake engine and GPU with the real preview code. Live rendering
remains unverified, including gear, dyes and hidden slots on a host and a joined client.
- **Framing and aspect**: the equipment screen's full-body camera at your size. A tall picture (2:3) should look like the
  equipment screen; a wide or square one may crop or leave space; the picture is not letterboxed.
- **Colour, alpha and format**: the picture's pixel format is the one the game picks for its own preview (often RGBA8, in
  HDR another); whether its colours, gamma and background transparency look right in Kiln's overlay.
- **Animation**: the character idles with the game's own animation graph for previews, not the gameplay pose. Reuse
  waits for both engine frames and the overlay's last read, and never overwrites the newest published picture. Skipped
  recording stages can therefore produce half-rate animation (or slower); its actual smoothness has not been measured.
- **Present thread**: if the game presents on another thread than the one that recorded the preview, the preview is not
  drawn: the required submit-before-sampling order is not proven there. Kiln logs why once; the capability can still be
  available because the Vulkan overlay itself initialized. That case has not been tested in a running game.
- **GPU cost**: up to one more character render per preview per frame, at the size asked for.
- **Next to the game's own screens**: the equipment and character customization screens keep their own preview; Kiln's
  is a separate instance. Both open together has not been seen.
- **Windows and Proton**: the same Vulkan path; seen on neither.
- **Frame generation and HDR**: with frame generation presenting from its own queue the overlay does not draw, so the
  capability says unavailable; HDR swapchains are untested.

## Radial wheel
A wheel in the middle of the screen: one or more entries, 8 per page. It is what EMF's `wheel_open` draws. From any thread:
```csharp
var wheel = Ui.OpenWheel(["Wolf", "Bear (level 3)", "Fox"],
    pick => Log.Info(pick < 0 ? "cancelled" : $"picked {pick}"),          // render thread, as your mod
    new UiWheelOptions { Title = "Pets", HoldKey = UiWheel.HoldShift });
int choice = await wheel!.Result;                                           // or await it: -1 = cancelled
```
- While it is open Kiln has the mouse and keyboard, as for an interactive window: the pointer picks the highlighted
  sector (nothing in the middle), the camera does not move, keys do not reach the game (releases do).
- A left click on the highlighted entry chooses it. Esc or a right click cancels. The mouse wheel turns the page.
- `HoldKey` (a generic key code: `UiWheel.HoldShift`, `HoldCtrl`, `HoldAlt`, or a letter): the player holds it while the
  wheel is open, and letting go chooses the highlighted entry (in the middle: cancels). A tap (let go within 300 ms with
  nothing highlighted) leaves the wheel open for a click. A key that is not held as the wheel opens counts as none, unless its
  press reaches the wheel just after (the caller saw the key first): a repeat of the key, or a new press within 300 ms
  of the opening, turns the hold on as long as the key was not let go in between.
  No mouse buttons, no left/right-specific codes (they throw `ArgumentException`).
- "Name (details)" shows the details on a second line. Long labels are shortened; the highlighted entry shows in full
  under the wheel.
- One wheel at a time, and not while the Kiln menu is open: `OpenWheel` returns null then (and on a dedicated server).
  `UiWheel.Close()` / `Dispose()` ends it without calling `pick`; a mod that unloads loses its wheel.
- `UiWheel.Result` resumes on the context that awaited it, so `await` from tick-thread code stays on the tick thread.
- Not done: gamepad steering. The pad is idle for the game while the wheel is open.

### Entries with entries of their own (since 1.0)

`Ui.OpenWheelTree` opens a wheel whose entries can hold entries of their own. Pointing at such an entry opens them as a
band outside its ring, centred on it; an entry of that band can open a third ring.

```
ring 1:  Pets | Orders | Dismiss all
ring 2 (pointing at Pets):  Wolf  Bear  Fox
ring 3 (pointing at Wolf):  Call  Dismiss
```

```csharp
UiWheelEntry[] entries =
[
    new() { Label = "Pets", Children = [new() { Label = "Wolf" }, new() { Label = "Bear (level 3)" }] },
    new() { Label = "Orders", Children = [new() { Label = "Attack" }, new() { Label = "Come back" }] },
    new() { Label = "Dismiss all" },
];
var wheel = Ui.OpenWheelTree(entries, pick => Log.Info(pick.DisplayName),   // "Pets / Wolf", or "Cancelled"
    new UiWheelOptions { Title = "Summons", HoldKey = 'G' });
```
- Everything said about `Ui.OpenWheel` above holds here too, except as follows.
- `onResult` gets a `UiWheelPick`: `Entry` is the entry the player chose (the object you passed in; null when cancelled),
  `Path` where it is (`[0, 1]`: the second child of the first entry), `DisplayName` the labels along the path.
  `wheel.Picked` is the same as a task. `wheel.Result` and `wheel.Entries` stay about the first ring: the index there
  of what the pick is under, and its labels.
- Only an entry without children can be picked. A click on one with children does nothing (its ring is open already),
  and letting go of the hold key on it leaves the wheel open for a click, as a tap does.
- An open ring stays open while the pointer is outside its parent's ring. It changes when the pointer is in that ring
  again and points at another entry.
- Esc or a right click closes the outermost open ring, and cancels when only the first ring is open. What the pointer is
  over then opens its own ring only after the pointer was on something else.
- Letting go of the hold key in the middle, or beside the entries of an outer ring, cancels.
- The mouse wheel turns the page of the ring the pointer is in (8 entries a page in every ring).
- At most `UiWheel.MaxRings` (3) rings. `Ui.OpenWheelTree` throws `ArgumentException` for an entry in a fourth ring, a null
  entry, label or `Children`, and names the entry's path. The rings are sized from the screen's height and the
  interface scale, so three of them fit a Steam Deck's 800 lines. At a large interface scale the letters grow but three
  rings have no room to, so long names are cut sooner (the full name stands under the wheel): use a third ring only
  where it helps.
- The entries are read once, as the wheel opens: changing your lists afterwards does not change the wheel.
- Entries without any children open on every Kiln that has the wheel. Entries with children need kiln.ui's
  `wheel_open_tree` (1.0): on an older kiln-ui.dll `Ui.OpenWheelTree` returns null for them.
- **The player's switch.** A player who wants one ring switches the outer rings off: the launcher's **Settings**,
  Kiln in the game, "Wheel rings" (`"ui": {"wheelRings": false}` in kiln.json; on by default; it needs no restart,
  and a wheel that is open stays as it is). The wheel then lists every entry without sub-entries in one ring, in the
  rings' order, 8 a page. A slice reads the nearest group and the entry ("Wolf (out): Dismiss"; a long group's name is
  shortened first), and the text under the wheel is the whole path ("Pets: Wolf (out): Dismiss"). Your code does not
  change: the pick is the same `UiWheelPick` with the same `Path`. `Ui.WheelRingsEnabled` says how the wheel shows now,
  for a mod that wants other labels or fewer entries in the one ring; reading it every frame is fine. It is false too where the wheel has no rings at all (an older
  kiln-ui.dll, a dedicated server).

## HUD and toasts
```csharp
Hud.Show("mymod.status", () => $"temp {_temp:F1}", HudAnchor.TopRight, Color.Orange);  // text computed per frame
var line = Hud.Show("mymod.msg", "static text");  line.Text = "changed";  line.Dispose();
Hud.Toast("Saved!", ToastKind.Success, seconds: 3);  // any thread
```
`Hud.Remove(id)` removes only your mod's own line with that id (since 1.0: another mod's and Kiln's own stay), and a late
call (your mod has unloaded) removes nothing. `line.Dispose()` and `Hud.Remove(line)` remove the line you hold.

**Only while playing** (since 0.2.0-dev.32.2): set `line.PlayHudOnly = true` and the line is left out while one of the
game's menus covers the world (map, inventory, crafting, chests, character, journal, skill tree, NPC dialog, pause and
settings, the main menu, loading and cinematic screens); in the text chat, on a screen Kiln does not know and while the
screen is not known it shows. By default a line shows over the menus too. `GameScreen.CoversWorld`
(`Ui.Screens.Current.CoversWorld`) is the same test for your own windows and `Ui.Frame` drawing.

`Ui.Frame += ui => …` runs every overlay frame. [`RenderFrameEvent`](render.md) draws pixels and world markers
under Kiln's windows and turns off a handler that is too slow. To let a separate editor move or resize a HUD
you draw yourself, [register a panel](#mod-hud-panels).

**In the game look** (since 0.2.0-dev.32.2, the player's look is the game's): toasts are the design's notices. A toast's first
line is its title, the lines after it its body (wrapped, cut after four lines), under the kind in words (Information,
Success, Warning, Error) with the game's icon for it, entering one after another with the game's notice sound. Every
anchor at the bottom (the default, `BottomRight`) goes to one stack at the left of the play view, the newest at its
bottom edge; `TopCenter` (a server notice) shows under the compass, `TopLeft` under the status bars and `TopRight` under
the minimap. By default, HUD lines use anchors that clear the game's own HUD (TopLeft under the status bars, TopRight under
the minimap, BottomCenter above the hotbar), and a stack ends before a HUD box it would grow into. A line can carry the
design's icon and bold value: `line.Icon = myImage; line.Value = "84 m";` draws "[icon] Cinderwatch · **84 m**"
(the icon 23 units square, as the image is; in another look the value follows the text as " · 84 m" and the icon is left
out). See [shared lines and saved layouts](#shared-lines-and-saved-layouts) for placement in each look.
Details: [modding/game-look-ui.md](modding/game-look-ui.md#toasts-server-notices-and-hud-lines).

Kiln's own toast: when a server refuses this client (Kiln.Network's REJECT), Kiln.Ui shows who refused and the mods it
named (else its reason; a mod that is installed but off after errors under its own line, with "restart the game") for 20 s, over the game's login error dialog that follows, and again for 30 s when the game is
back at its main menu (`ui: refusal shown` in kiln.log). Mods don't need to handle `Network.Rejected` for that.

## Key bindings
The game's chat field keeps Up/Down (no modifiers) while it has typing focus when the player has chat history on
([chat-history.md](chat-history.md)): key subscribers do not get those presses then.
```csharp
var b = KeyBindings.Register("mymod.toggle", "F8", () => w.Toggle(), "Toggle my window");
b.Help = UiText.Of(("en", "Double-tap during gameplay to reveal nearby objects for 14 seconds."),
                   ("de", "Im Spiel doppelt tippen, um Objekte 14 Sekunden lang anzuzeigen."));
b.Consume = false;
b.WhileCapturing = true;

// Two actions on one key: say when each of them works. The Keys page shows it beside the description.
var loop = KeyBindings.Register("airtime.loop", "MouseMiddle", Loop, "Loop or corkscrew");
loop.ContextLabel = UiText.Of(("en", "While gliding"), ("de", "Beim Gleiten"));
var copy = KeyBindings.Register("map.copy", "MouseMiddle", CopyCoordinates, "Copy coordinates at cursor");
copy.ContextLabel = "World map";

// Keep the same action IDs when migrating from Register. Do this once at registration.
var search = KeyBindings.RegisterSlots("map.search", "Shift+F",
    new Dictionary<string, string> { ["controller"] = "Pad:LS+X" }, SearchMap, "Search map");
var zoom = KeyBindings.RegisterSlots("map.zoom", "RightBracket",
    new Dictionary<string, string> {
        ["keyboard.num"] = "NumpadAdd", ["controller"] = "Pad:RS+Up"
    }, ZoomIn, "Minimap zoom");
var prompts = zoom.Assignments.Where(s => !s.Key.IsNone).Select(s => s.Key.ToString());

// One selector shared by the actions. Update find.Active when Find opens or closes.
var find = new KeyContext { Active = "outside" };
KeyBindings.Register("map.toggle", "Tab", ToggleMap).SetContext(find, "outside");
KeyBindings.Register("map.next", "Tab", NextResult).SetContext(find, "inside");

var target = new KeyContext();
var pin = KeyBindings.RegisterClickModifier("map.pin", "Ctrl", "Mark a pin (hold and click)");
var row = KeyBindings.RegisterClickModifier("map.filter", "Ctrl", "Isolate a region (hold and click)");
pin.SetContext(target, "pin");
row.SetContext(target, "row");

// In the mod's own left-click handler, after hit testing:
void OnLeftClick(bool overPin, bool overFilter)
{
    target.Active = overPin ? "pin" : overFilter ? "row" : null;
    if (pin.IsDown) TogglePin();
    if (row.IsDown) IsolateRegion();
}
```
**Migrating an action.** Replace its original `Register` call with `RegisterSlots` using the same ID, first
default and callback. Remove any startup `Rebind` calls used to seed defaults. The player can change each
shortcut independently on the same row. Select a cell, including **Unbound**, to capture a key. The inspector
shows that slot's default. **Reset to default** restores just that slot, including an empty slot with a new default.
The owner reset still covers all its actions. [Key binding blocks](modding/ui-blocks.md#key-bindings-keybindings)
use `additionalKeys` for the same defaults.

The first default occupies `keyboard` (including mouse inputs and `None`) or `controller` (a `Pad:` chord).
Supply the other primary by name. For more shortcuts choose permanent IDs starting with `keyboard.` or
`controller.`. IDs are case-sensitive and cannot contain whitespace or end with a period.
Use `None` for a selectable empty slot. Reordering the entries, changing
defaults or temporarily removing a slot preserves the player's preference by ID. Read `Assignments` again
when drawing prompts. Each snapshot lists the keyboard column then the controller column, primary first,
and includes empty slots. `RightBracket` is the ] key and `NumpadAdd` is NumPlus. A duplicate shortcut fires
the action once per physical press. Distinct keys can be held together.

**A second key (since 1.0).** Every action has two more slots, `keyboard.extra` and `controller.extra`, for a
second key the player sets on the Keys page (Esc and Mouse4 on one action, say). Players add it with **Add a second
key** (or **button**) in the page's side panel; your mod declares nothing. A window key has `keyboard.extra`
only; a click modifier and the chat log's key have neither. Both are `None` by default, and `Assignments` lists one
only while it holds a key, after all of the action's own slots (`keyboard.extra` first): no index of your own slots
ever moves, and `Assignments[^1]` is a second key once the player sets one. `RebindSlot(id, "keyboard.extra", "Mouse4")`
and `ResetSlot` work on them like on any slot. Either key fires the action, each with its own release; `IsDown`
stays true while either is held. A key on two actions shows as a clash on the Keys page, a second key too. An action
that declares `keyboard.extra` or `controller.extra` itself keeps it as its own slot, listed in its place.

**Contexts and clicks.** Values of a single `KeyContext` are mutually exclusive. Assign `find.Active = "inside"`
while Find is open, and `"outside"` on close. Null disables all its values. The Keys page warns both actions
about a global Tab binding even when only one can fire. Separate selectors, including ones with identical
labels, can overlap. Call `SetContext(null)` to return to global dispatch. Disabled bindings stay out of conflicts.
Since 1.0 the binding reads it back: `KeyBinding.Context` is the selector the last `SetContext` gave (the same
instance) and `KeyBinding.ContextValue` its value, both null when the binding has none. Any thread; they stay after
`Dispose`. The selector's own `Active` is a separate value: it says which value fires now.

A data pack's key can have a context too: [`"context": { "of": "game.screen", "is": "Map" }`](modding/ui-blocks.md#a-key-that-works-in-one-place-only-since-10)
(since 1.0). Kiln makes that `KeyContext`, one per value, and sets its `Active` each time the value changes; `Follows` is the name the
pack wrote in `of` (a config entry's in full: `config.<config id>/<path>`), and null for a context your mod made.

For `RegisterClickModifier`, the mod supplies the hit test and the left click. The player taps and releases
Ctrl, Shift or Alt alone to choose a modifier. The modifier reaches the game by default. Read `IsDown` in
the click handler after selecting the target, even when the player began holding the key over another target.
Clearing or changing the assignment stops the old modifier from qualifying for clicks immediately.
Left and right mouse buttons remain unavailable as bindings.

- **Inspector help (`KeyBinding.Help`)**: optional `UiText?` shown in the Keys page's Binding Inspector while the binding is
  selected (works for both `KeyBindings.Register` and `KeyBindings.RegisterWindowKey` without changing their signatures).
  The binding's `Description` remains the short list label and inspector heading. A plain string converts implicitly to
  `UiText`; per-language `UiText.Of(...)` follows the game's current text language with the standard `UiText` fallback
  order. Set `b.Help` again from any thread when settings change, or clear it with `null` / blank text to keep the
  existing inspector layout unchanged. Help wraps into the remaining space above device guidance, raw ID, conflicts and
  foot buttons, ellipsizes first when space is tight, omits itself when no room remains, and yields to keyboard and
  controller capture prompts.
- **When a shortcut works (`KeyBinding.ContextLabel`, since 1.0)**: optional short `UiText?`, "While gliding" or "World map".
  The Keys page shows it muted after the binding's `Description`, in the inspector, and where another action shares the key
  ("Shared with The Worst Map Mod: Copy coordinates at cursor (World map)"), and the page's search finds it: a term that is
  in a label leaves the actions with that label, and a term in a mod's name still leaves all that mod's actions. In a narrow
  row the description is cut first and the label takes at most half the room; where the label would keep only a few letters
  (a large Kiln size) it leaves the row, and the row's tip (pointer or focus) shows both whole. It is text for the player
  only: which binding fires, what counts as a conflict and `keybinds.json` don't read it, so it doesn't replace
  `SetContext`, and it works without one. Set it at any time and from any thread; an open page shows the change on its next
  frame, and reading `ContextLabel` gives back what was set. `null` or blank text shows none.
  A data pack sets it with `contextLabel` on its key binding ([ui-blocks.md](modding/ui-blocks.md#key-bindings-keybindings)).
- **What the player confirms**: a key pressed on the Keys page is saved only after a second step. The side panel shows the
  action, its old and its new key ("Change F9 to K?") and the actions that use the new key already, with **Cancel** and
  **Confirm**. Cancel has the focus, so Enter or A keeps the old key; Esc and B do too. The press that was captured never
  answers the question, also when it is Enter, Space or A and is held. The question goes, and the key stays, when the player
  selects another action or cell, leaves the page, filters the row away, or when the binding gets another key or is gone.
  The side panel's buttons stand from its foot up, so a press that changes them puts another button where the pressed one
  stood: Unbind where Cancel or **Cancel rebind** stood, Reset where Unbind stood, Unbind where Reset stood and Keep where
  the owner's Reset stood. While a cell listens, **Add a second key** (since 1.0) stands over **Cancel rebind** where the
  column has a free second key, so Cancel rebind and Unbind stay where they were; it ends the listening with the key
  unchanged and listens in the new cell, and **Cancel rebind** there goes back to the first. A captured press never
  presses it, and since a listening cell takes the keyboard's and a controller's presses, it is the pointer's button
  there. For half a second (real time, also at a low frame rate or while the game is paused) after a press on one of them,
  all but the raw ID's, the panel takes no click on a button that reaches into the pressed one's place, also when the
  buttons change size between the clicks (the compact ones at a large UI scale), so the second click of a double-click
  presses nothing (since 0.2.0-dev.33.24, pull request 378); a quick click on another of its buttons is a
  press of its own. Enter and a controller's A are not held (they press the
  focused button, and one that comes up has no focus), and neither are the rows' cells. The same key again asks nothing,
  and unbinding and the resets work as before. `KeyBindings.Rebind` and the other calls from code never ask. The section's
  plain Keys tab (without `kiln.ui.widgets`) asks too: the question stands under the action's name with Cancel and Confirm,
  apart from Reset and Unbind, and without the other actions of the new key. There too the captured press never answers,
  and clicking a key again, closing the menu, choosing another section or a new key from code drops the question.
- **What the player can filter**: two check boxes at the top of the Keys page, "Conflicts only" (the actions that share a key
  with another one, on the keyboard, the mouse or a controller) and "Non-default only" (the actions with a key that is not its
  default: a cleared default and a filled empty slot count, the default key chosen by hand does not). They work together with
  each other and with the search, keep the mods' headings, and last for the session. A conflict with a mod the search hides
  still counts. A cell whose key is not its default has a round gold mark in its corner; a conflict is the ember cell and the
  line "Shared with ...". With "Non-default only" on, a row leaves the list as soon as all its keys are the defaults again.
  The boxes stand beside the title, or under the search where the title leaves no room; where their words do not fit side by
  side there (the largest Kiln size with a large text scale, a long translation) they say "Conflicts" and "Changed", and where
  even those do not fit they stand one under the other. An action the page is asked to show (its route's `binding:<id>`)
  always shows: the search and the filters are cleared for it.
- Keys are written like `F8`, `Ctrl+K`, `Shift+Alt+F2`, `Insert`, `Numpad5`, `Backquote`, `None`.
- **Every key has a name** (0.2.0-dev.28): what the Keys page shows and keybinds.json stores always reads back at the next
  start. Besides the names above: `PrintScreen`, `LeftWin`, `ContextMenu`, `LeftShift` … `RightAlt`, the media and browser
  keys (`VolumeUp`, `MediaPlayPause`, …), the OEM keys (`Oem8`, `IntlBackslash`, `IntlRo`, `NumpadComma`, `OemClear`, …),
  and a modifier key by itself as the last word (`Ctrl`, `Shift+Alt`). A key with no name is `Key` and its decimal
  virtual-key code: `Key223`. `Key3` to `Key255` parse (`Key1` and `Key2` are the left and right buttons: refused). The
  whole table is `native/services/ui/key_names.h`; Kiln.Ui uses the same one. In 0.2.0-dev.27 a key with no name was saved
  as `Key223` and lost at the next start (GitHub issue 33); such a line now loads and fires on that key again.
- **A modifier key by itself fires** (0.2.0-dev.33.4): a binding on `Shift`, `Ctrl` or `Alt` takes either key of the pair, one
  on `LeftShift` … `RightAlt` only that key (Windows sends the same code for both; Kiln tells them apart by the scan code).
  The key's own modifier does not count: `LeftShift` fires although Shift is held while it goes down, and `Ctrl+LeftShift`
  wants Ctrl too. Before, such a binding never fired. For ordinary bindings the Keys page waits for the key that follows a modifier.
  Use `RegisterClickModifier` to allow a lone modifier on release.
- **Punctuation names are physical keys** (0.2.0-dev.28): `Backquote`, `Minus`, `Equals`, `LeftBracket`, `RightBracket`,
  `Backslash`, `Semicolon`, `Quote`, `Comma`, `Period`, `Slash`, `IntlBackslash` (the ISO key left of Z), `IntlRo` and
  `NumpadComma` name the key at that place of a US keyboard, on every layout. `Backquote` is the key left of 1 also on a
  UK layout (which gives it `VK_OEM_8`), a German one (`VK_OEM_5`) or a French one (`VK_OEM_7`); it no longer fires on
  the UK `'` key, which sends the US backquote's code. Kiln tells the place by the key's scan code (raw input and the
  window's key messages carry it, under Wine and Proton too); a key sent without one (an injected key) counts as the US
  virtual key. `KeyChord.VirtualKey` holds the US layout's code of the place (`0xC0` for `Backquote`).
  - Letters, digits and every other key stay virtual keys: `K` is the key that types K, wherever the layout puts it.
  - A punctuation key a layout puts somewhere else (AZERTY's `,` where US has M; Dvorak's punctuation on letter places;
    the Japanese Yen key) has no place of its own: it counts as its virtual key's US place too. The Keys page saves
    what it can find again: for such a key that is the US place of its code.
  - The Keys page saves a punctuation key by its place: pressing the key left of 1 on any layout saves `Backquote`.
  - The Kiln menu's key follows the same rule. `UiWheelOptions.HoldKey` and kiln.ui's `take_pressed_key` (C ABI) stay
    plain virtual-key codes.
- **The mouse** (0.2.0-dev.27): `Mouse4`, `Mouse5` (the side buttons), `MouseMiddle` (also `Mouse3`), `WheelUp`,
  `WheelDown`, `WheelLeft`, `WheelRight`, with Ctrl, Shift and Alt as for keys: `Ctrl+WheelUp`, `Shift+Mouse4`.
  - The wheel gives one press per notch (a high-resolution wheel's smaller steps add up to a notch; turning the other
    way starts a new one). A notch has no release: `OnRelease` never runs for it and `IsDown` stays false. The buttons
    are pressed, held and released like keys.
  - The left and right buttons cannot be bound: Kiln's screens need them. `KeyChord.Parse("Ctrl+LeftClick")` (and
    `Mouse1`, `Mouse2`, `RightClick`) throws a `FormatException` that says so; `TryParse` answers false.
  - A binding that takes a press keeps it from the game as for a key: `Ctrl+WheelUp` bound by a mod does not also zoom
    the game's camera, and the wheel without Ctrl still does. A press no binding takes reaches the game untouched. A
    high-resolution wheel's smaller steps are asked as they come (not presses) and kept like the notch they belong to.
    A raw record that also carries motion or another button's input reaches the game with only the taken press taken
    out (kiln.ui edits what the game's own `GetRawInputData` import reads); motion and the other buttons stay.
  - While a Kiln screen or the Kiln menu has the mouse, no mouse binding fires, `WhileCapturing` or not: the wheel
    scrolls the screen and the buttons are the screen's (a button's release still ends a hold that began in play). The
    Keys page still takes them as a binding's new key.
  - The wheel without Ctrl or Alt fires only during play or while a Kiln screen is open, like a key that types (the
    game's own screens scroll with it); `OnGameScreens = true` fires it everywhere. The buttons always fire.
  - `KeyChord.VirtualKey`: the buttons keep their Windows virtual keys (`0x04` middle, `0x05` Mouse4, `0x06` Mouse5); the
    wheel has none and uses `0x100` up, `0x101` down, `0x102` left, `0x103` right (above every key code,
    `KILN_UI_VK_WHEEL_*` in `kiln_ui.h`). keybinds.json stores the names, never the codes.
  - A Kiln older than 0.2.0-dev.27 does not know these names: there `KeyBindings.Register("x", "Ctrl+WheelUp", …)`
    throws. A mod that should still load there can test `KeyChord.TryParse("Ctrl+WheelUp", out _)` first. A keybinds.json
    line an older Kiln cannot read leaves that binding on its default and stays in the file.
  - The Kiln menu's own key can be a mouse button but not the wheel (it would close the menu as you scroll it).
  - The mouse needs the kiln-ui.dll of the same release (kiln.ui v7). Next to an older kiln-ui.dll, which only a hand-mixed
    install has, the names still parse and `Register` works, but mouse bindings never fire and the Keys page takes keys
    only; kiln.log says so once ("this kiln-ui.dll is older than Kiln.Ui").
- **A game controller** (0.2.0-dev.30.5, mod API 0.2.14, GitHub issue 119, thanks Fuzen777): `Pad:A`, `Pad:B`, `Pad:X`,
  `Pad:Y`, `Pad:LB`, `Pad:RB`, `Pad:LT`, `Pad:RT` (the triggers), `Pad:LS`, `Pad:RS` (a stick pressed: L3, R3),
  `Pad:Start`, `Pad:Back`, `Pad:Up`, `Pad:Down`, `Pad:Left`, `Pad:Right` (the d-pad), and combinations with the
  shoulders, triggers or stick clicks held, including `Pad:LB+A`, `Pad:LT+RS`, `Pad:LS+X` and `Pad:RS+Up`. `KeyBindings.Register("fav.mark", "Pad:LS", …)`
  works like a key; the player can put any binding on the pad on the Keys page.
  - Kiln reads the pad where the game does, every controller, at each poll of the game: XInput (an Xbox pad, or any pad
    Steam Input presents as one) and, since 1.0.0, the game's DirectInput reads of a
    [wired DualSense](services/windows-content-and-controller.md#a-wired-dualsenses-input-uipad_inputdinput). The poll
    decides consumption and queues binding callbacks for the main thread. The pad navigates a Kiln screen while it has the
    input. Set `OnGameScreens = true` to fire it on the game's own menus and screens too.
  - Kiln hooks the pad once the game has started (its first swapchain, else its first UI screen; since 0.2.0-dev.32.37),
    and never with the overlay's drawing off. A hook another loader or mod makes on XInput during Kiln's start (a Greeneye
    mod's) then lies under Kiln's, as with that loader on its own: the game's poll comes to Kiln first, and that mod's own
    reads of the pad are not the game's polls to Kiln. A hook a mod makes after the game's start goes over Kiln's (with
    Greeneye's own loader too), and Kiln cannot tell that mod's own reads from the game's polls it passes on (both come
    from the mod's code). kiln.log says what each XInput export held when Kiln hooked it, and the first poll through Kiln's
    hook (who called it, whether controller 0 answers connected, its first button).
  - A matching binding keeps the button from the game (`Consume`) until it is let go: the game reads it as not pressed (a
    trigger as not pulled). Held shoulders, triggers and stick clicks still reach the game unless separately consumed.
    For example, consuming `Pad:LS+X` hides X while the game can still see LS.
  - `KeyChord.IsPad`; pad chords use `KeyMods.PadLB`, `PadRB`, `PadLT`, `PadRT`, `PadLS`, `PadRS` and never mix with Ctrl, Shift or Alt
    (`"Ctrl+Pad:A"` is refused with the reason). Codes: 0x200 and up (`KILN_UI_VK_PAD_*` in `kiln_ui.h`).
  - The Kiln menu's own key is never a pad button (it is opened from the keyboard or a mouse button).
  - On the Keys page: click the key, then press a pad button, or hold LB, RB, LT, RT, LS or RS and press another for a
    combination; let go of LB, RB, LT, RT, LS or RS alone to bind that button.
  - A combination is "hold, then press": `Pad:RT+RB` fires when RB is pressed with RT held (or both go down in the same
    poll), not when RT is pressed with RB held (that is `Pad:RB+RT`). The Keys page's side panel says which to hold.
  - Use matching managed and native UI components. Versions before 0.2.0-dev.30.5 have no pad bindings.
    Older pad producers can report LS and RS individually but omit them from combinations. If the Keys page
    sees a stick held and the next button arrives without its stick modifier, capture cancels and keeps the previous assignment.
- **Existing calls.** `Register` still accepts one default. `Default` is the original chord. `KeyboardKey` and
  `PadKey` return the first assigned key in each column or `None`. `Key` prefers the keyboard, then the controller.
  `Rebind` sets the primary on the chord's device. `Rebind(id, "None")` unbinds the whole action and `Reset(id)`
  restores all defaults. Use `RebindSlot(id, "keyboard.num", "None")` to clear one slot or
  `ResetSlot(id, "keyboard.num")` to follow its default again. Each press gets its own release and `IsDown`
  stays true while any assigned key is held. The chat log keeps one key across both devices. Window keys
  remain keyboard-only. `KeyboardKey` and `PadKey` can be a second key when the first one in that column is cleared.
- **Saved preferences.** In the profile's `keybinds.json`, `slots` maps each edited action ID to its overrides.
  An omitted slot inherits the current default, a chord pins the player's choice and `None` explicitly clears it.
  A whole-action clear uses `"*": "None"`. Under it, a reset slot uses `inherit`. The legacy `bindings` and
  `controller` maps carry the primary keys for older readers. A stick combination projects as `None` to avoid
  accidental activation on an older version.
- **Downgrades.** An older writer discards `slots` when saving. On upgrade its primary edits win, extra slots
  revert to defaults and the old file can no longer distinguish inherited choices from explicit ones. In particular
  a saved controller `None` stays empty even when the mod adds a controller default. Select that empty cell and
  choose **Reset to default**. Files from before 0.2.0-dev.33.1 retain their single key or action-wide clear.
  A second key (1.0) is kept in `slots`: 0.2.0-dev.33.20 to 33.25 don't use it, keep every other key and write it
  back, so it is there again after the upgrade. One corner: an action whose only keyboard key is its second key
  (the first one cleared) has no keyboard key on 33.24. Before 33.20 a save drops second keys with the rest of `slots`.
- The Kiln menu's
  **Keys** tab remaps keys by press: click the key, press the new one (a key, the middle or a side mouse button, or a
  notch of the wheel, with the modifiers held); a second click cancels. Left and right click keep working the page.
  Escape cancels too and closes the menu (kiln.ui closes it before Kiln.Ui sees the key). A pending "press a key" ends
  when the menu closes or another section shows: a key pressed in play is never taken for it, and reopening the menu
  shows the key unchanged.
- Handlers run on the game's main thread (the window thread) when the key goes down, but not while a Kiln text field
  has focus, and not while a Kiln screen has the input unless `WhileCapturing` is set.
- A matching binding keeps the key from the game (`Consume`, default true), including its raw-input press (for the
  mouse: the raw record and the window message, each press counted once although the game's window gets both).
- **A key that types** (a letter, digit, punctuation or Space, without Ctrl or Alt) fires only during play or while a Kiln screen is open. The
  game's own text fields (chat, a rename, the main menu's boxes) don't tell Kiln they have the keyboard, so a tree bound to K used to open inside
  chat and take the rest of the line. The wheel without Ctrl or Alt and game controller buttons (`Pad:`) follow the same rule (`b.OnGameScreens = true` fires them on every game screen too). Function keys and Ctrl/Alt chords always
  fire. Without the game UI hooks (an unknown build) the screen isn't known and they fire as before.
- `kiln.creative` (default **F7**) opens Kiln's creative menu (items with level, rarity, upgrades and gem slot, a
  backpack grid to place them in a chosen slot, time of day, the day and night cycle, map reveal, character flight; also
  **Creative** in the pause menu for admins and players in creative mode): docs/kiln/services/rules.md "Creative menu".
  `kiln.creative.flight` (no default key) toggles character flight in creative mode. Neither is registered while
  Creative Mode (Nexus 146) runs in the game: its own menu applies.
- `kiln.menu` (default **Insert**) opens the Kiln menu. Its toggle is native, so it works without the managed host.
  Escape closes the menu.

### Key and mouse presses as they come (`KeyInput`, since 0.2.0-dev.29.19)
For a mod that reads presses itself rather than giving an action a key: its own "press a key" field, a key it handles by
state, a shortcut layer of its own. An action the player should be able to remap on the Keys page stays a
`KeyBindings.Register` binding.
```csharp
var listener = KeyInput.Listen(p =>
{
    if (!p.Down || p.Repeat || p.Captured || p.TextInput) return false;  // play only, presses only
    if (!_capturing) return false;
    _capturing = false;
    Save(p.Chord.ToString());                 // "Ctrl+K", "Backquote", "Mouse4", "WheelUp": the names keybinds.json uses
    return true;                              // keep this press from the game
});
if (!listener.Ok) Context.Log.Info(listener.Reason!);  // no Kiln overlay here (a dedicated server)
listener.Dispose();                           // or let the mod's unload end it
```
- `Listen` is kiln.ui's key subscription (`subscribe_key_ex` in `kiln_ui.h`). With `KeyListenFlags.Mouse` (the default)
  it gets the middle and side mouse buttons and the wheel's notches too, as key bindings do; `KeyListenFlags.None` gets
  keyboard keys only. Next to an older kiln-ui.dll (a hand-mixed install) it gets keys only and `listener.Mouse` is false.
  `KeyListenFlags.Pad` (0.2.0-dev.30.5) adds a game controller's buttons (`KeyPress.IsPad`, the pad's modifiers in
  `KeyPress.Mods`), on the thread the game polls the pad from; true for a press keeps the button from the game until it is
  let go. `listener.Pad` says whether it gets them. `KeyPress.Controller` carries the controller's number, 0 to 3.
  Native listeners can read the `KilnUiPadKey` tail when `size` permits. Older producers supply only the
  original `KilnUiKey` prefix and the index defaults to zero. Update both UI components for stick chords.
- It runs on the game's window thread while the message is handled, before the game gets the press: keep it short.
  Returning true keeps the press from the game. Every listener and Kiln's own key bindings get every press whatever
  another returned; kiln.ui keeps a press from the game when any of them asked.
- Every press comes, also while the Kiln menu, a Kiln screen or a Kiln text field has the input: `KeyPress.Captured` and
  `KeyPress.TextInput` say so. `Down` is false for a release; a wheel notch is a press with no release. `Mods` holds
  Ctrl, Shift and Alt.
- A key press that a module of the game's process sends (`SendInput`, `keybd_event`) while a Kiln text field has the
  keyboard reaches the listeners and the game as before, but never that field, as a key or as a character (since
  0.2.0-dev.31.16: a mod that taps B when its own key goes down no longer types a "b"; kiln.log names the sender, up to 3
  lines). Characters sent as text (`KEYEVENTF_UNICODE`) still type, and input from outside the game's process (an
  on-screen keyboard, a remapper) is not affected.
- `KeyPress.Code` (and `KeyInput.PressCode(vk, scan)`) is the code the Keys page stores: a punctuation key by its place
  on a US keyboard, found by its scan code on any layout, every other key by its virtual key. `KeyPress.Chord` is the
  press as the Keys page saves it, and its `ToString()` parses back with `KeyChord.TryParse` and `KeyBindings.Rebind`.
- The listener belongs to the calling mod (kiln.ui is told whose it is) and ends when the mod unloads. A handler that
  throws is logged under its mod and keeps nothing. `Listen` returns a listener that is not `Ok`, with a `Reason`, where
  there is no Kiln overlay; it never throws for that.
- A press kept this way is kept alone: its release still reaches the game and the other listeners. To own the release too
  (a gesture, an overlay that closes on a button), add `KeyListenFlags.Own` (below).

### Owning a press until its release (`KeyListenFlags.Own`, since 0.2.0-dev.31.13, mod API 0.2.22)
A listener that keeps a press keeps only that press: before 0.2.0-dev.31.13 its release still reached the game and every
other listener, and a mouse button the game never saw go down still showed as held in the game's mouse messages. With
`KeyListenFlags.Own` the press is the listener's own until it is let go: the press, its repeats and its release go to that
listener alone, and none of them reaches the game. This is what a gesture needs (press, drag, release), and an overlay that
closes on a button: the game never sees that button's release either. Thanks to XHL, whose Blueprint and overlays asked
for it.

**Blueprint's right-button gesture** (press, drag, release; the camera aims while the button is held):
```csharp
// Owns the right button while a blueprint is in the hammer: the game neither opens its build menu on the press nor
// sees the release, and is not told the button is held while the player drags.
var gesture = KeyInput.Listen(p =>
{
    if (!p.IsPointer || p.VirtualKey != 0x02) return false;  // the right button only
    if (p.Ended != KeyOwnEnd.None)                            // focus loss, a world change: drop the half-made selection
    {
        Selection.Cancel();
        return false;
    }
    if (p.Owned)                                              // the release of the press below (or a repeat)
    {
        if (!p.Down) Selection.Commit();                      // the answer to a release counts for nothing
        return false;
    }
    if (!Blueprint.Active || p.Captured) return false;        // not ours: the game gets the press and its release
    Selection.Begin(p.Position!.Value);                       // the drag: the mod follows the aim each frame until the release
    return true;                                              // own this press until its release
}, KeyListenFlags.Own | KeyListenFlags.Pointer);
if (!gesture.Ok) Context.Log.Warn(gesture.Reason!);           // a Kiln older than 0.2.0-dev.31.13, or a dedicated server
```

**An overlay that closes on a controller button** (B, or Escape on the keyboard) without the game seeing the release:
```csharp
KeyListener? close = null;
close = KeyInput.Listen(p =>
{
    if (!p.Down || p.Owned || !Overlay.IsOpen) return false;            // presses only, while the overlay is open
    if (!(p.IsPad && p.VirtualKey == 0x20D) && p.VirtualKey != 0x1B) return false;  // Pad:B or Escape
    Overlay.Close();
    close!.Disown(p.VirtualKey, p.Controller);  // closed: nobody wants the release; it still never reaches the game
    return true;
}, KeyListenFlags.Own | KeyListenFlags.Pad);
```
A button held before the overlay opened is not the overlay's (it went down before), so its release reaches the game as
usual.

- **Who is asked.** Owning listeners are asked about a new press before every listener without `Own` and every key
  binding, after Kiln's own menu key and Escape (which close Kiln's menu and screens first). They are asked in the order
  they were made; the first that returns true owns it, and the ones after it never see it. One that returned false saw the
  press and gets nothing more of it.
- **What the owner gets.** The repeats of a held key (`Down`, `Repeat`, `Owned`) and the release (`Down` false, `Owned`);
  what it returns for them counts for nothing. `KeyPress.Position` is the cursor (client pixels) for the left and right
  buttons; `KeyPress.Controller` the controller (0 to 3) for a pad's buttons. `listener.Owns(vk, controller)` says
  whether it owns a press now.
- **What the game gets.** Nothing of the press: not the key or button message, not its raw input record (a record that
  also carries motion or another button reaches the game without the owned flag, through Kiln's hook on the game's
  `GetRawInputData` import), not the button's held bit in its mouse messages (`MK_RBUTTON` and the like) while the owner
  holds it, not a controller button (it reads as up, a trigger as not pulled) until the release.
- **When it ends early.** `KeyPress.Ended` says why on a release that is no real release: `Focus` (the game window lost
  the focus: the real release goes to another window; if it comes back it reaches the game, which never saw the press, so
  nothing is held; a controller's press does not end with the focus, as XInput does not follow it: its release still
  comes and is the owner's), `World` (the client world started or stopped), `Lost` (the input went down again before its
  release came). `listener.Disown()` (one press, or all), `Dispose()` and the mod's unload end it without a call. After a world
  change, a disown or an unload the press is nobody's: its release reaches nobody, and still not the game.
- **Stuck-press guard.** Where the game saw the press go down after all, the release must reach it, or the game would hold
  the button: Alt+F4 (always the game's), or a raw mouse record with other input on a build where Kiln could not hook the
  game's `GetRawInputData`. The owner still gets the repeats and the release, with `KeyPress.Leaked` true.
- **What can be owned.** Keyboard keys always; with `KeyListenFlags.Mouse` the middle and side buttons; with
  `KeyListenFlags.Pointer` the left and right buttons (over the game's own view: not while a Kiln screen or the Kiln menu
  has the input, nor over a Kiln panel; the release comes wherever the cursor is then); with `KeyListenFlags.Pad` a
  controller's buttons and triggers (an Xbox pad, any pad Steam Input presents as one and, since 1.0.0, a wired
  DualSense). The wheel cannot be owned (a notch has no release): an owning listener gets no notches, so listen without
  `Own` for them.
- **Threads.** Keys and mouse buttons come on the game's window thread, a controller's buttons on the thread the game
  polls it from, an end for a world change on the game's UI thread. Keep the handler short.
  When another mod reads XInput from a thread of its own, a controller's buttons can come on that thread instead. Since
  0.2.0-dev.33.33 a thread that reads a controller waits at most 100 ms for a handler that is still busy with it on another
  thread. After that the game reads the buttons as they were last decided; one that went down meanwhile comes with the first
  read after the handler is done, if it is still held.
- **Where.** It needs kiln.ui.input (Kiln 0.2.0-dev.31.13 or later, on the game client): elsewhere the listener is not
  `Ok` and its `Reason` says so. Native plugins use the same service in C: `kiln_ui_input.h` (`subscribe_owned`,
  `disown`, `owns`), with the rules in `native/services/ui/input_own.h`.
- **Tests.** `KilnHarness.Input` (Kiln.TestKit) plays presses, releases, a focus loss, a world change and a leaked press
  against the real `KeyInput` and records what reached the game (`Game`) and the other handlers (`Others`).

### The controllers' sticks and triggers (`PadInput`, since 0.2.0-dev.31.13, mod API 0.2.22)
A read-only view of each controller as the game's last poll read it (before Kiln hid a kept or owned button from
the game), for a mod that follows the sticks or the triggers rather than presses:
```csharp
var pad = PadInput.Read();                       // controller 0; Read(1..3) for the others
if (pad.Connected && pad.RightTrigger > 0.5f && pad.LeftStick.Y > 0) Climb.Up(pad.LeftStick);
if (pad.IsDown(PadButtons.LB | PadButtons.A)) Climb.Jump();
```
Sticks are -1 to 1 with XInput's radial dead zone taken out (0 inside it), triggers 0 to 1 (above 0 from a pull of 30 of
255, when `PadButtons.LT` / `RT` count as held, as "Pad:LT" bindings do). `Owned` and `Hidden` say which buttons an owning
listener holds and which the game reads as up. `RawSticks` and `RawTriggers` are XInput's values. It never changes what the
game reads. `PadInput.Available` is false where Kiln does not read controllers (before the game's start, a dedicated
server, an older Kiln). Since 1.0.0 a wired DualSense is seen too, with the same buttons, ranges and dead zones. Other
pads the game reads through DirectInput (a DualShock 4, a DualSense over Bluetooth) are not seen without Steam Input.

### Controller rumble (`PadRumble`, since 0.2.0-dev.32.37, mod API 0.2.56)
Enshrouded on PC never sets a controller's motors itself (its vibration is driven by sounds, which only a console's
controller plays; [services/audio.md](services/audio.md#the-games-vibration-sounds-audioongamepadvibration-since-020-dev3237-mod-api-0256),
evidence in [docs/re/pad-rumble.md](../re/pad-rumble.md)). `PadRumble` sets them for a mod, through the XInput library the game polls:
```csharp
// a short thump on the controller the player is using, fading out
PadRumble.Play(PadRumble.ActiveController, low: 0.8f, high: 0.3f, TimeSpan.FromMilliseconds(250), fade: true);

// a hum until it is stopped
RumbleHandle hum = PadRumble.Play(0, low: 0.2f, high: 0f, TimeSpan.Zero);
PadRumble.Stop(hum);
PadRumble.StopAll();                              // every effect this mod plays

PadRumbleState m = PadRumble.State(0);           // the motors as Kiln last set them
```
- **An effect.** `Play(controller, low, high, duration, fade)` sets both motors: `low` is the low-frequency (left, heavy)
  motor, `high` the high-frequency (right, light) one, each 0 to 1 (clamped). `duration` is rounded up to whole
  milliseconds; `TimeSpan.Zero` plays until `Stop` (not with `fade`). `fade: true` lowers both motors linearly to 0 over the
  duration. It returns a `RumbleHandle`; the default handle (`IsValid` false) means rumble is not available here or Kiln
  refused it (the mod is unloading). A controller outside 0 to 3 (other than `ActiveController`), a negative duration or a
  strength that is not a number throws `ArgumentOutOfRangeException`.
- **Which controller.** 0 to 3 is XInput's user index. `PadRumble.ActiveController` (-1) is the controller the player last
  moved (a stick off centre, a button, a trigger); controller 0 before any moved, and always with Kiln's overlay drawing
  off (Kiln then reads no pad).
- **Mixing.** Effects on one controller mix: each motor runs at the strongest effect's value at that moment. When the last
  effect on a controller ends, its motors stop. `State(controller)` reads the result (`Low`, `High`, `Effects`), the answer
  of XInput's last `XInputSetState` (`LastResult`: 0 OK, 1167 no controller there, `uint.MaxValue` never set) and `Sets`.
- **Ownership.** Effects belong to the mod that played them (off the tick, found as in
  [Which mod an any-thread call belongs to](modding/tasks.md#which-mod-an-any-thread-call-belongs-to)): `StopAll()` ends the
  calling mod's, and they all end when the mod unloads. One mod's `StopAll` never touches another mod's effects.
- **When the motors stop by themselves.** While the game window is not the foreground application (alt-tab: the motors
  stop, the effects' time keeps running, and the motors follow them again when the game is back in front); when the game
  closes its window and when Kiln exits. On a crash Kiln tries to stop the motors it ran and release its triggers,
  then hands the crash on. A process killed from outside leaves the motors to the controller's driver
  or Steam. A controller plugged in again gets what its effects ask for at once.
- **Threads.** Every call returns at once: Kiln writes to the controllers on a thread of its own (an XInput write is a
  device write, and through Steam Input a call into Steam), in order, so a `Play` from a vibration handler (the game's
  sound call) or a tick handler never waits for the controller. `State` shows what was written last.
- **Diagnosing.** `State(c).LastResult` 0: an XInput controller took Kiln's last write at that index (nothing felt: the
  Steam Input layout or the driver dropped it); 1167: no XInput controller there (one the game reads through DirectInput,
  or Steam not presenting one). docs/re/pad-rumble.md has the details.
- **The player's setting.** Settings > Kiln has **Controller rumble** (kiln.json `ui.rumble`, off by default).
  Turning it on shows **Rumble strength** (`ui.rumble_strength`, 25% to 200%) and **Rumble repeat delay**
  (`ui.rumble_quiet_ms`, 300 ms by default). Each sound container must go quiet for that long before it can start
  [another pulse](services/audio.md#the-players-controller-rumble-setting). `PadRumble.GameRumble` reads the switch.
  Mods can still play their own effects independently.
- **Which controllers rumble.** Kiln uses XInput for Xbox controllers and controllers Steam Input presents as Xbox.
  Since 0.2.0-dev.33.3 it can also drive a DualSense or DualSense Edge over USB in a free controller slot.
  For a Bluetooth DualSense, use Steam Input. `PadRumble.State(c).Backend` and `Reason` identify the path for each slot.
- **Where.** `PadRumble.Available` requires a game client with kiln.ui.input's rumble and either XInput or an open
  wired DualSense. Elsewhere `Play` returns the default handle. Any thread.

### One key for HUD panels (since 1.0)

Hold **F2** to click any participating mod's panel while you keep walking with the keyboard.
Release it to look around again. On a controller, hold the left stick button and press and
hold the right stick button. The controller now navigates the panels. Release the right stick
button to return to play. Under **Keys → Kiln → Use HUD panels (Mouse mode)**, change either binding, see
which Kiln actions share it, or choose **Switch to toggle** to press once to start and again
to finish. A hint by each panel follows the binding and mode. With no such panel open the
shortcut passes through to the game.

```csharp
var done = false;
var supplies = Ui.Window("Building supplies", ui =>
{
    ui.Checkbox("Gather wood", ref done);
    if (Hud.MouseActive) ui.Text("Click to update");
}, new UiWindowOptions { Interactive = false, HudMouse = true, AutoResize = true });
Hud.MouseChanged += active => Log.Info($"HUD mouse active = {active}");
foreach (var panel in Hud.MousePanels) Log.Info($"{panel.ModId} · {panel.DisplayName}");
```

- `HudMouse` defaults to false. It only applies to a window with `Interactive = false`.
  Use `Hide()` or `Dispose()` when the panel has nothing to show. An empty drawing callback still
  leaves an open window. The last participating panel to close gives the input back.
- `Hud.MousePanels` lists open participants in registration order, even between presses.
  `Hud.MouseActive` includes toggle mode. `Hud.MouseChanged` reports each start and end
  on the thread handling the change. Keep handlers short and draw in the window callback.
  Kiln removes handlers when their mod unloads.
- Kiln takes one `GameInputShare` for the mouse, adding the controller when started on a pad.
  A mod's own window share stays separate. Escape, focus loss, death, leaving the world or
  opening a game screen ends the shared input. Panels stay open. Press again to resume.
- This runs on the client. A 1.0 client can use it on a 33.x or vanilla server. A 33.x client
  gets no new key from a 1.0 server. On a server the list is empty and the mouse is inactive.
  The shortcut has not yet been tried in a real game.

### Sharing the game's input (`GameInput.Share`, since 1.0)
A mod takes some of what the game reads of the player's input while a **share** lives, and gives it back when the share
ends: a stick or a trigger it sets itself, the camera held, the character standing still, or a panel that has the mouse
while the keyboard stays the game's. Nothing else changes, and with no share the game reads exactly what it always did.

| `GameInputChannels` | What the game gets while it is taken |
|---|---|
| `LeftStick`, `RightStick` | `Filter.LeftStick`, `Filter.RightStick` instead of the controller's (-1 to 1) |
| `LeftTrigger`, `RightTrigger` | `Filter.LeftTrigger`, `Filter.RightTrigger` (0 to 1) |
| `MouseLook` | the mouse motion that turns the camera, times `Filter.MouseLook` (0 to 4; 0 holds the camera) |
| `Movement` | `Filter.Movement` as the movement the character walks and a glider steers by, from any device; (0, 0) stands still |
| `Controller` | an idle controller: no button, stick or trigger reaches the game; `PadInput` and `KeyInput` still see them |
| `Mouse` | no mouse motion, button or wheel: they are the panel's; the keyboard stays the game's |

A value left at its default means nothing: a centred stick, a released trigger, a held camera, standing still.

**Steer a glider** (the values asked for at every client step):
```csharp
var steering = GameInput.Share(new()
{
    Take = GameInputChannels.Movement,
    DisplayName = "Autopilot",
    Update = _ => new() { Movement = Heading() },   // x right, y forward, from where the camera looks
});
if (!steering.Ok) Log.Info(steering.Reason!);        // no world in play, a server, a Kiln before 1.0
// steering.Dispose() when the player takes over
```

**A search window that has the mouse and the controller** while the player can still walk with the keyboard:
```csharp
var window = Ui.Window("Search", ui => DrawSearch(ui), new UiWindowOptions { Interactive = false });
var panel = GameInput.Share(new()
{
    Take = GameInputChannels.Mouse | GameInputChannels.Controller,
    Window = window,                                 // closes with the share: Escape, Start held, a game screen
    DisplayName = "Search",
});
if (!panel.Ok) Log.Info(panel.Reason!);
```

**Stand still and hold the camera while casting**, with Jump to cancel:
```csharp
var casting = GameInput.Share(new()
{
    Take = GameInputChannels.Movement | GameInputChannels.MouseLook | GameInputChannels.RightStick,
    DisplayName = "Casting",
});
var watch = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.IsHeld(GameAction.Jump)) casting.Dispose();
});
```

- **Who wins.** Per channel the newest share that takes it; when it ends, the one before decides again. `Controller` is
  above every stick and trigger share, whenever it was taken. `GameInput.Shares` lists every live share, every mod's,
  oldest first: its mod, what it takes, what it decides now (`Deciding`), its values and its age.
- **Game screens.** The stick, trigger, camera and movement shares apply while the game is in play (the in-game HUD). A
  menu or the map suspends them (`Suspended`) and they apply again when it closes. A `Mouse` or `Controller` share belongs
  to the screen it was taken on and ends when that changes; one that `Set` adds to a live share belongs to the screen open
  at that moment.
- **One share a window.** A second share with the same `Window` ends the first (`Closed`).
- **The mouse for a panel.** In play Kiln draws and moves its own cursor, as for a Kiln screen. Over the game's map (where
  the game shows its own cursor) the panel follows that one, and buttons and the wheel over a Kiln panel do not reach the
  map. The keyboard stays the game's, except while a text field of the panel is being typed into. Use a window with
  `Interactive = false` (an interactive Kiln window takes the keyboard too while it has the focus).
- **When a share ends.** `Ended` and `OnEnd` say why, once: `FocusLost` (the game window lost the focus), `WorldChanged`
  (leaving or joining a world), `Death` (the local player died), `ScreenChanged` (a game screen changed under a panel),
  `Escape` (Escape was pressed: the newest mouse share; that press does not reach the game), `MenuHeld` (Menu / Start held
  for a second: the newest controller share, so there is always a way out on a pad), `Closed` (`Dispose`, or its window
  closed), `Failed` (`Update` threw or answered a value out of range) and `Unloaded` (the mod unloads; no `OnEnd` then).
  Where the player left it (everything above but `Closed` and `Unloaded`), its window closes too. Nothing is taken back
  on its own: take a new share.
- **Buttons.** A share takes whole channels. To keep single controller buttons from the game (a chord that opens a panel,
  an interact button while a spell is up), own them with a [key listener](#owning-a-press-until-its-release-keylistenflagsown-since-020-dev3113-mod-api-0222)
  (`KeyListenFlags.Own | KeyListenFlags.Pad`); to keep a game action from the game whatever it is bound to, release it in
  [`GameInput.OnSample`](services/client-game-input.md).
- **Devices.** Keyboard and mouse, XInput controllers (Steam Input's too) and a wired DualSense go through it. Other pads
  the game reads through DirectInput do not (a `Movement` share still holds their movement). `Movement` needs the movement
  input's site: a share that takes it is not `Ok` on client 26430625.
- **Where.** Client only, the player's own game. On a server, a Kiln before 1.0, without a world in play or with the game
  window not in front, the share is not `Ok` and its `Reason` says why. It needs kiln.ui.input. A server needs nothing: the
  game it sends is the game the player plays.
- **Threads.** `Share`, `Set`, `Dispose` and `Shares` from any thread. `Update` runs on the game's main thread; `OnEnd` on
  the thread that saw the end, as the mod. Keep them short.
- **Tests.** In `KilnHarness` (with `Side = HarnessSide.HostingClient`) shares are listed and decided as in the game;
  `kiln.Input.EndShares(GameInputShareEnd.Escape)`, `FocusLost()` and `WorldChange()` play the game's ends, and each
  `kiln.Step()` asks every `Update`.
- **Not checked in a real game yet.** Host and window-input tests cover the routing, the ends and the giving back.

### Adaptive triggers (`PadTriggers`, since 1.0.0)
`PadTriggers.Set` puts an effect on L2 or R2 of a wired DualSense. `PadTriggers.TryGet` reads back the request, even while
it waits for a controller. `PadTriggers.OnGameEffect` tells a mod which effect the
game requests. Guide: [modding/windows-content-and-controller.md](modding/windows-content-and-controller.md#adaptive-triggers).

### Tool input sessions (`ToolInput`, since 0.2.0-dev.32.16)
A tool that takes over input while it is in use (a building wand, a terrain brush, a measuring tape) opens a session.
While it is active, Kiln holds back from the game exactly what the options name and hands it to the mod; everything else
(movement, the camera, jump, the glider, any key not named) goes on to the game. Kiln adds no key of its own: the mod picks
every one.
```csharp
if (!ToolInput.Available) return;
var session = ToolInput.Begin(new ToolInputOptions
{
    Keys = [0x52, 0x09, 0x0D, 0x2E, 0x51],               // R, Tab, Enter, Delete, Q: with any modifiers
    Chords = [new KeyChord(0x5A, KeyMods.Ctrl)],          // Ctrl+Z only (Z alone stays the game's)
    Wheel = true,                                         // the wheel's notches: OnWheel
    Hotbar = ToolInput.HotbarAvailable,                   // the hotbar keeps its slot, whatever the binding
    Pointer = true,                                       // left and right buttons over the game's view: OnKey
    HoldActions = [GameAction.PrimaryAttack, GameAction.SecondaryAttack],  // no swing, no bow draw
    OnKey = p => OnWandKey(p),                            // press, repeats, release (p.Owned), p.Position for buttons
    OnWheel = w => Resize(w.Delta * (w.Mods.HasFlag(KeyMods.Shift) ? 10 : 1)),
    OnEnd = why => PutAway(why),                          // Closed, GameMenu, Death, World (not at an unload)
});
if (!session.Ok) Warn(session.Reason);
// ... session.Dispose() when the tool is put away
```
- **What it takes.** `Keys`: keyboard keys (and the middle and side buttons, 0x04 to 0x06) by `KeyPress.Code`, with any
  modifiers. `Chords`: a key only with exactly those modifiers. `Pointer`: the left and right buttons over the game's view
  (not over a Kiln window). A taken press, its repeats and its release go to `OnKey` and never to the game (an owning
  listener, `KeyListenFlags.Own` above); `IsDown(code)` says whether one is held. `Wheel`: the notches go to `OnWheel`
  with the modifiers held. While Kiln's menu, a Kiln screen or a Kiln text field has the input, the session takes nothing.
- **What it holds whatever the binding.** `Hotbar`: the game's action bar keeps its slot, from the wheel, the slot keys
  or a pad, and since 1.0.0 also its page (the swap to the other bar, Alt by default); a swap key held past the session's
  end does not swap when it is let go (kiln.client.game_input's hold,
  [client-game-input.md](services/client-game-input.md#holds-since-020-dev3216)).
  The wheel only reaches the game through window input Kiln edits first, so `Wheel` alone already stops wheel cycling;
  `Hotbar` also covers every other binding. `HoldActions`: those game actions stay released at every input sample, so a
  held tool never swings or draws the bow even when the game sees a button some other way.
- **When it ends.** Once, with `Ended` and `OnEnd`: `Closed` (`Dispose`), `GameMenu` (the pause menu, the inventory, the
  map, a chest, crafting, a dialog, the chat), `Death` (the local player dies), `World` (the world ends or changes),
  `Unloaded` (the mod unloads; no `OnEnd` then). A press the session owned when it ended reaches nobody, not the game
  either, so nothing is left held. One session at a time in the game: `Begin` while another is active is not `Ok`, and
  its `Reason` names the other.
- **Where.** `ToolInput.Available`: a game client with kiln.ui.input and the game's screens (row `ui.tool_input`).
  `ToolInput.HotbarAvailable`: also row `client.actionbar_hold` (sigdb `client.actionbar_input` on this game build). The
  page needs row `client.actionbar_page_hold` as well; where only that one is off, `HotbarAvailable` stays true and the
  page can still change.
  `HoldActions` needs `client.game_input`. A session that asks for a piece that is off does not begin, and its `Reason`
  names the row; the other options still work on their own.
- **Threads.** `Begin` and `Dispose` from any thread. `OnKey` and `OnWheel` run on the game's window thread before the
  game would have seen the input, `OnEnd` on the thread that ended the session; all as the mod. Keep them short.
- **Not checked in a real game yet.** Host tests cover the routing, the ends and the hold; the hotbar's field is checked on
  the four supported clients by a read-only sigdb test.

### XHL-Core (Kiln): from reflection to public members (0.2.0-dev.29.19)
XHL-Core (Kiln) 0.1.0 reads a few Kiln internals by name. They stay as they are (Kiln.Ui.Tests' XhlKilnCoreReflectionTests
pins each name and shape), so the published 0.1.0 keeps working; on 0.2.0-dev.29.19 and later the public members below do
the same jobs and are covered by the API promise (`PublicAPI.Shipped.txt`, never removed before API 1.0.0):

| Read today by reflection | Public member |
|---|---|
| `Kiln.KilnText.Language` (static, non-public) | `KilnLanguage.Current` |
| `Kiln.KilnText.Gated` | `KilnLanguage.OverlayInEnglish` |
| `Kiln.KilnText.Changed` (event `Action`) | `KilnLanguage.Changed` (event `Action`; guarded per handler, dropped at the mod's unload) |
| `Kiln.UiNative.T` with `Table7.SubscribeKeyEx` (flag `KILN_UI_KEYS_MOUSE`), the owner from `ModContext.Owner` | `KeyInput.Listen(onKey, KeyListenFlags.Mouse)`; the owner is the calling mod, filled in by Kiln |
| `Kiln.UiNative.Table.Unsubscribe` | `KeyListener.Dispose()` (also done at the mod's unload) |
| `Kiln.KeyNames.PressCode(vk, scan)` | `KeyInput.PressCode(virtualKey, scanCode)`, or `KeyPress.Code` / `KeyPress.Chord` inside a listener |
| `KeyBinding.Category`, `KeyBinding.Description` | already public (read them directly) |

`ModContext.Owner` stays internal: it is the mod's native owner handle, and a mod holding it could register, and revoke,
native subscriptions in any service as that mod. Its one use here, the key subscription, is now `KeyInput.Listen`, which
passes the owner itself. A mod that needs a native service Kiln has no managed member for should ask for the member (below)
rather than for the handle.

**Where new APIs come from.** Hooks and call sites a mod author has found in the game (as XHL has for his native mods) are
welcome as proposals for Kiln's general API, so that every mod can use them: a GitHub issue on
[Kiln-Team/kiln](https://github.com/Kiln-Team/kiln/issues) naming the game function or data, how to find it (a
pattern or the code around it), and what a mod would do with it. Kiln adds such a site as a sigdb feature with its own
capability row ([services/caps.md](services/caps.md)), then a typed event or service member in the Kiln.* assembly it
belongs to (a UI site in Kiln.Ui, a gameplay site in Kiln.Gameplay, and so on). Until then a mod reaches a site
itself through `Kiln.Hooks` ([hooks.md](hooks.md)).

## The Kiln menu (the mod manager)
**Since 0.2.0-dev.32.2** the Kiln menu is one full-screen page in the game's look for every way in (Insert, the main and
pause menus' **Mods** entry, `Ui.MenuOpen`): a header, a rail of sections (**Mods**, **Settings**, **Keys**, **HUD** in a world,
**Server**, **Conflicts**; **Tools** under Developer; since 0.2.0-dev.32.4 **Commands** after Server while the game is in a world:
[the command browser](#commands-the-command-browser-since-020-dev324)), the section's page, and a hint bar for the device
used last. Q / E or LB / RB switch sections, Esc or B closes one open thing per press (a question, a list, a sub-page)
and with nothing open the menu itself, wherever the focus is (since 0.2.0-dev.32.14: the focus is never a step of its
own), the world behind is blurred (the player's **Blur behind menus**). The player's guide: [kiln-menu.md](kiln-menu.md); how a mod shows there (its icon, its
settings form, its keys, its menu entry as the Mods page's main action):
[modding/game-look-ui.md](modding/game-look-ui.md#your-mod-in-kilns-menu). **Since 0.2.0-dev.32.3** a mod may add up to two
sections of its own to the rail, under a **Mods** caption between Conflicts and Developer: `Ui.AddMenuSection(modId,
new UiMenuSection { Title, Draw, ... })` (a handle; a refused section says why in `RefusedReason`) and
`Ui.OpenMenuSection(modId, sectionId, target)`
([modding/game-look-ui.md](modding/game-look-ui.md#your-own-menu-section-since-020-dev323)). **Since 0.2.0-dev.33.11**
`Ui.OpenSettings(modId)` opens the menu on the **Settings** section: the directory of owners
with no mod named, that mod's settings form with one (its row focused, as the Mods page's Settings button does); false
when the mod has nothing in Settings or Kiln's overlay is unavailable, and nothing opens. **Since 1.0**
`Ui.OpenServerWindow(modId, windowId)` opens the menu on the **Server** section with that already-offered server window
chosen (the player still presses Open, and the player's server-window switches still apply; false and nothing opens when
not offered, blocked or unavailable), and `Ui.SelectedServerWindow` reads the `(ModId, WindowId)` currently chosen there
(or null).

The rest of this section describes the pages of 0.2.0-dev.32.1, which Kiln still shows where the new ones cannot be drawn
(a kiln-ui.dll older than its Kiln.Ui, which only a hand-mixed install has), and what both read.

A page in the player's look (the game's colours and its UI font unless the player chose another look under **Kiln
settings > Look**, [Looks and themes](#looks-and-themes-020-dev2916)), opened by the menu key (Insert), the main menu's and the
pause menu's **Mods** entry; Escape (gamepad B) or the **Back** hint goes back. A title, a tab row of sections, a footer
of key hints. Tab / Shift+Tab or LB / RB switch sections; arrows or the d-pad move; Enter or A chooses; Ctrl+F jumps to the search box.
- **Mods**: three columns.
  - Left: **All mods**, **Needs attention** (only when a mod failed or its folder is missing; since 0.2.0-dev.32.9 the
    first main menu of a start says so once in a toast, "Kiln: 3 mods did not start. See Mods in the Kiln menu, or the
    launcher's Play page.", `ModStartNotice.cs`), then one row per engine
    that has mods (Kiln, native DLL mods, Kiln plugins, chain DLLs, EMF, EML, XHL, ShroudForge, SET, Greeneye, Flame,
    Shroudtopia, Enshwick, shroudlink, Ember) with its count and a mark (green fine, grey idle, red a problem), and
    **Kiln settings**: the **Look** of Kiln's UI (always on a game client; [Looks and themes](#looks-and-themes-020-dev2916)),
    then Kiln's own configs.
  - Middle: the mods of that row (name, version, a state chip: Loaded, Waiting, Off, Failed, Not loaded, Missing; the
    engine when mixed), a search box that filters as you type (every word must match the name, id or engine), the engine's
    one-line state when it matters ("ShroudForge: runtime hosted by Kiln.", "EMF: stepped aside for the real EMF",
    "Ember: mods are found but cannot run yet."), and an empty state that says what to do.
  - Right: the selected mod: name, id, version, state, engine and side chips, the full reason or error and what to do
    about it, the engine, the folder; for Kiln mods also the load order, what it needs, its status lines
    (`StatusLines`) and its settings inline: the page generated from its config schema (`ConfigScreens.cs`; server
    configs are read-only while connected) and the pages it registered with `Ui.AddConfigPage(modId, ui => …)`.
    On the generated page a number with a `[Range]` is a slider with a number field beside it, where a value is typed
    (`[Range(min, max, step)]`: the slider snaps to min + n * step, the typed value is kept as typed; with
    `SoftMin` / `SoftMax = true` the field takes a value past that end of the slider, which then sits at its end);
    edits are marked and saved with Apply, and the table shows the applied values at once, also while the game is
    paused and the save waits for the next tick.
    ShroudForge mods have an enabled switch and settings from `extended.mod.json`, grouped and conditionally enabled,
    with live/restart hints, typed options, text lengths and declared action buttons. An action is sent only while
    ShroudForge's runtime runs the mod in this game (its `state.json` lists it active), and only one request of Kiln's
    per mod waits in ShroudForge's actions folder at a time, one left by an earlier game start included (ShroudForge keeps
    a request it cannot hand over for ever and may run it at a later start; the page then says one is still waiting). Slider writes settle for 350 ms;
    text saves when the field loses focus (Tab and LB / RB do not switch sections while a field has the keyboard, and
    text typed into a field that goes away before it is left is dropped, never shown as the value); a field holds the whole value, and one too long to edit (64 KiB on one line,
    1 MiB in a text area) is shown, not edited. Choices use combos (including radio/segmented), colors use text, and SF
    keybinds use editable canonical SDL strings rather than press-to-capture. Invalid edits leave the file unchanged. A mod whose settings an earlier Kiln wrote without
    their fraction (ShroudForge refuses such a mod) shows Failed, "needs repair", with a line on its page: changing any
    setting or its switch once repairs it.
    Reads/writes are off the render thread, bounded to 2 MiB per package file, and refuse linked package files.
    Comments and formatting survive value edits. A profile-controlled switch is marked because profile activation
    reapplies it at launch. See [shroudforge.md](shroudforge.md) for SF shortcut/helper ownership and remaining client checks.
  The selection follows the gamepad / keyboard focus and is kept while the game runs.
- **Network**: Kiln.Network's status, the server's Kiln version, warnings and mods, and clients and channels when hosting.
- **Keys**: every binding, with remap and reset.
- **Overlay**: resolution, scale, frame cost, error, a test toast.
- **Graphics** (0.2.0-dev.29.18): Kiln's own frame cap, DLSS render preset and render scale, and a readout of frame rates
  and the upscaler in use, with what they do now and what they step aside for: [graphics.md](graphics.md).
- **Commands** (0.2.0-dev.32.4, after Server): the command browser of
  [the section below](#commands-the-command-browser-since-020-dev324) as three columns (mods and counts, search and
  rows, details); the old page shows it on every kiln.ui without the shell.
- **Server** (Kiln 0.2.0-dev.31.33): the windows the server this game is on offers to this player ([server windows](services/server-ui.md)):
  pick one to open it; its page is drawn here with Kiln's own widgets. A server can never open one by itself. Switches at
  the top: **Server windows** (all servers, on by default) and **On this server** (kept in
  `kiln/data/kiln-ui/server-windows.json`); off, this game does not answer the server's windows at all. A page with a masked
  field always shows "Never type your Steam, Discord or game password here". Closing the menu or picking another section
  closes the window, and nothing it showed or that was typed stays. Tab and LB / RB do not switch sections while a field
  there has the keyboard. In the pause menu of a world hosted offline a window cannot fill (the world stands still): it says so, with
  the key that opens it from the running game ([server windows](services/server-ui.md#while-the-game-is-paused)).

Where the list comes from (`ModCatalog.cs`, internal; usable on a dedicated server, which has no menu):
`Mods.All` for Kiln mods; `<game>/kiln/state/` for the rest: `boot.json` (chain DLLs, Kiln plugins, the profile in use),
`native.json`, and each engine plugin's file (`emf.json`, `eml.json`, `set.json`, `greeneye.json`, `flame.json`,
`shroudtopia.json`, `shroudlink.json`, `ember.json`; contracts.md 5.9). A profile entry of an engine that reads its mods
only from its own folder in the game (ShroudForge's configured mods folder, SET's `shrouded_engine_tweaks/mods`;
kiln-manage `engine_mods::placed_folder`) is shown as the copy that engine runs, `<folder>/<id>`, when Kiln's marker
there names the entry's kind and id or the player's own folder there holds the same package (`EngineRunFolder`,
0.2.0-dev.29.18): its details' FOLDER line names that folder, and the ShroudForge panel reads and writes the settings
there, which profile updates keep. In Copy path mode the profile names a second copy under `kiln/profiles/` that the
engine never reads; before, the page showed and edited that one. ShroudForge's packages come from the profile and
its configured mods folder; its host state comes from `shroudforge.json`, with actual per-mod activation/errors and
reported effect state/detail from SF's own `state.json` runtime section (matching PID, running, heartbeat from this
process start and no older than 30 s). A mod reports `waiting`, `no-target`, `no-change`, `write-confirmed` or `write-failed`; ShroudForge's
runtime also sets `loading`, `loaded`, `error` and `restart-required`. As in the launcher, `write-failed` and `error`
show Failed (and count under Needs attention), `write-confirmed`, `loaded` and `no-change` show Loaded, and every other
state (pending, or a word Kiln does not know) shows Waiting. A running adapter alone is not proof a
Lua mod is active, and reported readback is not gameplay proof. A mod with no Lua part (no `runtime` capability) is
never in that runtime section; its proof is the `assets` section of the same file, ShroudForge's record of its startup
game-data pass. The record has no pid. It describes this start in two cases: its `completedAt` is inside this
process's lifetime, or kiln-shroudforge's status of this process (`kiln/state/shroudforge.json`) has
`startupPrepared: true`. The second is the usual start: ShroudForge finds the pass of an earlier start still current
for this start's mods and leaves the record as it is, with that start's time; the adapter sets the flag when
ShroudForge's startup preparation returned success, which it also does after a pass that failed and restored the saved
baseline (it writes a fresh `failed` record first). The flag says only that the record is this start's; what happened
is the record's own `status` beside it. Then an `applied` pass on this side's target (`enshrouded` on a
client, `enshrouded_server` on a server) that lists the mod at the version in its folder shows Loaded with the word
`applied`; a `failed` pass of this process's lifetime shows Failed with its error. Any other record (an earlier start
without the adapter's flag, the other target, a pass still `preparing`, the mod missing from the list or listed at
another version) proves nothing either way, and the mod shows Waiting with the word `startup`. While ShroudForge
runs, the EML rows of packages in its mods folder are read the same way (ShroudForge runs a package there only while
its `extended.mod.json` says `enabled: true`, on the sides its `targets` name): switched off there they show Off,
word `off-in-shroudforge`, with where to switch it on (Play in the launcher for Kiln's copy; for the player's own
folder the words promised on Nexus, 2026-11-14: "You put this mod into ShroudForge's folder yourself, and ShroudForge
has it switched off.", then Mods > ShroudForge or removing the folder and pressing Play), and the EML engine line
counts them as a problem; on, a mod
with a startup part shows `applied` when the record lists it, else Waiting `unconfirmed`. Kiln's EML copies are not
repeated in the ShroudForge group; a player's own legacy EML folder there (no `extended.mod.json`) is listed in it,
switched off, with the switch that writes ShroudForge's file, and the same words ("Switch it on below, or remove the
folder and add the mod with Add mods in the Kiln launcher."; `ModCatalog.HandEmlOff`). Enshwick's mods
come from the profile and mods folder, with loader state from `enshwick.json`; a folder there that another kind owns
(a profile entry of another kind, a `native-plugin.ini`, a `mod.json`, or Kiln's placement marker of another kind) is
not listed as Enshwick's. XHL companions (the profile's `mods.xhl`, and folders with XHL-Core's `native-plugin.ini` in
`<game>/mods/`, but not a ShroudForge package there while ShroudForge reads that folder: Kiln's marker says
shroudforge, or its `extended.mod.json` is ShroudForge's own and not an EML package's switch; ShroudForge's own DLL
loader loads that file's DLL, so the package is one ShroudForge row, 0.2.0-dev.29.18) are their own group: "placed for XHL-Core; Kiln does not load it", with the XHL-Core prerequisite, never
Loaded, since Kiln never runs them and nothing reports whether XHL-Core did. A switched-off entry whose folder is still
in `<game>/mods/` (XHL, EML mods a DLL reads there, Kiln's copy for Enshwick) says that a loader reading that folder may
still run it. A mod the
profile lists that no report names shows as off (switched off in the profile), missing (its folder is gone) or not
loaded, with the reason. A file from an earlier start (another `pid`, or written before this process started) does not
count. The state words are read as the launcher reads them (`EngineStatus.tsx`), so both say the same.

Cost: no catalog refresh while the menu is closed. While it is open the list is read on a worker at most every 2 seconds;
the selected SF package refreshes at most once per second, and files whose bytes did not change make no new package.
What the page needs of a package (its first 300 settings by group, which can be changed now, its texts cut to 2000
characters) is made on the worker that read it, and again after an edit or an error (at once for a package of at most
300 settings whose value text totals at most 4096 characters, on a worker for a larger view), never per frame. A package
with more settings shows the first 300 and a line saying how many more it has. Choices, groups and actions have a
separate combined limit of 1000; a package over
that limit is not edited here, with a message pointing to its unchanged `extended.mod.json` (choices are never cut
and saved back as a partial list). A package with a value no reader can use (a string with an unpaired surrogate escape, a number
no double holds) is found on the read worker and shown as "cannot be shown", never thrown on the render thread. The render thread draws snapshots (no file access or waiting);
rows are made when the list, filter or search change. SF's fallback shortcut worker watches host state at low frequency,
then waits on its named toggle event with a two-second lifecycle check; it exits when SF stops or owns its own helper.

### Two hosts
The page draws into a rectangle at a scale (`ModManagerPage.Draw(ui, rect, scale)`). Two hosts give it that rectangle;
they share the title and the footer (`ModManagerChrome`, one look each).
- **In the game's main menu** (`GamePageHost`, `GamePage.cs`). Used when the main menu's **Mods** entry is clicked, or
  Insert is pressed while the main menu shows its entries, on a build with feature `ui.menu_page`. The game moves to a
  page of its own (its Credits slot, which Kiln leaves empty): the camera glides to the close-up shot, the main menu
  goes, the game's vignette stays. The Kiln page draws from the first frame the game shows it, inside the game's page
  padding (80 / 50 UI units), at the game's UI scale, with no background of its own: the title is the game's header
  (bold, upper case, white), the footer its hint bar. Leaving asks kiln.ui (`menu_page_leave`); the game goes back
  itself, with its back sound and camera. If the game leaves the page by itself (an invite), the page just goes.
  While a game error popup shows, the page steps aside and the game gets the input.
- **Stand-alone** (`ModManagerHost`): the whole display over a dimmed game, a large title. Used for the pause menu's
  **Mods** entry, Insert in a world, and every case where the game page is not available. Its scale is the UI scale
  times the display's growth (1920x1080 = 1), but never so large that the content between the margins is narrower
  than 886 units, the Mods section's three columns at their smallest (`ModManagerHost.PageScale`,
  `ModManagerPage.Columns`). At 300 % Windows scaling on a 3840x2160 display that is 3.86, not 6.

Fallback: when a symbol of `ui.menu_page` does not resolve (another game build), the page is not where the main menu
is (another page shows), the game faults in its page switch, or no host draws the page for about a second, the **Mods**
entry opens the stand-alone page, as before. An older Kiln.Ui (it never calls `menu_page_host(1)`) also gets the
stand-alone page. On a kiln.ui without the layout calls below the old small Kiln window is drawn. If no managed code
subscribed to the overlay, the native side draws a minimal Kiln window saying the managed host is not running.
How the game side works, and what still has to be checked on a real client: [docs/re/game-ui.md](../re/game-ui.md)
"Main-menu pages".

`tools/ui-preview/` renders the page to PNGs on Linux without the game (its README).

### The world behind (since 0.2.0-dev.32.2)
While the Kiln menu (for every way in, its page inside the game's main menu included, but not while the game's error popup is over
that page), a Kiln screen with `DimBackground` (the default) or a Kiln window with `Interactive` (the default) is open, the world behind
is blurred and dimmed like behind the game's own tabbed menus: kiln.screen's backdrop, drawn under Kiln's overlay
([services/screen.md](services/screen.md#the-backdrop-since-020-dev322)). HUD lines, toasts and windows that take no input leave the
world as it is. Windows and screens of a mod made for a mod API older than 0.2.35 (its
`kilnBuild.api`, else the lowest version its `apiVersion` admits) never ask for it: they show the world as they always did (a screen
that dims keeps its plain dark layer). A window can opt out; Kiln's own windows over a game screen (the map's right-click menu, item
details) and its developer tools do. The player's setting `blurBehindMenus` (Kiln's config `kiln/config/backdrop-client.json`, in game
**Settings > Kiln > Blur behind menus**): `On` (blurred and dimmed), `DimOnly` (Kiln's plain dark layer as before, no GPU pass: the world stays sharp), `Off`
(nothing behind Kiln's screens and windows; the stand-alone menu keeps its plain layer, which its text needs). Where kiln.screen cannot
draw it (switched off, failed, too slow on this GPU, an older Kiln), `On` falls back to the plain dark layer (`UiBackdrop.FlatDim`).

### Commands: the command browser (since 0.2.0-dev.32.4)
The Kiln menu's **Commands** section lists the commands the server lets this player use. Player instructions are in
[the Kiln menu](kiln-menu.md#commands-in-a-world); the channel and permission-filtered payload are in
[services/chat.md](services/chat.md#command-browser-kilncommands). `ShellSection.Commands` is Kiln's own section, after
Server under the rail's Game caption, and is present only in a world. Leaving the world while it is open shows Mods.
The page adds no public API or setting; commands registered through Kiln.Commands appear without extra registration.
`ShellSection.Hud` (the HUD editor, [Mod HUD panels](#mod-hud-panels)) is Kiln's own section too, after Keys and also only in a
world; Kiln's own sections are now eight, so the slots of mods' sections (`Ui.AddMenuSection`) start at 8.

The section asks the server only while it is on screen (the shell shows it, or the old page's tab on a kiln.ui without
the shell). `kiln.commands` (Kiln's **Commands** under Keys, unbound by default) opens the menu on it; outside a world
the menu opens where it was.

**Copy** copies the usage line as shown through Kiln.Client's clipboard. **Use** holds only the literal words before the
first argument (for example `/zone create `), closes the menu and says "Open chat to use it"; Kiln never opens the chat
or runs the command. Use is greyed unless chat completion is on and the server's prefix is `/`. For up to 30 seconds the
held line keeps managed drawing active. The chat completion panel stays the only caller of the chat line replace (op 3):
it takes the held line once, only into an empty, validated, focused chat editor outside Ctrl+R search; a draft drops
the held line and is kept. Op 3's text and revision guard, the UI-thread edit and its read-back remain the final
authority. A disconnect, a world change and the 30 s expiry drop the held line. No native hook or ABI is added.

Where the shell cannot draw its page (no kiln.ui.widgets, or the page faulted), the section shows the three-column browser
of 0.2.0-dev.32.4 (mods and counts, search and rows, details) instead.

Not yet tried in a real game (host tests and the UI preview's shell scenes `commands`, `commands-controller`,
`commands-shortened` and `commands-unsupported` only): the section with a real server's list, admin and non-admin
players, an older server, Use into the game's chat, Copy, the controller.

## C (native plugins)
Key callbacks: `subscribe_key` gets keyboard keys only, as it always did, so a plugin built against an older `kiln_ui.h`
gets exactly what it got before (no mouse press, no new code, and it can never take a mouse press). Version 7
(0.2.0-dev.27; check `header.size >= offsetof(KilnUiApi, subscribe_key_ex) + sizeof(void*)`) appends
`subscribe_key_ex(owner, fn, user, flags, &handle)`: flags 0 is `subscribe_key`; `KILN_UI_KEYS_MOUSE` adds the middle
and side mouse buttons (`vk` `VK_MBUTTON`, `VK_XBUTTON1`, `VK_XBUTTON2`, a press and a release, `scan` 0) and one press
per wheel notch (`vk` `KILN_UI_VK_WHEEL_UP` / `DOWN` / `LEFT` / `RIGHT`, 0x100 to 0x103; never a release), with the
modifiers held then, once each although the window gets each as a raw record and as a message
(`native/services/ui/mouse_press.h` pairs them: the same input and direction at the closest message time within 50 ms,
wheel deltas reconciled, so a WM_MOUSEWHEEL that Wine merged from two turns covers both records); any other bit is
`KILN_ERR_INVALID_ARGUMENT`. A high-resolution wheel's delta that completes no notch comes as `repeat` 1, not a press:
return true to keep it from the game as you would the notch. Returning true keeps the press from the game: its message,
and its raw record (whole when it holds only the press; otherwise the game reads it without the taken flags, through
kiln.ui's hook on the game's `GetRawInputData` import; without that hook such a record reaches the game whole). Only a
subscriber that got a press can take it; releases always pass.
While Kiln captures input they come with `captured` 1. Left and right clicks never come. With no `KILN_UI_KEYS_MOUSE`
subscriber the mouse costs nothing and reaches the game untouched. Kiln.Ui subscribes this way; kiln-emf and kiln-set
stay on `subscribe_key`. `set_menu_key` takes the buttons, not the wheel; `take_pressed_key` stays keyboard only.

Owned presses (0.2.0-dev.31.13, mod API 0.2.22): the service `kiln.ui.input` v1 (`kiln_ui_input.h`, a table of its own):
`subscribe_owned(owner, sources, fn, user, &handle)` with `KILN_UI_OWN_KEYS` / `MOUSE` / `POINTER` / `PAD`; `fn` gets
`KilnUiOwnedInput` records: `KILN_UI_OWNED_PRESS` (answer `KILN_UI_OWN_TAKE` to own it), then `REPEAT`, `RELEASE` or `END`
(`end`: `FOCUS`, `WORLD`, `LOST`) of the presses it took; `KILN_UI_OWNED_LEAKED` marks a repeat or release the game gets
too (the stuck-press guard). `disown(handle, vk, controller)` (vk 0: all), `owns(handle, vk, controller)`, `unsubscribe`.
`pad_state(controller, &KilnUiPadState)` is the controllers' view `PadInput` reads. The rules are
`native/services/ui/input_own.h`; `KeyListenFlags.Own` above describes them.

Rumble (0.2.0-dev.32.37, mod API 0.2.56; appended to `kiln.ui.input` v1, check `header.size` against the end of each slot):
`rumble_play(owner, &KilnUiRumble, &handle)` starts an effect (`controller` 0 to 3 or `KILN_UI_PAD_ACTIVE`, `low` and `high`
0 to 1, `duration_ms` (0: until stopped), `flags` `KILN_UI_RUMBLE_FADE`); `rumble_stop(handle)`; `rumble_stop_owner(owner)`
(how many ended; the core revoking the owner ends them too); `rumble_state(controller, &KilnUiRumbleState)` (the motors as
Kiln last set them, the effects playing, `XInputSetState`'s last answer and how many sets; `KILN_ERR_UNAVAILABLE` with no
XInput library, the record still filled); `set_game_rumble(on, strength)` (the player's setting, Kiln.Ui's call) and
`game_rumble(&strength)`. Effects on one controller mix (each motor at the strongest effect's value). Kiln calls
`XInputSetState` at the export of the XInput library the game polls, so a hook there (Steam Input's) gets it as it gets the
game's polls; the writes run on a thread-pool thread (no call waits for them; `rumble_state` shows the last written).
`PadRumble` above is the managed face. The trigger slots after the touchpad's (since 1.0.0) are described in
[services/windows-content-and-controller.md](services/windows-content-and-controller.md).

The pointer and drag and drop (0.2.0-dev.30.3): `pointer(&KilnUiPointer)`, `drag_source(kind, payload, len, preview)` and
`drop_target(kind, out, capacity, &len)`, inside a frame callback, a size-guarded tail at byte 1056
([services/ui.md](services/ui.md#the-pointer-and-drag-and-drop-020-dev303)).

A window's state (0.2.0-dev.31.16, mod API 0.2.23, GitHub issue 149): `window_state(name, &KilnUiWindowState)`, inside a frame
callback, a size-guarded tail at byte 1088: where a window is now and whether the player drags or resizes it, what
Kiln.Ui's window docking reads ([services/ui.md](services/ui.md#a-windows-state-for-docking-020-dev3116-mod-api-0223-github-issue-149)).

`kiln_ui.h` (later additions, check `header.size`): `screen`, `subscribe_screen`, `subscribe_ui_tick`,
`menu_add` / `menu_set` (`KILN_UI_MENU_MAIN` / `PAUSE`), `push_style` / `pop_style`, `image_*`, `combo`,
`input_multiline`, `set_hover_capture`, and work at present under the overlay: `subscribe_pre_overlay`, `set_pre_overlay_demand`,
`add_swapchain_usage` (kiln.screen draws its full-screen effects there: [services/screen.md](services/screen.md)). Version 2
appends `is_item_clicked(button)` (a click of `KILN_UI_MOUSE_LEFT/RIGHT/MIDDLE` on the item drawn last, inside a frame callback) and
the wheel: `wheel_open(owner, &KilnUiWheel, fn, user, &handle)` (`fn(choice, user)` once on the render thread; -1 = cancelled),
`wheel_close(handle)` (ends it without `fn`) and `wheel_active()`. The pure rules (pages, hit test, hold key, tap) are in
`native/services/ui/wheel_math.h`, tested by `native/services/ui/tests/run.sh`. Since 1.0 a size-guarded slot at the table's end,
`wheel_open_tree(owner, &KilnUiWheelTree, fn, user, &handle)`, opens a wheel whose entries have entries of their own: a flat array
of `KilnUiWheelItem` (label, the index of its parent or -1, a parent before its children; `item_size` = its size), `fn`'s choice the index into it. Titles over 64 bytes and labels over 256 bytes are cut and log one warning per owner ([limits](modding/limits.md#known-to-work-and-above-it)). Version 3 appends the layout calls above
(check `header.size >= offsetof(KilnUiApi, set_scroll_here_y) + sizeof(void*)`): `push_font_size` / `pop_font_size`,
`begin_child_ex` (`KILN_UI_CHILD_*`), `set_next_item_width`, `cursor` (`KilnUiCursor`), `set_cursor_pos`, `item`
(`KilnUiItem`), `selectable_ex` (`KILN_UI_SELECTABLE_*`), `set_keyboard_focus_here`, `set_item_default_focus`,
`draw_rect_in` / `draw_text_in` (`KILN_UI_LAYER_*`), `text_size_ex`, `push_color` / `pop_color` (`KILN_UI_COLOR_*`),
`push_var` / `pop_var` (`KILN_UI_VAR_*`), `key_pressed` (`KILN_UI_KEY_*`, `KILN_UI_KEYQ_REPEAT|CLAIM`), `key_mods`,
`set_scroll_here_y`, and the window flags `KILN_UI_WINDOW_NO_SAVED_SETTINGS`, `NO_BRING_TO_FRONT`,
`ALWAYS_VERTICAL_SCROLLBAR`. Version 4 appends the main-menu page (check `header.size >= offsetof(KilnUiApi, pop_font) +
sizeof(void*)`): `menu_page(&KilnUiMenuPage)` (state `KILN_UI_PAGE_HIDDEN/OPENING/SHOWN`, the game's canvas, viewport,
pixels per unit, padding and the content rectangle `x0..y1` in pixels, `error_popup`), `menu_page_drawn()`,
`menu_page_leave()`, `menu_page_host(on)`, and `push_font(KILN_UI_FONT_GAME / GAME_BOLD)` / `pop_font()` (C#:
`using (ui.Font(UiFont.GameBold)) …`). Version 5 appends `subscribe_window_input(owner, fn, user, &handle)` (check
`header.version >= 5` and `header.size >= offsetof(KilnUiApi, subscribe_window_input) + sizeof(void*)`): the game
window's own input records for a native plugin that keeps a key state of its own (kiln-shroudforge feeds ShroudForge's
mod shortcuts with it, [shroudforge-compat.md](shroudforge-compat.md#56-mod-shortcuts-kilns-host-key-feed)).
`fn(const KilnUiWindowInput*, user)` runs on the window thread inside Kiln's window procedure, before Kiln handles the
message, also for what Kiln then keeps from the game (its menu or a screen captures input, a binding or the menu key
consumes a key, the wheel is open); it cannot keep anything itself. `KilnUiWindowInput` (48 bytes: `size, kind,
message, make_code, flags, vkey, button, down` as `uint32_t`, then `uint64_t wparam`, `int64_t lparam`) is one of:
`KILN_UI_INPUT_RAW_KEY` (every keyboard record of `WM_INPUT`: `RAWKEYBOARD.MakeCode`, `.Flags`, `.VKey` unchanged),
`KILN_UI_INPUT_WINDOW_KEY` (every `WM_KEYDOWN`/`UP`, `WM_SYSKEYDOWN`/`UP`: `wparam`, `lparam` unchanged),
`KILN_UI_INPUT_MOUSE_BUTTON` (button 1 left, 2 middle, 3 right, 4 and 5 the side buttons, `down` 1/0; from each raw
mouse record, presses before releases, and from each button message, a double click being a press; `message` says
which) and `KILN_UI_INPUT_FOCUS_LOST` (`WM_KILLFOCUS` or `WM_ACTIVATEAPP` 0, one record per loss: the second message
of the same loss gives none until the window regains the focus or gives a key or button record; coalesced per
subscription, so a new subscriber does not rearm an existing one). A key or click
usually arrives both raw and as a message, in the order the window received them; nothing is merged. Characters,
mouse motion and the wheel are not delivered. Remove it with `unsubscribe`, which waits for a call in flight (from
inside another kiln.ui callback it may answer `KILN_ERR_WRONG_THREAD` instead); a faulting `fn` is removed. Version 6
(0.2.0-dev.27; check `header.version >= 6` and `header.size >= offsetof(KilnUiApi, menu_activate) + sizeof(void*)`)
appends the mods' entries in the game's menus: `menu_shown(KILN_UI_MENU_SHOW_FEW / ALWAYS / NEVER / AUTO)` (which of them the
menus draw; ALWAYS until a caller sets it; Kiln's own Mods entry always; the rule is `native/services/ui/menu_rows.h`), `menu_entries(out, capacity)`
(every entry mods added with `menu_add`, as `KilnUiMenuEntry`: `size, menu, entry, text, text_len, flags, order,
drawn`; set `out[0].size` first; returns the count) and `menu_activate(entry)` (does what choosing it in its menu
does: `fn` after the next UI frame; refused for an entry its mod hid or one of the other menu) and `menu_scroll()`
(`KILN_UI_SCROLL_*`: whether the pause menu scrolls in this process, and why not). Colours,
vars and keys are Kiln's own numbers (stable across ImGui updates). The plain ImGui
slots live in `native/services/ui/draw_slots.h`, shared with the preview shim. `kiln.ui.tick` (the UI frame as a tick; Kiln.Host loads the mods with it) and
`kiln.craftmenu` (tabs, subcategories, which workshop the menu builds; implemented by kiln.content) are separate
tables in the same header.

Draw scopes (0.2.0-dev.32.17): `draw_scope_begin(owner)` / `draw_scope_end(scope)`, a size-guarded tail at byte 1112: whose
drawing follows, so Dear ImGui's errors name that mod in kiln.log, and what it left open is ended
([Dear ImGui errors](#dear-imgui-errors-since-020-dev3217)).

Window hover (0.2.0-dev.32.28): `is_window_hovered()`, a size-guarded tail at byte 1128 (the table is 1136 bytes): whether the
window being drawn is the one under the pointer, no other window or popup over that spot. Kiln.Ui's scroll rail asks it at a
press ([Window hover](services/ui.md#is-the-window-under-the-pointer-is_window_hovered-since-020-dev3228)).

## Dear ImGui errors (since 0.2.0-dev.32.17)

A mistake in a mod's drawing, such as `UiDraw.SetCursor` (Dear ImGui's `SetCursorPos`) with no item after it, a `Begin` with no
`End`, a colour pushed and never popped, or a broken rule inside Dear ImGui itself, never shows a box over the game and
never stops it. Up to 0.2.0-dev.32.16 Dear ImGui showed players its red error tooltip ("MESSAGE FROM DEAR IMGUI") for
the first kind, and the release build ignored the rest.

- **kiln.log**: one warning the first time for each place in the code and each mod, naming the mod (its owner id, for a
  Kiln mod `mod:<id>`) and the window: `ui: Dear ImGui error in mod:<id>'s drawing (window "<title>"): <what> [imgui.cpp:<line>]`,
  or `ui: a Dear ImGui check failed in mod:<id>'s drawing (window "<title>"): IM_ASSERT(<expression>) [<file>:<line>]`. The
  same mistake in later frames is not logged again. A line naming `Kiln` is Kiln's own drawing.
- **Recovery**: Kiln ends what the mod's drawing left open when its callback returns or throws: its windows, child
  windows, tables, tab bars, trees, groups and IDs, its disabled blocks, and the colours, spacings and font sizes it
  pushed. Kiln's window around it, and a table or tab bar Kiln began around it, stay open. An `End` or `EndChild` with no
  `Begin` of the mod's own does nothing (and is logged once), so it cannot end Kiln's window. The rest of the frame, and
  other mods' windows, draw as usual.
- **The mod authors' setting**: kiln.json `"ui": {"imguiErrors": "show"}` (or the environment variable
  `KILN_IMGUI_ERRORS=show`) shows Dear ImGui's error tooltip in the game again, with a red frame around the window, as
  before. `"break"` also breaks into an attached debugger (Visual Studio, WinDbg) at each newly logged error; without a
  debugger nothing breaks. `"log"` is the default. Read at the game's start.

Kiln.Ui names the mod for every callback it makes into a mod (`Ui.Window` and screen drawing, frame handlers, HUD lines,
inventory panels and the others). Native plugins: each frame callback is its plugin's; a native host that runs other
mods' drawing inside its own frame callback can name each of them with the draw scopes below. The code:
`native/services/ui/imgui_errors.h`, `kiln_imconfig.h`; the host test `native/services/ui/tests/imgui_errors_test.sh`.

C: `draw_scope_begin(owner)` and `draw_scope_end(scope)` (since 0.2.0-dev.32.17; a size-guarded tail at byte 1112: check
`header.size >= offsetof(KilnUiApi, draw_scope_end) + sizeof(void*)`). Inside a frame callback, `draw_scope_begin` says
the drawing that follows is `owner`'s and returns a token (0 outside a frame callback); `draw_scope_end(token)` ends that
scope, and the scopes begun inside it that were not ended, innermost first, each with what its drawing left open. A
token of an ended scope or of another frame does nothing; a scope never ended is dropped at the frame's end. Any caller.

## Cost and behaviour
- A draw scope around each frame callback and each of Kiln.Ui's calls into a mod: a few stack sizes saved and compared
  (no allocation in the steady state); a Dear ImGui error costs one kiln.log line the first time and a lookup after.
- Nothing to draw (no HUD line, no open window, no toast, no frame handler, menu closed): the game's presents pass
  through untouched. No ImGui frame, no GPU work.
- Something to draw: one ImGui frame and one command buffer (one render pass over the swapchain image) per present.
  `Ui.Status.FrameMs` is the CPU cost of the last overlay frame.
- Resize, minimise, V-sync and SDR↔HDR swapchain changes are handled, including colour-space changes at the same format.
  Cached mod images and world-face handles survive normal recreation without reloading them. Texture uploads use an
  async 16-slot ring (`vkGetFenceStatus` polling without blocking presents, deferring new uploads under backpressure
  and draining up to 5 s at teardown); frame and recreation waits are bounded to 100 ms each, so a slow frame skips its
  overlay draw and a stuck old-swapchain teardown turns overlay drawing off for the session while the game's presents
  continue. A swapchain reporting a present error (such as `OUT_OF_DATE` or `SURFACE_LOST`) is left
  alone until recreated, without reusing its presentation semaphore; `VK_SUBOPTIMAL_KHR` is a Vulkan success result (the present succeeded and image ownership returns on reacquire) so the overlay keeps drawing without waiting for recreation (needed on Wine/Proton when `winevulkan` reports it continuously). When the game actually destroys a swapchain,
  Kiln gives its submitted draws up to five seconds to finish before forwarding the destroy. If rapid recreations
  exhaust its semaphore reserve before it can prove the older pictures finished, it stops drawing rather than blocking the game.
  ImGui menus, HUD, windows and world-face batches use 200-nit paper white on HDR10 (sRGB decoded to linear, converted
  to Rec.2020 and PQ encoded) and floating-point extended-linear sRGB (scRGB, where 1.0 is 80 nits). SDR uses the
  original shaders unchanged; alpha stays coverage. HDR render-texture captures keep their existing output encoding
  when drawn, rather than being converted a second time.
  HDR10 still blends PQ-encoded values directly, so translucent areas and anti-aliased edges are approximate rather
  than linear-light blends; scRGB blends in linear light.
- Work under the overlay (kiln.screen) is called only while it says it has something to do; otherwise the present reads one counter.
- No wheel open: the wheel costs one atomic read per frame and per input message.
- A middle or side button or wheel message (and its raw record) looks for its twin among at most 32 waiting presses,
  only while a key subscriber takes mouse presses (Kiln.Ui does); motion and the left and right buttons cost nothing new.
- No `subscribe_window_input` subscriber: one relaxed atomic read per window message. With one, a record per key,
  button or focus message, handed over on the window thread. `is_item_clicked` costs nothing unless a
  window asks. With a wheel open it is one more ImGui window with a few shapes.
- When `vulkan-1.dll` is not loaded yet at kiln.ui's start (the usual case), kiln.ui hooks `LoadLibraryExW` (under CrossOver on a Mac also `LoadLibraryW` and `LoadLibraryA`, whose loads do not go through it there) and keeps
  the hook: after every load that gave a module it makes or repairs its Vulkan hooks and, once an XInput library is
  there, its gamepad hook. The game's own load runs first and under no lock of Kiln's, so loads on several threads
  never wait for each other because of Kiln, and a load that fails keeps its error (`native/services/ui/load_hook.h`;
  `native/services/ui/tests/test-load-hook-wine.sh` runs the hook in a Windows process under Wine, no game).
- Under Wine and Proton, which Vulkan functions kiln.ui hooks goes by what the prefix's `vulkan-1.dll` is, and
  `kiln.log` says which on one line (`ui: Vulkan under Wine: ...`): Wine's own, the usual case (hooks on its exports);
  Wine's own with other functions behind the resolvers, as under CrossOver (the resolvers too); or a real Vulkan loader
  that the player's setup put there, for example for ReShade (the resolvers too, as on Windows). Why each needs what it
  gets: [client-render.md](../re/client-render.md#under-proton).
- `KILN_UI_DISABLE=1` turns the whole UI service off (the service is then unavailable). It also turns off the progress window of the
  early step (`kiln.progress`, [eml.md](eml.md#what-you-see-while-it-runs)).
- The game-UI hooks cost one check per UI frame and per menu-entry call (a return-address compare); entries draw only
  while their menu is open. `KILN_NO_MENU_LOAD=1` keeps the mods' load at the first world step.

## The contract (dev.27)

Kiln.Ui follows [the API contract](modding/contract.md) as far as it applies. It is a game-client service: `Ui` (with
`Ui.Screens`, `Ui.Menus`, `Ui.Crafting`), `Hud`, `Render`, `KeyBindings`, `UiDraw`, `RenderDraw` and `WorldDraw` are
`[ClientOnly]`; on a dedicated server their calls draw nothing and answer null or false, as before.

- **Capabilities.** `kiln.ui`, `kiln.render` and the client's sigdb features (`ui.screens`, `ui.main_menu`,
  `ui.menu_page`, `ui.menu_page_sound`, `ui.system_menu`, `ui.crafting`, `ui.error_popup`, `ui.language`, `ui.popups`,
  `ui.item_viewer_popup`, `render.camera`), lowered by Kiln.Ui when their service is not loaded. No member throws for a missing capability, so
  none carries `[RequiresCapability]`; the `Available` properties answer as before.
- **Threads.** `UiDraw` is `[RenderThread]` (it exists only inside a draw callback). `Ui.Screens.Current`,
  `Render.Camera`, `Hud.Toast`, `HudLine.Text`, `UiWindow.Open`, `MenuEntry.Text` and `StatusLines.Set` are
  `[AnyThread]`, as their docs said.
- **Events.** `Ui.Screens.Changed` (the game's UI thread, at once) and `ScreenChangedEvent` (the bus, tick thread, one
  step later) are two deliveries of one native callback, not two sources; both stay.

## Overlay startup crash guard

Before Vulkan hooks are installed, Kiln writes a versioned record to
`kiln/state/overlay-start.guard`. It records hooks installed, instance seen, device seen,
swapchain created, the overlay's first draw, and completes once the overlay's frames have been presented for a while: 60 presents with the
overlay drawn, or a 20 second window after the first in which the game presented at least 60 frames (watched window
after window while it presents fewer, as during loading). Since 0.2.0-dev.29.18; before, the first present with the
overlay drawn completed it, so a game that died a few frames later was not caught. When the overlay's drawing turns
off during a session because its own work failed ([below](#when-the-overlay-fails-during-a-session); not for a present
from a queue Kiln does not draw on, which comes before any work of its own), the record is armed again: a game that
closes before it has presented 60 more frames in a 30 second window counts as an interrupted attempt. A game that goes
on presenting does not, and neither does a normal exit (exit code 0). kiln.ui sees that in its `on_unload`, one of
Kiln's own exit steps: under Wine, and since 0.2.0-dev.29.18 on native Windows too (only kiln.json
`"unloadAtExit": "off"` turns it off). That the game's own quit on Windows ends with exit code 0 is not confirmed yet;
where it does not, a quit during the overlay's first drawn frames (about a second at 60 frames a second), or in the 30
seconds after it failed, counts as an interrupted attempt: one start without the overlay, then it tries again. After
the normal exit nothing writes the record any more, so a failure or a first draw on another thread in the moment
before the process ends cannot arm it again.
Each record is written (a temporary file, then a rename) before the stage goes on, and forced to the disk
on a thread of its own, never on the game's present call: a game that dies loses nothing it already
wrote.
A game that ends before then in any other way (a crash, a hang that was killed) counts as an interrupted attempt: the
cost is one start without the overlay.

A start whose overlay draws nothing yet (Kiln's menu and mods' windows closed) counts as fine once the game has
presented 60 frames through Kiln's hooks in a 30 second window after its swapchain, or exits normally; the overlay's
first draw arms the record again. Since 0.2.0-dev.30.2 those windows repeat until one has its 60 frames: a start whose
first frames stall (ReShade's Vulkan layer kept with `--keep-vulkan-layers` compiles its effects there, a slow first
load) counts as fine once the game presents normally. Before, the one window after the swapchain was all: such a start
stayed an attempt for its whole session, and any end of it that was not a normal exit read as a death at the overlay's
start. The overlay's first draw is the first present on which Kiln's drawing does work of its own (its Vulkan
resources, ImGui, its frame, its submit), not a present Kiln got no further on (no swapchain or device of its own seen,
a queue it does not draw on). A start that died after its swapchain was made but before that first draw (stage
"swapchain created") did none of the overlay's own work: since 0.2.0-dev.30.2 it guards the one start after it and
never counts towards the lock below; kiln.log says "before Kiln's overlay drew anything".

A game that stalls after the overlay's first frame is not an overlay failure (since 0.2.0-dev.32.8). The case: the
overlay drew and presented its first frame, then the game froze in Wine/Xwayland's swapchain (`vkAcquireNextImageKHR`
returning `VK_TIMEOUT`; the game froze the same way with Kiln not loaded), and the player killed it. Before, the record
still read "the overlay's first draw", so two such kills turned the overlay off ("it failed twice") until the record was
deleted. Now the guard judges each 20 second window after the overlay's first frame. A window in which the game
presented no frame at all, and in which none of Kiln's drawing began or was still running, means the game itself
stalled. The record moves to stage "the game stalled after the overlay's first frame", and kiln.log warns "the game has
stalled ... if the game is closed or ends while it is stuck, that is not counted against Kiln's overlay". A start that
ends at that stage is neither counted nor guarded. The next start keeps the failure history as it was, and kiln.log then
says "during the last start the game stalled after Kiln's overlay had presented its first frame ... it is not counted as
an overlay failure". The overlay's next draw moves the record back to "the overlay's first draw" before any of its work,
and so does its drawing turning off for a failure of its own. So a crash in Kiln's drawing after a stall still counts,
and kiln.log says "Kiln's overlay draws again after the game's stall". A window with frames in it ends the stall too,
since each frame went through Kiln's present hook: kiln.log says "the game presents frames again after its stall". These
still count as before:

- a death during the overlay's first draw, before its first frame is presented;
- a death in any window with frames in it: quickly after the first frame, while the game loads slowly, or while Kiln's
  overlay draws;
- a window without frames because Kiln's own drawing never returned.

Two such deaths at the first draw still keep the drawing off. A stall is noticed after one whole window without a
frame: 20 to 40 seconds after the game's last frame. A game killed sooner counts as before. The limits: the guard sees
the game's frames, Kiln's draws and whether a draw is running, nothing else. So a hang of Kiln's own outside its drawing
reads as the game's stall too: Kiln's GPU work that hangs the device after its submit (the game's next frames never
come), or the game's present call stuck in Kiln's hook before the drawing (a mod's work before the overlay, the wait for
Kiln's lock). A death in the first frames after a stall, before that window ends, is not counted either. If the game
stalls this way at every start and the log names the stall each time, turn the overlay's drawing off in Kiln's settings
(kiln.json `ui.overlay` "off") to see whether the game still stalls without it.

On the next start only overlay drawing steps aside. Keys, native game-menu rows and
`kiln.ui.tick` remain available. The Mods entry opens no menu then: it shows the reason as its caption in the game's own
menu (until 0.2.0-dev.33.4 the log line said "the Mods menu still work", which was not so). The drawing capability rows in
`kiln/state/capabilities.json` carry the reason. The log says:

> ui: the game closed during the last start while Kiln's overlay was starting (stage: instance seen); the overlay's drawing stays off for this start, and the next start tries it again; key bindings and mods' own rows in the game's menus still work; Kiln's menu, windows and HUDs do not show, and the Mods entry shows why instead of opening a menu

The stage varies. When detected it adds:
“NVIDIA Streamline (a frame generation mod) is installed; it wraps the same graphics calls”.
This is a likely conflict, not proof of the crash's cause.

The start after a guarded start tries the overlay again, however long the guarded start ran and however it ended. With
the drawing off Kiln installs none of its Vulkan hooks, so the guarded start arms no attempt of its own, and its end
(a quick quit from the main menu, or a crash) says nothing about the overlay. The warning above says "the next start
tries it again" unless something else keeps the drawing off then too (automatic Streamline or OptiScaler protection,
`KILN_UI_OVERLAY=0`, kiln.json `ui.overlay` "off"); those still take precedence. `KILN_UI_OVERLAY=1` and (since
0.2.0-dev.31.25) kiln.json `ui.overlay` "on" draw despite a guarded or locked record, at the player's own risk: the
warning names both, and [Drawing it anyway](#drawing-it-anyway-kilnjson-on-and-kiln_ui_overlay1) says what the guard
does then. Until 0.2.0-dev.29.18 a guarded start had to
run a minute for that: one that ended sooner left the next start guarded too, and so on at every start, until the
record was deleted. Such a record gets its new attempt at the first start of 0.2.0-dev.29.18. The record keeps the
first interrupted attempt: a second one at the same stage (any stage but "swapchain created") keeps the drawing off at every start (a normal exit does not
change that) until the record is deleted or Kiln is updated. Since 0.2.0-dev.29.19 the record notes the Kiln
version that wrote it, and a record of another version (an update, also going back to an older one) or one without
a version (every Kiln before 0.2.0-dev.29.19) starts fresh at the next start: its attempts, its lock and its
wrapper-change recovery are cleared, and `kiln.log` says "Kiln was updated since the record was written". A Kiln
before 0.2.0-dev.29.19 cannot read the new record; it starts without it (it tries the overlay) and logs that it could
not understand the file. To re-enable it, close the
game and delete `kiln/state/overlay-start.guard` (or draw anyway with kiln.json `ui.overlay` "on" or `KILN_UI_OVERLAY=1`,
which leave the record as it is). The record is one line, `5 <phase> <stage> <failed stage> <failures>
<wrapper retry> <Kiln version> <wrappers>` (`-` for no version; format 4, from 0.2.0-dev.30.2, has no stalled stage,
its stage 6 is the frames presented; format 3, from 0.2.0-dev.29.19, has no first-draw stage, its stage 5 is the frames
presented; format 2, before 0.2.0-dev.29.19, has no version; a Kiln before 0.2.0-dev.30.2 cannot read format 4, one
before 0.2.0-dev.32.8 cannot read format 5, and they start without the record);
phase 0 is complete, 1 an attempt (the overlay starting, or a start that died during it),
2 a guarded start, 3 a guarded start that exited normally, 4 locked; stage 0 is before hooks, 1 hooks installed,
2 instance seen, 3 device seen, 4 swapchain created, 5 the overlay's first draw, 6 the game stalled after the overlay's
first frame, 7 the overlay's frames presented. Removing a detected graphics wrapper
also permits a new attempt, as does adding or replacing one. The guard compares the paths,
sizes and the first and last 64 KiB of `sl.interposer.dll`, `dxgi.dll`, `ReShade64.dll`,
`opengl32.dll`, and `powrprof.dll` directly in the game folder or its `Streamline/` folder, and OptiScaler's DLL when
it is found ([OptiScaler](#optiscaler)).
Loaded Streamline and ReShade copies also count, once per file; loaded Windows system copies
of dxgi/opengl32/powrprof do not. The game's `nvngx_dlss.dll` and leftover Streamline helpers
do not count as wrappers. It does not scan arbitrary subfolders. Older presence-only guard
records get one fresh attempt after this update. Only one wrapper-change recovery is allowed
until an overlay frame succeeds; further changes keep the failure history. Timestamp-only
changes do not grant a recovery. A same-size replacement that changes only unsampled bytes
may need the guard deleted manually. Unknown/unreadable records permit normal startup. File errors are logged once
and do not prevent startup. This guard does not make Streamline and the overlay compatible.


## When the overlay fails during a session

Since 0.2.0-dev.29.18 the first failure of the overlay's own Vulkan work turns its drawing off for the rest of the game
session, and every present after it goes on as the game made it. Kiln does not try again in that session; the next
start does. The failures are: the overlay's submit fails, its resources or ImGui cannot be made, a Vulkan call of
ImGui's backend fails (including out of graphics memory), the overlay faults, and a present that comes from a
queue Kiln cannot draw on. An allocation failure stops the backend immediately: partial, unsubmitted resources are
freed, with no further recording, submit or queue/device idle wait. Resources already in flight stay until the game's
own device teardown, even if a swapchain is replaced or destroyed first. kiln.log says it once:

> ui: Kiln's overlay drawing is off for the rest of this game session: its Vulkan submit failed; vkQueueSubmit of the overlay's frame returned -13 (VK_ERROR_UNKNOWN) on queue family 0. The game's frames go on as the game made them (Kiln hands each present on untouched); key bindings and mods' own rows in the game's menus still work; Kiln's menu, windows and HUDs do not show, and the Mods entry shows why instead of opening a menu. The next start tries the overlay again

From then on it is the [drawing-off](#frame-generation-mods-and-drawing-off) state for this session: nothing of
Kiln's takes the game's keyboard or mouse (an open Kiln menu closes; a Kiln text field, the Mods page or a wheel lets
go at once, so key bindings see no typing and Escape reaches the game), the Mods entry shows "Mods: the overlay's
drawing is off: <reason>", `Ui.Status.Error` carries the same text, and the drawing
capability rows (`ui.windows`, `ui.draw`, `ui.menu_page`, `render.draw`, `kiln.screen`) turn unavailable with it.

When `VK_EXT_memory_budget` and Vulkan's memory-properties query are available, Kiln checks the selected heap's free
budget before each large font/image, staging or draw-buffer memory allocation, using the driver's size and memory-type
requirements. Host-visible staging and draw buffers are not charged to unrelated VRAM on discrete GPUs; on integrated
GPUs they may share the image's heap. The budget is a hint, not a wall: an allocation may go up to
`max(256 MiB, heap size / 8)` over what the budget has left (since 0.2.0-dev.32.29; a 4 GB card the game fills had
nothing left, and every Kiln menu was off). Only beyond that does drawing turn off, with the needed/free/allowed byte
counts in kiln.log before that memory allocation. kiln.json `"ui": {"overlayMemoryCheck": false}` or
`KILN_UI_MEMORY_CHECK=0` turns the check off ([client.md](client.md), with its risk). Missing or zero budget data does not disable drawing. Readings can
change, so allocation failures are still handled the same way.
Once per start kiln.log also names the GPU and device-local memory size, and the layer names seen in the game's Vulkan
create infos. Implicit or other loaded layers not exposed in those infos are reported as unknown, not assumed absent.

The present queue. Kiln's frame is submitted on the queue the game presents from, in the same call. Kiln draws only on
a queue the game got (`vkGetDeviceQueue`, `vkGetDeviceQueue2`) whose family has graphics. Frame generation presents
from queues of its own: OptiScaler's (its nightly builds since October 2026) adds them to the game's device while it is
made, a present queue in the family with the fewest abilities that can present (a compute or transfer family on most
GPUs) for FSR frame generation, a graphics queue of Streamline's for DLSS frame generation, and its thread presents both
the game's frames and the generated ones there, through Kiln's present hook. A queue handed out while the device is
being made is a tool's (the game can only ask once its `vkCreateDevice` returned), unless the game asks for it too
afterwards; Kiln does not draw on a tool's queue, whatever its family. Until 0.2.0-dev.29.18 Kiln did not know such a
queue and drew for the game's first queue family: its submit (and ImGui's texture upload before it) went to a queue of
another family. In the player's report it failed with `VK_ERROR_UNKNOWN` and the game died right after (inbox 80; the
most likely cause, not yet confirmed on that PC). Now kiln.log says how many queues a tool handed out when the device is
made, Kiln draws nothing on them, and says so (since 0.2.0-dev.33.4 with the tool's name and what to do, and not offering
the "draw it anyway" switch, which cannot draw there; [OptiScaler and frame generation](#optiscaler-and-frame-generation)):
the Mods entry reads "Mods: the overlay's drawing is off: OptiScaler's frame generation is on (turn it off in OptiScaler.ini
for Kiln's overlay)" (next to Streamline: "Streamline's frame generation presents from its own queue (turn it off for
Kiln's overlay)", with another tool: "frame generation presents the game's frames from its own queue (turn it off for
Kiln's overlay)"), and kiln.log says the queue and its family, and that the next start does the same while frame generation
is on:

> ui: Kiln's overlay drawing is off for the rest of this game session: OptiScaler's frame generation is on (turn it off in OptiScaler.ini for Kiln's overlay); the game's frames are presented from a queue a tool under Kiln added to the game's device while it was being made (queue family 2, which cannot draw): OptiScaler is installed next to the game, and its frame generation presents the game's frames and its own from its own thread and queue, where Kiln's overlay does not draw, whatever kiln.json ui.overlay says; for Kiln's overlay, set FGInput and FGOutput under [FrameGen] in OptiScaler.ini to auto (frame generation off, its upscaling stays). The game's frames go on as the game made them (Kiln hands each present on untouched); key bindings and mods' own rows in the game's menus still work; Kiln's menu, windows and HUDs do not show, and the Mods entry shows why instead of opening a menu. The next start does the same while frame generation is on, and draws the overlay when it is off

Pre-overlay subscribers (kiln_ui.h) are not called for such a present either.

A present from a queue Kiln did not see the game get (another tool's patch on `vkGetDeviceQueue` that does not pass
the call on to Kiln's, say), or saw handed out only while the device was being made, does not turn the drawing off by
itself: Kiln looks it up once among the queues the game asked for when it made its device (the `VkDeviceCreateInfo`
Kiln's `vkCreateDevice` hook saw), with the real `vkGetDeviceQueue`. One of those is the game's own and is drawn on with
its own family, as before 0.2.0-dev.29.18. kiln.log says so once ("ui: the game presents with a queue Kiln did not see
it get; ... it is there: the game's own"). A queue a tool added under Kiln is not among them (OptiScaler adds create
infos for its own queues, or raises a family's count), and Kiln does not draw on it. A device Kiln did not see being
made (taken over at its swapchain) has no create info to look in: there Kiln draws only with the queues it saw handed
out, as before.

The semaphores. When Kiln's frame goes in, its submit waits on the game's semaphores and signals Kiln's own, and the
present waits on Kiln's. When it does not go in, or its submit fails, the present goes on with the game's own
semaphores, untouched: Vulkan leaves the semaphores of a submit that failed for lack of memory as they were (or
reports the device lost). `VK_ERROR_UNKNOWN` comes with no such promise, which is why Kiln checks the queue before it
submits and draws no more after any failure. A fault after Kiln's submit went in still presents on Kiln's semaphore.
Each semaphore is signalled once and waited on once (`native/services/ui/vk_present.h`, host test
`tests/vk_present_test.cpp`).

## Frame generation mods and drawing off

When `sl.interposer.dll` is loaded, or installed directly next to the game or under
`Streamline/`, Kiln automatically disables its Vulkan overlay drawing before installing
any Vulkan hooks. No first crash is needed. The log explains the choice and the override.

- `KILN_UI_OVERLAY=0`: drawing off; keep keys, native menu rows, game UI state and UI ticks.
- kiln.json `"ui": {"overlay": "off"}` (since 0.2.0-dev.29.18; the launcher's Settings, Advanced, Kiln's file, "Kiln's
  overlay"): the same as `KILN_UI_OVERLAY=0`, for Windows, where Steam's launch options cannot set an environment
  variable for the game. `"auto"`, the default, lets Kiln decide as above. Read at the game's start (top level only, not
  in a side section). `KILN_UI_OVERLAY`, where it is set, wins over it. The Mods entry then reads "Mods: the overlay's
  drawing is off: turned off in Kiln's settings (kiln.json ui.overlay)".
- `KILN_UI_OVERLAY=1`: try drawing even with Streamline or a guarded/locked record. This
  can crash; the crash guard still records this attempt.
- kiln.json `"ui": {"overlay": "on"}` (since 0.2.0-dev.31.25): the same as `KILN_UI_OVERLAY=1`, for Windows players
  ([Drawing it anyway](#drawing-it-anyway-kilnjson-on-and-kiln_ui_overlay1)).
- Unset (or another value): automatic choice, including crash-guard protection.
- `KILN_UI_DISABLE=1`: turn the whole UI service off; wins over both overlay switches.

The `KILN_UI_*` switches are environment variables; `ui.overlay` is the one kiln.json setting among them.
For Steam on Linux, set the variable in the game's launch options (`KILN_UI_OVERLAY=0 %command%`); on Windows use
`ui.overlay`. Remove the old `KILN_UI_DISABLE=1` workaround to keep keys and menus.

With the drawing stepping aside for Streamline or OptiScaler, the Mods entry's reason names the setting that draws it
anyway: "Mods: the overlay's drawing is off: NVIDIA Streamline is installed (kiln.json ui.overlay "on" draws it
anyway)" (OptiScaler's own-menu reason ends the same way; its frame-generation reason says "turn it off in OptiScaler.ini for
Kiln's overlay" instead, because the setting cannot draw there). `Ui.Status.Error` and the drawing capability rows carry
the same text.

With the drawing off for any of these reasons, or stepping aside for Streamline or OptiScaler, kiln.log names it in one
line at the start ("ui: Kiln's overlay drawing steps aside for NVIDIA Streamline (sl.interposer.dll, a frame generation
mod): ... the Mods entry shows the game's own Mods rows ..."), and the Mods entry and the menu key never open Kiln's
menu: they toggle the entry's caption ("Mods: <reason>") in the game's own menu. A frame generation queue found during a
session names OptiScaler or Streamline in its line too when one of them is installed.

Drawing off preserves the game's Mods entry and mods' native menu rows, including scrolling,
keyboard/mouse/wheel bindings and native input subscriptions, game screen/language/crafting
state, camera reads/projection and `kiln.ui.tick`. Mod loading and audio's UI-frame drain
can therefore run at the menu. Input discovery finds the process's visible game window
without a Vulkan surface. An invisible window, wheel or screen never captures the game.

Windows and full mod screens stay closed; their Show/Open calls do not throw. The reason
is in `Ui.Status.Error` and the unavailable `ui.windows` row. HUDs, toasts, draw callbacks,
render-frame drawing, images, radial wheels and swapchain screen effects cannot draw.
`ui.draw`, `render.draw` and `kiln.screen` report unavailable with the same reason;
`kiln.ui` and `kiln.render` remain available. The camera hook is independent of drawing.

The existing full Mods page uses ImGui even though it occupies the game's Credits page
slot. In drawing-off mode the Mods action instead toggles its native menu caption to show the drawing-off reason; it does not open an empty page or take input. Full mod-manager tabs and config
windows need drawing; `ui.menu_page` reports unavailable. This fallback status and the
capability rows explain the degraded state. The length and layout of the fallback caption need a real-game check.

This mode avoids Kiln's Vulkan interception. It does not make Streamline and Kiln's drawing
compatible. Prefer automatic drawing off for frame generation; use the force-on switch only
when intentionally testing coexistence.

### Drawing it anyway: kiln.json "on" and KILN_UI_OVERLAY=1

Since 0.2.0-dev.31.25 (asked for by Soligna, Nexus 301: HUD mods such as Grimoire did nothing next to a Streamline
frame generation mod) the player can have Kiln's overlay drawn where Kiln would step aside. Trading stability for
function is the player's choice, made visibly; Kiln never makes it for them.

**How to switch it on.**
- **In the launcher** (Windows and Linux): next to the NVIDIA Streamline banner on the Play page, or under the lines at
  the top of Settings, Graphics, switch on **Draw Kiln's overlay anyway (may crash at start with frame generation)**. It
  is offered when NVIDIA Streamline is in the game folder (`sl.interposer.dll` there or in `Streamline/`) or OptiScaler's
  own ini makes Kiln step aside, and in Settings, Graphics also while the setting is on with neither there, so it can be
  switched off again. On writes `"ui": {"overlay": "on"}` into the game's `kiln/kiln.json`; off removes the key (Kiln
  decides again). Settings, Advanced, Kiln's file, "Kiln's overlay" offers the same three values (auto, off, on).
- **By hand:** in `<game folder>/kiln/kiln.json` (Windows: for example
  `C:\Program Files (x86)\Steam\steamapps\common\Enshrouded\kiln\kiln.json`; Linux and the Steam Deck: the same file
  in the game folder under `~/.local/share/Steam/steamapps/common/Enshrouded/`), add `"overlay": "on"` to the `"ui"`
  section, top level, for example `{ "ui": { "overlay": "on" } }`. The value is exact (`"on"`, not `"ON"` or `true`;
  anything else is Kiln deciding). It applies from the next game start.
- **On Linux** `KILN_UI_OVERLAY=1 %command%` in Steam's launch options does the same for that game.

**What wins.** `KILN_UI_DISABLE=1` (the whole UI service off), then `KILN_UI_OVERLAY` where it is set to `0` or `1` (one
character), then kiln.json `ui.overlay` ("off" or "on"), then Kiln's own decision (the crash guard, Streamline,
OptiScaler). So `KILN_UI_OVERLAY=0` keeps the drawing off whatever kiln.json says, and `KILN_UI_OVERLAY=1` draws with
`"off"` in it.

**What "on" does: exactly what `KILN_UI_OVERLAY=1` does.**
- The overlay draws next to NVIDIA Streamline, next to OptiScaler with its own menu, and after a start the crash guard
  counted (guarded or locked). Next to OptiScaler's frame generation Kiln tries too, and its drawing turns off at the
  first present, because the game's frames are presented from OptiScaler's own queue, where Kiln cannot draw
  ([OptiScaler and frame generation](#optiscaler-and-frame-generation)): the switch cannot help there.
- The crash guard keeps recording: the attempt is written before Kiln's first Vulkan hook, as any other, and a death in
  it is counted at the next start (the first one guards, a second one at the same stage locks). But while the switch is
  on, that next start draws again anyway; kiln.log warns "ui: kiln.json ui.overlay "on": trying overlay drawing despite
  an interrupted start; the crash guard records this attempt" (or "despite Streamline", "despite OptiScaler's own
  overlay"). **So "on" does not stop a crash loop by itself:** if the game closes at start with it, switch it off in the
  launcher (or remove the key). Without the switch, the record's state holds again: a guarded record leaves one start
  off, a locked one keeps the overlay off until the record is deleted or Kiln is updated, and Streamline and OptiScaler
  make it step aside as before. Sixty frames presented with the overlay drawn complete the record and clear its history.
- During a session nothing changes: the overlay's first failure (its submit, its resources, a fault, a present from a
  queue Kiln cannot draw on) turns its drawing off for that session
  ([When the overlay fails during a session](#when-the-overlay-fails-during-a-session)).
- Kiln's graphics tools do not follow it: the frame cap, the DLSS settings and the upscaler swap still step aside for
  Streamline and OptiScaler ([graphics.md](graphics.md#living-next-to-other-tools)); the readout draws with the overlay.
- kiln.log names the switch that decided ("kiln.json ui.overlay "on"" or "KILN_UI_OVERLAY=1"); next to OptiScaler:
  "ui: OptiScaler is installed (dxgi.dll) with OverlayMenu=auto (on), no frame generation in OptiScaler.ini; kiln.json
  ui.overlay "on" decides for Kiln's overlay".

**What to expect next to NVIDIA Streamline** (read from Streamline's SDK, Kiln's code and the 29.x reports, not yet seen
on a PC with frame generation). Streamline's `sl.interposer.dll` stands in for the Vulkan loader: it exports the Vulkan
functions and loads the real `vulkan-1.dll` itself. With DLSS frame generation the game draws into Streamline's own
images, and Streamline's thread presents the game's frame and the generated ones on a graphics queue it added to the
device. Where Kiln draws depends on how the mod puts Streamline in front of the game:
- When the game uses Streamline as its Vulkan loader, Kiln's hooks on the real `vulkan-1.dll` sit under Streamline:
  Kiln's present hook runs in Streamline's present thread and draws on every frame shown, the generated ones too. The
  overlay is then sharp on every frame, and it costs one overlay frame per shown frame (two with 2x frame generation),
  inside Streamline's frame pacing. The readout's frames a second then count shown frames.
- When Kiln's hooks end up in front of Streamline, Kiln draws on the game's own frames only, before frame generation:
  the generated frames are made from frames with Kiln's windows in them, and moving text or HUDs may wobble or ghost
  between them, as the game's own HUD can.
- When Streamline presents from a queue Kiln saw handed out while the device was being made, Kiln does not draw on it:
  the drawing turns off for the session with "Streamline's frame generation presents from its own queue (turn it off for
  Kiln's overlay)" in kiln.log and the Mods entry, as with OptiScaler's frame generation.
- The crash at start that made Kiln step aside in 0.2.0-dev.29 happened while Kiln brought up its Vulkan hooks; its
  cause was never confirmed. 0.2.0-dev.29.18 removed one possible cause (Kiln drew, and uploaded its textures, on a
  queue of a family it had not made them for). If it still happens, the crash guard records it and the next start says
  so in kiln.log.

Code: `native/services/ui/overlay_setting.h` (the setting), `overlay_guard.cpp` (`overlay_guard_start`: the choice, the
guard, the lines); host tests `tests/overlay_mode_test.cpp`, `tests/overlay_guard_host_test.cpp` (one sequence with each
switch next to Streamline must leave the same records); the launcher's switch `launcher/src/components/OverlayAnyway.tsx`.

## When Kiln's menu does not show

Since 0.2.0-dev.30.2 the Mods entry (and the menu key) also checks that Kiln's menu reaches the screen. When it opens
Kiln's menu in the overlay (or the Mods page in the main menu) and no frame of the overlay is drawn and presented within
about a second (longer while the overlay is still making a frame, its first with ImGui and the menu starting, up to five
seconds), Kiln's menu falls back to the game's own Mods rows, as with the drawing off: the entry reads
"Mods: Kiln's overlay did not appear", nothing of Kiln's takes the game's input for the menu, and kiln.log says once:

> ui: Kiln's menu was opened, but no frame of Kiln's overlay was drawn and presented in the 1000 ms after (the game presented 40 frames through Kiln's hooks meanwhile): the Mods entry shows the game's own Mods rows instead, as with the overlay's drawing off, and opens Kiln's menu again once a frame of the overlay was presented

Another layer on the game's presents can keep Kiln's frames from the screen (reported with ReShade's Vulkan layer kept).
Once a frame of the overlay was drawn and presented since (a toast, a mod's HUD), the next click opens Kiln's menu in
the overlay again. Before 0.2.0-dev.30.2 nothing checked: the Mods entry opened a menu that could not be seen, and it
held the game's mouse and keys until Escape. Host test: `native/services/ui/tests/overlay_guard_host_test.cpp`.

## OptiScaler

[OptiScaler](https://github.com/optiscaler/OptiScaler) (an upscaler and frame generation tool; a player reported
Kiln's menu missing next to it on Nexus in November 2026) installs as a proxy DLL in the game folder. Since 0.2.0-dev.29.18 Kiln recognises it and
decides about its overlay's drawing before any Vulkan hook, from OptiScaler's own settings:

| OptiScaler.ini | Kiln's overlay drawing |
|---|---|
| `[Menu] OverlayMenu=auto` or `true` (OptiScaler's default), or no OptiScaler.ini | off, on its own, as for Streamline |
| `[FrameGen]` with an `FGInput` and an `FGOutput` other than `nofg`/`auto`, with its menu on or off | off, on its own; `ui.overlay` "on" cannot draw there ([why](#optiscaler-and-frame-generation)) |
| `[Menu] OverlayMenu=false`, no frame generation | on, next to OptiScaler |

Frame generation needs both keys: OptiScaler drops an input without an output, and makes none for an output without an
input. `[FrameGen] Enabled` does not matter: it only switches frame generation while it runs, and its own present queue
and stand-in swapchain are there with `Enabled=false` too.

`KILN_UI_OVERLAY=1` and `KILN_UI_OVERLAY=0`, and kiln.json `ui.overlay` "on" and "off" where the variable is not set,
win over both, as everywhere ([Drawing it anyway](#drawing-it-anyway-kilnjson-on-and-kiln_ui_overlay1)). Drawing off keeps what
[drawing off](#frame-generation-mods-and-drawing-off) keeps: keys, the Mods entry (its caption then reads
"Mods: the overlay's drawing is off: OptiScaler's own overlay menu is on (kiln.json ui.overlay "on" draws it anyway)",
or, with frame generation set, "... OptiScaler's frame generation is on (turn it off in OptiScaler.ini for Kiln's
overlay)": no "draws it anyway" there, since it does not), mods' native menu rows and `kiln.ui.tick`. The
capability rows and `Ui.Status.Error` carry the same reason. kiln.log says which file is OptiScaler, what its ini sets,
and how to get Kiln's overlay:

> ui: OptiScaler is installed (winmm.dll) with OverlayMenu=auto (on), no frame generation in OptiScaler.ini: it draws its own overlay in the game's presents and opens its menu with Insert, so Kiln's overlay drawing steps aside (key bindings and mods' own rows in the game's menus still work; Kiln's menu, windows and HUDs do not show, and the Mods entry shows why instead of opening a menu). For Kiln's overlay, set OverlayMenu=false under [Menu] in OptiScaler.ini and leave FGInput and FGOutput under [FrameGen] at auto (OptiScaler's menu and frame generation off, its upscaling on), or kiln.json ui.overlay "on" (or KILN_UI_OVERLAY=1) to try both at your own risk

With its menu off and frame generation set:

> ui: OptiScaler is installed (winmm.dll) with OverlayMenu=false, frame generation set (FGInput=upscaler, FGOutput=fsrfg) in OptiScaler.ini: with frame generation the game's frames are presented from OptiScaler's own queue and swapchain, where Kiln cannot draw, so Kiln's overlay drawing steps aside (key bindings and mods' own rows in the game's menus still work; Kiln's menu, windows and HUDs do not show, and the Mods entry shows why instead of opening a menu). For Kiln's overlay, set FGInput and FGOutput under [FrameGen] in OptiScaler.ini to auto (frame generation off, its upscaling stays). kiln.json ui.overlay "on" (or KILN_UI_OVERLAY=1) cannot draw next to frame generation

Why (from OptiScaler's source: release v0.9.5, commit 90d9568d, and master 2df7ad9f of 2026-11-17, which its nightly
builds come from; not yet seen on a PC with OptiScaler):

- OptiScaler's profile for `enshrouded.exe` loads `vulkan-1.dll` in OptiScaler's own DllMain, through ntdll
  (`LdrLoadDll`, not `LoadLibraryExW`), and patches its exports there. When OptiScaler loads with the game, as a proxy
  DLL does, that is before Kiln starts at the game's entry point, and Kiln's hooks go on top of OptiScaler's.
- With its overlay menu on, OptiScaler patches the game device's `vkQueuePresentKHR` and swapchain functions when the
  device is made, taking them from `vkGetDeviceProcAddr`: on Windows that is Kiln's wrapper, so OptiScaler patches
  Kiln's own present and swapchain functions. It draws its ImGui menu in every present and replaces the present's
  wait semaphores with its own; when its menu fails it returns `VK_ERROR_OUT_OF_DATE_KHR` without presenting.
- Both menus open with **Insert**. OptiScaler subclasses the game window and hooks raw input, the keyboard state and
  the cursor; while its menu is open it keeps keyboard and mouse from the game, and from Kiln.
- Frame generation for Vulkan is in master since 2026-10-13 (and so in the nightlies), not in 0.9.5. It is made with the game's device
  whenever `[FrameGen]` names an input and an output, with OptiScaler's menu on or off: OptiScaler.ini's own line
  under `[Menu]` ("without this option OptiScaler will disable all FG features") no longer holds for it. It adds
  queues of its own to the device, the game draws into FFX's stand-in swapchain, and FFX's thread presents the game's
  frames and the generated ones from its own present queue, through the present function Kiln handed out. Kiln cannot
  draw there ([When the overlay fails during a session](#when-the-overlay-fails-during-a-session)): should frame
  generation be on in a way OptiScaler.ini does not show, Kiln sees that queue at its first draw and turns its drawing
  off for the session before it submits anything.

With `OverlayMenu=false` and no frame generation OptiScaler makes none of the device, present or window patches, so
Kiln's overlay works as it does without OptiScaler. Its upscaling still works; set it up in OptiScaler.ini instead of
its menu. Under Wine or Proton, a `dbghelp.dll` in the game folder can lack functions needed to start .NET.
Kiln should supply those missing functions. If C# mods still fail to load with `0x8007013d`, update Kiln and check
the `clr` lines in `kiln.log`. When forcing `ui.overlay="on"` while OptiScaler's menu is active
and both default to `Insert`, rebind one menu key (for example `ShortcutKey=0x24` for Home in OptiScaler.ini, or Kiln's
Keys tab) or turn one overlay off.

Detection, by contents and never by a name alone (`dxgi.dll`, `winmm.dll`, `version.dll` and `dbghelp.dll` are ReShade's,
ShroudForge's, EML's and Shroudtopia's names too): a file under one of OptiScaler's names (those four, `d3d12.dll`,
`wininet.dll`, `winhttp.dll`, `OptiScaler.dll`, `OptiScaler.asi`) directly in the game folder, or a loaded module with
one of those names anywhere, is read when `OptiScaler.ini` is next to it (or it is named `OptiScaler*`), and is
OptiScaler when it names its `OptiScaler.ini` (ASCII or UTF-16). A game folder without OptiScaler.ini reads no extra
file. An OptiScaler.ini with no OptiScaler DLL next to it (an uninstall's leftover) changes nothing; kiln.log says so.
OptiScaler running without any OptiScaler.ini and under a proxy name is not recognised (OptiScaler ships its ini). The
launcher recognises it the same way: the Play page names it and what Kiln's overlay does next to it (since
0.2.0-dev.31.25 also that it is drawn anyway while the game's kiln.json has `ui.overlay` "on"), the support
report has a `optiscaler` finding with OptiScaler.ini (and OptiScaler.log when it writes one), and the Library leaves an
imported OptiScaler package out whole, as a tool that runs on its own.

What full coexistence with OptiScaler's own menu on would take, and why it is not done: Kiln would have to keep its
present hook below OptiScaler's whatever the order of patches (hook the device's own present function, as OptiScaler
does, instead of the loader's export and the `vkGetDeviceProcAddr` wrapper), follow the semaphore OptiScaler substitutes,
share the Insert key, and stay out of FFX's present thread with frame generation on. That is a rework of `vk.cpp`'s
Windows path that no test can check without OptiScaler in a real game.

### OptiScaler and frame generation

With OptiScaler's frame generation on, Kiln's overlay does not draw, and "Draw Kiln's overlay anyway" (kiln.json
`ui.overlay` "on") does not change that. The report (Nexus 301, DreamStare, 2026-12-14): with the switch on, kiln.log said
the game's frames are presented from a queue OptiScaler added while the device was made (queue family 2, which cannot
draw), and Kiln's drawing was off for the session. The question was whether Kiln can draw before frame generation takes
the frame. It cannot, as Kiln's hooks and OptiScaler's stand, and no small change to them would make it safe. The
reading below is OptiScaler's source (master `c8603e54`, 2026-12-13, files `OptiScaler/hooks/Vulkan_Hooks.cpp`,
`OptiScaler/framegen/IFGFeature_Vk.cpp`, `OptiScaler/framegen/ffx/FSRFG_Vk.cpp`) and Kiln's `vk.cpp`; it was not seen
on a PC with OptiScaler.

**Where each present goes with frame generation on:**
1. **The game's present call** goes to the function `vkGetDeviceProcAddr` handed out, which is Kiln's present function
   (Kiln wraps `vkGetDeviceProcAddr`). OptiScaler's `HookDevice` asked the same call for `vkQueuePresentKHR` and
   detoured the function it got (`DetourAttach(&o_QueuePresentKHR, hkvkQueuePresentKHR)`, `Vulkan_Hooks.cpp` 574-593), so
   OptiScaler's hook is the first code the game's present enters, and Kiln's present function is under it. (OptiScaler's
   own `vkGetDeviceProcAddr` hook hands out no present function of its own, 1942-1985.)
2. With frame generation on, `hkvkQueuePresentKHR` draws OptiScaler's own menu (when it is on), then calls `fg->QueuePresent` (1304,
   1410-1412), FFX's swapchain present (`FSRFG_Vk.cpp` 362-405): OptiScaler prepares the frame in the game's queue
   family (waiting on the game's semaphores) and FFX's present thread takes it. `o_QueuePresentKHR`, the path down to Kiln's
   present function, is not called on the game's thread. **Kiln's hook never sees the game's own present, on the game's
   graphics queue, while frame generation runs.**
3. **FFX's present thread** presents the real frames and the generated ones through `FGOutputQueuePresent`, which calls
   `o_QueuePresentKHR`: the path down to Kiln's present function (`Vulkan_Hooks.cpp` 274-279, 2100-2121; FFX's
   swapchain imports are pointed at the same functions: `FSRFG_Vk.cpp` 101-137). The queue it presents on is the one
   OptiScaler reserved for it while the device was made, in the family with the fewest abilities beyond presenting
   (`IFGFeature_Vk.cpp` 74-215), a compute or transfer family on most GPUs. That is the queue family 2 of the report.
   These are the only presents Kiln's hook sees, and none is on a queue Kiln can draw on.

**Routes looked at, and why none is built:**
- *Draw on FFX's present queue.* The report's family has no graphics, so a render pass cannot run there. Kiln does not
  draw on any queue a tool added while the device was made, whatever its family (the swapchain images, their layouts and
  queue-family ownership there are FFX's, and the queue is used from FFX's own thread).
- *Draw on the game's graphics queue from FFX's thread.* `vkQueueSubmit` needs the queue externally synchronised, and
  Kiln does not hook the game's submits, so it cannot hold the game's render thread off that queue. A submit from
  another thread, unsynchronised, can corrupt the game's queue.
- *Add a graphics queue of Kiln's own when the device is made.* Kiln would change the game's `VkDeviceCreateInfo` beside
  OptiScaler's own change to it, and still not know the sharing mode, layouts and ownership of FFX's swapchain images.
- *Draw before frame generation, on the game's own present.* This is the route the question points at, and the only one
  that fits Vulkan's rules: Kiln's frame goes on the game's queue, waits on the game's frame and the present waits on
  Kiln's. It needs Kiln's hook above OptiScaler's: a function the game calls that is not the one OptiScaler detours (a
  second present function handed to the game only, by the caller's module, with OptiScaler getting the other), Kiln
  tracking FFX's stand-in swapchain handle and its images (Kiln's swapchain hooks see only the real swapchain FFX
  makes), and taking the frame before OptiScaler's own menu draw and its frame preparation. The overlay would then be
  in the frames frame generation makes its generated frames from, so its text and HUDs ghost between frames, as
  Streamline's "in front" case above. It is a rework of `vk.cpp`'s Windows path (as the full coexistence with
  OptiScaler's menu above), whose order depends on which of Kiln and OptiScaler loads first, and no test here can check
  it without OptiScaler's frame generation in a real game. A wrong guess closes the game at start for everyone who
  switches "Draw anyway" on, so it is not built blind; it needs a PC with OptiScaler's frame generation.

**What the player sees instead** (0.2.0-dev.33.4; until then kiln.log said "key bindings and the Mods menu still work" and
the Mods entry said "draws it anyway" where it did not):
- The Mods entry reads "Mods: the overlay's drawing is off: OptiScaler's frame generation is on (turn it off in
  OptiScaler.ini for Kiln's overlay)", at the start when OptiScaler.ini sets frame generation, and at the first present
  when it shows only then. It does not offer "draws it anyway".
- kiln.log says which queue and family, that the switch changes nothing there, that key bindings and mods' own menu rows in
  the game's menus still work, that Kiln's menu, windows and HUDs do not show, that the Mods entry only shows the reason,
  and that the next start does the same while frame generation is on.
- With the switch on next to frame generation, kiln.log's OptiScaler line says at the start that the drawing turns off at the
  first frame whatever the switch says.
- The launcher's Play page note for OptiScaler with frame generation set says the same, and no longer offers the switch
  as a way to get Kiln's overlay. The switch's own hint (Play page and Settings, Graphics) says it cannot draw next to
  frame generation instead of "Kiln's windows, HUDs and Mods page show next to OptiScaler", the Graphics card's
  step-aside line says the readout does not show with the switch on or off, and the support report's summary says the
  overlay cannot draw there rather than "is drawn anyway" (`GameStatus.graphicsTools` `frameGen`). To get it: set `FGInput` and `FGOutput` under `[FrameGen]` in `OptiScaler.ini` to
  `auto` (frame generation off; OptiScaler's upscaling stays) and leave "Draw Kiln's overlay anyway" as it was.

Host tests: `native/services/ui/tests/overlay_guard_test.cpp` (the words), `overlay_guard_host_test.cpp` (the start with
each ini and switch), `vk_present_test.cpp` (the queues); the launcher's note: `crates/kiln-manage/tests/engines.rs`.

OptiScaler also hooks DLSS and has its own frame limiter: Kiln's own graphics tools (frame cap, DLSS settings) step
aside while it is installed, whatever its ini says; the readout stays where Kiln's overlay draws
([graphics.md](graphics.md#living-next-to-other-tools)).

The additive window size-constraints slot after v7 is described in the [UI service reference](services/ui.md).

## Captured item detail (Since 0.2.0-dev.30.5)

`Ui.Values.ItemDetail` reads **passive captures** of text and stat numbers the game constructed
for a panel it actually built. It does not compute a view on demand for every item in a bag or
chest. First use starts capture; **then inspect the item in the game's own panel**. Uninspected
items return `Ok=false`, a reason, and no snapshot. There is no `UiDraw.ItemDetail` panel in
this release: draw a name/id and the reason yourself when no capture exists, never invented
weapon damage, armor, perks or food effects.

```csharp
// A completed visible-slot snapshot, not a server InventorySlot.ItemEntity.
UiItemDetailResult result = Ui.Values.ItemDetail(slot.ClientEntity, slot.Item,
    level: slot.Level, rarity: slot.Rarity);
if (result.Snapshot is { } detail)
    foreach (var line in detail.Lines)
        UseGameText(line.Text); // Value is optional metadata, not a number to append again.
else
    UseFallback(slot.Item, result.Reason); // Names/known slot metadata only; no computed stats.

// Latest inspected matching type variant, without a dummy entity argument:
var variant = Ui.Values.ItemDetail(itemId, level: 25, rarity: ItemRarity.Rare);
```

`ItemDetail(EntityId entity, ItemId item = default, int? level = null, ItemRarity? rarity = null)`
requires a **client presentation entity**, such as `VisibleSlot.ClientEntity`. Never pass an
arbitrary server inventory entity: numeric equality is not proof of client identity. An exact
entity query cannot borrow another instance's panel. For stacks without a client entity, use
the item-type query. `ItemDetail(ItemId item, int? level = null, ItemRarity? rarity = null)`
selects the most recently inspected matching variant. It may include that inspected instance's
gems/perks: it is not a newly calculated pristine item type. With no level/rarity constraints,
it selects the latest inspected variant of the type, not necessarily the one a mod intended.

The client main/UI thread captures during the game's ItemDetail call. Mods can read on **any
thread**, including a draw callback: reads copy immutable cached data under a mutex and never
access live item/world memory. Snapshots and their line lists are owned copies and remain valid
after replacement/eviction. `Lines` preserve construction order, with localized text and optional
computed floats from the stat-draw seam (after tooltip value providers). The first text row of
a stat draw carries `Value`; it is metadata, not another number to append to already formatted
text. Number-only draws have empty text. Not every numeric string has typed float metadata.

This is **presentation data, not gameplay authority or structured item stats**. Damage/element,
armor, food effects, gem and perk descriptions are available only to the extent the panel
constructs them as text through the captured seam. There are no typed damage/element/socket/
perk/effect fields, icons, styling, models, or reliable unlocked-perk flags when the distinction
is conveyed only by colour. Game-side line/number coverage still needs a real-client comparison.

The cache keeps **64 instances/variants, including rejected captures**, in capture order; reads
do not promote entries. A completed panel replaces the same client entity, or the same
item+level+rarity for a capture without an entity. A rejected replacement invalidates its old
capture too. Each panel is bounded to 64 rows, 4096 UTF-8 bytes per row and 32768 total bytes;
invalid/oversized/empty panels are refused whole, never silently truncated. Reasons distinguish
an uninspected/mismatched variant, an offline/no-local-player session, and a rejected panel.
World/session changes, missing client state, or no local player clear the cache when next
observed by a read or capture. **Language and other item-state changes do not automatically
invalidate cached text**; reinspect after upgrades, socket/perk changes, breakage or a language
change. Check the snapshot's session/frame/capture time when freshness matters. Already-owned
snapshots are historical data and do not disappear on world exit.

The `ui.item_detail` capability requires a measured client build and capture hooks. A missing or
disabled capability throws `KilnUnavailableException`; this is different from a cache miss.
See [the service contract](services/ui.md#captured-item-detail-since-020-dev305) for refusal codes.

Offline, `KilnHarness.UiItemDetail.Capture(item, entity, level, rarity, lines)` supplies an owned
recording; `Clear()` models a world change. Invalid recordings throw argument exceptions. The
TestKit models exact identity/variant matching, byte budgets, copy ownership and 64-entry
eviction, not the game's text builder, native capture failures, session lifecycle or renderer.

Client check: open an item's detail panel, then read its lines from a mod. Compare the same
weapon across levels/rarities and upgrades, armor, food, gems/perks, stackable and chest items;
reinspect after a language change, and leave/rejoin before reusing a saved identity. Run on both
Proton and native Windows, with a vanilla peer confirming unchanged gameplay and game panels.

## Native inventory background colours (since 0.2.17)
`Ui.Inventory.TintWhen(rule, item)` changes the game's own slot background, without drawing an overlay.
`ui.slots.tint` / `kiln.ui.tints` is client-only; registration and disposal work on any thread. Rules run on
the game's UI thread in registration order over copied `UiItemView` values; return `null` to keep the
earlier colour. Match `InventoryPage` and `SlotIndex` for stacks without an item entity. Empty slots are
also offered when no item filter is supplied. Dispose or unload to restore the earlier/vanilla colour.
The game's colour strength, rarity art, focus and input stay unchanged; a tint is never gameplay authority.
```csharp
using var tint = Ui.Inventory.TintWhen(slot =>
    slot.Item == trackedItem ? new Color(80, 180, 255, 160) : null);
```
Five consecutive exceptions remove a rule; registration shares the 128-per-mod ui.values budget.
An unmeasured game layout, missing signature or hook failure throws `KilnUnavailableException`;
a full registration budget throws `InvalidOperationException`, as the existing slot subscriptions do.

## Native chest-row buttons (since 0.2.17)
`Ui.Inventory.AddChestButton(caption, handler)` puts a game-drawn entry in a storage chest's own action
row. It is not an overlay panel, and does not borrow or simulate any vanilla input action. The game's
entry renderer handles its drawing, input and focus. Registration/disposal work on any thread; the callback
runs on the game UI thread after the chest builder returns. The `InventoryScreen.Container` is read from
the current chest, not a cached screen from a previous frame. Send it to a server half which validates
permissions and distance before acting: a client button is a wish, never authority.
```csharp
using var button = Ui.Inventory.AddChestButton("Count chest", screen =>
    channel.SendToServer(new CountChestRequest(screen.Container.Value)));
```
Capability `ui.chest.buttons`, independent native table `kiln.ui.chest` v1. There are four active buttons
total; captions must be unique among them and contain 1..128 UTF-8 bytes without NUL. They are literal text:
dispose/re-register to change the caption or localize it. Registrations also share ui.values' 128/mod limit,
and captions use its bounded permanent text store. A budget/duplicate refusal throws `InvalidOperationException`;
missing capability/layout/hooks throw `KilnUnavailableException`. Unload or five consecutive callback faults
removes a button. Commerce and factory screens, an unknown chest target, or a missing client session draw no
mod button. Actual row sizing, visual placement and controller navigation remain unverified in-game.

## Questions in the game's confirmation dialog (since 0.2.0-dev.32.2)
`await Ui.Confirm(title, body, yes, no, cancellationToken)` asks the player a yes/no question in the game's own
confirmation dialog: the window the game opens for its destructive questions (a respec at the altar, ...), drawn by the
game's renderer with the game's look, mouse, keyboard and controller input. It is not a Kiln overlay window. While
Kiln's menu or a full-screen Kiln screen is open when you ask, Kiln asks in its own confirmation panel there instead
(the game's dialog would be hidden under it), with `no` focused; the answers, cancellation, the limit and the task are
the same, and closing that menu or screen while the question waits answers `false`
([modding/game-look-ui.md](modding/game-look-ui.md#confirmations)). The task completes with `true` for the first button (`yes`) and `false` for the second (`no`) or the game's back/close. The texts
are literal UTF-8 (not localization keys; localize them yourself): `title` and `body` may be empty, `yes` and `no` may
not, each at most 4096 UTF-8 bytes without NUL.
```csharp
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
try
{
    if (await Ui.Confirm("Burn the letter?", "It is gone for good.", "Burn", "Keep", timeout.Token))
        Client.Post(BurnLetter);
}
catch (OperationCanceledException)
{
    // no answer in 30 seconds: the question is off the screen
}
catch (KilnUnavailableException e)
{
    AskInKilnsOwnWindow(e.Reason);  // another game build, a dedicated server, ...
}
```
- **Capability** `ui.confirm`; `Ui.CanConfirm` says whether the dialog can ask now and `Ui.ConfirmUnavailableReason` why
  not. The first read schedules Kiln's two hooks for the next post-frame UI tick; it never patches on the caller's
  thread. Requests can queue while installation is pending; a refused install faults their tasks with the native
  reason. Native: kiln-core's `kiln.ui.confirm` v1
  (`native/core/abi/services/kiln_ui_confirm.h`, `native/core/src/services/ui_native_confirm.cpp`), on a client build whose verified build record qualifies the
  dialog (measured: sigdb `ui.confirm`, clients 26430625, 27054636 and 27063612 as of 0.2.0-dev.32.8, and 27093864) only. Elsewhere `Ui.Confirm` throws `KilnUnavailableException` (a
  `NotSupportedException`) with kiln-core's reason.
- **One at a time.** The game's dialog is one window, so one question shows at a time; the others wait in order, at
  most 64 waiting (every mod together; one more throws `InvalidOperationException`). A question waits while the game
  shows a confirmation of its own (in that UI frame or the one before). The first frame after hook installation also
  yields, because the previous frame's vanilla calls were not observed. It stays across a world change (the main menu
  draws it too): cancel it when it no longer applies.
- **Cancel and unload.** Canceling the token takes the question off the screen and cancels the task
  (`TaskCanceledException`); an answer that came first wins. Unloading the mod cancels its questions; nothing is left
  waiting.
- **Threads.** Call it from any thread. kiln-core draws the question inside the game's UI frame and hands the answer
  over after the frame, on the game's main thread, never inside the game's drawing. The task completes from there: in a
  world through `Client.Post` (before the client world's next step), in the main menu through Kiln.Ui's UI dispatcher
  (after the next UI frame). Its continuations never run inline: an `await` resumes on the caller's synchronization
  context (the client thread's after `Client.Post` or `Client.Tick`, the mod's scheduler in a server tick); without
  one, or with `ConfigureAwait(false)`, it resumes on a thread-pool thread, which is not a tick thread: hop with
  `Client.Post` (as above) before touching the game.
- **Faults.** A fault inside the game's renderer turns the dialog off for the session: open questions fault with
  `KilnUnavailableException` and the game's frame goes on. Texts go into kiln.ui.values' permanent text store, charged
  to the mod (its 8 MiB budget, 64 new texts a second); a refused text throws `InvalidOperationException`.
- **Authority.** An answer is this player's wish, never authority: the server half checks whatever it triggers.

Not verified in a real game yet (static analysis of client 26430625 and host tests only): the dialog's appearance with a
mod's texts, long texts and non-Latin scripts (glyphs, wrapping), mouse, keyboard and controller input on it, back and
close answering no, coexistence with the game's own confirmations and error popups, the main menu, and UI scales.

## The game's screens about an entity (since 0.2.0-dev.32.2)
`await Ui.OpenEntityScreen(target, screen, cancellationToken)` opens one of the game's own screens about an entity for
the local player: the screen the game opens itself when the player talks to that NPC or uses that station, drawn by the
game with its look, mouse, keyboard and controller input. It is not a Kiln overlay window. Ten screens:

| `EntityScreenKind` | The game's screen | The entity |
|---|---|---|
| `NpcCrafting` | an NPC's crafting screen (what he crafts at his workshop) | a crafting NPC: a survivor with a workshop |
| `StationCrafting` | a crafting station's crafting screen | a crafting station: a workbench, a forge, ... |
| `StorageChest` (since 0.2.0-dev.32.3) | a storage container's screen: its slots beside the player's | a chest the player could open |
| `Factory` (since 0.2.0-dev.32.3) | a production station's screen: its recipe, inputs and outputs | a kiln, a smelter, a loom, ... in the player's base |
| `FlameAltar` (since 0.2.0-dev.32.3) | the Flame Altar's screen | a Flame Altar |
| `AltarUpgrade` (since 0.2.0-dev.32.17) | the altar's upgrade page | a Flame Altar |
| `FlameUpgrade` (since 0.2.0-dev.32.17) | the Flame's upgrade page | a Flame Altar |
| `AltarDeactivate` (since 0.2.0-dev.32.17) | the page that abandons the base (the game asks to confirm) | a Flame Altar |
| `AltarReskill` (since 0.2.0-dev.32.17) | the skill reset page | a Flame Altar |
| `AltarItemPickup` (since 0.2.0-dev.32.17) | the altar's item pickup page | a Flame Altar |

Chests, factories, altars and the altar's pages open only after the server's yes: see [chests, factories and Flame
Altars](#chests-factories-and-flame-altars-since-020-dev323) and [the altar's pages](#the-altars-pages-crafting-screens-checked-by-the-server-and-kilns-protection-since-020-dev3217).
Since 0.2.0-dev.32.17 the two crafting screens are asked to the server first too where it can check them, and
`EntityScreenOpenResult.ServerConfirmed` says whether it did.

The result is an `EntityScreenOpenResult` (an `IKilnResult`). `Opened` (and `Ok`) means the game shows the screen
about the entity. For `NpcCrafting` and `StationCrafting`, the game must also have drawn its crafting menu for the
entity's workshop. Otherwise `Refusal` and `Reason` say why, and nothing is shown.
```csharp
try
{
    var result = await Ui.OpenEntityScreen(villager, EntityScreenKind.NpcCrafting);
    if (!result.Opened)
        TellPlayer(result.Reason);  // TargetGone: not in this client's world; NoWorkshop: not a crafter; ...
}
catch (KilnUnavailableException e)
{
    TellPlayer(e.Reason);  // a dedicated server, another game build, ...
}
```
- **Capability** `ui.entity_screens`; `Ui.CanOpenEntityScreen(screen)` says whether a screen can be asked for now and
  `Ui.EntityScreenUnavailableReason(screen)` why not. The first read schedules Kiln's one hook (in the game's player-UI
  update) for the next post-frame UI tick; it never patches on the caller's thread. Native: kiln-core's
  `kiln.ui.entityscreens` v1 (`native/core/abi/services/kiln_ui_entity_screens.h`,
  `native/core/src/services/ui_native_entity_screens.cpp`). It runs only on client builds it was measured on: 26430625,
  27054636 (since 0.2.0-dev.32.6), 27063612 (since 0.2.0-dev.32.8) and 27093864. The builds and each one's values are the sigdb
  qualification, checked by `sigdb::qualified`. Since 0.2.0-dev.32.11, both crafting kinds also need kiln.ui's view of
  the game's crafting menu (`ui.crafting`). `NpcCrafting` also needs its own row, `ui.entity_screens.npc`. If either is
  missing, `Ui.CanOpenEntityScreen` is false only for the kinds that need it (other kinds still open), and `kiln.log`
  says why. Since 0.2.0-dev.32.16 each kind's game screen (`keen::HudScreenType`, and its `NoUi`) is the running build's
  by name, through kiln.types, not a number compiled into Kiln. Until kiln.types has loaded, every kind waits with that
  reason; a build whose types do not name a kind's screen keeps only that kind off. On 27054636 and 27063612 a chest,
  factory or altar whose lock needs an item stays closed (`Locked`): Kiln has no measured client copy of the lock's
  item state there and does not guess.
  Elsewhere `Ui.OpenEntityScreen` throws `KilnUnavailableException` (a `NotSupportedException`) with kiln-core's reason;
  check `Capabilities.Is(Ui.EntityScreensCapability)` or catch it (as above).
- **The entity.** An entity id of this client's world: on a host (single player, co-op host) the same id as the server
  world's. It must be in the client's world now. Kiln adds no distance limit, and the game's own path to these screens
  has none: an entity the client has opens near or far. An entity the client does not have (gone, never there, or
  outside what the client has of the world) is `TargetGone`; one without a crafting workshop is `NoWorkshop`. The game
  does not check that an NPC's crafting screen is about an NPC: pick the kind that fits the entity.
- **How an NPC's crafting screen opens (since 0.2.0-dev.32.11, kiln#179).** The game draws an NPC's crafting screen
  only from its NPC window, and only right after that NPC's dialog. Normally the player talks to the NPC first, then
  picks crafting. The game keeps a record of the HUD screen shown just before the current one, and the NPC window checks
  that record. Kiln updates that record when it opens the screen, so the game's own NPC window draws it the same way.
  Kiln changes that record only for its own request about that NPC, the first time the game's NPC window runs after
  the request. Before 0.2.0-dev.32.11, the camera moved to the
  NPC and the result said `Opened`, but the game drew no recipes.
- **A crafting screen counts only when its recipes are drawn (since 0.2.0-dev.32.11).** For `NpcCrafting` and
  `StationCrafting`, Kiln checks that the game drew its crafting menu for the entity's workshop. Kiln.Ui's
  `GameScreen.Crafting` shows the same menu. If the game sets the screen up but does not draw it, the result is
  `NoCraftingMenu`. In that case, or when the screen is left up without a workshop, Kiln returns the HUD with the
  game's own back action and does not leave a camera-only screen. A crafting screen about the entity that was already
  up before the request (the player's own) is left as it is. A menu that Kiln.Ui still shows from before the request
  does not count, so the answer can take a few more UI frames when that same workshop's menu was just showing.
- **Refusals** (`EntityScreenRefusal`): `NotInWorld` (asked with no local player in a world), `WorldChanged`,
  `HudHidden` (the game showed no HUD the whole wait: loading, its UI hidden), `NoUpdate` (the local player's HUD did
  not update during the wait), `TargetGone`, `NoWorkshop`, `Replaced` (another screen or entity took the HUD first: the
  player closed it, another interaction), `NotSeen` (asked, but no later update came to see it), `Busy` (the runtime
  cannot queue another request; older runtimes cap the queue at 16), `NoCraftingMenu` (since 0.2.0-dev.32.11: the game set the crafting screen up but drew no crafting menu for the
  entity; the HUD is back), `ModUnloaded` (64, since 1.0: a late call, from code of a mod that already unloaded, asked
  nothing; Kiln.Ui's own answer, never kiln-core's). They are results, not exceptions. `target` `EntityId.None` throws `ArgumentException`, a value that is not an
  `EntityScreenKind` `ArgumentOutOfRangeException`.
- **One at a time.** The HUD shows one screen, so one request is asked at a time for the whole client, in order. Since
  0.2.0-dev.32.17 mod requests have no Kiln-side queue cap beyond the native pending count's `uint32_t` representation.
  Kiln asks in the local player's next player-UI update (the entity becomes the screen's
  target, the last station's workshop is cleared, the screen is selected; the game then reads the entity's own workshop)
  and looks in the first such update after a UI frame. Each step may take 30 UI frames (about half a second at 60 fps).
- **The screen is the game's.** Once open, the player closes it with the game's back, another screen replaces it, and the
  game closes it when the entity leaves the client's world, as for a screen the player opened himself.
- **Cancel and unload.** Canceling the token cancels the task (`TaskCanceledException`) and the request; a result that
  arrived first wins; a request the game was asked already is not taken back (the screen stays as the game has it).
  Unloading the mod cancels its requests.
- **Threads.** Call it from any thread. The task completes on the game's main thread, never inside the game's update or
  drawing: in a world through `Client.Post` (before the client world's next step), else after the next UI frame. Its
  continuations never run inline: an `await` resumes on the caller's synchronization context; without one, or with
  `ConfigureAwait(false)`, on a thread-pool thread, which is not a tick thread: hop with `Client.Post` before touching
  the game.
- **Faults.** A fault of the game's code Kiln calls (the HUD screen setter) or writes turns the feature off for the
  session: open requests fault with `KilnUnavailableException` and the game's update goes on.
- **Authority.** Opening a screen grants nothing and supplies nothing: every craft from it is decided by the server, as
  for a screen the player opened himself (the game's craft request names the station and the recipe; the server checks
  the workshop, the shelter, the level, the materials).
- **From a server mod.** A server cannot draw a client's UI. Send the intended player's client a message (a Kiln.Network
  channel your mod declares) and call `Ui.OpenEntityScreen` there, with the entity's id in that client's world.

### Chests, factories and Flame Altars (since 0.2.0-dev.32.3)
`StorageChest`, `Factory` and `FlameAltar` open only after the server says yes, never on the client alone.
- **Why the server decides.** The server checks almost nothing per action on these screens: no item move to or from a
  chest is checked (no distance, permission or owner test), a factory's recipe, start, stop, use-all and water are not
  checked, and the altar's actions need only the base-building permission. The game's real gate is the interaction
  itself: whether the player may select the entity, its lock, and which screen its interaction opens. A screen Kiln
  opens skips that interaction, so the server runs the game's own interaction checks for this player and entity first,
  and Kiln opens only on its yes. The checks are the game's, not Kiln's policy:
  - **the game's target selection**, the test its interaction query runs for every entity near a player, called by the
    server for this one: the entity offers an interaction now; not while the player flies the building spark; the
    knowledge lock (a quest step the player must know); an NPC's dialogue condition; a verb or energy; the collider; the
    permission rules (a lock needing CanAccessInventories, CanEditWorld or CanEditBase, and loot that is destroyed when
    emptied, outside or inside a base). Its range, view and occlusion tests are skipped: Kiln adds no distance limit;
  - **the lock**, as the game's press tests it: the user group's permission for it, and its buff, daytime, toggle and
    water locks. A lock with a required item (a key, a lockpick) the player has not used on it yet is refused: the game
    takes that item when the player opens the lock, and a screen Kiln opens takes nothing;
  - **the screen**: the entity's own interaction (the sequence the press would play) must open exactly this kind's screen.
    A loot container opens its read-only screen, a trader his, so asking for a chest's screen there is `NotOffered`.
- **And this client's own view, at the open.** Kiln opens only when the server's yes and what this client sees itself
  agree, in the update that opens the screen: the entity offers an interaction, its lock's permission is in the player's
  user group's permissions, and a required item was used on the lock (the game's own replicated data, the same the HUD
  reads). The client may lag the server by a moment, so a disagreement waits a few frames, then ends with the client's
  reason (`NotOffered`, `NoPermission`, `Locked`). Stricter than either alone, never weaker.
- **Client capabilities.** Each kind has its own row: `ui.entity_screens.chest`, `ui.entity_screens.factory` or
  `ui.entity_screens.altar`. All three also need `ui.entity_screens.view`, the client's own offered-interaction and
  permission checks. `ui.entity_screens.view_item` says whether Kiln can read the client's replicated item-used state
  of a lock (`ClientInteractionLock.itemUsed`). It is qualified only on client 26430625. Without it, a lock requiring
  an item is refused (`Locked`) even after the server's yes; other locks still use the normal checks.
  Since 0.2.0-dev.32.16 the fields these read (`ClientInteractionOffer.isOffered`, `InteractionLock.requiredItem` and
  `requiredPermission`, `ClientInteractionLock.itemUsed`) are found by name through kiln.types: one that is missing or
  not of the width Kiln reads keeps its row off (`ui.entity_screens.view`, so chest, factory and altar, or only
  `ui.entity_screens.view_item`).
- **Refusals** (results, as above): `NotOffered` (no interaction now, or it opens another screen or none),
  `NotAnAltar` (an altar asked for something else), `Locked`, `NoPermission`, `NotConfirmed` (the game's target selection
  refused it, with the server's words, no answer came in about 10 seconds, or its yes came later than 2 seconds after
  the question or went stale before the game could open the screen), `ServerMissing` (the server has no Kiln
  0.2.0-dev.32.3 or newer: there is no one to ask, so nothing opens), and on the client `NoInventory` (the entity's or
  the player's inventory is not in this client's world: the game closed the screen), `NotInStationBase` (below). The
  numbers are kiln-core's `KILN_UI_ENTITY_SCREEN_WHY_*` (10 to 17; 9 is Kiln.Ui's `Busy`).
- **A factory** shows only while the player stands inside a base: the game finds a station's production row by the base
  the player stands in. Outside every base the request is `NotInStationBase` before the game is asked (after the
  server's yes: the client reads where the player stands in the update that would open it). Inside another
  base than the station's the game would leave its screen up empty, so Kiln puts the HUD back (the game's own back) and
  answers `NotInStationBase`.
- **How the question travels.** The channel `kiln:ui.entityscreens` v1 (not required) between Kiln.Ui on the client and on
  the server; on a host (single player, co-op host) the host's own server world answers in process, the same check.
  The server runs it in its next step that looks at the player's interactions (a few tens of milliseconds) and answers
  on its tick; the client then opens it as for the other kinds, in the next update. The server takes one question per
  player at a time (a second is refused: "try again"), and every player's together are bounded.
- **The window that remains.** No check can be perfectly fresh; the game's own press has the same property (it opens the
  screen from the client's view at the press, and the server checks almost nothing afterwards). Kiln bounds it like the
  game: a yes opens only within 2 seconds of the question (`KILN_UI_ENTITY_SCREENS_YES_MS`; a later yes is dropped,
  `NotConfirmed`), and at the open the client's own view must agree (above). What only the server sees (the knowledge
  lock, an NPC's dialogue condition, the build-zone permission rules, the buff, daytime, toggle and water locks, the
  screen its interaction opens) can still change unseen in those at most 2 seconds. Once open, the screen is the game's:
  the game keeps it up while the entity exists and does not close it when the lock or the player's permission changes
  (it re-reads the permission for the inventory it shows every update; static analysis, `docs/re/game-ui.md` "Entity
  screens v2" section 5), exactly as for a screen the player opened himself, and the server checks its actions as
  always (below).
- **What the server still decides alone.** Opening grants nothing: every item move, recipe and altar action from the
  screen is the server's, as for a screen the player opened himself, and `kiln.gameplay.protect` refuses the actions it
  covers whatever screen they come from. A server that wants to refuse more must refuse the actions themselves.
- **Native.** Client: `kiln.ui.entityscreens` v2 (its `link` and `answer`, Kiln.Ui's). Server: kiln-core's
  `kiln.ui.entitycheck` v1 (`native/core/abi/services/kiln_ui_entity_check.h`), on server builds 26430253 and
  27054986 (since 0.2.0-dev.32.4) and client builds 26430625, 27054636 (since 0.2.0-dev.32.6), 27063612
  (since 0.2.0-dev.32.8) and 27093864, for hosting only: the builds and the values measured on each are the sigdb qualification of `ui.entity_check` (data, checked by
  `sigdb::qualified`); on any other build every question is answered `NotConfirmed` with the reason, so nothing opens.
  Since 0.2.0-dev.32.16 the layout it reads beyond the qualification's fields comes from the build too: the buff and
  daytime locks' enable flags, the candidate test's spark code and the sequence's track and event layout are sigdb
  values (`ui/entity_check.buff_enable`, `daytime_enable`, `spark_out`, `track_stride`, `track_event_count`,
  `event_payload`, `event_stride`), each part of the measured values the qualification checks.
- **Client-side capability rows:** `ui.entity_screens.view` qualifies the client's own interaction offer and permission
  checks. `ui.entity_screens.view_item` qualifies its copy of whether a lock's required item was used. Only client
  26430625 has the latter qualification: 27054636 and 27063612 lack that measured copy, so a chest, factory or altar
  whose lock needs an item stays closed (`Locked`), even after the server's yes.
  Evidence: `docs/re/game-ui.md` "Entity screens v2" (section 6: 27054986, section 7: client 27054636).

Not verified in a real game (static analysis of clients 26430625, 27054636, 27063612 and 27093864 and servers 26430253 and
27054986, and host tests only):
- an NPC's and a station's crafting screen opened by a mod, standing at them, now that both must draw their recipes
  (kiln#179, 0.2.0-dev.32.11): the NPC's recipes and requirements after Kiln's change to the previous-screen record,
  the camera, and Esc closing the screen as after talking to the NPC;
- the put-back after `NoCraftingMenu` (the HUD returns to play, the camera returns to the player);
- a chest's, a factory's and an altar's screen opened by a mod after the server's yes, on a dedicated server and as a
  host, near and far; the server's answer time;
- the server's check refusing a knowledge-locked, a locked, a permission-locked and a loot entity, and a factory outside
  its base going back to the HUD;
- the client's own view agreeing with the server's yes (and waiting while it lags), and a yes dropped as too late;
- item moves, factory recipes and altar actions from a screen opened this way;
- the same far away (out of the game's interaction range) and at the edge of what the client has of the world;
- the recipes shown after switching between survivors, and between an NPC and a station;
- crafts from a screen opened this way accepted (and refused) by a joined server;
- the screen closing when its entity disappears;
- the game's own interactions and screens taking over while a request waits.

### The altar's pages, crafting screens checked by the server, and Kiln's protection (since 0.2.0-dev.32.17)
Jace (EMBER) asked for these after #14d. Three changes:
- **The altar's pages are kinds of their own.** `AltarUpgrade`, `FlameUpgrade`, `AltarDeactivate`, `AltarReskill` and
  `AltarItemPickup` open that page of a Flame Altar directly, as the player reaches it from the altar's screen. They
  open exactly as `FlameAltar` does: only after the server's yes (the altar's checks: the player's press opens the
  altar, the page is reached from it), only while this client's own view agrees, and only about an entity the game has
  altar data for (`NotAnAltar` otherwise: the altar UI closes itself). Every action on a page (an upgrade, the abandon,
  the skill reset, a pickup) stays the server's decision, as from a page the player opened. Each page's screen is the
  running build's by name (kiln.types `keen::HudScreenType` `AltarUpgrade` .. `AltarItemPickup`), and must be one the
  game's altar UI draws as its page on that build (its own range test, sigdb feature `ui.entity_screens.altar_pages`,
  measured on clients 26430625, 27054636, 27063612 and 27093864). A build where a page is not named, or not in that
  range, keeps only that page off (`Ui.CanOpenEntityScreen` false, `kiln.log` says why). A server with Kiln older than
  0.2.0-dev.32.17 cannot check a page: `ServerMissing`.
- **The server checks an NPC's and a station's crafting screen too.** On a server with Kiln 0.2.0-dev.32.17 or newer
  (and on a host, in process), `NpcCrafting` and `StationCrafting` are asked to the server first, with the same checks
  as a chest's (the game's target selection: the knowledge lock, an NPC's dialogue condition, the building
  spark, the permission rules; and the lock), but without requiring the interaction prompt to be offered now or testing
  the screen the interaction opens. The prompt's `isOffered` state is not a crafting-menu requirement: a loaded survivor
  or station can open from outside normal interaction range, without being targeted, through `OpenEntityScreen`,
  `OpenEntityScreenSession` or `SwitchTo`. The server still requires the entity's interaction component and runs every
  other candidate rule, lock and protection check; the client still requires its workshop and a drawn crafting menu.
  An NPC's press opens its dialog first, and the client already sees the crafting menu drawn itself.
  A refusal ends the request with the server's reason, and a yes
  opens within 2 seconds of the question, as for a chest. Where no server can check them (a vanilla server, a Kiln
  server older than 0.2.0-dev.32.17 without the checking channel), they open on the client's own checks as
  before. `EntityScreenOpenResult.ServerConfirmed` says which: true when the server checked and said yes (always for an
  opened chest, factory, altar or page), false when a crafting screen opened on the client's checks alone.
- **Kiln's own protection is asked.** On a Kiln server the check also asks `kiln.gameplay.protect` (as for the player's
  own press): a protected object (the entity, or the one it is part of) or a protection zone at the entity that denies
  the player `Interact` refuses: `EntityScreenRefusal.Protected` (19), with the object's or zone's id in the reason.
  The game's own refusals come first. Without kiln.gameplay nothing more is checked.

How the question travels: a new channel `kiln:ui.entitycheck` v1 (not required, the same two messages) carries every
kind. A client asks there when the server has it; else it asks a chest, factory or altar on `kiln:ui.entityscreens` (a
Kiln server of 0.2.0-dev.32.3 to 32.16) and sends nothing for a crafting screen (opened on its own checks) or a page
(`ServerMissing`). A server answers on the channel it was asked on, so clients of 0.2.0-dev.32.3 to 32.16 keep working.

Native (kiln-core): `kiln.ui.entityscreens` v4 (the table and its structs keep their size): kinds 6 to 10,
`KILN_UI_ENTITY_SCREEN_WHY_PROTECTED` (19), and `KilnUiEntityScreenResult.flags` (was `reserved`):
`KILN_UI_ENTITY_SCREEN_F_CONFIRMED` (the server checked it and said yes) or `KILN_UI_ENTITY_SCREEN_F_UNCHECKED` (a
crafting kind no server could check). The link (`link`, Kiln.Ui's) now also gets the crafting kinds: it answers 0 (not
sent) when the server has no checking channel, which opens a crafting request on the client's own checks. An unready
connection, a failed send on an advertised channel, an unavailable check on that server or a fault in the link is
**not** an absent server: a crafting request ends `NotConfirmed`, never an unchecked open. `kiln.ui.entitycheck` v1 takes kinds 1 to 10 (`KilnUiEntityCheckStatus.screens`, was
`reserved`, lists them) and asks `kiln.gameplay.protect`'s `host_denies` with Interact (see
[gameplay.md](services/gameplay.md)).

Not verified in a real game (static analysis of the four clients, host tests only):
- each altar page opened directly by a mod (not from the altar's screen): drawn, its actions working, the game's back
  from it; the altar's dialog-record case (the altar UI draws an altar's pending dialog first);
- an NPC's and a station's crafting screen confirmed by a dedicated server and by a host, and refused by Kiln's
  protection (a zone denying Interact, a protected station);
- a crafting screen on a vanilla and on a 0.2.0-dev.32.16 server opening as before (`ServerConfirmed` false);
- the extra wait of the server's answer (a round trip) before a crafting screen and a navigation session's switch.

### Navigation sessions: the mod's own top bar (since 0.2.0-dev.32.16)
`await Ui.OpenEntityScreenSession(target, screen, entries, selected, cancellationToken)` opens an NPC's or a station's
crafting screen (as `Ui.OpenEntityScreen`) with the mod's own entries in the screen's top navigation bar, in place of
the game's (the NPC's name | Item Upgrades | Manual Crafting | Backpack | Skills; a station's three). The game draws the
entries with its own look, and its own navigation moves between them: Q/E, LB/RB and the mouse. The game's own entries,
their screens, their input and their focus are not there while the session shows; the screen keeps its crafting menu.
Each pick is `SelectionChanged`. Answer it, for example with `SwitchTo` to another survivor's crafting screen: the
session stays the mod's across switches, with its entries and selection. The game's own bar is back the UI frame after
the session ends.
```csharp
// One entry per survivor; picking one shows that survivor's crafting screen, in the same session.
EntityId[] survivors = CraftingSurvivors();   // the mod's own list: 1 to 10
var entries = survivors.Select(s => new EntityScreenNavEntry(SurvivorName(s))).ToArray();  // a string or a UiText.Of(...)

if (!Ui.EntityScreenNavAvailable)
{
    TellPlayer(Ui.EntityScreenNavUnavailableReason);  // a dedicated server, another game build, ...
    return;
}
var result = await Ui.OpenEntityScreenSession(survivors[0], EntityScreenKind.NpcCrafting, entries, selected: 0);
if (!result.Ok)
{
    TellPlayer(result.Reason);  // TargetGone, NoWorkshop, Busy (another session is open), ...
    return;
}
var session = result.Session!;
session.SelectionChanged += s => _ = ShowSurvivor(s, survivors[s.Selected]);
session.Ended += s => Log.Info($"{s.DisplayName}: {s.EndReason}");  // Closed: the player's back, death, a teleport, ...

async Task ShowSurvivor(EntityScreenSession s, EntityId survivor)
{
    try
    {
        var open = await s.SwitchTo(survivor, EntityScreenKind.NpcCrafting);
        if (!open.Opened)
            TellPlayer(open.Reason);  // the session stays on the screen the game shows
    }
    catch (InvalidOperationException)
    {
        // the session ended meanwhile
    }
}
```
- **Capability** `ui.entity_screens.nav`. `Ui.EntityScreenNavAvailable` says whether a session can open now and
  `Ui.EntityScreenNavUnavailableReason` why not. It needs the screens about an entity (`ui.entity_screens`, and
  `ui.entity_screens.npc` for `NpcCrafting`). The first read schedules Kiln's link on the bar's provider for the next
  post-frame UI tick; it never patches on the caller's thread. Native: kiln-core's `kiln.ui.entityscreens` v3
  (`native/core/abi/services/kiln_ui_entity_screens.h`, `native/core/src/services/ui_native_entity_nav.cpp`). It runs
  only on the client builds it was measured on: 26430625, 27054636, 27063612 and 27093864, the sigdb qualification of
  `ui.entity_screens.nav` (`sigdb/symbols/client.d/ui-entity-nav.json`). On a server, another build, or a name or value
  that did not resolve, the row is off with its reason, the other entity screens still open, and
  `Ui.OpenEntityScreenSession` throws `KilnUnavailableException` (a `NotSupportedException`) with kiln-core's reason.
- **The screens.** `NpcCrafting` and `StationCrafting` only; another `EntityScreenKind` throws
  `ArgumentOutOfRangeException`. `SwitchTo` may go from an NPC's screen to a station's and back.
- **The entries.** 1 to 10 `EntityScreenNavEntry` (the game's bar has room for 10 and cannot grow), each a `UiText`
  label of 1 to 128 UTF-8 bytes in every language with no NUL, and no two the same in the game's language (the game
  tells its entries apart by their text). Anything else throws `ArgumentException` (`ArgumentNullException` for a null
  entry) before Kiln is asked; `selected` must be an index of them (`ArgumentOutOfRangeException`). Labels follow the
  game's language when it changes. `SetEntries(entries, selected)` shows new ones from the next UI frame, silently.
- **The result.** An `EntityScreenSessionResult` (an `IKilnResult`): `Session` when the game shows the screen with the
  mod's bar (`Ok`), else null and `Open` (the screen's `EntityScreenOpenResult`) says why, with the same refusals as
  `Ui.OpenEntityScreen`. A screen about the entity that was already up counts. `Busy` also means another navigation
  session is open: one at a time for the whole client.
- **The selection.** `Selected` is the player's last pick (or what the mod set). The game's navigation writes Kiln's
  selection, not the screen's: the screen's content stays its crafting menu (Kiln puts the screen's own tab back on it
  when it is elsewhere). The mod decides what a pick does; Kiln only reports it.
- **The end.** `Ended` is the last event, with `EndReason` (`EntityScreenNavEnd`) and `EndMessage`: `Closed` (the
  screen closed or another took the HUD: the player's back, death, a teleport, another interaction or screen request),
  `NotShown` (its screen did not show within 120 UI frames of the session), `WorldChanged`, `ByMod` (`End` or
  `Dispose`), `Unavailable` (the link was refused, the bar's room, or the entity screens went off), `Failed` (a fault of
  the game's code Kiln called or wrote: off for the game session). Ending the session leaves the screen up with the
  game's own bar.
- **A switch.** A switch refused before Kiln asks the game (`Busy`, `HudHidden`, `NoUpdate`, ...) leaves the session on
  the screen it was on. Once the game is asked, the session follows the new screen; a refusal after that (`TargetGone`,
  `NoWorkshop`, `NoCraftingMenu`: the HUD goes back to play) ends it `Closed`. Kiln asks the game for a switch in the
  game's next update. If the screen closes before then (the player's back or Escape, death, a teleport, another
  interaction, the game closing it), the session ends `Closed`. Each of its switches still waiting finishes not opened
  (`Replaced`), and the game is never asked for it. A `SwitchTo` called on another thread as the screen closes throws
  `InvalidOperationException` (the session has ended). With nothing closed, waiting switches open in turn. If the
  source NPC disappears in the dispatch update, Kiln leaves that update to the game to clear its target, then observes
  the close before asking any switch.
  An explicit `End` or `Dispose` releases the bar but does not cancel accepted screen requests (as in 32.16): cancel
  each switch's token too when those requests should not open.
- **Events.** `Shown` (once), `SelectionChanged` and `Ended` come on the game's main thread after a UI frame, outside the
  game's update and drawing, run as the mod that opened the session; an exception in a handler is logged and does not
  end the session.
- **Cancel and unload.** Canceling the token before the screen showed cancels the task and ends the session. Unloading
  the mod ends its session without its events; the game's own bar is back the next UI frame.
- **Restore.** Kiln keeps no game pointer. The game rebuilds its bar every frame, so the frame after a session ends (any
  reason) its own entries and selection are back. The only value of the game's that Kiln leaves changed is the screen's
  own tab, set back on its crafting menu.
- **Authority.** A session grants nothing: every craft from its screens is the server's decision, as for a screen the
  player opened himself. From a server mod, send the player's client a message and open the session there.

Not verified in a real game (static analysis of clients 26430625, 27054636, 27063612 and 27093864, and host tests only):
- the mod's entries drawn with the game's look (Kiln copies the game's first entry, the NPC's name or the station's
  first tab, and clears its markers), and the bar's width with 10 entries;
- Q/E, LB/RB and the mouse moving between the mod's entries, and the pick reported once;
- the screen's content when the player was on another tab (Backpack, Skills) as the session began: Kiln puts it back
  on the crafting menu, which may show the other tab for one frame;
- the screen's hints (the NPC screen's own prompts), and the game's back closing the screen (`Closed`);
- the look of a `SwitchTo` between survivors, and between an NPC's screen and a station's.

## Mod HUD panels

Since dev.32.38 (mod API 0.2.57), a client mod can register a rectangle for a HUD it draws itself. Kiln works
out the pixels each frame and remembers the player's layout. Panels work without an editor installed. A separate
editor mod can arrange panels from several mods together. It supplies its own screen, commands and controls.

Kiln also has an editor of its own, no mod needed: the **HUD** page of [the Kiln menu](kiln-menu.md#hud-in-a-world)
and its arrange mode (the key binding `kiln.hud`, "Arrange the HUD", unbound by default). It arranges the game's own parts, every
mod's panels and the shared line boxes, and holds the same exclusive lease as `Hud.BeginArrangement`: while a mod's editor holds
it, Kiln's page and arrange mode say "Another HUD editor is open" and change nothing, and while Kiln's arrange mode is open
`Hud.BeginArrangement()` returns null (`Hud.IsArranging` is true for both). Kiln's own settings page (Settings, Kiln) ends with a
**Arrange the HUD** button that switches the shell to the HUD section; it is disabled outside a world, where that section is not listed. Kiln's own lease is Kiln's, not a mod's: no mod
unload ends it, and closing its screen, `Cancel` or the game stopping drops the draft like any other. It adds no public API. The player's own health, mana and stamina bars are entries of the arrange mode too, with a few differences
([The player's own bars in the HUD editor](#the-players-own-bars-in-the-hud-editor)).

Seen in a real game (client 27234833, a local world at 2560x1440, mouse and keyboard): Insert in play shows HUD after Keys with
the game's 12 parts and their state; "Arrange on screen" closes the menu and opens the arrange mode over the live HUD with outlines
and labels; dragging the hotbar and the buffs (an inner part, picked by click) moves them live; H marks the selection hidden (a
dashed outline, a Hidden badge); the wheel scales (a three-notch event gives x1.15); `+` and Tab work; the Nudge hint shows arrow
caps; Enter applies, closes the mode and writes `_hud-layout.json` with difference offsets, and the HUD shows the new layout; Esc
with unsaved changes asks, Esc there returns to arranging, and Discard (clicked) restores every part; under the pause menu the page
shows its note and has "Arrange on screen" off; "Arrange the HUD" is on the Keys page under Kiln, and bound to F8 it opens the mode
in play; in the confirmation, Enter after a mouse drag takes the choice with the ring ("Keep arranging"), and the panel's own
hints are not drawn under it; the "Arrange the HUD" button at the end of Settings, Kiln opens the HUD page. With the mode open,
moving the pointer, dragging, the wheel and keys did not turn the camera (the game's picture was identical before and after).

Not seen in a real game yet: Hotfix 9 client 27410447 (where `ui.game_hud_parts` and `ui.game_hud_scale` resolve offline and pass
`ui_game_hud_parts_sigdb_test.py` with identical layout constants, not yet run in a live game), Alt (no snap), a controller (the
sticks and triggers are read with `PadInput` and the arrange mode claims its gamepad keys; still unverified on hardware), the
Settings button outside a world (off, with its reason), and a mod's editor holding the lease. The pause menu cannot be left by
Kiln (no call closes it), so from there the page only says how to start from play.

### Draw a panel

This client mod uses `Kiln.Ui`. It draws a live frame rate during play and supplies a sample for the editor, even
while the editor has the input.

```csharp
using Kiln;

public sealed class FrameRateHud : Mod
{
    private HudPanel? _panel;

    public override void OnLoad()
    {
        if (!Hud.Available) return;
        _panel = Hud.Panel("fps", new HudPanelOptions
        {
            Title = "Frame rate", Width = 120, Height = 32,
            Units = HudPanelUnits.Canvas1080, Anchor = HudAnchor.Center,
            PivotX = 0, OffsetX = 360, OffsetY = 180,
            PlayHudOnly = true, Preview = Preview
        });

        Events.On<RenderFrameEvent>(frame =>
        {
            if (_panel is not { } panel) return;
            panel.Visible = !frame.MenuOpen && !frame.Capturing;
            if (!panel.IsVisible) return;
            var r = panel.Rect;
            frame.Draw.Text(r.X, r.Y, $"{frame.Fps:F0} fps", size: 24 * panel.Scale);
        });
    }

    private void Preview(UiDraw ui)
    {
        if (_panel is not { } panel) return;
        var r = panel.Rect;
        ui.DrawText(UiLayer.Background, r.X, r.Y, "60 fps", Color.White, 24 * panel.Scale);
    }
}
```

Register once in a mod callback. Choose a stable, case-sensitive, nonblank id within your mod (up to 256
UTF-16 units, without control characters or unpaired surrogates). Registering it again returns the same handle
with the first options. The editor displays `Title`, falling back to the id. On a dedicated server or when
overlay drawing is unavailable, `Hud.Available` is false and `Hud.Panel` returns an inert handle.

Registration alone requests no frames. Subscribe to `RenderFrameEvent` or `Ui.Frame` for ordinary drawing.
Before the first measurement, `panel.Rect` is empty, `panel.Scale` is zero and `panel.Placement` is null.
If you register during a frame, wait for the next one.

To migrate existing drawing, replace the fixed origin with `panel.Rect.X` and `Y`. Multiply local distances,
font sizes and image sizes by `panel.Scale` **once**. The rectangle is already in screen pixels. Keep your
content inside it. If you previously returned early for missing content or input capture, set `panel.Visible`
before returning. This tells Kiln when to leave space for the panel. `panel.IsVisible` is the final decision
for ordinary drawing, including the player's hidden setting and `PlayHudOnly` when a game menu covers the world.

### Choose units and an anchor

| `HudPanelOptions.Units` | One unit of width, height or offset | Use it for |
|---|---|---|
| `HudPanelUnits.UiPixels` (default) | One pixel at UI scale 1, multiplied by the frame's UI scale | Text and panels that should grow with Kiln's UI |
| `HudPanelUnits.Canvas1080` | Viewport height divided by 1080, on **both** axes | A position measured in screen heights beside the game's HUD |

On both 2560×1440 and 3440×1440, the example puts its left edge 480 pixels to the right of centre before
fitting. Widening the window changes the centre, while that distance stays fixed. For an existing offset of
one third of the screen height, use `OffsetX = 1080f / 3`. Canvas units do not apply another UI scale factor.

`Anchor` selects a point on the viewport. The offsets move right and down from there. `PivotX` and `PivotY`
select the point on the panel placed there, from 0 to 1. Omit them to follow the anchor, so `BottomRight`
keeps the bottom right corner in place. The player's uniform size multiplier affects the dimensions and leaves
the offsets alone. Set positive finite dimensions and scale limits (`MinScale` and `MaxScale` default to
0.5 and 2). Kiln fits the rectangle to a small screen even with `Resizable = false`, keeping the saved
layout for a larger display. `panel.Placement`, when available, uses [window units](#placing-screens-and-windows-since-020-dev3111-mod-api-0220)
for interoperability.

### Drawing order and previews

Kiln computes a panel's geometry before [`RenderFrameEvent`](render.md) and keeps it through `Ui.Frame`.
Layout edits appear on the next frame. Render events draw on the background layer under Kiln windows.
During arrangement Kiln then calls the owner's `Preview` before editor screens, even for a conditional,
hidden or covered panel. This replaces normal drawing, so `IsVisible` is false. Read the rectangle directly
in the preview. Keep it short and use snapshots. Kiln disables a preview for this registration after five
exceptions or repeated overruns of the render budget. Without a preview the owner can check
`panel.IsArranging` and draw a sample itself. The ordinary visibility rules still apply to `IsVisible` in that case.

An editor can draw outlines with `ui.DrawRect(UiLayer.Foreground, ...)` in its screen callback. This puts
them above windows and background samples. Other mods' `Ui.Frame` callbacks run later and can also draw
on the foreground layer. Keep panel artwork on the background layer when the editor needs to draw over it.

### Arrange panels from a separate mod

This second client mod registers an unbound action. Assign it in Kiln's key bindings. The example lets the
player nudge a panel or reset it, then apply the draft or close the screen to discard it.

```csharp
using Kiln;

public sealed class PanelAdjuster : Mod
{
    public override void OnLoad()
    {
        if (!Hud.Available) return;
        HudArrangement? edit = null;
        var screen = Ui.Screen("HUD layout", ui =>
        {
            if (edit is not { IsActive: true } session) return;
            foreach (var p in Hud.Panels)
            {
                using var owner = ui.Id(p.ModId);
                using var item = ui.Id(p.Id);
                ui.Text($"{p.ModName} / {p.Title}");
                var r = p.Rect;
                if (r.Width > 0 && r.Height > 0)
                {
                    ui.DrawRect(UiLayer.Foreground, r.X, r.Y, r.X + r.Width, r.Y + r.Height,
                        Color.Orange, thickness: 2);
                    if (ui.Button("Move right") && !session.MoveTo(p, r.X + 16, r.Y))
                        ui.Text("Panel unavailable");
                    ui.SameLine();
                }
                if (ui.Button("Reset") && !session.Reset(p)) ui.Text("Panel unavailable");
            }
            if (ui.Button("Apply") && session.Apply()) ui.CloseScreen();
            if (ui.Button("Cancel")) ui.CloseScreen();
        }, new UiScreenOptions { DimBackground = false, Width = 360, Height = 300 });

        screen.Opened += () =>
        {
            edit = Hud.BeginArrangement();
            if (edit is null) screen.Close();
        };
        screen.Closed += () => { edit?.Dispose(); edit = null; };
        KeyBindings.Register("panel-adjuster.open", "None", screen.Open, "Adjust HUD panels");
    }
}
```

Only one editor can hold a `HudArrangement`. `Hud.BeginArrangement()` returns null when unavailable or busy.
Check `Hud.IsArranging` for the global state. The session itself takes no input. A [custom screen](#custom-screens)
supplies keyboard and gamepad navigation. For custom interactions, read `ui.KeyPressed`,
[`ui.Pointer` and `ui.ButtonHeld`](#the-pointer-held-buttons-and-drag-and-drop-since-020-dev303) or a connected
controller's sticks through `PadInput.Read()`. Keep the pointer's starting offset inside the panel when
converting a drag to a new top left.

Read fresh snapshots from `Hud.Panels`. They contain display names, ids, geometry, `Layout`, `Defaults` and
preview state (`HasPreview`, `IsPreview`). Edit and finish the session in callbacks of the mod that opened it.
A stale snapshot cannot target a replacement panel after reload. Check the return value and refresh the
list on failure. Supply finite coordinates and a positive finite scale. Invalid layouts can throw.

| Editor operation | Effect |
|---|---|
| `MoveTo(p, x, y)` | Move the **top left** to screen pixels. Wait for a measured rectangle before moving a line group. |
| `Resize(p, scale)` | Set an absolute uniform multiplier within `p.MinScale` and `p.MaxScale` if `p.Resizable`. Use `p.Layout.Scale` as the starting value. |
| `SetHidden(p, hidden)` | Change visibility during ordinary play. |
| `SetLayout(p, layout)` | Set a `HudPanelLayout` with an anchor, offsets in the panel's units, scale and hidden flag. |
| `Reset(p)` or `ResetAll()` | Stage the defaults for one or all registered panels. |
| `Apply()` | Accept the draft for the active profile and end the session. |
| `Cancel()` or `Dispose()` | Discard the draft and end the session. Unloading the editor also cancels it. |

### Shared lines and saved layouts

Lines from [`Hud.Show`](#hud-and-toasts) and [`HudLineBlock`](modding/ui-blocks.md#hud-lines-hudlines) at one
anchor share a box across mods. A snapshot's `LineGroup` identifies its original anchor. Moving, scaling or
hiding the box affects all its lines. The box uses the active look's units (`Units` is null). Its bounds
can be unknown until measured. During arrangement, Kiln measures line groups before editor screens. For
a group with only covered `PlayHudOnly` lines or empty content, it reserves a rectangle the size of the
anchor label so the editor can still select it. Kiln draws no label and skips covered lines' providers.
Toasts and HUD line boxes step aside for visible panels registered with `Hud.Panel` (since 1.0 for line boxes):
a line box treats its default anchor or the player's own placement in `Kiln menu > HUD` as its home position, does not
move when nothing overlaps it, tracks an overlapping panel's top edge with a constant gap (11 UI units in the game
look, 8 scaled pixels in other looks) as the panel opens or closes, stacks clear of other line boxes, and returns home
when the panel is gone. During arrangement (`Hud.IsArranging`) line boxes stay at their home positions. A collapsible
or animating panel can set `panel.OccupiedRect` during `RenderFrameEvent` or `Ui.Frame` to report its current drawn
bounds (or a zero-area rect when collapsed) so line boxes and toasts track its animated edge in the same frame without
changing its saved editor layout. Line-box avoidance and `OccupiedRect` animation are verified by native and managed
tests and have not yet been checked visually in a live game client.

Kiln saves applied layouts per mod id and panel id in `_hud-layout.json` in the active profile's config
folder. It keeps [screen and window placements](#placing-screens-and-windows-since-020-dev3111-mod-api-0220)
in `ui-placement.json` separately. There is no file migration. Applying updates the in-memory layout and
queues a write off the render thread. Kiln merges pending edits with the latest file and flushes on managed
mod unload. If the file is unreadable at startup, malformed or has an unknown version, Kiln leaves it alone
and keeps edits in memory for this session. Repair or remove the file and restart to resume saving.
`panel.Reset()` directly clears the owner's saved override. An editor
uses the staged `Reset(p)` instead. Disposing a panel or unloading its owner removes the registration and its
pending edits. Re-register the same id after reload to pick up the applied layout.

These groups cover Kiln's managed HUD lines, and so the lines of EMF's `hud_set` (Lua `emf.hud`): kiln-emf offers them to
Kiln.Ui through its private service `kiln.emf.hud`, and Kiln.Ui shows each as a line with the id `emf:<id>` (`PlayHudOnly`)
in the box of its place: place 0 (top right) in the `TopRight` box, place 1 (bottom right) in `BottomRight`, place 2 (bottom
left) in `BottomLeft`. The player moves, scales and hides these boxes in Kiln's HUD editor like any other, and the lines share
a box with the lines of Kiln mods at the same anchor. EMF's order is kept: a box draws its lines in the order they were
registered, so the lines of one place come in place-then-id order (the id's bytes, so `B` before `a`), and when an id arrives
that sorts before one already shown, Kiln.Ui registers the later lines again in order. A colour of 0 is the line's default
(white); another is `0xRRGGBBAA`. Without Kiln.Ui's claim (an older Kiln.Ui, no client, Kiln.Ui not running) kiln-emf draws the
lines itself as before, at fixed places that the HUD editor cannot move. The claim holds for five seconds and Kiln.Ui renews it
every second from the game's UI tick; when Kiln.Ui stops it gives up the claim at once, and if the tick stops unexpectedly the claim expires and kiln-emf draws the lines again. EMF's `notify` notes stay kiln-emf's.
Seen in a game on client 27234833 (single player): the lines of four EMF mods in the bottom left, bottom right and top right boxes, and nothing drawn at kiln-emf's old places. Not seen: the hand-back to kiln-emf's own drawing when Kiln.Ui stops, and the order when a line comes or goes.
The game's own HUD pieces are arranged separately: see [The game's own HUD parts](#the-games-own-hud-parts).
Native panel authors can use
`kiln.ui.hudpanels` v1 in [`native/core/abi/services/kiln_ui_hudpanels.h`](https://github.com/Kiln-Team/kiln/blob/main/native/core/abi/services/kiln_ui_hudpanels.h).
Call `register_panel`, declare content with `set_visible` and unregister with `release`. Request frames through
`kiln.render.acquire_frames` as usual. Call `read` inside the owner's `kiln.ui.subscribe_frame` callback.
Draw ordinary content only on `KILN_OK` with `KILN_HUD_PANEL_VISIBLE` set.

## The game's own HUD parts

Since 0.2.0-dev.33.1, client mods use `Ui.GameHud` to read and hide parts of the game's HUD. Players can move,
hide and scale play HUD parts in the editor. See [kiln.ui.gamehud](services/game-hud.md#hud-parts-uigame_hud_parts-uigame_hud_scale-since-020-dev331).
It needs the capabilities `ui.game_hud_parts` (move, hide, read) and `ui.game_hud_scale` (scale).

| `GameHudPart` | The piece | Notes |
|---|---|---|
| `Vitals` | Health, mana and stamina | |
| `Buffs` | Buffs and food | Inside `Vitals` |
| `Hotbar` | The hotbar | The play HUD's only: on the inventory and chest screens the hotbar stays as the game draws it, also when this one is moved, scaled or hidden |
| `Compass` | The compass | |
| `Shroud` | The shroud timer and meters | Inside `Compass` |
| `Quests` | The quest tracker | |
| `Oxygen` | Oxygen and the glider | Inside `Hotbar`, and the play HUD's only, like it |
| `Loot` | The loot log | Probably never seen on the current build |
| `Boss` | The boss bar | |
| `Crosshair` | The crosshair | Its rectangle is not in screen space: no layout entry |
| `Chat` | The chat | |
| `Notifications` | The notifications | |
| `Multitool` | The multitool | Probably never seen on the current build |
| `StaminaRing` | Floating stamina ring | Shown beside the player while sprinting, gliding or climbing (since mod API 0.2.80, 0.2.0-dev.33.37) |
| `MapEdge` | World map border art | Hide only, with no rectangle or layout entry (since 1.0) |
| `ShroudMessage` | Message under the Shroud timer, including deadly Shroud warnings | Hide only. The timer stays visible (since 1.0). |

### Read where a part is

`Ui.GameHud.Parts` is a list of detached copies, one per part, in the order above. Each has `Seen`, `Drawn`, the
game's own rectangle in UI units (`GameRect`, a pixel of a 1920x1080 screen) and the rectangle where the part is
drawn now in display pixels (`ScreenRect`, null when Kiln cannot tell). `ScreenRect` has the player's layout applied. Use
it to put your own panel beside the hotbar wherever the player moved it. A hidden part, or one the game is not drawing
(`Drawn` is false), keeps the place it would have. `DisplayName` is the part's name for players in Kiln's language.

```csharp
void PlaceBesideHotbar()
{
    if (!Ui.GameHud.PartsAvailable) return;  // a check only; the read below hooks the HUD, so the first is empty
    if (!Ui.GameHud.TryGetPart(GameHudPart.Hotbar, out var hotbar) || hotbar.ScreenRect is not { } r) return;
    var x = r.X + r.Width + 8;  // eight pixels to its right, where it is now
    var y = r.Y;
    Log.Info($"hotbar at {r.X:0},{r.Y:0}, my panel at {x:0},{y:0}");
}
```

### Hide a part

`Ui.GameHud.Hide(part)` hides a part for your mod and returns a handle you own. Dispose it to show the part again.
Unloading your mod releases it too. A part is hidden while the player's layout hides it **or** any live handle does.
An inner part (`Buffs`, `Shroud`) goes with its outer part.

```csharp
private IDisposable? _compassHidden;

public override void OnLoad()
{
    if (Ui.GameHud.PartsAvailable) _compassHidden = Ui.GameHud.Hide(GameHudPart.Compass);
}

public override void OnUnload() => _compassHidden?.Dispose();
```

`Hide` throws `KilnUnavailableException` where `PartsAvailable` is false. It takes effect at the next UI frame once the
hooks are in.

### Hide the whole play display

Since mod API 0.2.80 (0.2.0-dev.33.37), `Ui.GameHud.HidePlayDisplay(PlayDisplayHoldOptions? options = null)` (capability `ui.game_hud_play_hide`,
checked with `Ui.GameHud.PlayDisplayAvailable`) returns a disposable hold that hides **everything** the game draws in
play — all 14 play HUD parts including the floating stamina ring, interaction prompts, world names and health bars, damage numbers,
tips, banners and vignettes — through the game's single outer opacity scope in `PlayStateUi`.

- Multiple mods' holds are reference-counted; the display stays hidden until the last hold releases.
- Holds release automatically on `Dispose()`, optional `Timeout`, mod unload, a callback fault in the
  holding mod, or leaving the world.
- Menus, dialogs, the pause menu, chat being typed and the death screen remain accessible. Map edge hides are independent.
- By default `HideKilnOverlay` is `false` so a mod's subtitles or skip hints stay visible; pass `HideKilnOverlay = true`
  to hide Kiln's play-time overlays as well (keeping interactive windows, screens, confirmations, safety notices and the
  Kiln menu visible).
- Read the active state at any time with `Ui.GameHud.PlayDisplay` (`IsHidden`, `KilnOverlayHidden`, `HiddenUntil`,
  `Holders`). See [services/game-hud.md](services/game-hud.md#hide-the-play-display)
  for the server-to-client shot-hold example and native hook details.

### When Kiln hooks the HUD

Kiln does not touch the game's HUD for a player who uses none of this. The hooks (one `prepare` of kiln-core) are
installed when **any** of these holds, and not otherwise:

1. the active profile has a saved layout of a part (`_hud-layout.json`, mod `@kiln`, id `game-<name>`);
2. a HUD arrangement is open (`Hud.BeginArrangement`);
3. a mod holds a `Ui.GameHud.Hide` handle;
4. a mod read `Ui.GameHud.Parts` or `TryGetPart` in the last five seconds (`PartsAvailable` is a check only). Read again.
   While it holds, the overlay also draws frames, because the pixel rectangles need the measured display.

With none of them, Kiln.Ui asks for nothing: no hook, no tick work, no frames. Once installed the hooks stay in until the
game ends, but with nothing wanted Kiln clears its edit set (every part is as the game has it) and does no more than look
at the four conditions each UI frame; kiln-core still checks each part as the game opens it (one guarded read and a
compare). An older kiln-core without the parts (a 24-byte table) leaves all of it inert:
`PartsAvailable` is false and `UnavailableReason` says why.

### Arrange the parts

Each part that the game has opened (`Seen`) and whose rectangle lies inside the measured HUD space is an entry of
`Hud.Panels`, next to the mods' panels. Its `ModId` is `@kiln`, its `ModName` is `"Game"`, its `Id` is `game-` and the
part's name (`game-vitals`), and `GamePart` says which part it is (null for every other entry). Entries appear a frame or
two after the hooks are in, so read `Hud.Panels` again.

The entry's `Options` describe the game's own rectangle: `Units` is `Canvas1080` (one unit is the viewport height divided by
1080), and the width and height are the game's. `Resizable` is true only where `ui.game_hud_scale` is on.

**The layout of a game part is the difference from the game's own place.** `Defaults` and a part nobody touched are
`OffsetX = 0`, `OffsetY = 0`, `Scale = 1`, not hidden. `OffsetX` and `OffsetY` are how far the player moved the part from
where the game would draw it, in 1080-high canvas units. The anchor is always the top left and is not used: `SetLayout` with
another anchor is normalised to `TopLeft` (the offsets are kept as given). So a part the game centres stays centred on any
display (16:9 or ultrawide), and an untouched part always follows the game, also after another UI scale or a game update.
Kiln draws nothing for an entry (`IsVisible` is false, there is no preview): the game
draws the part.

`HudArrangement` works on these entries as on any panel (`MoveTo`, `Resize`, `SetHidden`, `SetLayout`, `Reset`, `ResetAll`,
`Apply`, `Cancel`). `Apply` saves the layouts in `_hud-layout.json`, like those of the line boxes. Each UI frame Kiln turns
the entries' effective layouts (the saved one, or the draft while an arrangement is open, so an editor previews live) into
one edit set for kiln-core, and calls it only when the set changed.

- **A hidden part is shown while an arrangement is open**, whether the player's layout or a mod hides it, so an editor can
  select it. It hides again when the arrangement ends.
- **Scale.** kiln-core scales a part about the point of its rectangle nearest a screen edge: its corner, an edge's middle
  or its centre, by the thirds of the HUD space the rectangle's centre is in. Kiln.Ui plans with the same rule, so a
  snapshot's `Rect` and `ScreenRect` are what the game draws. The offset moves the part first, and the scale then happens
  about the pivot at the moved place. The saved numbers (offset, scale) therefore do not depend on the display or on the
  game's own place. `MoveTo(p, x, y)` puts the top left of the **drawn**, scaled rectangle at `x, y` (kept inside the HUD
  space), and Kiln finds the offset that does it. Near the border between two thirds the pivot can jump
  with a small move, and the drawn rectangle can then differ a little from the one asked for. The managed rule and the
  native one are pinned to the same numbers by a test (`GameHudPartsTests`).
- **Nested parts.** `Buffs` is laid out inside `Vitals`, `Shroud` inside `Compass` and `Oxygen` inside `Hotbar`. The
  outer part's move and scale carry the inner part along. The inner part's offset is relative to the game's own place
  inside its outer part: with no layout of its own it follows the outer part. Its `GameRect` is the game's own, without
  the outer part's move. Its `Rect` and `ScreenRect` are the sum: first the inner part's own move and scale, then the
  outer part's scale about the outer part's pivot, on top of the outer part's move. `MoveTo` on the inner part names
  the screen position, and Kiln takes the outer part's scale and move out again to find the inner part's own move.
- A saved layout is a difference in UI units, so it holds on another resolution and follows a change of the game's own
  rectangle (the part keeps the same distance from where the game puts it).
- A profile switch or a managed reload leaves the HUD as the active profile's saved layouts describe it. When Kiln.Ui
  stops, the edit set is cleared.
- Kiln never sets the game's own debug outline, and offers no way to.

### Seen in a game, and not verified

Seen in a real game on client 27234833 (a local world at 2560x1440, with a test mod). This was before the saved layout became
the difference from the game's own place: the layout then held the moved place itself.

- The first read of `Ui.GameHud.Parts` installed the hooks. A later read listed the original 13 parts, and `Hud.Panels`
  has entries for vitals, buffs, hotbar, compass, shroud, quests and chat.
- In an arrangement, `MoveTo` put the vitals at 400, 300 pixels and the buffs (inside them) at 900, 500, and `Resize`
  scaled the hotbar to 1.4. A picture showed each where its reported rectangle says. A compass hidden in the draft stayed
  on screen until `Apply`, then went away.
- `Apply` wrote `_hud-layout.json`. After a restart of the game the same layout was back without a command.
- A `Hide` handle hid the quest tracker, and its release showed it again.
- `ResetAll` and `Apply` put every part back and left the layout file without entries.

Not verified: the layout as a difference from the game's own place, saved and loaded again (it is planned and tested
without the game only) and on another aspect ratio or UI scale, a scaled inner part inside a scaled outer part, a part near a third boundary where the pivot changes, a
profile switch, a managed reload, another resolution or an ultrawide display, and a controller. The managed planning
assumes the game's clip area for the scale pivot is the whole measured HUD space, that a part inside another is positioned
in the outer part's frame, and that the HUD space is a 1080-high canvas (otherwise there are no entries). `Loot` and
`Multitool` are probably never seen on the current build, and `Crosshair` has no screen-space rectangle.

## The player's own bars in the HUD editor

Since 0.2.0-dev.33.5 the **HUD** page of [the Kiln menu](kiln-menu.md#hud-in-a-world) also edits the player's own health, mana and
stamina bars, the panel behind them and the list of buffs and debuffs. It adds no public API: it is Kiln.Ui's own use of the player
bars table's `set_bar_edits` ([services/player-bars.md](services/player-bars.md#moving-reordering-hiding-and-recolouring-the-bars-set_bar_edits)).
The bars are not parts of `Hud.Panels` (the vitals stay one part there); they have a group of
their own in the page's list, **Player bars**, after the game's parts, and the same group in the arrange mode (below).

**What the player can do.** Choose **Health bar**, **Mana bar** or **Stamina bar** to set its offset (two steppers: how far right and
down, in UI units of the 1080 canvas the panels use; Shift steps ten, Ctrl a hundred), hide it, move it up or down in the order of the
three (the others close up around it), and set five colours: the fill, the empty part, the bright end of the fill, the part just lost
and the part just gained. A colour opens the same colour picker mods have (`UiDraw.ColorPicker`: preset swatches and a saturation and
value square beside a hue bar, reached with the mouse, the arrow keys or the controller, and a box for the colour's code). **Game default** clears the
colour (Kiln does not read the game's colours, so the row says "The game's own" instead of showing it). A picked colour
keeps the bar's alpha; only a code with one (`#1E90FF80`) sets it. **Panel and status list** sets the colour of the dark panel behind the bars and whether the status list grows upward from the
bottom of the food icons. **Reset bar** and **Reset all bars** stage the game's own look.

**Dragging the bars in the arrange mode.** The pause menu draws no HUD, so the steppers move a bar blind. In the arrange mode (the
**Arrange on screen** button, or the key given to **Arrange the HUD**), which runs over play where the HUD is drawn, the health, mana
and stamina bars are three more entries of a group **Player bars**, picked, dragged, snapped, nudged with the arrow keys and moved with
the controller's stick as panels are. A bar is an entry only while the bar edits work and the game draws that bar (a bar hidden in the
layout, or one the HUD leaves out, is not there; the vitals part still is). Its outline is the rectangle the game drew; a drag
changes the bar's offset by the pixels moved over the pixels of one UI unit (the bar's own screen size over its canvas size), rounded
to whole units, and the game shows it at once as Kiln's own bar edits. **Apply** saves the bars in the `bars` section together with the
panels, **Cancel** shows the saved bars again, and **Reset selected** clears that bar's offset only (its hide, colours and place in the
order stay). A bar is never scaled and **H** does not hide it in the arrange mode: scale controls are off for it, and hiding, colours and
order stay on the page, which keeps its steppers for exact values. The page's bar edits are off while the arrange mode is open (it holds
the lease), so the two never hold drafts at once.

**Draft, Apply and Discard.** A change is a draft that the game shows at once, as Kiln's own bar edits. (Behind the pause menu the
game draws no HUD, so from there the change is seen once the menu is closed.) While a draft differs from what
is saved, the page holds the same exclusive arrangement lease as the arrange mode: the page's other edits and **Arrange on screen** are
off with a note, and a mod's HUD editor gets `Hud.BeginArrangement()` null as it does while any Kiln editor is open. **Apply** saves the
layout and lets the lease go. **Discard** shows the saved layout again. **Esc** with unsaved changes asks first (Keep editing or
Discard). Leaving the page another way (the rail, closing the menu) drops the draft without asking. As in the arrange mode, a game part hidden in the layout (or by a mod) is drawn again while the lease is held, until Apply or Discard.

**The `bars` section.** Bars are saved in `_hud-layout.json` of the active profile, in a top-level `bars` section next to `mods`. Every
field is optional and left out of the file when it is not set; the section is left out when nothing is. The offsets are UI units, 1080
canvas, as for the panels; a colour is `"#rrggbb"` (the game's own alpha, which it fades and blinks) or `"#rrggbbaa"` (that alpha).

```json
{
  "version": 1,
  "mods": {},
  "bars": {
    "health": { "dx": 12, "dy": -30, "fill": "#c03030", "damage": "#ffc0a0" },
    "mana": { "hidden": true },
    "stamina": { "empty": "#14283c", "heal": "#3c7ae6cc" },
    "order": ["stamina", "health", "mana"],
    "panel": "#202830",
    "statusUp": true
  }
}
```

| Field | Meaning |
|---|---|
| `health`, `mana`, `stamina`: `dx`, `dy` | Offset in UI units, right and down, at most 4000 either way. |
| `hidden` | `true` hides the bar (and the others close up); `false` says "shown" and so overrides a mod's hide. |
| `fill`, `empty`, `fillEnd`, `damage`, `heal` | The bar's colours. With `fill` and no `fillEnd`, the end is the fill lightened. |
| `order` | The three bars from the top down, each once. The editor leaves it out when it is the game's. |
| `panel` | The colour of the panel behind the bars. |
| `statusUp` | `true`: the status list grows upward. `false` says "the game's own direction". |

The reader is forgiving: a field of the wrong kind or out of range, a colour that is not a hex string, or an order that is not each bar
once is dropped by itself, and the rest of the file is read as before; names it does not know are ignored. Older Kiln builds read only
`version` and `mods`, so they load a file with a `bars` section as they load any file; but an older Kiln that saves its own panels
writes the file again with just those two, which drops the `bars` section.

**How it reaches the game.** Kiln.Ui writes the active profile's `bars` as owner 0, Kiln's own set, through `set_bar_edits` from the
game's UI tick, when the layout changes, a profile is switched to, or a world starts; the editor's unsaved draft is written the same
way while it exists. The table merges owner 0 ahead of every mod's set per field, so a mod that moves, hides or recolours a bar never
overrides what the player set, and takes over again where the player has set nothing. A profile with no bars causes no call. The first
call that sets anything installs the hooks.

**When it is not available.** Without a kiln-core that has `set_bar_edits` (0.2.0-dev.33.5), or on a game build where the capability
rows `ui.player_bar_edits` and `ui.player_bar_panel` are off, the rows say "Not available", the controls are dimmed and the inspector
gives the reason: the capability's sentence, or what the table's status says after an edit went in. The two rows are separate: the panel's
colour can be off while the rest works. Nothing throws, and a saved `bars` section is kept as it is.

**Seen in a game, and not.** Seen on client 27234833, single player, 2560x1440: the page and its picker with the mouse; a moved,
recoloured and reordered health bar, a hidden one, the panel's colour and the status list's direction applied by **Apply**,
written to `_hud-layout.json` and drawn in play; **Reset all bars**; the **Esc** question; the saved layout applied again when
the game is started anew. In the arrange mode: the outlines on the health and mana bars, the mana bar dragged with the mouse and
following the pointer, nudged with the arrow keys, saved by **Apply** and put back by **Reset selected**. Not seen: the stamina
bar (the test character shows stamina as a ring), a controller on the page, in the picker and in the arrange mode, other
resolutions, Kiln sizes and languages, a profile switch, a mod's own bar edits next to the player's (the table's merge was seen
through the debug bridge), and the unavailable states on an older core or game build.

## Your layouts (since 1.0)

Moved your windows and your HUD the way you like them? Save that as a layout, call it up again with one click, and share it with
a friend as a short text. In a world: **Kiln's menu > HUD > Layouts**, at the top of the list.

- **Save layout** keeps what is on your screen now under a name. **Use** puts it back, all of it at once and without a restart.
  **Undo** brings back what you had before that click, also after you closed the game.
- **Copy** puts the layout on your clipboard as a text that starts with `KILNUI1:`. Send it to a friend. It is about 800
  characters for 40 windows and HUD pieces, so it fits into one Discord message (2,000 characters).
- **Paste** reads such a text from your clipboard, also with other words around it. First you see what is in it: its name, how
  many windows and HUD pieces it places, which HUD pieces it hides, and what belongs to mods you don't have. **Save layout** keeps
  it. Nothing on your screen changes until you click **Use**.
- **Save over**, **Rename** and **Remove** are there for each saved layout. Remove takes only the saved layout away: your screen
  stays as it is.

**What a layout holds:** where your windows and mods' screens are and how big they are, where the pieces of the HUD are, how big
they are and which ones are hidden, and the place and order of the health, mana and stamina bars. **What it doesn't hold:**
colours, text size, the look of windows, keys and see-through settings. They stay as you have them.

- What a layout doesn't name stays where it is: a window you never moved, or a mod you installed after you saved it. The game's
  HUD pieces are always named, so one that was at its own place goes back there.
- A window its mod fixed in place stays fixed.
- Places of mods you don't have are kept. They count once you install the mod.
- Your friend's screen may have another size. Mods' HUD panels keep to the corner, edge or middle they are nearest to, the
  game's pieces keep to their side of the screen, and windows keep their place as a part of the screen. Everything is moved back
  inside where it would stick out.
- While a HUD editor has changes you did not apply, **Use** and **Undo** wait: apply or discard them first.
- Your layouts are the same in every profile. What is on your screen, and Undo, belong to the profile you play.

### The files

`<game>/kiln/data/kiln-ui/layouts.json` holds the layouts. It is outside the profiles, so a layout you made in one is there in
the next. `_ui-layout-undo.json` in the profile's config folder holds the name of the layout used last and what was there before
it. Close the game before you edit or delete one. Kiln writes them about half a second after a change and when the game quits, as a
whole new file put in place. A file it can't read, or one a newer Kiln wrote, is left as it is: then what you save stays only until you
close the game, and the page says so.

```json
{
  "version": 1,
  "layouts": [
    {
      "name": "Raid",
      "width": 1920,
      "mods": {
        "@kiln": { "hud": {
          "game-vitals": { "anchor": "TopLeft", "offsetX": 700, "offsetY": -40, "scale": 1.25, "hidden": false, "follow": 0.5 },
          "game-compass": null
        } },
        "my-mod": { "windows": { "list": { "x": 0.25, "y": 0.5, "width": 400, "height": 300 } } }
      },
      "bars": { "mana": { "dx": 120, "dy": -40, "hidden": false }, "order": ["health", "mana", "stamina"], "statusUp": false }
    }
  ]
}
```

The entries are the ones of `ui-placement.json` and `_hud-layout.json`; `null` means "at its own place". `width` is the width of
the display it was made on, for a height of 1080, and `follow` says how much of a difference in width a piece of the game's HUD
goes along with (0.5: it was moved from the left to the middle).

### Layouts from a mod

`Ui.Layouts` does what the page does. The layouts are the player's own: change one when they asked for it, for example with a
button of your mod. Any thread. On a server there are none, and every call does nothing.

| Do | Read it back |
|---|---|
| `Save(name)`: what is on the screen now, over a layout of that name | `All`, `Find(name)`: a `UiLayoutInfo` with the name and what it holds |
| `Use(name)`, `Undo()`: a `UiLayoutResult` | `LastUsed`, `CanUndo`, the event `Applied` (`null` after an undo) |
| `Rename(name, newName)`, `Remove(name)` | `All`, `Find(name)` |
| `SaveCode(text)`: a layout from a code, "Raid (2)" where the name is taken | `ToCode(name)`, `TryReadCode(text, out layout, out reason)`: what a code holds, or why it holds nothing |

```csharp
// a button of your mod: the layout "Building" while the player builds, and back
void Toggle()
{
    if (Ui.Layouts.LastUsed?.DisplayName == "Building" && Ui.Layouts.CanUndo) Ui.Layouts.Undo();
    else if (Ui.Layouts.Use("Building") == UiLayoutResult.NotFound)
        Hud.Toast("Save a layout called Building first: Kiln's menu > HUD > Layouts.");
}
```

```csharp
// your mod comes with a layout: say what it holds, and save it when the player wants it
void Offer(string code)
{
    if (!Ui.Layouts.TryReadCode(code, out var layout, out var reason))
    {
        Hud.Toast(reason);
        return;
    }
    if (Ui.Layouts.Find(layout.DisplayName) is null) Ui.Layouts.SaveCode(code);
    Hud.Toast($"{layout.DisplayName} is under Kiln's menu > HUD > Layouts. It places {layout.Windows} windows and hides {layout.Hidden.Count} HUD pieces.");
}
```

`Use` answers `EditorOpen` while a HUD editor has the arrangement (your own `Hud.BeginArrangement` counts too): nothing changed,
so try again when it is closed. A window's place is in a layout only when it has `RememberPlacement`, and a panel's when it is a
`Hud.Panel`.

Tested without a game (Kiln.Ui's own code over a model of its windows, at 1280x800, 1920x1080, 3440x1440 and 3840x2160). Not yet
seen in a running game.

## The EMF HUD layout, read once

A player who arranged the HUD with EMF's HUD editor has `<game>/emf/hud/<name>.json` files (format 1). The first time Kiln runs
for a profile that has no layout of its own, it reads the active one into that profile, so the HUD looks as it did. This is
Kiln.Ui's own step (`EmfHudImport.cs`): no API, and EMF's files are only read, never changed.

**When.** Once per profile (the layout file is per profile), at a game UI tick, when all of these hold:

1. there is no marker `emf/hud-import.json` in the profile's config folder;
2. the profile's `_hud-layout.json` was read, has no entry of a game part (`@kiln` / `game-*`) and no `bars` section (a
   profile that has them gets the marker `existing-layout` and is never imported into), and no active unsaved draft on game
   parts or player bars is open (an open draft defers the import until Apply or Cancel/Discard);
3. an EMF layout file exists, and the game's UI space has been measured. The measurement comes from the game's HUD parts read
   (`HudPanels.MeasuredGameWidth`); with a layout file present Kiln asks for that read at each tick until it has one, so nothing
   hooks the game's HUD for a player who has no EMF layout. Where the HUD parts are not available on the game build, the import
   waits for ever and nothing is written.

The file is `emf/hud/<slug>.json` under the game folder for the layout named in `emf/emf_core.ini`, `[hud_editor]
active_layout` (EMF's own default is `Default`), the slug being EMF's file-name rule (lower-case ASCII letters and digits,
other runs become `-`, a name with other letters gets a hash after it); when that file is missing, `default.json`. Only the
active layout is read, not the others. The file's text is taken as UTF-8 or UTF-16 with a byte order mark; an `emf_core.ini` in
the system's ANSI code page is read as UTF-8, so a non-ASCII layout name in it may not find its file (the fallback is
`default.json`).

**Afterwards** Kiln writes the marker `emf/hud-import.json` (under the profile's config folder, next to the EMF mods' ini files)
and one `info` line to `kiln.log`. The marker says what was done (`imported`, `nothing`, `no-layout`, `existing-layout` or
`refused`), when, from which file and layout, the UI width it used, the game parts, whether bars were imported, the line boxes
set and the ones left out, and the fields dropped. Writing the marker for a profile with no EMF layout (or one that already has a
layout, or a file Kiln cannot use) is deliberate: it keeps Kiln from looking in EMF's folder every session, and from importing
into a layout the player emptied later. Delete the marker to have Kiln look again (a profile that still has no layout of its
own). If `_hud-layout.json` could not be read (Kiln keeps edits in memory this start), nothing is imported and no marker is
written.

**What becomes what.** EMF's `x` and `y` are percents (-100 to 100, in hundredths) of the game's UI space, 1080 units high and
1080 times the aspect ratio wide; the file does not say which aspect ratio it was made on, so the width measured now is used.

| EMF `elements` key | Kiln |
|---|---|
| the 14 game parts: `playerStatusParent` (vitals), `buffRow`, `doActionbar` (hotbar), `compassSurvivalMeterParent`, `meterParent` (shroud), `journalInfo` (quests), `headDiveAndGliderParent` (oxygen), `lootLogRoot`, `bossRoot`, `crosshairAligner`, `chatParent`, `notificationParent`, `multiToolRoot`, `floatingResourceWidgetRoot` | the game part's layout (`@kiln` / `game-<part>`, top left): `offsetX = x / 100 × width`, `offsetY = y / 100 × 1080`, at most 4000 either way, `scale` 0.5 to 2, `hidden` as it is. An element at the defaults makes no entry. |
| `bar:health`, `bar:mana`, `bar:stamina` | the bar's `dx`, `dy` (the same two products, rounded to whole units, at most 4000) and `hidden`. A scale is ignored (a bar has none). |
| `lines:top_right`, `lines:bottom_right`, `lines:bottom_left` | only `scale` and `hidden` of the matching line box (`TopRight`, `BottomRight`, `BottomLeft`), at Kiln's own default position, and only when that box has already been drawn and the profile has no saved override or active arrangement draft for it (see the limits). |

| EMF top-level field | Kiln |
|---|---|
| `vitals_order` | the `bars` section's `order`, unless it is the game's order (health, mana, stamina). |
| `buffs_up` | `statusUp` when `true`. |
| `colours.<bar>.fill`, `.empty`, `.end`, `.damage`, `.heal` | the bar's `fill`, `empty`, `fillEnd`, `damage`, `heal`. `"game"` leaves the colour unset. `"#rrggbb"` keeps the game's alpha, as in Kiln. An explicit alpha of `00` (EMF: see-through) is stored as `01`, because Kiln reads alpha 0 as "the game's alpha". |
| `colours.panel` | `panel`. |
| `format`, `name`, `build`, unknown keys | `format` above 1 imports nothing, and the marker says why; the rest is not read. |

The reader is forgiving, as EMF's: names are read in any case, a field that is not understood (not a number, outside the range,
not a colour, a bad order) drops only itself and is listed in the marker's `notes`, an unknown element is skipped, and a
repeated name keeps its last value.

**Limits.**

- The stacks' places are not imported: a saved line box is absolute (an anchor and an offset from it), and Kiln's boxes start
  where its look puts them, which is known only after a box has been drawn. These shared line boxes also hold other mods' HUD
  lines, so Kiln keeps one pass only and never writes a box's look later or overwrites a player's edit: `scale` and `hidden`
  are saved only when the box was already drawn at import time and has no saved override or arrangement draft in the profile,
  at Kiln's own default place. Any omitted box is listed under `lineBoxesLeftOut` (with the reason in `notes` and `kiln.log`)
  and stays as Kiln has it; if nothing was written at all, the marker records `nothing`.
- The aspect ratio of the screen EMF's layout was made on is not recorded, so a layout made on another ratio lands elsewhere.
- Only the active layout is read, and only once; later changes in EMF's editor are not followed.

Seen in a game once (client 27234833, 2560x1440): a hand-written layout with the vitals moved and scaled, the hotbar moved, a bar moved, the bar order, two colours, the panel colour and the status list's direction was read into an empty profile, drawn as written, and the marker was written. Not seen: a second start, a layout an EMF install wrote, another aspect ratio, the refusals. The rest is tested without a game: the converter, the run-once rules and the files it reads are
unit tests (`EmfHudImportTests`). To try it, put a hand-written `emf/hud/default.json` in the game folder (for example the one
under Format below), start Kiln with a profile that has no HUD layout, and look at the HUD page and `emf/hud-import.json`.

Format of the file (EMF's, format 1):

```json
{"format":1,"name":"Default","build":1317040,
 "vitals_order":["mana","health","stamina"],"buffs_up":true,
 "colours":{"health":{"fill":"#ff4040","end":"#ff9090","damage":"#ffc0a0"},"mana":{"empty":"#00000000"},"panel":"#20202080"},
 "elements":{"playerStatusParent":{"x":5,"y":-2.5,"scale":1.25,"hidden":false},
             "bar:mana":{"x":1,"y":0,"scale":1,"hidden":false},
             "lines:top_right":{"x":-3,"y":4,"scale":0.8,"hidden":false}}}
```

## Floating damage numbers

Client mods can change text and colour on floating damage numbers before they draw (`Ui.DamageNumbers.Subscribe`), hide
the game's numbers globally (`Ui.DamageNumbers.Hidden`) or per hit (`DamageNumberEvent.Hide`), and read live per-frame
positions, ages, scale, alpha and hit metadata (`Ui.DamageNumbers.Live` / `CopyLive`). Requires capability
`ui.damage_numbers` (`kiln.ui.damagenumbers` v1). See [services/damage-numbers.md](services/damage-numbers.md).

## Enemy health bars

Client mods can hide Enshrouded's overhead hostile health bars and level badges globally (`Ui.EnemyBars.Hidden`) or per
entity (`Ui.EnemyBars.Hide`, `Show`, `ClearHidden`, `IsHidden`) without touching saved HUD settings, and read live
canvas and screen anchors (`Ui.EnemyBars.Live`, `CopyLive`, `TryGetAnchor`, captured even while hidden by a mod).
Requires capability `ui.enemy_bars` (`kiln.ui.enemybars` v1). See [services/enemy-bars.md](services/enemy-bars.md).

## The player's own HUD bars

Client mods can read where the game drew each of the local player's own bars (health, mana, stamina, focus) in the
latest UI frame, in canvas units and window pixels at the current resolution, UI scale and HUD layout, whether it drew
the bar, and its value and max (`Ui.PlayerBars.TryGet`, `CopyAll`: value structs, no allocation). They can draw the game's
own tick marks across a bar at every multiple of a spacing in the bar's value units (`Ui.PlayerBars.SetTickSpacing`;
the game itself uses it only on the mana bar, one tick per cast of the selected spell), and play the HUD's own
focus-full cue (`Ui.PlayerBars.PlayFocusFullCue`). Requires capability `ui.player_bars` (the cue: `ui.focus_full_cue`;
`kiln.ui.playerbars` v1). See [services/player-bars.md](services/player-bars.md). The game's weapon glow and sound when
focus fills: [services/special-ability.md](services/special-ability.md).

## Game-look foundation

Since 0.2.0-dev.32.2 (normal API since 1.0.0; an older SDK asks for `KILNX033` in `NoWarn`). The foundation of
Kiln's in-game UI in the game's own look, which Kiln's menu, its window frame, its toasts and its widgets are built on,
and which mods use too: `UiGameLook.Tokens` (the design's colours, sizes, type styles and motion, with the player's text
size, reduced motion and sound switch; `ui.TokenOverride`, `ui.TokenLook()`), `UiGameLook.Scale` (the one UI scale: the
game's pixels per UI unit times the player's Kiln size), the type styles `GameTextStyle.UiScreenTitle` to
`GameTextStyle.UiPlaceholder` (`ui.StyledText`, `ui.MeasureStyledText`, `RenderDraw.GameText`), the game's UI art
(`UiGameLook.Art`, `UiGameLook.ArtAt`, `ui.NineSlice`, `ui.NineSliceImage`), its menu sounds (`UiGameLook.PlaySound`) and
its controller glyphs (`UiGameLook.PadGlyph`). Everything of the game's is read from the player's own game files at run
time, never shipped; where it cannot be read the UI stays usable (flat colours, the system font, no sound). The guide:
[modding/game-look-ui.md](modding/game-look-ui.md).

Native plugins have the same through the `kiln.ui.theme` service (`native/core/abi/services/kiln_ui_theme.h`), the
window frame, notices and HUD boxes through `kiln.ui.chrome` (`kiln_ui_chrome.h`).

## Game-look widgets

Since 0.2.0-dev.32.2: the widget set Kiln's menu is drawn with, for mods' windows too: `ui.ActionButton`,
`ui.Toggle`, `ui.CheckOption`, `ui.ValueSlider`, `ui.Dropdown`, `ui.TextBox`, `ui.SearchField`, `ui.TabStrip`,
`ui.KeyHint`, `ui.HintBar`, `ui.ListRow` in a `UiScrollList`, `ui.Card`, `ui.ItemSlotTile`, `ui.ValueRow`,
`ui.StateBadge`, `ui.InfoTip`, `ui.InfoLine`, `ui.Meter`, `ui.SectionDivider`, `ui.FocusRing`, `ui.BeginGamePanel` /
`ui.EndGamePanel`, with `UiWidgetOptions`, `ui.PlaceNextWidget`, `ui.LastWidget` and `UiWidgets.Available`; and
`UiLetterBoard` for typing with a controller. A widget clipped or scrolled out of its window or child still records its
real screen-space bounds, id and flags in `ui.LastWidget` (native `kiln.ui.widgets` `state()`) with `Result = None` so
layouts that chain from `LastWidget.MaxY` and overlays drawn over `LastWidget` never read a stale earlier widget; when
the current window skips items (`SkipItems`), `LastWidget` is cleared to `default` and `InfoTip` draws nothing. One
section each, with examples:
[modding/game-look-ui.md](modding/game-look-ui.md#the-widget-set). Native plugins: `kiln.ui.widgets`
(`native/core/abi/services/kiln_ui_widgets.h`). Since 0.2.0-dev.32.9 the table also has `item_slot_look` (the item slot
drawn only, for a page that handles its slots' drag and drop; managed: `UiKit.ItemSlot`) and `hint_bar_size` (the hint
bar's size, to share a foot with a message; managed: `ui.MeasureHintBar`): check `header.size` before calling them.
`KilnUiSlotLook` is 72 bytes: `look` is a mask of `KILN_UI_SLOT_HOVERED`, `_PRESSED`, `_FOCUSED`, `_SELECTED` and
`_DISABLED`; `corner` draws a count or a short word on a dark plate in the bottom right.

## Working on Kiln's UI (contributors)

Kiln's in-game UI can be drawn without the game:

- `native/services/ui/tests/render_harness/` ([README](../../native/services/ui/tests/render_harness/README.md)) draws
  Kiln's native drawing (the foundation, the widgets, the window frame and notices) with Dear ImGui's software rasteriser
  into PNGs, with the game's fonts and textures read from a local game install when there is one (neutral placeholders
  otherwise), and checks what the pictures rely on (`run.sh --check`).
- `tools/ui-preview/` ([README](../../tools/ui-preview/README.md)) runs Kiln.Ui's real pages (the Kiln menu, its
  sections) against that native code and writes PNGs. Its plate gate, `tools/ui-preview/gate.sh`, compares the pages'
  scenes with the approved design's plates region by region and fails a region over its limit; a lane changing a page
  runs it with `--require <lane>` (the plate's owner in `tools/ui-preview/plates.json`), so a region its scene still
  leaves unimplemented fails too. The README has the options and how to add a scene.

Game assets stay out of the tree: the harness and the preview read them from the local install at run time into
`$KILN_OUT`, never into the repository.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Ui.Values.OpenTooltipDetails()` / `CloseTooltipDetails()` → the Gate's `LocalUi.DetailsOpen`.
- `Ui.Inventory.Mark(item, mark)` / `Unmark` / `ClearMarks` → `Ui.Inventory.MarkOf(item)` (new): the calling mod's own mark, or null.
- `Ui.Menus.KilnEntryVisible` can be read as well as set (new): whether the Kiln entry shows in the game menu.
- `Hud.Show(id, ...)` / `Hud.Remove(id)` → `Hud.Find(id)` (new): the line with that id, or null.

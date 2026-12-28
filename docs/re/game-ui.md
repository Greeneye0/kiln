# The game's own UI (client 26404966): screens, menus, crafting menus, fonts

Client Steam build 26404966 (`enshrouded.exe` sha256 `ce6fdba6…`). RVAs are this build's. Sources: Ghidra 12.1.2
headless decompiles of an analysed copy of the exe, python/capstone byte scans (string and call cross references),
the game's reflection (`tools/kfc types`), the game's UI data decoded offline (`tools/kfc decode` of
`keen::FbUiBundle` 46e14df6-… and `keen::UiFontResource` 9538a125-…), ShroudForge 1.7.6/1.7.7 (MIT, its native main-menu
entry), and a real client ("Runtime" below). Symbols: `sigdb/symbols/client.d/ui.json`. Service:
`native/services/ui/game.cpp`; usage: `docs/kiln/ui.md` "The game's own UI".

Tags: **[dis]** read from the disassembly / decompile (static, proven for this build), **[refl]** the game's
reflection, **[data]** the game's UI data, **[sf]** ShroudForge's shipped implementation, **[rt]** seen at run time,
**[hyp]** hypothesis (not proven).

## 1. Architecture: immediate-mode UI built every frame
- The UI is **code-driven immediate mode** ("GameUi"), not data-driven layouts: each frame, functions like
  `doPlayStateUi()` / `doCraftingMenu` / `doNpcInteractionWindow` (their names are window-id strings in the exe) open
  frames by name or hash, lay out children, draw text and images and ask for input. Persistent per-widget state lives in
  a hash-keyed store (`0x11a0610(frame, u64 hash, size, ctor, 1)` returns the state block; `0x11bacb0(state)` = "just
  created", i.e. the widget appeared this frame). **[dis]**
- The data side is configuration only: `keen::FbUiBundle` (81976-byte struct, one resource) holds styles, colours,
  textures, loca tags, sounds and lists for every menu (`menu.crafting.recipes` is the crafting menu's tab layout,
  §5). **[refl] [data]**
- App start creates the `GameUiSystem` (`0xa43f90`, "[app] Could not create GameUiSystem"; stored at gameApp+0x5b0)
  with an update callback, **GameUiFrame `0xbd0eb0`** (`lea rax, [rip+…]` at `0x85325d`, desc+0xc0 → system+0xf60).
  The system's update `0xa4fa60` calls it as `fn(system+0x10, p2)`. **[dis]**
- GameUiFrame builds a frame context on its stack (`0xa3c910(ctx, sys10, p2)`) and publishes it in the global
  **UiApp `0x283f4a8`** for the frame (`DAT_14283f4a8 = &ctx`), then clears it at the end (`0xa50d60(0)`). Every UI
  function reads `*(UiApp)`: `+0xc8` is the FbUiBundle config, `+0xd0` the persistent **GameUiData**. UiApp is only
  valid while GameUiFrame runs (content-data saw it null in a client-world Pre). **[dis]**
- Thread: one UI thread builds every frame in every state, worlds or not (the main menu has no world step). It is the
  game's main thread (managed thread 2, which also steps the client world). **[rt]**

## 2. State: which screen is open
| What | Where | Evidence |
|---|---|---|
| GameUiData | `*(sys10 + 0x48)` (GameUiFrame's first argument; `0xa4bf60` reads it into the ctx) = `*(ctx + 0xd0)` | [dis] |
| GameUi state | `*(GameUiData + 0)` | [dis] |
| **keen::UiState** (u8) | state `+0xc`: 0 None, 1 Preload (title), 2 PreGame (main menu), 3 Load, 4 LoreIntro, 5 LoreOutro, 6 Credits, 7 Play | [refl] enum; [dis] GameUiFrame's `switch (*(state+0xc))` at `0xbd137b`: 1 → `0xc6d090` (title screen window), 2 → `0xc69f70` (PreGame: "[GameUi] Entered PreGame", main menu `0xc2a320`), 3 → `0xc1a930` (loading), 4/5 → lore screens, 6 → `0xb81a40` (credits), 7 → `0xc602f0` (PlayStateUi) |
| Play data | state `+0x38` | [dis] PlayStateUi `0xc602f0` |
| **keen::HudScreenType** (u8) | play `+0x1cd8`; `+0x1cd9` the screen to return to | [refl] enum (54 values: 1 InGame, 2 SystemMenu, 3 SettingsMenu, 4 InGameMenu, 5 Map, 6 Journal, 7 Character, 8 PlayerCrafting, 9 Backpack, 10 SkillTree, 22 StorageChest, 25 StationBasedCrafting, 26 NpcDialog, 27 NpcCrafting, 28 FactoryCrafting, 43 TextChat, 51 NoUi, …); [dis] PlayStateUi returns at once for 0x33 (NoUi) and 0; the system menu returns unless it is 2 |
| Station workshop (u32) | play `+0x2e48`: the **keen::WorkshopId** of the crafting station in use (**[rt]**: the Workbench gave 0x4da88f73 here and as the builder's argument; first read as an entity id); `+0x2c50` set for NPC crafting | [dis] PlayStateUi keys the station's UI state by it; the HUD dispatcher passes it to the crafting builder for 25/27 |
| Text language | `*(GameUiData + 0x33ce8)` = LocaPool, `+0xd8` keen::LanguageId (docs/re/content.md 8.1) | [dis] the UI text getter `0xaff910` |

- Screen changes are **queued commands**, not direct writes: `toggleHudScreen 0xd74770(ui, type)` appends
  `{u8 1, u8 type}` to a command buffer at `*(GameUiData+0x33ce0)` ("[GameUi] toggleHudScreen to %k"); 85 callers.
  The game applies it later; the HUD screen byte above is what the UI draws. **[dis]**
- The HUD screen dispatcher `0xbe86f0(type, mode)` draws the full-screen menus: 2 → the system menu `0xcd55b0`,
  3 → settings `0xcd7970`, 25/27 → the crafting builder for the station's workshop; for the tabbed in-game menu it
  maps the screen to a tab (5 Map → tab 1, 6 Journal → 2, 7 Character → 5, 8 PlayerCrafting → 3, 9 Backpack → 4,
  10 SkillTree → 6, 44 Social → 0; tab in GameUiData `+0x31e88`) and draws that tab (crafting = `0xb80050`). **[dis]**
- Kiln reads these after each GameUiFrame (hook) and reports `KilnUiScreen`: ui_state, hud_screen, the station's
  workshop, the crafting menu (§5), language, UI thread, frame. **[dis] [rt]**
- Seen at run time: title Preload → PreGame (main menu) → None → Load → Play (HUD 0, then 1 InGame); Escape = 2;
  the tabbed menu (inventory, its crafting and map tabs) = **4** (the crafting tab is told apart by the crafting
  builder running); M = 5 (Map); a chest = 22; the Workbench = 25; Return to Main Menu = Load → None → PreGame. **[rt]**

## 3. Menus and their entries
### The main menu (PreGame landing page)
- PreGame `0xc69f70` → main menu window `0xc2a320` ("pregameMainMenuWindow", "mainMenuEntries"). Its entries are drawn
  by **MainMenuEntry `0xc2cbb0(state, desc)`** (only caller: this builder, 10 calls), `desc` = 32 bytes
  `{const char* text; u64 len; u64 fnv64(text); u8 options[8]}`; returns true when the entry is activated. **[dis] [sf]**
- Entries in order (config tags at FbUiBundle offsets; the strings are loca): Play `+0x5f90` (→ PreGame page 8),
  a link `+0x6030` ("%s <img external_link>"), **Settings** `+0x4c70` (→ page 5; drawn with "%s <img attention_dot>"
  when there is news), `+0x6000`, `+0x5ff0` (conditional), `+0x6010` (→ page 6), Quit `+0x6020` (→ `0xd71220`, the
  game's quit). A second layout branch (`+0x5fa0`…) has its own Settings entry. **[dis]**
- PreGame pages: `0xd49980(pregame, page)` ("[GameUi] PreGame: Go to %k", page at `+0x24c`); the main menu's own
  sub-pages `0xd497e0` (Landing 0 / CharacterSelection 1 / CharacterCreation 2, at `+0x4c`). **[dis]**
  Corrected on 26430625 (see "Main-menu pages" below): the `+0x6010` entry's page 6 is **Credits**;
  MainMenuEntry's first argument is `pregame+8`, not the PreGame block; the sub-page byte is `pregame+0x54`.

### The system (pause) menu
- `0xcd55b0` ("SystemMenu", "systemMenuContent", "menuLayouter"; "[GameUi] System Menu opened"), drawn while the HUD
  screen is 2. Entries go through **SystemMenuEntry `0xcb4710(text*, u8 1, u8 attention)`** (17 call sites in 4
  menus: `0xbba4b0`, `0xc65ae0`, the system menu, `0xcefa30`); `text` = 24 bytes `{ptr, len, fnv64}`; returns true on
  activation (and plays the click sound `cfg+0x124e0`). **[dis]**
- Entries: Resume `+0x6e60` (→ toggleHudScreen 1), **Settings** `+0x4c70` (→ sub-state 1), `+0x73b0` (4),
  `+0x7600` (2), `+0x9fa0` (3, conditional), a toggle `+0x8470`/`+0x8480`, `+0x5f20` (5, conditional), `+0xaf90`
  (→ screen 40 RedeemCommerceProducts), `+0xaf70` (→ 39 TwitchDrops), spacing, `+0x6e70` (→ `0xd6d480`, leave to the
  main menu), `+0x6e90` (→ `0xd71220`, quit), then the build number ("%s %u"). **[dis]**

### How an entry works (focus, gamepad, keyboard)
- An entry renderer opens a child frame, registers it with the layouter's navigation (`0xa41ed0(ui, frame)`), asks
  for hover / focus (`0xa4d1f0`), builds the confirm action hint (`0xb240b0(…, 0, 1)`), reads the activation
  (`0xa470d0`), draws the label (`0xd0d2d0(text, state, p2)`) and the attention marker. Gamepad and keyboard
  navigation is therefore the layouter's: an entry drawn through the same renderer inside the same layout is focusable
  and activatable like the game's own. **[dis]**; **[sf]** ShroudForge's "ShroudForge" entry behaves so in 1.7.6.
- The text's third field is FNV-1a 64 over the bytes (sign-extended, like the game's own producer; the empty text
  carries the offset basis 0xcbf29ce484222325 in `0xaff910`). It is the widget identity: a unique label gives a unique
  entry. **[dis] [sf]**
- Text lifetime: the game passes loca strings and frame-allocator strings; the UI may keep the pointer until the frame
  renders **[hyp]**, so Kiln interns labels for the process.

### Layout and scrolling (client 26430625, static only, nothing of it run)
Asked for a scrolling main and pause menu (2026-11-13: many rows before Settings push Quit off a 1080p screen). RVAs
of 5d9ef2f1. Helper: `kx.py` (copied from the NoClip research) over the exe as a file.
- **No cursor.** An entry is a frame of the game's retained layout tree, not a row at a cursor: SystemMenuEntry
  `0xcb47f0` opens a child frame of the current parent (`0xa3cbd0(&frame, 0)`; the frame handle at `+8`), sizes it
  (`0x11cf360(frame, {1.0, 0})`: full width, height from content), registers it for navigation (`0xa41fb0(UiApp,
  frame)`), asks for hover/focus (`0xa4d2d0`, `0xa471b0`), draws the label (`0xd0d3b0`) and closes the frame
  (`0xa40080`). Positions are computed by the layouter from the tree, so neither the row height nor the list's top is
  a number the entry code reads. **[dis]**
- **The pause menu's tree** (builder around `0xcd60f9`): a frame "systemMenuContent" (`0xa3cf70`, hash
  0xca8fd50ed1226434), inside it "menuLayouter" (`0xa3cb10`, hash 0x84a61178ec189a93; a value 25 or 40 picked by the byte at
  `rbp+0xb60`, use not traced; `0xa47740` with {0xe6000000, 1.0}), inside that a column frame (`0xa3c790`) whose width is the UI scale
  (`0xd46090(UiApp, 1.4, 0.8)`) times 300 units, then the entries: Resume (`call 0xcb47f0` at `0xcd63ab`), Settings
  (`0xcd6546`, the site Kiln draws before), and the rest down to Quit. **[dis]**
- **The game's own scroll view exists:** `keen::GameUiScrollingLayout`. Begin **`0xa3e020(layout*, u8 dl, state*,
  r9, params*)`**: `layout` is the caller's storage (at least 0x470 bytes: an outer frame at `+8`, a content frame at
  `+0x38`, the copied parameters from `+0x58`), `params` a `GameUiScrollingLayoutParameterData` (0x184 bytes copied;
  fields named in the reflection strings: enableScrollbar, forceScrollbar, doScissorWhenScrolling,
  useAutoScrolling, scrollingHotKeyMask, showScrollHint, scrollbarAlignment, scrollBar), `state` a per-call-site block
  from the UI's hash-keyed state store (`0x11a06e0(store, hash, size, ctor, 1)`; the credits use hash
  0xeb56c10a5766ad62, size 4). It names the outer frame "GameUiScrollingLayout" and, vertically, moves the content
  frame by the scroll offset (`0x11cf380(content, {0, offset})`). End **`0xa40160(layout*)`** (85 callers). The
  credits (`0xb81ecc` … `0xb82a3e`) and the recipe info panel ("infoScroller", `0xbb5f66`) use it; the parameter
  block is built by `0xa3eeb0` (defaults) and `0xa3df20` plus the scrollbar look copied from the UI bundle
  (`UiApp+0xc8` at `+0xfa84…+0xfb04`). Frame state `keen::UiFrameScrollState` {scrollOffset, scrollAreaSize}.
  **[dis] [refl]**
- **Settled for the experiment (2026-11-13, static):**
  - Layout nodes: `+0x6c` alignment (u16, `0x11ced70`), `+0x90` size (two floats, `0x11cf360`; 0 = fixed or from
    content, 1.0 = the parent's), `+0xb8` stack kind (1 `0x11ceff0`, 2 `0x11cf380`: the column's kind, entries one
    below the other) with its spacing at `+0xc0`, `+0x114` the rectangle x, y, w, h (`0x11b67d0` returns it). A frame
    builder holds its node at `+8`. **[dis]**
  - The column: `0xa3c790(&col, 0)` (a stack of kind 2, no spacing) at `0xcd620a`, fixed width (`0x11ceea0`, 300 ×
    scale), size {0, 1.0} (as tall as its parent), alignment 0x201, then a flexible spacer (`0xb2a8e0(col, {1, 1})`),
    the navigation scope (`0xa3f790(rbp+0x7b0)`), Resume … Quit, a fixed and a flexible spacer, the build number,
    the scope's end (`0xa419d0`), and the column's end `0xa40080(&col)` at `0xcd6bbe`. Between `0xcd620f` and
    `0xcd6bbe` no jump leaves and none comes in from outside, and there is no `ret`: every call that opens the column
    closes it. So the column's height is bounded (its parent's), and the flexible spacers centre the entries; with too
    many entries they overflow the column. **[dis]**
  - `GameUiScrollingLayoutParameterData` fields (reflection records at `0x1b17930…0x1b17d20`: name, type, offset):
    borderColor 0x0, scrollHintTexture 0x8, padding 0x18, scrollbarAlignment 0x28, showScrollHint 0x2a,
    enableScrollbar 0x2b, useNavigation 0x2c, stealCapture 0x2d, doScissorWhenScrolling 0x2e, centerChildren 0x2f,
    enableDrag 0x30, forceScrollbar 0x31, useGlobalFocus 0x32, useFillerSeperatorLineDistance 0x33, consumeInput 0x34,
    useAutoScrolling 0x35, isDefaultRightStickTarget 0x36, fillerSeperatorLineDistance 0x38, spacing 0x3c,
    scrollingHotKeyMask 0x40, mouseDragInputMask 0x41, scrollBar 0x44 (GameUiScrollbarParameterData); 0x104 bytes
    (what begin copies). Defaults from `0xa3eeb0`: enableScrollbar, stealCapture, doScissorWhenScrolling, enableDrag,
    consumeInput and useAutoScrolling on; useNavigation, centerChildren, forceScrollbar off; scrollingHotKeyMask 1.
    The credits change enableScrollbar and consumeInput (a byte of theirs) and turn centerChildren on. **[refl] [dis]**
  - Begin's `r8` is a 4-byte state block on a node from the state store (`0x11a06e0(node, hash, 4, 0xa3b900 (a no-op
    constructor), 1)`; when `0x11bad80(block)` says it is new the credits zero it); `r9` is 0 in the callers read;
    `dl` is 1 in 41 of the callers, including the credits and the recipe info, both vertical lists. With `dl` 1 the
    content frame is a stack of kind 1, so callers open their own vertical stack inside it (the credits do). After
    begin the credits call `0xd4e3e0(layout)` and pass its float to `0xa518a0(layout, f)`. **[dis]**
- **First try in the client (2026-11-13, 3440x1440, owner):** the menu drew, no crash, the wheel scrolls; but the view
  was a third of the column (log: column 1020, view 311, entries 1522), its scrollbar a plain white bar, and the view
  did not follow the highlight (the arrow keys reach Quit out of sight). Causes, by reading:
  - **Height.** `_spacer_` (`0xb2a8e0` flexible {1, 1}, `0xb2a810` fixed) creates its node with `0x11bf2e0(builder's
    node, 0, 0)`: a child of the column's node itself, not of the current frame (`0xa3c790` and the entries use
    `0x11c4c60` on the UI context's current parent). So the builder's two flexible spacers and one fixed spacer stay
    children of the column next to Kiln's view; three flexible children of relative height 1 shared the free height:
    (1020 - 87) / 3 = 311. Node fields: `+0x78/+0x7c` fixed size, `+0x90/+0x94` relative size (`0x11cf360`,
    `0x11ceea0` fixed width, `0x11cee20` fixed height), `+0x6c` / `+0x6e` alignments. Kiln now gives the view the
    relative height 1000. **[dis]** (the weight rule itself, that relative heights share the free space in proportion,
    is inferred from 311 = 933 / 3) **[rt]**
  - **Scrollbar.** Every list caller fills the scrollbar block (GameUiScrollbarParameterData, params `+0x44`, 0xc0
    bytes) after `ScrollbarParamsInit 0xa3df20`: `+0x44` ← 32 bytes of the UI config at `+0xfa84`, `+0x24` ← 32 at
    `+0xfac4`, `+0x4` ← 8 at `+0xfb04`, `+0x7c` = 1, `+0x80/+0x84/+0x88` = 24, `+0x8c` = 20, `+0x90` = 1 (the credits
    `0xb81d89…0xb81e35` and the recipe info `0xbb5dcd…0xbb5e90` identically). Kiln copied only `0xa3eeb0`'s defaults,
    whose bar has no textures. **[dis]**
  - **Focus.** ScrollLayoutEnd `0xa40160`: without useNavigation (`+0x2c`) it looks the focused frame up in the
    builder's own scope, or with useGlobalFocus (`+0x32`) in the UI's global one (`[ctx+0x10]+0x44`, `0x11b3670`),
    checks that it lies inside the content (`0x11babf0`), takes its rectangle, and when the focused id differs from the
    one it saw last and useAutoScrolling (`+0x35`) is on, scrolls it into view (`0xa403ec…0xa403fa`). The pause menu's
    entries take the global focus (its navigation scope `0xa3f790` is opened inside Kiln's content), so the default
    (useGlobalFocus off) never found them. The game's focus-navigated lists set useGlobalFocus 1 and add 0x18 to
    scrollingHotKeyMask (`scrollerContentLayouter` `0xbefa33`, `itemGridScroller` `0xbbe35c`, …); Kiln does the same.
    A wheel scroll moves the offset without changing the focused id, so the follow does not fight it. **[dis]**
  - The begin's state block holds a float the end reads as the offset (`0xa403b5`); Kiln logs it the first times it
    moves.
- **Still a guess** (one look in the game settles it): that the view weight takes nearly the whole free height (the weight rule), that the
  scrollbar block filled like the lists' draws the game's bar, and that useGlobalFocus makes the view follow the
  entries' focus for the keys and the pad (the end code says so; nothing has run). Settled by the first try: `dl` 1
  scrolls vertically, the wheel scrolls, the inner stack sizes to its entries. Kiln's experiment (`native/services/ui/menu_scroll.cpp`) does exactly what the credits do,
  in the column, and logs the sizes it saw.
- **The height (dev.29; from a screenshot and the first try, nothing new run).** The owner's 1280x720 screenshot
  (2026-11-15, 16 rows: the game's 13, Kiln's Mods, Creative, SET tools) puts an entry frame every 40 px from 20 px,
  with 53 px and 27 px between the three groups, and Quit's at 700..740 px (cut). With the first try's column of 1020
  units at 3440x1440 both fit a UI 1080 units high at any resolution: column at y 30, 1020 tall, a row 60, the gaps
  80 + 40; the 13 game rows alone are 900. **[rt]** (pixels) **[hyp]** (the 1080-unit UI; the parts of the 87 units
  below Quit). Kiln does not rely on these numbers: it reads the column's rectangle and the top of an empty,
  zero-sized stack it opens after the last entry (the same `UiVStack` / `UiNodeSize` / `UiFrameEnd` as its own stack
  in the view; the probe's top is the rows' bottom), and wraps when the rows are taller than the column
  (`menu_scroll.h`). That the probe is laid out like any child (a rectangle at the rows' bottom, no height) is a
  reading of the layout rules above, for the client pass to confirm (kiln.log's `ui: the pause menu's entries: ...`).
- **Cost and risk:** the game's layout asserts are fatal (`0xcb4c38`: "SmallDynamicArray is out of elements", then
  `0x8a0d90`): a wrong nesting ends the game on the first scrolled frame, which no run-time check can rule out before
  it. Kiln's crash guard limits that to one start per Kiln version and game build. A game update moves every one of
  these functions (each is a sigdb symbol of feature `ui.menu_scroll`).

### What Kiln does (native injection, shipped)
- One inline hook on each renderer. When the call comes from the **Settings** entry's call site (return address =
  `ui/MainMenuSettingsA` / `B`, both layout branches; `ui/SystemMenuSettings`), Kiln first calls the original renderer
  for each of its entries (main menu: a copy of the Settings descriptor with Kiln's text, so the same options/style),
  then the game's Settings entry. Activations are queued and delivered after the UI frame. ShroudForge 1.7.6 inserted
  its entry at the same point by patching both call sites (MIT, credited in game.cpp). **[dis] [rt]**
- With ShroudForge's native runtime in the process (1.7.6 to 1.7.9, also hosted by Kiln) the two Settings calls no
  longer reach the renderer from the game: each `call` enters SF's `draw_with_mods` through a near thunk, and that
  function calls the renderer (its own row when its Modloader is there, then the Settings descriptor). The renderer's
  return address is then in `kfc-runtime.dll`; the game's (`ui/MainMenuSettingsA` / `B`) is on the stack above SF's
  frame (in Kiln's build of 1.7.9: `sub rsp, 0x480` after five pushes, so 0x4a8 bytes above the renderer's return
  address **[dis]** of that DLL). Kiln's hook takes such a call for the Settings entry too (`menu_site.h`: a caller
  outside the game's image with a Settings return address within 4 KiB above it), once per UI frame. A real client
  with SF mods had no Kiln entries in the main menu before this **[rt]**; with the fix the same client shows "Mods" and the
  SET tools entry there again **[rt]** (2026-11-11, the pinned 1.7.9 build).
- Localisation: Kiln resolves the label for the game's LanguageId (§2) from the mod's per-language texts.

## 4. Fonts, colours, textures
- Fonts: `keen::UiFontResource` (one resource, 9538a125-9b82-4857-b04e-9b448b3d0a33): `fonts` = BlobArray of
  `keen::TtfFontResource` (32 B: a ResourceContentReference to a **TTF blob**; 28 fonts, 60 KB … 11 MB: Latin and CJK),
  `languageGroups` (24 B: language mask, glyph sets (fontIndex, scale, rune ranges, variant mask Bold/Italic),
  metrics, isDefault). 6 language groups; the default one (28 Latin/Cyrillic/Greek languages) uses fonts 0 / 4 / 24 / 8
  = **Harmonique Display** Regular / Italic / Bold / Bold Italic (OpenType with CFF outlines, 85 KB each) plus CJK and
  Thai fallbacks (Noto). The default group's regular font is index 0 (84896 bytes, content blob in enshrouded_053.dat).
  **[refl] [data]**
- Kiln's game-look windows load that TTF at run time through kiln.assets (`resource_list` + `resource_read` +
  `blob_read`) into ImGui; no game file is copied or shipped. **[rt]** ("the game's UI font loaded (font 0 of 28, 84896 bytes)")
- Colours (FbUiBundle `menu.*`, `keen::UiColor` packed ABGR): tileBackgroundColor #363246 (a 169), tabHighlightColor
  #caac54, tileHighlightOutlineColor #f5c558, textTabRowBgHighlightColor #896828, tabLabelIdleColor #c0cdd5 (a 171),
  basicWidgetColor #131313 (a 90), globalColors.attention #ffe06b, warning #f26e6e. **[data]** Kiln's "game" ImGui
  style uses them.
- Menu button art: `FbUiMenuButton` (standalone / in-group nine-slice textures, background, destructive, glow,
  ornament; label style `UiCharacterStyle`). Not used by Kiln (native entries draw with the game's own; ImGui windows
  use colours only). **[refl] [data]**
- UI textures: `keen::UiTextureResource` through the UI texture cache `0xa4e5f0` (docs/re/content.md §7); kiln.assets
  serves new ones. **[dis]**

## 5. Crafting menus
- Builder **CraftingMenu `0xb80050(u64 packed, i32 select)`**: `packed` byte 0 = 1 for a station's menu (HUD screens
  25 / 27 pass `{1, …, workshop}`), byte 1 = 1 for the journal's recipe book ("[GameUi] opened Crafting Menu from
  Journal"), the high dword = the station's workshop id **[rt]** (0 = the player's own crafting: "opened Personal Crafting Menu";
  "opened NPC Crafting Menu" when play+0x2c50 is set). Called every frame while a crafting menu shows. **[dis]**
- Its persistent state (hash 0xc07230f951cf77e0, 0x588 B) holds the selection; at the end of every build it stores the
  selected recipe id in GameUiData `+0x31ed8` (own crafting) or `*(GameUiData+0x31ed0)` (a station's per-entity
  state). Kiln reads it right after the builder. **[dis]**
- List rebuild `0xda5760` (on open and when the lists change) calls the category lookup **`0xd5ade0(lists, …,
  workshop id, …)`** four times; content-data hooks it (docs/re/content.md §7). It is also called from `0xbb4600` (a
  journal recipe overview). **[dis]**
- Configuration: `FbUiBundle.menu.crafting.recipes` = `keen::FbUiCraftingRecipeCollection`: `workshops` (48 workshop
  ids, id 0 = the player's own), `trees` (per workshop a BlobArray of **tabs** = `keen::FbUiCraftingRecipeGroup`
  0x38 B {groupId GUID, icon UiTexture, label LocaTagReference, sets}), each tab's **subcategories** =
  `keen::FbUiCraftingRecipeSet` 0x28 B {label, recipeSetId, entries: BlobArray<RecipeId>}; the first subcategory of a
  tab has a zero label in the data (the game never reads it, "What heads a list" below).
  `maxRecipeGroupCount` 15 / `maxRecipeSetCount` 28 are exactly the largest counts
  in the data (workshop 0: 6 tabs). **[refl] [data]** Corrected 2026-11 (dev.28 RE) **[static]**: current builder
  reads max groups at bundle+0xf0a8 and group walker reserves sets from +0xf0ac; a separate 512-output bound also
  applies (current lookup section below). Kiln's additions must respect each bound.
- **Headings "Tab — Subcategory" (client 27234833, 2026-12-10)** **[data]** (tools/kfc decode of FbUiBundle
  `46e14df6-…` and RecipeRegistryResource `5e57de0f-…`, compared with a player's screenshot; nothing disassembled). A
  station's crafting menu lists its tabs' subcategories under headings `<tab label> — <subcategory label>`; a tab's first
  subcategory (zero label in the data) is headed with `locatags.crafting.categories.untaggedRecipeSet` (`FbUiLocaCraftingCategories` +0, en
  "Unassorted"). The screenshot (kiln-wave dev31/reports/archer-1210/category.png) is the Workbench (workshop 0x4da88f73)
  menu in data order, item for item: Essentials — Unassorted (Construction Hammer, Grappling Hook, Glider, Rake, Small
  Backpack, Camera), Essentials — Storage (Small Magic Chest, Small Chest), Essentials — Water utilities (7), Blocks —
  Luminescent (5), Other (13), Stone (31), Wood; "x100" is the block recipes' output count, a red x "cannot craft";
  Blocks — Special (1, Ornamental Wallpaper) is missing there (not unlocked). A tile shows the recipe's first output. Counts
  on 27234833: 48 workshops, 2,735 entries, 165 of them recipe ids the registry lacks (29 in workshop 0x496d48d5; never
  shown), no recipe with more than one output, 2,497 distinct items listed; the same tab GUID (Essentials 8c91ca52-…) is
  shared by many workshops; only 3 items get two different heading pairs (Lockpick, Archaic Lockpick, String). The game
  keeps no item -> group map: Kiln's `Content.ItemGroup(s)` builds it from this tree (docs/kiln/services/content.md "Item
  groups"). Scripts: kiln-wave dev32/out/small-apis-1210/groups/scripts.
- **What heads a list (client 27410447, 2026-12-25)** **[dis]** (disassembled; nothing of it seen running). **A list's
  place in its tab decides, not its label.** The category lookup (`content/CraftMenuCategories` `0xd74700` -> `0xd74510`)
  fills each tab through `0xd787b0`: set 0 goes into its own slot at tab `+0x9850` (`0xd7888d`), sets 1.. into a growable
  array at `+0x9828` that reserves `maxRecipeSetCount` (read at `0xd7465c`, configuration `+0xf684`). Set 0 is given the
  **tab's** label (`0xd78a6c`..`0xd78a85`); its own label is not read. Its flag byte 0 says "first" and byte 1
  (`+0x9851`) that the tab has further sets, empty ones counted (`0xd78cee`..`0xd78cf9`). Recipe id 0 (`0xd78958`) and ids
  the registry lacks (`0xd78991`, `0xd78af2`) are skipped; 512 entries a tab (word `+0x9820`). The heading composer
  `0xc08bf0` writes "<tab label> — " when a tab label is handed to it, then `untaggedRecipeSet` (bundle `+0xb700`) when
  byte 1 is set, else the set's label (`0xc08d3a`, `0xc08d4e`); the directory column's row does the same (`0xc8c120`,
  `0xc8c260`..`0xc8c27b`). The grid (`0xc87e20`, its headings through `0xc8b7d0`) hands the tab label over only when the
  tab has further sets (`0xc884a7`, `0xc8879b`), so a first list that is alone is headed with the tab's name. A set
  without a recipe gets no heading and takes no room: grid `0xc88464`, `0xc884fa`, `0xc8874a`, `0xc887ea`; directory
  column `0xc88b20` (`0xc892f5`, `0xc8932a`); recipe list window (its section function
  `0xbbf810` returns at once for a set without entries, `0xbbf839`, `0xbbf84b`). **How many lists:** the 28 of
  `maxRecipeSetCount` are reserved for the sets after the first, so a tab with an empty set 0 and 28 more fills the
  reserve exactly. The grow callback `0xb36800` is installed after the reserve (`0xd74699`): one more set makes the array
  grow (check at `0xd788a7`), and when that allocation fails the set is skipped (`0xd788c8`, `0xd7891e`), never written
  past the end. An empty set takes none of the 512 entries, which are counted per tab.
  A station's menu and the player's own are the same builder (`0xb8a5c0`). So Kiln writes a mod tab's unnamed
  list in front even when it is empty (`cm_build`), and keeps each tab's set 0 in a station's own menu made of placed
  recipes (`placements_tree`), empty when no recipe of it is there. A `kiln.stationmenus` layout cannot head a tab's
  first set (refused at parse).
- **Factory screens (client 26430625, static analysis, 2026-11-17; nothing of it run)** **[dis]**. The HUD screen dispatcher is
  `0xbe87d0(type, mode)` on this build (PlayStateUi calls it with mode 3 at `0xc611bf`). Its switch on `type - 2`
  (`0xbe947b`, tables `0xbea0d8` / `0xbea0b4`) sends **25** (StationBasedCrafting, `0xbe956f`) and **27** (NpcCrafting,
  `0xbe94a4`) to CraftingMenu (`0xb80130` here); both first need play `+0x2c50` non-zero (else `0xbe9556`, which closes the
  screen) and read the station's workshop from play `+0x2e48`. **28 (FactoryCrafting) falls to the default case**: no
  crafting builder runs at a kiln, smelter or loom, so Kiln's `g_craft` never names it. PlayStateUi's own switch on the HUD
  screen (`0xc61135`, the one `ui/GemForgeSwitch` patterns; cases 22..45) sends 22 StorageChest to `0xb9d0f0(0)`, 41 to
  `0xb9d0f0(1)` and **28 to `0xb9d0f0(2)`**: the chest-style transfer screen with a mode. `0xb9d0f0` reads play `+0x2c50`
  and looks it up in the UI's inventory views (play `+0x3060`, `+0x3068` count, stride 0x8f70, keyed by the first dword):
  the other inventory's entity; play `+0x18` is the player's own. So play `+0x2c50` is **the entity the screen is about**
  (a chest, a factory station, an NPC: the NPC crafting code at `0x2b88e2` writes it and clears `+0x2e48`); Kiln names it
  `ui/play.target` (captured by `@ui/HudCrafting.fields` from both dispatcher cases, 2 captures agree on 0x2c50). Play
  `+0x2e48` (Kiln's `ui/play.interaction`, the same field: **not an entity**, the workshop **[rt]** for a bench) is written at
  `0x2b990a` from `+0xc` of a component the player-UI update looks up on the interaction target: not `Crafting` (`+0x10`) nor
  `CraftingInteraction` (`+0x1c`), so whether it holds a factory's workshop is open (client step 4 of docs/kiln/ui.md "Item
  icons and names"). Kiln 0.2.0-dev.29.15 reports a factory screen as a crafting screen (`IsFactory`, `Station` from
  `+0x2c50` through kiln.ui's `screen_target`, `Workshop` from `+0x2e48`, `Recipe` 0); the factory's selected recipe is not
  read (its transfer screen's state was not traced).
- Extension point (shipped): `kiln.craftmenu` v1, implemented inside content-data's existing `0xd5ade0` hook (no
  second detour): Kiln tabs and subcategories are copies of a workshop's tab array in near memory with Kiln's entries
  appended; the tree header is pointed at the copy; labels are new LocaTagReference GUIDs whose tag ids content's loca
  hooks answer. Info panels next to the menu are Kiln overlay windows (they know station, workshop and selected
  recipe). **[dis] [rt]** v2 (0.2.0-dev.33.23): a Kiln tab's `sets` array holds one `FbUiCraftingRecipeSet` per
  subcategory added to it (its own unnamed list first, empty when it has no recipes; `tabs` leaves an empty one out when
  the tab has subcategories);
  subcategory indices count the game's tabs then Kiln's in add order, and an index the menu lacks is refused, no longer
  clamped to the game's last tab; `tabs` reads the result back. **[data]** (offline: menugroup_test.cpp `craft_tabs`)

## 5a. Names and icons for mod UIs (client 26430625 / server 26430253; 0.2.0-dev.29.15) **[refl] [data]**
What Kiln reads to name and draw items, workshops and recipes in mod windows (Kiln.Items' `GameNames`, Kiln.Ui's
`ItemIcons`), from the game's resident data, so without a world (main menu) and on a joined client:
- **Item icons**: the `keen::UiTextureResource` under the item's own GUID (docs/re/resources.md section 4, "Item icons as
  pictures"). `ItemInfo.iconImage` has no reader (docs/re/content.md 8.3).
- **Texts**: `keen::LocaTagCollectionResource` (one resource, 40 B: `englishData` ResourceContentReference @0, `languages`
  BlobArray @0x20 of `LocaTagCollectionResourceLanguage` 40 B {`language` keen::LanguageId (sint32) @0, `data`
  ResourceContentReference @8}). A language's content blob is a `LocaTagCollectionResourceData` {`tags`: BlobArray of
  `LocaTagResource` 24 B {`id` LocaTagId @0, `text` BlobString @4, `arguments` @0xc, `genericArguments` @0x14}}. keen::LanguageId:
  1 En_Us, 3 De_De, ... 34 Uk_Ua (the same order as Kiln.Ui's `GameLanguage` keys). A dedicated server's data has none of it.
- **An item's name**: `ItemInfo.name` @0x48, a NameLocaTag (16-byte GUID); its tag id is FNV-1a-32 of the 16 bytes.
- **Workshops**: `keen::WorkshopRegistryResource` {`npcs` @0, `workshops` @8: BlobArray of `WorkshopResource` 56 B
  {`workshopGuid` @4, `workshopId` @0x14, `name` LocaTagId @0x18, `item` ItemId @0x1c (the item that places it), `itemRef`
  @0x20}}.
- **Recipes**: `keen::RecipeRegistryResource` `recipes` @0: BlobArray of `RecipeInfo` 168 B {`recipeId` @0x10, `output` @0x30
  (BlobArray of `RecipeItemStackResource` 24 B {`item` @0x10, `count` @0x14}), `recipeName` NameLocaTag @0x68}; most recipes'
  `recipeName` is empty (their result names them).
- **The game's items by id**: every `keen::ItemInfo` resource of the game's data (4,268 on 26430625); id = FNV-1a-32 of its
  GUID (kiln.items' registry check and kiln.content agree). Kiln reads every offset from the game's reflection (kiln.types).

## 5b. Main-menu pages (client 26430625, static analysis only)
Nothing in this section has been seen running. Source: `kiln-wave/dev22/re/REPORT-main-menu.md` (Ghidra headless,
capstone, `tools/kfc`), re-checked in the disassembly where Kiln relies on it. RVAs are 26430625's (functions sit
+0xe0 from the 26404966 RVAs above). Symbols: `ui.json` feature `ui.menu_page`. Kiln's use: `native/services/ui/menu_page.cpp`.

**The PreGame block.** 0x250 bytes in the UI's hash-keyed state store (key `0xca244aa5e0cf3615`). The store frees
blocks a frame does not touch, so a pointer to it is only good inside the frame. `+0x24c` i32 current page;
`+0x54` u8 main-menu sub-page; `+0xd0` / `+0xec` current / target camera view (`keen::FbUiCharacterView`).
There is no previous page, no target page and no transition timer. **[dis]**

**Pages** (names from 0xd41440; the enum is not reflected). The PreGame frame 0xc6a050 calls the page's draw
function from a jump table each UI frame:

| id | page | draw | camera | leaves by |
|---|---|---|---|---|
| 3 | MainMenu | 0xc2a400(pregame) | mainMenu shot | entries call GoTo(8 / 5 / 6) |
| 5 | Settings | 0xbe87d0(3, 0) | postMainMenu (close-up) | returns false → GoTo(3) |
| 6 | Credits | 0xb81b20() `bool(void)` | postMainMenu | returns false → GoTo(3) |
| 8 | PlaySelection | 0xc5d720(pregame) | postMainMenu | back: sound + page = 3 |

Others: 0 HdrCalibration, 1 EULA, 2 PS5 preset, 4 UserFeedback, 7 News, 9 SessionStarter, 10 PlayJoin,
11 BaseSharingBrowser; ids above 11 draw nothing.

- **PreGameGoTo 0xd49a60** `(pregame, page)`: compares (page 10, 3 → 8, page 5), writes `+0x24c`, logs
  "[GameUi] PreGame: Go to %k". No queue, no sound. **[dis]**
- **Main menu entries** call `MainMenuEntry(pregame+8, desc)` then, when it returns true, `GoTo(pregame, page)` at once,
  inside the main menu's draw: Settings 0xc2b460 / 0xc2babe (→ 5), Credits 0xc2bcb3 (→ 6). **[dis]**
- **Credits slot.** `call 0xb81b20` at 0xc6aac0 returns to 0xc6aac5 (`ui/PreGameCreditsRet`), which jumps to
  0xc6aa9b: `test al,al; jne skip; GoTo(rsi = pregame, 3)`. Credits has one other caller (0xbd1578, the end-game
  credits state). **[dis]**
- **Camera.** The view switch after the page switch picks the target from the page (5, 6, 8, 10 → postMainMenu) and the
  camera eases there (about 97 % in 0.5 s). Page functions read no transition state: a new page draws on the next frame
  while the camera moves. **[dis]**
- **Invite.** With a pending invite (data+0x12f20) and a page above 2 the frame writes page 3 directly (0xc6a894) and
  logs "[GameUi] going from %k to MainMenu to accept invite"; no page function runs that frame. **[dis]**
- **Back sound.** PlaySelection's back: `UiPlaySound 0xa4f310(*UiApp, &copy of cfg+0x124f0)`
  (`sounds.menu.entryCancel`). **[dis]**
- **Canvas** (UI system update 0xa4fb40; GameUiFrame gets `system+0x10`): `system+0x30/+0x34` canvas in UI units
  (1920x1080 times the scale at `+0xf48`, grown along the longer side: 1920s * max(1, a), 1080s * max(1, 1/a) with
  a = (w / h) / (1920 / 1080)), `+0x38..+0x44` viewport x, y, w, h (floats, pixels, copied from `+0xf38`), `+0x48`
  pixels per UI unit = min(w / 1920s, h / 1080s). So canvas * ppu is the viewport's size exactly. `+0xf38` has two
  writers: the system's init (0xa44357: {0, 0, 1920, 1080}) and 0xa4df13 ({0, 0, width, height} of the u32 size the
  UI is drawn at): x and y are always 0 in 26430625, the viewport is the whole picture. **[dis]** (re-read 2026-11-21 for
  GitHub issue 107: the canvas is units, not pixels.)
- **Padding.** PlaySelection uses `FbUiPreGame.playMenusPadding` = 80 / 50 / 80 / 50 units **[data]**, raised to the
  safe-area insets **[dis]**. Kiln uses the 80 / 50 values (the bundle field is not read at run time).
- **Error popup.** "errorMessageWindow" (layer 31) draws while the byte at `sys10 + 0x120 + 0x550` is set
  (0xa4c050 returns `sys10 + 0x120`; 0xbae4b0 tests `+0x550`). **[dis]**
- **Title look.** `namedStyles.menu.header1`: bold, upper case, tracking 0.05, white, 46 units. The bold face is the
  default language group's glyph set with `keen::UiFontVariantMask` bit 0 (Bold): font 24 of 28. **[data] [refl]**

**What Kiln does** (feature `ui.menu_page`; needs the MainMenuEntry hook): inside its MainMenuEntry hook, when its own
MODS entry returns true, it checks `*(pregame+0x24c) == 3` and calls `GoTo(pregame, 6)` there, as the game does for its
entries. A hook on Credits answers only calls returning to `ui/PreGameCreditsRet` while Kiln's page is open: true
(stay), or false once to leave. Nothing is written into the PreGame block.

### Client checklist (needs the real game)
1. Click MODS: the camera glides to the Settings close-up; the main menu is gone on the next frame; no credits text,
   music or sound; the Kiln page shows. Log: `ui: Kiln page in the main menu opened by the MODS entry`.
2. Escape, then gamepad B, then the Back hint: each goes back once, with the back sound; the camera glides back; no
   quit dialog. Log: `closed (left; the game goes back to its main menu)`.
3. After coming back: a main-menu entry has the focus and works with keyboard and pad, as after Settings.
4. The game's own Credits after using MODS: the real credits show and leave normally.
5. A Steam invite while the page is open: the log shows "going from Credits to MainMenu to accept invite" and
   `closed (the game left the page by itself)`; the Kiln page disappears.
6. 1920x1080, 2560x1440, 3440x1440, 1920x1200: the title's left edge and the hint bar line up with PlaySelection's
   header and tiles (80 / 50 units in).
7. Settings, frame by frame: is the game's page fully drawn on its first frame while the camera still moves? (Kiln
   draws from the first frame the page shows.)
8. The mouse cursor is visible on the page and the game's cursor does not fight Kiln's.
9. Back to the main menu from a world, then MODS again: it still works (the PreGame block is new).
10. With ShroudForge's main-menu entry installed: both entries work.
11. Insert in the main menu opens the page (`opened by the menu key`); Insert on the page leaves; Insert in a world
    opens the stand-alone menu.
12. A game error popup (for example, pull the network while joining): the page steps aside and the popup takes the
    mouse, keys and pad; Escape closes the popup, not the page.
13. The page stays readable over the real close-up shot (it has no background of its own).
14. Kill Kiln.Ui's drawing (a build without the managed host): the page leaves by itself after about a second and MODS
    then opens the stand-alone menu (`no host drew it for a while`).

## 5c. The main menu's footer (client 26430625, static analysis only)
Asked for 2026-11-16: Kiln's own line on the main menu ("Kiln &lt;version&gt; - &lt;N&gt; Mods Loaded" with Kiln's mark),
taking the place of XHL-Core's. Nothing here has been seen running. RVAs of 5d9ef2f1. Symbols: `ui.json` feature
`ui.menu_footer`. Kiln's use: `native/services/ui/menu_footer.cpp`, `code_clone.h`. Work files (helpers, the XHL-Core
signature map): `/mnt/Dongus/kiln-wave/dev29/out/menufooter/`.

**The game's footer.** `MainMenuFooter 0xc189e0` (`void(void)`, 0x3f5 bytes, unwind info version 1, no handler) has one
caller: the main menu page's draw (`call` at `0xc2cb5e`, in a chunk of `0xc2a400`, right before the page's frame closes).
It opens a window named "LegalLine" (`0xa3f530(&win, {"LegalLine", 9}, 1, layer 0x22, 0, 0)` at `0xc18a2b`), a stack
(`0xa3cbd0`, `0xa49b10`) with padding = max(safe-area insets, 10 units) and spacing {0, 5}, a flexible spacer {0, 1} (the
lines sit at the bottom), then two lines:
- the build number (only when `*(*(UiApp)+0xd0)` holds a state): loca tag `cfg+0x6be0` formatted with "%s %u" and the
  build number, `NativeTextLine 0xb1da10(rbp+0x10, &text, cfg+0x10f2c, 0)` at **`0xc18c14`** (`ui/MainMenuFooterBuildLine`),
  then the object's node aligned 0x301 (`UiNodeAlign 0x11ced70`), byte `+0x3d` = 1, the colours at `+0xb0` and `+0xb8`
  to alpha 0x7f, flags u16 `+0x90` |= 0x48, `+0x92` = 0, byte `+0xd4` |= 1, the size float `+0x7c` = `cfg+0x10b98`, and
  `NativeTextDraw 0xb25160(object)` at `0xc18caf`;
- the legal line (loca tag `cfg+0x6b80`), the same way (`0xc18d05` … `0xc18da9`);
- the stack's end `0xa40080`, the window's end `0xa3fa90`. **[dis]**

No base relocation touches the function; its 32 relative fields are 31 to the outside (20 calls) and one jump inside
(`je 0xc18cbb`, no state: no build number). **[dis]** (`tests/code_clone_test.cpp` reads it from the installed exe.)

**XHL-Core 2.1.0** (`dinput8.dll`, sha256 `9eba3c3d…`, MIT; Ghidra decompile in `kiln-wave/xhl/re/core/all.c`) draws its
main-menu entry here. A background thread (`FUN_180045510`) scans the game's exe **file** (mapped from disk; the live
image only when the file cannot be mapped) until it finds its sites, then rewrites four `E8 rel32` calls in the live code
to near stubs (`FUN_180030160`, mutex `Local\XHL.CodePatch.<pid>`, every thread suspended, each site's live byte must be
`E8`, its old target becomes the hook's "original"). It never scans again once they are in. Its LegalLine scanner
(`FUN_18005b370`) finds the "LegalLine" `lea`, the window call (`0xc18a2b`), the "%s %u" `lea` and the
`NativeTextLine` / `NativeTextDraw` calls after it and the `movss xmm0, [rcx+0x10b98]` size read:
- `0xc18c14` (the build number's `NativeTextLine`) → `FUN_1800596a0`: when its status text is not empty, it opens a
  frame "XhlStartupStatus" (FNV-1a id), builds its own text with the game's `NativeTextLine` (the build line's style
  and mode), aligns it 0x101, sets `+0x3d`, flags `|= 0x4a`, the size `cfg+0x10b98 × 1.1`, colour `0xff80ff60` (green)
  when all is well or `0xff3030ff` (red) for a problem, draws it with `NativeTextDraw`, makes it clickable while its
  input mode is on (a click opens its diagnostics), then calls the game's `NativeTextLine`. So its line sits right above
  the build number. The text: "All mods loaded" (35 languages, `PTR_s_All_mods_loaded_1800be0f8[lang × 27]`) once its
  startup check finished with no issue, else the issue ("XHL: Game updated … Click to view", "Mod conflict detected.
  Click to view", …), else nothing.
- `0xc18a2b` (the LegalLine window) → `FUN_180059bf0`: the window's input argument forced on while its status line is
  interactive.
- two calls in the main menu's entry code (found through "pregameMainMenuWindow", "mainMenuEntries",
  "PreGameStateStorageWindow", "doButton()", "Settings", "MainMenu") → `FUN_180059560`, `FUN_180059640`: keyboard and
  gamepad reach of the status line (its activation opens XHL's menu).
**[xhl]** (decompile; not run)

**What Kiln does** (feature `ui.menu_footer`): at start kiln.ui copies `MainMenuFooter` from the exe file into memory
near the image (`code_clone.h`: same layout, outside references rewritten, the copy checked against the original before
use, the original's unwind information registered for it) with its call at `0xc18c14` sent through Kiln's thunk, and
hooks the function's entry to run the copy (XHL-Core scans the exe file, not the live code, and at install checks only
that its own call sites are still calls). The thunk builds and draws Kiln's line
exactly as the game builds its build-number line (the same style, mode, fields; text with 7 no-break spaces in front of
it for the mark), reads its rectangle (`UiNodeRect`, the last layout's) and then calls the game's `NativeTextLine` for
the build number. Kiln never writes to the function's body, so XHL-Core's scan and its call patches go in as before in
either order. The copy's window call (`0xc18a2b`, `+0x4b`: the last byte of `ui/MainMenuFooter`'s pattern) goes through
a second thunk. Both thunks call the game's functions, unless XHL-Core is in the footer and reports a problem: then they
call XHL-Core's patched targets (its stubs: `jmp [rip+0]` with no register move for these two sites: their entries in the
site list handed to `FUN_180030160` carry register 0xffffffff; only `FUN_180059560`'s gets a `mov r9, reg`), so XHL-Core draws its red line under Kiln's and its window
patch lets the line take clicks; its two main-menu patches work as they do without Kiln. Kiln knows XHL-Core by the
export `XhlNativeGameBuild` of the module the build-number call's stub leads to, and reads its state through the first
call of the detour `FUN_1800596a0` whose target has the getter's shape `xor ecx,ecx; xor eax,eax; lock cmpxchg
[rip+rel32],ecx; ret` (`FUN_180043af0`, the int `DAT_180109160`: 0 = no problem, its green line or nothing; else the
problem its red line names, via `FUN_180043bd0`). Kiln looks at the two live calls each frame its copy runs (XHL-Core
patches from its own thread, maybe late). Its green "All mods loaded" is left out (Kiln's line reads "Kiln ... with
XHL-Core - N Mods Loaded"); where the getter is not found, XHL-Core's line is always drawn. At the first use kiln.ui compares the live
function with the file's: a patched call is logged (module and offset); any other change (or base-relocated bytes) leaves
the footer to the game's function. The game font's metrics for the mark's gap: Harmonique Display Regular, 1000 units per
em, ascent 980, descent 220, space and no-break space 191 (fontTools over font 0 of the UiFontResource) **[data]**.

### Client checklist (needs the real game)
Without XHL-Core:
1. Main menu: Kiln's mark and "Kiln 0.2.0-dev.29.11 - N Mods Loaded" right above the build number, in the footer's
   font, size and colour, aligned like the two game lines; N is what the Mods page counts as Loaded. kiln.log:
   `ui: the main menu's footer: Kiln's line goes above the build number`, `... says "Kiln ..."`, `... Kiln's line at ...,
   its mark at ...`.
2. The mark sits in the gap before "Kiln" (not over the text, not far from it), its height about the text's; check at
   1920x1080, 2560x1440, 3440x1440 and a UI scale change.
3. Settings, Credits, PLAY and back, the Kiln page (MODS) and back, a world and Return to Main Menu: the line and its
   mark are there only on the main menu page, and come back with it.
4. Kiln settings → `mainMenuFooter` off: the line and the mark go at once, the game's footer is as before; on again:
   they come back.
With XHL-Core 2.1.0 (as a chain DLL):
5. Kiln's line reads "Kiln <version> with XHL-Core - N Mods Loaded" (in Kiln's language) in the same place; with no
   XHL-Core problem its green "All mods loaded" is not shown at any moment. kiln.log names XHL-Core: `a module patched
   the game's footer call at +0x234 to <XHL-Core's file>+0x596a0` (and at `+0x4b` to `+0x59bf0`), `XHL-Core's footer
   line is at <file>+0x596a0; ... shows while XHL-Core reports a problem (it takes clicks)`, `XHL-Core reports no
   problem: Kiln's line only`.
6. With an XHL-Core problem (see the report's check list for how to provoke one): XHL-Core's red line ("XHL: Game
   updated · Click to view" or "Mod conflict detected. Click to view") right under Kiln's line, above the build number;
   a click on it opens XHL-Core's startup diagnostics window; kiln.log `XHL-Core reports a problem: its red line shows
   under Kiln's`.
7. XHL-Core's Insert menu, its plugins and its other features work as before, in the main menu and in a world.
8. `mainMenuFooter` off: XHL-Core's own line (green or red) is back above the build number, as XHL-Core draws it.

## 6. Other strings worth knowing
"[GameUi] … opened" log lines exist for every menu (Backpack, Map, Journal, Skill Tree, Settings, Social, NPC dialog,
…): the game logs screen changes itself, at level 3. Window ids: `titleScreenWindow`, `pregameMainMenuWindow`,
`PlayStateBaseWindow`, `recipeListWindow`, `ingredientSelectionWindow`, `itemViewerWindow`, `ContextMenuWindow`,
`textInputWindow`, `tooltipWindow`. **[dis]**

## 7. Not done / open
- Native custom screens (a mod screen drawn with the game's widgets): needs the layouter / text / image calls
  (`0xa3ca30` frames, `0xb1d930`+`0xb25080` text, `0xa48c10` images, …) as an API; Kiln ships ImGui screens in the
  game's look instead.
- Buttons inside the game's crafting panel (next to "Craft"): the recipe detail layout `0xc75580` / `0xc79ec0` was not
  mapped; Kiln's panels sit beside the menu.
- Gamepad: the game loads XInput at run time (XInput1_4, else 1_3, else 9_1_0) and polls `XInputGetStateEx`, ordinal
  100; it takes `XInputGetState` by name only where ordinal 100 is missing (`GetProcAddress(m, 100)` at 0x140fd481d,
  the name at 0x140fd4838, on the installed client sha256 `20f1d447…`, 2026-12-01) **[dis]**. Windows' and Wine's
  xinput1_4 and 1_3 both export ordinal 100, so the game never polled the `XInputGetState` Kiln hooked before
  0.2.0-dev.32.9: a pad's B reached the game behind Kiln's menu (it closed the pause menu under it) and Kiln never saw
  it. Since 0.2.0-dev.32.9 Kiln hooks both exports in each XInput library that loads: while Kiln has the input the
  game gets an idle pad and ImGui gets the pad (navigation; B = Escape); a button held as Kiln lets go stays hidden
  from the game until let go. **[hyp]** until tried with a pad in the game; native entries use the game's own pad
  navigation.
- (answered at run time: the tabbed menu stays HUD screen 4 on every tab; M opens the map as 5.)

## Runtime (GE-Proton11-11, 1920x1280)
Kiln deployed with MenuButtons, ui-test and NewItems; a LOCAL save, world slot 0x0002
(world1.ksd), Offline. ui-test **25 PASS, 0 FAIL**.
```
ui: game UI hooked: screens on, main menu on, pause menu on, crafting on, language on
ui: gamepad: xinput1_3.dll XInputGetState hooked (idle for the game while Kiln has the input)
ui: game screen None/0 -> Preload/0
[host] lifecycle: loading the mods in the game's menu (UI frame 1)
ui-test: 13 PASS, 0 FAIL at load
ui-test: PASS 600 UI ticks (UI thread 2)
ui: menu entry 'Kiln' activated            (mouse, main menu)
ui: the game's UI font loaded (font 0 of 28, 84896 bytes)
ui: menu entry 'ui-test' activated         (keyboard: Down + Enter, main menu)
saves: world loaded: slot 0x0002 (world1.ksd) …
ui: menu entry 'ui-test' activated         (pause menu)
kiln.craftmenu: 2 tab(s) and 2 subcategories in the crafting menu (1 of 1 header(s) written; limits 15 tabs, 28 per tab)
new content: the crafting menu lists 5 new recipe(s) (3 of 3 subcategory list(s) rewritten)
menubuttons: recipe 0x222fcad4 at workshop 0x00000000      (the crafting panel's button)
menubuttons: screen InGame -> Crafting (Play/StationBasedCrafting, … workshop 0x4da88f73, recipe 0x8e78753c)
ui-test summary: 25 PASS, 0 FAIL, nothing waiting; UI thread 2
```
- Main menu and pause menu: Kiln's entries drawn by the game's renderers in the game's look (pause menu: with the
  game's attention marker), above Settings; mouse clicks and keyboard focus (Down/Enter) activate them; the game's
  own entries (Settings, Return to Main Menu, Quit) work unchanged. **[rt]**
- A Kiln screen (game look, the game's own Harmonique Display font) opened from either menu or F7: list, slider, text
  field (one character at a time), image work; Escape closes the screen only (the game's pause menu stays, in game
  the pause menu does not open); keys work afterwards (no stuck keys seen). **[rt]**
- Crafting: Kiln tabs and subcategories drawn by the game's crafting menu with their labels; the info panel follows
  the selected recipe and its button takes the click while the game keeps the keyboard. **[rt]**
- The UI thread is the game's main thread (managed thread 2, the one that also steps the client world). **[rt]**
- Not covered: a gamepad (none attached), language switching (game in English), a joined remote server, HDR.

## Native value, slot and text sites (dev.28; client 26430625 / server 26430253)

C `5d9ef2f1…`, S `f0d824be…`. Dossier chapters 05a/05b/09, values-ui REPORT delta/VERIFY and sessions 2/6.
VERIFY: 18 confirmed/one corrected (detail record ownership), plus slot gating/units/finalizer corrections below.
Drawing sites are **client-only**. `[seen]` denotes coordinator sessions, not new tests performed for this note.

### Presentation boundary [static], tested ordering [seen]

Current UiApp global C `0x283f4a8` is frame-scoped: `app=*UiApp; data=*(app+0xd0); state=*data;
play=*(state+0x38)`. Last step is a **dereference**, not an inline play object. Frame code publishes/clears UiApp
at `0xbd1116/0xbd1639`; it can be null in world callbacks. Bundle `app+0xc8`, line style bundle `+0x10bbc`,
balancing registry play `+0x4667d8`. Never keep UiApp/play/game pointers across frame, update or world lifetime.

`player_ui` C `0x2b8430` is `void(ProgramContext*)`, **not void(play*)**. Capture MID `0x2b8c1e` has RSI=play,
ECX=vanilla health before store. It reloads RSI per entity; verify play's local entity `+0x18`, not merely the last
captured pointer. Held MID `0x2bbb70`: RSI=play, EDI=held pide, RBX=NetworkFuel* or null. The no-held branch also
reaches it with zero/zero; its short conditional branch requires trampoline relocation.

Play u32 current/max pairs: health `+0x578/+0x57c`, stamina `+0x584/+0x588`, mana `+0x59c/+0x5a0`, held fuel
`+0x2e40/+0x2e44`. Adjacent `+0x580/+0x58c/+0x5a4` are **not generic maxima**. HUD C `0xc68c60` is
`void(int mode)` and gates on local player/nonzero healthMax; held reader C `0xbf5d80` reads held pair. Original
update owns all ECS work; only presentation values are substituted after its matching return. Session 1 UPDATE/HUD/
detail/slot ran on thread 392; session 2 on 400. This is tested ordering, not arbitrary-thread UI safety.

Models: play pointer/count `+0x3060/+0x3068`, stride 0x8f70, owner `+0`; views pointer/count model `+0x2d8/+0x2e0`,
stride 0x48. ItemView prefix: inventory page u32 `+0`, slot index byte `+4`, ItemId `+8`, count u32 `+0x10`,
pide u32 `+0x14`, durability u32 pair `+0x18/+0x1c`, fuel u16 pair `+0x20/+0x22`, level u32 `+0x24`, rarity byte
`+0x2c`, durability-initialized `+0x34`. Offsets `+0xc/+0x28` exist, but palette/base-damage semantic names were not
independently verified. Stackable views can have pide=0; numeric equality alone is not replicated provenance.

### Temporary bars and units [static], drawing [seen]

| Site | Register contract |
|---|---|
| Detail bar MID `0xc1401a`, before `0xc12890` | RCX=Bar*, RDI=thumbnail descriptor, `[RDI+0x18]`=detail-owned record |
| `void draw_bar(Bar*,float width,u16 align)` `0xc12890` | RCX/XMM1/R8W; current/max text from 32-bit words |
| Slot bar MID `0xc05895`, before `0xd79920` | RCX=Bar*, RBX=ItemView*; fraction drawing |

Bar: fraction f32 `+0`, current/max 32-bit `+4/+8`, animation/show-text bytes `+0xc/+0xf`, color `+0x2c`,
GameText `+0x38`; detail object extends through `+0x4f`. Mutate only temporary bar output, not its source view.

**Correction:** detail `[rdi+0x18]` is an at-least-0x180-byte **copy owned by ItemDetail**, not a live model-array
pointer. First 0x48 B matches ItemView, but thumbnail also reads `+0x60/+0xbc/+0xd4/+0xdc`. Synthetic branch
`0xc1028c` rebuilds a substitute-item prefix with pide/count/fuel=0. Instance identity is optional; do not write
through it or treat it as authoritative inventory.

Slot fuel gates: resource exists, descriptor `+0x7d` set, context `+0x51` clear, item!=0, resource flags `+0x5d8`
bit 0x2000. **No fuelMax gate**: fraction helper `0xd34ac0` returns 1.0 for max=0, so slot 0/0 draws full.
Detail skips max=0 at `0xc13ebe`. Both can select durability when view `+0x34` and the world setting permit it.

Units differ: **detail water=charges**, slot/held water=raw fuel units; durability raw; HUD respective vital units.
`u32 units_to_charges(u32)` C `0xd49090` dereferences frame UiApp, calls `u32 charge_amount(registry)`
C `0xe9fa40`: resource `+0x20`, u32 `+0xfc`; missing resource→1, zero divisor leaves raw value (effective divisor 1).
Do not call outside native frame. Field-getter signature is unique only in its 22-byte scope (three image-wide hits).
[seen] Detail displayed `1000098 / 2000000` and quarter fill; hotbar quarter fill, HUD health/mana sentinels.
This proves 32-bit storage, **not unsigned high-bit formatting**. Held nonzero water and visual stamina identification
remain unverified; session 6 only exercised the no-held zero/zero branch.

### Text construction is not layout integration [static] [seen]

ItemDetail C `0xc109f0` is `void(detail*,u8 flag)`. Collection MID **`0xc1216e`** is before mainContentArea
ScopeEnd, after selected body. A branch jumps directly there; `0xc12165` is not the common merge point. Preview
mode 4 exits before this scope and has no such callback.

`void* NativeTextLine(void* out,const GameText*,const void* style,u8 mode)` C **`0xb1da10`** returns out;
its prologue (28 bytes, which Building Tools 0.34.0 finds it by as UiBeginText for its menu) ends with `mov rbx,rdx` and
`movzx edi,r9b`; the item-detail capture is a mid hook on the next instruction, + `0x1c` (`ui/NativeTextLineBody`,
`xor edx,edx; mov rsi,r8`; rbx is the text there) since 0.2.0-dev.31.13, not a detour on the entry;
allocate 0x150 B/align 16 (constructor writes through `+0x140`). Body uses style bundle `+0x10bbc`, mode 1;
vanilla numeric bars use mode 0. GameText 24 B `{utf8 pointer,u64 byteLength,u64 hash}` is borrowed, not owned.
Existing Kiln non-ASCII signed-byte FNV convention is [source]; VERIFY independently checked only ASCII.

**Required draw:** `void NativeTextDraw(node*)` C **`0xb25160`** shapes via `0xb2d820`, submits via `0xd0ee60`,
then tail-jumps to generic ScopeEnd C `0xa40080`, including shaping failure. Constructor already does state `+0x16`
finalization. ScopeEnd alone does **not draw**, and an extra ScopeEnd after draw is not needed. Session 1's
scope-only probe drew nothing; session 2's constructor+draw produced a short line inside the panel.

**Session 6 corrects the general native-footer claim:** short line contained; long line did **not wrap**, escaping
to screen edge. German Ü/ö/ß/ü drew correctly but escaped too. Sixteen numbered rows drew in order, yet their
bottom-anchored block **covered vanilla stats/description** and did not share usable scrolling. A visible scrollbar
was not proof of reserved vertical space. Splitting/wrapping alone cannot fix that overlap. General native reflow/
scroll integration is unproved; dossier's item-text design now uses a separate explicitly opened owned viewer,
not this raw footer recipe. Two UI scales, long vanilla description and chest movement were not checked. The later
client-exit SIGSEGV was not investigated or attributed to this probe.

### Slot geometry and safe read boundaries [static], geometry also [seen]

`void* ItemSlot(out32*,descriptor*,options*,context*)` C `0xc046c0` returns its hidden output buffer: float XYWH
`+0`, state/action bytes `+0x10..+0x1f`. Descriptor `+0` points to view, including empty slots. State `+0x10` comes
from focus predicate `0xa4d2d0`; **mouse-hover versus gamepad focus is not settled**. Inner MID `0xc05433` has
RAX→float XYWH, R15→descriptor. Session 1 saw initial zero bounds then 80×80 slots; reject initial zero/nonfinite
bounds. Native UI units are not automatically viewport pixels; viewport/pixels-per-unit mapping still needs checking.

World reads are not frame APIs. Generic GetComponent S `0x64ed50` / C `0x9b2ec0` takes explicit world and returns
borrowed `{ptr,u64 size}`; GetEntityTransform S `0x64fd40` / C `0x9b3eb0` is `const void*(World*,u32 entity)`.
Use completed-world Post snapshots; existing public World/Time wrappers are server-bound, and Client.Tick is Pre,
not automatically a post-job sampler. Replicated pides already equal server IDs (see [network.md](network.md));
client-local/catalog/pide-zero views have no justified server identity. Holder sync excludes merely opening a chest.

[refl] Experience 20 B, Level 16 B start with UInt32Attribute header (rootId `+0`, storageOffset u16 `+4`,
flags/count bytes `+6/+7`); NetworkFuel 4 B, NetworkPlayerAttributes 256 B. They are fixed components, **not mod-stat
maps**. [lab] Independent CharacterData XP/currency survived restart for two character fixtures. Fake-peer command
used a fixed synthetic Player permission subject and got admin refusal: transport/storage proof, **not real-player
authentication**. Rich blocks reuse existing ImGui widgets/input/textures and add no new engine RVA. Complete
catalogs, immutable-snapshot, custom-stat and owned-viewer contracts remain in dossier chapters 05a/05b/09.

## Item detail layout and value sources for native tooltip lines (equipment wave P8a; client 26430625)

C `5d9ef2f1…`, static only (Ghidra headless without auto-analysis, capstone); nothing here has been seen running.
Design and the guided client steps: the equipment wave's TOOLTIPS.md. **[dis]** unless marked.

**Tree.** `ItemDetail 0xc109f0` builds `doItemDetailView()` › `mainColumn` › `contentRow` › (`item Base Info Column` with the
header/thumbnail `0xc12df0`) and `mainContentArea` (`0xa3c740`, vertical). For mode `*(detail+0x170) == 0` and
`detail+0xbc == 0` the body is a **scroll area** (`0xa3e020` @`0xc117e7` … `0xa40160` @`0xc11fb0`) holding a **vertical content
list** (`0xa3c790` @`0xc11841` … `0xa40080` @`0xc11fa4`): header line `0xc43850`, stats block `0xbfccf0` (@`0xc11939`), the
description, type lines, the "%s %u" line. Modes 1..5 jump to `0xb48a00`, `0xcf30c0`, `0xc771d0`, `0xceac80`, `0xc00760`.
`DetailLinesAppend 0xc1216e` lies after the scroll area has closed, which is why session 6's rows did not scroll and
covered the vanilla content. Insertion points inside the list: `0xc11fa0` (end; reached by the fall-through and `je` at
`0xc11e0c`/`0xc11e15`) and `0xc1193e` (after the stats block). ItemDetail's only caller is `0xc101b0` (16 callers).

**Nodes.** Scope helpers create a child of the layouter's current parent (`0x11c4c60`); the UiNode is at scope `+8`.
Setters: `+0x6c` alignment (`0x11ced70`), `+0x6e` (`0x11ced60`), `+0x90` size mode f32×2 (`0x11cf360`; fraction of the parent,
0 = fit), `+0x80/+0x84` preferred size (`0x11cf230`), `+0x98` / `+0xa8` 16-byte edge boxes (`0x11cf100` / `0x11cf210`), `+0xb8`
layout kind (1 `0x11ceff0`, 2 = vertical `0x11cf380`) with spacing `+0xc0`. The shaper `0xb2d820` limits the width to the
node's last layout rectangle only when `+0x90`'s width is non-zero: the description sets `{1.0, 0.0}` and wraps; a bare
constructor + draw shapes one line. TextLine: `+0x38` alignment, `+0x3d` = 1 on every detail text, `+0x90` flags (`0x40`
colour at `+0xb0`, 8 bytes; `0x08` size at `+0x7c`), `+0xd4` bit 0 with a colour.

**Values.** The view (`player_ui` chunk `0x2aff40`) takes level from `ItemState.itemLevelUi` (u8), rarity from
`ItemState.itemRarityUi` and `+0x2d/+0x2e` from `PerkContainerNew`. The header model `0xb20100` (rbp+0x250) holds the rarity
label (`0xd424c0`, loca bundle `+0x1de0` + 0x10 × rarity) at `+0x78` and the rarity colour at `+0xa0` (bundle `+0xd5f4` + 8 ×
rarity; `+0xd5ec` none, `+0xd61c` unique). The stats model `0xb1e350` (rbp+0x810) uses the **client registry's** ItemInfo:
enhancement rows (≤ 5 × 0x70 B from `+0x580`), base level `+0x7cc`; numbers from `0xe779a0` (damage = (seed × creep × level
+ seed) × dmgMod × speedMod), `0xe77a00`, `0xe77b20` with the client's BalancingTable, drawn by `StatValue 0xc2ddd0(label,
float)` (callers in `0xb8bbd0` and `0xbfcd6b`). The server's `baseDamageUi` is not read here, so a per-instance power change
is not shown by the detail view without a client hook (Kiln's: "Tooltip values" below).

## Tooltip values

Clients 26404966..27234833 (RVAs below are client 27234833 `598f0973…`; the other builds' are in their sigdb build
records); 0.2.0-dev.33.3, Pawz's report in #mod-dev. Static analysis **[dis]**; Kiln's use of it has native unit tests
only, no real client was run. What `ui.tooltip.values` (`Ui.Tooltip.AddValues`, Kiln's `Items.SetPower` / `SetArmor`
tooltip) rests on.

- **The record.** `ui/ViewFill` (`0x2b2ee0`) fills an item's view: its power is `ui/DetailPower(dmgMod xmm0, speedMod xmm1,
  level r8d, balancing r9)` (`0xe98800`, 32-bit result in eax) stored at `view + 0x28` (`ui/view.damage`, u32). The detail's
  caller (`0xc1c330`) hands `ui/ItemDetail` (`0xc1cb80`) a copy of that record made for the call, so a write into it lasts
  that call only: it copies the record's 0x198 bytes into its own frame (`rbp - 0x80`) and passes that, and it is
  `ui/ItemDetail`'s only caller (no other call, jump, `lea` or pointer to it in the image; checked in review).
- **The stats block** `0xc07f30` draws every number. The full view calls it at `0xc1db5e`, inside the window
  `ui/DetailStatsBlockCall` (`0xc1db49`) .. `ui/DetailAfterStats` (`0xc1db63`); a compact hover popup (compact 2: a chest's or
  another container's slot) calls it at `0xc1d821`, outside that window.
- **The main number is an upgrade widget.** `ui/StatValueDraw` `0xc3b5f0(label {loca, compare}, value)` draws `value` alone
  when it equals `compare`, and `compare`, an arrow, then `value` when they differ (the upgrade preview). The main damage's
  compare is built from the record's damage: `0xd72c70` stores the per-kind entries of `0xb219a0(record, offset 0)` plus
  the perk shares (`0xd59350`) at the stats model's `+0x14`; the stats block draws the same sum at the view's upgrade
  offset (`+0x7d0`), so the two are equal outside an upgrade preview. Kiln until 0.2.0-dev.33.2 scaled only the drawn
  value (inside the window above), so the widget drew "base > scaled" (Pawz: "Damage 314.6 > 2291.7"), the breakdown and
  the perk rows (built from the record and from `ui/DetailPower`, never through that value) stayed the type's, and a
  chest's popup, drawn outside the window, showed nothing scaled.
- **Each kind's main number.** The stats model's kind (`+9`, set by `0xd72c70`): 1 and 2 (weapons) draw the damage through
  `ui/StatValueDraw` (`0xc081e2`); 3 (armour, item types 0xd..0x11) draws its armour from `0xb52d30` (the armour adds,
  no compare widget); 4 (a shield, type 0x12) draws block (`0xe98860`) and parry (`0xe98980`) through
  `ui/StatValueDraw` (`0xb964a0`). So 0.2.0-dev.33.2's drawn-number scaling multiplied a shield's block and parry (the
  server's `SetArmor` and `SetPower` scale neither) and never reached armour.
- **Where the numbers come from.** A static call graph from `ui/ItemDetail` (depth 8) reaches `ui/DetailPower` only through
  `ui/DetailStatsBuild` `0xb24d60` (the stats rows: each row's power at its level, the upgrade preview, and the perk
  descriptions `0xb3f2b0`, which multiply a row's power by the perk's share through `0xeafd80`: the "+24.2 … 10% of base
  damage" rows) and `0xdbc800` (through `0xb50210` → `0xb219a0`, which lays out one entry per damage kind: the damage
  breakdown's values), and the armour add `ui/DetailArmorAdd`
  `0xe8ee40(int32 values[9] rcx, float shares[9] rdx, level r8d, balancing r9)` (writes `rcx + 0..0x20`, adds
  `int(round(level × creep + seed) × share)` to each; the client twin of the server's `0x915010`, docs/re/items.md section 20)
  through the base armour function `0xe8f000` (it tail-jumps into the add), the perk rows `0xb3f2b0` and `0xb52d30`.
  Block (`0xe98860`) and parry (`0xe98980`) have formulas of their own; critical chance and flat stats are read from the
  perk, not computed from the power. The formulas' other callers are not reached from `ui/ItemDetail`: `0x2b2ee0` (ViewFill,
  before the detail), `0x3bd2a0`, `0x40cff0`, `0xd51f90`, `0xb264d0`, `0x387cf0` and the wrappers `0xb308a0` / `0xb308e0`.
- **Kiln's hooks.** At `ui/ItemDetail`'s entry the occurrence's scale is computed once (the providers); when it is not 1,
  the record copy's damage is written scaled and put back when `ui/ItemDetail` returns; `ui/DetailPower`'s result is scaled
  (an after hook, gate function `ui.detailPower`); `ui/DetailArmorAdd`'s added part (after − before, per value) is scaled
  (`ui.detailArmorAdd`, before and after). Each acts only on the detail's thread and inside the innermost `ui/ItemDetail`
  occurrence (a compare view of another item has its own scale), so other screens and gameplay code keep the game's numbers.
  Rounding is kiln.items' (`floor(v × s + 0.5)`, clamped). Armour: the adds into one values array (the armour block
  `0xb52d30` zeroes one, adds the base through `0xe8f000`, then each unlocked perk with `ui/DetailArmorAdd`) are one run,
  scaled as `origin + round(added × s)` over the whole run, as kiln.items' `apply_armor` scales a piece on the server; a
  perk row's own number (`0xb3f2b0`, fresh zeroed values) and an array the game zeroed again start a new run. The scaled
  record and formula make the widget see equal values: one number, the game's style.
- **sigdb.** `@ui/ViewFill.power` (a call to `ui/DetailPower` followed by the store to `ui/view.damage`, scoped to
  `ui/ViewFill`; one match on all six clients) and `@ui/DetailArmorAdd.call` (the base armour function's tail jump, the same
  bytes on all six; it captures `ui/armor.isSet`, ArmorSetup's isSet byte after the shares, 0x24 on all six, and
  kiln.ui.values installs the values only when it is 4 × the nine values it scales). Resolved:

  | Client | `ui/DetailPower` | `ui/DetailArmorAdd` |
  |---|---|---|
  | 26404966 | `0xe778c0` | `0xe6df00` |
  | 26430625 | `0xe779a0` | `0xe6dfe0` |
  | 27054636 | `0xe97360` | `0xe8d9a0` |
  | 27063612 | `0xe97e40` | `0xe8e480` |
  | 27093864 | `0xe984d0` | `0xe8eb10` |
  | 27234833 | `0xe98800` | `0xe8ee40` |

  `ui/view.damage` is `0x28` on all six. `tools/sigport/tests/test_equip_tooltips.py` checks the table and, on 27093864's
  exe, both functions' first bytes.
- **Not seen in a real game:** the scaled numbers in either view, a chest popup with a synced multiplier, the cost of the
  after hook on `ui/DetailPower` (also called by gameplay code, which the hook passes through).

## Tooltip perk rows

Clients 26404966..27234833 (RVAs below are client 27234833 `598f0973…`; the other builds' are in their sigdb build
records); 0.2.0-dev.33.3, Pawz's report in #mod-dev (12-14): `Items.SetPerk` gives one copy other perks, the server's slots
are right (docs/re/items.md section 28), but the game's rows still show the item type's. Static analysis **[dis]**; Kiln's
use of it has native unit tests only, no real client was run. What `ui.tooltip.perks` (Kiln-internal: Kiln.Blocks' copy
perks) rests on.

- **The copy has no perk ids of its own on the client.** The record ItemDetail draws carries the copy's
  `PerkContainerNew` counts only (`ui/detail.available` `+0x2d`, `ui/detail.unlocked` `+0x2e`); the five ids come from the
  type's `ItemInfo.perkIds` (`ui/info.perkIds`: `0x658` on 26404966 / 26430625, `0x65c` since 27054636; five u32, 0 = no
  perk: the client `PerkRegistryFind` returns null for 0 and the walks skip the slot).
- **The rows.** `ui/DetailStatsBuild` `0xb24d60` (ItemDetail calls it at `0xc1d27c`, before the compact-4 return at
  `0xc1d293`) builds the stats model: `rdi` is the model (`mov rdi, rcx`; its first qword is the record), `r13` the type's
  ItemInfo (`mov r13, rax`). `0xb24fe4` copies the record's available count to the model's `+0x7b8`, the walk's bound.
  `0xb25121` `lea r8, [r13 + 0x65c]`, `0xb25128` `mov [rbp - 0x80], r8` (`ui/DetailPerkRows`), a 4-byte nop, the loop head
  `0xb25130`: every slot read goes through `[rbp - 0x80]` (+4 per slot); a row keeps the id at `+0x10` and the perk at
  `+0x18`, from which the stats block draws its name, icon, value and description. The armour block `0xb52d30` (a perk's
  armour) and the perk descriptions `0xb3f2b0` (the "+24.2 … 10% of base damage" rows) read the model's rows, so they
  follow.
- **The shares.** `0xdbc800` adds each slot's damage shares to its kind entries (the main number, its compare and the
  breakdown): `r15` is the record (`mov r15, rdx`), `rdi` the ItemInfo (`mov rdi, rax`) on the first pass only
  (`xor dil, dil` at `0xdbc9f9` for the next), `0xdbc9ba` `lea r13, [rdi + 0x65c]`, and each slot is read at `0xdbc9e2`
  `mov ecx, [r13]; call PerkRegistryFind` (`ui/DetailPerkShares`; `r13` +4 per slot, bound the record's `+0x2d`). Its only
  caller is `0xb219a0` (the per-kind entries, call at `0xb22030`; it takes the record in `rdx`), and that is called with
  the detail record by the stats block at `0xc0814d`, the compare `0xd72c70` at `0xd72d05` (from `ui/DetailStatsBuild` at
  `0xb24fd8`) and ItemDetail's mode-1 body `0xb50210` at `0xb5037c` (ItemDetail's mode switch `0xc1d5e4` → `0xc1e327`).
  Its fourth caller, `0xb823ed` (in `0xb81e00`), passes another record: `0xb50210` calls `0xb81e00` at `0xb5061e` once
  per entry of a list it builds (`0xd3d4f0`; 0x48-byte entries, item id at `+8`) with that entry in `rcx`, which reaches
  `0xb219a0` as the record. No occurrence has that record, so the walk there stays the type's, as for any other item.
- **Left the type's:** the item slot's perk pips `0xc09da0` read `ItemInfo.perkIds` themselves (not steered: a slot icon
  is not the detail view), and every other screen.
- **Kiln's hooks.** Both sites are mids (gate functions `ui.detailPerkRows` / `ui.detailPerkShares`, modify taps
  `perkIds`; a mid fallback without the gate): at `ui/ItemDetail`'s entry the perks providers give the occurrence's slots
  (Kiln.Blocks: the proven copy's overrides that resolve); in that occurrence `r8` (the rows) and `r13` (the shares' first
  read) point at the occurrence's own five ids, the type's with the replaced slots overlaid (0 for a suppressed one). Only
  for the walk of that occurrence's record (the rows: `[rdi]`; the shares: `r15`), on its thread, and only when the
  pointer is exactly ItemInfo + perkIds and the record's available count is 5 or less (else the game's). No game memory is
  written and nothing is put back: the register lives as long as the walk. Both ItemDetail links (the gate and the mid
  fallback) chain every open occurrence of the thread, so an outer copy's walk while a nested view is open still finds
  its own (in the game each ItemDetail walks only its own record, a stack copy its single caller `0xc1c330` makes). Other
  copies, recipes, compare views of other items, other players' gear and vanilla clients keep the type's rows.
  `tooltip_perks_shown` tells a lines provider which slots the rows read from the copy (Kiln.Blocks drops those lines).
- **sigdb.** `ui/DetailPerkRows`: `4D 8D 85 {ui/info.perkIds:d32} 4C 89 45 80 0F 1F 40 00` + 7, scoped to
  `ui/DetailStatsBuild` (2048 bytes); `ui/DetailPerkShares`: `4C 8D AF {ui/info.perkIds:d32} 48 8B 05 ?? ?? ?? ?? 48 8B 88
  D0 00 00 00 48 8B 11 48 85 D2 74 04 48 8B 52 38 48 8B 92 ?? ?? ?? ?? 41 8B 4D 00 E8` + 40; one match each on all six.
  Their register contracts (`sites-ui-client.json`, measured with kiln-fptool on all six) and the feature's qualification
  (perkIds `1624` / `1624` / `1628` × 4, available `45`) gate the row: an unqualified build refuses it and the lines stay.

  | Client | `ui/DetailPerkRows` | `ui/DetailPerkShares` |
  |---|---|---|
  | 26404966 | `0xb1e638` | `0xda2c32` |
  | 26430625 | `0xb1e718` | `0xda2d12` |
  | 27054636 | `0xb24998` | `0xdbc1e2` |
  | 27063612 | `0xb24968` | `0xdbc0d2` |
  | 27093864 | `0xb24eb8` | `0xdbc762` |
  | 27234833 | `0xb25128` | `0xdbc9e2` |

  `tools/sigport/tests/test_equip_tooltips.py` checks the table and, on 27093864's exe, both sites' bytes.
- **Not seen in a real game:** the steered rows and shares in either view, the popup, the cost of the two mids (the
  shares' builder also runs outside the detail view, where the mid passes through).

## Current crafting-tree lookup (dev.28; client 26430625 / server 26430253)

C `5d9ef2f1…`, S `f0d824be…`; dossier chapter 16a, blocks-a VERIFY claims 1–2 confirmed. [static] [refl] [data]
Current C builder **0xb80130**, categories **0xd5aec0** supersede older C 0xb80050/0xd5ade0 in §5 for this build.
`u64 CraftMenuCategories(Lists* out,void* allocationContext,u32 workshop,u8 filterMode)` clears lists, finds workshop
in the client FbUiBundle, walks its parallel tree and returns listed recipe total. RCX/RDX/R8D/R9B; preserve opaque
allocation context. Requires live UI app/config and original output storage, not a server tick call. Kiln's existing
content hook already owns this seam; no second detour is needed. Nonzero filter excludes one output equipment type
(`d33510(ItemInfo+0x104)==0x18`), **not a general unlock flag**.

Station CraftingInteraction.workshopId `+0x1c` selects the workshop; station templates carry **no tab layout**.
Collection at bundle `+0xf098`, 24 B: workshops BlobArray `+0`, trees `+8`, maximum groups/sets u32 `+0x10/+0x14`.
Tree 8 B; groups 0x38 B (id GUID `+0`, icon `+0x10`, loca label `+0x20`, sets `+0x30`); sets 0x28 B (label `+0`,
recipeSetId `+0x10`, recipe IDs `+0x20`). Rebase every copied self-relative BlobArray, not only the outer tree.
WalkGroups C `0xd5acd0`, WalkSets `0xd5ef00` are inspection anchors, not extra public calls.

Current bundle has 48 workshops/48 trees, declared and observed maximum 15 groups/28 sets. Separately, set walker
bounds **512 recipe outputs per group**, u16 count `+0x9820`, 0x4c-byte records. These are independent capacities;
increasing UI maxima alone does not expand output storage. First set receives the tab's special header handling.
No new joined-client station-menu presentation check was run; schema/sync/ownership designs stay in chapter 16a.

## Inventory slots: clicks and marks (dev.30; client 26430625, static, nothing of it run)

What Kiln's `ui.slots.click` (kiln.ui.inventory, `Ui.Inventory`) rests on. No new game address: it reuses the slot sites
above (ItemSlot `0xc046c0` raw link, SlotGeometry mid `0xc05433`, GameUiFrame) and the HUD screen byte. Feature:
`sigdb/symbols/client.d/ui-hooks.json`.
- **The press is not the game's.** Kiln does not hook the game's own slot input (the ItemSlot result's action bytes
  `+0x10..+0x1f` are not decoded). kiln.ui's window procedure sees every left/right press first (raw record and window
  message, paired as mouse_press.h pairs the middle and side buttons), hands it to `subscribe_pointer_press`
  subscribers, and keeps a taken press from the game the way a key binding's press is kept (the raw record's button flag
  taken out through the game's own GetRawInputData import, the message not passed on); releases always pass. **[src]**
- **Hit test:** the core hit-tests the press against the last completed slot frame's outer rectangles (the last drawn
  wins: a slot drawn over another, a dragged item's preview). The frame must be this client session's and at most
  250 ms old. **[src]**
- **Pixels:** `pixel = viewport + unit * px_per_unit` on the game's canvas (`ui/sys.viewport`, `ui/sys.px_per_unit`,
  chapter 05a), then scaled by client (or overlay display) size / the picture's size (viewport w + 2x, h + 2y) when they
  differ. Through 0.2.0-dev.30.2 the divisor was the canvas size, which is in units: at 3840x2160 (2 px per unit) every
  mark and hit test landed at twice its place (GitHub issue 107, verified against the reporter's numbers).
  Static only; check `ui-hooks.c1` (marks on the slots at two resolutions/UI scales) confirms it, which is also 05a-c5.
  Expected to hold: the game renders its UI at the swapchain size and kiln.ui's overlay draws at that size. **[hyp]**
- **Screens with a pointer** (HUD screen byte, play `+0x1cd8`): 4 InGameMenu, 8 PlayerCrafting, 9 Backpack,
  22 StorageChest, 25 StationBasedCrafting, 27 NpcCrafting, 28 FactoryCrafting, 41 the chest-style transfer screen's mode 1
  (`0xb9d0f0(1)`; which game screen that is was not traced). 1 InGame is refused: the HUD's hotbar is drawn through
  ItemSlot there too, but a click is an attack. **[refl] [dis] [rt for 4, 9, 22, 25]**
- **Identity:** the slot's ItemView `+0x14` (pide) is the server's entity id for a replicated item (05a section 6,
  network.md). A plain stack has none (pide 0): the owner's dev.30 pass Ctrl+clicked Archaic Essence IV x10 (backpack)
  and Springlands Dirt x12 (chest) and both views said pide 0 **[rt]**. Kiln reports it as the client entity and leaves `server_entity` 0; `ui-hooks.c2` compares it with the
  server world's own inventory in a hosted world. **[dis]**
- **Hover byte:** ItemSlot's result `+0x10` (`ui/slot.hoverCandidate`) is still only a candidate (mouse hover or gamepad
  focus). **dev.30.5 static read (client 26430625) [dis]:** ItemSlot calls the focus test `0xa4d2d0` twice (`0xc04800` and
  `0xc04f12`, both with `dl = 1`) on its slot frame's scope (`rbp-0x70`); `0xa4d2d0` passes the scope's node (`+8`) and the
  UI's user index (`[[UiApp]+0x10]+0x44`, low 4 bits) to `0x11b95a0`, which compares the node's id (`+0x30`) with the
  layouter's focused id of that user (`[[node+0x50] + user*8 + 0x68]`), and with `dl = 1` also accepts a focused descendant
  (`0x11b93a0`, a walk over first child `+0x18` / next sibling `+0x10`); `0x11992b0` clears that focus. So the byte is the
  layouter's per-user navigation focus, the one the d-pad / stick and keyboard navigation move (section "How an entry
  works"), not a pointer test of its own. Whether the pointer moves that focus too was not found statically (the writers
  of `+0x68` were not located in a linear sweep). Kiln's `Ui.Inventory.Selected` (0.2.0-dev.30.5) is the first slot draw of a
  fresh frame with the byte set; a client check must move selection with the d-pad and then the mouse to confirm which
  moves the focus. `ui-hooks.c4` logs it next to the cursor's slot (read while the cursor rests on the slot, not at a
  verdict: Kiln
  then has the input for its check window and the cursor is on that window). A gamepad slot action waits for it. **[hyp]**

### Slice 2 (dev.30): the chest's entity and panels beside the screens
- **The chest's entity:** PlayStateUi's switch sends 22, 41 and 28 to `0xb9d0f0(mode)`, which finds the other inventory by
  play `+0x2c50` (`ui/play.target`). kiln.ui reads it on all three since dev.30 (`screen_target`; a change is a screen
  change). For a chest the game replicated it is the server's id (the same rule as an item's pide). The host test checks
  it against the holder of the chest's drawn slots (`KUI_VIEW_HOLDER_MATCH`); `ui-hooks.c6` checks it in a game against
  the server world's inventory and position. **[dis] [src]**
- **Panel placement:** no new site. kiln.ui.inventory v2's `screen_view` takes the latest slot frame's outer rectangles
  (all, the local player's, the container's by holder) through the same mapping as marks; Kiln.Ui docks a panel to their
  right (else left). Game test pending: `ui-hooks.c5`. **[src] [hyp]**

### Historical dev.30 remainder (implemented below since 0.2.17)
- **A button in the chest screen (where Enlarge / Enchant sits):** the chest-style transfer screen is `0xb9d0f0(mode)`
  (PlayStateUi's switch `0xc61135`: 22 → mode 0, 41 → 1, 28 → 2), the other inventory found through play `+0x2c50`. Its
  button row, the button renderer it used, and the upgrade-storage action (`consumedUpgradeStorageAction`,
  `ecs.InventoryTransferAction` are strings in the exe) were not traced for dev.30. The menu entries' recipe (a frame through the
  game's own entry renderer inside the game's layout scope, identified by return address) is the model.
- **The game's own slot tint:** ItemSlot's descriptor `+0x7d` and context `+0x51` gate the fuel bar; the slot's background
  colour parameter was not mapped for dev.30; its native path is documented below.

### Native slot backgrounds (since 0.2.17)
Client 26430625 / `5d9ef2f1`, static disassembly and focused Ghidra decompilation: `SlotAppearance`
(`0xd1a430`, output, slot descriptor, input state, context) copies the descriptor's 8-byte colour at
`+0x48` into generated appearance `+0x30`. It does not mutate the descriptor. `SlotBackground` (`0xd79380`)
passes that field to the native rectangle drawing path; the rarity decoration and focus are separate.
The slot descriptor is 0x90 bytes; the first pointer names the 0x48-byte ItemView. Colour storage is
ABGR in a uint32 followed by a float strength, not Kiln's canonical RRGGBBAA.
`kiln.ui.tints` copies the descriptor, runs ordered colour rules on a copied ItemView, replaces only
the copy's colour word, then calls the original appearance builder. The strength and all other bytes
stay unchanged. Client 27054636 (`9dc2f50d`) has a field more in the descriptor before the colour:
SlotAppearance (`0xd32220`) reads the pair at `+0x50` and the descriptor through `+0x98` (its furthest read
a u32 at `+0x94`; `+0x8c` on 26430625). Since 0.2.0-dev.32.7 both come from the build itself
(`@ui/SlotAppearance.fields`: `ui/slot.tint`, `ui/slot.appearanceEnd`) and the copy covers every byte
SlotAppearance reads; before, the 0x90-byte copy with the colour at `+0x48` would have tinted the wrong
field and handed the game 8 bytes past the copy on 27054636 (the record held the feature).
Host tests cover channel order, strength, borrowed-memory immutability, ordered rules and retirement.
Actual native colours, rarity/focus layering and appearance at different UI scales remain unverified in-game.

### Storage-chest action-row insertion (since 0.2.17)
Client 26430625 / `5d9ef2f1`, static disassembly and focused Ghidra decompilation (not a client run):
- `ChestWindow` `0xb9d0f0(u8 mode)` is storage chest at mode 0, commerce at 1, factory at 2. It reads the
  other inventory by the current play target; Kiln independently checks current Play/StorageChest state.
- Its footer call at `0xb9eca4` (`0xb9eca9` return) invokes `ChestFooter` `0xc3a440(span*, u16 alignment,
  padding*, u8 background, u8 stretch)`. The span is {pointer, u64 count} of 0x48-byte input-action descriptors.
- The footer builds its outer frame, calls `ActionRow` `0xce8da0(span*, style*)`, then closes its frame.
  The action row opens a horizontal/vertical layout according to style, draws its native action views and
  closes at the `call UiFrameEnd` instruction `0xce8f79` (frame in `rcx`, code immediately before it
  `lea rcx,[rbp-0x49]`). A mid there runs while the action row is still the active parent.
- `ActionView` `0xce85b0` normally turns a native click into `AppendInputAction` `0xd91e20(action, device)`,
  which appends a 0x18-byte event to the game's action queue. The earlier `0xda6500`/`0xda6830` helpers
  consume bindings rather than provide an independent literal-text button. Kiln does NOT reuse that path.
- Instead Kiln draws the existing `SystemMenuEntry` `0xcb47f0(GameText*, u8 enabled, u8 attention)` at
  the row-close mid. This renderer is already used by several game lists, not only the pause menu. It opens
  a child frame, registers native navigation (`0xa41fb0`), sizes/draws the label, handles activation through
  `0xa471b0`, closes its child (`0xcb4c06`), and returns the activation byte (`0xcb4c13`). It reads no
  PreGame/Pause state argument. The literal caption uses ui.values' permanent, bounded text store.
`kiln.ui.chest` scopes the insertion with raw wrappers on ChestWindow and ChestFooter; mode 0 and the
current target/session only, once per chest builder. Activations are delivered after that builder returns,
with a fresh session check. No vanilla action descriptor/event or borrowed game memory is changed.
Four active native captions total and unique text prevent unbounded row growth and duplicate widget ids.
Host tests verify scoping, continuation counts, no game writes, copied current chest identity, deferred
callbacks, duplicate/budget refusal, disposal and retirement. Native appearance/row sizing, mouse activation
and controller focus/navigation remain real-game unverified; the generic native entry's semantics are static evidence.

### Popup panels over the inventory (0.2.0-dev.31.9, GitHub issue 117; client 26430625, static, nothing of it run)
Client 26430625 / `5d9ef2f1`, capstone disassembly and Ghidra 12 headless decompiles (no auto-analysis) of the copied exe.
Kiln's use: `native/services/ui/popups.cpp`, feature `ui.popups` (`sigdb/symbols/client.d/ui-popups.json`); anchors:
`native/services/ui/tests/popups_sigdb_test.py`.
- **The item menu's state.** ItemSlot `0xc046c0`'s fourth argument (the inventory screen's UI state block: 0xbc8 bytes in
  the UI's hash-keyed store, key `0x11893cd969aa4d3c`, made inside the screen's window, so only alive inside the frame)
  holds the menu: `+0xb94` u64 = the item whose menu is open (zero = closed; ItemSlot writes the view's first word at
  `0xc052d6` on the open action and plays `cfg+0x124b0`), `+0xb68` float rect = the focused slot's node rect (`0xc04f2b`).
  The backpack (`0xb507e0`, "[GameUi] opened Backpack") and the chest window (`ChestWindow 0xb9d0f0`) test
  `+0xb94`/`+0xb98` (`0xb51852`, `0xb9dfe7`), build the menu's params from `+0xb68` (330 units wide, `0xb9e01b`) and call
  `0xb7bab0`, which draws it through PopupWindowBegin with the name "ContextMenuWindow" and zeroes `+0xb94` when it closes.
  Five more callers of `0xb7bab0` and six more of PopupWindowBegin draw other popups (drop-downs `0xb9b0c0`, the social
  menu's player list `0xcc0b20` (in `0xcbe6d0`; corrected in dev.32: not the map's), the map's context actions (its input
  handler `0xc2fb40` through `0xb7bab0`, docs/re/map.md section 8), "SettingsContextMenu" `0xc28720`,
  "NewNodeContextMenu", "mainMenuSubmenu"). **[dis]**
- **PopupWindowBegin `0xb1c880`** `(frame*, u8* closed, params*, name*) -> frame`: opens the window through `0xa3f530` at
  layer `params+0x174` over the canvas, the panel as a child frame at `frame+0x1a0` (`0xa3cbd0`, whose new layout node
  `0x11c4c60` goes to the child's `+8`, so `frame+0x1a8`), places it from the params' anchor and clamps it by the node's
  own rect (`0xb1cbc7`..`0xb1cdf2`). **[dis] [decomp]**
- **The rectangle.** `UiNodeRect 0x11b67d0` is `lea rax,[rcx+0x114]; ret`: a node's laid-out `{x, y, w, h}` in UI units.
  ItemSlot copies its result rect (what Kiln's slot frames and marks use) from the same field of its slot node
  (`0xc05302`..`0xc05315`), so a panel's rect and a slot's share one space. Read when the builder returns, the panel's rect
  is the previous frame's layout (the builder clamps by it); on a panel's first frame it has none yet. **[dis] [hyp: the
  first-frame value]**
- **What Kiln does.** A raw link on PopupWindowBegin: after the original returns, it reads `*(frame+0x1a8)+0x114` (guarded
  reads, plausibility: finite, width and height > 0) for each panel of the UI frame (at most 4), and publishes them with the
  error popup byte after the frame (kiln.ui's `popups`). Kiln.Ui leaves out the marks of covered slots, all of them while a
  rect is unknown or the error popup shows. Not read: the menu's own `+0xb94` state (only alive inside the frame) and the
  panel's layer. Unverified in a client: the panel rect lands on the menu as drawn, and the first-frame behaviour.

### The item tooltip over the inventory (0.2.0-dev.33.23, GitHub issue 360; clients 26404966..27410447, static, nothing of it run)
Capstone disassembly of all seven client exe copies (read as files). RVAs below are client 26430625 (`5d9ef2f1`) unless
named; the function and its tap on every build are in `native/services/ui/tests/item_viewer_sigdb_test.py`. Kiln's use:
`native/services/ui/popups.cpp`, feature `ui.item_viewer_popup` (`sigdb/symbols/client.d/ui-popups.json`), gameFunctions
`ui.itemViewerWindow#place`.
- **Which tooltip.** With a chest open the game shows the hovered (or gamepad-focused) item's details in a panel floating
  beside its slot; the reporter's picture shows it covering backpack, hotbar and chest slots. The backpack screen without
  a chest draws the details in a fixed pane instead (`0xb507e0` calls ItemDetail's wrapper `0xc101b0` directly at
  `0xb51676`). The floating panel is **ItemViewerWindow `0xc140a0`** `(view*, anchor rect*)` (27410447: `0xc204c0`), the only
  reference to the string "itemViewerWindow". Callers: the chest-style transfer window (`ChestWindow 0xb9d0f0` at
  `0xb9ee50`) and the Character equipment screen (`0xbacd80` at `0xbae0b7`, "[GameUi] Character Equipment Menu opened").
  It is **not** built through PopupWindowBegin, which is why `ui.popups` (#117) never saw it. **[dis]**
- **The anchor.** ChestWindow passes `xmm6` = the inventory screen's UI state `+0xb58` or `+0xb68` (picked by
  `[[UiApp]+0x10]+1`, `0xa4dc00`; `+0xb68` is the focused slot's node rect, section "Popup panels" above), after checking
  its width and height are > 0 (`0xb9edd1`..`0xb9ede7`). So the anchor is a slot node rect, in the slots' UI units. **[dis]**
- **The function.** `cmp dword [rcx+8], 0; je` to the epilogue (`0xc140af`/`0xc140b9` → `0xc14357`): a view without an item
  draws nothing and returns before anything else. Else: UiLayerBegin (`0xa3f530`) "itemViewerWindow" at layer `0xe` (the
  layer "tooltipWindow" `0xcdf720` uses); UiScopeOpen (`0xa3cb10`) "itemViewerWindowRoot" (hash `0x671d5045e74a5388`,
  sized to its window by `0xa49b10`) and "itemViewerContainer" (hash `0x5369bd6d379f1c03`) at `rsp+0x48`, whose layout node
  is the frame's second word, `rsp+0x50`; the panel's fixed width (`0x11ceea0`); UiNodeRect of the root (`xmm8`) and of the
  panel node `[rsp+0x50]` (`xmm3`, the previous layout's size: zero on its first frame, which the code checks before it
  clamps). Position: `x = anchor.x + anchor.w`, or `anchor.x - panel.w` when `x + panel.w` would pass the root's right
  edge; `y = anchor.y`, moved up to stay inside the root's bottom and down to its top. Then **`UiNodeSetOffset(node,
  {x, y})` at `0xc142fc`** (`0x11cf200`: `mov [rcx+0x70], rdx; ret` on all seven builds), ItemDetail's wrapper
  `0xc101b0(view, 0)` for the content, and the scopes close. The position is in the anchor's space (the panel lands beside
  the slot), so `{x, y}` and the node's laid-out width and height give the panel's rectangle in the slots' UI units.
  **[dis]**
- **Across builds.** The function's bytes match the same pattern on 26404966, 26430625, 27054636, 27063612, 27093864,
  27234833 and 27410447 (one match each in `.text`); the place call is function + `0x25c` on all, and the instructions the
  checked mid-hook relocates (`call; xor edx,edx; mov rcx,rdi; call`) are no branch target. **[dis]**
- **What Kiln does.** A checked read-only tap at `ui/ItemViewerPlace` (the place call): rcx = the panel node, rdx = `{x, y}`.
  Inside a UI frame it publishes `{x, y, node.rect.width, node.rect.height}` (guarded read, plausibility as for the panels)
  with `KILN_UI_POPUP_TOOLTIP` in kiln.ui's `popups`; on the tooltip's first frame (no size yet) the flag without a
  rectangle (marks as before for that frame; UNKNOWN would hide every mark each time a tooltip appears). Kiln.Ui leaves out
  the marks of covered slots; `GameScreen.PopupOpen` ignores the flag. The tap is reached only past the no-item return:
  no cost while no tooltip shows. A tap that is not resolved, refused or switched off after a fault: kiln.ui reports the
  row `ui.item_viewer_popup` faulted.
- **Not covered.** "tooltipWindow" (`0xcdf720`, an icon frame at layer `0xe`) has no direct caller in the code (not traced);
  the SKILLS page's hover card (`skills/TreePageDrawTooltip`) is on a screen without marks. Unverified in a client: the
  rectangle lands on the tooltip as drawn, and the first frame's size.

## The HUD's experience line (client 26430625; 0.2.0-dev.31.35, Living Legends #41, #42)

Static analysis of client 26430625 (rizin and byte scans, no decompiler), with the six sites below confirmed live on the
owner's client with gdb on 11-29 (the same thread for `player_ui` and the HUD in that session, `xpBarDisplayTime` 8.0 s,
the label's text not NUL-terminated). The full notes are the lane's (`/mnt/Dongus/kiln-wave/dev31/out/xp-line/static.md`,
`live.md`); sigdb: `sigdb/symbols/client.d/ui-game-hud.json`, pinned by `tools/sigport/tests/test_xp_line.py`.

**The line.** There is no list of XP lines: one widget with one state block. `player_ui` (`0x2b8430`) counts the local
player's `XPGainedEvent`s (`play+0x3010`) and keeps the last one's source byte (`play+0x740`, copied without a range
check; the event's amount is never read). The HUD watcher (`0xb34ce0`) stamps the UI clock when the count changes. The
HUD's window "LootLog" (`0xc23dd0`, its 0xf8-byte state under "lootLogRoot", key `0xdc9bcc155e6eba3c`) asks
`XpLineUpdate` (`0xd99160`) at `0xc240f1` whether the line shows: the delta of the replicated experience is added to the
shown number (gains merge while it is up), and it shows for `hud.playerStatus.xpBarDisplayTime` from the stamp, then
fades. The answer goes to `[rbp+0xd0]` and opens the column (skill points, the line, the item pickups); `XpLineDraw`
(`0xcf9da0`, its named column "xpEntry") is called at `0xc2442f` only when it was yes. Its label is one of six loca tags
by source (1 Exploration, 2 Lore, 3 Quest, 4 Combat, 5 Mining, 6 ItemSetCompleted; any other value draws no label),
built at `0xcf9f11`-`0xcf9fab`: `ChildFrame(frame, 0)` (`0xa3cbd0`), `NativeTextLine(object, text, cfg+0x10bbc
namedStyles.defaultStyle, 0)`, `object+0x3d = 1`, `object+0x90 |= 8`, `object+0x7c = fontSizes.small`, the node's
margins `{3, 0, 0, 0}` (`0x11cf100`), `Plate(frame)` (`0xb82d20`), `NativeTextDraw`, `UiFrameEnd`. The number is
`"%s %+d"` of `rpgTerms.experiencePointsShort` and the shown sum.

**Kiln's lines (`ui.hud.lines`).** kiln-core's mid hooks on the two calls (both 5-byte `E8`; no branch of the window
lands inside them): the update hook makes the call itself and answers the game's answer or Kiln's; the draw hook calls
the game's line only when the game said yes, then draws Kiln's rows with the label's recipe, one child frame each, and
returns past the call. Nothing writes the game's state block.

**Under a menu.** `LootLogWindow` returns before any XP code when `HudElementVisible` (`0xd63a10`, mask `0x1c00`) says
no, which it does for menu screens other than 29, 35, 39, 40 and 43: NpcDialog (26) is one. The watcher still runs, so
the stamp of a gain made under the dialogue runs out while it is open, and the UI state store frees a block no frame
touches, so the line's block is made anew from the current values afterwards and sees no delta: such a gain never shows
(Living Legends #42; not seen live: the owner's session had no XP command under a menu). Kiln's lines wait instead and
count their time from their first draw.

**Centre messages (`ui.hud.banner`).** A ring of 16 entries of 0x58 bytes at GameUiData + `0x309b8` (head + `0x580`,
tail + `0x588`), pushed by `CenterMessagePush(entry, pauseLoot)` (`0xd92b30`, 16 callers; a full ring logs "Center
Message queue full" and drops the entry; the entry is copied whole, so its text pointers must live until it is popped)
and drawn by "doCenterMessage" (`0xb6e180`) by type through the table at `0xb6e9c8`. Entry: `+0` type, `+4` new (the
drawer plays the sound once and starts the message; with 0 and no alpha it ends at once), `+8` and `+0x20` texts
`{ptr, len, fnv64}`, `+0x38`/`+0x3c`/`+0x3e` per type (`+0x3e` the level for level up), `+0x40` a 16-byte sound
reference, `+0x50` per type. Type 9, the door-unlocked message of the watcher (`0xb35807`: text `cfg+0x4400`, sound
`cfg+0x12310`, pushed with `pauseLoot` 0), is drawn by `drawCelebratoryMessage` (`0xcfdbe0`, types 0, 1, 9, 10) with its
main text only: the level badge and number are for types 0 and 1. Kiln's banner is that entry with its own text. The
drawer is UI and the entry's sound only (the door's logic is in the watcher that pushes it). It draws the entry at the
tail in place and the ring pops it (`tail += 1`, `0xb6e921`) when the drawer says it is done, some seconds on; while the
ring is not empty `doCenterMessage` sets GameUiData + `0x309b1`, which holds the loot list (`0xb349c0`), so any centre
message, Kiln's too, holds the item pickups while it shows.

**Open.** Whether a source byte above 6 survives a server's event (it would be a free label channel; not needed now);
`GameUiData+0x309b0`, ORed into the line's visibility, is cleared by the celebratory drawer (`0xcfe3fe`) and no store of
a non-zero value was found; whether `player_ui` and the HUD share a thread in every session (one live session: yes;
Kiln's hooks run only on the HUD's thread and take posts from any thread through a lock, so it does not matter for
them).

## Entity screens v2: what the game checks before it opens a chest, a factory or a Flame Altar (client 26430625 / server 26430253; 0.2.0-dev.32.3)

Static only: the two exe files read as bytes (capstone, the program catalog reader `tools/typegen/catalog.py`), nothing
run. C = `enshrouded.exe` `5d9ef2f1…`, S = `enshrouded_server.exe` `f0d824be…`; RVAs. Qualified by
`native/services/ui/tests/ui_entity_check_sigdb_test.py` (both exes) and `ui_entity_screens_sigdb_test.py` (the client's
screens). Research: `out/research/r14d2/ANSWER.md` (what each screen needs, what the server checks per action).

**Why a check at all.** The server checks almost nothing per action on these screens (chest transfers: nothing; factory
select, stop, use all, water: nothing; altar actions: CanExtendBase). Its real gate is the interaction itself: which
entity the player may select, the lock on it, and the screen its sequence opens. Kiln's open (the v1 seam in the
player-UI update) skips all three, so Kiln asks the server to run them first. A client cannot run them: the knowledge
lock is a server component (`InteractionKnowledgeLock` is read only by `interaction_query_new`, a server-world program,
flags 0), and the screen is game data.

### 1. Target selection: the query's candidate test (C `0x2a5550`, S `0xa2d90`) **[dis]**
`interaction_query_new` (update C `0x2aa360`, S `0xa77d0`, server world only) iterates each player, computes his
permission byte (`PlayerPermissions(IterEntity, BasicPlayerInfos)` at update `+0x24c`, into `[rbp+0xf88]`; the player
id into `[rbp+0xf90]`; the iterator block at `[rbp-0x60]`) and tests every nearby entity with the candidate test
`(out, block, r8, target, arg5, arg6, perm, float)`. The two copies are instruction for instruction the same (572
instructions; one rip-relative displacement differs). Result byte `out+0`: 0 accepted, 6 refused, 0x1e refused (spark).
In order, with refusals to `+0x94a` (out = 6) unless noted:
- `+0x3f` the entity's record, `+0x62` CurrentTransform, `+0x89` InteractionOfferRuntime and `isOffered` (`+0x2d`);
- `+0xa8` the building spark: the player's `PlayerState+0x50` (the spark) and not `allowedAsBuildingSpark` (`+0x30`) →
  out 0x1e;
- `+0xd3` InteractionKnowledgeLock: its query (`+0x84`, or the KnowledgeQuery component's when `+1`) through the knowledge
  evaluation (C `0xf0aa90`, S `0xa2d5f0`), inverted by `modifier & 2`;
- `+0x1d5` NpcDialog (template) without CraftingInteraction: its dialog's knowledge condition (C `0x3b8170`, S `0x162da0`);
- `+0x25a` no verb (`+0x10`, `+0x14` both 0): the EnergyProvider template must be there and not 0;
- `+0x28c` the collider (StaticCollider, else Collider, `+8`) and its layer test (C `0x9b6580`, S `0x652410`, mask bits
  3 and 13);
- `+0x2f3` without CanAccessInventories (0x02): the override sequence's tracks (flag `+0x41` bit 2) and a lock whose
  requiredPermission has 0x02; `+0x382` without CanEditWorld (0x08): outside a build zone (C `0xea36a0`, S `0x94a8f0`) a
  DestroyOnLoot entity or a lock needing 0x08; `+0x440` without CanEditBase (0x04): inside a build zone and not the
  template `{3a0df3ef-…-5f1fbe86}` (the entity record's `+0x28`, read only with CanEditWorld), a DestroyOnLoot entity or a
  lock needing 0x04;
- then, from `+0x4a4`, geometry only: range and view (`+0x4f3` call), the occlusion query (`+0x6c8`), the reach test
  (`+0x7d0`). The arguments r8, arg5, arg6 and arg8 are read only there (from `+0x4ac` on).

**How Kiln runs it (exact, no copy).** A mid hook in the query's update right after the permission byte (update
`+0x262`: three `movups` of 14 position-independent bytes, no branch into them; C `0x2aa5c2`, S `0xa7a32`) calls the game's
own candidate test for a pending (player, target) when the update iterates that player, with the update's own block and
permission byte, under a structured-exception guard. A second mid hook at the first geometry instruction it reaches
(`+0x4ac`, `lea rcx,[rsp+0x50]`: 15 position-independent bytes; every rule's refusal jumps out before it, `+0x4a4` is
their join) is active only for Kiln's own call: it records "every rule passed" and resumes at the refusal exit `+0x94a`,
so the game's range, view and occlusion tests never run for Kiln (the open has no distance limit, as v1) and the
function returns through its own epilogue. Calling it once more per step is what the game does for every nearby entity.
Review es2 (static, both exes): the rules write only the out record (`+0`, `+4`, `+8`, `+0x10`, at most 0x14 bytes),
their own frame and the caller's home slots; their callees (record and component lookups, the knowledge evaluation, the
dialogue condition, the collider and build-zone tests) write only their out records; the refusal exit restores exactly
what the prologue saved (`rbx`, `xmm6`; `xmm7..10` are saved only after `+0x4ac`); `r15` (out) is unchanged from
`+0x2a`.
The server takes one open check per player, so the query hook calls the test at most once per player and update.

#### Crafting screens: prompt state is not menu eligibility (kiln#181)
Static inspection of client 27093864 (`12360f80…`, read as bytes, Capstone; no game run) and its reflected types/program
catalogs distinguishes `InteractionOfferRuntime.isOffered` (`+0x2d`) from whether a crafting menu can be drawn:
- `interaction_offer` (RVA `0x2acc70`) writes this byte and `ClientInteractionOffer`, but its program requires
  `PlayerInRange`. Its helper (`0x2a93a0`, store at `0x2a9403`) sets the byte. Thus this is proximity-scheduled prompt
  state, not proof that an otherwise loaded survivor has no workshop; it is not the requesting player's selection.
- The byte can also be cleared by the prompt's logic-graph condition (`0x2acd1e`), disabled state (`+0x2e`, clear at
  `0x2acdc2`), or `InteractionPause` (`0x2ad09e`). It does not encode a specific working/walking/sleeping NPC state.
  `npc_active_behavior` reads the offer, not writes it (program catalog). Those prompt states are not prerequisites
  of the direct crafting-screen path: that path reads the entity's `ClientCraftingInteraction`/workshop and the game
  must draw its menu (the entity-screen section above); opening it plays no interaction sequence and attaches no NPC.
  No unsafe crafting-menu state was identified from this byte; the server still decides each craft.
- The candidate test also checks this byte before its other rules (RVA `0x2a83be` compare, `0x2a83c2` JE), so removing
  only `decide()`'s second check would still refuse. `ui/EntityCheckOffered` pins that JE on every measured build
  (candidate `+0xa2`, with the same preceding null-offer check and following spark test). Its mid-hook block is 16
  bytes: JE, mov, call; no branch enters its interior. During Kiln's own crafting candidate call only, the hook clears
  ZF, making that one refusal branch fall through without writing any component. Every other candidate rule, the
  null-offer check, the press's locks and protection still run. The normal game's queries and non-crafting screen
  requests still require the byte. Host regression: `ec_crafting_remote`; byte/hook qualification:
  `test_crafting_offer_hook_skips_only_the_prompt_byte` in `ui_entity_check_sigdb_test.py`.

### 2. The press's lock check (C `0x2c5350`, S `0xb08a0`) **[dis]**
Same code on both exes (297 instructions). It runs only for an offered target (`InteractionOfferRuntime+0x2d`, `+0x166`)
and, when the entity has the InteractionLock template and a DynamicInteractionLock (`keen::ecs::DynamicInteractionLock`,
FNV `0x7cd057a3`: `destroy +0`, `itemUsed +1`) that is not destroyed:
- the required item (`+0x10`) while `itemUsed` is 0: locked when the presser's bag count (`InventoryItemCount`) is below
  the amount (`+0x16`). The game pays it on acceptance (`interaction_attempt`, `docs/re/locks.md` section 5); Kiln's open
  pays nothing, so the server refuses a lock whose item was never used (LOCKED);
- the buff lock (C `0x2a6430`, S `0xa3c70`, the presser's BuffContainer), the permission (`requiredPermission +0x14 ⊆
  PlayerPermissions`, C `0x3b8410`, S `0x163040`), the daytime lock (C `0x2a6500`, S `0xa3d40`, the Daytime singleton),
  the toggle lock (C `0x2a64d0`, S `0xa3d10`, ServerToggleState on and not extinguished; tested only when the entity has
a ServerToggleState, C `0x2c5644..0x2c564b`), the water lock (`+0x19`,
  DynamicIsInWaterCheck missing or byte 0 set). Each helper answers "unlocked" when its enable flag is 0 and is a leaf
  (or calls leaves) that reads its arguments only. Kiln calls them with the same arguments on the server tick.
`interaction_attempt` (C `0x2a7a10`, S `0xa4e80`) checks the same locks again on acceptance (S `0xa5024..0xa510e`) and
pays the item lock. The function cannot be called by Kiln itself: it writes the press's UI record (`+0x22b`) and builds
the sequence state (`+0x447`).

### 3. Which screen the press opens: the sequence's OpenHudScreen event **[dis]**
No code picks the screen. The press plays a sequence (C `0x2c54c1`: the offer's override `+0xc`, else default `+8`; when
unlocked with a lock whose item is not pending, the lock's `successfulAttempt +0xe0` through GuidToSeq, C `0x223400`,
S `0x40720`: FNV-1a over the 16 bytes), and the client's `actor_client_play` (C `0x2653b0`, client program) emits
`OpenHudScreenEvent` for each event of type `0x30f29e01` it plays (C `0x2657e0..0x2658bf`): the screen is the byte at the
event's payload `+0x60`. Layout (C `0xe8b680`/S `0x9327c0` the registry lookup, C `0xe8b790` the track, C `0x217680` the
event walk): sequence `+0x10` self-relative tracks (`+0x14` count, stride 0x48, flags `+0x41`); track `+0` self-relative
events (`+4` count, stride 12); event `+0` type, `+4` self-relative payload. Kiln's server decodes every track's events
the same way: the kind is confirmed only when the sequence has OpenHudScreen events and every one names that kind's
screen (22, 28, 12). A sequence longer than Kiln's walk (64 tracks, 4096 events a track) is refused as unreadable, never
judged on the part walked.

### 4. How a screen gets onto a client
The server never sends one: `OpenHudScreenEvent` is made and consumed on the client (`actor_client_play` out,
`player_ui` and `logic_graph_ui` in). So after the server's yes Kiln's client opens it through the v1 seam
(`player_ui+0x5f2`), then looks: chest = HUD 22, the target and both models in `play+0x3060/+0x3068` (stride 0x8f70);
factory = the chest check with HUD 28 and the row `play+0x2cc0` (only while the player stands in the station's base:
`play+0x83c`, checked before asking; a missing row leaves HUD 28 up empty, so Kiln calls the setter with 1, the game's own
back); altar = HUD 12, the target, `play+0x2c68` and `play+0x2cac`.

The yes opens only within 2 s of the question (`KILN_UI_ENTITY_SCREENS_YES_MS`), and only when the client's own view
agrees, read in the same player-UI update just before the seam writes (feature `ui.entity_screens.view`, review es2):
`ClientInteractionOffer.isOffered` (+8; reflection, 12 bytes, FNV `0x8598ad86`), the `InteractionLock` template's
`requiredPermission` (+0x14) against the local player's bits from PlayerPermissions (C `0x3b8410`, the function the
player-UI update itself calls for its player at C `0x2baa7c` with its BasicPlayerInfos slot `[rbp+0x158]`), and, for a
lock with `requiredItem` (+0x10), `ClientInteractionLock.itemUsed` (+0; 1 byte, FNV `0xf4158d17`). The program catalog
lists exactly these in `player_ui`'s reads (`ClientInteractionOffer`, `ClientInteractionLock` other_read,
`InteractionLock` other_tpl, `BasicPlayerInfos` sys_read). Missing data refuses.

### 5. What the game does when the lock or the permission changes while the screen is open **[dis]**
Nothing closes it. The player-UI update keeps the HUD's target while the entity exists: its target maintenance
(C `0x2baa81`) clears it only on HUD 1 or 0x30, a screen ClosesTarget names, or an entity that no longer Exists, with no
offer, lock or permission test. It rebuilds the target's inventory model every update (C `0x2bab0a..0x2babe5`) from the
entity's InventorySetup alone, handing the builder the player's current permission byte (PlayerPermissions at
C `0x2baa7c` into `[rbp+0x2d5f0]`, read at C `0x2babb4`; what the builder does with it was not traced). ChestWindow
(chest and factory) closes only without a model (a factory without its row stays up empty), the altar UI only without
its level and base bytes. The
server checks no item move afterwards (section above). A screen Kiln opened is the game's own HUD, so the same holds:
once open it behaves exactly as one the player opened himself.

### 6. Server 27054986 (`d6037fd6…`, 2026-12-01; 0.2.0-dev.32.4): the same check, re-derived **[dis]**
Static only, both server exes read as bytes (capstone, the program catalog reader), nothing run. S2 = 27054986's RVAs.
Qualified by `native/services/ui/tests/ui_entity_check_sigdb_test.py --server <either server exe>`; the service takes
each build's own measured values (`ui_entity_check.cpp` `kBuilds`), never another build's.
- **The query update** (S2 `0xa9130`, 0xbb6 bytes) is other code with the same job. Its frame moved: the iterator block
  is at `[rbp-0x20]` (was `-0x60`; the same 0x160 bytes, so every block field is 0x40 higher, BasicPlayerInfos
  `[block+0xd8]` = `[rbp+0xb8]`), the iterated player's id at `[rbp+0xf98]` (was `0xf90`, which now receives the id of
  the player's nearby-component query, below), the permission byte still at `[rbp+0xf88]`. Sigdb captures the block
  (`ui/entity_check.block`, the raw disp8 of `lea rdx,[rbp+block]`, three captures: both iterator calls and the
  candidate call) and the player slot. New before the hook: a per-player test (S2 `0x3c5d0` on `[block+0x10]` with
  0x32); failing it, or with `[block+0x38]` set (a test 26430253 makes there too, also skipping the hook), the player
  goes to S2 `0xa3a70` and the next player; a skipped player never reaches the hook, so Kiln's check for him ends
  NOT_CONFIRMED after its wait. New after the hook: the player's nearby-component query over a box around the
  player's position (`[rbp-0x80]`, position ± a constant), created when the id where `[block+0x70]` points is 0 (S2
  `0x5ff820`, its id out through `[rbp+0xf90]` and stored there), else updated (S2 `0x5ffe50`; a failed update only
  logs "[updateNearbyComponentQuery] Couldn't update query." through GameLog S2 `0x579410`); both branches rejoin
  before the entity search, so it gates no rule (the box is geometry, which Kiln's call skips anyway); the two
  candidate calls (S2 `0xa9823`, `0xa9a23`, gated as on 26430253) pass the block `[rbp-0x20]` and the byte
  `[rbp+0xf88]`. The hook: update `+0x1bd`
  (S2 `0xa92ed`), right after PlayerPermissions, the same three `movups` (xmm13, 14, 15), 14 position-independent bytes,
  no branch into them, no jump table; sigdb `find[1]` of `ui/EntityCheckQueryHook` and `ui/EntityCheckCandidateCall`.
- **The candidate test** (S2 `0xa46e0`, 0x9c3 bytes): instruction for instruction 26430253's up to the rules' join
  `+0x4a4` (normalised; their callees too, four calls deep, but for CurrentEntityId's world offset 0x830 → 0x838), the
  refusal exit (`+0x96a`, out = {6, 0, 0, 0}) and the epilogue. At the join 27054986 first calls S2 `0xa40e0` with the
  block's world, `[block+0x128]`, `[block+0x148]` and the entity: it follows a component's parent entity while that one
  exists (GetComponent and an existence test, recursively, writing only its own frame) and returns the root; the root's
  id goes only into the range and view test's entity argument (r9d; on 26430253 the entity itself). Nothing between the
  join and that test branches. So the geometry starts at the join itself: Kiln's geometry hook moves there (S2
  `0xa4b84`, `mov r8 / mov r9d / mov rdx`, 19 position-independent bytes, no branch into them; `find[1]` of
  `ui/EntityCheckGeometry`). Every rule's refusal still jumps to the refusal exit before it, every passing path reaches
  it, xmm7..10 are saved only after it (`+0x523`), the arguments Kiln does not supply are read only after it.
- **The press's lock check** (S2 `0xb2250`): the same 297 instructions, only the press's program slots differ: its
  sys_read list gained PlayerBasesSystemClient and PlayerBasesSystemServer before the Daytime singleton, so the daytime
  lock gets `[rsi+0x418]` (was `0x408`); BuffContainer `[rsi+0x18]` and BasicPlayerInfos `[rsi+0x3c8]` stay
  (`ui/EntityCheckLockRules` wildcards that one slot). Its other_read/other_tpl lists swapped PickupItem for
  DynamicRuntimePickupItem/RuntimePickupItem, which no lock rule reads.
- **Unchanged:** every helper Kiln calls (buff, toggle and daytime locks S2 `0xa55f0`, `0xa5690`, `0xa56c0`;
  PlayerPermissions `0x166280`; GuidToSeq `0x41550`; the sequence lookup `0x943ab0`), the event walk (`0x35450`),
  `interaction_query_new`'s access lists, and the reflection of every type the check reads (InteractionOfferRuntime,
  InteractionLock, DynamicInteractionLock, BuffContainer, ServerToggleState, DynamicIsInWaterCheck,
  ClientInteractionOffer, OpenHudScreenEvent, HudScreenType; a type dump of both exes).

### 7. Client 27054636 (`9dc2f50d…`, 2026-12-01; 0.2.0-dev.32.6): server 27054986's code, hosting **[dis]**
Static only, both exes read as bytes, nothing run. C2 = 27054636's RVAs. The client's server-world copy of the check is
server 27054986's code instruction for instruction, relocations aside: the query update (C2 `0x2ad020`, 609
instructions, 0xbb6 bytes), the candidate test (C2 `0x2a81f0`, 578 instructions; its callees four calls deep: 112 of 116
the same, the other 4 differ only in jump-table displacements or sit under GameLog's formatting, below the geometry or
the collider test's log path), the press's lock check (C2 `0x2c8120`, 297 instructions, its slots as on 27054986:
Daytime `[rsi+0x418]`), the event walk (C2 `0x219af0`) and the track (C2 `0xeab160`). So client 27054636 resolves
server.d's `find[1]` strategies with 27054986's values (player `rbp+0xf98`, block `rbp-0x20`; hook C2 `0x2ad1dd`, geometry
at the join C2 `0x2a8694`, refusal exit C2 `0x2a8b5a`); actor_client_play's OpenHudScreen case (C2 `0x267bb0`) keeps
type `0x30f29e01` and the screen at payload `+0x60`; OpenHudScreenEvent, HudScreenType (22, 28, 12), InteractionOfferRuntime
and InteractionLock reflect as on 26430625. sigport's automatic client port had written client.d strategies for the hook,
the candidate call and the geometry; its geometry one matched 0x24 bytes past the rules' join (after 27054986's root call,
inside the geometry) and disagreed with the join: those overrides are gone, the base's per-build strategies serve both
clients. Since 0.2.0-dev.32.6 the measured builds are data (the qualification's `builds`, each with its values) checked by
`sigdb::qualified`, no longer a table compiled into kiln-core.

### 8. The client's side on client 27054636 (0.2.0-dev.32.6) **[dis]**
Static, both client exes read as bytes. kiln.ui.entityscreens' anchors are the same logic at other addresses (C2):
the player-UI update `0x2bb1f0` (merge `+0x5f5`: `mov rdx,[rbp+0x1a8]; lea rcx,[rsi+0x1e60]`, two 7-byte
position-independent instructions, one jump to it, from `+0x515`, none into it, rsi the play data since `+0x158`); the
play data moved only `entity` (`+0x18` -> `+0x20`) and the player's base byte (`+0x83c` -> `+0x844`) and the altar
level (`+0x2cac` -> `+0x2cb0`), all captured; target `+0x2c50`, workshop `+0x2e48`, HUD `+0x1cd8`, the models
(`+0x3060`, count `+0x3068`, stride `0x8f70`) and the row `+0x2cc0` stay. The HUD screen setter (`0x1250be0`) first
sends screens 29..37 and 48 through a new test (`[play+0xc] == [play+0x10]`, else no change); 1, 12, 22, 25, 27 and 28,
the ones Kiln asks for, go straight to the old body. The NPC crafting case tests the workshop with a `cmp` and reads it
again for the menu; the target maintenance clears on one path (`xor ebx,ebx`), ClosesTarget is the same byte map
(29, 31, 32, 33, 36, 37). ChestWindow (`0xba7ca0`) restores r15 on its missing-row exit (`0xba996d`) before the
epilogue: still a plain return, no `toggleHudScreen`. The altar UI's gate is the same. `player_ui` no longer reads
`ClientInteractionLock` (the type is gone from the reflection; it reads `DynamicInteractionLock`): the client view keeps
the offer and the permission, and refuses a lock that needs an item without looking (`ui.entity_screens.view_item`
names only 26430625). sigport's port lost the setter, the NPC case, the chest models and the factory row; every anchor
now has one strategy per code shape (26430625 `find[0]`, 27054636 `find[1]`), and the builds with their values are the
features' qualification (data), as for the server's check. Qualified by `ui_entity_screens_sigdb_test.py` and
`ui_entity_screens_v2_sigdb_test.py` with either client exe.

### Open (needs a real game)
That the knowledge evaluation and the collider layer test, called from the query's update for one more entity, behave
as for the game's own candidates (static: same function, same block); round-trip time and the state changing between
the server's yes and the client's open (one step plus the network, at most 2 s); the client's view agreeing with the
server's yes in practice (replication lag); every rule above against data. Server 27054986 at runtime (section 6 is
static only).

## Entity screens: why the NPC crafting screen needs the NPC window (kiln#179; clients 26430625, 27054636, 27063612; 0.2.0-dev.32.11)

This section uses static evidence only. The exes were read as bytes with Capstone; nothing was run. RVAs below are
client 26430625, then 27054636 / 27063612. `native/services/ui/tests/ui_entity_screens_npc_sigdb_test.py` checks the
anchors and facts on all three builds. Full evidence: `out/npc-craft-179/ROOT-CAUSE.md`.

**The report.** `Ui.OpenEntityScreen(NpcCrafting)` set HUD 27 with the Carpenter as target and his workshop
(`bddd74e6`). The camera moved to his pose, but the game drew no crafting menu. Kiln.Ui's `GameScreen.Crafting` stayed
null, so kiln.ui's hook on `CraftingMenu` never ran. Kiln still answered `Opened`. After talking to the NPC normally,
the HUD went from 26 to 27 and the menu appeared in the first frame.

- **The dispatcher draws 27 only for mode 2.** The HUD dispatcher `(type, mode)` is at `0xbe87d0` / `0xbf2f60` /
  `0xbf2f00`. Its head (`+0x8e`, `+0x8d`) always draws types 18, 19, 20, 25 and 46. It also draws 3, plus 4..10 and 44
  through a byte map (`0xd65cb0` / `0xd7ebc0` / `0xd7ea70`). Types 27 and 46 are drawn only when `mode == 2`. Anything
  else returns 0 before the switch, so neither `NpcCase` nor `CraftingMenu` runs.
- **Only the NPC window uses mode 2.**
  - PlayStateUi (`0xc603d0` / `0xc706e0` / `0xc70570`) calls the dispatcher every frame with `(hud, 3)` at `+0xdef`.
    That draws 25 but never 27.
  - The NPC window (`0xc48d70` / `0xc565e0` / `0xc56570`) is the dispatcher's only mode-2 caller, at `+0xd4c` /
    `+0xd66`.
  - PlayStateUi calls the NPC window every frame (`+0xb22`), after the HUD tracker (`+0x333` / `+0x330`).
- **The NPC window draws 27 only after 26.** At `+0x57`, the window loads `play.hud`. `rcx` already points to
  `GameUiData+0x31a40` (`+0x31f90` on the newer builds), the UI's record of the previous HUD screen. The window's draw
  flag is `hud == 26 || (hud == 27 && [rcx] == 26)`. If the flag is 0, the code at `+0xc18` / `+0xc3a` marks the dialog
  state and jumps to the function's end. The window, dispatcher call and close never run, so HUD 27 stays up with
  nothing drawn. The window's later close code (`[r13+0x14]` gives 26 or 1) runs only for 46. The dispatcher returns 1
  for a 27 it drew.
- **The HUD tracker writes the record only when the HUD changes.** The tracker is `0xb34ce0` (`0xb3b630` /
  `0xb3b5d0`). Its base is `GameUiData+0x10`. When `play.hud` differs from its last-seen byte
  (`base+0x31a2a` / `+0x31f7a`), it records the time. Then it stores the HUD as last-seen and the old last-seen as
  previous (`base+0x31a30` / `+0x31f80`). That previous byte is the one the window reads. The game's 26-to-27 path
  leaves 26 there while 27 stays up. Kiln's 1-to-27 path left 1. The camera code (`0xd45420`, `0xd4aa00`) and the
  transfer screen read the same record when the HUD leaves 27 or 46.
- **Station crafting is not affected.** PlayStateUi's mode-3 call draws 25. `StationCase` then calls the same
  `CraftingMenu({1, workshop})`.
- **The crafting sub-mode is not the cause.** The qword at `GameUiData+0x31e90` has four cases. Case 0 is the
  station's menu, case 1 is `0xc0e380`, case 2 is the player's own menu, and case 3 is `0xb507e0`. On 27054636 and
  27063612 it is at `GameUiData+0x32408` and has a fifth case (4: `0xcd3130` / `0xcd2fc0`). It is one value
  for the whole game, read the same way by both paths.

**What Kiln does (0.2.0-dev.32.11).**

1. **The NPC window gate.** The sigdb feature `ui.entity_screens.npc` covers this path: `ui/EntityNpcWindow`, `Gate`,
   `Skip`, `Draw`, `ModeGate` and `Tracker`. It captures `play.hud`, the gate's 27 and 26, and both record offsets.
   It also requires the window's dispatcher call to be `ui/EntityScreenDispatch`. Kiln adds a mid hook at the gate
   (`+0x57`). The first instruction there is an 8-byte position-independent `movzx`, and the stores after it are also
   position-independent. The only branch to the site is the null-state jump, which lands on its first byte.

   The window's first run after Kiln asks for an NPC screen decides. If the play data in `r15` shows 27 with that
   target in the same world, the hook writes the gate's 26 into `[rcx]` once. Either way that request's mark is spent,
   so a later HUD 27 about the NPC that Kiln did not ask for is never marked. The game's window then follows its own 27
   path. The tracker sees no further change, so the record stays 26 while the screen is up.
2. **The crafting-model check.** Both crafting kinds answer `OPENED` only when kiln.ui's screen shows the crafting-menu
   builder running for that HUD and the entity's workshop, in a UI frame after the ask. Otherwise the result is
   `NO_CRAFTING_MENU` (18), and Kiln puts the HUD back with the setter and InGame, unless that screen about the entity
   was already up before the ask. Kiln.ui reports the menu for 3 UI frames after its builder last ran. If it still
   showed that workshop's menu at the ask, only a frame at least 3 frames after the ask counts (review-npc-craft-179).

**Not seen in a game:** the drawn NPC menu after Kiln's change to the record, Esc closing it, and the camera after the
put-back.

## The Flame Altar's pages: stat blocks and menu entries (clients 26430625, 27054636, 27063612, 27093864; 0.2.0-dev.32.15) **[dis]**

Read for `Ui.GameScreenRows` (EMBER #14b; `docs/kiln/services/game-screen-rows.md`, sigdb `sigdb/symbols/client.d/ui-screen-rows.json`).
Static only: nothing of it has been seen in a running game.

- One function draws the altar's pages, HUD screens 11..17 (`ui/EntityAltarUi`, 11,984 bytes; client 27093864 `0xbcf420`).
  It switches on the HUD screen it is drawing; the main page is `FlameAltar` (12), the upgrade page `AltarUpgrade` (13).
- **Stat list.** A horizontal container (`rbp + value_list`: 272, 320 on 26430625) holding one block per stat, the same code for
  both pages. A block is `UiChildFrame(&frame, 0)` (`rbp + value_frame` 1072), the frame node's width setter
  (`[rbp + value_node]` 1080, the width a float constant `ui/screen_rows.*.value_width`), the stat row `ValueRow(label, value,
  next)` (27093864 `0xb4f1a0`) and `UiFrameEnd`. The row draws `next` after the game's upgrade arrow only when it is not empty.
  The main page's blocks are the flame level and the Shroud time; the blocks have no tooltip.
- **Menu entries.** Each page then draws its entries with the game's menu entry `ui/SystemMenuEntry(text, 1, 0)`, which returns
  true in the frame it is activated (Kiln's chest buttons use the same call). The main page's and the upgrade page's entries
  are separate code, so each has its own `actions.before`/`actions.after` site. sigdb defines AltarUpgrade's after site only
  (owner's decision for 0.2.0-dev.32.15): a row before the Upgrade button that goes moves the button into its place for a
  frame, and a press in that frame would spend materials.
- Sites (27093864): values `0xbd0087` / `0xbd04f3`; FlameAltar actions `0xbd1316` / `0xbd16f3`; AltarUpgrade actions
  `0xbd0a79` / `0xbd0b2b`. Each is a safe mid-hook site on all four clients (whole, position-independent first 5 bytes; no branch
  lands inside: `native/services/ui/tests/ui_screen_rows_sigdb_test.py`).

## Entity screens v4: the altar's pages as kinds, crafting kinds checked by the server (clients 26430625, 27054636, 27063612, 27093864; 0.2.0-dev.32.17) **[dis]**

Read for `Ui.OpenEntityScreen`'s page kinds and the server's check of the crafting kinds (EMBER #14d follow-ups;
`docs/kiln/ui.md`, sigdb `ui.entity_screens.altar_pages` in `sigdb/symbols/client.d/ui-entity-screens.json`,
`native/services/ui/tests/ui_entity_screens_v2_sigdb_test.py`). Static only.

- **The altar UI's gate** (`ui/EntityAltarUi`, its start; 26430625 `0xbc3fb3`, 27054636 `0xbcef60`, 27063612 `0xbcef00`,
  27093864 `0xbcf460`): `cmp cl,0Ch; je` (FlameAltar), then `lea eax,[rcx-0Dh]; cmp al,4; jbe` (13..17), then
  `cmp cl,0Bh; jne` (out). Any HUD screen in 13..17 with the altar's target is drawn by the same function, behind the
  same data gate as 12 (`play+base` and `play+level` nonzero, else `toggleHudScreen(1)`), so a page opens and is looked
  at exactly as the altar (`ui/EntityAltarPages` captures `-13` as the unsigned disp8 `0xF3` and the span 4).
- **The pages' names** (the reflection's `keen::HudScreenType`, every type dump of the seven builds): `AltarUpgrade` 13,
  `FlameUpgrade` 14, `AltarDeactivate` 15, `AltarReskill` 16, `AltarItemPickup` 17. Kiln reads them by name (kiln.types)
  and opens a page only when its value passes the gate's own test on the running build.
- **The setter** (`ui/EntityScreenSetter`) makes any screen of 2 or more current, and the update's target clear spares
  12..17 (the target stays while a page shows), so a page can be selected directly from the HUD, as Kiln does for 12.
- **What each page uses** (section "Entity screens v2" 1.4): 13 and 14 the altar's and the Flame's upgrade recipes
  (`play+level`, the world flame level), 15 `play.target`, 16 the respec item and cost, 17 not traced. Their actions
  are the server's (section 2.3 of the r14d2 research: CraftRecipeEvent with CanExtendBase, the base action, the skill
  reset).
- **Not seen in a game:** a page opened directly (not from 12), and the altar UI's dialog record (`play+0x463de0`: an
  altar dialog pending for the target is drawn first).
- **The server's check for crafting kinds** (`kiln.ui.entitycheck`): the offer, the lock and the game's target
  selection, as for a chest; the sequence's OpenHudScreen test is skipped (an NPC's press opens its dialog, 26, and a
  station's sequence is not needed: the client sees the crafting menu drawn itself, kiln#179). A page is checked as the
  altar (its press opens 12).

## Entity screen navigation: the crafting screens' top bar (kiln#181; clients 26430625, 27054636, 27063612, 27093864; 0.2.0-dev.32.16)

This section uses static evidence only. The exes were read as bytes with Capstone; nothing was run. RVAs below are
client 26430625, then 27054636 / 27063612 / 27093864 where they are given. `native/services/ui/tests/ui_entity_screens_nav_sigdb_test.py`
checks the anchors and facts on all four clients and that no server (26430253, 27054986, 27094742) has the code. The
names and values are `sigdb/symbols/client.d/ui-entity-nav.json` (feature `ui.entity_screens.nav`).

- **The provider.** Each UI frame the screen header (`0xbea4c0`, its call at `+0x33b`: `0xbea7fb` /
  `0xbf500b` / `0xbf4fab` / `0xbf551b`) builds a list on its stack (`rbp+0x1c0`: data `+0`, count `+8`, capacity
  `+0x10`, a grow callback `+0x18`, an allocator `+0x20` left 0; inline room for 10 entries at `+0x28`, count 0) and
  calls the bar's provider
  `u64* Tabs(u8 hud, List* out)` (`0xd24f50` / `0xd3d270` / `0xd3d120` / `0xd3d770`). The header is the provider's
  only caller. A null result frees the list and draws no bar.
- **The provider's cases.** A switch on the HUD screen. NPC crafting (27, the case at `+0x950`) pushes 4 entries on
  26430625 and 5 since 27054636: the NPC's name (from the play data's workshop) | Item Upgrades | Manual Crafting |
  Backpack | Skills. Station crafting (25, `+0x75e`) pushes 3. It returns the screen's tab selection, a u64 in the UI's
  data (`GameUiData+0x31e90` for 27 on 26430625: 0 is the crafting menu), or 0 without the UI's data.
- **The push.** `bool Push(List* list, const Entry* e)` (`0xd6c0c0` / `0xd85160` / `0xd85050` / `0xd856e0`): when the
  count reaches the capacity (`lea r8, [rcx+0x10]`, captured as `ui/entity_nav.capacity`), it calls the grow callback
  (`0xb2ee50` on 26430625: double the capacity, then the list's reallocation `0xd83e10`). The header's list has no
  allocator, so past its inline room of 10 that reallocation stops the game (`"No allocator set in BaseDynamicArray"`,
  then a deliberate fault and an endless loop, `0x8a0d90`): the header's list never grows. Otherwise it copies the
  64-byte entry (`index << 6`) and counts it. Its only callers are the provider's two push loops
  (`+0xadf` NPC, `+0x927` station).
- **An entry** (64 bytes): `+0` hidden (the tab button draws nothing and steps the focus), `+4` a frame-id part,
  `+0x18` the label, the game's string view {UTF-8 bytes, length, FNV-1a 64 hash at `+0x28`}, `+0x30` selected (the
  tab drawn as the current one), `+0x38` / `+0x39` a notification mark and its kind, `+0x3a` a badge. The rest is the
  game's look. The tab button (`0xce3270` / `0xcfbfe0` / `0xcfbe70` / `0xcfc4c0`) reads each of these fields; its frame
  id is the label's hash plus `+4`, so two entries with the same text would share one.
- **The selection.** After the loop that draws each entry (`+0x455`), the header hands the provider's result to its
  navigation scope as the selection (`params+0x10`). Q/E, LB/RB and the mouse read and write the u64 there, clamped to
  the list, and the screen's content follows it the next frame.

**What Kiln does (0.2.0-dev.32.16).** kiln.ui.entityscreens v3 links the provider raw (`ui.entity_screens/NavTabs`,
`native/core/src/services/ui_native_entity_nav.cpp`). While a mod's session owns the screen shown (its HUD screen and
entity, seen at ui.entity_screens' merge point) and the game's provider built a bar for that HUD screen, Kiln runs
after the game's provider. It takes the game's first entry as the look, empties the list (count 0), and pushes the
session's entries with the game's push: each a copy of the look, shown, with Kiln's interned label and hash, the
session's selection marked, and no markers. A session has at most `KILN_UI_ENTITY_NAV_MAX` (10) entries, and Kiln
reads the list's capacity and never pushes past it (a list with less room than the session's entries keeps the game's
bar and turns the override off), so the game's push never calls its grow path. It puts the screen's own selection back on 0 when it is elsewhere and
returns a u64 of Kiln's instead of the screen's, so the game's navigation moves the mod's entries and the screen keeps
its crafting menu. Anything else returns the game's answer as it is. Nothing is restored by hand: the provider rebuilds
the bar every frame. A fault of the push or a write turns the feature off for the session. At the merge point Kiln reads
the session's screen twice: first as the game left the play data, then after the open path's own work. A close seen
the first time (the HUD or the target changed: the player's back, another interaction, the game's own close) ends the
session before the open path could ask for one of its switches. Its switches not asked yet are dropped (0.2.0-dev.32.17,
kiln#181; before, a switch asked there put its screen back over the player's back).

**Not seen in a game:** the entries' look, the game's input moving Kiln's selection, the screen's content the frame the
session takes over a tab other than the crafting menu, and the NPC screen's hints.

## Native Backpack grid scrolling and >128-slot inventory vectors (kiln#206; client 27093864)

Reverse-engineered and prototype-verified on Steam Windows client `27093864` (`12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33`)
by sdfox945, with static verification of every vector resize, free, layout and scroll-parameter path on `27093864` **[dis]**.
Definitions live in `sigdb/symbols/client.d/backpack-scroll.json` (feature `ui.backpack_scroll`).

- **Inventory model and filtered vector (inline cap 128).** Each UI frame `player_ui` tears down its previous local
  inventory models (`0x2bd7d0`: resizes `+0x6b40`, `+0x2d8` and `+0x08` to 0 through `0x2b5ff0` / `0x2b6910`), constructs
  a fresh model (`ui/BackpackModelCtor` `0x2b14a0`), and fills it at `ui/BackpackLocalModelFill` (`0x2bd91e` →
  `ui/BackpackModelFill` `0x2b2a00`). Both generic slot indices (`+0x08`, `uint32_t`) and item views (`+0x2d8`, `0x48` B)
  use the game's `0x28`-byte inline small-vector header `{data +0, count +8, cap +0x10, grow +0x18, allocator +0x20}`
  followed by inline storage at `+0x28`, initialized with `cap = 128`, `allocator = 0`. In the Backpack tab builder,
  `ui/BackpackCollectSlots` (`0xb585dc` → `ui/BackpackSlotCollector` `0xd34300`) filters the model's generic indices into
  a third 128-item stack vector (`[rbp+0x750]`) which both the early-out (`0xb58787` → `ui/BackpackFreeCall` `0x8a2a80`)
  and normal epilogue (`0xb59086` → `ui/BackpackViewsResize` `0x2b5ff0(0, 0)`) free when `cap > 128`.
- **Tagged allocator ABI.** `ui/BackpackViewsResize` (`0x2b5ff0`) checks `allocator & 1` (`ui/bp.alloc_tag`), masks off
  the tag bit, aligns to `0x10`, and invokes `ui/BackpackAllocCall` (`0x88cf80`, vtable `+0x08`) for fallible grows
  (`views` and `BackpackSlotCollector` pass `r8b = 1`) and `ui/BackpackFreeCall` (`0x8a2a80`, vtable `+0x10`) when freeing
  heap buffers with `old_cap > 128`. Because `views` grows first with `r8b = 1` inside `BackpackModelFill` (`0x2b2ef0`)
  before `indices` pushes (`0x2b2f69`), capping allocations at 512 × `0x48` B stops overflow cleanly on the fallible path.
- **Backpack grid draw vs action bars.** Inside the Backpack builder's group loop, `ui/BackpackGridDrawCall` (`0xb58c33`)
  prepares registers and calls `ui/BackpackGridDraw` (`0xc043d0`, 14 bytes to `ui/BackpackGridAfterDraw` `0xb58c41`), while
  the action-bar draw runs later at `0xb58ddd`. `BackpackGridDraw` reads `group+0x08` (action-bar kinds `5` and `6`),
  `group+0x18` (slot count) and `group+0x42` (columns, `8`). `rbp+0x48` and `rbp+0x238` hold the root and grid container
  layout nodes; `ui/BackpackNodeFixedHeight` (`0x11fda30`) fixes a node's height while clearing its relative height.
- **Scroll parameter flags.** `ui/ScrollLayoutBegin` (`0xa44b30`) copies the parameter block to `layout+0x58`;
  `ui/ScrollLayoutEnd` (`0xa46c70`) reads `useGlobalFocus` at `+0x8a` (`+0x32`, matching `InfoScroller`), `consumeInput`
  at `+0x8c` (`+0x34`) and `enableContentDrag` at `+0x88` (`+0x30`). Clearing `enableContentDrag` and `consumeInput`
  keeps native slot drag-and-drop with the game while preserving wheel, scrollbar thumb and controller focus-follow.
- **Dual-pane mouse wheel (`ui/ScrollInputEval`, kiln#206 follow-up).** Both panes of a chest-style transfer screen call
  `ScrollLayoutSetSpeed(layout, ScrollLayoutSpeed(layout))` (`layout+0x468 = 1`), so `ScrollLayoutEnd` skips its own wheel
  query and only integrates the axis `ScrollLayoutSpeed` (`0xd677c0`) returns from `ScrollInputEval(outer_node, params,
  is_vertical)` (`0xd66b90`; `0xd66e10` on `27234833`). `params` is `ScrollLayoutSpeed`'s own stack copy of the
  `0x104`-byte block (`0xa51e70`); `ScrollInputEval` reads only `+0x32` (useGlobalFocus), `+0x36` and `+0x40` (hot-key
  mask) and never passes the pointer on. useGlobalFocus `!= 0` hit-tests the fullscreen layer root with flags `0x10`
  (no hover), `== 0` the pane's `outer_node` with `0x1c`. Mask bit 0 (wheel, only when `ui/ScrollGamepadActive`
  `UiApp+0x10 → +1` is 0) adds `0x380` to the flags of every later block; `0x80` drops keyboard bindings (type 1).
  Bits `0x18` push the target id into the 4-entry multi-scroller list (`cmp dl,4` → exit 42), then with no gamepad
  re-query the same two actions with `| 0x400` (stricter than the wheel block): masking them in mouse mode drops no
  keyboard input. **Frame order (all four 27054636..27234833 builds):** `EntityChestWindow` (`0xba81b0`) calls
  `ChestBackpackPane` (`0xb59a60`, where Kiln wraps the grid and sets `chest_wrapped_frame` before its own
  `ScrollLayoutSpeed`) before the right pane in each of its three modes (`0xba913e` → storage `0xce7ce0` at `0xba9184`;
  `0xba8aba` → `0xbc40d0`; `0xba8e44` → `0xb80980`), and the storage pane runs `ui/ChestStorageScrollSize` (`0xce8465`,
  `storage_capped_frame`) right before its `ScrollLayoutSpeed` (`0xce846c`), so both per-frame flags are set before the
  first pane they isolate evaluates. **[dis]**
- **What is verified.** Static disassembly, sigdb resolution and probe-isolation tests on client `27093864`; host tests
  under ASan/UBSan (`backpack_scroll_test.cpp`, `backpack_scroll_host_test.cpp`). Live Windows + dedicated-server tests
  were run by sdfox945 on the prototype patch (+128 Large Backpack = 152 grid cells / 19 rows, 168 generic indices, 192
  views; mouse/controller scrolling and hotbar round-trip); the refactored upstream Kiln module (`backpack_scroll.cpp`)
  has not yet been run inside a live game client.

### Expanded transfer windows: slot widgets and the right stick (kiln#258; client 27234833, also 27093864)

Reported and bisected by sdfox945: with a 152-slot backpack and a 128-slot storage chest the split dialog's buttons and the
backpack's lower cells ignored clicks (hover and the slider still worked; 136 and 144 slots worked); taking the growth off
`ui/BackpackChestCollectSlots` alone (the pane then holds 128 cells) brought the clicks back, `ui/EntityChestStorageCollectSlots`
alone did not, and neither did the scroll wrapper or the input hooks. The game copes with so many slot widgets in one
window up to a limit between 272 and 280 of them (both panes and the dialog); which of its tables runs out is not proven
(the likely one: "The widget limit" below).
sdfox945's prototype (revision 7) drew the backpack cells outside the viewport as ItemSlot's sized placeholders, and a
joined run then split from slot 152 and moved stacks in both panes. **[dis] [rt: prototype]**
- **The cell loop.** `BackpackGridDraw` (`0xc04650`; `0xc043d0` on 27093864) draws a grid through `ItemSlot`
  (`0xc0faf0`) once per cell: the loop head (`0xc04880`) takes `r14` = the item view of cell `r12` (`[rdi+0x10] +
  r12*0x48`, `{link u32, slot u8 at +4}`) and `rsi` = the pane context; each cell zeroes its stack-local descriptor at
  `rbp-0x50`, sets its draw byte `[rbp-0x38]` (`+0x18`) to 1 (`0xc049c0`), its cell size at `+0x74`, and calls
  `ItemSlot(rcx rbp+0xa8, rdx descriptor, r8 rbp+0xc8, r9 = rsi)` at `0xc04bbf` (`ui/BackpackGridItemSlotCall`; `0xc0493f`
  on 27093864). Only two callers: the Backpack tab (`0xb58eac`) and `GridContainerDraw` (`0xc053f0`, which passes its
  first argument's first word as the context), and `GridContainerDraw` serves both panes of a transfer window:
  `ChestBackpackPane` (`0xb59cd0`, called with `rcx = rsi` of `EntityChestWindow`, kept in r12, `0xb5a0ee`) and the storage
  pane (`0xce7f60`, same `rcx`, `0xce8711`). So both panes share one context.
- **The selected slot.** `ItemSlot` writes the focused cell's `{link, slot}` (8 bytes) into the context at `+0xc94`
  (`0xc10754`; `EntityChestWindow` sets it per mode at `0xba8a54`, `0xba954b`), and the cell loop compares every cell
  with it (`+0xc94` link, `+0xc98` slot): it is the selection of whichever pane has it.
- **The placeholder.** `ItemSlot` keeps the descriptor in `r15` (`0xc0fb12`); with the draw byte clear (`0xc0fc2d`) it
  only gives its frame the descriptor's cell size (`0x11fdf90`), ends it (`UiFrameEnd` `0xa46e00`) and returns a result
  that is neither hovered nor focused, skipping the item, its input and its tooltip. The cell keeps its place in the grid.
- **Kiln (`ui.backpack_chest_viewport`, `backpack_scroll.cpp`).** A checked tap on the ItemSlot call, only inside Kiln's
  wrapped chest backpack grid past 128 slots, clears the draw byte of a cell whose row is outside the scroll viewport and
  its one-row margins (the view's offset as the frame begins; the margins cover a row the view may show on the next
  frame), unless it is the selected cell. In mouse mode that pane's scroll view uses local focus (sdfox945: with global
  focus its offset went back when the pointer came back from the chest). The descriptor, draw byte, per-cell reset and
  focus fields are sigdb captures checked against each other (`resolve_viewport_layout`).
- **The right stick.** In `ScrollInputEval` (`0xd66e10`) the hot-key bits `0x18` (the scroll keys Kiln's view adds, as
  the game's lists do: `ui/list.hot_keys`) push the view into the screen's multi-scroller record at `UiContext+0x33228`
  when there is one, and only the record's target (`+0x10`, first registered by default, switched with actions 0x10 and
  0x11, `0xda8450`) takes the stick; without a record every view with the bits takes it. `GameUiFrame` clears the record
  each frame (`0xbdc94c`) and the chest screen's path (`0xc71b83` → `EntityChestWindow`) pushes none, so both the backpack
  view and the storage pane scrolled with the stick wherever the selector was. Kiln (gamepad mode, while its backpack view
  is on the window) gives the stick bits only to the pane with the selector: a backpack cell was the selected slot in the
  last frame (the backpack view evaluates before its cells are drawn) → the storage pane's evaluation (`ui/ChestStorageScrollSize`
  names its outer node) gets a copy without them; otherwise the backpack view's does. The game's own blocks are never
  changed. In the trader and crafting modes Kiln does not know the right pane's outer node (only the storage pane has
  `ui/ChestStorageScrollSize`), so there the backpack view loses the stick while the selector is elsewhere and the right
  pane keeps it as before. Pinned by `backpack_scroll_sigdb_test.py` on both clients and `backpack_scroll_host_test.cpp`; Kiln's build not
  run in a game yet.
- **The widget limit (likely cause; review of kiln#258, static only) [dis] [inferred].** The UI system keeps a per-widget
  button-state hash map at `+0x7158` (one `0x1f0`-byte record per widget id, up to 8 per-mouse-button press records,
  count at `+0x1e8`). It is created with room for 256 entries and growth off (`0x11d18b3`: `0x11cb1d0(map, alloc, 0x100,
  0)`; `0x11d1383` → `0x11caca0` on 27093864): 512 slots, "max entries" `+0x50` = 256, and its allocator word `+0` left
  null. The find-or-insert (`0x11f1bc8`: `cmp [map+0x54], [map+0x50]; jae` → grow `0x12066a0`) fails at `0x12066bd`
  with no allocator, so the lookup `0x11de270` returns null (`0x11de2b0`/`0x11de2b9`) and the click query `0x11e6090`
  returns 0 (`0x11e60e7` → `0x11e66db`), silently. Hover does not use the map (`0x11e84d0` compares the hit-tested hover
  id with the widget's id), so hover and tooltips keep working while clicks are lost, and entries already in the map keep
  working (a per-frame sweep `0x1208630` drops only widgets that are gone): the split dialog's buttons and the cells
  drawn last lose their clicks, as reported. Every full ItemSlot in a grid of mode 1 (both panes) queries buttons 1 and 2
  on its own id (`0xc10220`, `0xc1023e` → `0x11e6090` → `0x11de270`); the placeholder path returns at `0xc0fc2d` before
  them. Siblings built in the same block, also fixed: `+0x7100` (256, `0xc88`-byte records) and `+0x71b0` (128, the press
  map of `0x11e5c40`). **Open:** one entry per full cell would fill 256 before 272 cells, yet 144 + 128 worked, so the
  count per frame is not one per cell (the storage pane may register only part of its cells, or the queries insert only
  in some states); not measured at run time. A cause fix would raise `+0x50` (for example to 448, below the 512 slots:
  the probe loop walks the whole table, nothing moves) or give the map its own allocator (`+0x20` → `+0`, so the game's
  4x rehash `0x12035e0`/`0x11f4b00` runs; records held across an insert would then move). Neither is done: both are game
  writes on a hypothesis whose count does not match, with no client run to prove them; the placeholders have sdfox945's
  joined runs behind them.
- **Drags and dialogs over placeholders (review, static) [inferred].** A drag source registers every frame on ItemSlot's
  full path only (`0xc10296` → `0xa48890`, a per-frame list of `0x400`), and the drag tracker `0xa42b00` reports a drag
  (state 4, `0xa42bc1`) only for a source in that frame's list; the payload lives in the pane context (`0xd63230(r14 +
  0x138, descriptor item)` at `0xc102bd`, `[r14+0xc80] = 1` at `0xc102f9`). So a mouse drag whose source cell scrolls more
  than one row out of the viewport (it becomes a placeholder) may stop being reported as a drag: not run in a game. The
  split dialog and the context menu keep their state in the pane context (`r14+0x13c/+0x144/+0x184`), not in the cell,
  and the selected cell stays full, so they should survive.

## The player's resource bars (client 27234833; 0.2.0-dev.32.37, kiln#259) [dis]

Static analysis of clients 26430625, 27054636, 27063612, 27093864 and 27234833 (RVAs below are 27234833's); nothing
run. Feature `ui.player_bars` / `ui.focus_full_cue` (`sigdb/symbols/client.d/ui-player-bars.json`), service
`kiln.ui.playerbars` (`docs/kiln/services/player-bars.md`).

- **One widget.** `ResourceBar(Rect* out, Bar* bar, const BarStyle* style)` `0xc92220` ("resourceBarRoot",
  "resourceBarRange", "resourceBarFill") draws a bar and returns the root element's rectangle (`+0x114` of the layout
  element: x, y, w, h in canvas units). The HUD status pass `0xc79700` ("doPlayerHealthWidget()", "vitalBars"; `ui/HudStatus`)
  keeps its three bars in a 0x378-byte UI state (bars of 0xd8 bytes at +0x18 health, +0xf0 mana, +0x1c8 stamina; a fourth
  slot at +0x2a0 is initialized and unused), fills them through `ResourceBarUpdate(bar, {cur, max, extra}, range, 0)`
  `0xdb1820` from the play data pairs (health `+0x580`, mana `+0x5a4`, stamina `+0x58c`), then draws health always and
  mana / stamina unless the UI data's byte for that bar says to leave it out, with styles at UI bundle
  (`[UiApp]+0xc8`) `+0xe1c8` health, `+0xe228` mana, `+0xe1f8` stamina. The four returned rectangles go into a local
  array that draws the group's frame. The focus pass `0xcdef80` ("specialAbilityBarLayouter", "resourceBarOffsetter") keeps
  its own 0xd8-byte bar (play `+0x5b0` / `+0x5b4` focus and max) and draws it with style `+0xe258`; its rectangle is
  dropped. Other callers of the widget (mount, fishing, xp, floating widgets) use other styles.
- **Bar fields.** `+0` the width range (`r12d` or max), `+4` max / range (the root's width factor), `+0x18` the
  `{current, max, extra}` u32 triple, `+0x54` the **tick fraction**, `+0x6c/+0x70` the width and height from the style,
  `+0xa8`/`+0xb0` the times of the last "not enough" and "full" flashes, `+0xb8` the "not enough" sound.
- **Ticks.** The widget reads `+0x54` right after taking the root rectangle; above 0 it draws a tick every
  `width x fraction` across the bar (two loops: plain bar and the styled fill). The HUD writes the mana bar's every frame:
  `cost / manaMax` with the HUD pass's argument = the selected spell's mana cost (`0xd4a530`: the held spell's cost item
  `0xbe5b2600` x the cost factor). Health, stamina and focus are zeroed when their state is made and never written again,
  so they draw no ticks on these builds (no "every 100, major every 5" pattern exists in the widget).
- **HUD events.** The HUD keeps a per-frame list of UI events (`{u8 type, .., u8 taken}`, 0x18 bytes) merged at the
  start of `GameUiFrame` (`0xdbbdd0`) from a pending array that `HudEventPost(type, param)` `0xdab6f0` appends to. Type
  `0xd` = usage feedback ("not enough", the play data's `+0x3034` mask, `UsageFeedbackTypes`), `0xe` = resources full
  (`+0x3044`), `0xf` = **focus full**: posted by a UI-side watcher (around `0xb3cdd0`) on the rising edge of play
  `+0x5b0 == +0x5b4`, and taken only by the focus pass, which plays the bundle's `+0x13310` sound (specialAbilityFull)
  once per stamp. The focus bar's "full" pulse is the widget's own look at fill 1 (`+0xd6`), not an event.

## Shields on health bars (client 27234833; 0.2.0-dev.32.37, shield-bars lane) [dis]

Static analysis of clients 26430625, 27054636, 27063612, 27093864 and 27234833 (RVAs below are 27234833's; every offset is
the same on all five); nothing run. Features `ui.shield_bars` / `ui.shield_overhead`
(`sigdb/symbols/client.d/ui-shield-bars.json`), service `kiln.ui.playerbars` (`docs/kiln/services/player-bars.md`, Shields).

- **The resource bar's fill and trail.** `ResourceBarUpdate` (`0xdb1820`) keeps, in fill units (value / range): `+0` the
  range as a float, `+4` max / range (the full bar; the widget's `rsi`), `+0x3c` the target fill, `+0x34` the drawn fill
  (animated towards `+0x3c` through `0xb318f0`), `+0x7c` the trail (animated after a delay), `+0x50` a byte "falling" (the new
  value is below the old). `ResourceBar` (`0xc92220`) divides `+0x34` and `+0x7c` by `+4` (`0xc92339`, `0xc92406`), mirrors
  both when `+0x30` is set, and lays the trail segment from min to max of the fill's end and the trail's end
  (`0xc92455..0xc9249f`, full height).
- **Two trail draws.** Before the fill, when `+0x50` is set (`0xc92728`): the segment clipped out of the bar's full rounded
  image (`+0x1030c` of the UI bundle) in the style's falling colour `[style + 0x20]` (alpha pulsed when `+0xd4`), then a soft
  edge (`+0xda3c`, 20 units wide). After the fill, when `+0x50` is clear and the bar's byte `+0xd5` is set (`0xc92f25`): the
  same segment in the style's rising colour `[style + 0x28]`, then the bundle's highlight gradient (`+0xdacc`) with an alpha
  that grows with the segment's width over its height. Colours are `{ABGR u32, strength f32}` (as `kiln.ui.tints`). The
  falling draw is under the fill, the rising one over it.
- **Kiln's shield on the HUD health bar** uses the rising draw. `ResourceBar` saves the style argument in `r14` and
  reads six 8-byte colours. It passes the last pair to the renderer (`0xc92f3c`, `0xc92f96`, `0xc92fb7`). Kiln supplies a
  per-draw copy of the health style with the shield's ABGR at `+0x28` and strength 1 at `+0x2c`. The UI bundle can stay
  read-only. The hook sets the bar's `+0x50` to 0, `+0xd5` to 1 and `+0x7c` to the shield's end. If the shield would
  overflow, the hook moves the fill at `+0x34` back to full minus the clamped shield width. It restores all changed bar
  fields on return or unwind. While a shield shows, it replaces the game's falling trail and heal preview.
- **Over-head bars.** `DrawCachedHealthWidget` (`0xbb26c0`, widget in `r13` = `rcx`: entity `+0`, health `+0x80`, max
  `+0x84`, smoothed health `+0x1bc`) picks per widget kind a colour block of three 16-byte groups from the UI bundle
  (friendly `+0xea28`, hostile `+0xea80`, others `+0xeae0`, `+0xeb20`, `+0xeb50`), copies it to its frame and calls
  `OverheadBarFill(Vec2 size, const Colour* colours, float fill, float trailWidth, bool flag)` `0xb5ace0` (`0xbb4463`;
  fill = health / max, trailWidth = smoothed - fill, flag 0). A second call for a secondary bar (`+0x8c/+0x90`, colours
  `+0xeab0`, flag 1) follows for some kinds. The helper lays out three rectangles of its root: the empty part
  (background, `colours[0]` or `[1]` by the flag), the fill `[0, fill]` (`colours[2]` + an edge sprite `colours[3]` at its
  end) and the trail `[fill, fill + trailWidth]` in `colours[4]` (`[r15 + 0x20]`, `0xb5af76`), each the bundle's `+0xe8c4`
  image clipped to the rectangle; the trail is drawn last.
- **Kiln's shield on over-head bars**: a raw hook on `DrawCachedHealthWidget` notes the widget per thread; a raw hook on
  `OverheadBarFill` changes only the widget's first call with flag 0 (the health bar): it calls the game's helper with
  Kiln's fill and trail width (the segment) and a private 48-byte copy of the colour block. The trail gets the shield's
  ABGR at `+0x20` and strength 1 at `+0x24`. The other five colours stay unchanged.
- **Small shields.** Both draws reserve two pixels for a positive pool, bounded by the bar width. The HUD uses the last
  completed layout's width and this frame's pixels per unit. Before the first measurement it uses a minimum of 1%.
  Overhead bars use their current `size.x` and the same scale when available. A world change invalidates a pending
  frame so it cannot restore an old shield or width after the snapshots are cleared.

## The player's bars moved, hidden and recoloured; the panel's tint; the status list (clients 26404966..27410447; 0.2.0-dev.33.5) [dis]

Static analysis of all seven client builds (`26404966`, `26430625`, `27054636`, `27063612`, `27093864`, `27234833`, and Hotfix 9 `27410447`; RVAs below are client `27234833`, with Hotfix 9 `27410447` noted alongside). Move, order, hide, bar colours, panel tint and two-owner merging were seen in a game on client `27234833`; `STATUS_UP`, stamina inside the bar block, and Hotfix 9 (`27410447`) are static-only so far. The method and the first measurements are EMF's HUD editor (MIT; `docs/engine_parts/re_ui_scopes.md` in the EMF repository, "The vitals' bars and the status list", seen in a game on EMF's builds 1287369 and 1317040). Features `ui.player_bar_edits` / `ui.player_bar_panel` (`sigdb/symbols/client.d/ui-player-bar-edits.json`), service `kiln.ui.playerbars` `set_bar_edits`.

- **The three bar calls.** In the HUD status pass (`0xc79700` on `27234833`; `0xc797d0` on Hotfix 9 `27410447`), `vitalBars` opens at `[rbp+0x50]` (`0xc7a14b` / `0xc7a21b`), sets its vertical spacing immediate `0x40c00000` (`6.0f`, `kBarGap`), and calls `ResourceBar` for health, mana (guarded by a flag byte) and stamina (guarded by a flag byte), in that order (EMF's `Sig::PlayerVitalBar`, one match at `0xc7a1a9` / `0xc7a279`), each with its style at `[UiApp]+0xc8` (the UI bundle) + `0xe1c8`, `0xe228` or `0xe1f8` (`0xdbf8` for health on `26404966` / `26430625`). Kiln tells the bar by that style (the existing `bar_of_style`), not by the widget's data pointer as EMF does.
- **A translation, not a position.** The bar's own scopes (`resourceBarRange`, `resourceBarFill`) are clipped by the game to their old slot, so moving their nodes does not work (EMF, live). A translation pushed with the game's `UiPushTransform` on the layer of the `vitalBars` scope's node (`[[node + 0x50] + 0x18]`, the HUD parts' rules) around the whole call moves the bar, its fill and its end mark; the same offset added to the rectangle the call returns moves the bar's piece of the panel (the loop after `VitalPanelCall` clips each returned rect against the panel bounds, so a hidden bar at `-20000` leaves no panel piece).
- **The colour block** the widget is passed by pointer (`style`) is six `UiColor {u32 ABGR; f32 intensity}`: frame, range, fill, fill end, damage, heal, 0x30 bytes (the shields' rising colour is the last, at `+0x28`). The widget reads it by value and keeps no pointer, so a private copy can stand in for it for one call.
- **The panel call.** After the third bar call the pass closes `vitalBars` (`[rbp+0x50]`, `UiScopeClose` at `0xc7a24a` / `0xc7a31a`) and the outer scope (`[rbp]`, `0xc7a27e` / `0xc7a34e`), and then opens the layer of the panel behind the bars; that is the only `UiLayerOpen` call from the bar calls to the end of the panel call: `UiLayerOpen(state, scope, unused, tint, enable, margins, rect)` (`0xa43630` on `27234833`; `0xa43700` on `27410447`; prologue `4C 8B DC 53 48 81 EC A0 00 00 00 33 C0 48 89 54 24 20`), called at `0xc7a2d4` / `0xc7a3a4` (`ui/VitalPanelCall`, `HudStatus+0xbd4`): `r8d` 0 (`xor r8d, r8d`), `r9` the 8-byte tint `mov r9, [rax+0xc8]; ...; mov r9, [r9+ui/pb.style_health]` (the first colour of health's block: health's frame colour, by value), the enable byte `mov byte [rsp+0x20], 1`, the margins `[rsp+0x28] = rsp+0x40` and `mov [rsp+0x30], r12` (null rectangle pointer). EMF's `Sig::PanelLayerOpen` matches the 30 bytes up to the call once (`0xc7a2b7` / `0xc7a387`, the call `0x1d` bytes on), and `sigdb_check.py --fptool` confirms the site contract on all seven client builds. Kiln taps the call site (a mid link, `r9` read and written) and not `UiLayerOpen` itself. The UI bundle is read-only memory: nothing is written.
- **The status list.** `buffDebuffParent` (the Rested box and `buffDebuffListing`) beside the food column `foodIconParent` (3 icons, 120 units high in EMF's run), both inside `buffRow`. In `.text`, all three scope hashes appear consecutively in order `buffRow` -> `foodIconParent` -> `buffDebuffParent` (`0xbf81c4`, `0xbf81ff`, `0xbf8268` on `27234833`; `0xbf8294`, `0xbf82cf`, `0xbf8338` on Hotfix 9 `27410447`), each followed by a `UiScopeOpen` call (`ui_player_bar_edits_sigdb_test.py`). The list grows downward; a translation of (food column height - list height) on `buffDebuffParent` puts its bottom on the column's.

Open (needs a real game): `STATUS_UP` and stamina inside the vital-bars block in a live client; Hotfix 9 (`27410447`) live verification; the tint argument in frames where the game blinks or fades health; shield rising colour composed with a colour edit; and HUD part (`vitals` / `buffs`) transforms composed with bar edits.

## The SKILLS page's spec labels and node colours (kiln#283; clients 27054636, 27063612, 27093864, 27234833; 0.2.0-dev.33.4) [dis]

Read statically on 27093864 for labels/nodes and 27234833 for links (addresses below are those builds' unless the table
gives all five). Across all five qualified builds (27054636, 27063612, 27093864, 27234833 and 27410447),
`native/services/skills/tests/look_sigdb_test.py` checks that the functions below and every function they call are the same
instructions, and that every constant has the same value. Names: `sigdb/symbols/client.d/skills-look.json`. 26430625 is
not covered.

| Name | 27054636 | 27063612 | 27093864 | 27234833 | 27410447 |
|---|---|---|---|---|---|
| `skills/ClassHints` (draws the labels) | `0xb7ccb0` | `0xb7cc60` | `0xb7d1c0` | `0xb7d430` | `0xb7d500` |
| `skills/TreePageDrawNodeVisual` | `0xd21940` | `0xd217d0` | `0xd21e20` | `0xd220a0` | `0xd22170` |
| `skills/TreePageDrawTooltip` | `0xccec20` | `0xcceab0` | `0xccf0f0` | `0xccf370` | `0xccf440` |
| `skills/TreePageDescription` | `0xd4a570` | `0xd4a420` | `0xd4aab0` | `0xd4ad30` | `0xd4ae00` |
| `skills/TreePageDescriptionTag` (tap site) | `0xd4a624` | `0xd4a4d4` | `0xd4ab64` | `0xd4ade4` | `0xd4aeb4` |
| `skills/TreePageDrawLink` | `0xd22590` | `0xd22420` | `0xd22a70` | `0xd22cf0` | `0xd22dc0` |
| `skills/TreePageLinkStyle` (tap site) | `0xd22894` | `0xd22724` | `0xd22d74` | `0xd22ff4` | `0xd230c4` |
| `skills/DrawLinkStyle` | `0xd1fe90` | `0xd1fd20` | `0xd20370` | `0xd205f0` | `0xd206c0` |
| `skills/HintTagId` (FNV-1a-32 of 16 bytes) | `0x433b50` | `0x433b50` | `0x433c80` | `0x433de0` | `0x433de0` |
| `skills/TreeCanvasW` / `H` (floats, 8000) | `0x2024f08` / `f0c` | `0x2026f08` / `f0c` | `0x2025f08` / `f0c` | `0x2026f08` / `f0c` | `0x2026f08` / `f0c` |
| `skills/TreeCanvasHalf` (float, 0.5) | `0x13ffc94` | `0x1400c94` | `0x13ffc94` | `0x1400c94` | `0x1400cd4` |

### The labels: `FbUiBundle.menu.skilltree.classHints`
- The UI bundle is `*(*(preview/UiContext) + 0xc8)` (`keen::FbUiBundle`). `menu` is at +0xefe8, and `menu.skilltree`
  (`keen::FbUiSkillTree`, 912 bytes, layout 0x71fc34a5) is at +0xf008.
- `classHints` is at bundle+0xf080: `BlobArray<keen::UiSkillTreeClassHint>` (an i32 offset from the header itself, then
  a u32 count at +0xf084). Each row is 36 bytes (layout 0x04d249df): `label` `UiLocaTagReference` (16-byte GUID) at +0,
  `isPrimary` bool at +0x10, `color` `UiColor` {u32 0xAABBGGRR, f32 intensity} at +0x14, `directionDegrees` s32 at
  +0x1c, and `distanceFromRing` f32 at +0x20.
- `ClassHints` takes one argument (the page's state) and is called once a frame from `skills/TreePage` (`0xcd4419`:
  `mov dl,0x87; call SubLayerPush; mov rcx,r14; call 0xb7d1c0`), after the links' layer. It is the only reader of
  bundle+0xf084 in the exe.
- Per row: angle = `directionDegrees` × deg→rad; r = `distanceFromRing` + `centerRingRadius` (bundle+0xf348, 837);
  canvas point = (W × half, H × half) + r × (cos, sin). The point is projected like a node, clamped onto the view's
  edge when off screen, and faded by the angle between the view's direction from the tree's centre and the row's
  direction, and by the view's distance from the centre. `isPrimary` picks the page's opening timer (+0x18 or +0x20),
  and each row is staggered 0.1 s by index.
- Text: `HintTagId(row)` is FNV-1a-32 of the label's 16 bytes (the LocaTagId). The text comes from loca (`0xb05320`) and is
  drawn with `ui/NativeTextLine` in `namedStyles.menu.header1` (bundle+0x1236c) at `fontSizes.caps_small` (+0x111d4)
  × the zoom lerp. The colour is the row's `color` (alpha from the fade); the shadow colour comes via `0x8a8dc0`.
- So a mod's label is one more row whose GUID's FNV-1a id Kiln's loca answers (kiln.content `kc_nc_set_texts`), as
  for crafting tabs. The game's twelve rows (client 27234833) are listed in
  [skills.md](../kiln/services/skills.md#the-skills-pages-labels-and-node-colours-since-020-dev334).

### Node colours: `glowColors` and the key colours, picked by class in code
- A node's page entry holds its id at +0 and its UI record at +0x48. The record (0x44 bytes) holds `classAlignment` at
  +0x1e (TreeUi `0x31bcc4`, from `SkillTreeNode`+0x87).
- `glowColors` (`FbUiSkillGlowColors`, 64 bytes at bundle+0xf040): mage at +0xf040, warrior at +0xf050, ranger at
  +0xf060, neutral at +0xf070. Each is {`idle` UiColor, `activated` UiColor}.
- `DrawNodeVisual(entry, state, flag)` at `0xd224c3` maps class 0 → +0xf050 (warrior), 1 → +0xf040 (mage), 2 → +0xf060
  (ranger), and anything else → +0xf070 (neutral). `idle` tints the glow texture of a reachable locked node
  (`0xd22713`); `activated` (alpha × pulse) tints the glow of a learned node (`0xd2266d`). The frame textures
  (`FbUiSkillNode` outOfReach / inReach / activated / glow) are per node type, not per class.
- What decides whether a node gets a picture (27410447, read for kiln#395): `DrawNode` (`0xccdc70`) uses the node's index
  only as its widget's key (index + 1) and in the page's hovered / selected fields. Once the widget is on screen,
  `DrawNodeVisual` (`0xd22170`) always draws one frame: the root's, or activated (record +0x43), inReach (entry +0x28) or
  outOfReach. The texture handles are in the page state, 20 bytes per type from +0x5d98, picked by the record's type byte
  (+4) with no range check, so a type outside 0..3 reads past them and shows nothing sensible while hover and texts still
  work. Only type 2 (active) also draws a picture of the node's own (record +0x20 / +0x30).
- Key colours: `mageKeyColor` +0xf088, `warriorKeyColor` +0xf090, `rangerKeyColor` +0xf098, `neutralClassKeyColor`
  +0xf0a0 (UiColor). On the page only the hover card reads them: `DrawTooltip(frame, state, entry)` at `0xccf5e4` (the
  card's frame tint, by the active node's class) and its helper `0xccddd0` (called at `0xccfce4`). The other readers
  (`0xd0b620`, `0xd48c83`, `0xd537ad`, `0xcce8e0`) belong to other screens.
- Links: `skills/TreePageDrawLink` (`0xd22a70`) picks one of `linkConfigs` (bundle+0xf248: active, toCandidate,
  inactive; `FbUiLinkConfig` is 80 bytes: `coreThickness` +0, `coreTexture` +8, `coreTint` UiColor +0x18,
  `coreAlphaScale` +0x20, `glowThickness` +0x28, `glowTexture` +0x30, `glowTint` UiColor +0x40, `glowAlphaScale` +0x48)
  by the link's state. The game never colours a link by class.
- On 27234833, `TreePageInit` (`0xd6e150`; `0xd6e220` on 27410447) reads `link_from` and `link_to` at `0xd6e312` and
  stores their indices in that order at `0xd6e396`. At `TreePageDrawLink` (`0xd22cf0`; `0xd22dc0` on 27410447) RDI
  holds the page, RSI points to the destination entry (`page + 0x80 + pair[1] * 80`, id at +0). By `0xd22ff4`
  (`0xd230c4` on 27410447) RDX holds one of the three styles above. The five-byte `movss xmm3,[rax+0x10]` immediately
  before `call 0xd205f0` (`0xd206c0` on 27410447) leaves all three registers intact. The callee consumes glow
  (`0xd20688`) and core (`0xd2076a`) by value in this draw. Its image helper (`0xa52800`) takes a GUID by value from
  the texture field when it needs one. All five qualified builds (including 27410447) have identical instructions in
  `TreePageInit`, `TreePageDrawLink`, `DrawLinkStyle` and their callees, and pass the `fptool` register-site check.

### What Kiln does with it (`native/services/skills/look.cpp`)
- Labels: from the `ClassHints` hook, when the mods' labels changed, Kiln writes a copy of the rows into near memory
  (kiln.content's near allocator, within ±2 GB of the header) and points the header at it. With nothing changed left,
  it restores the game's header. The header stays redirected between frames because `ClassHints` is its only reader.
- Colours: around `DrawNodeVisual` and `DrawTooltip` for a coloured node, Kiln swaps the class's 16-byte glow pair or
  8-byte key colour and restores it after the call.
- Links use the checked `skills/TreePageLinkStyle` tap at that `movss`, inside the original draw even when the
  overflow hook uses stand-in entries. For a tinted destination it redirects RDX to a thread-local copy for this
  call alone. Only the two packed RGBA words change. The shared styles remain read-only.
- If the pages holding these bytes are plain `PAGE_READONLY` private memory, Kiln makes them `PAGE_READWRITE` once per
  bundle (only the pages holding its bytes, logged). Any other protection (a guard page, a mapped or image page, no
  access) turns the row off. How the game protects the bundle on a real client is not yet seen.
- Unconfirmed: none of this has run in a game. Whether the bundle's pages are read-only on a real client, and how the
  labels, glows and link tints look, are still to be seen.

### SKILLS description values (kiln#289; clients 27054636, 27063612, 27093864, 27234833, 27410447) [dis]

- The resource has separate description and per-level tags at node +0x10 and +0x14. TreeUi (0x31bc30 on 27234833)
  puts them at +0xc and +0x10 of the page record. TreePageDrawTooltip (0xccf370 on 27234833; 0xccf440 on 27410447) calls
  the same description helper (`skills/TreePageDescription`: 0xd4ad30 on 27234833; 0xd4ae00 on 27410447) for measurement
  (0xccffc9) and drawing (0xcd1beb). R14 holds the entry throughout the lookup. At +0xb1 (0xd4ade1 / 0xd4aeb1) the game
  loads EDX from record +0xc and calls the loca wrapper (`0xb05590` on 27234833) at `skills/TreePageDescriptionTag`
  (+0xb4: 0xd4ade4 / 0xd4aeb4).
- The skill argument formatter (`0xd31ae0` on 27234833; `0xd31bb0` on 27410447; level check at +0x1b8, 0xd31c98..0xd31ccf
  on 27234833) uses level one for a locked or single-unlock node and for the per-level line (separate lookup near
  0xcd1c96). An unlocked levelled description uses record +0x41 plus the pending byte at +0x42. The config lookup follows
  at 0xd31d10. The game's Healer node (`0xab7d6537`) has a scaled percentage config `0x0a0c87e7` with factor 0.15 and an
  empty `uiValues` list. That predicts 15% at 0/3 and 30% at 2/3.
- Kiln's custom localization records carry plain text. The service prepares one tag per level and changes
  only the description lookup's EDX when both the entry id and original tag match. The per-level lookup
  uses its original tag. See [the author example](../kiln/services/skills.md#showing-a-level-total-without-adding-an-effect).
  All five qualified builds (27054636, 27063612, 27093864, 27234833 and Hotfix 9 27410447) resolve identically, pass the
  `fptool` register-site check (`r14` read, `rdx` read/written), agree on all six constants (`entry_id=0`,
  `entry_record=72`, `rec_max_level=64`, `rec_level=65`, `rec_low=66`, `rec_unlocked=67`), and have identical
  instructions (relocations aside) in `TreePageDescription` and the argument formatter; `26404966` and `26430625` stay
  off. Rendering still needs a client check.

## The SKILLS page's purchase burst (KR-G3ZC; clients 26430625..27410447; 0.2.0-dev.33.17) [dis]

Reported by Goose (author of Flameborn Skills) on 27410447 with the two-byte fix; verified statically on all six pinned
clients. Names: `sigdb/symbols/client.d/skills-burst.json`; proofs: `native/services/skills/tests/purchase_burst_sigdb_test.py`.

When a node is bought the page draws a short highlight (the "burst") over it for 0.5 s. The game draws it off the node.
`skills/TreePageDrawNode` (RDI = the page entry, RBX = the page) does, in order:

- +0x1cd..+0x214: places the node's widget at the entry's **canvas-local** position, entry +4 / +8 (the page's
  `pos × zoom`, `skills/page.entry_screen_pos`; page_overflow_logic.h `project()` writes the same values), minus half
  the node's size (`0x1411fe590` on 27410447 sets the widget's requested position).
- +0x25a / +0x26b: reads the widget's laid-out rectangle back (`0x1411e5950`, the rectangle at widget +0x114) and
  stores its **screen-space centre**, x + w / 2 and y + h / 2, at entry +0xc / +0x10. Goose's 0x140ccdeca / 0x140ccdedb.
- +0x27d..+0x2ac: the visibility test (off screen: +0x461 clears entry +0x14 and skips the rest), then
  `skills/TreePageDrawNodeVisual` (+0x2bf, entry and page) draws the node, its glow at the same rectangle's centre.
- +0x2da..+0x308: the burst only while entry +0x20 (the unlock time) is set and less than 0x1dcd6500 ns (0.5 s) ago
  (past that, +0x45b clears it).
- +0x39e (the site): `movss xmm1,[rdi+4]; movaps xmm6,xmm0; movss xmm0,[rdi+8]` (`F3 0F 10 4F 04 0F 28 F0 F3 0F 10
  47 08`), the burst's x / y; the rectangle is (x, y) minus half its scaled size, so (x, y) is its centre. Then
  `0x1411f8d10` (dl = 4 before the draw, 0 after), and the draw call (`0x140a4fbb0`, +0x447: the rectangle, the image
  looked up from UI bundle +0xd98c, the colour with the fading alpha).

So the burst reads the canvas-local pair where every other draw in DrawNode uses the screen-space centre; it lands off
the node by the canvas' screen origin and pan (only a canvas at the screen's origin, unpanned, would hide it). It is the
game's own bug: Kiln's `skills.page_overflow` writes the same +4 / +8 for its stand-in entries and calls the game's
DrawNode, so the burst was off there too. The fix reads +0xc / +0x10: byte +4 of the site `04 -> 0C`, byte +12
`08 -> 10` (`skills/TreePageBurstX` / `Y`). Static proofs on each build (purchase_burst_sigdb_test.py):

- the 13 bytes occur once in `.text`, the fixed 13 bytes nowhere; the function holding them (.pdata, chained unwind
  rows followed) starts 0x39e bytes before;
- both stores lie on every path from DrawNode's entry to the site; no path from them to the site sets RDI (it is set at
  +0x14, and again only in the epilogue at +0x4a8) or writes entry +0xc / +0x10 again; the three calls on that path
  that get the entry or the page (DrawNodeVisual at +0x2bf, `+0x2d5`, `+0x311`) write no +0xc / +0x10 at all, and the
  four others (+0x2f2, +0x2fd, +0x354, +0x391) get neither;
- a detour on DrawNode (`skills.page_overflow`'s) relocates 5 (rel32) or 20 (absolute jump) bytes of its prologue; the
  site is 0x39e in;
- DrawNode's 0x4ac bytes are the same instructions on all six (relocations aside), but for two UI bundle offsets on
  26430625 (+0x9c `[rax+0x124b0]`, +0x425 `lea r8,[rbx+0xd3d0]`, both outside the site).

| Name | 26430625 | 27054636 | 27063612 | 27093864 | 27234833 | 27410447 |
|---|---|---|---|---|---|---|
| `skills/TreePageDrawNode` | `0xcb4e20` (not resolved) | `0xccd450` | `0xccd2e0` | `0xccd920` | `0xccdba0` | `0xccdc70` |
| centre stores (+0x25a / +0x26b) | `0xcb507a` / `08b` | `0xccd6aa` / `6bb` | `0xccd53a` / `54b` | `0xccdb7a` / `b8b` | `0xccddfa` / `e0b` | `0xccdeca` / `edb` |
| `skills/TreePageBurst` (+0x39e) | `0xcb51be` | `0xccd7ee` | `0xccd67e` | `0xccdcbe` | `0xccdf3e` | `0xcce00e` |
| `skills/TreePageBurstX` / `Y` | `0xcb51c2` / `ca` | `0xccd7f2` / `7fa` | `0xccd682` / `68a` | `0xccdcc2` / `cca` | `0xccdf42` / `f4a` | `0xcce012` / `01a` |
| `skills/TreePageDrawNodeVisual` | `0xd0a2e0` | `0xd21940` | `0xd217d0` | `0xd21e20` | `0xd220a0` | `0xd22170` |
| burst draw call (+0x447) | `0xa48cf0` | `0xa4f3b0` | `0xa4f320` | `0xa4f870` | `0xa4fae0` | `0xa4fbb0` |

Constants (all five qualified builds): `skills/page.entry_canvas_x` / `_y` = 4 / 8, `skills/page.entry_centre_x` /
`_y` = 0xc / 0x10. On 26430625 `skills/TreePageDrawNodes` does not resolve (its call in `skills/TreePage` has another
shape), so DrawNode and the scoped site do not either and `skills.purchase_burst` stays off, as do
`skills.page_overflow`, `skills.canvas` and the labels. The bug and the fix are the same there. What Kiln does with it:
[skills.md](../kiln/services/skills.md#the-purchase-burst-on-the-node-bought-skillspurchase_burst-since-020-dev3317).
Not yet seen in a real game here.

## The Character page's layout (client 27410447; static, and one picture of the page) **[dis] [seen] [hyp]**

For where Kiln's equipment panel can stand (kiln#408). RVAs are 27410447's. Read from the exe file; nothing run.

- The Character equipment screen is `0xbb8510` (it calls ItemViewerWindow and logs "Character Equipment activate
  Vanity Menu"). Its default page, "defaultGridParent", is drawn by `0xdb66c0`: a row of three columns of fixed width
  in UI units, **"leftSide" 570, "characterArea" 400, "rightSide" 570** **[dis]**. rightSide holds the right slot column
  and "infoColumn" (30 units of padding: armour values, then the level, attribute and status box).
- On a 16:9 picture at the default UI scale (3838x2158, the reporter's) the columns are centred on the canvas and the
  info column runs past rightSide **[seen]**. From the canvas' middle, in units: stat labels from -616 (English), outer
  slot tiles from -567, the slot columns end at ±302 to 428, armour values to +589, the info box +434 to +889. The stat
  rows with labels end about 70 units under the canvas' middle; the tool and ring rows under them have no labels.
- The slot tiles on that picture are 127 units square, in rows 172 apart whose tops are -401, -229, -57, 115 and 287
  from the canvas' middle, and in columns 138 apart; the outer left column (tools at 115, rings at 287) starts at -566.
  In the tool row the outer slot is the grappling hook, the inner one (-428 to -301) the glider **[seen]**. Between that and
  the character about 140 units are free on that picture; Kiln's box for the cosmetic glider stands there (-290 to -163).
  The level bar, "All Attributes" and the buffs are inside the info box on the right **[seen]**. Kiln's boxes for modded
  slots (kiln#408, Equipment Manager on) stand on this grid left of the outer left column.
- So the left of the screen is empty from the edge to the labels: 344 units of 1920. A canvas of 16:10, 4:3 or 5:4
  grows only in height (section 5b "Canvas"): the same units. A wider canvas (21:9, 32:9) adds width on both sides of
  the centred columns **[hyp: not seen at those shapes]**.
- "Customize Appearance" (`0xdbcfb0`, "vanityInternalLayout") opens with "characterArea" and puts its grid after it;
  how far it reaches was not measured **[hyp]**.
- The tabbed menu keeps the HUD screen it was opened with on every tab, so on Character `screen_view` still answers
  "backpack" (HUD 4 or 9), its slots being the worn gear: right of them (+428) stands the info box. Kiln's side panels
  therefore dock beside the page's outer edges (-616 and +889) on this tab **[hyp: from the code, not seen]**.
- The canvas' UI-scale factor (system `+0xf48`): the only direct stores found write 1.0 (`0xa4b236`, `0xa5c8b0`); no
  setting that changes it was found. Kiln computes from the live canvas anyway.

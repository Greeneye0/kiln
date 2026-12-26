# Steam Deck mode

The Kiln Launcher's controller UI for playing modded Enshrouded on a Steam Deck: in Game Mode (the launcher added to
Steam as a non-Steam game) and in Desktop Mode. Same app and download as the desktop UI; a separate UI, not a second
program.

Code: `launcher/src/deck/` (frontend), `launcher/src-tauri/src/deck/` (detection, the gamepad reader, the folder
browser), `launcher/src-tauri/src/commands/deck.rs` (commands). Contracts: [contracts.md](contracts.md) section 9
(`deck_*`, `AppInfo.deck`, `uiMode`), section 10 (`kiln://gamepad`).

**A build with Nexus off** (`KILN_NEXUS_ENABLED=0`, `app_info.nexusEnabled` false): the Nexus Catalog, account controls
and Mod Manager Download links are off on Deck and desktop. Download mod archives in a browser and add them from
Downloads. The Catalog descriptions below apply to a build with Nexus on; personal API keys are not a fallback.

## How Deck mode is chosen
Decided once at the start, before anything renders (`src/deck/mode.tsx`, `UiModeGate`), in this order:

1. **The command line, for this start:** `--deck` or `--desktop` (the last one given wins), else
   `KILN_LAUNCHER_UI=deck|desktop`. In Steam: the launcher's Properties, Launch Options.
2. **The setting** `uiMode` in the launcher's `settings.json`: `"deck"` or `"desktop"`. Set in either UI: Deck
   Settings, "Start in" (Auto, Deck mode, Desktop); desktop Settings, the "Steam Deck" card.
3. **Detection** (`app_info.deck.detected`, `src-tauri/src/deck/detect.rs`), any one of:
   - env `SteamDeck=1` (Steam sets it for what it starts on a Deck, Game Mode included) or `SteamOS=1`;
   - env `XDG_CURRENT_DESKTOP` naming `gamescope`, or `GAMESCOPE_WAYLAND_DISPLAY` set (a gamescope session);
   - `/sys/class/dmi/id/product_name` `Jupiter` (Steam Deck LCD) or `Galileo` (OLED): this also catches Desktop Mode,
     where Steam's variables may be missing;
   - `/etc/os-release` `ID=steamos` (SteamOS on other handhelds).
4. Otherwise the desktop UI.

A Deck start lands on `#/deck`; the desktop shell (and its WebGL fire) never mounts. A deep link (`#/settings`,
`#/deck/mods`) is kept as it is. Switching later is explicit: Deck Settings, "Desktop UI" (this start), or the desktop
Settings card's "Open Deck mode".

The Deck UI makes the window fullscreen (`deck_fullscreen`; Game Mode is fullscreen anyway) and is laid out for
1280×800: 1 rem = 16 px there, and the root font scales with the window (`min(w/1280, h/800)`), so a docked Deck at
1920×1080 gets the same layout, larger.

## The Hearth on the Deck
The Deck UI keeps the desktop's look and its effects:

- **The fire** (`src/deck/Fire.tsx`) is the desktop stage's own WebGL shader (`shell/Stage.tsx` exports it): the brick
  wall, the pointed arch with its voussoirs and gold keystone, the chamber and its flames, the floor, the haze and the
  embers. On Home the mouth stands where the Play button is; on every other tab it springs into the pilot light at the
  top right. The camera leans a little toward the focused control (there is no pointer). Heat follows the game: unlit
  without a game, a flare while it starts, embers while it runs, hotter while Play is focused.
- **Budget** as on the desktop: at most 1000 px wide, ~30 fps on Home, ~9 fps on other tabs, full rate only while the
  mouth moves or the heat changes; a still frame while the game runs or the launcher's window has no focus (the GPU
  is the game's then), nothing while hidden. A window that has focus is never left still because a focus event was
  missed (the loop asks `document.hasFocus()` again before it settles for a still frame).
- **Heat** has one owner at a time: Home's own while Home is up (a profile being applied or Kiln installing cools it),
  the top bar's (the game's state) on every other tab. They are separate fields (`deckFire.home`, `deckFire.heat`), so
  the bar rendering on its own never overwrites Home's.
- **A lost WebGL context** (a driver reset, a compositor that suspended the window) shows the CSS arch until the driver
  gives the context back, then the shader is built again; it does not stay off until the launcher restarts.
- **Off**: Deck Settings' Animated fire (the same setting as the desktop's), `KILN_LAUNCHER_NO_WEBGL=1`, or no WebGL.
  The CSS mouth (the same gradient arch as the desktop's fallback) and the wall glow take over.
- **Motion**: screens rise in, rows arrive in a short stagger, the gold diamond slides under the tab, a lit mod's
  flame pops and flickers, dialogs and toasts rise, Hold fills over 1.2 s, the Play arch's label lifts on focus.
  `prefers-reduced-motion` makes everything instant (and the fire a still frame).

## Controls
| Button | Does |
|---|---|
| D-pad, left stick | move focus to the nearest control that way (repeat while held: after 380 ms, then every 120 ms, 70 ms after 1.5 s) |
| A | press the focused control (hold it for 1.2 s on a "Hold to …" button) |
| B | back: close the dialog, go up a folder, else to Home |
| X, Y | the screen's own actions (the hint bar says which) |
| L1 / R1 (LB / RB) | previous / next tab (not under a dialog) |
| Start (☰) | the menu: every screen, Quit |
| View (⧉) | Help |
| right stick | scroll |
| touch | everything is a real button: tap it; the hint bar's buttons are tappable too |

Spatial navigation (`src/deck/focus.ts`): only controls whose centre lies beyond the focused one count; the nearest is
the gap along the direction plus three times the gap across it, so lists move row by row and grids stay in their
column. No wrap-around at the edges. A control scrolled out of sight at a box's
lower end is still on the way: down comes to it before it leaves the box, and up from below the box comes to it when
nothing else is above. Each screen remembers what was focused when you left it. Dialogs are layers: the
screen under one is inert, B closes it and focus returns to what opened it. The ring is a 3 px gold outline with a warm
glow; the Play arch glows along its shape.

The hint bar at the bottom shows the glyphs for the current screen: Steam Deck style (dark faces, L1/R1, ☰, ⧉) on a
Deck or with a Valve controller, Xbox style (coloured letters, LB/RB) otherwise; Settings can pick one.

### Input sources
All end in the same dispatcher (`src/deck/DeckApp.tsx`):

- **Native reader** (`src-tauri/src/deck/gamepad.rs`, Linux): evdev on a background thread started by
  `deck_gamepad(true)` when the Deck UI mounts (stopped when it unmounts), emitted as `kiln://gamepad`. It rescans
  `/dev/input` every 2 s (hot-plug), keeps devices with `BTN_SOUTH` (gamepads), never grabs them, maps D-pad hats and
  buttons, turns the left stick into directions (press past 0.6, release under 0.4, the larger axis wins), merges
  sources and repeats. Button positions follow xpad, which Steam's virtual controller (what a game gets in Game Mode)
  uses: `BTN_SOUTH` A, `BTN_EAST` B, `BTN_X` (0x133) X, `BTN_Y` (0x134) Y. WebKitGTK's Gamepad API is unreliable, so
  this is the main path.
- **Keyboard** (what Steam Input keyboard templates send): arrows move, Enter/Space = A, Escape/Backspace = B, X or
  Delete = X, Y = Y, Q / PageUp / `[` = L1, E / PageDown / `]` = R1, M / Menu key / F10 = Start, F1 / V = View; Tab
  keeps the browser's own focus order within the top dialog, wrapping at its ends.
- **Browser Gamepad API** (WebView2 on Windows, a plain browser): polled each frame while a pad is connected, standard
  mapping, the same repeat and right-stick scrolling; off while the native reader sees a controller (one controller
  must not press twice), available again after its last device disconnects.

**The start's own screens** (0.2.0-dev.32.7, `src/deck/gatePad.ts`): the dialogs that come up before either UI mounts
(a broken data folder pointer, a move in another window, an unfinished copy's removal, the beta copy's dialog, "Kiln
Launcher is already running") are desktop dialogs, but take the same input: D-pad and left stick move focus between
their buttons, A presses the focused one (nothing focused: the dialog's first focus takes it first, on "Kiln Launcher is
already running" a choice that changes nothing for the other launcher, app.md), B is Back where the screen has a Back
(the confirmation to end another launcher), nothing elsewhere (they cannot be dismissed). The native reader runs there
only for a start that would show the Deck UI (`--deck`, or `app_info.deck.detected` without `--desktop`; the setting
cannot be read yet), and `deck_gamepad` answers while those screens hold the start. The Deck UI takes the reader over
from them: both switch it through one queue (`src/deck/input.ts` `nativeReaderOn`/`nativeReaderOff`), so calls go out
one after another, a start only while someone wants the reader and a stop only when no one does; a stop that ran after
the Deck UI's start would leave it without its controller. No hint bar.

Native events are ignored while the launcher's window has no focus: once the game is in front, its input is its own.
Losing window focus, hiding the window, disconnecting the controller, disabling the button or moving focus cancels
an in-progress Hold action. A disabled focused control returns focus to the current layer's first enabled stop.

## Screens
| Screen | What | Buttons |
|---|---|---|
| Home | the game's name, how many mods are on over every kind ("12 mods on, 15 off"; a profile other than "My mods" is named after it), the Play arch, Kiln's state (Kiln version, "not installed", "update ready", "Game not found"), the last boot in one line ("Booted, no errors", "Booted, 1 failed", "Booted, 2 errors", safe idle, no mods); "ShroudForge: mods did not load" when ShroudForge's startup pass failed at the last start (`engine_status` `startupFailed`); "The game closed unexpectedly" after a run in which Kiln wrote a crash report ([discord.md](discord.md)) | A on the arch: Play / Install / Find game; Install Kiln, Update Kiln, Pick folder, One Steam setting (to Help) as the state needs; Stop waiting while Play waits for a game Steam has not started (Play is back at once; [app.md](app.md#what-a-start-is-doing)); Send to Kiln support next to a problem (not loading, a failed update, ShroudForge's startup pass, a crash) while the Community tab is shown; "ShroudForge: why, and what to do" opens the whole text (what happened, the mods left out, what to change) in a dialog the right stick scrolls; X play once (without mods, vanilla). With mod updates on offer, A on the health tile opens them (X Update all); a tile that tells of a failed start leads to Mods as before |
| Mods | every mod of every kind (the desktop's list, `shell/mods.ts`): the Library's, the loaded profile's, and the mods found in the game folder ("Game folder" with their state); a flame per mod, the count over every kind; above the list (0.2.0-dev.32.37), while the mods run in more than one place, the side filter's chips (All, Server, Both, Client, Unknown with their counts, the desktop list's: [app.md](app.md#the-list-of-every-mod-play) "Filter"); the screen's first stop stays the first mod, Up from it reaches the chips. Declared `settingsFor` companions collapse into one paired row with their gameplay mod (**+ Kiln settings** / **Kiln settings off**), toggle on/off together (respecting explicit opt-outs via Y **Kiln settings**), and remove cleanly together on X (with a toggle to keep the companion and warn before confirmation). Standalone/orphan settings companions stay visible with a warning and **Turn on …** above the list when gameplay is in the Library. Same-name entries of different engines without `settingsFor` stay separate and show their real engine and ID in rows and remove dialogs without inferring roles | A on/off (a mod the profile lacks goes in, on; paired entries toggle both); on a game-folder mod A does its fix (load that kind's game-folder mods, or add it); X remove (confirm; out of the list, its files out of the Library); Y Kiln settings (on a paired row) or Cook again; on a chip A keeps that side (All every side). Mod updates ([below](#mod-updates)): a row says what its update is doing; "Update all" and "What changed" above the list; Y opens the mod's page where Cook again or Kiln settings do not use it (else "Details" in the selection menu). No profile picker: profiles are in Settings |
| Add mods | candidate mods in Downloads (`deck_browse` checks ZIP names and the root manifest without unpacking assets, and checks the contents when you add the mod), newest first, "On" when it is on already; other folders and Places (Downloads, Home, Desktop, SD card, USB drives) | A on a mod: `library_add` (import, switch it on in the loaded profile or "My mods", write profile.json); A on a modpack zip: its consent dialog, then `modpack_install`; A on a folder opens it; X up; Y places; B back up |
| Catalog (enabled builds only) | Enshrouded's mods on Nexus Mods ([catalog.md](catalog.md)), Kiln mods first: a row per mod with its author, version, endorsements and state (Installed, Update, EMF/native/DLL); more rows with More. A mod's page: summary, what it needs, Installed or Update ready | A on a mod: its page; there A on Add (premium: downloads, adds to the active profile) or Update, or Open on Nexus Mods (free accounts download on the site); X what is shown (Kiln mods, All Enshrouded, Installed); Y the order (most endorsed, recently updated, name). After an add: OK, Undo, Get <mod it needs>. A Mod Manager Download link shows the same dialog on any screen. Account sign-in uses OAuth in desktop Settings; this tab is hidden in dev.20 |
| Kiln | the runtime in the game: version, when, files, runs on | Install, Update to the newest bundle, confirm Repair for the selected game when Play finds Ultimate ASI Loader over Kiln, Hold to uninstall (1.2 s, the Deck's stand-in for the typed word); the running step and the outcome |
| Editor | the save editor ([its own section](#the-save-editor)): the newest character opens; Equipment, Backpack, Skills, Knowledge; Characters, Backups, Discard, Save at the top | A the focused control; X Save; Y the part's own (Move, −1 level); L2 / R2 the previous / next part; B back out of the inspector or a move, else Home |
| Community (between Editor and Help; hidden with Settings' "Show the Community page" off) | Kiln's Discord ([discord.md](discord.md)): Support (Send to Kiln support, your posts with their states) and Discord (Sign in with your phone, or the account; Join the Kiln Discord; Rich Presence; Help test Kiln; What is sent and kept); the tab's word carries the flame numeral of new replies | A on Send: what went wrong, when it happens (picks), check and send (Type asks Steam for its keyboard), sent with the post as a QR code; A on a post: its QR code, It's fixed, Hold to delete my post; A on Sign in: a QR code and a short code for a phone (X a new code); A on Join: the invite as a QR code; A on the account or What is sent and kept: the text, Sign out, Hold to sign out and forget me, Y the privacy page as a QR code; the tester dialogs: Volunteer (the Deck's hardware first), each step's result with a pick for what happened |
| Help | the Steam launch option for Valve's Proton (state: needed, set, not needed), how to add the launcher to Steam, the controls | D-pad walks the blocks, right stick scrolls |
| Settings | Desktop UI (now), Start in (Auto / Deck mode / Desktop), Button glyphs, Language (0.2.0-dev.29.18: the launcher's language; A steps through System and every language with a file, as the desktop's Settings, Language; [translating.md](../translating.md)), Fullscreen (Desktop Mode only), Launcher updates (check, install, restart; the Nexus Mods build instead: New versions, Nexus Mods, A opens the Kiln page there, no update check), Profile (the loaded one; A opens the list: load one, or No profile), Notes about mod folders (On/Off, the desktop's "Show notes about mod folders"), Show the Community page (On/Off), Mod notes (how many the last activation said; A opens them: [app.md](app.md) "Notices about mod folders"), (dev.29.18, a client with Kiln in it) the upscaler behind the game's FSR 3 ([Upscaler](#upscaler)), Data folder (its path and size; A browses to a folder with `deck_browse`, "Use this folder", then the move or "use this one" in the Deck's dialogs, as on the desktop, [app.md](app.md) "The data folder"), Quit; the last line shows the version, what the detection saw and the controller | A |

### Mod updates
The desktop looks' windows, flows and words (`launcher/src/modInstall/`), driven with the controller; nothing needs a touch or a keyboard.
- **A mod's page**: A Update when there is one, Y What's new, the choices Automatic, Ask me and Stay on a version as large buttons, and Go back to the earlier version. A waiting, failed or blocked update stands where Update goes, with its own buttons (Cancel, Try again, Open page). When a mod's update source has moved, the page names the new place with "Use the new source", which takes a held A; the focus does not start on it. When a button goes with what it was for, the focus goes to the chosen one of the three choices, where A changes nothing.
- **The updates list** (from Home's health tile): X Update all, where every mod has a switch that A flips; X in that window updates the ones left on. A mod whose update source has moved is listed too: A opens its page. When a row goes, the focus takes the row in its place.
- **What changed**: the last updates, each with Undo and what the player has to know about it (a setting not carried over, a game it could not be switched on in). The focus starts on Done, and goes there after an Undo.
- **Messages**: after the player's own update, one with something to know opens as a window; after an automatic one nothing opens, and What changed has it.
- **Settings**: the two automatic switches, off until turned on. The daily check runs on the Deck too.

Right after a change the player did not make (a dialog opened, a row went, a button became another one) A, X and Y do nothing in these dialogs for about half a second, so a press too many never updates or undoes something else (`src/deck/settle.ts`).

The first useful button of a window has the focus, B closes or goes back, the right stick scrolls long text. The Nexus Mods build has none of this.

Text input is avoided everywhere but in the optional words of "Send to Kiln support" and a tester's line (both also offer picks); there the launcher asks Steam for its keyboard (`steam://open/keyboard`, `community_steam_keyboard`), and the hint says Steam + X opens it otherwise. Where Steam needs typing (launch options), Help says Steam + X opens the keyboard.
Notices are a short title and buttons. An error is a line at the top that goes after six seconds, with up to four lines of its text. One that needs more (a backend error that names several paths) opens as a dialog instead since dev.27: all its text, scrolled with the right stick, closed with A on OK or B; before, it ran off the screen's lower edge. A dialog never grows past the screen: its body scrolls. The six seconds count only for an error that the bar has drawn and that fits it: one waiting behind the two the bar shows gets its turn first, and one folded into the earlier notices stays there until the player closes them.

### Upscaler
(dev.29.18; `src/deck/Upscaler.tsx`; what it does in the game: [../graphics.md](../graphics.md) "Behind the game's FSR
3"). Rows in Settings, after Mod notes, for a client with Kiln in it:
- **Upscaler behind the game's FSR 3**: the choice on the right ("The game's own FSR 3", "AMD FSR", "Intel XeSS"), its
  line under the title; A takes the next one and writes kiln.json `graphics.upscaler` (the row stays focused while it
  saves, so A can be pressed again at once).
- **AMD FSR version** (with AMD FSR): "Auto (FSR 4 where it runs)" or "FSR 3.1"; A switches (`graphics.amdUpscaler`).
- **Upscaler now**: the heading on the right (Now, Last game, When you play) and the desktop card's lines under the
  title ([app.md](app.md) "Upscaler behind FSR 3 and the upscaler files"); not there while the game's own is chosen and
  nothing ran. (0.2.0-dev.33.1) When Kiln steps aside, the row names the files too, as the desktop's step-aside lines do:
  kiln.ui's detail from the game's `graphics.json` ("Details: Kiln steps aside for ... (libxess_dx11.dll)"), else
  "Files next to the game that Kiln steps aside for: ..." from `GameStatus.graphicsStepAside`.
- One row per vendor component ("AMD's upscaler files (FidelityFX SDK 2.4.0)", "Intel's upscaler files (XeSS SDK
  3.0.2)": the download's version, not the upscaler's): the state on the right ("Not downloaded",
  "Downloading 40%", "Downloaded", "Update available", "Failed", "Not available in this build"), the size and host or
  the reason under the title. A downloads (or goes on, updates, tries again), cancels while it downloads, and asks to
  remove when it is downloaded ("Remove AMD FSR?", the folder and size, Remove or Cancel). While the game runs A does
  nothing on it (Cancel aside) and the line under the title says to close the game first; the row keeps the focus.
- **The licence screen** before a vendor's first download: "Download AMD FSR", what, size, from, where it goes, "AMD
  licenses these files under the MIT licence. Here is its text in full. Read it before you agree.", the text in full
  (the right stick scrolls it), the privacy line, then **I agree, download** and Cancel; B goes back without a download.
  The agreement is the desktop's (one per vendor and text, in the data folder).
- The flow, the tasks and the texts are the desktop's (`useUpscalerFiles`, `upscalerView`); a download started on one
  shows on the other.

### The save editor
`/deck/editor` (`src/editor/deck/DeckEditor.jsx`, lazy: its item data is about 2 MB). One session with the desktop page
(`src/editor/kiln/session.js`): changes stay when you leave the tab, the Quit dialog names them, opening another
character with changes asks first. A character without changes is read again when the game has written its save
meanwhile (on coming back to the tab, and when the game quits); with changes, Save refuses and offers "Read again". A
save with items no installed mod defines shows what it holds and takes no change. The desktop's own views run in a
Deck env (`src/editor/kiln/env.jsx`), so a rule fixed in one UI is fixed in both:

- **Slots**: focus picks a slot and the inspector beside it follows; A goes into the inspector (an empty slot: the
  catalog for it); B comes back to the slot; Y picks the item up to move it, A puts it down, B cancels.
- **Numbers** (amount, level, gem level, durability, water, XP, the point total): A on the value opens the number pad:
  digits with the D-pad and A (the first replaces the value), X deletes, Y is OK, quick values (the game's stack, the
  65535 a slot holds, Full). The pad also takes a keyboard's digits. − and + beside the value nudge by one (±10 for amounts).
- **Choices** (the gem): a list, A picks. Rarity and upgrades are the inspector's diamonds.
- **Catalog**: categories down the left, rarity and tier filters, the item grid; A picks an item and focus goes to Add
  (the amount is one up). The search field takes Steam's keyboard (Steam + X), as Help says for Steam's own fields;
  nothing needs typing.
- **Skill tree**: a transparent button over each node; the D-pad walks the nodes, the camera follows, the panel shows
  the focused node; A +1 level, Y −1.
- **Knowledge**: A ticks a row; Remove at the top right. Its search field takes Steam's keyboard; "Above level" is
  set on the number pad.
- **Backups**: the save's backups, newest first; A asks, then restores (the save before it is kept as a backup).
- The Deck makes the editor's game art from the installed game when the tab opens (`GameArtAuto only="editor"`), never
  the admin map's.

### The Steam rule
The launcher never writes Steam's files: no `shortcuts.vdf`, no `localconfig.vdf`, no launch options. Help gives the
steps instead:

- **Proton:** if Kiln does not load, Enshrouded's launch options can use `WINEDLLOVERRIDES="dinput8=n,b" %command%`
  to load Kiln's `dinput8.dll` (unnecessary with GE-Proton 11-11 and newer, and Valve's Proton 11). 0.2.0-dev.33.1: what
  the last start under Proton did decides first ([engines.md](../engines.md#starting-the-game-from-bottles-lutris-or-plain-wine)):
  a start that loaded Kiln with no override means Help shows "Not needed with your Proton" with a quiet "Kiln loaded
  without it on your last start."; a start that did not load it means "Needed for this game". With no such start
  the runner decides: GE-Proton11-11+ or Valve's Proton 11 selected per game, as Steam's global default
  (`CompatToolMapping/0`), or (with no mapping, as on a Steam Deck) the build that ran the prefix last. It keeps a
  fallback on the **No Kiln** path when the override is missing, plus the separate chained-loader warning (issue #77). The state comes from `game_status.launchOptions` (a
  read-only look at Steam's config). Steps: Steam button, Library, Enshrouded, the gear (or ☰), Properties, General,
  Launch Options; Steam + X for the keyboard. Measured 2026-11-07 (desktop, outside Steam's launch, Proton's loaddll
  trace): Proton Experimental 11.0-20261027b and UMU-Proton 10.0-4 load the game folder's `DINPUT8.dll` as native
  without the override, so which Valve Proton builds still need it is not settled; the setting is harmless where it
  is not needed.
- **Kiln not loading:** a running game whose play-once flag is still there 30 s after its start (or a non-vanilla launcher start
  with no boot.json a minute into the process's run) shows **No Kiln** on Home and a "Kiln is not loading"
  button to Help, whose "Kiln not loading?" block says what to send (`kiln/logs/proxy.log`, `kiln/logs/kiln.log`,
  `~/.local/share/kiln/logs/launcher.log`, Proton version, Game or Desktop Mode). Missing, invalid or future process
  timestamps use when this session first saw the process. A fresh boot wins over a leftover flag; vanilla starts
  remembered by this launcher show **Vanilla**, without a missing-Kiln warning.
- **Kiln in Game Mode:** Desktop Mode (Steam, Power, Switch to Desktop), open Steam, Library, Add a game (bottom left),
  Add a Non-Steam Game, browse to the Kiln Launcher AppImage, Add Selected Programs. Back in Game Mode it is under Library,
  Non-Steam, and Deck mode opens by itself (`--deck` as its launch option forces it). Controller layout: Steam's
  default Gamepad template.

## Testing
- `cargo test -p kiln-launcher-lib deck` (`CARGO_TARGET_DIR=.out/deck/cargo`): detection with fake env, DMI and
  os-release files (Game Mode env alone, Desktop Mode by DMI, SteamOS, flags); the evdev mapping (xpad faces, hats,
  stick hysteresis on signed and unsigned ranges, triggers), merging and repeat timing, unplugging, the right stick's
  throttle; the folder browser on temp folders (zips, unpacked mods, a folder holding a mod, junk, Places, XDG).
- `bun x playwright test tests/catalog.spec.ts` (Deck part): the Catalog tab with the pad, X and Y, a mod's page, Add,
  the added dialog with Undo and Get, a free account's Open on Nexus Mods, an nxm link's dialog.
- `bun x playwright test tests/editor-deck.spec.ts` (1280×800, mock mode, the mock's synthetic saves
  `src/api/mockEditor.ts`): the Editor tab with the pad alone: an amount on the number pad, duplicate, remove, move,
  Save; the catalog (category, a search typed as Steam's keyboard types, pick, amount, add); equipment, a gem, durability;
  the skill tree; knowledge and its level filter; backups and restore; leaving and coming back; Quit; another
  character; read-only saves.
- `bun x playwright test tests/editor.spec.ts` (the desktop page, the same mock saves): the session kept across pages,
  another character asking first, backups and the one backup a save makes, a read-only save taking no change, a save
  the game wrote since it was read (refused with changes here, read again without).
- `bun run test:smoke` (`tests/deck.spec.ts`, 1280×800, mock mode): the UI choice (Game Mode env, `--deck`,
  `--desktop`, the setting), spatial focus, every screen reachable and left with B, Start menu, View, keyboard, the
  browser Gamepad API with a fake pad, touch, Play, adding from Downloads, browsing Places and folders, the modpack
  consent, Mods on/off/remove, the hold to uninstall, Find game by hand, Help, the fire (on in Deck mode, the pilot
  light away from Home, Settings turns it off and the CSS arch takes over).
  `KILN_DECK_SHOTS=<dir>` saves a screenshot of every screen.
- `bun x playwright test tests/upscaler-choice.spec.ts` (Deck part, 1280×800): the upscaler rows with the pad, the
  licence screen scrolled by the right stick, B without a download, agree, progress, Downloaded, Remove, the status row
  while the game runs.
- Mock mode: `?deck=steamdeck` (Game Mode env and DMI), `?deck=forced` (`--deck`), `?deck=desktop` (`--desktop`);
  gamepad events from the console: `__kilnMock.emit("kiln://gamepad", {kind: "button", button: "rb", pressed: true,
  repeat: false, device: "x"})`.
- The native reader through the kernel: `cargo test -p kiln-launcher-lib deck::gamepad::tests::uinput_pad_end_to_end --
  --ignored` creates a uinput pad (test vendor 0x1209, no Guide button) and checks what the real reader emits: R1, A,
  X, D-pad down with repeats, the left stick as Left, the unplug. Opt-in: it needs `/dev/uinput` access (an ACL for
  the seat user on most desktops, no root) and creates a system-wide device for a few seconds, so not while a game
  has focus.

### Steam Deck emulation (2026-11-06, no Deck hardware)
- **gamescope**: the real launcher (debug build, assets embedded) inside gamescope 3.16.31 (`--backend headless -W
  1280 -H 800`; the package unpacked, not installed) on this Arch host, screenshots with `gamescopectl screenshot`.
  A first start with a fresh data dir and no Steam variables at all lands in Deck mode from what gamescope sets by
  itself (`XDG_CURRENT_DESKTOP=gamescope`, `GAMESCOPE_WAYLAND_DISPLAY`); with `SteamDeck=1 SteamOS=1` added they show
  too. WebKitGTK and the WebGL fire render through gamescope's XWayland. Shots: `.out/deck/shots/gamescope-*.png`.
- **Virtual controller**: a python-evdev uinput pad drove the same build (in gamescope and on a private Xvfb) through
  Find game (Places, folders, "Use this folder"), the tabs, Add mods listing a real mod zip via the real
  `library_detect`, the left stick and B. launcher.log shows `gamepad: event9 connected: Kiln Deck Test Pad`. The glyphs
  switch to Xbox style for a non-Valve pad, as designed. Found and fixed on the way: a dialog whose content loads late
  got no first focus; focus was lost when what opened a dialog disappeared; a pad whose node appeared before udev
  granted access was never retried.
- Not emulated: Steam's own Game Mode shell (the Steam button, the overlay keyboard, Steam Input's templates and its
  virtual controller), the Deck's DMI (unit-tested with fake files), the touchscreen (Playwright touch only), real
  performance on the Deck's APU.

## Not done yet
- No real Steam Deck has run it: the checklist below is for the first one.
- The modpack offer after a server refused you (`kiln://last-server`) shows only in the desktop UI; a modpack zip in
  Downloads works in Deck mode.
- Not in Deck mode: mod editing beyond on/off/remove (order, saving a profile under a new name, configs, mod
  settings), world saves and their backups, logs, servers and admin, rollback, "switch from ShroudForge" (typed),
  runtime bundle import, opening a save file by path in the editor. Settings has "Desktop UI" for those.
- A ShroudForge mod's settings, on a Deck: in the game's own Kiln menu (MODS in the main menu, or the Kiln menu in a
  world: the mod, then its settings; a player who turned off "Show Kiln in the game's menus and notices" has no MODS entry there,
  and on a Deck, with no keyboard to press Kiln's menu key on, the launcher's desktop screens bring it back: Settings,
  Desktop UI, then Settings, Game & Kiln, "Kiln in the game"; no new button was added for it), or in the launcher's desktop screens (Settings, Desktop
  UI, then Mods, the mod, Settings, with the game closed). Both change the copy ShroudForge runs
  (`<game>/mods/<id>/extended.mod.json`), and profile updates keep what you set. A Deck with the game on an SD card is
  often in Copy path mode
  ([contracts.md](contracts.md) section 6); before 0.2.0-dev.29.18 the in-game page there changed a second copy under
  `kiln/profiles/` that ShroudForge never read, so the values looked saved but did not apply.
- The game-art extraction runs in Deck mode only for the save editor, when its tab opens.
- No on-screen keyboard of our own: no screen needs typing. The Catalog has no text search in Deck mode (X and Y
  filter and sort); the save editor's search fields take Steam's keyboard, and its numbers have a number pad. In an enabled build, Nexus account sign-in uses OAuth in desktop Settings; dev.20, dev.21 and dev.22 have neither Catalog nor account controls.
- Rumble, gyro and the trackpads are not used. Steam's virtual controller sends the Deck's buttons; with Steam
  Input off, the Deck's own `hid-steam` device works the same.
- WebKitGTK inside gamescope drew fine here (below). If a Deck shows a blank window, the launcher starts again
  without the GPU by itself after 15 s; `--software-render` in the launch options does it from the start (the fire
  falls back to the CSS arch; [app.md](app.md), "Drawing without the GPU"). (From 0.2.0-dev.29.19 the launcher
  uses WebKit's DMA-BUF renderer by default and steps down by itself first: a blank window starts again without it
  before software mode; `--no-dmabuf` in the launch options skips it. Up to 29.18 it always set
  `WEBKIT_DISABLE_DMABUF_RENDERER=1`.)
- `cargo xwin check` for Windows was not run for the Deck code; the reader is Linux-only by `cfg`, Windows uses the
  browser Gamepad API.

## Deck tester checklist
For a Steam Deck player helping us test. Report each line as OK or what happened (a phone photo helps), plus the last
line of Deck Settings (it names what the detection saw and your controller).

The dialog for a data folder that cannot be used (and the one while another launcher moves it) comes up before the
launcher knows which UI to show, so it is the desktop's dialog on the Deck too: its buttons answer a tap and the keyboard
(Tab, Enter), not the controller through the Deck UI's gamepad reader.

**Setup (Desktop Mode)**
Tip: Desktop Mode's on-screen keyboard (Steam + X) is too big for the screen; a USB or Bluetooth keyboard makes downloading the AppImage easier.
1. Put the Kiln Launcher AppImage somewhere (e.g. `~/Applications`), make it executable (right-click, Properties,
   Permissions, "Is executable").
2. Start it once from the desktop. Does it open in Deck mode (big Home screen, tabs at the top, button hints at the
   bottom)? Is it fullscreen?
3. Add it to Steam: Steam, Library, Add a game (bottom left), Add a Non-Steam Game, browse to the AppImage, Add Selected
   Programs.

**Game Mode**
4. Switch to Game Mode, start "Kiln Launcher" from Library, Non-Steam. Does it open straight in Deck mode, filling the
   screen, with no mouse pointer needed?
5. D-pad and left stick: does focus move where you expect (a gold ring)? Holding a direction: does it repeat?
6. L1 / R1 switch tabs; B goes back to Home; ☰ (Menu) opens the menu; ⧉ (View) opens Help.
7. Do the button glyphs at the bottom look like the Deck's buttons?
   Home's fire: does it burn smoothly (flames, embers), also when you come back to Home from another tab? Does the fan
   or the battery notice while the launcher sits on Home? (Settings, Animated fire turns it off.) If it flickers, a
   short Steam screen recording of the moment helps.
8. Touch: tap a tab, tap a mod; does it react?
9. Home: does it say how many mods are on and "Kiln …" or "Kiln not installed"? If not installed: Install (A on the
   arch). Did it finish?
10. Help (⧉ (View)): is the Steam setting shown as "Needed", "Already set" or "Not needed"? If needed, follow the steps
    on screen (☰ (Menu) there is the Menu button; Steam + X for the keyboard). Easy to follow?
11. Download a Kiln mod (a zip) in Desktop Mode's browser into Downloads. Back in Game Mode: Add mods lists it? A adds
    it ("Added …")? Mods shows it on?
12. Mods: A turns it off and on; X removes it.
13. Home: Play. Does Enshrouded start from Steam? In the game, is the launcher's input quiet (no tab switching behind
    the game)?
14. After the game: Home's "Last boot" line, does it say "Booted" and whether anything failed?
15. Settings: "Desktop UI" switches to the mouse UI; desktop Settings, "Open Deck mode" comes back.
16. Settings, Quit: does it close cleanly back to Steam?
17. Editor (R1 to it): your newest character opens. Move over the backpack: does the panel on the right follow? A on a
    stack, then A on its amount: does the number pad come up, and does 200 (2, 0, 0, then Y) set it? X saves: "Saved"?
    In the game, is the stack 200? (Close the game before saving; the editor refuses while it runs.)
18. Editor, an empty slot: A opens the catalog. Steam + X: does the keyboard type into the search? A on an item, A again:
    is it added?
19. (0.2.0-dev.29.18) Settings, "Upscaler behind the game's FSR 3": A to AMD FSR. A on "AMD's upscaler files (FidelityFX SDK 2.4.0)": can you read the
    whole licence with the right stick? "I agree, download": does it finish? Start the game, choose FSR 3 in its
    graphics settings, load a world, quit: what does "Upscaler now" say (a photo helps)? Did the picture look right?
20. Anything too small to read, hard to reach, or confusing?

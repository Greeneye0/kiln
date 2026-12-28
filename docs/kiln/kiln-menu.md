# The Kiln menu (players and server admins)

Since Kiln 0.2.0-dev.32.2 Kiln's menu is a full-screen page in the game's own look: the game's font, framed panels,
buttons and menu sounds, with the world blurred behind it like behind the game's own menus. Everything Kiln and your
mods offer in the game is in one place: your mods, their settings, their keys, the server you are on, and where mods
change the same thing.

Modders: how a mod shows here is in [modding/game-look-ui.md](modding/game-look-ui.md#your-mod-in-kilns-menu).

## Opening and closing it

- **Insert** opens and closes it (change the key on the **Keys** page; it is always a keyboard key or a mouse button).
- **Mods** in the game's main menu and in its pause menu opens it too; with a controller, use the pause menu's entry.
  - **Making Kiln quiet.** If you would rather not see Kiln in the game's menus and notices once everything is set up, turn
    off **Show Kiln in the game's menus and notices** (**Settings > Kiln**, under "Kiln's menus"; it asks first and tells
    you how to get it back). Kiln's **Mods** entry leaves the main menu and the pause menu, and so do Kiln's line in the main
    menu's footer and the **What's new** window (updates made meanwhile wait: their notes show at the first game start after
    you turn it back on, and each mod's page has them all along). Your mods keep working, and anything you need to act on still
    shows (a mod that did not start, a broken install, a game build Kiln has not checked, a crash or overlay warning). **Insert**
    (or the key you chose) still opens Kiln's menu. A controller has no button for the menu without the entry, so to get it all back: turn the
    switch on in the Kiln launcher, **Settings > Game & Kiln > Kiln in the game > Show Kiln in the game's menus and notices**, or
    here with the keyboard. The switch is `"ui": {"kilnMenusAndNotices": false}` in `kiln/kiln.json`. While it is off, no mod can
    show the entry again; a mod can hide the entry by itself as well, and then it stays hidden with the switch on until that mod
    shows it or is turned off. Mods' own entries stay.
- **Esc** or **B** closes one thing per press: an open question, list or text being typed first, then the open page (a
  mod's settings back to the list), then the menu. With nothing open, the first press closes the menu, wherever the
  keyboard or controller focus is (since 0.2.0-dev.32.14; before, the first press only moved the focus to the section
  list on the left, and after using a controller it could take several presses or a mouse click).
- **Reopening where you left off.** Reopening the menu with **Insert** (or the game's **Mods** entry) returns to the last
  location you were viewing in this game session — including a mod's **Settings** page, its scroll position and its
  selected setting — even after backing out with **Esc** or **B**. If you deliberately navigate somewhere else after
  backing out, that new location is remembered instead; direct shortcuts still open their own target. If the mod or page
  is gone, Kiln falls back to the nearest valid parent (such as the **Settings** list).
- **Mouse 4 and Mouse 5 history.** **Mouse 4** (Back) and **Mouse 5** (Forward) step backward and forward through your
  menu navigation history across sections, mod details and settings, kept across closes for the current game session and
  isolated per profile. At the start of history **Mouse 4** does nothing and leaves the menu open (**Esc**, **B** or the
  menu key still closes it). Fresh navigation after going back discards the forward branch. Both buttons stay with the
  game while the menu is closed.

The page has a header (Kiln and the world you are in), the sections on the left, the page in the middle, and a hint bar
at the bottom showing the keys or controller buttons you can press now, for the device you used last (its **Back** can be
clicked too). On an ultrawide screen the page stays a comfortable width in the middle and the world shows at the
sides.

## The sections

**Q** / **E** (keyboard) or **LB** / **RB** (controller) step through them; or click one.

### Mods

Every mod you have installed, of every framework Kiln runs (Kiln, ShroudForge, EML, XHL, EMF, native and the others),
each with its icon (or its framework's emblem), its name, its author and framework, its version and its state: **On**,
**Off**, **Error** or **Needs restart**. The launcher handles versions and updates, so there is no "Update" here.

- **At large sizes** (since 1.0), where the list and the mod's page would not fit side by side, the page shows one of
  them: choosing a mod opens its page over the list, and **‹ Mods** at its top, **Back** or **Left** brings the list back
  with that mod selected. A long name in the list takes the version's place before it is cut with "…".
- **Search** names, authors and frameworks as you type. The **X** in the box clears it. **Ctrl+F** or **Y** (Triangle)
  jumps to the box.
- From a focused mod, press **Right** on the keyboard or D-pad to focus its main action. If the launcher has
  disabled the action, **Right** focuses the installation details instead. **Left** returns to the selected mod.
- **Filters**: the framework selector (All, Kiln, ShroudForge, EML, XHL, Other) and the state tabs (All, On, Off,
  Error, Needs restart) work together. The counter under the list ("12-19 of 46") says which rows you see.
- **Sort** (since 0.2.0-dev.33.7): the selector beside the search orders the list by **Load order** (as it was), **Name**,
  **Author** or the day a mod was **added**, each both ways. It works together with the search and the filters, keeps the
  mod you have selected, lasts until you close the game, and changes nothing about how mods load.
  - Names go letter by letter, upper and lower case alike; an accented letter or another alphabet comes after Z.
  - **Newest added** / **Oldest added** go by the day the launcher's Library got the version you use (the mod's details say
    it under **Added**). Installing the same version again keeps its day. A mod you put into the game folder yourself, a
    profile in Copy mode and a server have no such day: those mods come last in both orders, as mods without a known author
    do when you sort by author. Kiln does not guess a day from a file's date.
- **The mod's page** on the right: its description, what is wrong and what to do about it (a missing requirement, an
  error), where it runs and its load order. Its ids and folder show on demand, with **Copy path** under the folder: it
  puts the whole path on the clipboard (of a mod that is one DLL: the file's). Every two seconds the open page checks
  for changes to the manifest's location, size or timestamp. Reopen the page or use
  [`kiln refresh-metadata`](modding/cli.md) to pick up edits that preserve all three.
  If a manifest cannot be read, the page keeps the last readable text and shows why.
- **The mod's own page** (since 0.2.0-dev.33.7): when the author gave a link, a line under the name opens it: **View on
  Nexus Mods** for a mod's page there, else **Open** and the site ("Open github.com"). Kiln asks first and names the site;
  you can copy the link instead. How an author sets it: [the manifest's `url`](modding/manifest.md#the-mods-own-page-url).
- **WHAT'S NEW** (since 0.2.0-dev.32.28), on a Kiln mod's page when its author wrote notes for its versions
  ([the manifest's `changelog`](modding/manifest.md#changelog)): the newest version's notes, a line **Show every version
  (5)** that lists them all (**Show only the newest** takes it back), and the switch **Show after updates**. Off, the
  main menu's "What's new" window leaves this mod out from now on (the notes stay here); it never changes what you have
  seen. Reading works wherever the Kiln menu opens, in a world too.
- **Its buttons**: the gold button is the mod's own action (the entry it adds to the game's menu, for example "Open
  altar ledger"); **Settings** opens its settings (**S**, or **X** / Square on a controller). A ShroudForge mod has its
  switch here.
- **EMF mods' switch** (since 0.2.0-dev.32.24): Kiln runs EMF mods itself, so EMF's own console and its Mods tab do not
  open. An EMF mod's gold button is **Enable mod** / **Disable mod** instead, and it applies at the next game start. It
  sets `enabled=1` / `enabled=0` in the mod's own file, `<configDir>/emf/<id>.ini`, which kiln-emf reads. Only that value
  changes; a missing line, section or file is added. Links, junctions and UTF-16 files are left as they are, and the
  pane says why. For UTF-16, use `emf.set <mod> enabled 0|1` instead. If another settings save holds the file for more
  than two seconds, the pane says "Not saved" and asks you to try again.
  - A mod switched off in the launcher's profile can't be turned on here (the profile's off wins). Its button shows
    dimmed, with "Switched off in the profile: turn it on in the Kiln launcher (Profiles)".
  - Mods that need it (EMF's Lua host `lua` and its scripts, or any mod others depend on): one line names the mods that
    are on and stop with it when it is off, for example "Mods that need it stop when it is off: Kill Counter,
    Shroudsurge".
- **Menu entries** (under the list) lists the entries mods added to the game menu you can open from where you are (the
  main menu or the pause menu), also the ones hidden there, and runs them.
- **Mods that did not start.** When any mod did not start, the first main menu of a start shows one notice: "Kiln: 3 mods
  did not start. See Mods in the Kiln menu, or the launcher's Play page." Open Mods here to see which ones are in
  **Error** (a mod that failed to start or whose folder is missing); the launcher's Play page names each with its reason.
- **Skipped mods** (since 1.0). A mod the game crashed in while it was starting is left out of the next start and shows as
  **Skipped**, and so is one whose start was cut off twice in a row; its page says which. **Try again** there takes it off
  the list: in the main menu a Kiln mod starts at once; in a world, and for any other mod, it starts at the next start of the
  game. A changed mod file does the same by itself. The launcher's Play page lists the same mods, and also names a mod that
  is started all the same because a world would lose things without it.

**The "What's new" window** (since 0.2.0-dev.32.28). When a Kiln mod you have updates, and its author wrote notes for
the new version, the main menu shows them once, in one window for every mod that updated: each mod's icon, its name,
"1.1.0 → 1.4.0", and the new versions' notes newest first (at most ten versions a mod, then "and 4 older versions": the
rest are on its Mods page). Tick **Don't show this mod's updates again** under a mod to stop its updates there;
**Got it**, the **X**, **Escape** or a controller's back closes the window and counts the notes as read. It opens at
the main menu only, never in a world, and not while the Kiln menu or another window is open; if you leave the main menu
with it open (starting a world, say), it shuts unread and opens again the next time you are at the main menu. A mod you
have just installed shows nothing, and neither does the first start with a Kiln that has this window (it only records
each mod's version), so the first window comes with the first real update after that. Turn it off for every mod in
**Settings > Kiln** (**Mod changelogs**, or in `kiln/config/menus-client.json`: `modChangelogs`). What you have read is kept
in `kiln/state/mod-changelog.json`, one for the game and not per launcher profile.

### Settings

A list of what has settings: **Kiln** and **Graphics** first, then your mods. A mod marked **Modified** has a value
that is not its default; **Needs restart** has a saved value that only applies at the next launch. Search the list by
name or mod id, and (since 0.2.0-dev.33.7) by the names of a mod's settings too: "chest" lists Treasure Tweaks if one of
its settings is "Hide world chests", and its row says which settings matched ("Settings: Hide world chests, Hide dungeon
chests"). The name of a setting, the heading it sits under and its raw name in the mod's file count; its description does
not. When only the raw name has what you typed, the row shows it: "Longest route (route.maxDist)".

**Sort** (since 0.2.0-dev.33.18): the selector beside the search orders your mods with the Mods page's choices: **Load
order** (as the Mods page lists them; the list starts in it), **Name**, **Author** or the day a mod was **added**, each both
ways. **Kiln** and **Graphics** stay first. It works together with the search, lasts until you close the game, and changes
only the list.

Open one to change its settings:

- **Changes apply as you make them.** There is no Apply button. **Undo** takes back your last change there.
  **Reset to defaults** asks first (the safe choice, **Keep settings**, is focused) and can be undone too.
- **Clear UI placement** (since 0.2.0-dev.33.14; a mod's settings, only while Kiln remembers where one of its windows or
  screens was left): asks first (the safe choice, **Keep placement**, is focused), then forgets those places. The mod's
  windows and screens go back to their default place and size, the open ones at once and the closed ones when they next
  open, and Kiln remembers a new place as soon as you move one. On a narrow screen (1280 x 720 at a large Kiln size) the
  button sits on a second row under **Undo**.
- **Search inside a mod's settings** (since 0.2.0-dev.33.7): the box under the mod's name shows only the settings whose
  name, heading or raw name has what you type (any case, part of a word is enough), each under its own heading; a setting
  found by its raw name alone shows that name under its own. Clear the box to see them all again, where you were, or at the
  setting you picked while searching; a line says so when nothing matches. **Ctrl+F** or **Y** (Triangle) jumps to the box.
  A mod's action buttons stay when their name matches; its own page and the notes under the settings are hidden while you
  search. **Reset to defaults** still resets every setting of the mod, not only the ones shown, and its question says how
  many of those it changes your search hides. If you opened the mod from a list search that matched one of its settings
  (and not its name), the box starts with that search; otherwise it starts empty, also when you come from the mod's page in
  **Mods**, and it is emptied when you leave the mod's settings.
- **The side panel** explains the setting you point at or move to: what it does, its value and default, its range or
  choices, who can change it and when it takes effect. When a mod ships local PNG or animated sprite-sheet previews for a
  setting or its choices ([config.md](config.md#setting-previews-previewimage)), they appear under the description and
  follow the choice you hover or move to in an open drop-down or tile row without changing the setting until you pick it
  (with **Reduced motion** on, animated previews stay on frame 0). **# Show raw ID** shows the setting's name in the mod's
  file.
- **Sliders**: drag them, click the **-** and **+** buttons at the ends of the track (one step each; hold one to keep
  stepping), use left and right (LT / RT held: ten steps), or turn the mouse wheel over one after resting the pointer on
  it. Once the wheel steps a slider it stays on that slider, however fast you turn it, while the pointer stays on the
  slider or just past its edges. Move the pointer off the slider (or, just past its edge, stop turning for a second) and
  the wheel scrolls the page again. Scrolling the page past a slider never changes it. Click the number to type an exact
  value.
- A **Needs restart** setting is saved at once and applies at the next launch; until then the side panel shows the value
  in use.
- **Server-locked**: on someone else's server, the server's own settings are read-only and show the server's values.
  When you host or play alone they are yours to change.
- Some mods add their own buttons under their settings (for example "Apply to lanterns").
- **EMF mods** that have settings are listed here too, with the settings they declare (switches, sliders, choices, and
  keys, colours and texts as text fields; the mod's **Enabled** switch stays on the Mods page). Only mods kiln-emf loaded in this game session are listed; a switched-off mod's settings are edited in the launcher. Kiln hands each change
  to kiln-emf, which stores it immediately and queues a save, even while you have a solo game paused. A mod that listens for
  changes receives them on the next world step. The value stays on screen until kiln-emf answers. A refusal (out of range, not one of the choices, no such
  setting, locked) is shown under the setting in your language. The values shown are kiln-emf's own, so a change a mod
  makes shows up too. In a world you host (or play alone) every EMF mod's settings can be changed. In the main menu, while a
  world loads and in someone else's world only a mod that runs on your side only (side `client` in its mod.json) can be
  changed; the other mods' settings show but are locked, and say so. Change them in a world you host, or in the launcher.
  With an older kiln-emf that has no such service, Kiln sends EMF's `set <mod> <key> <value>` command as before: the game
  applies it a moment later (when you close the pause menu, in a world you play alone), and only in a world you host. A key
  is typed as a key name (for example `F3`), not pressed. A value EMF would refuse is refused here first, with the reason. A setting that EMF says applies at the next start says so
  under its name.

**Settings > Kiln** also ends with a **HUD** row: its **Arrange the HUD** button opens the
[HUD page](#hud-in-a-world). The page is only there in a world, so outside one the button is greyed and says "Start or join a world
to arrange the HUD."

**Settings > Kiln**:

| Setting | What it does |
|---|---|
| Look | the look of mods' windows: the game's own (default), the game's look translucent, Kiln's classic ember look, or a look a mod offers |
| Background opacity | how solid a translucent window is (with the translucent look) |
| Opacity | how opaque Kiln's windows are, text included |
| Size | the size of Kiln's UI on top of the game's own UI scale; applies when you let go of the slider |
| Text size | 80 %, 100 %, 120 % or 140 %: the text in Kiln's menu and windows; rows grow with it |
| Blur behind menus | **On**: the world behind Kiln's menu and windows is blurred and dimmed like behind the game's menus. **Dim only**: only darkened, no blur (less work for the graphics card). **Off**: nothing behind windows; the menu keeps a plain dark layer so its text stays readable |
| Interface sounds | the game's own menu sounds when you move between and change Kiln's controls |
| Reduced motion | panels open and notices show at once, without sliding or fading |
| Controller glyphs | the button symbols hints show for a controller: Automatic, Xbox, PlayStation or Nintendo Switch. Automatic shows Xbox buttons for now: with a PlayStation or Switch controller, pick yours |
| Language | Kiln's own texts: the game's language, or another |

Kiln's other settings follow under their own names, among them **Show Kiln in the game's menus and notices** (on by default; see
[Opening and closing it](#opening-and-closing-it)) and **Match game UI scale**: on (the default), Kiln's
windows and mods' windows in the game's look are as large as the game's own menus at any resolution and UI scale;
off, they are sized by your display's scaling as before 0.2.0-dev.32.2. Where the blur cannot run (an older Kiln part,
a graphics card too slow for it), **On** falls back to dimming. **Mod changelogs** ("What's new after mod updates", on by
default) lets the main menu show a mod's new notes once after it updates (see **The "What's new" window** above); off, it
never does, and each mod's notes stay on its Mods page.

**Settings > Graphics**: Kiln's frame cap, the DLSS preset and render size, the upscaler, and the readout
([graphics.md](graphics.md)).

### Keys

Every key binding of Kiln and your mods, grouped by owner (Kiln first, with the menu's own key), with a **Keyboard**
and a **Controller** column. The columns have a fixed layout: nothing to drag or adjust.

- **Change a key**: choose the cell and press the new key, mouse button or controller button (the column says which
  device it listens for). Hold LB, RB, LT, RT or a stick click and press another button for a combination.
  **Esc** or **B** cancels. For a click modifier, press and release Ctrl, Alt or Shift on its own.
- A mod can offer several shortcuts per action. Each cell has its own binding, including cells marked **Unbound**.
  Changing a keyboard key leaves the controller binding in place. The chat log keeps one binding across both
  columns, so a new choice replaces the old one.
- **Reset** restores the selected cell to its default. **Unbind** clears that cell. You can also reset a mod's
  entire group after confirming. Saving changes in older Kiln versions can discard the extra shortcuts.
- **A second key** (since 1.0): an action can have one more key in each column, so that two keys do the same thing (Esc
  and a mouse side button, say). Select a cell and choose **Add a second key** (Keyboard) or **Add a second button**
  (Controller) in the side panel: a new cell appears under it and waits for your press. With the mouse you can also
  choose it while a cell says **Listening…**, and the key in that cell stays as it was. A listening cell takes the
  keyboard's and a controller's presses as the new key, so without a mouse, select the cell without choosing it. At a
  large Kiln size the buttons read **Add key** and **Add button**, and a tip has the whole label. A key the action
  already has is refused, and Kiln keeps waiting. To take a second key away, select its cell and choose
  **Remove this key** or **Remove this button**; resetting the mod's group takes it away too. Click modifiers, the chat
  log, the menu's own key and EMF mods' keys have none. A shortcut that works only inside a mod's windows takes a
  second keyboard key, but no second button.
- **With a controller**: press **Right** (the D-pad or the left stick) on a row's last cell to reach the side panel: its
  clash rows when it lists any (below), else its buttons; **Up** and **Down** to move between them, and **Left** to go back
  to the row.
- A controller combination is "hold, then press": **RT + RB** fires when you hold RT and press RB. The side panel says
  which button to hold for the action shown.
- Actions that share a key glow ember and say who they share it with (**Shared with <owner>: <action>**, with how many more
  when there are several); the side panel lists them all, and the Keys tab shows a dot while any key clashes.
- **Solve a clash from the side panel** (since 1.0): each row of the panel's list has two controls. Choose the **key cap**
  to change that action's key right there: it waits for the new key as a cell does (the same question when the new key is
  used too, the same **Esc** and controller rules), and the panel stays where it is, so you see at once whether the clash is
  gone. Choose the **name** to go to that action's cell; if the search or a filter hides it, Kiln turns off only what hides
  it and says so. While a new key is asked about, choosing a row keeps the old key and goes there. A key that can't be
  changed (a locked setting of an EMF mod) has a plain cap and says why. More rows than fit scroll. With a keyboard or a
  controller, **Right** from a row's last cell goes to the first of these rows, **Down** on to the buttons, **Left** back.
- **ShroudForge's own window** (since 0.2.0-dev.33.42): while ShroudForge's window runs beside the game, the key that opens it is a
  row in the **ShroudForge** group and clashes like any other. ShroudForge reads the keyboard itself, so its key and a mod's action on
  the same key both act on one press. That row is only shown: its key is set in ShroudForge's own window (**Compatibility >
  Hotkeys**), which Kiln reads when the game starts. The mod's key can be changed here. Not yet seen in a real game.
- The menu's own key is a keyboard key or a mouse button and cannot be unbound.
- **Sort** (since 0.2.0-dev.33.18): the selector beside the search orders the groups with the Mods page's choices: **Name**
  (the list starts in it), **Load order**, **Author** or the day a mod was **added**, each both ways. Kiln's group stays
  first. A group with several mods' actions goes by the first of those mods and stays whole. It works together with the
  search and lasts until you close the game. Choosing an order while a cell waits for a key stops the wait.
- **EMF mods' keys**: each `keybind` setting of an EMF mod that kiln-emf has loaded in this game session is a row in a
  group named after the mod, keyboard only (the Controller column says so). It is one plain key: **Ctrl**, **Shift** and
  **Alt** with it, a mouse button and a controller button are refused with a note, and it cannot be unbound (the mod
  needs a key). A change works as on the mod's **Settings** page, in a world you host (elsewhere only a mod that runs on your side only can be changed; otherwise the row shows its
  key and says why it is locked), and **Reset** puts the mod's default back. A key can clash with another mod's key or
  a Kiln binding on the same key; a mod's key is named in that line like any other owner's (the mod's name is the owner); a key its mod marks
  `"shared": true` never counts as a clash and is not named by the others. A value in the mod's
  ini that is not a key name EMF reads shows as written and is never a clash.
  Select a locked key to read the reason in the side panel. You can reset the whole group when all changed keys are
  editable. For punctuation, EMF follows the virtual key on the current keyboard layout. Kiln bindings keep their
  physical positions. The labels and clash warnings update when you switch layouts.

### HUD (in a world)

While you are in a world, **HUD** follows Keys: one list of everything Kiln can arrange on your
screen. **The game's HUD** (Vitals, Buffs, Hotbar, Compass, Shroud timer, Quest tracker, Oxygen,
Chat, Notifications, and the Boss bar, Loot log and Multitool when the game shows them), then **each mod's own panels** under the
mod's name, then **Line boxes**, the boxes Kiln keeps for the lines mods show at one place of the screen. Changed rows show
their state (*Moved*, *Scaled x1.25*, and a **Hidden** badge); untouched ones show *As it belongs* in the side panel. A part the
game has not shown yet (such as the boss bar) is greyed with the reason.

- **Layouts**, at the top of the list, keeps where your windows and HUD pieces are under a name: **Save layout**, **Use**, **Undo**,
  and **Copy** and **Paste** to share one as a short text ([your layouts](ui.md#your-layouts-since-10)).
- **Hide** / **Show** (**H**, or **X** / Square on a controller) and **Reset** work on the chosen row and apply at once. **Reset
  all** puts every entry back where it belongs. They need no screen of their own, so they work in the pause menu too.
- **Arrange on screen** (**A**, or **Y** / Triangle) closes the menu and opens the arrange mode over your game (below). It
  works from the play view: when you opened Kiln's menu with **Insert** in play, it takes you straight there. In the pause
  menu Kiln cannot close the pause menu for you, so the button is off and the page says how to start from play instead:
  close the pause menu and press the key you gave **Arrange the HUD** on the **Keys** page.
- **Player bars** is a group after the game's parts: the **Health bar**, **Mana bar** and **Stamina bar**, and **Panel and status
  list**. For a bar you set how far it is moved right and down (the steppers; **Shift** steps ten, **Ctrl** a hundred; the pause menu
  draws no HUD, so to move a bar by sight drag it in the arrange mode, below, and use the steppers for exact values), hide it, move
  it up or down in the order of the three, and pick five colours (the fill, the empty part, the bright end, the part just lost, the
  part just gained). A colour opens a picker in the panel: swatches, a square for saturation and brightness and a bar for the hue, with
  the mouse, the arrow keys or the controller; **Game default** puts the game's own colour back. **Panel and status list** sets the
  colour of the dark panel behind the bars and lets the buffs and debuffs grow upward. A change shows in the game at once but is not
  kept until you press **Apply**; **Discard** puts the saved bars back, and **Esc** with unsaved changes asks first. While changes are
  unsaved the other edits on the page and **Arrange on screen** wait, and leaving the page another way drops them. **Reset bar** and
  **Reset all bars** stage the game's own look. Where Kiln cannot edit the bars (an older Kiln core, a game build it has not read) the
  rows say **Not available** and the panel says why. The layout is saved per profile in `_hud-layout.json`
  ([the format](ui.md#the-players-own-bars-in-the-hud-editor)).
- The page says in plain words what is not available: Kiln's overlay does not draw (and why), a dedicated server, **Another
  HUD editor is open** (a mod's own editor holds the arrangement: close it first), the game's own parts on a game build Kiln
  has not read, or no resizing of the game's parts.

**Arrange the HUD** is a Kiln key on the **Keys** page (id `kiln.hud`). It has no key until you set one. Pressed in play it
opens the arrange mode; pressed again it leaves it.

**The arrange mode** shows an outline and a name over every part, panel and line box, and over the health, mana and stamina bars
(a group **Player bars**, where the bar edits work and the game draws the bar), the chosen one in gold, hidden ones
dashed, and a panel at the side that never covers the chosen one (it steps to the other side when it would; drag its title bar
to put it elsewhere). Nothing is saved until you apply: **Cancel**, **Esc**, closing, or the game stopping puts everything back
as it was saved. With unsaved changes **Esc** asks first (**Keep arranging** or **Discard**). While it is open Kiln has your
mouse and keyboard, so nothing you press acts in the world; the game keeps running.

| Do | Mouse and keyboard | Controller |
|---|---|---|
| Pick | click (the smallest outline under the pointer, so the buffs inside the vitals can be picked); **Tab** / **Shift+Tab**; a row in the list | D-pad or **LB** / **RB** |
| Move | drag (it keeps where you took hold); arrow keys 1 pixel, **Shift** + arrows 10; or the **Left** and **Top** steppers | left stick (faster the further you push) |
| Resize | mouse wheel over the chosen outline, **+** / **-** (steps of 0.05 within the part's limits), or the **Size** stepper | **LT** (smaller), **RT** (larger) |
| Hide / show | **H**, or the **Hidden in play** switch | **X** |
| Reset the chosen one | **R**, or **Reset selected** | **Y** |
| Reset all | **Reset all** | **View** (Back) |
| Snap | on by default (the display's edges and middle lines, other outlines' edges, within a few pixels); hold **Alt** to skip it while dragging, or use the **Snap** switch | **Menu** (Start) switches it |
| Apply | **Enter** or **Apply** | **A** |
| Cancel | **Esc** or **Cancel** (asks first with unsaved changes) | **B** |

A bar moves in whole UI units, snaps like the rest and is picked before the vitals around it; it cannot be resized or hidden here
(**Reset selected** clears its offset only, and hiding, colours and order are on the HUD page, as are exact values with its steppers).
**Apply** saves the bars with the rest, **Cancel** shows the saved bars again.

A part inside another (the buffs inside the vitals, the shroud timer inside the compass, the oxygen and glider meter inside
the hotbar) moves and resizes with the outer part; the panel says so when you choose one. The inventory and chest screens keep
the game's own hotbar, whatever you do to the one on the HUD. A rectangle never leaves the screen. A hidden part is shown while
you arrange so you can choose it, and hides again when you are done. Where your game build cannot resize the game's own parts,
only moving and hiding work for them.

### Server

The world you are in: who hosts it and its name, Kiln's connection with it, the players (when you host), the round trip,
the mod sync (content and synced settings), and the server's warnings and mods. On the right, the **server windows**:
the windows the server offers you (pick one to open it), and two switches, **Server windows** (every server) and **On
this server**. A server can never open one by itself.

In a world you play offline, the game's pause menu stops the world, and a server window cannot load while it does: the
window says so. Close the pause menu and open Kiln's menu with its key (**Insert** unless you changed it) instead.

### Commands (in a world)

Since Kiln 0.2.0-dev.32.4, while you are in a world, **Commands** follows Server: the chat commands the server
lets you use, of Kiln and its mods (other loaders' commands are not listed), with how each is typed. The command browser
is by bisdat ([pull request 169](https://github.com/Kiln-Team/kiln/pull/169), idea #44).

- **Search** names, aliases, descriptions and mod names as you type (**Ctrl+F** or **Y** jumps to the box); the selector
  beside it shows all commands or one mod's, with their counts.
- **The command's page** on the right: what it does, its other names, each way to type it, and what each part means
  (a whole number from 1 to 1000, optional, its default; a choice shows its values).
- **Copy** copies a line as shown, with its placeholders. **Use** keeps the words before the first part you fill in
  (`/zone create `) and closes the menu: open the chat with an empty line within 30 seconds and it is typed there for
  you to finish. Kiln never sends a command, and a line you had already started is kept (nothing is typed then). Use
  needs **Chat completion** on (Kiln's settings in the launcher) and a server whose commands start with `/`.
- The list comes from the server when you open the page, filtered for you: only what you may use. **Refresh** asks again.
  A server without the list (an older Kiln, or no Kiln) says so: `/help` still works there.
- **A key for it**: Kiln's **Commands** binding on the **Keys** page opens the menu here. It has no key until you set one.

### Conflicts

Where two or more mods change the same record of the game's data: each record in words, the mods that change it in the
order they apply, and which value is in effect and why. **# Show raw ID** shows the record's own name.

### Your mods' own sections (Mods)

Since Kiln 0.2.0-dev.32.3 a mod can add up to two sections of its own (a ledger, a map of its places): they are listed
under a **Mods** caption between Conflicts and Developer, each with its mod's icon and a small number when something waits
for you there. They work like Kiln's own: **Q** / **E** or **LB** / **RB** step through them, **Esc** or **B** goes back.
The caption is only there while a mod you run has a section. When there are more sections than fit, the list on the left
scrolls (mouse wheel, or the controller's focus).

### Tools (Developer)

For troubleshooting: **Log** (kiln.log's last lines, following new ones), **Hooks** (what Kiln and mods hook) and
**Status** (the overlay, Kiln's windows, the network's counters and the developer windows), and a test notice.

## With a controller

- **D-pad** or **left stick**: move between controls. **A**: choose. **B**: back.
- **Right stick**: scroll the list or page.
- **LB** / **RB**: previous and next section. **Y** (Triangle): search. **X** (Square): a mod's settings, or clear a
  search. On the **HUD** page **X** hides or shows the chosen part and **Y** starts arranging on screen; the arrange mode's own
  buttons are in [its table](#hud-in-a-world).
- **Typing**: a letter board opens for searches and short texts. **X** deletes, **Y** types a space, **LT** switches
  capitals, **Start** (Options) confirms, **B** cancels.
- The hints show Xbox buttons until you pick your controller in **Settings > Kiln > Controller glyphs** (PlayStation,
  Nintendo Switch).

## Notices and HUD lines

In the game's look, the notices mods and Kiln show (toasts) stack at the left of the screen, clear of the quest list,
the minimap and the hotbar, each with an icon, its kind ("Information", "Warning", ...) and its message. A server's
notice shows at the top centre, under the compass. Mods' HUD lines sit in small boxes placed clear of the game's own HUD.
With **Reduced motion** they appear at once. Move, resize or hide any of them, and the game's own HUD, on the
[HUD page](#hud-in-a-world).

## Older pieces

If a part of Kiln's in-game UI is older than the rest (a hand-copied kiln-ui.dll), you get the menu of 0.2.0-dev.32.1,
or its pages inside the new menu's sections. Reinstall Kiln from the launcher to get everything.

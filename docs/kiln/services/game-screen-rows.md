# Rows on the game's own screens (since 0.2.0-dev.32.15)

Kiln.Ui, client only (namespace `Kiln`). `Ui.GameScreenRows` puts a mod's rows on the game's own screens, drawn by the game's
own widgets beside the game's own rows:

- **value rows**: a label and a value in the screen's stat list, drawn like the game's own (on the Flame Altar, beside its
  blocks such as the flame level), with an optional **next value** drawn after the game's upgrade arrow;
- **action rows**: clickable entries among the screen's menu entries that run your mod's code when the player presses one.

Which screens take rows, and where, is data per game build (sigdb), not code: today the Flame Altar's main page
(`HudScreen.FlameAltar`) and its upgrade page (`HudScreen.AltarUpgrade`). Another screen is added by data alone (below).

| Layer | Where |
|---|---|
| Managed | `managed/services/Kiln.Ui/GameScreenRows.cs` (`Ui.GameScreenRows`, `GameScreenRow`, `GameScreenRowKind`, `GameScreenRowPlace`, `GameScreenRowSupport`; answers `GameHudResult`) |
| Native | kiln-core's `kiln.ui.screenrows` v1 (`native/core/abi/services/kiln_ui_screenrows.h`, `native/core/src/services/ui_native_screenrows.cpp`). Managed mods use Kiln.Ui; native plugins may call the table with their own owner |
| sigdb | `sigdb/symbols/client.d/ui-screen-rows.json`: one feature per screen, `ui.screen_rows.<screen>` |
| Tests | `native/core/tests/test-ui-values.sh` (`ui_native_screenrows_test.inc`); `native/services/ui/tests/ui_screen_rows_sigdb_test.py` (every screen on every client: resolves, safe hook sites); `managed/tests/Kiln.Ui.Tests/GameScreenRowsTests.cs` |
| Capability | `ui.screen_rows.FlameAltar`, `ui.screen_rows.AltarUpgrade` (one per screen); the service `kiln.ui.screenrows` |
| Sample | `mods/samples/AltarRows`: three rows on the Flame Altar |

```csharp
var altar = Ui.GameScreenRows.Support(HudScreen.FlameAltar);
if (!altar.Available)
    Log.Info($"no rows on the Flame Altar here: {altar.UnavailableReason}");
else
{
    // a value row before the game's blocks
    Ui.GameScreenRows.Set("visits", new GameScreenRow(HudScreen.FlameAltar, UiText.Of(("en", "Visits"), ("de", "Besuche")))
    {
        Value = s => visits.ToString(),
        Place = GameScreenRowPlace.Before,
    });
    // a value row with a next value, after the game's blocks
    Ui.GameScreenRows.Set("goal", new GameScreenRow(HudScreen.FlameAltar, "Visit goal")
    {
        Value = s => goal.ToString(),
        Next = s => (goal + 5).ToString(),
    });
    // an action row among the altar's entries
    var r = Ui.GameScreenRows.Set("reset", new GameScreenRow(HudScreen.FlameAltar, "Reset visits") { OnPress = s => visits = 0 });
    if (!r.Ok) Log.Info(r.Reason);
}
Ui.GameScreenRows.Remove("goal");
```

## Rows

- A row is on one screen (`Screen`, a `HudScreen`) and has a label (`Label`: literal text, or one per game language with
  `UiText.Of`; 1..128 UTF-8 bytes, no NUL, in every language).
- **Value row** (the default): `Value` and `Next` are asked once a UI frame while the screen shows, on the game's UI thread, as
  your mod (keep them short). Null, or an answer of null, means none. The next value shows only where it is not empty and only
  on a screen whose rows have one (`GameScreenRowSupport.NextValues`). An answer over 128 UTF-8 bytes is cut at a whole
  character; NULs are taken out. The value updates every frame: there is nothing to refresh.
- **Action row**: a row with `OnPress`. The game draws it as one of its menu entries (mouse, keyboard and controller as the
  game's own). After the UI frame in which the player pressed it, Kiln runs `OnPress` as your mod on the game's UI thread. An
  action row has no value.
- **Presses and places.** The game knows its menu entries by their place on the screen, not by their label, and reads a press
  from where an entry stood when it last laid the screen out. So a row that comes, goes or moves shifts the entries after it
  for one frame. Kiln counts a press on your row only when that row, and every row before it at its place, stood where it
  stands now in the frame before (a press in the frame a row appears or moves is dropped; kiln.log says so at debug level).
  Kiln cannot hold back the game's own entry: when a row before the game's entries goes, a press in that same frame can reach
  the game's entry that moved into its place. Prefer `Place = After` for action rows (nothing of the game's moves when your
  rows change), and avoid a `When` that switches an action row on and off while the screen shows. For that reason the altar's
  upgrade page takes action rows after its Upgrade button only.
- `Place`: `After` (the default) or `Before` the game's own rows of its kind; `GameScreenRowSupport.ValuePlaces` and
  `ActionPlaces` say which the screen offers.
- `Tooltip`: only on a screen whose own rows carry a tooltip (`GameScreenRowSupport.Tooltips`). The Flame Altar's do not, so a
  row with a tooltip is refused there; the field is there for screens that have one.
- `When` shows the row only while it answers true; `Order` orders your mod's rows on a screen (lower first, then the order
  they were set). A `When`, `Value`, `Next` or `OnPress` that throws takes its row off (kiln.log says why).
- At most `Ui.GameScreenRows.MaxRows` (8) rows of a kind per screen for your mod; a screen draws at most 8 of a kind from
  every mod together, the mod that set rows there first first.
- Rows are kept by id per mod: `Set` adds or replaces, `Remove` and `Clear` take them away, unloading the mod takes them all
  (kiln-core drops the owner's rows and pending presses too).
- Rows show only on their screen while the game shows it. Kiln hands a screen's rows to kiln-core in the UI frame the screen
  is open, so they appear from the frame after the screen opens (one frame late) and leave with it.

## Refusals

`Set` answers `GameHudResult` (`Ok`, `Reason`) instead of throwing. Not kept, with the reason:

- the screen takes no rows on this build (`IsAvailable` false; `Support(screen).UnavailableReason` says why: no
  `ui.screen_rows.<screen>` in sigdb, the feature did not resolve or is held, a hook was refused, a fault turned it off);
- a value row where the screen takes none, a next value or a tooltip its rows do not have, an action row where it takes none,
  a place it does not offer;
- a row with both a value (`Value`, `Next`) and an action (`OnPress`);
- a label (or tooltip) that is empty, over 128 UTF-8 bytes or holds a NUL in a language;
- a ninth row of a kind on a screen for your mod.

`Set` from a mod that is unloading throws `InvalidOperationException`, as the other Kiln.Ui setters do.

## Screens

`Ui.GameScreenRows.Screens` lists the screens Kiln knows rows for on the running build and what each takes
(`GameScreenRowSupport`: `ValueRows`, `NextValues`, `ActionRows`, `Tooltips`, `ValuePlaces`, `ActionPlaces`, `MaxRows`,
`Capability`, `DisplayName`).

| Screen | Value rows | Next value | Action rows | Tooltip |
|---|---|---|---|---|
| `FlameAltar` (the altar's main page) | before, after the game's blocks | yes | before, after the game's entries | no |
| `AltarUpgrade` (the altar's upgrade page) | before, after the game's blocks | yes | after the game's Upgrade button only | no |

Both resolve on clients 26430625, 27054636, 27063612 and 27093864. The two pages share one piece of the game's code for their
stat list: kiln-core hooks it once and draws the rows of the page the game shows. The upgrade page offers no place before its
Upgrade button (`ActionPlaces` is `After` alone, and an action row with `Place = Before` there is refused): when a row before
the button goes, the button moves into its place for a frame, and a press in that frame would spend the player's materials.

### Adding a screen (data only)

A screen is a sigdb feature, never new API or kiln-core code. In `sigdb/symbols/client.d/` (the per-build data flows from there
through the sigdb tools; never edit `sigdb/builds/*` by hand), add:

- the feature `ui.screen_rows.<name>`, where `<name>` is the screen's `keen::HudScreenType` name exactly as kiln.types gives it
  (`HudScreen`'s names in Kiln.Ui are the same). Kiln reads the screen's number from kiln.types, so nothing per build is
  compiled in;
- the sites the screen offers, mid-function points in the game's code of that screen, each optional (a site left out is a
  place the screen does not offer): `ui/screen_rows.<name>.values.before`, `.values.after`, `.actions.before`,
  `.actions.after`. Each must be a safe mid-hook site: the first 5 bytes are whole, position-independent instructions with
  no branch landing inside;
- with value sites, the screen's block recipe: the symbols `ui/screen_rows.<name>.ValueFrame` (the block's child frame),
  `.ValueWidth` (its width setter), `.value_width` (the float the game passes), `.ValueRow` (the row widget taking label,
  value and next) and `.ValueEnd`, and the constants `.value_list`, `.value_frame` and `.value_node` (the frame and its node
  as the game lays them out);
- with action sites, `ui/SystemMenuEntry` (the game's menu entry);
- the reads of the screen the game shows: `ui/UiApp`, `ui/ui.data`, `ui/state.ui_state`, `ui/state.play`,
  `ui/play.hud_screen`.

The feature lists all of these as its symbols and constants. Then add the screen to
`native/services/ui/tests/ui_screen_rows_sigdb_test.py` (it checks every screen on every client copy) and a capability entry
in `sigdb/capabilities/ui.json` like the Flame Altar's, and run `sigdb_check` on every build. kiln-core and Kiln.Ui pick the
screen up as they are: it appears in `Ui.GameScreenRows.Screens` with what its sites offer. A tooltip kind needs a screen
whose own rows carry one and a recipe for it; no screen has one yet.

## Native plugins

`kiln.ui.screenrows` v1 (`kiln_ui_screenrows.h`), client only:

- `prepare(flags, screens, capacity, count)`: the screens Kiln knows and what each offers (`KilnUiScreenRowsScreen`: name,
  HUD value, ready, kinds, places, rows drawn, reason). Any thread; with `KILN_UI_SCREENROWS_INSTALL` (on the tick or the UI
  thread) it also hooks every screen that resolved.
- `set_rows(owner, hud, rows, count)`: the owner's rows on that screen from the next frame on, replacing its last set there
  (count 0 clears, on any screen, also one a fault turned off). Texts are copied.
- `take_presses(owner, out, capacity, count)`: the owner's action rows pressed since its last call (`KilnUiScreenRowPress`:
  the row's key, the screen, the UI frame), at most 32 kept. A press in the frame its row came or moved is not reported.

Result codes and every refusal are in the header. Retiring an owner drops its rows and presses.

## How kiln-core does it

At each site of a ready screen kiln-core places a mid-function hook that changes no register. When the game runs the site it
reads which screen the game shows (`UiApp`, `ui/ui.data`, the play state, `ui/play.hud_screen`) and, only for that screen,
draws the rows set for that site's kind and place: a value row with the screen's own block recipe on Kiln's own frame buffer
(the child frame, its width, the game's row widget with label, value and next, the frame's end), an action row with the game's
menu entry `ui/SystemMenuEntry`, whose activation becomes a press for the row's owner when the row stood in the same place
the frame before (kiln-core keeps each action site's last rows and kiln.ui's UI frame). The texts handed to the game are Kiln's
thread-local copies, kept for several frames. A fault while drawing turns that screen off (its row goes off with the reason);
nothing is drawn on a screen that is not ready.

## Not checked in a game

Not yet seen in a running game. Read from the game's code (`ui/EntityAltarUi`) on the four clients and checked statically only:

- the rows' look and spacing beside the game's blocks and entries, on both altar pages;
- that a press on an action row activates as the game's own entries do (mouse, keyboard, controller), and that a press in
  the frame a row comes or moves is dropped as the host tests show;
- the next value's arrow on the altar's main page (the game draws one only where a next value is given);
- the one-frame delay when a screen opens.

Since 0.2.0-dev.32.15.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Ui.GameScreenRows.Set(id, row)` / `Remove` / `Clear` → `Ui.GameScreenRows.Get(id)` (new): the calling mod's own row, or null.

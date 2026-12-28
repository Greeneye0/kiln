# The game's key-hint bar, compass and HUD parts: mod entries, marks and edits (since 0.2.0-dev.32.13)

Kiln.Ui, client only (namespace `Kiln`). `Ui.GameHints` puts a mod's entries in the game's own key-hint bar, the row of key
caps and controller glyphs at the bottom of the game's menu screens. `Ui.GameCompass` draws a mod's marks on the game's own
compass at the top of the play HUD. Kiln's own compass strip (Markers, `docs/kiln/services/markers.md`) is a separate thing.

Built after Greeneye's MIT mods by GreeneyeDS (Greeneye0): [Quick Deposit](https://github.com/Greeneye0/enshrouded-quick-deposit)
(`src/hints.cpp`: its entries in the bar), [The Worst Map Mod](https://github.com/Greeneye0/worst-map-mod-enshrouded)
(`src/game_hints.h`: the binding record's layout and its key and button numbers) and
[Find](https://github.com/Greeneye0/find-enshrouded) (`src/find.cpp` and `src/ui.cpp`: the compass's place, scale and star).
Their findings are carried into Kiln's sigdb per game build; Kiln's code is its own. See [CREDITS.md](../../../CREDITS.md)
and their [MIT licence](../../../licenses/GreeneyeGameHud-LICENSE.txt), included in the release's `THIRD-PARTY-NOTICES.txt`.

| Layer | Where |
|---|---|
| Managed | `managed/services/Kiln.Ui/GameHud.cs`, `GameHudParts.cs`, `GameHudPlayHide.cs` (`Ui.GameHints`, `Ui.GameCompass`, `Ui.GameHud`, `GameHudPart`, `PlayDisplayHoldOptions`, `PlayDisplayHolder`, `PlayDisplayState`) |
| Native | kiln-core's `kiln.ui.gamehud` v1 (`native/core/abi/services/kiln_ui_gamehud.h`, `native/core/src/services/ui_native_gamehud.cpp`, rules in `ui_gamehud_core.h`, `ui_gamehud_parts_core.h`). Internal: mods use Kiln.Ui |
| sigdb | `sigdb/symbols/client.d/ui-game-hud.json` (`ui.game_hints`, `ui.game_compass`); `ui-game-hud-parts.json` (`ui.game_hud_parts`, `ui.game_hud_scale`); `ui-game-hud-play-hide.json` (`ui.game_hud_play_hide`) |
| Tests | `native/core/tests/test-ui-gamehud.sh` (`ui_gamehud_test.cpp`, `ui_gamehud_parts_test.cpp`, `ui_game_hud_parts_sigdb_test.py`, `ui_game_hints_sigdb_test.py`); `managed/tests/Kiln.Ui.Tests/GameHudTests.cs`, `GameHudPartsTests.cs`, `GameHudPlayDisplayTests.cs` |
| Capability | `ui.game_hints`, `ui.game_compass`, `ui.game_hud_parts`, `ui.game_hud_scale`, `ui.game_hud_play_hide` |

```csharp
// an entry on the inventory and chest screens, following the player's binding of "mymod.stack"
var stack = KeyBindings.Register("mymod.stack", "G", StackAll, "Stack into chest");
if (Ui.GameHints.Available)
{
    var r = Ui.GameHints.Set("stack", new GameHint(UiText.Of(("en-us", "Stack all"), ("de-de", "Alles stapeln")))
    {
        Binding = stack,                                   // the keyboard key, as the player binds it
        Pad = KeyChord.Parse("Pad:LB+X"),                  // what a controller shows
        Screens = [HudScreen.StorageChest],                // only with a chest open
        When = s => s.Target != EntityId.None,             // and only while the game names the chest
    });
    if (!r.Ok) Log.Info(r.Reason);
}
Ui.GameHints.Remove("stack");

// a star on the game's compass
if (Ui.GameCompass.Available)
    Ui.GameCompass.Set("home", new GameCompassMark(homePosition) { Label = "Home", MaxDistance = 2000 });
```

## Entries in the key-hint bar (`ui.game_hints`)

- An entry is a label (literal text, or one per game language with `UiText.Of`; 1..128 UTF-8 bytes) and a glyph: `Key` for the
  keyboard and mouse (a key with Ctrl, Shift or Alt, or the middle or a side mouse button), `Pad` for a controller ("Pad:A",
  "Pad:LB+X", at most three held buttons), or `Binding`, a `KeyBinding` whose key the entry follows as the player rebinds it.
- Kiln uses the binding for the device the player used last (`UiWidgets.Input.Device`). A `Key`-only entry is left out
  on a controller and a `Pad`-only entry is left out on the keyboard. A key without a drawable cap should still show its
  label. The mouse wheel is always left out.
- Context: `Screens` (the game's `HudScreen`s; none: every screen with a bar) and `When`, a condition run as your mod on the
  game's UI thread once a UI frame while the screen matches. A `When` that throws takes the entry off (kiln.log says why).
- Each UI frame Kiln picks the entries that match, ordered by `Order` and then the order they were set, at most
  `Ui.GameHints.MaxShown` (8) from every mod together, and hands them to kiln-core. They show from the next frame, before the
  game's own entries, in the screen's main bar: where a screen draws two bars in a frame (the inventory's own and an item
  card's), the one with more game entries. A bar holds at most 24 entries in all; the game's come first.
  The game doesn't wrap this bar: with four hints beside its own entries the left end was cut off at 2560 x 1440 (the item
  card wraps). Keep to one or two hints per screen.
- Entries are kept by id per mod; `Set` replaces, `Remove` and `Clear` take them away, unloading the mod takes them all.
- The entry only shows a key. Act on the key yourself, with a `KeyBinding` (the game does nothing for Kiln's entries). Clicking
  an entry with the mouse is not wired to anything Kiln knows of (below).
- Refusals: `Set` answers `GameHudResult` (`Ok`, `Reason`). Not kept: entries cannot show here (`Ui.GameHints.UnavailableReason`),
  a label that is empty, over 128 bytes or holds a NUL in a language, no key, no button and no binding, a controller chord as
  `Key` or a key as `Pad`.

At `ui/ActionHints`, kiln-core gives the game a copy of the bar. Each mod entry starts as a copy of a shown game entry
with the mod's label (`ui/hint.text`, `ui/hint.text_flag`). Kiln clears the secondary-only selector (`ui/hint.secondary`)
on its own entries so the game looks for the mod's primary binding. The original bar and binding table stay untouched.

`ui/ActionHint` checks whether the active device has a binding. Kiln fills its stack copy at `ui/ActionHintCopied`.
`ui/ActionHintDraw` copies the record again for the actual glyph. At `ui/ActionHintDrawCall`, Kiln checks both stack
addresses and the label view against the pending entry on this thread before filling the second copy. If the selected
combination (`ui/hint.chosen`) carries the no-cap marker, Kiln sets `ui/hint.hide_glyph` to draw the label alone.
A mod author saw the right keys, and the label alone, in a real game on 0.2.0-dev.33.40 (keyboard and mouse; no controller yet).

If the optional draw call is missing, redirected or refused, `ui.game_hints` logs one warning and keeps the old behavior.
Entries can show the copied game key and keys without a cap are omitted. If only the no-cap offsets are unavailable,
ordinary caps still use the mod's binding. `Ui.GameHints.Available` reports whether the bar is available in either case.

## Marks on the game's compass (`ui.game_compass`)

- A mark is a world position with a `Color`, a `Glyph` (`Star`: the game's star art `icons.genericIcons.star5`, a drawn star
  while it loads; `Diamond`; `Dot`) or an `Image` of your own, a `Size` in UI units (8..96, default 24) and an optional
  `MaxDistance`. Kept by id per mod (at most 256), as entries are.
- Kiln draws each mark at its bearing from the camera's pivot (the character in third person) relative to the view's heading,
  on the play HUD only (`RenderFrameEvent.PlayHud`: never over the game's menus), where the bearing is within the compass's
  ends. `Ui.GameCompass.TryPlace(frame, position, out place)` gives the same place (screen pixels, the relative bearing, pixels
  per UI unit) for a mark you draw yourself in your `RenderFrameEvent` handler.
- The compass's layout is Find's measurement of the game's HUD compass, kept in sigdb (`ui/compass.y`: icons 44 UI units from
  the top at the screen's centre; `ui/compass.quarter`: 314 UI units per quarter turn; `ui/compass.half_span_mrad`: 1.36 rad
  either side). The feature needs the game's compass function (`rules/client.HudCompass`) on the build, as a guard that the
  game has it. A UI unit is a pixel of a 1920x1080 screen: Kiln scales by the game's own pixels per unit where it reads it
  (`UiGameLook.Scale`), else by min(width / 1920, height / 1080).
- `Available` also needs Kiln's drawing (kiln.render) and the camera (`render.camera`).

## HUD parts (`ui.game_hud_parts`, `ui.game_hud_scale`; since 0.2.0-dev.33.1)

`kiln.ui.gamehud` v1 gets two more table members, `parts` and `set_part_edits`
(`native/core/abi/services/kiln_ui_gamehud.h`), and `prepare` takes two more kinds, `KILN_UI_GAMEHUD_PARTS` and
`KILN_UI_GAMEHUD_PART_SCALE`. The table is longer (40 bytes, was 24). Kiln.Ui binds the first two members from the 24-byte
prefix, and the parts only when `header.size` is at least 40: with an older kiln-core `Ui.GameHud` reports itself unavailable
and nothing else changes.

Mods use it through `Ui.GameHud` (read where each part is drawn, hide one) and through `Hud.Panels` (the player's layout of
the parts, arranged with `HudArrangement`). That is the managed side, with the demand rule that decides when Kiln hooks the
HUD at all, the scale pivot and the nested parts: [ui.md, "The game's own HUD parts"](../ui.md#the-games-own-hud-parts).
Kiln.Ui calls `prepare` for the two kinds only when a layout of a part is saved in the active profile, an arrangement is
open, a mod holds a `Ui.GameHud.Hide` handle or a mod read `Ui.GameHud.Parts` in the last five seconds. It sends one edit set
per change from the game's UI tick, clears it when nothing wants the parts any more, when the profile changes and when Kiln.Ui
stops, and clears it once at start (a managed reload keeps kiln-core's copy).

What it does: kiln-core moves, hides and scales the game's own HUD pieces. A part is the outermost named UI scope of one
piece. The game passes the name of a scope, with its hash, every time it opens one. Kiln finds the part by that hash. The
method is EMF's HUD editor (MIT, EMF contributors; see [CREDITS.md](../../../CREDITS.md)).

| Id | Part | Scope |
|---|---|---|
| 0 `VITALS` | Health, mana and stamina | `playerStatusParent` |
| 1 `BUFFS` | Buffs and food | `buffRow` |
| 2 `HOTBAR` | The hotbar | `doActionbar`, inside `doActionbarHudLayer()` |
| 3 `COMPASS` | The compass | `compassSurvivalMeterParent` |
| 4 `SHROUD` | Shroud timer and meters | `meterParent` |
| 5 `QUESTS` | The quest tracker | `journalInfo` |
| 6 `OXYGEN` | Oxygen and glider | `headDiveAndGliderParent`, inside `doActionbarHudLayer()` |
| 7 `LOOT` | The loot log | `lootLogRoot` |
| 8 `BOSS` | The boss bar | `bossRoot` |
| 9 `CROSSHAIR` | The crosshair | `crosshairAligner` |
| 10 `CHAT` | Chat | `chatParent` |
| 11 `NOTIFICATIONS` | Notifications | `notificationParent` |
| 12 `MULTITOOL` | The multi-tool | `multiToolRoot` |
| 13 `STAMINA_RING` | Floating stamina ring | `floatingResourceWidgetRoot` (since mod API 0.2.80, 0.2.0-dev.33.37) |

A 33.x caller with space for 13 rows gets its original parts and `OK`. With space for 14 it also gets
the stamina ring. With space for 15 it gets a final hide-only row, `MAP_EDGE` (id 14, name `mapEdge`).
This row has no scope or layout rectangle. Its only edit is `HIDDEN` with zero offsets and scale 1.

The bars of health, mana and stamina alone, and EMF's lines of mod text, are not parts here.

- **Edits.** `set_part_edits` takes a list of `{id, flags, dx, dy, scale}` and replaces the last list. An empty list clears
  it. A part with no edit is left alone. `dx` and `dy` are in UI units, at most 4000 either way. `scale` is 0.5 to 2.
  Flag `HIDDEN` hides the part. Flag `OUTLINE` makes the game draw its own debug outline around it. A call with an unknown
  id, an id twice, a number that is not finite, a number out of range, a reserved field that is not 0 or an unknown flag
  is refused whole and changes nothing.
- **Units.** One UI unit is one pixel of a 1920x1080 screen. The size of the HUD's own space comes back from `parts` (1920x1080
  until the game has opened its play-HUD scope once).
- **`parts`** gives, for every part in id order, three flags (`SEEN`: the game opened its scope since Kiln hooked it;
  `DRAWN`: it closed in the latest completed UI frame; `EDITED`: an edit that moves, hides or scales it is set), the
  rectangle `x, y, w, h` and a name. The rectangle is the game's last layout of the part, one frame old, with Kiln's own move
  and hide taken out again, and for a part inside another part (buffs in vitals, shroud in the compass, oxygen in the
  hotbar) the outer part's move and hide too. An outer part's scale is a transform on the layer, not a layout number, so the
  inner rectangle does not show it and nothing is taken out. The rectangle is 0 until the part was drawn once. It is in the
  game's own layout units for that part's node. Whether `ui/node.rect` is relative to the node's parent or absolute is not determined from the code: the
  crosshair reported `-50, -50, 100 x 100` while the other parts report screen positions, so do not assume one space for all
  14 parts. Compare a part with its own earlier values.
- **Menu screens.** A part is the play HUD's piece. The game also draws its hotbar, with the oxygen and glider meter inside
  it, on the inventory screen (the Backpack, inside `backpackRoot`) and on a chest's screen (inside `actionbarContainer`),
  through the same function and the same scope names. The play HUD calls it inside `doActionbarHudLayer()`, the hotbar's
  and the oxygen meter's home. Kiln moves, hides, scales, outlines and reads those two parts only inside their home. On a
  menu screen the hotbar stays where the game puts it, and the game's clicks on its slots land where they are drawn.
  Up to 0.2.0-dev.33.21 a moved hotbar was moved on the inventory screen too, beside its slots, and a click on it still
  went to the game's place. `SEEN`, `DRAWN` and the rectangle are the play HUD's. No other part is drawn by a menu screen:
  `ui_game_hud_parts_sigdb_test.py` checks both on every client build at hand (direct calls only).
- **Move and hide.** Just before the game closes the part's scope, Kiln adds the edit to the position of the scope's layout
  node (the game takes the position at the close). The game resets the position at the first touch of the next frame, so
  Kiln writes once after each reset. Hide moves the part 20000 units up and to the left.
- **Scale.** Right after the scope opens, Kiln pushes a transform on the part's drawing layer. Right after it closes, Kiln pops
  it. The game's text stays sharp. The part scales about the point of its rectangle nearest a screen edge (the thirds of the
  layer's clip area), or about its centre. A hidden part, or a scale of 1, pushes nothing. A pop only runs when the stack is
  exactly one above where it was at the push. If it is not, scale turns off for the session, and moving and hiding go on.
- **Fail safe.** The two hooks read one immutable copy of the edits: no lock, no allocation, no log line while the game draws.
  Every read and write of the game's memory goes through the guarded copies; a failed one turns the parts off, and `prepare`
  then answers without them and logs once. A transform pushed for a part is popped at the part's close, also when the parts
  turned off in between. Only the close of a tracked part reads the game's memory. A part whose close Kiln did not see by the
  end of the game's UI frame (the hooks went in between its open and its close) is dropped there; a transform pushed for it
  can no longer be popped as pushed, so scale turns off. `prepare` installs the hooks once; asking for either kind installs
  both, and scale is on wherever its feature resolved. `ui.game_hud_scale` can be off while `ui.game_hud_parts` is on, or
  turn itself off, and then a scale in an edit is accepted and applied as 1.
- **Hooks.** Through the Gate's function table: `ui.uiScopeOpen` AFTER, `ui.uiScopeClose` BEFORE and AFTER, `ui.gameUiFrame` AFTER
  (what "a UI frame" means for `DRAWN`). They go in with the close's AFTER first, then its BEFORE, the frame's end, and the
  open last, so that every part Kiln tracks has its close seen. The game's transform stack is called with
  `ui.uiPushTransform` and `ui.uiPopTransform`.
- **sigdb.** The constants come from patterns on the game's own instructions (`ui/scope.outline`, `ui/node.pos`, `ui/ctx.*`,
  `ui/dl.*`); `ui/xform.entry_size` (16) is a fixed value that `ui_game_hud_parts_sigdb_test.py` checks against the code.
  Both features resolve offline on all seven client builds Kiln has a record of, with the same constants on each (see
  [Builds](#builds)). `ui_game_hud_parts_sigdb_test.py` checks every build's record against its exe where the exe is at
  hand, and the layout's static anchors on 27234833.

Seen in a real game on client 27234833 (local test world, 2560x1440, driven through the debug bridge's hud_parts and hud_edit):

- `prepare` with both kinds from the pipe thread turns the hooks on, and the parts are `SEEN` with their rectangles one call later;
- move (vitals +300,+200; quests -400,+300), hide (compass), scale (hotbar 1.4, quests 0.7, the text stays sharp) and the
  outline (chat) show on screen, and an empty edit set puts every part back;
- the rectangle of a part that is edited itself is the same with and without its edit. A part inside another part read the outer
  part's edit in its rectangle (buffs `320.0, 287.8` instead of `20.0, 87.8` with vitals moved; shroud `-19296, -19944`
  instead of `704, 56` with the compass hidden); that is fixed, and a second run read `20.0, 87.8` and `704, 56` with the
  outer parts edited (vitals moved, buffs moved inside it, the compass hidden).

Not verified (kiln-core's half; the managed half is in [ui.md](../ui.md#the-games-own-hud-parts)):

- `LOOT`, `BOSS`, `NOTIFICATIONS` and `MULTITOOL` never showed in that test (a boss, a notification and a loot line were not
  on screen; `LOOT` and `MULTITOOL` are also not opened through `UiScopeOpen` with their hash on this build, see below);
- a controller, and any resolution other than 2560x1440;
- the five older client builds in a game (they resolve offline only);
- that `lootLogRoot` and `multiToolRoot` can be told by their hash. They are not, on any of the seven builds: the game opens
  those two nodes by wrapping an existing node (`0xa43910` on 27234833) and names them afterwards (`0x11fdef0`), so their
  hash is not passed to `UiScopeOpen` and is not in the exe. `LOOT` and `MULTITOOL` will probably never be `SEEN`. The other
  eleven parts, and the play HUD's space, have their hash in the game's code, followed by a call that reaches `UiScopeOpen`;
- whether `ui/node.rect` is parent-relative for the crosshair (not determined, above);
- the hotbar on the other menu screens since the fix, those that draw the Backpack through a pointer (Backpack and chest
  are checked, below); there the rule rests on static analysis of the seven client builds 26404966 to 27410447 and on unit tests;
- the anchor of a scale on a part that moves (the anchor is chosen from the part's last layout, which already holds the move);
- whether a part opened under another scope that is itself scaled stacks as intended (it pushes on the stack's top);
- that no other mod's hook on the same two game functions changes what Kiln sees;
- that the clip area the scale pivot is chosen in is the whole HUD space `parts` reports, which Kiln.Ui's mirror of the rule
  assumes (`GameHudPartsPlan.Pivot`: `ui_gamehud_parts_core.h`'s `auto_anchor` in managed code, pinned to it by a test), and
  that an inner part is placed in its outer part's frame.

## Builds

| Client | `ui.game_hints` | `ui.game_compass` |
|---|---|---|
| 26404966, 26430625 | off because the vector shift leaves `@ui/ActionHint.text` without a text flag capture | on |
| 27054636, 27063612, 27093864, 27234833, 27410447 | on (`ui/ActionHintDrawCall` also resolves on all seven client builds) | on |

| Client | `ui.game_hud_parts` | `ui.game_hud_scale` | `ui/UiScopeClose` | `ui/UiPushTransform` | `ui/UiPopTransform` |
|---|---|---|---|---|---|
| 26404966 | on | on | `0xa3ffa0` | `0x11c49d0` | `0x11c2780` |
| 26430625 | on | on | `0xa40080` | `0x11c4aa0` | `0x11c2850` |
| 27054636 | on | on | `0xa466d0` | `0x11f3440` | `0x11f11f0` |
| 27063612 | on | on | `0xa46640` | `0x11f3f20` | `0x11f1cd0` |
| 27093864 | on | on | `0xa46b90` | `0x11f34a0` | `0x11f1250` |
| 27234833 | on | on | `0xa46e00` | `0x11f39d0` | `0x11f1780` |
| 27410447 | on | on | `0xa46ed0` | `0x11f3c20` | `0x11f19d0` |

The HUD parts resolve offline on all seven client builds, with the same constants (`ui/scope.outline` 0x20, `ui/node.pos`
0x70, `ui/ctx.clip` 0x21d0, the transform stack at 0x21e0 / 0x4208 / 0x4210, `ui/dl.*` 0x3522c and 0x352d2). They were seen
in a game on 27234833, and the hotbar on 27410447 (0.2.0-dev.33.22, a hosted local world, 2560x1440, edits through the debug
bridge): in play it is drawn moved, hidden and scaled by 1.5. With it moved or hidden, the Backpack's own hotbar stays where
the game puts it, and so it does on a chest's screen with it moved, where a hover and a right click reach the slot that
is drawn there. An empty edit set puts it back.

A build where a name does not resolve keeps that feature off with the reason in kiln.log and the capability row.

## Not checked in a game

Neither feature has been seen in a running game. Read from the game's code and Greeneye's mods only:

- the entry shows the game's look with Kiln's label and glyph, on the inventory, chest and crafting screens;
- which bar is the "main" one on each screen (Kiln's rule: the most game entries in the last 250 ms);
- whether the play HUD itself draws a hint bar (for "looking at a chest" without a screen open), and what a mouse click on one
  of Kiln's entries does (it carries a copy of a game entry's action);
- the compass marks' place and scale at other UI scales and aspect ratios, and with the game's compass hidden by a setting.

Since 0.2.0-dev.32.13.

## Hide the play display

Since mod API 0.2.80 (0.2.0-dev.33.37), a mod can hide the play display on one client for a shot. The last hold to end brings
the display back. Dispose the hold to end the shot early. A timeout uses elapsed time. Leaving the
world, unloading the mod or a fault in its tick, scheduled work, event, network, render or UI handler
also releases its holds. Check `Ui.GameHud.PlayDisplay.Holders` for each owner, reason and expiry.

Kiln keeps its own overlay visible by default so that subtitles and skip hints can stay up.
`HideKilnOverlay = true` also hides overlay drawing callbacks, HUD panels and lines, non-interactive
windows, everyday toasts, markers and speech bubbles during play. Interactive windows, confirmations,
safety notices and the Kiln menu remain available. A mod drawing directly inside the game's play
display shares that display's opacity.

The hold is local. A 1.0 client can use it on a 33.x server. A 33.x client keeps its usual display
on a 1.0 server. A mod that wants to start a shot from the server can use an optional
[network channel](../network.md). Call `_shots.SendTo(player, new Shot(true))` on the server,
then send `new Shot(false)` to stop. For the host's own screen, call the same local handler directly.

```csharp
private sealed record Shot(bool Start);
private NetChannel? _shots;
private IDisposable? _hold;
public override void OnLoad() =>
    _shots = Network.Channel("mymod:shot", "1", required: false)
        .RegisterJson<Shot>((shot, _) => ShowShot(shot), NetDirection.ToClient);
private void ShowShot(Shot shot)
{
    _hold?.Dispose();
    _hold = null;
    if (!shot.Start) return;
    try { _hold = Ui.GameHud.HidePlayDisplay(new() { Timeout = TimeSpan.FromSeconds(15), Reason = "intro" }); }
    catch (KilnUnavailableException) { } // Keep the ordinary HUD on this client.
}
public bool StartShot(EntityId player) => _shots?.SendTo(player, new Shot(true)) == true;
```

The first hold asks `kiln.ui.gamehud` to tap `ui.playStateUiOpacity` on the UI thread. The 56-byte
table keeps the 40-byte prefix. The tap reads game memory only during a hold. It sets the outer
opacity to zero only for `Play` and `InGame`. The status bars and world HUD (including the stamina
ring, prompts, names and damage numbers) are drawn inside that scope. The game draws the respawn
screen separately. These paths have been checked in the client binaries. The visible result,
including transitions to chat, menus and dialogs, still needs an in-game check.

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Ui.GameHints.Set(id, hint)` / `Remove` / `Clear` → `Ui.GameHints.Get(id)` (new): the calling mod's own entry, or null.
- `Ui.GameCompass.Set(id, mark)` / `Remove` / `Clear` → `Ui.GameCompass.Get(id)` (new): the calling mod's own mark, or null.
- `Ui.GameHud.HidePlayDisplay(options?)` → `Ui.GameHud.PlayDisplay` (since mod API 0.2.80, 0.2.0-dev.33.37): `IsHidden`, `KilnOverlayHidden`, `HiddenUntil` and `Holders` (`Owner`, `Until`, `HideKilnOverlay`, `Reason`).

## Inventory signs and map border art

Since 1.0, `Ui.Inventory.SignWhen` takes a short rule on the client UI thread. Return a
`SlotSign` with a game image reference, corner and tint, or null. Match a template by
`slot.Item`, an instance by `ClientEntity`, or a location by `InventoryPage` and
`SlotIndex`. Keep the returned pass and dispose it to stop. The native Play layer uses
the last completed frame's slots. Signs can trail moving slots by a frame. They skip
covered slots, stale snapshots and the play hotbar.

`Ui.Inventory.Pointed` follows the mouse or the last focused occupied slot on a pad.
`OnPointedChanged` receives that slot after a game UI frame, and null on leaving.
Dispose the registration to stop watching. Set `GameHint.OnItemCard` to include a
bar hint in the game's additional hint rows while pointing at an item, including the
item card and chest. The ordinary screen, device and condition filters still apply.
The game has a fixed bar size. A full bar keeps the game's entries.

Keep a handle from `Ui.GameHud.Hide(GameHudPart.MapEdge)` to hide the world map's
edge art. The last handle's disposal restores it. This part has no movable rectangle. Layouts,
presets and `HidePlayDisplay` affect the play HUD and leave the map edge alone.
It shares the edge check with turned map canvases and leaves their own rules alone.
These changes are local, including with a 33.x server. Real-game input, alignment,
card placement and the border still need a client check.

Since 1.0, `Ui.GameHud.Hide(GameHudPart.ShroudMessage)` hides the message under the
Shroud timer, including the deadly Shroud warning. The timer and oxygen meter keep
drawing. Read `Seen`, `Drawn` and `IsHidden` with `Ui.GameHud.TryGetPart`. This part
has no layout rectangle. The last handle to close brings the warning back.
The change is local and still needs a check in a running client.

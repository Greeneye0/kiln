# The player's own HUD bars (`Ui.PlayerBars`, client)

Kiln.Ui, client only (namespace `Kiln`). `Ui.PlayerBars` tells a client mod where the game drew each of the local
player's own bars (health, mana, stamina and the focus bar) in the latest UI frame, at the current resolution, UI scale
and HUD layout, whether it drew it at all, and the bar's value and max. It also sets the game's own tick marks per bar,
and plays the HUD's own focus-full cue. Since 0.2.0-dev.32.37 (GitHub #259). `Ui.ShieldBars` draws shields (absorbs) on
health bars: the player's own and the over-head bars of other players and creatures ([below](#shields-on-health-bars-uishieldbars)).
Since 0.2.0-dev.33.5 the C table can also move, reorder, hide and recolour the health, mana and stamina bars, tint the panel
behind them and make the status list grow upward ([below](#moving-reordering-hiding-and-recolouring-the-bars-set_bar_edits)); that
part has no public managed side. Kiln.Ui itself uses it as owner 0: the HUD page's editor and the player's saved layout
([ui.md](../ui.md#the-players-own-bars-in-the-hud-editor)).

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_ui_playerbars.h` (`kiln.ui.playerbars` v1) |
| Core service | `native/core/src/services/ui_native_playerbars.cpp`, `ui_playerbars_core.h`; the bar edits' rules in `ui_playerbar_edits_core.h` |
| Managed | `managed/services/Kiln.Ui/PlayerBars.cs` (`Ui.PlayerBars`, `PlayerBar`, `PlayerBarAnchor`); `ShieldBars.cs` (`Ui.ShieldBars`, the Kiln channel `kiln:shields`); `PlayerBarEdits.cs`, `HudBars.cs`, `HudBarsEditor.cs`, `HudBarsArrange.cs`, `PageHud.Bars.cs` (the player's saved layout and the HUD editor, internal: `set_bar_edits` as owner 0) |
| TestKit | `managed/Kiln.TestKit/Fakes/UiPlayerBars/UiPlayerBarsFake.cs` (`KilnHarness.UiPlayerBars`) |
| Sigdb | `sigdb/symbols/client.d/ui-player-bars.json` (features `ui.player_bars`, `ui.focus_full_cue`); `ui-shield-bars.json` (`ui.shield_bars`, `ui.shield_overhead`); `ui-player-bar-edits.json` (`ui.player_bar_edits`, `ui.player_bar_panel`) |
| gameFunctions | `ui.resourceBar` (before/after), `ui.hudEventPost` (call), `ui.hudStatus` (the panel's tap), all internal; the bar edits also use `ui.uiScopeOpen` (after), `ui.uiScopeClose` (before, after) and `ui.uiPushTransform` / `ui.uiPopTransform` ([game-hud.md](game-hud.md)) |
| Tests | `native/core/tests/test-ui-playerbars.sh` (with `ui_playerbar_edits_test.cpp`); `native/core/tests/test-ui-values.sh` (`ui_native_playerbars_test.inc`); `native/services/ui/tests/game_functions_pilot_test.cpp` (`test_playerbars_gf`, `test_playerbars_edits_gf`); `native/services/ui/tests/ui_playerbars_sigdb_test.py`; `native/core/tests/ui_player_bar_edits_sigdb_test.py`; `native/spikes/devbridge/tests/bars_test.cpp`; `managed/tests/Kiln.Ui.Tests/PlayerBarsTests.cs`; `managed/tests/Kiln.TestKit.Tests/UiPlayerBarsFakeTests.cs` |

Capability rows: `ui.player_bars` (`Ui.PlayerBars.Available`, reason in `Ui.PlayerBars.UnavailableReason`),
`ui.focus_full_cue` (`Ui.PlayerBars.PlayFocusFullCue`), and the shields' `ui.shield_bars` (`Ui.ShieldBars.Available`,
reason in `Ui.ShieldBars.UnavailableReason`) and `ui.shield_overhead` (`Ui.ShieldBars.OverheadAvailable`), and, since 0.2.0-dev.33.5,
`ui.player_bar_edits` and `ui.player_bar_panel` (`set_bar_edits`): sigdb features
the core reports on a game client (unavailable: `symbol-missing` naming the symbol), so `Capabilities.Is` answers them
and KILN121 takes each `Available` as the guard of its row. Measured on clients 26430625, 27054636, 27063612, 27093864
and 27234833 by static analysis; not yet seen in a running game.

## How the game draws the bars

The game draws all four bars with one resource bar widget. The HUD status pass draws health, then mana and stamina
(each can be left out: the HUD hides a bar), and a separate pass draws the focus bar (only with a weapon that has a
special ability). Each bar has its own style in the UI bundle; the widget lays the bar out and returns its rectangle.
Kiln reads that rectangle when the widget returns, so it is exactly where the game drew the bar, wherever the layout
put it. The screen rectangle is the canvas rectangle through the UI frame's viewport and pixels per unit, as for
[enemy bars](enemy-bars.md).

## Reading the anchors (`TryGet`, `CopyAll`)

```csharp
if (Ui.PlayerBars.TryGet(PlayerBar.Focus, out var focus) && focus.IsVisible && focus.HasScreenRect)
{
    var topLeft = focus.ScreenPosition;
    var size = focus.ScreenSize;
    Log.Info($"{focus.DisplayName} {focus.Value}/{focus.Max} at {topLeft.X},{topLeft.Y} size {size.X}x{size.Y}");
}
```

`TryGet` and `CopyAll` copy value structs: no allocation, so they are fine inside a per-frame overlay. `IsVisible` is
false for a bar the game did not draw in the latest UI frame (a menu covers the HUD, the HUD leaves the bar out);
`WasSeen` stays true with the last rectangle drawn. `Frame` (on each anchor and `Ui.PlayerBars.Frame`) is the UI frame
counter. A client world change forgets the bars.

```csharp
Span<PlayerBarAnchor> bars = stackalloc PlayerBarAnchor[4];
ulong frame = Ui.PlayerBars.CopyAll(bars);
var mana = bars[(int)PlayerBar.Mana];
Log.Info($"frame {frame}: mana ticks every {mana.GameTickSpacing} (the selected spell's cost)");
```

## Tick marks (`SetTickSpacing`)

The widget draws tick marks across a bar at every multiple of one spacing. In the game itself **only the mana bar has
ticks** (one per cast of the selected spell: the spell's mana cost); health, stamina and focus never get any, and there
are no major ticks (no "every 100, a bigger one every 5" pattern exists in the widget on any measured build).
`SetTickSpacing(bar, spacing)` draws those same ticks on any of the four bars at every multiple of `spacing`, in the
bar's value units; `0` draws none (it also hides the mana bar's).

```csharp
// one segment per special when a special costs 25 focus
if (Ui.PlayerBars.Available)
    Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 25);
// back to the game's own
Ui.PlayerBars.ClearTickSpacing(PlayerBar.Focus);
```

Kiln writes the spacing into the bar only while the game draws it and puts the game's own value back as soon as the
widget returns (also when the draw fails): no game state changes. A spacing that would put more than 512 ticks on the
bar (finer than max / 512) draws none and the anchor reports `TickSpacing` 0: the widget steps across the bar in float
increments, and a much finer step would never reach the end and hang the game. Spacings are kept per mod; the most recent mod's applies, and a mod's go when it
clears them or unloads. `GetTickSpacing(bar)` returns the one that applies (null: the game's), and each anchor reports
the spacing drawn (`TickSpacing`, `TickSpacingSet`) and the game's own (`GameTickSpacing`).

## The HUD's focus-full cue (`PlayFocusFullCue`)

The game's "focus full" feedback is three separate things, and only two of them are events:

- **The HUD's focus-full sound.** When focus reaches its max, a watcher in the HUD posts a "focus full" HUD event; the
  focus bar takes it and plays its focus-full sound. `PlayFocusFullCue()` posts the same event, so the focus bar plays
  its own sound in the next UI frame. It changes no value. A cue the HUD does not take within about 120 UI frames (no
  HUD) is dropped.
- **The weapon glow and its sound.** A different notification, sent by the game's focus update:
  [special-ability.md](special-ability.md) (`Abilities.SpecialAbility.FireLocal`).
- **The bar's full pulse.** Not an event: the widget draws it whenever the bar's value is at its max. No call can make a
  bar that is not full look full.

```csharp
if (Capabilities.Is(Ui.PlayerBars.CueCapability))
    Ui.PlayerBars.PlayFocusFullCue();
```

## A "ready" cue at your own cost

GitHub #259's case: a mod makes specials cheaper than a full bar and wants the bar to show how many fit, and the game's
own "ready" feedback when one more fits. Ticks at the cost segment the bar; when focus crosses the next multiple of the
cost, `FireLocal` plays the weapon glow and its sound and `PlayFocusFullCue` the HUD's sound:

```csharp
const int Cost = 50;  // what a special costs with your mod
int _lastFocus;

public override void OnLoad()
{
    if (Ui.PlayerBars.Available)
        Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, Cost);
}

// call from your per-frame overlay or a client tick handler
void CheckReady()
{
    if (!Ui.PlayerBars.TryGet(PlayerBar.Focus, out var focus)) return;
    bool crossed = focus.Value / Cost > _lastFocus / Cost && focus.Value < focus.Max;  // at max the game does its own
    _lastFocus = focus.Value;
    if (!crossed) return;
    if (Abilities.SpecialAbility.Available)
        Abilities.SpecialAbility.FireLocal();  // the weapon's glow and its sound
    if (Capabilities.Is(Ui.PlayerBars.CueCapability))
        Ui.PlayerBars.PlayFocusFullCue();      // the HUD's focus-full sound
}
```

All of it is client side and presentation only, so it works on any server, a vanilla one included. The game still plays
its own feedback when the bar reaches its max.

## Shields on health bars (`Ui.ShieldBars`)

A shield (an absorb, temporary health) shows on a health bar as a segment of its own colour right after the current
health. Its width is the remaining pool divided by maximum health, up to the whole bar. If it would overflow,
it covers the end of the health fill. This applies to the player's HUD and to overhead bars on other players
and creatures. The segment shrinks as the shield absorbs damage.

- **Statuses.** Every status with an `absorbs` pool shows what is left of it on its holder ([blocks.md](../modding/blocks.md),
  Shields): it starts full, shrinks as hits take from it, and goes when it is used up or the status ends. `absorbs.color`
  sets its colour.
- **Your own shield logic.** `Ui.ShieldBars.Set(entity, amount, color)` shows a value; `amount` 0 (or `Clear`) takes it off.
  It only changes what the bar shows. Values are kept per mod and entity and go when your mod unloads or changes worlds.
  A shield stays through death. Since 1.0 the server clears a player's shields when they leave.
  A 33.x client receives the updated amounts too. A 33.x server keeps the old shields until the mod clears
  them, unloads or changes worlds.
- **Who sees what.** On a server (dedicated or host) every value goes to every Kiln client on the Kiln channel
  `kiln:shields` (changes at most every 3rd step, everything to a client once it is ready); only the server sends, so no
  client sets another's shield. On a joined client, `Set` shows on that client only. A vanilla client sees none.
- **Several shields.** An entity shows the sum of every status's and mod's shield, in the colour of the largest.
  `Ui.ShieldBars.Get(entity)` / `TryGet` read what this side shows.

```csharp
// a ward the mod keeps itself, shown in gold on whoever has it
void ShowWard(EntityId who, int wardLeft) =>
    Ui.ShieldBars.Set(who, wardLeft, new Color(255, 200, 90));

void WardEnded(EntityId who) => Ui.ShieldBars.Clear(who);
```

At 1,000 of 1,000 HP a 30-point shield covers the last 3% of the bar. At 500 HP it runs from 50% to 53%.
Since 0.2.0-dev.32.38, a positive pool gets at least two pixels on a measured bar (1% until the first HUD
measurement). The reported points stay exact. The client retries failed updates and clears on the next tick.

Kiln applies the shield colour at full strength to a private copy of the HUD rising style or overhead trail style.
It restores the bar after each draw, even on failure. Normal trails return when the shield runs out. See
“Shields on health bars” in `docs/re/game-ui.md` for the widget layout.

`Ui.ShieldBars.Available` is true on a game client whose health bar fields are measured (sigdb feature
`ui.shield_bars`), `OverheadAvailable` for over-head bars (`ui.shield_overhead`); an unknown game build draws none and
says why in `UnavailableReason`. `PlayerBarAnchor.Shield` reports the shield drawn on the health bar in that frame.
At most 512 entities draw a shield at once; a server sends and a client keeps at most `Ui.ShieldBars.MaxEntities`.

## Moving, reordering, hiding and recolouring the bars (`set_bar_edits`)

Since 0.2.0-dev.33.5. The C table has it (no public managed `Ui.PlayerBars` member; Kiln.Ui's HUD editor calls it as owner 0, and the
debug bridge's `bars_state` and `bars_edit` drive it, [devbridge.md](../devbridge.md)). The table grew by one function, `set_bar_edits(owner, edits, count,
layout)` (88 bytes, was 80; callers check `header.size`):

- **`KilnUiPlayerBarEdit`**, one per bar (health, mana or stamina; the focus bar cannot be edited): `bar`, `flags`, `dx`, `dy` and
  five colours `fill`, `empty`, `fill_end`, `damage`, `heal` as `0xRRGGBBAA`. What the edit says is what its flags set:
  `PLACE_SET` makes `dx`, `dy` (UI units added to the bar's position, right and down, at most 4000 either way) and `HIDDEN` the
  owner's word for the bar's place (without it they must be 0 and clear, else `INVALID_ARGUMENT`); a colour is used only when
  its flag (`FILL_SET` ... `HEAL_SET`) is set.
- **`KilnUiPlayerBarsLayout`**, optional: `order` (a permutation of 0, 1, 2, the bars from the top down, used with
  `ORDER_SET`; without it it must be 0, 0, 0), `flags` (`ORDER_SET`, `PANEL_COLOR_SET`, `STATUS_SET`, `STATUS_UP`) and `panel`
  (`0xRRGGBBAA`, read only with `PANEL_COLOR_SET`). `STATUS_SET` says the status list's direction is this owner's word:
  with `STATUS_UP` it grows upward, without it it stays the game's (`STATUS_UP` alone is `INVALID_ARGUMENT`).
- **Owners.** Every owner has its own set: a call replaces that owner's set, `count` 0 with a NULL layout (or a set that says
  nothing) drops it, and it goes when the owner unloads (as for `set_tick_spacing`). A dead owner gets `REVOKED`; at most 32
  mod owners have a set (`MAX_EDIT_OWNERS`), then `BUFFER_TOO_SMALL` (owner 0 always has room). A refused call leaves the owner's earlier set as it was.
- **The merge**, per field (each bar's placement, each bar's five colours, the order, the panel's colour, the status list's
  direction): owner 0 (Kiln itself) wins where it has the field set, else the most recently set mod owner that has it, else the
  game's own. Owner 0 is the player's saved layout and the HUD editor while it holds the arrangement lease (the lease lives in
  Kiln.Ui, which writes as owner 0): a mod's call never moves a bar the player has placed, and the mod's set takes over again
  when Kiln clears its own. A bar placed by owner 0 and recoloured by a mod gets both. The detours read the one merged snapshot.
- `UNAVAILABLE` means nothing could be installed on this build (not a client, or neither sigdb feature resolved); `OK` can mean
  only one of the two kinds works: `prepare` reports in `status->edits` which (`KILN_UI_PLAYERBARS_EDITS_BARS`, `_PANEL`; 0 until
  the first call that sets anything installed them; bits 8..15 are the number of owners with a set) and `status->reason` says
  which kind is off and why (for example `ready; ui.player_bar_panel is off: ...` when the panel's call site does not resolve on
  the build; the same line is in kiln.log, once). Clearing needs no install. The hooks go in at that first call, on the calling thread (the first hook briefly stops the
  game's other threads, as for the HUD parts: call it from the tick or UI thread).

The method is EMF's HUD editor (MIT, EMF contributors; see [CREDITS.md](../../../CREDITS.md)). The HUD's status pass opens the
scope `vitalBars` and calls the one resource bar function for each bar inside it; Kiln acts only inside that scope and only on
the three bars.

- **Move.** Before the game draws a bar, Kiln pushes a translation by (dx, dy) on the transform stack of the layer the HUD draws
  into (the game's own `UiPushTransform`), and pops it right after the draw. The bar, its fill and its end mark move together.
  Kiln adds the same offset to the rectangle the game returns for the bar: the dark panel behind the bars is laid out from those
  rectangles, so the bar's piece of the panel follows it while it stays inside the panel's area (a bar moved far away is drawn
  without its piece). `copy` reports the moved rectangle, where the bar is drawn, and `KILN_UI_PLAYERBAR_SNAP_EDITED` when a
  move or colour edit was applied to the bar in the frame the rectangle is from. The offset is in the layer's units: under a
  transform the game itself pushed (a HUD part's scale) it goes through that scale.
- **Hide.** The same translation, 20000 units up and left (as the HUD parts do). A hidden bar is not reported as visible by
  `copy`: its row keeps the rectangle and the flags (`EDITED` as they were) of the last frame it was drawn in view, and the
  hidden draws are not published. A hidden bar leaves no hole: the bars that stay close up (see order).
- **Order.** The bars are stacked in `order` from the top of the topmost bar the game drew, each next one below the last with
  the game's own gap (measured between the first two bars drawn, 6 units when fewer are). The stacking uses the game's
  rectangles of the frame before (the bar function lays itself out at the call), so the first frame after a change, and the
  frame a bar the game leaves out while full (stamina) comes back in, show the bar where the game has it. An order of 0, 1, 2
  with no hidden bar changes nothing.
- **Colours.** The game's colours of a bar are one block of six (frame, empty, fill, end of the fill, damage, heal), each a
  `0xAABBGGRR` value and an intensity. Kiln gives the game's bar function a private copy with the colours set; the intensity is
  always the game's and the alpha is the game's unless the colour has one (**an alpha of 0 keeps the game's alpha**: the game
  blinks and fades a bar through alpha and intensity, so a colour with `ff` fixes it). With `fill` set and `fill_end` not, the
  end is the fill lightened 40 percent toward white. The frame colour is not edited (it is the panel's tint, below). The game's
  own block, in the UI bundle, is never written. **Shields**: the health bar's shield (`set_own_shield`) is drawn in the style's
  last colour (heal) of the same private copy, so a shield and a colour edit work together; while a shield is drawn, the heal
  colour of that bar is the shield's.
- **Panel.** The dark panel is tinted by health's frame colour, passed by value to the game's call that opens the panel's layer.
  Kiln arms a swap when `vitalBars` closes (health's bar ran in the frame and `PANEL_COLOR_SET`) and replaces that one argument
  at the call (a mid-function tap on the call, `ui/VitalPanelCall`), only when it is exactly health's frame colour read in this
  frame and the other arguments are the panel's (the unused argument 0, the enable byte 1, no rectangle). Anything else counts a
  miss and leaves the call as it is. Nothing in the game's memory is written.
- **Status list.** With `STATUS_UP`, the status effects list (`buffDebuffParent`) grows upward from the bottom of the food icons
  (`foodIconParent`): Kiln pushes a translation of (food column height - list height) when the list's scope opens and pops it
  after its scope closes, from last frame's layout, held so that the list stays on the screen (its top first). A list that is
  not on the screen at all as the game has it (the HUD part `BUFFS` hidden) is left alone: EMF's clamp would bring it back. The
  tracking lives with the bar edits, not with the HUD parts: those are the 13 outermost scopes of the HUD, and these two scopes
  are inner ones of `buffRow` (EMF's notes; not read from the game's code here), so adding them to the part table would add two
  parts nobody can edit; and the two features install and fail separately. With the HUD part `BUFFS` edited at the same time
  the two do not fight: the part moves or scales `buffRow` (a layout number and a transform), the list's translation is pushed
  inside it and goes through its scale, and the list's rectangle of the frame before already holds the part's move.
- **Fail safe.** The hooks read one immutable copy of the edits (no lock, no allocation, no log line while the game draws). A
  translation is popped right after the bar's call or the list's close whatever happens, and only when the stack stands exactly
  one above where it was at the push; a scope whose close was never seen, and a bar whose after-call never ran, are dropped at
  the end of the UI frame. A stack that does not match turns moving, hiding, ordering and the status list off for the session
  (colours and the panel go on); a failed read or write of the game's memory turns everything off. A read that fails never
  leaves a push behind. Each is logged once in kiln.log (the row `ui.player_bar_edits` then reports off).
- **sigdb.** `ui-player-bar-edits.json`: the call site `ui/VitalPanelCall` (in the HUD status pass, `ui/HudStatus`), with its
  site contract, and `ui/UiLayerOpen` captured from its call; everything else is the player bars' and the HUD parts' constants.
  `ui.player_bar_edits` needs the HUD parts' scope and transform constants and functions; `ui.player_bar_panel` needs the call
  site and works without the transform functions. Each feature can be off with the other on. All seven client builds
  (26404966, 26430625, 27054636, 27063612, 27093864, 27234833 and Hotfix 9 27410447) resolve both features and pass the
  site contract offline (`sigdb_check.py --fptool`, `ui_player_bar_edits_sigdb_test.py`). Both HUD parts rows
  (`ui.game_hud_parts`, `ui.game_hud_scale`) must be on too: the gate functions the taps use (`ui.uiScopeClose`,
  `ui.uiPushTransform`, `ui.uiPopTransform`) are held by those rows; if `ui.game_hud_scale` is off, `ui.player_bar_edits`
  refuses cleanly while `ui.player_bar_panel` can still run on its own.

```c
/* the C table, as a native mod or the debug bridge uses it (Kiln.Ui's own use of it is internal) */
KilnUiPlayerBarEdit health = {
    .bar = KILN_UI_PLAYERBAR_HEALTH,
    .flags = KILN_UI_PLAYERBAR_EDIT_PLACE_SET | KILN_UI_PLAYERBAR_EDIT_FILL_SET,
    .dx = 0,
    .dy = 40,
    .fill = 0x2040a000,
};
KilnUiPlayerBarsLayout layout = {
    .order = {1, 0, 2},
    .flags = KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET | KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET,
    .panel = 0x20406080,
};
api->set_bar_edits(owner, &health, 1, &layout);
```

## Only a client can prove

Static analysis and host tests prove the sites, the bar each style is, the tick fraction and the HUD event type on
every measured build, and the logic around them. Shields: only a running client shows the segment's look on the HUD and
over-head bars.

**Bar edits in a running game.** On client 27234833, moving, reordering, hiding, the five bar colours, panel tinting and
two-owner merging were seen in a game. Still unproven in a running game (static analysis and fake-game host tests only):
the status list growing upward (`STATUS_UP`), stamina drawn inside the vital-bars block, Hotfix 9 (client 27410447) and
the older client builds in-game, the shield's rising colour combined with a colour edit, a HUD part (`vitals` or `buffs`
scaled or moved) composing with bar edits, and the panel's tint argument in frames where the game blinks or fades health.
The call site's contract holds on all seven client exes by `sigdb_check.py --fptool`. Only a running game client shows that
the rectangles match the bars on screen at every resolution, UI scale and HUD layout, that the ticks look right on the
focus bar, and that the cue plays the sound.

## Offline unit tests (`Kiln.TestKit`)

```csharp
using var h = new KilnHarness();
h.Step();
h.Run(() => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 25));
h.UiPlayerBars.Frame(new FakePlayerBar
{
    Bar = PlayerBar.Focus,
    CanvasPosition = new System.Numerics.Vector2(40, 630),
    Value = 40,
    Max = 100,
});
var focus = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out var a) ? a : default);
Assert.Equal(25f, focus.TickSpacing);
```

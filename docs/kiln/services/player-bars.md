# The player's own HUD bars (`Ui.PlayerBars`, client)

Kiln.Ui, client only (namespace `Kiln`). `Ui.PlayerBars` tells a client mod where the game drew each of the local
player's own bars (health, mana, stamina and the focus bar) in the latest UI frame, at the current resolution, UI scale
and HUD layout, whether it drew it at all, and the bar's value and max. It also sets the game's own tick marks per bar,
and plays the HUD's own focus-full cue. Since 0.2.0-dev.32.37 (GitHub #259). `Ui.ShieldBars` draws shields (absorbs) on
health bars: the player's own and the over-head bars of other players and creatures ([below](#shields-on-health-bars-uishieldbars)).

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_ui_playerbars.h` (`kiln.ui.playerbars` v1) |
| Core service | `native/core/src/services/ui_native_playerbars.cpp`, `ui_playerbars_core.h` |
| Managed | `managed/services/Kiln.Ui/PlayerBars.cs` (`Ui.PlayerBars`, `PlayerBar`, `PlayerBarAnchor`); `ShieldBars.cs` (`Ui.ShieldBars`, the Kiln channel `kiln:shields`) |
| TestKit | `managed/Kiln.TestKit/Fakes/UiPlayerBars/UiPlayerBarsFake.cs` (`KilnHarness.UiPlayerBars`) |
| Sigdb | `sigdb/symbols/client.d/ui-player-bars.json` (features `ui.player_bars`, `ui.focus_full_cue`); `ui-shield-bars.json` (`ui.shield_bars`, `ui.shield_overhead`) |
| gameFunctions | `ui.resourceBar` (before/after), `ui.hudEventPost` (call), both internal |
| Tests | `native/core/tests/test-ui-playerbars.sh`; `native/core/tests/test-ui-values.sh` (`ui_native_playerbars_test.inc`); `native/services/ui/tests/game_functions_pilot_test.cpp` (`test_playerbars_gf`); `native/services/ui/tests/ui_playerbars_sigdb_test.py`; `managed/tests/Kiln.Ui.Tests/PlayerBarsTests.cs`; `managed/tests/Kiln.TestKit.Tests/UiPlayerBarsFakeTests.cs` |

Capability rows: `ui.player_bars` (`Ui.PlayerBars.Available`, reason in `Ui.PlayerBars.UnavailableReason`),
`ui.focus_full_cue` (`Ui.PlayerBars.PlayFocusFullCue`), and the shields' `ui.shield_bars` (`Ui.ShieldBars.Available`,
reason in `Ui.ShieldBars.UnavailableReason`) and `ui.shield_overhead` (`Ui.ShieldBars.OverheadAvailable`): sigdb features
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
health, as long as the shield in health points (against the bar's max). When it does not fit before the bar's end it sits
at the end and covers the last of the health, so the bar reads "full, and this much of it is shield". It is drawn on the
local player's own HUD health bar and on the over-head bars of other players and creatures.

- **Statuses.** Every status with an `absorbs` pool shows what is left of it on its holder ([blocks.md](../modding/blocks.md),
  Shields): it starts full, shrinks as hits take from it, and goes when it is used up or the status ends. `absorbs.color`
  sets its colour.
- **Your own shield logic.** `Ui.ShieldBars.Set(entity, amount, color)` shows a value; `amount` 0 (or `Clear`) takes it off.
  It is display only: it changes no damage. Values are kept per mod and entity and go when your mod unloads.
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

Kiln draws a shield with the health bar's rising segment. It gives the widget a private copy of the style with the
shield colour at full strength. At 1,000 of 1,000 HP, a 30-point shield covers the last 3% of the bar. At 500 HP
it runs from 50% to 53%. Kiln restores the bar after each draw, even on failure. When the shield runs out, the normal
damage and healing trails return. The client retries failed shield updates and clears on the next tick.

For over-head bars Kiln calls the game's fill helper with the fill and trail width and a copy of the colour block with
the shield colour in the trail slot. Both kinds of bars keep the game's texture, rounded ends and highlight. See
“Shields on health bars” in `docs/re/game-ui.md` for the widget layout.

`Ui.ShieldBars.Available` is true on a game client whose health bar fields are measured (sigdb feature
`ui.shield_bars`), `OverheadAvailable` for over-head bars (`ui.shield_overhead`); an unknown game build draws none and
says why in `UnavailableReason`. `PlayerBarAnchor.Shield` reports the shield drawn on the health bar in that frame.
At most 512 entities draw a shield at once; a server sends and a client keeps at most `Ui.ShieldBars.MaxEntities`.

## Only a client can prove

Static analysis and host tests prove the sites, the bar each style is, the tick fraction and the HUD event type on
every measured build, and the logic around them. Shields: only a running client shows the segment's look on the HUD and
over-head bars. Only a running game client shows that the rectangles match the bars
on screen at every resolution, UI scale and HUD layout, that the ticks look right on the focus bar, and that the cue
plays the sound.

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

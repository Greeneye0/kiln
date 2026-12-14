# kiln.client.game_input / `GameInput`: the local player's game actions

Read and change the local player's game actions at the point where the game client has already resolved its own input:
after its key bindings, controller mapping and menu handling, before the simulation and the input message use it. So a
mod gets rebinding, controllers and the game's own menu rules for free, and nothing polls the keyboard (no
`GetAsyncKeyState`). A mod can press or release an action for one input sample, or let Kiln repeat a press at an
interval: hold-to-repeat attacks, a bow that releases itself when fully drawn, in a few lines.

**Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28).** Asked for by the Combat And Attack Tweaks author (its "Hold to Light
Attack" sites 19 and 20 and its user32 polling become Kiln's; [porting note](../modding/catt-porting-input.md)). Bound on
game client 26430625 (sigdb features `client.input_observation` and `client.game_input_sites`). Client only. **Not checked in a
real game yet:** a read-only sigdb test on the exe, host tests of the rules (ASan, UBSan, TSan), the capability row's host
tests and C# tests over a stand-in table cover it. Tell us what you see.

Kiln provides the mechanism; which actions to press, when and how often is the mod's choice. Players see nothing new
without a mod that uses it.

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_client_game_input.h` (`kiln.client.game_input` v2, in-core; v2's `hold` since 0.2.0-dev.32.16) |
| Native | `native/core/src/services/client_game_input.cpp` (rules), `client_game_input_service.cpp` (hooks, gates, table), `client_input.cpp` / `client.cpp` (the shared observation link) |
| Managed | `managed/services/Kiln.Client/GameInput.cs`: `GameInput`, `GameAction`, `GameInputSample`, `GameInputHandler` |
| sigdb | `sigdb/symbols/client.d/client-input.json` (`client.input_observation`), `client-game-input.json` (`client.game_input_sites`), `client-actionbar.json` (`client.actionbar_input`, since 0.2.0-dev.32.16) |
| Game side | [docs/re/game-input.md](../../re/game-input.md) |
| Tests | `native/core/tests/test-client-game-input.sh` (asan, tsan), `test-caps.sh`; `tools/sigport/tests/test_client_game_input.py`, `test_client_actionbar_input.py`; `managed/tests/Kiln.Api.Tests/GameInputTests.cs` |

## C#

```csharp
using Kiln;

if (!GameInput.Available) { Log.Info(Capabilities.Why("client.game_input")); return; }

// Hold left mouse with a melee weapon: light attacks every 120 ms instead of the heavy attack.
var repeat = GameInput.Repeat(GameAction.PrimaryAttack, TimeSpan.FromMilliseconds(120),
    () => GameInput.IsHeld(GameAction.PrimaryAttack) && holdToRepeat);

// A bow that lets go by itself once fully drawn (the player keeps holding to draw the next one).
var autoRelease = GameInput.OnSample((ref GameInputSample s) =>
{
    if (s.HeldKind == ActionKind.Bow && s.BowFullyDrawn && s.IsHeld(GameAction.PrimaryAttack))
        s.Release(GameAction.PrimaryAttack);
});
```

| Member | Does |
|---|---|
| `GameInput.Available` | a game client with a local player, the game's input sites resolved here (row `client.game_input`) |
| `GameInput.IsHeld(action)` | held at the last sample, as the game sampled it; false when there is no fresh sample (250 ms) of the live client world. Any thread, never throws |
| `GameInput.WasPressed(action)` | held at the last sample and not at the one before it in the same world. Any thread, never throws |
| `GameInput.HeldItem` | `ItemId?`: the item held at the last sample (any item, from the game's own held item); null when nothing is held, without a fresh sample (250 ms) or where `Available` is false. Any thread, never throws. Since 0.2.0-dev.32.17 |
| `GameInput.OnSample(handler)` | calls `handler(ref sample)` at each sample while the gates are open, on the game's main thread, until the returned handle is disposed or the mod unloads; five throws in a row remove it |
| `GameInput.Repeat(action, interval, whileHeld = null)` | presses `action` for one sample, releases it until `interval` (at least 50 ms) after that press, presses again, while `whileHeld` is true (default: the action itself is held) and the gates are open; ends when disposed, when the world ends (it belongs to the world of its first sample) or when the mod unloads |
| `GameInputSample.Player` | the local player |
| `GameInputSample.HeldKind` | `ActionKind?` of the held item: Melee, Bow, Tool (axes and pickaxes; also the fishing rods, instruments and camera, which share the axes' equipment slot), or null (`ActionKind` is in Kiln.Api: no Kiln.Combat reference needed) |
| `GameInputSample.HeldItem` | `ItemId?` of the held item at this sample, of any kind (not only what `HeldKind` names); null when nothing is held. `Items.Get(id)` gives its name. Since 0.2.0-dev.32.17 |
| `GameInputSample.BowFullyDrawn` | a bow draw has reached its effective charge duration (`ActionSpeed` included) |
| `GameInputSample.IsHeld(action)` | the action as the game sampled it, before any handler |
| `GameInputSample.Press(action)` / `Release(action)` | down / up for this sample; the later call wins, also across handlers (they run in the order they subscribed); only inside the sample's own handler call |

`OnSample` and `Repeat` throw `InvalidOperationException` on a dedicated server, where the row is off, outside mod code,
when the mod is unloading, or with 64 subscriptions (both kinds together) already; `Repeat` throws
`ArgumentOutOfRangeException` for a value that is not a `GameAction`.

## The actions

Each action is a set of the game's own `PlayerInputType` bits. "Down" bits mean its input is held; the "family" adds the
bits the game derives from that input. `IsHeld`: any down bit. `Press`: clear the family, set the down bits. `Release`:
clear the family.

| `GameAction` | Down | Family adds | Default input (as the game maps it) |
|---|---|---|---|
| `PrimaryAttack` | `MainhandAction`, `RangedCombatShoot`, `RangedCombatShoot_Tap` | `MainhandAction_Tap`, `_Hold`, `_Release` | left mouse: light attack, tool swing, bow shot |
| `SecondaryAttack` | `RangedCombatArm` | - | right mouse: aim with a bow or staff |
| `Block` | `Block` | - | block |
| `Dodge` | `Evade` | - | dodge |
| `Jump` | `Jump` | - | jump |
| `Interact` | `ContextualAction` | `ContextualAction_Tap`, `_Hold` | interact (E) |
| `Sneak` (since 0.2.0-dev.32.37, `KILN_GAME_ACTION_SNEAK` 6) | `Sneak` | - | sneak (the key as held, before the game's own toggle setting; character flight sinks while it is held) |
| `Sprint` (since 0.2.0-dev.33.4, `KILN_GAME_ACTION_SPRINT` 7) | `Sprint` | - | sprint (the key as held; character flight is faster while it is held) |

A press written for one sample has no `_Hold`: the game's heavy attack comes from holding, so one-sample presses are
light attacks. The list may grow (append only). `Sneak`'s and `Sprint`'s bits are named, not numbered: `PlayerInputType` bits 55
and 53 on client 26430625 and older, 56 and 54 from client 27054636 (server 27054986) on (kiln.types resolves them). Kiln.Rules' flight keys press `Jump`
and `Sneak` as Kiln's own subscriber (no mod owner; [rules.md](rules.md) "Take-off: Jump or the flight key"), and, with a build
tool out, `Sneak` and `Sprint` from Kiln's own sink and fast keys (rules.md "Sinking and flying fast with a build tool out").

## When handlers run: the gates

Reading is never gated: the game's sample is already menu-aware. Handlers and repeats run, and Kiln writes, only on the
local gameplay path, from Kiln's existing input state read at each client world step:

| Gate | Closed when |
|---|---|
| world | no world in play (main menu, loading) |
| game screens | any game screen other than the in-game HUD: the pause menu, settings, the tabbed menu, the map, inventory, chests, crafting, dialogs, the text chat (kiln.ui's `hud_screen` is not 1) |
| Kiln's UI | Kiln's menu shows, or a Kiln window captures input (kiln.ui's `menu_open`, `capturing`) |
| focus | the game window is not the foreground window |

Without kiln.ui's screen state (kiln-ui.dll missing or its feature `ui.screens` off on the build) handlers never run
(kiln.log says so once). The gates are read one step before the sample.

## Stale presses

When the game skips its input writer for a step (blocked input), its input message still sends the record as last
written. Kiln clears the bits it pressed itself before that message copies the record, when the record, the local
player, the client session and the whole digital word are still as Kiln left them and the message is for a later step.
Always on; a mod never handles it.

## Multiplayer

The sample is the local player's own input, sent to the host or the dedicated server exactly as the game sends it; the
host or server still decides what happens (attack speeds included: [combat.md](combat.md)). A guest and a host use it
the same way. Nothing is synced: a mod's hold-to-repeat setting is each player's own.

## Threads and hooks

- `IsHeld`, `WasPressed`, `Available`, `OnSample`, `Repeat` and disposing a handle: any thread. Disposing waits for a
  handler call in flight on another thread; from inside the handler it returns at once.
- Handlers and `whileHeld` run on the game's main thread inside its input writer, about 60 times a second: decide at
  once, no waiting, no blocking calls.
- Nothing is hooked until the first use of `GameInput` in the process. Then two mid links go in: kiln.client's
  observation of the local input writer (shared with building input) and the guard in the input message. A failed or
  refused install is in the row's text.

## Holds (since 0.2.0-dev.32.16)

A hold keeps something from the game at every open sample, without a call per sample, until its handle is ended or its
owner is revoked. It is the game side of [`ToolInput`](../ui.md#tool-input-sessions-toolinput-since-020-dev3216) (Kiln.Ui), which C# mods use; the
table member is `hold` (below). What a hold can keep:

- **Released actions.** The actions it names are released after every subscriber and repeat, so a hold wins over a press
  (`PrimaryAttack` and `SecondaryAttack`: no swing, no bow draw, whatever the player bound them to).
- **The action bar's selection** (`KILN_GAME_HOLD_ACTIONBAR`). The game's input sample zeroes the local player's
  `ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection` and fills it from its mapped actions: previous and next slot
  (the mouse wheel by default) as a relative step, a slot key as an absolute slot. After the input message the client
  frame's action-bar update reads exactly that field and sends the slot change. Kiln writes the game's own zero there at
  the sample (the existing observation point, no new hook), so the selected slot does not change from the wheel, the slot
  keys or a pad. The offset comes from sigdb `client.actionbar_input` (captured twice, from the sample's call of its fill
  and from the update's read; 0x5a4 on client 26430625, 0x5ac on 27054636 and later) and is checked against the build's
  reflection at the first use. Without it, or when the check fails, only this hold is refused (row
  `client.actionbar_hold`); game input itself stays on.

Holds count toward the 64 subscriptions. On a closed gate (a game menu, Kiln's UI, no focus) nothing is held. **Not checked
in a real game yet** (read-only sigdb tests on the four clients and host tests cover it).

## C (native plugins)

`kiln.client.game_input` v2 (`kiln_client_game_input.h`): `last(sample, reason)`, `subscribe(owner, fn, user, out)`,
`repeat(owner, action, interval_ms, cond, user, out)`, `unsubscribe(handle)`, and since 0.2.0-dev.32.16 (v2)
`hold(owner, hold, out)` with a `KilnGameInputHold` {size, flags (`KILN_GAME_HOLD_ACTIONBAR`), release (action bits),
reserved 0}; `unsubscribe` ends it. A v1 table (an older Kiln) is 40 bytes: check `header.size >= 48` before `hold`. A subscriber edits `sample->press` and
`sample->release` (a bit left in both is released); a repeat's `cond` NULL means "while the action is held"; a native
repeat starts again in a new world instead of ending (Kiln.Client ends its own). The sample also has the game's raw
`digital` word, the step, the gate and the held item id.

## Capability rows

| Row | When available |
|---|---|
| `client.input_observation` | sigdb feature: the local input writer's observation point and the `ClientPlayerInput` layout on this build |
| `client.game_input_sites` | sigdb feature: the held item at that point (`client/play.held_item`, read for `HeldKind` and, since 0.2.0-dev.32.17, `HeldItem`), the input message's copy, the world clock, the action bits and the `NetworkRangedWeapon` fields |
| `client.game_input` | a game client with kiln.client.game_input and both features: "ready ... hooked at the first use", then "hooked". Unavailable: `wrong-side`, `policy` (safe idle), `service-missing`, `symbol-missing` (the reason names what is missing), `faulted` (the first use's install failed) |
| `client.actionbar_input` | sigdb feature (since 0.2.0-dev.32.16): the action bar's selection input in `ClientPlayerInput`, captured from the input sample's fill and the action-bar update's read (both must agree) |
| `client.actionbar_hold` | `client.game_input` and `client.actionbar_input`, the offset checked against the reflection at the first use (since 0.2.0-dev.32.16): "proven ... checked at the first use", then "checked and held". Unavailable: as `client.game_input`, or `symbol-missing` with the feature's or the check's reason; only the action-bar hold is refused then |

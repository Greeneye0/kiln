# kiln.client.game_input / `GameInput`: the local player's game actions

Read and change the local player's game actions at the point where the game client has already resolved its own input:
after its key bindings, controller mapping and menu handling, before the simulation and the input message use it. So a
mod gets rebinding, controllers and the game's own menu rules for free, and nothing polls the keyboard (no
`GetAsyncKeyState`). A mod can press or release an action for one input sample, or let Kiln repeat a press at an
interval: hold-to-repeat attacks, a bow that releases itself when fully drawn, in a few lines. Since 0.2.0-dev.33.18 a mod
can also **play** the player's combat inputs from its own code ([Plays](#plays-since-020-dev3318)): presses of any length,
holds with a real release (a heavy attack, a charged special), a dodge in a direction, the action bar's slot, each with
its own result, and, when it asks, while the game window is not in front.

**Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28).** Asked for by the Combat And Attack Tweaks author (its "Hold to Light
Attack" sites 19 and 20 and its user32 polling become Kiln's; [porting note](../modding/catt-porting-input.md)). Bound on
game client 26430625 (sigdb features `client.input_observation` and `client.game_input_sites`). Client only. **Not checked in a
real game yet:** a read-only sigdb test on the exe, host tests of the rules (ASan, UBSan, TSan), the capability row's host
tests and C# tests over a stand-in table cover it. Tell us what you see.

Kiln provides the mechanism; which actions to press, when and how often is the mod's choice. Players see nothing new
without a mod that uses it.

**Plays, unfocused subscriptions and `Special`: since 0.2.0-dev.33.18** (kiln#351, v3 of the table). Bound on clients
27054636 and later (the movement stick: sigdb `client.movement_input`); plays without a direction also on 26430625. **Not
checked in a real game yet:** read-only sigdb tests of the six supported clients, host tests of the rules (ASan, UBSan,
TSan) and C# tests over a stand-in table cover it.

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_client_game_input.h` (`kiln.client.game_input` v5, in-core; v2's `hold` since 0.2.0-dev.32.16; v3's `subscribe2`, `play` and `play_step` since 0.2.0-dev.33.18; v4's `play_held` since 0.2.0-dev.33.23; v5's `held_in_game` since 1.0) |
| Native | `native/core/src/services/client_game_input.cpp` (rules), `client_game_input_service.cpp` (hooks, gates, table), `client_input.cpp` / `client.cpp` (the shared observation link) |
| Managed | `managed/services/Kiln.Client/GameInput.cs`: `GameInput`, `GameAction`, `GameInputSample`, `GameInputHandler`; since 0.2.0-dev.33.18 `GameInputOptions`, `GameInputGate`, `GameInputPlayer`, `GameInputResult`, `GameInputRefusal` |
| sigdb | `sigdb/symbols/client.d/client-input.json` (`client.input_observation`), `client-game-input.json` (`client.game_input_sites`), `client-actionbar.json` (`client.actionbar_input`, since 0.2.0-dev.32.16), `client-movement.json` (`client.movement_input`, since 0.2.0-dev.33.18) |
| Game side | [docs/re/game-input.md](../../re/game-input.md) |
| Tests | `native/core/tests/test-client-game-input.sh` (asan, tsan), `test-caps.sh`; `tools/sigport/tests/test_client_game_input.py`, `test_client_actionbar_input.py`, `test_client_play_input.py`; `managed/tests/Kiln.Api.Tests/GameInputTests.cs` |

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
| `GameInput.IsHeld(action)` | held at the last sample, as the game sampled it, before any handler or play writes its input (a play's holds are not in it: `GameInputPlayer.IsHeld`); false when there is no fresh sample (250 ms) of the live client world. Any thread, never throws |
| `GameInput.IsHeldInGame(action)` | down in what the game itself gets at the newest step: the player's keys and controller plus every mod's presses and holds, less what a mod releases ([which read](#is-this-action-held-which-read)). Any thread, never throws. Since 1.0 |
| `GameInput.WasPressed(action)` | held at the last sample and not at the one before it in the same world. Any thread, never throws |
| `GameInput.HeldItem` | `ItemId?`: the item held at the last sample (any item, from the game's own held item); null when nothing is held, without a fresh sample (250 ms) or where `Available` is false. Any thread, never throws. Since 0.2.0-dev.32.17 |
| `GameInput.HotbarSlot` | `int?`: the local player's selected action bar slot, the game's own `SlotSelection.actionbarSlotSelection.index` (0..15: slot `index % 8` of bar `index / 8`, the number a server reads as `HotbarIndex`), what `SelectSlot` and `StepSlot` change. kiln-tools' held-item observer reads it at each client world step ([kiln.tools](tools.md#hotbar-slot-since-020-dev3323)), fresh within one step. Null on a dedicated server, before a local player is in a world, in a new world's first step and on a client build kiln-tools' presentation is not qualified for (the current client 27410447 is). Any thread, never throws. Since 0.2.0-dev.33.23 |
| `GameInput.OnSample(handler)` | calls `handler(ref sample)` at each sample while the gates are open, on the game's main thread, until the returned handle is disposed or the mod unloads; five throws in a row remove it |
| `GameInput.Repeat(action, interval, whileHeld = null)` | presses `action` for one sample, releases it until `interval` (at least 50 ms) after that press, presses again, while `whileHeld` is true (default: the action itself is held) and the gates are open; ends when disposed, when the world ends (it belongs to the world of its first sample) or when the mod unloads |
| `GameInputSample.Player` | the local player |
| `GameInputSample.HeldKind` | `ActionKind?` of the held item: Melee, Bow, Tool (axes and pickaxes; also the fishing rods, instruments and camera, which share the axes' equipment slot), or null (`ActionKind` is in Kiln.Api: no Kiln.Combat reference needed). On a server you joined it was always null (and `BowFullyDrawn` false) before 0.2.0-dev.33.22 |
| `GameInputSample.HeldItem` | `ItemId?` of the held item at this sample, of any kind (not only what `HeldKind` names); null when nothing is held. `Items.Get(id)` gives its name. Since 0.2.0-dev.32.17 |
| `GameInputSample.BowFullyDrawn` | a bow draw has reached its effective charge duration (`ActionSpeed` included) |
| `GameInputSample.IsHeld(action)` | the action as the game sampled it, before any handler |
| `GameInputSample.Press(action)` / `Release(action)` | down / up for this sample; the later call wins, also across handlers (they run in the order they subscribed); only inside the sample's own handler call |
| `GameInputSample.Gate` | `GameInputGate` of this sample: `Open`, or `Unfocused` at a sample only `WhileUnfocused` handlers see. Since 0.2.0-dev.33.18 |
| `GameInput.OnSampleWith(handler, options)` | `OnSample` with `GameInputOptions`: `WhileUnfocused` also runs the handler (and writes its presses) while the game window is not in front; every other gate still closes it. `None` is `OnSample(handler)`. Since 0.2.0-dev.33.18 |
| `GameInput.Play(options = None)` | a `GameInputPlayer` for this mod ([Plays](#plays-since-020-dev3318)); dispose it to end it. Since 0.2.0-dev.33.18 |

`OnSample`, `OnSampleWith`, `Repeat` and `Play` throw `InvalidOperationException` on a dedicated server, where the row is off, outside
mod code, when the mod is unloading, or with 64 subscriptions (all kinds together) already; `Repeat` throws
`ArgumentOutOfRangeException` for a value that is not a `GameAction`, `OnSampleWith` and `Play` for a value
that is not a `GameInputOptions`.

## The actions

Each action is a set of the game's own `PlayerInputType` bits. "Down" bits mean its input is held; the "family" adds the
bits the game derives from that input. `IsHeld`: any down bit. `Press`: clear the family, set the down bits. `Release`:
clear the family.

| `GameAction` | Down | Family adds | Default input (as the game maps it) |
|---|---|---|---|
| `PrimaryAttack` | `MainhandAction`, `RangedCombatShoot`, `RangedCombatShoot_Tap` | `MainhandAction_Tap`, `_Hold`, `_Release` | left mouse: light attack, tool swing, bow shot |
| `SecondaryAttack`, with keyboard and mouse and a bow, a staff or a wand in hand (since 0.2.0-dev.33.22) | `Block` (held: `RangedCombatArm` too) | `RangedCombatArm` | right mouse: aim |
| `SecondaryAttack`, otherwise | `RangedCombatArm` | - | the game's other aim input (Q, a controller's trigger) |
| `Block` | `Block` | - | block |
| `Dodge` | `Evade` | - | dodge |
| `Jump` | `Jump` | - | jump |
| `Interact` | `ContextualAction` | `ContextualAction_Tap`, `_Hold` | interact (E) |
| `Sneak` (since 0.2.0-dev.32.37, `KILN_GAME_ACTION_SNEAK` 6) | `Sneak` | - | sneak (the key as held, before the game's own toggle setting; character flight sinks while it is held) |
| `Sprint` (since 0.2.0-dev.33.4, `KILN_GAME_ACTION_SPRINT` 7) | `Sprint` | - | sprint (the key as held; character flight is faster while it is held) |
| `Special` (since 0.2.0-dev.33.18, `KILN_GAME_ACTION_SPECIAL` 8) | `SpecialAbility` | `SpecialAbility_Tap`, `_Hold` | the held weapon's special |
| `Glide` (since 1.0, `KILN_GAME_ACTION_GLIDE` 9) | `Glider` | - | open or close the glider (the jump key, in the air) |
| `SecondaryButton` (since 0.2.0-dev.33.37, `KILN_GAME_ACTION_SECONDARY_BUTTON` 10), keyboard and mouse | `Block` | - | right mouse, whatever is in the hand |
| `SecondaryButton`, controller | `RangedCombatArm` | - | the aim trigger, whatever is in the hand |

`Jump` and `Glide` are two inputs of the game that one key drives: with the game's own bindings the jump key gives both at
once, so [tap or hold](#tap-or-hold-since-10) can tell them apart. `Glide`'s bit is named, not numbered; on a build
without it `Glide` is never held, and a request that names it is refused (`KILN_ERR_UNAVAILABLE`).

**One button to aim with (since mod API 0.2.80, 0.2.0-dev.33.37).** `SecondaryAttack` and `Block` are the game's aim and block; a mod that aims
something of its own wants one button on every device. `SecondaryButton` is the right mouse button with keyboard and
mouse (the input of the `Block` binding: a player who moved Block moved this too) and the aim trigger on a controller,
decided at each sample by the device, the same with a sword, a bow, a wand, a tool or an empty hand. Read it like any
action (`IsHeld`, `IsHeldInGame`, `WasPressed`, the sample's edges). Reading takes nothing from the game: the item still
blocks or aims. To keep it from the game, release it or hold it released (`ToolInput`'s `HoldActions`), which takes that
input only. A play or a press of it presses that input, and the item does with it what it does with the real button. A
player who set block or aim to toggle still reads as the button is pressed here: the toggle is applied after the sample.
A server reads a player's as `PlayerInputButtons.SecondaryButton` ([player
state](player-state.md#server-input-samples)).

One limit: it reads the game's input, not the finger. A press the game has used up counts as up until the next press, and
cancelling a running action uses up both `Block` and the aim. By default the right mouse button is also the game's cancel,
so a right click that cancels something ends `SecondaryButton` while the button is still down, on the client and on the
server. The input itself does not depend on the item, riding or gliding. Read from the game's code, not yet seen in a
running game.

**The aim (since 0.2.0-dev.33.22, kiln#359).** The game has two aim inputs, and the right mouse button is not
`RangedCombatArm`: with keyboard and mouse it writes `Block`, and the game aims the bow, staff or wand in hand by that bit
([the game side](../../re/game-input.md#aiming-since-020-dev3322)). Kiln decides at each sample which one `SecondaryAttack`
is, so a hold goes on when the item in hand or the device changes. A melee weapon, a shield, a tool or an empty hand never
gets `Block` from it. This is read from the game's code and not yet seen in a running game; for a staff or a bow that code
takes `RangedCombatArm` too, so why it did not aim the staff in kiln#359 is not known. What follows:

- `IsHeld(SecondaryAttack)` is now true while the player aims with the right mouse button (and a `Repeat` of it runs);
  `IsHeld(Block)` is too, as before (it is the same input). `Release(SecondaryAttack)` and `ToolInput`'s `HoldActions` keep
  both aim inputs from the game while such an item is in hand, and leave `Block` alone with any other.
- With a wand in hand it aims the wand. `RangedCombatArm` draws the bow or staff of the ranged slot there, as it still does
  with a melee weapon or a tool in hand.
- The player can set the aim to toggle, and block. While Kiln presses `SecondaryAttack` or `Block`, and for the 8 samples
  after, that input is as held instead, so letting go always ends it, also when the player had toggled it on before. The
  player's own setting is back after that, and a button the player holds down themselves meanwhile stays theirs until it
  goes up.
- `Block` and this aim are one input: while a `GameInputPlayer` holds one of them, letting go of the other changes nothing
  and answers `Changed`.
- A staff casts only when `PrimaryAttack` is still down at the end of its charge. Hold the aim, then hold `PrimaryAttack`
  for the staff's charge time; a press of a few samples ends before it and casts nothing.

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

**While unfocused (since 0.2.0-dev.33.18).** A handler subscribed with `GameInputOptions.WhileUnfocused`, and a player
made with it, also run when focus is the only closed gate (`GameInputSample.Gate` reads `Unfocused` there; only those
handlers are asked, repeats are not). The opt-in is per subscription or player and any mod may ask; what runs is the
mod's own code, never the keyboard's: `Repeat`, holds, subscriptions without the flag and every Kiln key handler bound to
a real key keep the focus gate. **Read from the code only:** the game's input writer has no focus test of its own (only
its keyboard, mouse and pad input stop when the window is not in front), so it keeps sampling each step unfocused
([the game side](../../re/game-input.md#the-writer-while-the-window-is-unfocused-since-020-dev3318)); this was not seen
in a game, and how often the game steps while in the background was not looked at.

## Stale presses

When the game skips its input writer for a step (blocked input), its input message still sends the record as last
written. Kiln clears the bits it pressed itself before that message copies the record, when the record, the local
player, the client session and the whole digital word are still as Kiln left them and the message is for a later step.
Always on; a mod never handles it. It covers plays too: a play's down bits, direction and slot are taken back out of
that message, and its steps that were down answer `Skipped`.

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
- **The action bar's page** (since 1.0.0, same flag). The game's swap to the other bar (Alt by default) does not go
  through that field. From the first action-bar hold on, Kiln answers the action-bar update's question about the swap with
  "no" while a hold asks, whatever the binding. A swap key that was down during the hold stays without effect until it is
  let go, so letting go after the hold's end does not swap; the next press is the player's. Sigdb
  `client.actionbar_page`, row `client.actionbar_page_hold`. Where that row is off the hold still keeps the selected
  slot and only the page can change. `GameAction` has no entry for the swap: the game keeps it outside the input bits a
  mod reads ([docs/re](../../re/game-input.md#the-action-bars-page-since-100)).

Holds count toward the 64 subscriptions. On a closed gate (a game menu, Kiln's UI, no focus) nothing is held. **Not checked
in a real game yet** (read-only sigdb tests on the four clients and host tests cover it).

## Plays (since 0.2.0-dev.33.18)

A `GameInputPlayer` (`GameInput.Play()`) plays the local player's actions from a mod's own code. Each call queues one
step and returns a `Task<GameInputResult>` that completes once, off the game's main thread, when the step is decided.

```csharp
using System.Numerics;
using Kiln;

using var player = GameInput.Play();

// A heavy attack: hold past the game's hold time (0.25 s for the main hand), then let go.
var heavy = player.Hold(GameAction.PrimaryAttack);
await Task.Delay(400);
_ = await player.Release(GameAction.PrimaryAttack);  // answered with the hold, at the same sample
var held = await heavy;                              // the hold's answer comes when it ends
if (!held.Ok) Log.Info($"heavy attack: {held.Reason}");

// A dodge to the left (the movement stick held left while Evade is down), then the third hotbar slot.
var dodge = await player.Press(GameAction.Dodge, new Vector2(-1f, 0f), samples: 2);
if (!dodge.Ok) Log.Info($"dodge: {dodge.Reason}");
if (await player.SelectSlot(2) is { Ok: false } slot) Log.Info($"slot: {slot.Reason}");
```

| Member | Does |
|---|---|
| `Press(action, samples = 1)` | down for `samples` samples (1..36000; one sample is one client world step, about 1/60 s), then up at the next one; answered at the up sample |
| `Press(action, direction, samples = 1)` | the same with the movement stick held toward `direction` while it is down (below) |
| `Hold(action)` / `Hold(action, direction)` | down from the next sample until this player's `Release(action)`; answered when the hold ends (`Ok` when a `Release` ended it) |
| `Release(action)` | ends this player's hold of `action`: up at the next sample; answered at that sample (`NotDown` without such a hold, or behind a `Press` of the same action) |
| `IsHeld(action)` | whether this player keeps `action` down as of the last sample: a `Press` not yet up, a `Hold` not yet released. Its own steps only; `GameInput.IsHeld`, the game's sample of the keys taken before any play's input is written, counts no play's steps, so `p.IsHeld(action) \|\| GameInput.IsHeld(action)` is the keys or this player, not other mods: `GameInput.IsHeldInGame(action)` is all of them (since 1.0). False while a step waits its turn, after `Dispose`, where the row is off and on a Kiln before 0.2.0-dev.33.23 (`play_held`). Any thread, never throws. Since 0.2.0-dev.33.23 |
| `SelectSlot(slot)` | the action bar's selection input for one sample: an absolute slot (0 the first, as a slot key) |
| `StepSlot(step)` | the same as a relative step (+1 next, -1 previous, as a wheel notch); the game wraps it. `GameInput.HotbarSlot` reads the slot back (since 0.2.0-dev.33.23) |
| `SelectAmmo(index)` | the spell of the staff in hand, for one sample: its place in the list the game shows (0 the first), as the game's number keys while aiming. The arrow with a bow, the bait with a fishing rod, the material with a building item. Since 0.2.0-dev.33.22 |
| `StepAmmo(step)` | the same as a relative step (+1 next, -1 previous); the game wraps it, and takes one for a spell or an arrow only while aiming. Since 0.2.0-dev.33.22 |
| `SelectAmmoItem(item)` | Kiln.Ui: the item's place in `play.Ammo` now, then as `SelectAmmo(index)`; `NotListed` at once when the list does not have it. Since 0.2.0-dev.33.23 |
| `Ammo` | Kiln.Ui: the list `SelectAmmo` picks from (`GameInput.Ammo`, below). Since 0.2.0-dev.33.23 |
| `Options` | what the player was made with |
| `Dispose()` | ends the player: what it holds goes up at once, its open steps answer `Ended`; also when the mod unloads, and when the garbage collector finalizes a player dropped without it |

**What the game sees.** Exactly what its input mapper gives a real key held that long ([the game side](../../re/game-input.md#holds-taps-and-releases-the-engines-input-mapper-since-020-dev3318)):
while down, the action's down bits, and its hold bit once it has been down longer than the game's hold time
(`MainhandAction_Hold` after 0.25 s, `ContextualAction_Hold` and `SpecialAbility_Hold` after 0.6 s); at the up sample its
release bit (`MainhandAction_Release`) and, after a press no longer than that time, its tap bit (`MainhandAction_Tap`,
`ContextualAction_Tap`, `SpecialAbility_Tap`). So `Press(PrimaryAttack)` is a light attack, and a hold past 0.25 s a heavy
attack. The game keeps tap and release up for 0.25 s after a real key goes up unless it uses them; a play keeps them for
that one up sample. Kiln does not read the game's "consumed" mask (a held jump that already jumped): it writes after the
game's own fill, as `GameInputSample.Press` does.

**Order.** Steps of one action run in the order they were queued, each when the one before it has completed; steps of
different actions run side by side (a block held while the stick turns, a jump during a hold). At each sample Kiln writes
the handlers and repeats first, then the players, then Kiln.ToolInput's holds: a hold wins, and a play's step of an action
a hold releases (or a `SelectSlot` while a hold keeps the action bar) answers `Blocked`. Two players of one action (two
mods, or one mod's two) are two keys bound to it, as the game's mapper sees them: down while either holds it down (each
adds its own hold bit), so a release or press-up of one while the other keeps it down sends nothing and answers
`Changed`; of two slot selections at one sample the later player's is sent, the other answers `Changed`. A player keeps up
to 16 unfinished steps (`InvalidOperationException` past that).

**A spell (since 0.2.0-dev.33.22).** `SelectAmmo` writes the game's own selection input
(`ClientPlayerInput.clientOnlyPlayerInput.inventoryStockSelection`), and the game looks the place up in its list for the item
in hand and sends that item ([the game side](../../re/game-input.md#the-ammunitions-selection-since-020-dev3322)). The list is
what the player carries, in the order the player sorts it by: a spell's place can change, and differs between players.
`Ok` says the game got the input. The game ignores a place past the list's end, and an item in hand without such a list,
without an answer Kiln could pass on. `SelectAmmo` needs no aim; `StepAmmo` does for spells and arrows. The steps of
`SelectAmmo` and `StepAmmo` run in order with each other and beside every other step; of two at one sample the later
player's is sent, the other answers `Changed`. A build without the input in its reflection answers `Unsupported` (no
capability row of its own).

**The list (since 0.2.0-dev.33.23).** Kiln.Ui reads the list back: `GameInput.Ammo` (and `play.Ammo`) is a `PlayerAmmo`,
the list of the item in hand as the game last built it, in its order, so entry `[i]` is the item `SelectAmmo(i)` picks
([the game side](../../re/game-input.md#the-ammunitions-list-since-020-dev3323)). It has `Known`, `Kind` (`AmmoKinds`),
`Held` (the item in hand), `SelectedIndex` and `Selected`, `Truncated` (the game has more than 128 rows; a place past
them is not readable), `Revision`, `Count`, an indexer, `IndexOf(item)`, `Contains(item)`, and it enumerates
`AmmoEntry` {`Index`, `Item`, `Count`, `DisplayName`}. `GameInput.AmmoOf(kind)` reads one kind's list whatever is in hand
(the arrows while a staff is up; only the item in hand's list is the one `SelectAmmo` picks from). Any thread, never
throws: not `Known` on a server, before the HUD's first build in a world, or where the row `ui.ammo.list` is off. The read
allocates only when the list changed: the same object comes back while `Revision` stands, so poll it. `SelectAmmoItem(item)`
looks the place up when it is called; the game builds the list every frame, so a list re-sorted in that frame (by last use
or amount) can move the item before the sample, and a weapon switched in that frame takes the place in its own list: read
`Selected` afterwards when that matters. What the game does with the
choice on the server is `PlayerSelectingAmmoEvent` (Kiln.Items; [player state](player-state.md#choosing-ammunition-since-020-dev3323)).

**A direction.** `direction` is the game's movement stick (`ClientPlayerInputData.movementStick`) from the camera: X right
(-1 left .. 1 right), Y forward (-1 back .. 1 forward). Kiln writes it in place of the keys' own while the step keeps its
action down (a later step's direction wins) and gives the game's own back after it. For `Dodge` it is a dodge that way,
as a player holding the stick that way does. Its row is `client.game_input_stick` (sigdb `client.movement_input`, clients
27054636 and later); where it is off, a step with a direction answers `Unsupported` and the rest still works.

**Nothing stays pressed.** A closed gate (a game menu, Kiln's UI, focus without `WhileUnfocused`, no world), the end of
the client world, a new local player, `Dispose`, the mod's unload and a player dropped without `Dispose` (when the garbage
collector finalizes it) end every step of a player: an action it holds goes up at once (Kiln stops writing it) and the
open steps answer refused with the reason. Keep a reference to a player (a field) for as long as its steps should run.

**The answer.** `GameInputResult` (`IKilnResult`): `Ok` when every sample of the step was written and the game's input
message sent what Kiln wrote (`Unchecked`: `Ok`, but the message of its last sample was not seen because the next sample
came first); else `Refusal` and `Reason`, with `Gate` (the gate at the sample that decided it) and `Samples` (the samples
Kiln wrote for it).

| `GameInputRefusal` | When |
|---|---|
| `Gate` | a gate is closed (`Gate` says which); a step that was down ends there |
| `Skipped` | the game skipped its input writer for a sample of it (blocked input): Kiln took its input back out of that message |
| `Changed` | the game did not get what the step asked for: the record changed before the input message sent it, or another player kept the action down (or chose another slot or spell) at that sample |
| `NoPlayer` | no live client world (answered at once), no local player in it for about 1 s after the call, or it changed |
| `WorldEnded` | the client world ended |
| `Ended` | the player was disposed (or finalized), or its mod unloaded, first |
| `Unsupported` | not on this build: `Special`'s names, the stick (`client.game_input_stick`), the action bar (`client.actionbar_hold`) or the input of `SelectAmmo`; answered at once |
| `Blocked` | a Kiln.ToolInput hold releases that action, or holds the action bar |
| `Down` | `Press` or `Hold` of an action this player holds down: `Release` it first |
| `NotListed` | Kiln.Ui's `SelectAmmoItem(item)`: the item is not in the list the game shows for the item in hand (answered at once, nothing sent; managed only: native never answers 12). Since 0.2.0-dev.33.23 |
| `NotDown` | `Release` of an action this player does not hold down |
| `Fault` | the game's input record could not be read or written |

Tasks complete with `RunContinuationsAsynchronously`: `await` resumes off the game's main thread. Never block on one
(`.Result`, `.Wait()`) on the game's main thread or in a handler: the answer comes from that thread. All members work from
any thread, also inside an `OnSample` handler (the step starts at the next sample). Players count toward the 64
subscriptions.

**Multiplayer.** The steps are the local player's own input, sent to the host or server as the game sends the player's
own; the host or server still decides what happens. Nothing is synced.

**Through the Gate** (registry `localPlayer`, action `input`, client-owned, since 0.2.0-dev.33.23). `LocalPlayer.PlayInput(key,
step, action, samples, directionX, directionY, slot, relative, whileUnfocused)` builds a request for one step (`press`, `hold`,
`release`, `select` or `selectAmmo`); the client's Gate turn plays it through these same plays under the calling mod, one play
per mod and `whileUnfocused`, ended when it has no step left. The request is pending until the game decided the step, then
applied with a receipt (`samples`, `unchecked`, `firstSequence`, `lastSequence`) or refused with the reason a
`GameInputResult` gives. A `release` goes to the mod's own hold of that action, whichever play holds it, and always
finds room: each hold keeps one of its play's 16 steps for its release. A mod that unloads has its open requests dropped
and its holds go up. A request without `step` (the key-only `LocalPlayer.Input(key)` sends none) is refused `gate:range`.
A hold longer than the Gate keeps a result (10 minutes) reads `UNCERTAIN` there; the hold stays down until its release,
which still ends it. The action stays unproven until a game client has played one: every request is refused `gate:unproven`
and nothing is played. Use `GameInput.Play` until then.

## Movement (since 1.0)

`GameInput.Movement` reads the movement the character walks and a glider steers by, x right and y forward from where the
camera looks, each -1 to 1:

```csharp
if (GameInput.Movement is { } m) Log.Info($"the player pushes {m.Player}, the game goes on with {m.Game}");
```

`Player` is the player's own input, `Game` what the game goes on with, `Shared` whether a mod's share replaces it. The
stick is read from the first call on (and while a movement share lives), so the very first read is zero; ask each step. To
replace it, take a share of `GameInputChannels.Movement` ([ui.md](../ui.md#sharing-the-games-input-gameinputshare-since-10)):
the value is the mod's, a zero stands still, and it wins over a play's stick. Zero and not shared when there is no step of
the last 250 ms. Null on a client without the movement input's site (client 26430625), on a server and on a Kiln before 1.0.

## Tap or hold (since 1.0)

`GameInput.TapOrHold` splits one input of the player's into two. The usual case: in the air the jump key both jumps and
opens the glider, so a mod gives a short press to one and a long press to the other.

```csharp
var split = GameInput.TapOrHold(new()
{
    Source = [GameAction.Jump, GameAction.Glide],   // what the jump key carries in the air
    Tap = [GameAction.Jump],                        // let go quickly: a jump
    Hold = [GameAction.Glide],                      // keep it down: the glider
    TapGap = TimeSpan.FromMilliseconds(200),        // the game takes a new jump only 200 ms after the last
    When = () => InTheAir(),
    Decided = d => Log.Info($"{d}"),
});
// split.Dispose() when the mod switches it off
```

- **What happens.** When every `Source` action goes down at the same sample and `When` says so, Kiln keeps the source
  from the game until it is decided. Let go before `HoldTime` (default 250 ms): a tap, the `Tap` actions pressed for one
  sample. Still down at `HoldTime`: a hold, the `Hold` actions pressed for one sample, and the source stays kept from the
  game until the player lets the key go. `Decided` hears which, on the game's main thread.
- **A tap can wait.** With `TapGap`, a tap is pressed only once the `Tap` actions have not been down for that long.
- **`When` is asked at every sample,** except while the player still keeps a decided hold down: that key stays kept from
  the game until it is let go, whatever `When` says by then (the glider that just opened may be what changed it). When it
  says false, the player's input is left as it is and a press that was not decided is forgotten; a closed gate (a menu, no
  focus) does the same. It reads the player's own input, before the subscribers, so a hold's release still wins over the
  tap.
- **Say when it applies.** With no `When` the split is on everywhere: on the ground a jump would wait until the key is let
  go, and a long press would not jump at all.
- **Two splits of one input.** The newest whose `When` says so decides; the older one waits. One that decided a hold keeps
  the input until it is let go, also from a newer one.
- **Ends.** `Dispose`, the mod's unload, and five throws in a row of `When`, or of `Decided`. Nothing of it stays behind.
- **Not checked in a real game yet.** Host tests cover the decisions, the times and the ends.

The gesture is Air Time's (Greeneye0, MIT, [CREDITS.md](../../../CREDITS.md)), made general: any actions, any hold time.

## Is this action held? Which read

| You want to know | Read |
|---|---|
| Does the player hold it themself (keys, controller) | `GameInput.IsHeld(action)`, or `sample.IsHeld(action)` inside `OnSample` |
| Does my own player keep it down | `player.IsHeld(action)` |
| Is the game getting it, whoever presses (another mod's charge included) | `GameInput.IsHeldInGame(action)` (since 1.0) |

`IsHeld` and `WasPressed` are the game's sample of the keys, taken before any mod writes into that step; their meaning has
not changed. `IsHeldInGame` is the input the game goes on with: the keys, every handler's and repeat's presses, every
`GameInputPlayer`'s steps, less what a release takes away. Do not drive a press from it that it then reads back itself.

## C (native plugins)

`kiln.client.game_input` v2 (`kiln_client_game_input.h`): `last(sample, reason)`, `subscribe(owner, fn, user, out)`,
`repeat(owner, action, interval_ms, cond, user, out)`, `unsubscribe(handle)`, and since 0.2.0-dev.32.16 (v2)
`hold(owner, hold, out)` with a `KilnGameInputHold` {size, flags (`KILN_GAME_HOLD_ACTIONBAR`), release (action bits),
reserved 0}; `unsubscribe` ends it. A v1 table (an older Kiln) is 40 bytes: check `header.size >= 48` before `hold`. A subscriber edits `sample->press` and
`sample->release` (a bit left in both is released); a repeat's `cond` NULL means "while the action is held"; a native
repeat starts again in a new world instead of ending (Kiln.Client ends its own). The sample also has the game's raw
`digital` word, the step, the gate and the held item id.

Since 0.2.0-dev.33.18 (v3, a 72-byte table: check `header.size >= 72` before these): `subscribe2(owner, flags, fn, user,
out)` (`KILN_GAME_INPUT_WHILE_UNFOCUSED` or 0), `play(owner, flags, done, out)` and `play_step(play, step, user, out_now)`
with a `KilnGameInputStep` {size, kind (`KILN_GAME_STEP_PRESS`, `_HOLD`, `_RELEASE`, `_SELECT`; since 0.2.0-dev.33.22
`_SELECT_AMMO`, 5, which an older Kiln answers `INVALID_ARGUMENT`), action, samples, flags
(`KILN_GAME_STEP_STICK`, `KILN_GAME_STEP_RELATIVE`), slot, stick_x, stick_y}. `out_now->status` is `KILN_GAME_RESULT_QUEUED`
(then `done(result, user)` comes once: on the game's main thread, except an `ENDED` from `unsubscribe(play)`, which comes
on the thread that calls it) or `KILN_GAME_RESULT_REFUSED` at once (`NO_PLAYER`,
`UNSUPPORTED`; no `done`). Steps queued before the session's first sample (the first use puts the hooks in) wait for it
since 0.2.0-dev.33.24: the first starts at that sample, the others keep the time between them, nothing queued after them
starts first, and a step ends `NO_PLAYER` through `done` when none comes for about 1 s; an older Kiln refuses them at
once. `KilnGameInputResult` {size, status, reason (`KILN_GAME_REFUSED_*`), gate, flags
(`KILN_GAME_RESULT_UNCHECKED`), samples, first_step, last_step, first_sequence, last_sequence}. `unsubscribe(play)`
answers the open steps `ENDED` through `done` before it returns; a revoked owner's play ends without calls. The header
has the full rules.

Since 0.2.0-dev.33.23 (v4, an 80-byte table: check `header.size >= 80` before it): `play_held(play, out_down)` sets
`*out_down` to the actions the play keeps down as of its last sample (bit `1u << KILN_GAME_ACTION_*`): a press from its
first sample to its up sample, a hold until its release, a closed gate or the play's end. Only the play's own steps, not
the keys or another play. `*out_down` is 0 on every error: `INVALID_ARGUMENT` (no `out_down`), `NOT_FOUND` (not a play,
or ended), `UNAVAILABLE` (the row is off). Any thread.
Since 1.0 (v5, an 88-byte table: check `header.size >= 88` before it): `held_in_game(out_held)` sets `*out_held` to the
actions down in the input the game goes on with at the newest step, every holder in it; 0 without a sample of the live
client world within 250 ms. The hotbar's selected slot is kiln-tools' `kiln.tools`
`hotbar_slot` ([tools](tools.md#hotbar-slot-since-020-dev3323)), not this table.

Since 1.0 (v6, a 104-byte table: check `header.size >= 104` before these): `movement(out)` (a `KilnGameInputMovement`
{size, flags, player_x, player_y, game_x, game_y}; `KILN_GAME_MOVEMENT_SHARED` when a `kiln.ui.input` movement share
replaces it) and `tap_or_hold(owner, cfg, cond, decided, user, out)` (a `KilnGameInputTapHold` {size, source, tap, hold,
hold_ms, tap_gap_ms}; 0 `hold_ms` is 250, both at most 10000; `decided` gets `KILN_GAME_TAP` or `KILN_GAME_HOLD`;
`unsubscribe` ends it). The header has the full rules.

## Capability rows

| Row | When available |
|---|---|
| `client.input_observation` | sigdb feature: the local input writer's observation point and the `ClientPlayerInput` layout on this build |
| `client.game_input_sites` | sigdb feature: the held item at that point (`client/play.held_item`, read for `HeldKind` and, since 0.2.0-dev.32.17, `HeldItem`), the input message's copy, the world clock, the action bits and the `NetworkRangedWeapon` fields |
| `client.game_input` | a game client with kiln.client.game_input and both features: "ready ... hooked at the first use", then "hooked". Unavailable: `wrong-side`, `policy` (safe idle), `service-missing`, `symbol-missing` (the reason names what is missing), `faulted` (the first use's install failed) |
| `client.actionbar_input` | sigdb feature (since 0.2.0-dev.32.16): the action bar's selection input in `ClientPlayerInput`, captured from the input sample's fill and the action-bar update's read (both must agree) |
| `client.actionbar_hold` | `client.game_input` and `client.actionbar_input`, the offset checked against the reflection at the first use (since 0.2.0-dev.32.16): "proven ... checked at the first use", then "checked and held". Unavailable: as `client.game_input`, or `symbol-missing` with the feature's or the check's reason; only the action-bar hold is refused then. Since 0.2.0-dev.33.18 a play's `SelectSlot` / `StepSlot` needs it too (`Unsupported` where it is off) |
| `client.actionbar_page` | sigdb feature (since 1.0.0): the action-bar update's question about the page swap, and where the input mapper keeps whether the swap's binding is down |
| `client.actionbar_page_hold` | `client.actionbar_hold` and `client.actionbar_page` (since 1.0.0): "proven on this build; it is hooked at the first action-bar hold", then "is hooked". Off: an action-bar hold still keeps the selected slot and the text says that the page can still change |
| `client.movement_input` | sigdb feature (since 0.2.0-dev.33.18): the movement stick in `ClientPlayerInputData`, captured from the input sample's two stores (clients 27054636 and later; not 26430625) |
| `client.game_input_stick` | `client.game_input` and `client.movement_input`, the offset checked against the reflection at the first use (since 0.2.0-dev.33.18): "proven ... checked against the reflection at the first use", then "checked and written by plays". Unavailable: as `client.game_input`, or `symbol-missing` with the feature's or the check's reason; only a play's direction is refused then (`Unsupported`) |

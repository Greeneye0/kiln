# The game's "special ability full" notification (`Abilities.SpecialAbility`)

Kiln.Abilities on top of `kiln.special_ability` v1 (kiln-players.dll, every side). When a player's focus reaches its max
the game sends a notification that makes the weapon glow and plays its sound. `Abilities.SpecialAbility` lets a mod
observe that notification and fire it at any moment, so the game shows its own glow and sound. Since 0.2.0-dev.32.37
(GitHub #259).

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_special_ability.h` (`kiln.special_ability` v1) |
| Service | `native/services/players/special_full.cpp`, `special_full_logic.h` |
| Managed | `managed/services/Kiln.Abilities/SpecialAbility.cs` (`Abilities.SpecialAbility`, `SpecialAbilityFull`, `SpecialAbilityFullEvent`, `SpecialAbilityWorld`) |
| TestKit | `managed/Kiln.TestKit/Fakes/SpecialAbility/SpecialAbilityFake.cs` (`KilnHarness.SpecialAbility`) |
| Sigdb | `sigdb/symbols/server.d/abilities-special-full.json` (feature `abilities.special_full`, client and server) |
| gameFunctions | `abilities.specialAbilityUpdate`, tap `chargeCheck` (modify, service tier) |
| Tests | `native/services/players/tests/special_full_test.cpp`, `special_full_sigdb_test.py`; `managed/tests/Kiln.Abilities.Tests/SpecialAbilityTests.cs`; `managed/tests/Kiln.TestKit.Tests/UiPlayerBarsFakeTests.cs` |

Capability row: `abilities.special_full`. Measured on clients 26430625, 27054636, 27063612, 27093864, 27234833 and
servers 26430253, 27054986, 27094742, 27235125 by static analysis; not yet seen in a running game.

## What the game does, and where

Each step the game's focus update adds the step's focus gains, then tests: the value started the step below the max,
and is at or above it now. When it passes, the game sends the entity's notification (the weapon glow and its sound).

- **Where it runs.** On the game's job threads, as part of its simulation step: in the server world (a dedicated
  server, or a host's server world) for every player, and in a game client's prediction storage for the character the
  client predicts (its own). `SpecialAbilityFull.World` says which.
- **Who sees it.** Only the prediction storage's notification is seen and heard, by that player. The server's stays in
  the server (nothing sends it to anyone).
- **The HUD.** The HUD's own focus-full sound is separate: the HUD plays it when the focus bar reaches its max
  ([player-bars.md](player-bars.md), `Ui.PlayerBars.PlayFocusFullCue`).

## Observing (`SpecialAbilityFullEvent`, `CopyRecent`)

```csharp
Events.On<SpecialAbilityFullEvent>(e =>
    Log.Info($"{e.Full.DisplayName} in {e.Full.World}"));
```

The event comes on the tick thread, a step after the game sent the notification. `CopyRecent(destination, ref cursor)`
reads the same records without allocating (the newest 64 are kept), from any thread.

```csharp
ulong cursor = 0;
Span<SpecialAbilityFull> got = stackalloc SpecialAbilityFull[8];
int n = Abilities.SpecialAbility.CopyRecent(got, ref cursor);
```

## Firing (`FireLocal`, `Fire`)

`FireLocal()` on a game client makes the game send its own notification for the local player the next time its focus
update runs: the weapon glows and plays its sound. Pair it with `Ui.PlayerBars.PlayFocusFullCue()` for the HUD's sound.
Call it once per moment you want shown (each call is one notification), for example when focus crosses the cost of a
special: [player-bars.md](player-bars.md#a-ready-cue-at-your-own-cost) has the whole recipe.

```csharp
// focus just crossed what a special costs with this mod: play the game's own "ready" glow and sound
if (Abilities.SpecialAbility.Available)
    Abilities.SpecialAbility.FireLocal();
```

`Fire(entity, world)` does the same for one entity in one world (`EntityId.None` = the first entity the world's update
runs for). Rules:

- Firing changes **no game state**. Kiln only makes the game's own test pass (it raises the value the test compares,
  which the game does not use afterwards); focus, its max, costs and the bar stay as they are. The game then sends its
  own notification, built from its own data.
- The game's update runs every step while the entity's focus started the step below its max. At full focus the game
  has already sent its notification, so a fire there is not taken (the game's test cannot pass) and is dropped after 2
  seconds, as is any request not taken within 2 seconds (no special-ability weapon, no such entity in that world).
- Each `Fire`/`FireLocal` call is one notification: two calls in a row make two, on two steps.
- `FireLocal` works on any server, a vanilla one included: the prediction storage runs on your client, and nothing is
  sent to the server. `Fire(entity, SpecialAbilityWorld.Server)` only does something where the server world runs (a
  dedicated server, or a host), and nobody sees the server's notification.
- Firing cannot make the game play its feedback *instead of* at a full bar: the game still notifies when focus reaches
  its max.

## Through gameFunctions

The site is the gameFunctions tap `abilities.specialAbilityUpdate.chargeCheck` (modify; it reads the value after the
step's gains, the ProgramContext and the frame; it may write the value). A native or managed mod can subscribe to it
directly; `kiln.special_ability` is Kiln's own subscriber and does what this page describes.

## Only a client can prove

Static analysis proves the site, the test and that the value it raises is dead afterwards on every measured build;
host tests prove the logic. Only a running client shows the glow and the sound on a forced notification, and that a
host (which runs both worlds) behaves as described.

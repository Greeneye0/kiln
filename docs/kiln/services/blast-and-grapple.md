# Blast and grapple decisions (33.x)

Two small decisions a mod can hand to the game's own code: whether a guarding target can block an explosion
(`ExplosionSpec.Blockable`, Kiln.Abilities), and which actors the Grounding Hook may pull (`GrappleTargets`,
Kiln.Gameplay). Kiln adds no policy of its own: unset, both behave exactly as before. Guide with examples:
[modding/blast-and-grapple.md](../modding/blast-and-grapple.md).

## Blast guarding: `ExplosionSpec.Blockable`

```csharp
public bool? Blockable { get; init; }   // ExplosionSpec, default null
```

| `Blockable` | Exact path (`ExactRadius`, `HitsOwner`, `Look = None`) | Carrier path (the game's explosion) |
|---|---|---|
| `null` (default) | unchanged: a guarding target may block (it loses stamina, not health) | unchanged: unblockable, as the game's bombs and spells |
| `false` | unblockable: a guarding target takes the hit like anyone else | unblockable (written explicitly) |
| `true` | blockable (same outcome as `null`, written explicitly) | blockable: a guarding target may block |

- **Side and thread.** Server world, tick thread, mod code (`Explosions.Explode`). A hosted game runs it in its server
  world once; clients see the replicated result. A joined client makes no explosions (unchanged).
- **What changes.** Only the game's own `canBeBlocked` input of each hit of *this* blast. Radius, path, carrier
  template, filters (owner, friends, `HitsOwner`), damage, push, reaction, debuff, attribution, Kiln zones and the
  crater stay as they are. The value is written into the blast's own impact instance; no template, program or other
  blast is touched, so two blasts never share it.
- **Capabilities.** `abilities.explosion_guard.exact` (`Explosions.GuardExactCapability`) and
  `abilities.explosion_guard.carrier` (`Explosions.GuardCarrierCapability`), managed rows of Kiln.Abilities, decided
  separately:
  - unavailable on a joined client (`WrongSide`) or when what any Kiln impact needs is off (`abilities.buffs`' basis:
    kiln.abilities natives, programs and instances, kiln.spawn components);
  - pending until a server world's registries are read;
  - unavailable (`SymbolMissing`) when the registered `applyDamage` does not take 25 arguments, when Kiln's exact
    program in this world lacks its two one-byte guard variables (exact), or when the game's explosion program
    `80a2448f` lacks its one-byte `CanBeBlocked` variable (config `0xae79ac62`; carrier);
  - available otherwise.
- **Refusal.** An explicit value on a path whose guard input is missing is refused before anything happens: no spawn,
  no hit, no look, no crater, no zone or ground work. `ExplosionResult.Refusal` is `TerrainRefusal.Unsupported` and
  `Reason` says why. Explode never switches path or radius to honour the choice, and never refunds damage. An unset
  `Blockable` never asks, so default calls keep working where a row is off.
- **Lifetime.** Nothing persists: the choice lives in one impact instance, which ends with the blast. Session and
  world changes need no cleanup.
- **Display.** `ExplosionSpec.DisplayName` ("TNT blast, 2.5 m"); `TerrainRefusals.DisplayName(TerrainRefusal)`.

### How each path passes it

- **Exact.** Kiln's program `explosion_area` (`6b696c6e-6578-706c-8000-000000000001`) has two variables,
  `SetBlockable` (bool, default false) and `CanBeBlocked` (bool, default true). Explode writes both only when
  `Blockable` has a value. With `SetBlockable` false the program makes its original `applyDamage` call (args[19]
  unconnected, byte for byte the 0.2.0-dev.32.37 call); with it true it makes the same call with args[19] =
  `CanBeBlocked`. Exactly one of the two calls runs per target.
- **Carrier.** All 21 carrier templates (TNT T1/T3/T4, barrel, bomb crate, Fireball 1–7, Ice Bolt 1–7, meteor, mine)
  run the game's explosion program `80a2448f`, whose `CanBeBlocked` variable feeds args[19]. No carrier template sets
  that config, so it stays false (unblockable). Explode writes `CanBeBlocked` into the blast's own instance (the same
  per-instance override path as `Damage1`) only when `Blockable` has a value.

### Guard input evidence

Static, on the pinned builds (server 27235125, exe sha256 `41bef056…`; client 27234833, `598f0973…`); capstone over
the `combat/ApplyDamage` prologue pattern (server function `0x17ff40`, client `0x3e0f80`); the two functions' guard
sequences are instruction for instruction the same.

- `applyDamage` (`0xb04d0e7a`, 25 arguments) args[19] is `canBeBlocked` (`tools/impact/data/natives.json`; 156 of 190
  vanilla calls connect it, 137 from a config named `CanBeBlocked`). args[0] `wasBlocked` is an output.
- Server `0x1802c0` (client `0x3e1300`): `eax = args[19]`; unconnected sets a flag to `0x18` and leaves the variable
  pointer null; connected clears the flag and keeps the pointer.
- Server `0x180c08..0x180c26` (client `0x3e1c48..0x3e1c66`): block eligibility = the target's guard condition
  `[rsp+0x54]` **and** (flag set **or** `*canBeBlocked != 0`), stored to `[rsp+0x58]` (`r8d = 1` at `0x180bd4`).
- Server `0x181d08` (client `0x3e2d48`): the block path (stamina instead of health) is entered only when that byte is
  set.
- So: unconnected = blockable (the lab's exact blast lost a guarding Vukah stamina, no health), connected false =
  unblockable (the game's bombs), connected true = blockable. The dev.32 decompile of server 27054986
  (`applydamage-new.c:447-453, 707-712`) reads the same.
- What a blocked hit answers as `applyDamage`'s result (landed or not) is not established; the exact program's
  debuff branch after the call is shared by both calls, so it behaves as before either way.

Automated proof: `tools/impact/tests/test_explosion_program.py` (`ExplosionGuard`: the defaults, the unset call is the
original one, a value changes args[19] only, guarded/unguarded × unset/true/false under the game's rule);
`managed/tests/Kiln.Abilities.Tests/ExplosionGuardTests.cs` (configs per path, the 2 × 3 × 2 matrix, refusal before
any effect, two blasts keep their own values, owner and filters unchanged, the row decisions);
`ExplosionHarnessTests.cs` through the public test kit (`KilnHarness.Explosions`).

Not observed in a live game: a guarding target's health and stamina against `Blockable = false` on both paths, and
unchanged client presentation.

# Blast and grapple decisions (since 0.2.0-dev.33.3)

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
    program in this world differs from the shipped variable layout (exact), or when the game's explosion program
    `80a2448f` lacks a one-byte boolean `CanBeBlocked` (config `0xae79ac62`) feeding every damage call.
    The carrier path also needs kiln.world and reflected resources to identify the program.
  - For an explicit choice Kiln checks the selected path before admission and again after a wait. The exact path
    verifies any existing program against the shipped bytes in the current world. Any selected carrier, including
    an exact blast’s visual effect, needs kiln.world and reflected resources. Kiln verifies the program and the
    overrides that suppress a visual effect’s own hit and disable a built-in crater before starting the blast.
    A specific template can therefore be refused even when the general capability is available.
- **Refusal.** An explicit value on a path whose guard input is missing is refused before anything happens: no spawn,
  no hit, no look, no crater, no zone or ground work. `ExplosionResult.Refusal` is `TerrainRefusal.Unsupported` and
  `Reason` says why. Explode never switches path or radius to honour the choice, and never refunds damage. An unset
  `Blockable` never asks, so default calls keep working where a row is off.
- **Lifetime.** The choice lives in one impact instance. A pending blast or crater stops when its server world
  ends. After a wait, a blast with an owner requires the same verified entity or player session. If the owner
  left, the ID was reused by a stamped entity or identity cannot be checked, the pending operation returns
  `TerrainRefusal.Failed`. An owner without a spawn stamp (an entity loaded from the save that Kiln did not spawn)
  is only checked to still exist, as `EntityRef.IsAlive`; players always carry a session stamp.
  A blast that already started stays recorded as started even if its crater could no longer run.
- **Display.** `ExplosionSpec.DisplayName` ("TNT blast, 2.5 m"); `TerrainRefusals.DisplayName(TerrainRefusal)`.

### How each path passes it

- **Exact.** An unset choice runs the original `explosion_area` (`6b696c6e-6578-706c-8000-000000000001`),
  byte for byte, with `applyDamage` argument 19 unconnected. An explicit choice runs `explosion_guard`
  (`6b696c6e-6578-706c-8000-000000000002`). The new program connects that argument to the per-instance
  boolean `CanBeBlocked`. Each program has one damage call per eligible target. Attachments scoped to
  the original program apply only to the default path.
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
  debuff branch after the call is identical in both programs, so it behaves as before either way.

Automated proof: `tools/impact/tests/test_explosion_program.py` (`ExplosionGuard`: the defaults, the unset call is the
original one, a value changes args[19] only, guarded/unguarded × unset/true/false under the game's rule);
`managed/tests/Kiln.Abilities.Tests/ExplosionGuardTests.cs` (configs per path, the 2 × 3 × 2 matrix, refusal before
any effect, two blasts keep their own values, owner and filters unchanged, the row decisions);
`ExplosionHarnessTests.cs` through the public test kit (`KilnHarness.Explosions`).

Not observed in a live game: a guarding target's health and stamina against `Blockable = false` on both paths, and
unchanged client presentation.

## Grapple eligibility: `GrappleTargets`

```csharp
public static class GrappleTargets                      // Kiln.Gameplay, since 0.2.0-dev.33.3
{
    const string EligibilityCapability   = "gameplay.grapple_eligibility";
    const string FlyingEnemyCapability      = "gameplay.grapple_flying_enemy";
    static string DisplayName { get; }
    static bool Available { get; }                      // the eligibility row's check, any thread
    static IDisposable Subscribe(string id, string revision, GrappleFacts requires,
                                 Func<GrappleCandidate, GrappleDecision> decide);
    static GrappleReadiness Readiness(string id);
}
enum GrappleDecision { Original, Accept, Reject }
[Flags] enum GrappleFacts { None = 0, FlyingEnemy = 1 }
record GrappleCandidate(EntityId Player, EntityId Target, bool Original, bool HasPullAnchor,
                        bool? FlyingEnemy, string DisplayName);
record GrappleReadiness(GrappleFacts Local, GrappleFacts Authority, GrappleFacts Matched,
                        string Reason, string DisplayName) { bool Ready { get; init; } }
```

The game decides per candidate whether a player's Grounding Hook may take a **pull-target** anchor (an actor the hook
pulls to the player). Its own rule asks the player's skills: one skill for a flying enemy, another otherwise. A
subscriber may answer instead:

- `Accept`: the candidate passes that check even where the skill rule refuses it. `Reject`: it fails it even where the
  rule accepts it. `Original` (or any other value): the answer before this subscriber stands.
- Both sides use the server’s mod load order and each mod’s subscription order. The **last** explicit
  `Accept` or `Reject` wins. The first subscription installs the hook. With no subscribers the hook leaves the game’s input alone.
- Only the eligibility check changes. Range, line of sight, how the prompt and the pull work, swing points, pull-self
  anchors, toggles, input and stamina stay on the game's route; other anchor types are never asked about.

**Candidate facts**

`Original` is the game’s own answer. `FlyingEnemy` means the selector found both enemy and flying behavior.
A false value says nothing about ground contact, faction, wildlife or tame status. `HasPullAnchor` is always true.
`Target` is the anchor's root actor (the anchor itself when it has none); a server-sent actor has the same id in a
client's world.

**Where it runs.** The game picks targets on the authority (a dedicated server; a host's server world) for every player,
and on a game client for its own player (the prediction that shows the prompt; a host runs both). A subscription is
asked:

| here | about | when |
|---|---|---|
| dedicated server | any player | that player's client declared the same registration |
| host | its own player | always (both of the host's worlds ask; the host acknowledges itself) |
| host | a joined player | that player's client declared the same registration |
| joined client | its own player | the server acknowledged this client’s declaration and supplied a matching registration |
| menu, loading | nobody | |

"The same registration" is the same mod id and `id`, the same `revision`, the same `requires`, and both sides supply
those facts. An unmatched peer, an unknown player or target (id 0), a required fact that is not supplied and a
subscriber that throws all keep the game's answer for that candidate. A client's answer never decides for the server:
the authority asks its own subscribers.

**Threads.** `Subscribe`, `Readiness` and disposing: any thread. `decide` runs on the game's worker threads inside the
targeting, possibly on several at once and nested: it must only read its candidate (no world reads, no waiting) and
return quickly. Kiln sets the subscriber's mod as the current mod around the call and restores the caller's after it.

**Registration.** Use a nonempty `id` made of ASCII letters, digits, `.`, `_` or `-` and a nonempty `revision` in
printable ASCII without spaces. A prefixed configuration digest works. Keep the combined declaration within the
channel's message size limit so it can reach peers.

**Errors.** `Subscribe` throws `ArgumentNullException` for a null `decide` and `ArgumentException` for invalid text,
unknown `requires` bits or a duplicate id in the same mod. An unavailable or refused link throws `KilnUnavailableException`
naming `gameplay.grapple_eligibility`. A mod unloading gets `InvalidOperationException`. A subscriber’s exception
cancels every override for this candidate, including earlier answers. Kiln tries to log the first exception per subscription.

**Lifetime.** Dispose the result to stop (twice is harmless). A mod's subscriptions end when it unloads: new calls stop
at the unload's start, the unload waits briefly for calls inside its callbacks, then the subscriptions go. Disposing from
inside the callback is allowed. The last subscription's end removes the native link's decider.

**Rows.**

| row | available when | otherwise |
|---|---|---|
| `gameplay.grapple_eligibility` | kiln.gameplay.grapple resolved the check on this build (ready or linked) and kiln.client can identify the world | `symbol-missing` (sigdb `gameplay.grapple_pull_check`), `faulted` (the link could not go in), `service-older` (no kiln.gameplay.grapple) |
| `gameplay.grapple_flying_enemy` | as eligibility | as eligibility |

### Readiness handshake

The optional `kiln:grapple` v1 channel carries registrations and acknowledgements. Vanilla clients and peers
without the channel can join and keep the game’s answer. Each registration names its mod, id, revision, required
facts and supplied facts. A side whose link is unavailable declares an empty list.

- A joined client sends its list once the channel is open and a local player is assigned, and whenever that
  list changes. It predicts only after the server echoes the current process session and sequence with its own
  ordered registrations. A change invalidates the previous acknowledgement. The client retries unanswered
  requests and renews a match every ten seconds.
  Losing the player or server, changing player, or retrying a missed renewal revokes the old reply, including
  for workers holding an earlier snapshot. The server drops a match after thirty seconds of silence.
- The authority acknowledges a remote declaration only when kiln.players can verify the in-game player and
  connection against the live slot. An early or unverifiable request stays unmatched. The client retries with a
  new sequence. The server rechecks the player session each step. A leave, lost channel, missing record or changed
  assignment retires the declaration even if the same ID reappears. A new declaration must have a newer sequence.
  When two live connections claim one slot the authority suppresses both decisions and acknowledgements for it.
  The server sends updated registrations to declaring peers when its rules change. Neither side sends decisions.
- A new connection or world starts unmatched, even with reused machine handles or player slots. The host’s own
  player needs no network declaration. Changes travel asynchronously, so a new match can take a round trip.

`Readiness(id)` reports where the calling mod's registration stands: `Local` (the required facts supplied here),
`Authority` (those the server declared for the same registration; on the authority, `Local`), `Matched` (both), `Ready`
and a `Reason` (on the authority, how many connected clients match; on a joined client, which part of the server's
declaration differs).

### Grapple selector evidence

Static, on the pinned builds (server 27235125; client 27234833); sigdb `sigdb/symbols/server.d/grapple.json` (the bytes
are the same in both executables), checked by `native/services/gameplay/tests/grapple_sigdb_test.py`.

- The ECS program `player_update_hookshot_targeting` (server and client) picks the hook target per player in
  `gameplay/GrappleSelect` (server `0xb07d0`, client `0x2c68d0`). It collects the entities in a box and, for each
  candidate anchor, finds its root actor and calls one predicate, `gameplay/GrapplePullCheck` (server `0x17acb0`, client
  `0x3dbe30`), at `gameplay/GrapplePullSite` (server `0xb0cbe`, client `0x2c6dbe`); `test al, al; je` skips the
  candidate on false. Range, line of sight, discovery and the offer write come after it.
- The predicate's inputs: the skill tree, the player's skills, the anchor's `hookShotType` (byte), whether the root
  has the program's first "other" template, and whether it has both of the first two. Those two are `Enemy01BehaviorState`
  and `Flying` (the third, `HookShotAnchor`, is the anchor read); which of the two is first is inferred from name order
  only, so Kiln uses only "has both" (an enemy that is flying). It answers: type 1 true; type 2 (pull target) one skill
  with both, another without; type 3 (pull self) true without the first template, else a skill; types 4 and 5 true;
  anything else false.
- Kiln's mid link on the call (kiln.hooks checked mid) acts for type 2 only: it calls the predicate with the same inputs
  for `Original`, asks the decider, and passes type 1 (always true) for `Accept` or 0 (always false) for `Reject` in the
  type register for this one call. The player is `world.currentEntityId` of the program's context; the target is the
  root's id the loop already holds.
- The selector's program lists read no faction, tame or wildlife component: there is no such fact to supply.

Automated proof: `grapple_sigdb_test.py` (the sites, the registers the link relies on, the predicate's answers for
every type and fact); `native/services/gameplay/tests/grapple_test.cpp` (the link's inputs, the fold, the decider
registry under ASan, UBSan and TSan, including order, removal while called and faults);
`managed/tests/Kiln.Contract.Tests/GrappleTargetsTests.cs` (decisions, order, faults, facts, identity, every role,
the handshake's join orders, stale and reused connections, the session sequence, unload, nesting, the native mirror,
the rows); `managed/tests/Kiln.TestKit.Tests/GrappleHarnessTests.cs` through the public test kit.

Not observed in a live game: the prompt and the pull after `Accept` and `Reject` on a host and on a joined client (and
whether the pull's own route checks the skill again), unchanged range, line of sight and stamina, and the prediction
matching the authority.

## Moving points

Since 1.0, a server mod can give the player's own grappling hook a point to
pull the player towards. See the [six-second seat example](../modding/blast-and-grapple.md#pull-a-player-up-to-a-flying-creature).
All calls and callbacks are on the server tick thread in a running world.

- `GrappleAnchors.Add(position, changed, options)` creates a free point.
  Its handle's `Move` returns false for an attached or ended point or another mod.
- `GrappleAnchors.Attach(entityRef, changed, options)` follows the body root
  or `From = OfferOrigin.Joint(name)` and applies `Offset` in metres along
  the body's axes. It uses the same geometry and named attachment slots as
  offers. A slot may supply a rest pose. A missing joint or unidentified body
  at creation raises an argument error. Losing either later ends the point,
  even if a different body takes the old id.
- Omit `options` for everyone, a 30 metre starting range and no expiry.
  `Players` names current sessions, so a new occupant of the same slot gets
  no invitation. `Range` and `Lifetime` must be positive. Time passes on the
  server's game clock. Ranges above 30 m and speeds above 12 m/s give a warning.
  A long shot needs a loaded, clear path. Fast turns can outrun prediction.
- `GrappleAnchors.Own()` lists your active handles. Read `Position`, `Entity`,
  `Active` and `Players` on each one. `Dispose()`, expiry, loss of the body,
  world change or mod unload retires it. There is nothing to save.
- `GrappleAnchors.CanUse(player)` checks support for that session. A host
  needs prediction support. A joined player's game must negotiate the optional
  `kiln:grapple-points` channel with the server. With 33.x or no Kiln on
  either end there are no extra points for that player. Ordinary hooks keep
  working. This check says nothing about the player's equipment or aim.

The server picks the point closest to the direction of view within a cone
(dot product above 0.9) and checks voxel sight from 1.5 m above the feet.
Props and doors are outside that sight test. A game target wins. Kiln adds
the offer and follows it until release, leaving the input, equipment, stamina,
animation, rope and movement to the game. A joined player gets only their own
dated point and velocity. Prediction can project it forward by up to 350 ms.
There is no extra entity or collision. With no points and the last pull
released, the program wrappers and step callbacks are removed.

`changed` receives the handle, player and feet in `GrappleChange`. `Held`
starts a pull. On the first step the feet come within one metre of the sampled
point, `Arrived` runs after movement. You can call `RideSeats.Board` there.
Otherwise the end is `Died`, `Travel`, `Disconnected`, `Expired`, `Removed`,
`TargetGone` or `Cancelled`. The game does not tell us a blocked pull from a
cancel. On loss we use the last known feet. No callback runs into an unloading
mod. The next hook update releases a retired line through the game's exit state.

**Still to check in game.** The game's update needs a live id. Kiln uses the
player's existing stationary action-bar inventory page as that id and never
writes the page. Whether prediction can resolve it, how the prompt and rope
look on each screen, whether the player snaps back on a turn and whether
boarding succeeds in play have only been investigated offline. In TestKit,
`kiln.Grapple.Body`, `Hold` and `Pull` script body and player positions.
They do not simulate the game's physics or draw a rope.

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

Since mod API 0.2.80 (0.2.0-dev.33.37), a server mod can give the player's own grappling hook a point to
pull the player towards. See the [example with a flying creature](../modding/blast-and-grapple.md#pull-a-player-up-to-a-flying-creature).
Making and changing points, and the callbacks, are on the server tick thread in a running world.

- `GrappleAnchors.Add(position, changed, options)` creates a free point.
  Its handle's `Move` returns false for an attached or ended point or another mod.
- `GrappleAnchors.Attach(entityRef, changed, options)` follows a body. Losing the
  body ends the point, even if a different body takes the old id.
- `GrappleAnchors.Own()` lists your active handles. `Dispose()`, expiry, loss of the body,
  world change or mod unload retires one. There is nothing to save.
- `GrappleAnchors.CanUse(player)` checks support for that session. It says nothing about
  the player's equipment or aim.

### Where on the body

| Option | The point goes with | When it can't be read |
|---|---|---|
| none | the body's root. `Offset` in metres along the body's axes | the body is gone, the point ends |
| `From = OfferOrigin.Joint(name)` | that joint, found like a prompt's. `Offset` along the **body's** axes | a joint nothing animates on the server answers with its place on the model at rest, and `Live` is false |
| `Slot = new RideSlot(name)` | that animated slot. `Offset` along the **joint's** axes, so it turns with the joint | never the rest pose: `Live` is false, nobody can take hold, and a pull ends after half a second. The point stays |

`Slot` takes what a seat takes. For a rider's place give it the seat's own two values:
`Slot = seat.Slot, Offset = seat.Offset.Position`. With a `RideSlot.Rest` the offset is a place on the body at rest,
as it is for the seat. On a neck that rolls 45 degrees, an offset of one metre that turns with the body only is three
quarters of a metre away from that saddle.

An unknown joint or slot name and a body without an identity raise an argument error at the call. A slot the body has
not placed yet does not: wait for `Live`.

### Options and what you can read

- `Range` (30 m) is for starting. A pull may go farther. `Lifetime` runs on the server's game clock, `TimeLeft` reads it.
  `Players` names current sessions, so a new occupant of the same player slot gets no invitation.
- `ArrivalDistance` (1 m) is how near the feet must come. The whole way the point goes in the step counts, so a fast body
  needs no larger number. A point above a creature's back cannot be reached from below, because the body is in the way. Hang it
  where the way is free, or choose a distance that reaches through the body. On a server a player hung 3.9 m under such a
  point until the game let go, and with 4.5 m four of four arrived.
- `GameRope` (true) asks for the game's own rope, see below.
- The handle has `Position`, `Velocity`, `Live`, `Players`, `Entity`, `TimeLeft` and all its `Options`.

A range above 30 m and a speed above 24 m/s give a warning and work as asked. A long shot needs a loaded, clear path.

### What the callback gets

`Held` starts a pull. `Arrived` runs after the movement of the step in which the feet reach the point, and you can call
`RideSeats.Board` there. Otherwise the end is `Died`, `Travel`, `Disconnected`, `Expired`, `Removed`, `TargetGone` or
`Cancelled`. The game does not tell us a blocked pull from a cancel.

The creature's death alone does not end a pull. While its body is there the pull should go on to it, to `Arrived`, or to
`TargetGone` when the body goes. To let go earlier, `Dispose()` the point when the creature dies.

The game pulls the player to where the point was when the step began. `AimedAt` is that place, `Target` is where the
point is now, and `Position` has the feet, or the last known ones on a loss. A body at 24 m/s is up to 1.2 m further on
after a step of 50 ms. To a fast point the pull goes over a place above it, and the last 2 m to the point itself. No callback runs into an unloading mod. The next hook update releases a retired line through the
game's exit state.

### How fast a body can be

The game winds up for 0.3 seconds, then pulls at about 30 m/s, on a curve for a while faster. It has no limit of time or
distance. So a fast body takes a long way. The first two rows were measured on a dedicated server with a test player. The other rows
come from a simulation of the game's program:

| The body | The player arrives after | that far from where they stood |
|---|---|---|
| 24 m/s in a rising turn, coming, crossing or leaving (measured) | about 6, 6 or 5 s | 115, 140 or 125 m |
| 24 m/s straight away (measured) | about 10 s | 250 m |
| 28 m/s straight away (simulated) | 8 s | 260 m |
| 32 m/s straight away (simulated) | never | |

The simulation had said 2.5 to 4.2 seconds for the first row and 5 for the second. So plan about twice the time the simulated rows say. One of the two measured
pulls to the coming body ended early with `Cancelled`. The point stays after that, and the player can throw again.

The measured pulls went along the game's curve. That curve hangs between the place of the throw and the point, and a fast body can
swing it round so quickly that the game lets go. So Kiln pulls straight as soon as the point is faster than 8 m/s, which is also
where the game lets go of a moving target of its own. The pull then comes from above, so that the body is not in the way: it goes
at a place 0.6 m over the point for each metre still to go, at most 4 m over it, and at the point itself for the last 2 m.
In the simulation no straight pull was let go, and it took up to a second and a half longer. No server run has shown that yet.

- A point that stands or moves slowly keeps the game's curve, which goes over edges. A straight pull does not go round
  anything.
- When a body takes off with somebody on the line, the pull goes straight from then on, to its end.
- `Arrived` and `ArrivalDistance` go by the point itself, and so does the game's rope.

Give `Lifetime` and the creature's path room for it, or let the creature slow down while somebody is in `Players`.

### Ropes

The game draws a rope to an entity. Kiln has none for a point, so it depends:

- **On a body** the game is asked to draw its own rope to that body, on every screen, also for players without Kiln. It ends
  where the game aims at the body (where a lock-on would sit), not at your `Offset`.
- **A free point** has no rope of the game's.
- **For your own rope**, set `GameRope = false` and draw from `GrappleLines` on each screen. `GrappleLines.All` has everyone
  on a line within 250 m: the player, the body and the point. `GrappleLines.Of(player)` has one. Any thread, in every frame.
  On a point with a `Slot` it is where this screen draws the joint (`Drawn` is true, from the second read on). Otherwise
  it is the server's last word carried on, which on a fast body is a few metres ahead of its picture.

The small marker the game shows at a target you can hook stays where the point was when it first appeared.

### Who can use it

| Player | Server | |
|---|---|---|
| this Kiln | this Kiln | everything |
| 33.36 or older, or no Kiln | this Kiln | `CanUse` is false, no extra point is offered. They see others pulled as the server moves them, and the game's rope on a body |
| this Kiln | 33.36 or older, or no Kiln | no points, `GrappleLines` is empty, ordinary hooks as always |

A hosting player needs prediction support on their own game. A joined player's game must have the optional
`kiln:grapple-points` channel.

### How it works

The server picks the point closest to the direction of view within a cone (dot product above 0.9) and checks voxel sight
from 1.5 m above the feet. Props and doors are outside that sight test. A game target wins. Kiln adds the offer and follows
it until release, leaving the input, equipment, stamina, animation and movement to the game. A joined player's game gets the
point, its velocity and the moment of it with each step and works out where it will be when the server gets there: a whole
round trip ahead, half a second at most. `Velocity` is the speed over the last step, or over the last tenth of a second when the
server's steps were not equally long, because a body's way and the clock don't match in such a step. In a rising turn at 24 m/s with 150 ms each way that guess is off by about half a metre.
On that player's screen the point therefore runs ahead of the drawn creature, by about its speed times the round trip.

There is no extra entity or collision. While nobody has a point there is no hook, read, write or message, and with the last
point gone the program wrappers and step callbacks go too. A held line costs the players near it one small message ten times a second.

The game's update needs a live id for what a hook hangs on. Kiln uses the player's existing stationary action-bar inventory
page as that id and never writes the page. That page has no place in the world, so the game would face it nowhere and
draw no rope to it. For the time of the pull, Kiln writes the point as the place of the player's `HookAttached` target and
the body as its entity. The game's own program puts the page back whenever it finds it changed, so nothing outlives the line.

**Still to check in game.** On a dedicated server a test player was pulled, arrived and got into the seat. Nobody has seen any of
this on a player's screen: whether prediction resolves the page, how the prompt and the rope look, whether the player snaps back
on a turn. In TestKit, `kiln.Grapple.Body`, `Hold` and
`Pull` script body and player positions, and `GrappleLines` shows the harness's host who is on a line. They do not
simulate the game's physics or draw a rope.

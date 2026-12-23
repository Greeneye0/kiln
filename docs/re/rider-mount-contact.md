# A seated rider and the creature they ride

Two rules of the game take a seated rider for a stranger: a push away from falling players, and the creature's own
collision. The sigdb anchors are in `sigdb/symbols/server.d/world.json` and the code in
`native/services/world/rider_mount_contact.cpp`. Each place below counts for itself: a game version on which one is not
found keeps the others, and `kiln.log` says once what is missing. A place that is found but can't be hooked lowers its
capability row as well.

## Who sits on whom

`rider_pairs.h`: the players whose seat is in the engine at the start of a step. The attachment code writes it on the
server tick before the step's jobs run, and the jobs only read it. In the first step without the seat the pair is gone,
however the ride ended. Only the server world's steps read it (a hosted server's too): a client's own world has the same
entity ids for other things.

Each pair carries the seat's height above the mount's origin: the attachment's offset times the mount's scale, worked
out again for every step, so a `Move` changes it. A seat on an animation point has none, because the offset does not give
it, nor has one on a mount whose scale cannot be read.

A seat is **low** when it is less than 0.1 m above the top of the mount's collision shape, `max(height,
maxStepHeightVoxels + 0.25)`. The shape builder (`S 0x3b110` on 27410843) starts the shape a step height above the feet
and gives the part above it at least 0.25 m; the movement step reads no transform scale. Kiln reads the two numbers at
the step's entry, from the `MovementColliderConfig` the step was handed (its fifth argument is `{Locomotion*,
MovementColliderConfig*}`), after every other hook there: `kiln.visuals` gives a body that a mod resized its own config,
and that shape is the one the game then moves. A seat without a height, or a config that cannot be read, is not low.

## The push

`locomotion_falling_force_field` (server 0x1e07b0 on 27410843) moves creatures out from under a player who counts as
falling: `DynamicLocomotion.state` Falling and a vertical velocity not above zero. A seated rider has no ground, so they
count. The push is 2 m/s times the creature's `pushBackScale`, away from the rider, for every creature in range that has
push-back enabled, their own mount included: it creeps while standing and runs off its ordered speed, too slow at usual
speeds and too fast above about 14 m/s.

- `world/RiderContactPush` (feature `world.rider_mount_push`): right after the rule has looked up one creature near the
  player. The creature is in `rax`, and a null one is skipped. When the creature is the one this player sits on, Kiln
  writes null. The player is the program row's entity (`world/CurrentEntityId` of the context in `r15`), the creature's
  id lies in the rule's list of finds (`[[rbp + world/riderContact.found] + r13]`).

It acts on the ground and in the air, on a high seat and a low one. The same rider goes on pushing other creatures, and
another player who falls onto the mount still pushes it. On a creature whose `pushBackScale` is 0 the game never pushed.

## The collision

The movement step (`rules/ResolveActorCollider`, one call per creature) sends the game's physics queries with two entity
ids to leave out: the body itself, and what the body sits on. The second is chosen just before the queries: a body with
an `InteractionAttachmentGuest` in actor state 0x24 gets the thing it sits on, every other body none. A mount's is
none, so its own rider is an obstacle. With a low seat the creature doesn't climb, and on the ground it runs backwards
against its order. With a high seat a fast climb keeps stopping, as soon as one step is longer than the gap to the rider's
feet.

- `world/RiderContactId` (feature `world.rider_mount_ids`): the instruction where both ways of that choice meet, the id
  in `ebx`. While the creature flies (actor state flag 39) and somebody sits on it, an empty id becomes a rider's; on
  the ground and in a jump only a rider on a low seat.
- `world/RiderContactSweep` (feature `world.rider_mount_sweep`): the sweep behind those queries, right after its shape
  search returns. The hit list is on the sweep's frame (`{data, count, capacity}`, the count captured as
  `world/riderContact.hits`, `queries/hit.stride` bytes per hit with the entity at `queries/hit.entity`). Hits of the
  creature's own riders are removed before the game walks the list, so more than one rider is left out too: in flight
  all of them, on the ground and in a jump those on a low seat.

Both act only inside that creature's own step, between the step's entry and return on the same thread.

Not covered: two ray casts of the step (one with both ids, one with the body's own only) and an overlap test with no id,
which runs after a sweep has already hit something. None of them goes through the shape search.

## Builds

All three places are found once on every server and client binary Kiln has a record for
(`native/services/world/tests/rider_mount_contact_sigdb_test.py`). Servers 26430253 and clients 26430625 keep the hit
count in other registers and have a second pattern for the sweep; riding is not qualified there.

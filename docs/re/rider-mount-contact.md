# A seated rider and the creature they ride

Two rules of the game take a seated rider for a stranger. This page is the collision; the sigdb anchors are in
`sigdb/symbols/server.d/world.json` and the code in `native/services/world/rider_mount_contact.cpp`.

## Who sits on whom

`rider_pairs.h`: the players whose seat is in the engine at the start of a step. The attachment code writes it on the
server tick before the step's jobs run, and the jobs only read it. In the first step without the seat the pair is gone,
however the ride ended. Only the server world's steps read it (a hosted server's too): a client's own world has the same
entity ids for other things.

## The collision

The movement step (`rules/ResolveActorCollider`, one call per creature) sends the game's physics queries with two entity
ids to leave out: the body itself, and what the body sits on. The second is chosen just before the queries: a body with
an `InteractionAttachmentGuest` in actor state 0x24 gets the thing it sits on, every other body none. A mount's is
none, so its own rider is an obstacle: a dip at the take-off and a climb that is blocked.

- `world/RiderContactId` (feature `world.rider_mount_ids`): the instruction where both ways of that choice meet, the id
  in `ebx`. While the creature flies (actor state flag 39) and somebody sits on it, an empty id becomes the rider's.
- `world/RiderContactSweep` (feature `world.rider_mount_sweep`): the sweep behind those queries, right after its shape
  search returns. The hit list is on the sweep's frame (`{data, count, capacity}`, the count captured as
  `world/riderContact.hits`, `queries/hit.stride` bytes per hit with the entity at `queries/hit.entity`). Hits of the
  creature's own riders are removed before the game walks the list, so more than one rider is left out too.

Both act only inside that creature's own step, between the step's entry and return on the same thread.

Not covered: two ray casts of the step (one with both ids, one with the body's own only) and an overlap test with no id,
which runs after a sweep has already hit something. None of them goes through the shape search.

## Builds

Both places are found once on every server and client binary Kiln has a record for
(`native/services/world/tests/rider_mount_contact_sigdb_test.py`). Servers 26430253 and clients 26430625 keep the hit
count in other registers and have a second pattern; riding is not qualified there.

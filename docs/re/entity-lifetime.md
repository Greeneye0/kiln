# Entity lifetime: where entities are born and retired (dev.33, world.entity_incarnation)

Dedicated server Steam build 27054986, executable SHA-256
`d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605`. Client 27063612
(`20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d`) matches the same patterns statically only: it is
a live-test candidate, never qualified by this note. Definitions: `sigdb/symbols/server.d/entity-lifetime.json`.
Census and mutation tests: `native/services/world/tests/entity_lifetime_sigdb_test.py`. Runtime:
`native/services/world/lifetime.cpp` (hooks) and `lifetime_ledger.h/.cpp` (the ledger).

## Hosted server worlds

The 27234833 client record (`598f0973…`) grants static qualification against server 27235125
(`41bef056…`). On each image the test above pins five direct retirement calls, two emplaces, three slot
claimer calls and no tail jumps to the observed entry points. The map is at storage +328, the ID at record
+16 and the inserted flag at result +8. The test corrupts each point and the flag capture independently.

The host can populate the server map before publishing a tick. Classify each call by storage kind (+8).
Only server storage contributes births or retirements. Pair a nested client insertion with its own ignored
return, even if it uses the same ID. Stopping a storage drops its table. An old insertion cannot complete
across a server epoch change. First use still requires the live server world and a covered incarnation.
Neither a client-only storage nor a menu tick authorizes server writes. An earlier hosted run on client 27234833 (Proton, `eff8076`) captured a live wolf and showed a model
following its Chest point. That observation leaves numeric ID reuse and remote rendering unverified.

After permanent observer loss the next drained server Pre or server stop withdraws the lifetime row
and any active rider teleport, placement exclusion, nonplayer animation identity and ground control rows.
Attachments withdraw their own rows. A normal world stop keeps coverage for the next world.

## Why

The field Kiln called the entity generation (record +0x14, `entity_generation` in the ECS read layout) is the parent
ID, not an incarnation. The numeric ID can be reused, and `CreateEntity` with an explicit ID bypasses the storage's
`next_id`. SpawnTime is shared by entities created in one step. No game value tells two entities under one ID apart,
so Kiln keeps its own incarnation per numeric ID, from the two routines below.

## The two points

| | Server 27054986 | Client 27063612 | Signature |
|---|---|---|---|
| Lower retirement routine `world/EntityRetire(storage, record, reason)` | RVA 0x65aca0 | RVA 0x9c18b0 | `(rcx storage, rdx record, r8b reason)`; prologue checks `storage.kind` (+8) |
| Entity map emplace `world/EntityMapEmplace(map, result, &id)` | RVA 0x66ef30 | RVA 0x9d5a20 | `rcx` = storage + `spawn/storage.entity_map` (0x148); `rdx` result `{record* +0, bool inserted +8}`; `r8` = &id; returns `rdx` |

### Retirement: five direct calls, no other reference

| Call site (server) | Caller | Reason |
|---|---|---|
| 0x617bb3 | grid deserializer (deserializeEntityGrid) | 4 |
| 0x642709 | `spawn/DestroyEntity` | caller's |
| 0x6435ae | world teardown | 1 |
| 0x6c8400, 0x6c86f2 | state/delta applier | 1 |

No tail jump and no address-taken reference reaches the routine. The public create/destroy wrappers see only one of the
five. The routine reads the record's ID at `spawn/record.id` (+0x10) before it tears the record down, so the detour
reads the same ID first.

### Birth: the only insertion into the entity map

The emplace is called twice: `spawn/CreateEntity` at 0x628a19, and the create-or-update of the grid/delta state applier
(0x632fa0) at 0x63300f (the "alternate xref"). The emplace claims a slot only through the map probe 0x678430, whose three
callers are the emplace, an unreferenced twin 0x66e520 (only a `.pdata` entry points at it) and the rehash copy 0x684bc0
(called from 0x6b8180, which the probe itself calls when the map grows). A rehash moves `id -> record` pairs unchanged:
it changes no identity. The emplace's result: a fresh insertion stores the pool record and `inserted = 1`; an ID already
present returns its record and `inserted = 0` (an in-place update); a null pool allocation stores a null record with
`inserted = 1`; a full pool erases the slot and returns `{null, 0}`. The record's ID field is set by the caller after the
emplace, so the ledger keys on the emplace's ID argument, not on the record.

## The ledger's rules (lifetime_ledger.h)

- Before every emplace, the ID's incarnation ends. After it, the record the map holds under the ID gets a new
  incarnation (a fresh birth or an in-place rebirth: the cost of a rebirth is only that old handles refuse). A null
  record gets none.
- Before every retirement, the ID's incarnation ends (the record pointer is compared and counted).
- An unreadable server record or result, or storage overflow, invalidates all incarnations. A world stop
  forgets only that storage. Every server stop advances the epoch, even before the first birth completes, so
  a late return cannot enter a new world at the same address. The ledger stops answering at serial 0xFFFFFFF0.
- Entities that existed before the hooks were installed have no incarnation (late enrollment): they refuse every
  identity-bound write. kiln.world installs the hooks in `kiln_plugin_main`, before the server world exists.
- Readers take no lock and never wait (a sequence counter; up to 1,024 retries, each odd count followed by a pause
  instruction, then "busy"): the lookup is safe inside the engine's write gate hold (`tests/lint_hold.py`). "Busy" is no
  answer, never "another entity". The entity reads answer unreadable (try again), not stale; `current()` of
  `kiln.internal.world.lifetime` answers `KILN_ECS_ERR_BUSY`; kiln.creature_control keeps the body for that Pre and drives
  nothing. Seen live on 27054986: a worker thread's validate met a busy ledger under the server's own births.

## Forcing a numeric ID reuse (the lab fixture)

The engine's next entity ID is pre-incremented (`id = ++counter`; the counter is the world storage's `next_id`). An ID
still in the map is refused (`[ecss] Entity id N already exists`). To reuse A's ID after A is retired, the fixture
(`native/services/world/tests/lifetime_lab.cpp`, lab only, never staged) sets the counter to A - 1, spawns, and puts the
counter back at once. Compare-exchange writes are taken off the tick: on the server tick they answer busy (in frame), and a
raw thread's first attempt in a step usually meets the frame and latches the owner busy for that step. The fixture runs
them in kiln.tasks `AFTER_STEP` bodies, as the API documents.

## Residual risks, stated

- A missed retirement (the create-or-update's failure path erases the slot through 0x689620 without retiring) leaves a
  stale entry. It is harmless: any later insertion under that ID passes the emplace, which ends the stale incarnation first.
- The entity reads also compare the record pointer the ledger saw with the mapped record. An insertion the ledger did not
  observe is caught unless the pool hands the same record address back to the same ID (LIFO reuse); the census above is
  the argument that no such insertion exists on this build.
- The hooks use the storage kind to ignore client and prediction records. Consumers look up incarnations
  only in the server world's storage (`storage_of(server world)`).

## Area unload

Static reading (2026-12-21), dedicated server Steam build 27410843 (SHA-256 `8fbc801bcbe6645c…`) and client 27410447.
Addresses are RVAs. This section is about which entities leave the game because nobody is near them; Kiln.Saves uses it to
keep their data (`managed/services/Kiln.Saves/Entities.cs`, `Gone`).

- `DestroyEntity` (server 0x642570, client 0x9a9770) takes a mode. Mode 2 is the unload. Two places pass it: the scene
  cell unload loop (server 0x6cc3e2 in 0x6cc2a0, called by the cell loader 0x6cba40; client 0xa32bc2 in 0xa32a80, loader
  0xa32220), and the processor of the server's messages that a joined game runs (server image 0x67ba42, client 0x9e2be2).
  Every other caller passes 0 or 1.
- The loader builds the id of each entity it creates from a scene cell as
  `(((cell | 0xfffff800) << 2 | generation) << 18) | index`, so bit 31 is set. Entities created in play (placed, built,
  spawned) take the storage's counter. The generation byte of a cell (cell +2) goes up only when a cell is loaded again
  while it was still unloading (0x6cc432).
- The loader runs on server storage only (byte +8 is 0), dedicated and hosted alike.
- A cell unloads when every corner is over 258 m from every player and hot point ([world.md](world.md), "Keeping a far
  area"). So an entity within 258 - 181 = 77 m of a player (181 m is half the diagonal of a 256 m cell) is in a loaded
  cell, and one that disappears there was destroyed.

Not verified: whether a player's base keeps the world objects inside it loaded; no hosted-world run; no run watched one
particular object unload and return.

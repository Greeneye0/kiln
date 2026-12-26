# Collider shape registration (`RegisteredCollidersOnly`)

Dedicated server Steam build 27054986, executable SHA-256
`d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605`. Static reading of that exe only [static]; lab
facts are cited from their reports [lab]. Companion to [placement-residency.md](placement-residency.md).

`kiln.queries` answers a body placement's collider leg with the engine's own box overlap (`queries/ColliderVolume`,
RVA 0x6450e0) against the `ecs::ColliderSystem` physics object (`ColliderSystem+0x1a0`, `queries/volume.physics`).
An empty answer only says that no shape *registered in that object at that moment* overlaps the box. Previously
(`cbebe92d`) the service withheld `EntityColliders` altogether with `ColliderRegistrationUnverified` because no sigdb
feature `qualified/queries.collider_registration` existed. Since 0.2.0-dev.33.36, once residency (R3) holds before and
after an empty overlap, `kiln.queries` gives the engine's answer (`EntityColliders` included, `ok = 1`) and sets
`Reason` to `RegisteredCollidersOnly` so callers know gaps G1 and G2 below remain open and can ask again a step later.

## What registration is on this build

| Piece | Server RVA | Reading |
|---|---|---|
| Create | 0x61f350 | `(ColliderSystem*, entity, ...)`. With the physics object at `+0x1a0` present it takes the lock word at that object's `+0x1c` (`lock add 0x10000`, spinning on 0x57ca40), takes the next handle from `+0xa0` (incremented in place), allocates the body (0x61ffe0), adds the shapes (0x6c0c30), releases the lock and returns the handle. Without the object it uses the older grid at `+0x118` (0x61f600). |
| Destroy | 0x641740 | The same lock sequence; erases the handle from the body map at `+0x48` (count `+0x58`, values `+0x88`) and frees the body. |
| Direct callers of create | 0x6bf8d9, 0x6bd567, 0x19b9fb, 0x62e150 | `static_collider` (update 0x6bf720), `collider` (0x6bd150), `sequence_event_collider` (0x19b6e0), and 0x62dcb0. 0x62dcb0's only direct caller is 0x67a1f0, which is the tail of `process_query_commands` (update 0x6be710, SYSTEM, declares only `ecs::QuerySystem`) and of an unreferenced thunk at 0x67a1e0 (no direct or `lea` reference found). |
| Direct callers of destroy | 8 sites | Among them `collider` (0x6bd295, the branch that clears `Collider+8`) and `world/EntityRetire` (0x65b2f2): retiring an entity unregisters its shape at once, inside the retirement, wherever that runs. |

The program table (sigdb/programs/server/d6037fd6….json) names every writer of `ecs::ColliderSystem`:

| Program | Flags | What it registers |
|---|---|---|
| `static_collider` | 0x8 (INIT) | Entities with a `ColliderResourceComponent` template and a `StaticCollider`: once, when the entity first matches. Writes the handle to `StaticCollider+8`. A template whose collider resource lists no shapes (`[resource+4] == 0`) gets none. |
| `collider` | 0x200 (CHUNKED, every step) | Entities with the template and a `Collider`: creates a missing handle (`Collider+8 == 0`), and destroys and clears it on the branch that reads the optional toggle and despawn state. |
| `move_colliders`, `collider_physics_*`, `move_collider_with_ray` | per step | Update registered dynamic bodies (pose, velocity, forces) or cast against them. |
| `sequence_event_collider` | 0x200 | Short-lived action colliders. |
| `collider_system`, `collider_grid_join` | 0x404, 0x4 | Physics update and per-worker list merge. |
| `process_query_commands` | 0x4 | Creates through 0x62dcb0 (above) while declaring only `ecs::QuerySystem`. |

The overlap query uses mask `UINT32_MAX` (`placement_colliders.cpp`), so it also reports interaction and combat
shapes: a positive answer is conservative.

### When registration happens relative to Kiln's Pre and Post

`SimStep` (0x6cca30) is the function `kiln-core`'s tick wraps: Pre runs before its body and Post after it.

1. `RunInitPrograms` (0x64cc70, call at 0x6ccc2a): INIT programs, including `static_collider`.
2. `StepPrograms` loop (0x64db90, 0x6ccc4a): every per-step program, including `collider` and the movers.
3. Command application (0x6c3fc0, 0x6ccc60): queued entity creations (0x6c31c0 calls `spawn/CreateEntity`).
4. A second `RunInitPrograms` (0x6ccc74) **only when the byte at `*(storage)+0xe18c31` is set**; its value on the
   dedicated server was not read.
5. Deferred destroys (`spawn/DestroyEntity` loop at 0x6ccc9f).

Outside `SimStep`, one of its three callers, the world update 0x6c0400, deserializes streamed entity grids and applies
state through 0x6a1e30 (entity births through the create-or-update at 0x632fa0, the second caller of
`world/EntityMapEmplace`; see [entity-lifetime.md](entity-lifetime.md)) *before* it calls `SimStep` (0x6c0578, then
0x6c05be). Which caller drives the dedicated server's world was not confirmed at runtime.

So, at the two points where a placement query may run:

- **Pre:** if 0x6c0400 drives the server world, entities streamed in during this frame exist (their origins are
  visible) but have not passed step 1 or step 2, so neither their static nor their dynamic shapes are registered yet.
- **Post:** static shapes of entities born in step 3 are registered only if step 4 ran. Dynamic shapes of entities
  born in step 3 wait for the next step's `collider` run.

A table Kiln spawned next to a body appeared in both the origin check and the collider check on the next step
[lab, dev.33 recovery-terminal fixture]. That is consistent with Kiln's spawn being applied inside the step. It does
not show that every birth is registered by the next Pre or Post.

## What a registration proof has to establish

For an empty overlap to mean "no collider overlaps the box", all four must hold at the query:

| | Requirement | Status on 27054986 |
|---|---|---|
| R1 | **Completeness of sources.** Every entity whose shape could reach the box exists in the server world, so its source scene part and terrain are resident. Needs a bound R on how far any shape reaches from its entity's origin, and residency of every source part within R of the box. | **Not established (gap G1).** |
| R2 | **No pending registration.** Every existing entity with a collider template has its handle (`StaticCollider+8` / `Collider+8`) registered, and dynamic bodies are at their current pose. | **Not established (gap G2).** No engine count of pending registrations was found; the step order above can leave unregistered births at both Pre and Post. |
| R3 | **Residency of the touched cells.** Every touched 256 m scene chunk and level-6 terrain tile is loaded, before and after the query, in the same step. | Established for the touched cells (`queries.collider_residency`, lab qualification). |
| R4 | **Invalidation.** A registration change after the answer must void it. | Established by the step binding for additions reached directly: each direct creator is a program run inside `SimStep`, and the answer is valid only in the step it was made (`WorldChanged`, `RevalidateBodyPlacement`). Destruction also happens in retirements outside the step; it can only make a clear answer more true. The unreferenced thunk 0x67a1e0 is the open end. The body map count (`+0x58`) and next handle (`+0xa0`) are a cheap witness for a change during the query itself; Kiln does not read them yet. |

### Gap G1: reach across scene parts

The residency check covers the parts the box touches. A shape whose entity originates in a neighbouring part reaches
into the box while that part is not loaded, and is then simply absent from the physics object. The stock archive has
a concrete case: `Prop_Mines_Boardwalk_8m_02` in source part 332 overlaps part 292 (dev.33 placement-residency
review, an offline scan of content build 1313305: 17 origins outside their authored part, 493 candidate crossing
boxes). Bounding R needs all of:

- the compact placement scale codec (the offline bound of 64.46 m assumes `scaleRaw / 8192`, unverified);
- the shapes of the 356 templates that carry `StaticCollider` with no decoded root primitive;
- child, procedural, spawned, saved and player-built entities, which the archive does not bound;
- dynamic bodies (creatures, mounts, projectiles), whose reach is their own shape around a moving origin.

Without R no finite set of resident parts certifies that the shapes that could reach the box are registered.

### Gap G2: births after the registration passes

Streamed-in entities are unregistered at Pre, and births in the command phase can be unregistered at Post (above).
A check would need, for every entity whose origin lies within R of the box, its collider template and handle: bounded
by G1 again, and over the origin scanner's 65,536-entity limit on a busy world.

## What would qualify it

Either an engine guarantee found in the code (for example, a part is published to the scene mask only after every
part whose content reaches it is registered), or all of: a verified scale codec and template-shape census giving R
for authored content, a bound for runtime-created bodies, residency of every part within R, a per-entity handle check
within R of the box, and the witness of R4. Each piece then needs a dedicated fixture with a cross-part shape whose
source part is unloaded, a just-streamed body, and a body registered or destroyed between check and use.

## Owned restore's registered-collider clearance (owner decision, 2026-12-03)

While `EntityColliders` was withheld, nonplayer owned-body restore (`OwnedEntityRecords.Restore`, `Kiln.Saves`
`OwnedPlacementPolicy`) admitted `Unresolved` with reason `ColliderRegistrationUnverified` and coverage
`Sampled | VoxelVolume`. Since 0.2.0-dev.33.36 `kiln.queries` returns a full `Candidate` with `FullClearance` and
advisory reason `RegisteredCollidersOnly` directly, which `OwnedPlacementPolicy` admits as `FullClearance` while
keeping the legacy `ColliderRegistrationUnverified` fallback for older native builds. Every other refusal still blocks
or refuses, including `ColliderInBody`, `ColliderResidencyUnverified`, budget and lifetime refusals.

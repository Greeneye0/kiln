# What a flying creature collides with

Read in the server 27410843 and the client 27410447 for `FlightTakeOff.Body` and `FlightReading.Contact`
(0.2.0-dev.33.28). "Read" means seen in the game's code; nothing on this page was measured in a running game unless it
says so. Addresses are the server's.

## The step

`rules/ResolveActorCollider` (0x96910) runs once per creature and server step, in the air as on the ground. The velocity
is applied before it. It

1. builds an upright shape from the template's `MovementColliderConfig` (0x3b110), centred over the feet and never turned;
2. sweeps that shape from the old to the new position (0x647820), in several passes: up to the first surface, then along it;
3. pushes a shape that is inside something out of it, by a fifth of the depth in each pass;
4. casts one ray down below the middle of the body (0x71030), from the step height above the feet to the step height below;
5. writes what it found to `MovementCollider.results`.

There is no limit of speed in it. A wall 1 m thick held at 90 m/s (measured in a lab).

### The shape

| | across | bottom above the feet | top above the feet |
|---|---|---|---|
| rule | `width` - 0.005 | the step height - 0.005, at least 0.095 | `height` - 0.01, or the bottom + 0.25 if that is more |

The step height is `maxStepHeightVoxels` against terrain and buildings and `maxStepHeightProps` against everything else, so
each pass casts twice, with two shapes. Taller than wide the shape is a capsule, otherwise a flat cylinder. The one against
props is 0.8 times as wide. Both are moved up by `MovementCollider`'s first float, which the step smooths.

The float after the height in the shape's descriptor is the step height the shape was built with. For a creature that stands
in soft ground it is `ServerSubmerge.submergeDepth` + 0.1 when that is more. `server_submerge` (0x91600) keeps the depth at 0
or more, and at 0 in the air. So it is at least 0.1 for both shapes, with the component or without it.

A third shape belongs to a jump (0x3b010): 0.6 m tall, its middle 0.6 m above the feet, as wide as the first one, and 0
where the other two have their step height. It is cast once, before the passes, while the actor's state has bit 1 and
neither bit 0 nor bit 38, so also in the first steps of a flight that begins out of a leap. As wide as a horse it is a flat cylinder.
When it hits, the step looks for a ledge there (0x6adc50). With one it lifts the body onto it, and writes the normal and
`hasSpheroidCollision` (0x976a1); without one it goes on as if the cast had found nothing. So Kiln leaves the cast as it is
and doesn't count its hits: `FlightReading.Contact` then has the game's normal, but no kind and no place.

The search takes the shape's offset and axis turned by the **end pose's rotation**, which the step always leaves at none.
That is what makes a turned capsule possible without a cast of Kiln's own.

### The ground ray

The ray's hit is `results.groundNormal`, `groundDistance` (the feet minus the ground: zero or less when they reached it),
`groundVoxelType` and `hasGroundCollision` (not set when the ground is a player). In the air the step only lifts a body
whose feet are below the ground, by at most what the step moved it down. The ray looks at the template's step height, so
over flat ground it holds a body whose shape begins higher up.

`attachmentEntityId` names a creature or prop under the feet only in some cases, not for every creature in the air.

## The velocity afterwards

The program `movement_collider_velocity_actor` (0x100a50) runs after the step and changes `Velocity`:

- **At the ground:** when `hasGroundCollision` is set and `groundDistance` is below 1.19e-7, the part of the velocity that
  goes into the ground is taken out (0xe8520). The normal is `DynamicLocomotion.floorNormal`, which
  `resolve_actor_collider` (0x90de0) has set in the same step from `results.groundNormal`, smoothed for a creature with a
  `SlopeAlignment`. On level ground the speed along it stays whole. On a slope another rule (0xe8a70) mixes in, and from 35
  degrees on it alone counts; it hasn't been read to the end.
- **At a surface of the sweep:** when `hasSpheroidCollision` is set, the part along `results.spheroidNormal` is taken out
  (0xe90a0). That normal is the way the shape was pushed back, not always the surface's own. The flag stays off for a graze
  that cost less than a tenth of the step's way (0x648e00).

Kiln orders a new velocity in the next step, so a creature that is still sent into a wall runs into it again.

## Kiln's body for a flight

`FlightBody` is one capsule in the creature's own space. Nothing is hooked before the first flight that has one or is read.
For a creature that Kiln follows and that has the state flag `Flying`:

- **before the step** it gets a copy of its config that is as large as the capsule, so the game makes a capsule and not a
  flat cylinder. The template is never written, and the ground ray keeps reading the template's step height;
- **in each cast** (`creature-flight/BodySweep`, server 0x647c44, client 0x9aee44: the same bytes) Kiln writes the
  capsule's end, axis and radius to the sweep's frame and the rotation to both poses, and hands on a copy of the shape's
  descriptor with the turned centre, which the sweep's hit filter reads.

Kiln first checks that the frame holds what the descriptor says. If it doesn't, nothing is written into that cast, and the log
says once which value differs. After 128 such casts in a row `creature_control.flight.body` goes off for the session. Sliding, pushing out and the cut of the velocity stay the game's.

**About which point it turns.** The engine turns a creature about its origin, between the feet, and has no other point. For
`FlightVelocity.Pivot` P Kiln adds `(R_before * P - R_after * P) / dt` to the velocity of the step in which it writes
`R_after`, with `dt` as the engine moves the body: the step's length, at most 0.05 s. The capsule needs nothing of its own for
that: at the end of the step it stands at the new origin with the new rotation, so it has turned about P too. On the way
there it begins at the old origin with the new rotation, because the sweep has one rotation for both poses. That is away
from its real place by the feet's swing of one step: with P 2 m up, 5 cm at 90 degrees a second and 21 cm at 360. When the body
can't be turned (no stage, or its write refused), nothing is added.

One capsule and not two: each further one costs one more cast in each pass. The landing check goes on using the template's
size, because that is what the creature stands with.

## What it hit

The sweep has its hits in a list on its frame, one entry of `queries/hit.stride` bytes each: the entity (0 for terrain and
buildings, 1 to 1023 for players), the way travelled with a flag, the surface normal, the point, and a voxel type with a
flag. Kiln reads the list at the place that already takes a creature's own riders out of it (`world/RiderContactSweep`),
after that. The nearest hit of a pass counts, and of the passes and the ground the one hit hardest.

| What the game says | `FlightContactKind` |
|---|---|
| no entity, voxel type 1 to 127 | `Terrain` |
| no entity, voxel type 128 to 255 | `Building` |
| entity 1 to 1023 | `Player` |
| an entity with an `Actor` component | `Creature` |
| another entity that exists | `Prop` |
| anything else | `Unknown` |

An object under the feet is usually `Unknown`: the ground ray names it only in some cases.

Whether there was a contact at all is the game's own answer, `hasSpheroidCollision` or the feet on the ground, never Kiln's.

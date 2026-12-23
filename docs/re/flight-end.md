# Where a flight ends, and what the creature does there

Read in the server 27410843 for `LandingStyle.Drop` (0.2.0-dev.33.28). "Read" means seen in the game's code; nothing on this
page was measured in a running game. Addresses are the server's.

## Leaving flight

The flying step (0x1d48b0) takes `StopFlyingEvent` in its flying states (2, 3 and 4) and nowhere else: a creature that staggers
in the air (7, 8) misses it. The event leads to state 6, "stops flying", which plays the creature's touchdown clip if it has one.
In the first later step without a running action state 6 becomes "not flying" (1) and the state flag `Flying` (39) goes away. No
part of it asks for ground, for a slope or for space. So the stop costs one step, and a clip or another action costs its length.

## The step after that

`actor_grounded` (0x7b870) sets `Grounded` when all of these hold:

- the ground ray hit, and the feet reached the ground (`groundDistance` at most 1.19e-7);
- the ground is less steep than `SlopeConfig.fallDamageAngle`, or it is of a sliding material (0x1c8ed0);
- the creature doesn't move away from the ground with 0.5 m/s or more;
- it neither swims nor dives.

Then the movement state is chosen (0x1c8370):

| | state |
|---|---|
| not grounded, in deep water | swims (9) or dives (10) |
| not grounded | falls (2) |
| grounded, at least as steep as `fallDamageAngle`, no sliding material | falls (2) |
| grounded, at least as steep as `slidingAngle` (on a sliding material `slidingMaterialMinAngle`) | slides (1), and `Grounded` stays set |
| grounded otherwise | stands or walks (0) |

A falling creature on a slope still slides along it: the falling step (0x1d6450) pushes it down the slope and brakes it by the
steepness. An exhausted creature slides from 45 degrees on, whatever its config says.

## The angles

| | `slidingAngle` | `fallDamageAngle` | `slidingMaterialMinAngle` |
|---|---|---|---|
| all 86 templates of the game that can fly, the vukah, the saber tooth | 80 | 85 | 30 |
| a player | 55 | 65 | 10 |

So a creature made after a vukah **stands** on ordinary ground of 50 degrees. `LandingStyle.Settle` is stricter than the game: it
refuses from 45 degrees on, because Kiln's check of the four corners and the space above says little on steeper ground.

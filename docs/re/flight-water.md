# Flying out of deep water

Read in the server 27410843 for `TakeOff` from the water (0.2.0-dev.33.28). "Read" means seen in the game's code; nothing on
this page was measured in a running game. Addresses are the server's.

## The step that takes off

The programs run in this order for each creature: `actor_water_locomotion` (0x1da430), `locomotion_state` (0x1e3000),
`locomotion_execution` (0x1dfd50), gravity, the velocity, `resolve_actor_collider` (0x96910).

`locomotion_execution` runs the step of the current movement state first: 9 (swims, 0x1d6af0) or 10 (dives, 0x1d3f60). After
that it always runs the flying step (0x1d48b0), whatever the movement state is. The flying step doesn't ask for water or for
ground. In its state "not flying" it takes

- `EnterFlyingStateEvent` straight to "flying" (`TakeOffStyle.Running`),
- `StartFlyingEvent` to the take-off, with the creature's clip, and then to "flying" (`TakeOffStyle.Lift`).

Both set the state flag `Flying` (39) in the same step, and the flying step writes `Velocity` after the swimming step did.
Kiln's velocity goes in there, so it wins from the first step on.

## Why the water lets go

| What holds a swimming creature | When it stops |
|---|---|
| the movement state 9 or 10 | in the next step: the choice of the state (0x1c8370) asks for `Flying` before `UnderWater` (44) and `FloatingOnWater` (43). It can't go back while `Flying` is set |
| the pull to the floating height (0x1c8b20, called by 0x96910) | with state 9. It still runs in the step that takes off, and there it takes back about 5 % of the distance to that height. It moves the body only, not its velocity |
| the speed of the swimming step | in the same step: the flying step overwrites it |
| gravity (0xa26e0) | off for a swimmer and for a flyer |

There is no other lift for creatures: `collider_physics_buoyancy` belongs to physics objects.

The flags `FloatingOnWater` and `UnderWater` stay set while a flying body is in deep water (0x1c9f10, 0x1c5cc0). When one of
them is newly set, the game zeroes the vertical speed and caps the rest, but before the flying step, which writes over it. A
flyer that goes under water uses up its breath like a diver.

A clip whose way is pure root motion makes the flying step leave before it writes a velocity, as everywhere in the air.

## The end in the water

When `Flying` goes away in deep water, the next choice of the state is 9 or 10 again. The game never raises `Grounded` there.
Kiln reads the movement state instead and calls the flight over (`Grounded`).

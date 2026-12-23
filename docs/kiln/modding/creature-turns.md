# A creature that turns

A creature that turns on the spot of a straight gait looks like it is on a rail. With clips of its turns it leans into
them: the graph mixes the straight gait with a turn to the left or the right by a number your mod sets. The same works for
hills. It all goes into `blocks/*.json`; no script and no change to the cooked graph is needed.

## The clips

Make each turn a clip of its own, beside the straight one: `canter`, `canter_left`, `canter_right`. Cut the clips that are
mixed to the same length with the same foot landing at the same share of it, or the feet slide. The cook warns where the
lengths differ.

## The graph

A value of a blend's `clips` may be a blend again, with its own `input` ([animations.md](animations.md#a-blend-inside-a-blend)).
So the run below reads three numbers: `turn` first, then `slope`, then the speed over the ground.

```json
{
  "format": 1,
  "animations": {
    "elk-moves": {
      "clips": "models/elk-clips.glb",
      "skeleton": "elk",
      "retarget": {},
      "idle": "idle",
      "walk": { "blendIn": 0.3, "blend": { "input": "moveDirection", "clips": {
          "-180": "walk_back",
          "0": { "blend": { "input": "turn", "circular": false, "smoothing": -1,
                 "clips": { "-1": "walk_left", "0": "walk", "1": "walk_right" } } },
          "180": "walk_back" } } },
      "run": { "blendIn": 0.3, "blend": { "input": "turn", "circular": false, "smoothing": -1, "clips": {
          "-1": { "blend": { "input": "groundSpeed", "circular": false, "clips": { "5": "canter_slow_left", "9": "canter_fast_left" } } },
          "0": { "blend": { "input": "slope", "circular": false, "smoothing": -1, "clips": {
                 "-1": "canter_down",
                 "0": { "blend": { "input": "groundSpeed", "circular": false, "clips": { "5": "canter_slow", "9": "canter_fast" } } },
                 "1": "canter_up" } } },
          "1": { "blend": { "input": "groundSpeed", "circular": false, "clips": { "5": "canter_slow_right", "9": "canter_fast_right" } } } } } }
    }
  },
  "bodies": {
    "elk-body": { "model": "models/elk.glb", "size": { "radius": 0.6, "height": 1.8 } }
  }
}
```

- `turn` and `slope` are your own numbers: any name the engine doesn't know. A graph has room for **four** of them, counted
  over all its states. `moveDirection` and `groundSpeed` are filled by the game for every creature that moves.
- `"circular": false` is for a number with ends. `"smoothing": -1` turns the engine's smoothing off: use it when your code
  already changes the number in small steps.
- `-1` and `1` are what your clips make them. If the creature leans the wrong way, swap the two clips.
- Every blend costs room for poses; the cook counts them and says when a graph comes near what the game has room for
  ([animations.md](animations.md#graph)).

## The numbers

Your mod's server code holds each number while the creature lives: `ActorAnimations.GraphInputId("turn")`,
`HoldGraphInput`, `SetGraphInput`. [A creature's numbers from C#](animations.md#a-creatures-numbers-from-c) has a whole
class that sets `turn` from how fast the creature changes its heading. `slope` goes the same way, from how much the ground
rises over the last metre.

## Going from one gait into the next

A state begins at the first picture of its clip. Give the gaits `"sync": true` and each begins as far through its clip as
the one before it was, so the legs keep going ([animations.md](animations.md#a-state-that-begins-in-the-stride)). The fade
takes `blendIn` seconds and goes by `blendCurve` ([the curve of a fade](animations.md#the-curve-of-a-fade)).

## Cooking it

`kiln cook` in the mod's folder. For the whole way from Blender to the package: [make-a-creature.md](make-a-creature.md).

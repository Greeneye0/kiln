# Make a creature, from the Blender export to the package

Two glTF files, one `blocks/*.json` and one command make a creature of your own. Nothing of the game ships with it:
`kiln cook` makes the game's files from yours, on your computer and on each player's.

## 1. Export from Blender

Export glTF 2.0 (`.glb`) with Blender's defaults (+Y up).

| File | What is in it |
|---|---|
| `models/elk.glb` | the skinned mesh and its armature, in the rest pose. Metres, facing +Z in the file (Blender's front view) |
| `models/elk-clips.glb` | the same armature, one animation for each action, named as you will name it in the blocks |

- Make loops end on the pose they start on, and keep them in place: the game moves the body.
- Joints are matched by name between the two files. Clips of another rig can be [retargeted](npc-blocks.md#animation).
- Weights, joint and material limits: [models.md](models.md#skinned-models).

## 2. Say what it is

`blocks/elk.json`:

```json
{
  "format": 1,
  "animations": {
    "elk-moves": {
      "clips": "models/elk-clips.glb",
      "skeleton": "elk",
      "retarget": {},
      "idle": "idle",
      "walk": "walk",
      "run": "run",
      "dead": "die",
      "states": { "bellow": { "clip": "bellow", "events": [ { "at": 0.4, "noise": 12 } ] } }
    }
  },
  "bodies": {
    "elk-body": { "model": "models/elk.glb", "size": { "radius": 0.6, "height": 1.8 } }
  },
  "creatures": {
    "elk": { "name": "Elk", "body": "elk-body", "animation": "elk-moves", "ai": { "like": "vukah" } }
  }
}
```

`skeleton` and `retarget` put the clips on the body's skeleton, the one the model is bound to: the game poses a model only by
the skeleton its animation names. Clips in a file of their own need both, also when the armature is the very same (joints
pair by name).

A clip's `events` belong to the clip: say them where one state plays it, and every other state, blend and layer that plays
the same clip has them too (once and as a loop are two clips).

The fields are in [npc-blocks.md](npc-blocks.md); a creature that leans into its turns and takes hills is
[creature-turns.md](creature-turns.md).

### Feet on the ground

With `feet` in the animation, the game's foot solver stands the creature's feet on the ground that is there. An elk has
four legs, each from its top joint down to the hoof, and rests them while it bellows:

```json
{
  "feet": {
    "legs": [ ["arm_L", "forearm_L", "frontshank_L", "fronthoof_L"], ["arm_R", "forearm_R", "frontshank_R", "fronthoof_R"],
              ["thigh_L", "shin_L", "hindshank_L", "hindhoof_L"], ["thigh_R", "shin_R", "hindshank_R", "hindhoof_R"] ],
    "off": ["bellow"]
  }
}
```

`feet` goes into `"elk-moves"`, beside `states`. Each leg bone's -x axis has to aim at the next joint, which is not how
Blender lays a bone by itself: read [Foot solvers](animations.md#foot-solvers) before you rig the legs. It needs
`"kiln": ">=0.2.0-dev.33.28"` under `dependencies` in `kiln.mod.json`.

## 3. Sounds and footfalls

Sounds are blocks too ([sounds.md](sounds.md#sound-blocks)): name your audio files in a `sounds` section and `kiln cook`
writes their steps. A clip event plays one by its GUID, `{ "at": 0.4, "sound": "<guid>" }`; `cooked/audio.json` lists
every GUID by name after a cook. A sound keeps its GUID as long as the mod's id and the sound's name stay the same.

Events in the blocks go on a clip that one state plays, as `bellow` above. Footfalls belong to the clips of a gait, which
a blend names, and are written as a `clips` step of `assets/cook.json` ([animations.md](animations.md#clips)). Such a step
replaces the blocks' own clips step for that file and runs before the blocks' steps, so it needs the skeleton's step
ahead of it and lists every clip the graph plays, by the names the cook gives them (`<skeleton>.<animation>`, with
`.once` behind a clip that does not loop):

```json
{
  "format": 1,
  "tool": "animcook",
  "out": "cooked",
  "steps": [
    { "op": "skeleton", "name": "elk", "gltf": "../models/elk.glb" },
    { "op": "clips", "skeleton": "elk", "gltf": "../models/elk-clips.glb", "clips": {
        "elk.idle": { "animation": "idle", "loop": true },
        "elk.walk": { "animation": "walk", "loop": true, "events": [ { "at": 0.1, "foot": "left" }, { "at": 0.6, "foot": "right" } ] },
        "elk.run": { "animation": "run", "loop": true },
        "elk.die.once": { "animation": "die", "loop": false },
        "elk.bellow.once": { "animation": "bellow", "loop": false, "events": [ { "at": 0.4, "noise": 12 } ] } } }
  ]
}
```

## 4. Cook

In the mod's folder:

```
kiln cook
```

It does, in this order: the steps of your sound blocks; every recipe (skeleton, clips with their events, graphs, models,
sounds); then the looks the blocks name. If your blocks have a body or an animation and no recipe cooks it, the cook
writes `assets/cook.json` for you. Keep that file and ship it with the mod: a player's cook does not write one. Work in a
project folder of your own, not in the game's `kiln/mods`, where the cook leaves a mod's own files as they are. `kiln cook --check` says what is out of date and writes
nothing. Shaders you wrote are built with the mod, not here ([shaders.md](shaders.md)).

The cook reads your installed game. Several looks of one mesh (a model step for each, with other materials) are stored
as one mesh ([models.md](models.md#what-a-cook-writes)). The reports in `assets/cooked` name files of your mod, never a
folder of your computer.

## 5. Check and package

```
kiln lint
kiln build
kiln pack
```

`kiln pack` leaves `assets/cooked` out: each player's game cooks its own ([cooking.md](cooking.md)). A creature with a
model of its own needs the mod on every player's game; the build works that out from the blocks.

Many of your creatures close together? Each takes a share of the game's fixed memory for animated bodies, by the size of its
graph and skeleton. With a graph of your own Kiln adds room when that is full; `AnimatedBodies.Kinds` says what one of them costs
([Room for animated bodies](animations.md#room-for-animated-bodies-since-10), since 1.0).

## When a piece is missing

| The cook says | What to do |
|---|---|
| `... is not a file of the mod: nothing of it is cooked` | a `clips` or `model` path in the blocks is wrong, or the file is not there |
| `no recipe here runs the animation cook` | your `assets/cook.json` runs other tools only: set `"tool": "animcook"` in it and give its other steps a `"tool"` each |
| `clip ... is cooked twice with different events` | two places that play the same clip have different `events`. Events belong to the clip: say them at one place and every place that plays it has them, or export the action twice |
| `feet: the bone ... does not lie along ...'s x axis` | turn that joint so that its -x axis aims at the next one ([Foot solvers](animations.md#foot-solvers)) |
| `feet ... has a scale of its own` | apply the scale: in Blender, the armature in Object Mode, Object > Apply > Scale |
| `feet: on a leg, but in neither "legs" nor "along"` | name each joint it lists in `along`, with the leg's joint it goes with |
| `the cook reads your installed game; none found` | pass `--game <folder>` or set `KILN_GAME` |

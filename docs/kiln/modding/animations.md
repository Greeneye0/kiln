# Animations: clips, skeletons and state machines from glTF

## Folder and package installs

Animation blocks and included clip, skeleton and state-machine assets retain their mod-relative paths in `.kiln` packages. Kiln resolves native file reads against its read-only content cache rather than the package filename.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

A mod can bring its own animation, authored in any tool that exports glTF 2.0:
- **clips**, new or replacing one of the game's;
- a **skeleton** made from the glTF armature;
- a **state-machine graph** that plays them: states, blend spaces, additive layers, and chains that move on by themselves;
- root motion, and events on the clip's timeline (sound, effect, footstep, noise).

The recipe `assets/cook.json` turns the glTF into the game's formats with `tools/animcook`, on the modder's or player's
machine, and kiln.assets serves the result to the game at boot. `kiln cook` runs it. The formats and the engine's side are
in `docs/re/npc-internals.md`.

Status:
- **Proven on a server:** glTF in, cooked, read back, played by the dedicated server's animation engine
  (`mods/tests/animcook-test`, 29 checks): clips on their authored curves, blend spaces, nesting past the 34-transition limit,
  layers with bone masks, chains, a mod's own float inputs.
- **Proven offline:** the codec rebuilds all 5,461 of the game's clips byte for byte. Our encoder, run on every frame of each of
  them at the default tolerance, stays within 0.12 degrees and 1.2 mm on 99% of clips (worst position 13.6 mm, on one clip of 155
  joints), and its files are about 7% larger than the game's. A creature authored in Blender and exported by its glTF exporter,
  cooked and decoded again, matches Blender's own evaluation within 0.6 mm (`tools/animcook/tests/run_blender_check.py`).
- **Proven in a client:** a mod's own skinned held model with its own skeleton, clip and graph, drawn in a real client
  on 2026-11-11: Kiln Equipment's Sunspire, a skinned model on a 2-joint skeleton with a looping clip and a
  one-state graph, in a copy of `Visuals_Staff_01_Magic_Basic01`. A dedicated server does not run the graph of a held
  model; what it needs of such a model is in [models.md](models.md#on-a-dedicated-server).
- **States added to the player's graph:** proven on a dedicated server, not yet seen in a client: see
  [Player states](#player-states-states-of-your-own-in-the-players-graph).
- **Not proven:** a creature's body drawn in the client, a body actually moved by root motion. See [Manual checks](#manual-checks).

## A recipe

```json
{
  "format": 1,
  "tool": "animcook",
  "steps": [
    { "op": "skeleton", "name": "golem", "gltf": "src/golem.glb" },
    { "op": "clips", "skeleton": "golem", "gltf": "src/golem.glb", "clips": {
        "idle":   { "animation": "Idle", "loop": true },
        "walk_f": { "animation": "WalkF", "loop": true },
        "walk_b": { "animation": "WalkB", "loop": true },
        "slam":   { "animation": "Slam", "events": [ { "at": 0.1, "foot": "left" }, { "at": 0.5, "noise": 8 } ] },
        "step":   { "animation": "Step", "rootMotion": true },
        "flinch": { "animation": "Flinch" },
        "ref":    { "animation": "Ref" } } },
    { "op": "graph", "name": "golem", "skeleton": "golem",
      "slots": { "HandR": "hand_r" },
      "states": {
        "idle": { "engine": "Idle", "clip": "idle" },
        "walk": { "engine": "Walk", "blend": { "input": "moveDirection", "clips": { "-180": "walk_b", "0": "walk_f" } } },
        "slam": { "clip": "slam", "loop": false, "then": "slam_end" },
        "slam_end": { "clip": "idle" } },
      "layers": [
        { "name": "flinch", "overlay": "hit", "clip": "flinch", "reference": "ref", "bones": [ "arm_r", "hand_r" ] } ] }
  ]
}
```

IDs are derived from the mod's id and the names you give, so a recipe has no GUIDs. `mod` in the recipe overrides the id
found in the nearest `kiln.mod.json`.

### `skeleton`

| Key | Meaning |
|---|---|
| `name` | the name steps refer to |
| `gltf` | the file |
| `skin`, `root` | which skin or root node, when the file has several |

Joints are ordered parents first. A node above the root (Blender's armature object) is baked into the root; several roots
get a synthetic root. Space is converted from glTF to the game's left-handed one by mirroring X. The limit is 255 joints.

### `clips`

`skeleton` is a name from a `skeleton` step, or `"@input"` for one of the game's skeletons (see `inputs` in
[cook.json](schemas/cook.md)). `gltf` is needed unless every clip of the step has `from`. Per clip:

| Key | Meaning |
|---|---|
| `animation` | the glTF animation's name; defaults to the clip's key. Not with `from` |
| `loop` | plays as a loop; a warning when its last frame differs from its first by more than 2 degrees or 2 cm |
| `rootMotion` | `true`, or `{ "joint", "axes", "rotation" }`: the motion is taken out of the joint and written as the clip's root motion |
| `events` | `{ "at": seconds, ... }` with `sound`, `vfx`, `foot`, `noise` or `ground` |
| `tolerance` | `{ "rotation", "position", "scale" }`: how far the keys may stray |
| `guid`, `mode` | `"guid": "@input"` replaces one of the game's clips |

All of glTF's interpolations are read (LINEAR, STEP, CUBICSPLINE) and sampled at 60 frames a second. An animation that moves a
node outside the skeleton is an error; a joint the animation doesn't touch holds its rest pose.

#### Events by the ground

`{ "at": 0.2, "ground": "FlyTouchDown", "slot": "Pelvis" }` writes the game's own notify for a sound and an effect chosen
by the ground (since 0.2.0-dev.33.28): the game looks down from the slot, along the body's own down (on a body that is
tilted, its belly's side), and plays its own sound and effect of that kind for what it finds there, water included. Each
player's own game does it, for any creature, a mod's own skeleton as well. The kinds are the game's: `NPCWalk`, `FlyLiftOff`, `FlyTouchDown`, `FlyHoverFlap`,
`FlyCrashDown` and the player's `PlayerWalk`, `PlayerRun`, `PlayerSprint`, `PlayerJump`, `PlayerJumpLandSoft`,
`PlayerJumpLandHard`, `PlayerFallDamage`, `PlayerSlide`, `PlayerLadder`, `PlayerDodgerollStart`, `PlayerDodgerollEnd`.
`rayOffsetY` (default 0.5) is how far above the slot it starts to look and `rayLength` (default 1.5) how far down.

**Name a slot that the creature's `slots` set** ([`graph`](#graph), or the body in a block), to a joint below the root,
such as the foot that lands: `"FootL"`. From a slot that is not set the game plays nothing and says nothing. That is also
the default, `Root`, on most rigs. The cook warns about it when the graph has `slots`. Nothing is played either when the
game has no sound or effect of that kind for the ground it finds. Read in the game's code, not yet tried in the game.

You choose the kind, the game chooses what it sounds and looks like on each ground. For a sound or an effect of your own
by the ground, ask [`Queries.GroundHeight`](../services/queries.md#ground-height-and-shape-casts-since-020-dev3328) in
your code.

#### Clips reworked from other clips: `from`

A clip can be made from another clip at cook time instead of from glTF: one of the game's clips, or a clip an earlier entry or
step of the recipe made. The result is game data when the source is the game's, so it is made on the machine that cooks, from
the installed game, and stays in `cooked/` like every cooked file: nothing of the game ships with the mod.

```json
{ "op": "clips", "skeleton": "@player_skeleton",
  "clips": { "cinder_guard": { "from": "@block_idle", "mirror": true, "speed": 0.8, "trim": [0.1, 1.4] } } }
```

`@block_idle` is an input of type `keen::JointAnimation`, `@player_skeleton` one of type `keen::ModelHierarchyResource`
([cook.json](schemas/cook.md)). A step whose clips all have `from` needs no `gltf`. A clip has `from` or `animation`, not both.

| Key | Meaning |
|---|---|
| `from` | `"@input"` (a game clip) or the key of a clip made earlier in the recipe; it must be a clip of the step's skeleton |
| `trim` | `[start, end]`, seconds of the source: keeps that span |
| `reverse` | `true`: plays it backwards |
| `speed` | above 0: the length is divided by it (2 is twice as fast), sampled again at 60 frames a second |
| `mirror` | `true`, or `{ "pairs": { "j12": "j40" }, "axis": "x", "tolerance": 0.005 }`: swaps left and right |
| `blend` | `{ "with": clip, "weight": w }` or `{ "with": clip, "bones": [joints] \| { joint: weight }, "children": true }` |
| `offset` | `{ joint: { "rotate": [x, y, z], "translate": [x, y, z] } }`: degrees and metres on top of every frame |

**The order is fixed**, whatever the order of the keys: `trim`, `reverse`, `speed`, `mirror`, `blend`, `offset`. So `trim` is
always in seconds of the source, `blend.with` is mixed into the mirrored clip (it is not mirrored itself), and an offset comes
last. To change the order, make one clip from another: `"b": { "from": "a", ... }`.

- **trim** keeps `[start, end]`; the result lasts `end - start` (rounded to whole frames) and its first and last poses are the
  source's at `start` and `end`. A span outside the clip is an error.
- **reverse**: frame k is the source's frame n - k.
- **speed** reads the source between its frames with the game's own sampler, so speed 0.5 is not a stretched copy of 30 samples
  a second. Speed 2 keeps every other frame's worth of motion: a joint that snaps within one frame (some hand and IK joints of the
  player's clips turn 120 to 173 degrees in a frame) cannot keep its snap.
- **mirror** swaps left and right, see below.
- **blend** mixes another clip in, stretched to this clip's length (a warning says so when the lengths differ). By `weight` every
  joint is interpolated (slerp for rotations, lerp for positions and scales): 0 is this clip, 1 the other. By `bones` each named
  joint comes from the other clip (a list: weight 1) or is mixed by its weight, every other joint stays. `bones` means exactly the
  named joints, as a graph layer's `bones` does; `"children": true` gives a named joint's weight to its children too (a child named
  itself keeps its own). Upper body of one clip and legs of another: `"bones": ["j10"], "children": true`.
- **offset** turns and moves named joints on top of every frame, in the joint's parent space and in glTF's axes (as Blender shows
  the parent; the game's space mirrors x). `rotate` is x, then y, then z, in degrees. Other joints keep their values exactly.

Joints are named `j<index>` on a game skeleton and by their names on a skeleton of the recipe, as everywhere in animcook.

`loop`, `tolerance`, `guid` and `mode` work on a `from` clip as on any clip: `"guid": "@input"` replaces that game clip. `loop`
defaults to the source's, except after a `trim` (the seam rarely matches; the usual warning tells). `events` given on a `from`
clip replace the source's events (a warning says how many). `rootMotion: false` drops the source's root motion. `rootMotion: true`
(or `{ ... }`) takes root motion out of the pose and works only when the source has none: a source with root motion is refused,
because its motion is already out of the pose and follows the operations by itself.

**Siblings.** A game clip can carry root motion (`RootMotionAnimation` and `LveAnimation`) and events (`AnimationSequenceContainer`
with its `SequenceResource`s: foot plants, sounds, effects, foley, noise) under its GUID. They follow each operation or are dropped
with a warning in the cook report that names the clip:

| Operation | Root motion | Events |
|---|---|---|
| `trim` | cut to the span, started again at the new first frame (placed where the source's path starts) | inside the span: moved to the new time; outside: dropped, with a warning |
| `reverse` | the path walked backwards | times reversed (an event with a duration keeps covering the same motion) |
| `speed` | the same path over the new length | times and durations divided by the speed |
| `mirror` | reflected across the plane (sideways motion and turns change side) | left and right foot plants swap; slots with a left and a right (`FootL`/`FootR`, `HandL`/`HandR`, `KneeL`/`KneeR`, `HandPalmL`/`HandPalmR`, `FootRL`/`FootRR`) swap; a world offset is reflected; a slot with no other side (`ArmL`) and a local offset stay, with a warning |
| `blend` | mixed with the other clip's by the weight of the skeleton's root joint (by `weight`: that weight; by `bones`: the root's weight, 0 when it is not named); a clip without root motion counts as standing still; the other clip's root motion is dropped with a warning when the root takes none of it | the source's stay; the other clip's are dropped, with a warning |
| `offset` | unchanged | unchanged |

The `LveAnimation` is written again from the resulting path, as for an authored clip. An event of a type the cook's reflection
cannot write is dropped with a warning (with the installed game's reflection, every event type of the game's clips is known).
When a reworked clip replaces a game clip (`"guid": "@input"`) and has no root motion or no events where the game's clip has them,
the game's are replaced by a still path or an empty event list, with a warning: otherwise the old ones would play with the new clip.

**Mirror pairing.** A game skeleton's joints have no names, so left and right are found from the rest pose, on a skeleton of the
recipe the same way (names such as `_l` and `_r` are not read). The plane of symmetry goes through the model origin, normal to
`axis` (default `x`, the side axis of the game's space and of glTF). Parents first, each joint looks among the children of its
parent's mirror for a joint at the mirror image of its rest position, within `tolerance` metres (default 0.3 % of the skeleton's
size, at least 1 mm: 5.5 mm on the player). A joint at its own mirror image is a centre joint. Where several joints sit at the
same place (eye and jaw helpers), the one whose rest frame mirrors the way its parent's does wins; if two fit within 5 degrees of
each other the pairing is ambiguous and the cook refuses it: name the partner in `mirror.pairs`. `pairs` overrides the pairing for
the joints it names; a pair whose parents are not a pair is refused. A joint with no partner is unplaced: under a centre joint it
is mirrored in place, under a paired joint it keeps its own local values and follows its parent. The cook report lists the pairs,
the number of centre joints and the unplaced joints.

Mirroring a pose is more than a swap: each joint takes its partner's turn away from the rest pose, reflected across the plane, on
its own rest frame (`R'k = refl(Rj Rj0^-1) Rk0`), and its partner's translation reflected plus the difference of their rest
positions. So the left and right side may have rest frames that are not mirror images of each other (on the player, 39 of
the 41 pairs are turned 180 degrees against each other's mirror image), and mirroring twice gives the clip back.

On the player's skeleton (102 joints) the pairing finds 41 pairs and 17 centre joints and is not ambiguous; `j66`, `j67` and
`j96` (children of `j44`, `j43` and `j70` with no joint at their mirror image) are unplaced and follow their parent.

**Limits.** The source must be a clip of the step's skeleton, or of the one `fromSkeleton` names (a `with` of another skeleton
is an error, by the clips' hierarchy hash). A mirror of a skeleton that is not symmetric about a plane through its origin finds few
pairs: see the report. Scale tracks are swapped between a pair, not reflected. A reworked clip is sampled at 60 frames a second
and encoded again, so it carries the encoder's error once more (below).

#### A clip of another skeleton: `fromSkeleton` (since 0.2.0-dev.33.42)

`from` also takes a clip that was made for another skeleton, a game creature's walk for a creature that has none. Name that
skeleton, and the cook moves the clip onto the step's skeleton as [retargeting](#retargeting) does with a glTF file.

| Key | Meaning |
|---|---|
| `fromSkeleton` | the skeleton `from` was made for: `"@input"` (`keen::ModelHierarchyResource`) or an earlier skeleton step. The other operations run on it, then the clip moves over |
| `retarget` | `true` or `{ "map", "byName", "translate", "scale" }`, as for a file. Without it, the defaults |

Between two game skeletons the joints pair by the names the game stored for them, which no export shows (`j<index>` names
say nothing across two skeletons); `map` entries come first, and `"byName": false` leaves only the `map`. Root motion is
scaled with the rigs, events follow, and `offset` and `mirror` name joints of the source skeleton. The report's `retarget`
section says how many joints paired and which of the target's kept their rest pose. Read the warnings and look at the
result: two bodies of another shape share a walk only roughly.

**Example: a walk for the Wyspwyvern.** The Wyspwyvern (`Enemy_Boss_GiantLizard`) and its skeleton twin
(`Enemy_Boss_SkeletonGiantLizard`) have no walk: their graphs hold an idle, turns and attacks. The heavy drake
(`Enemy_LizardpeopleDrak05_Heavy`) walks on two legs that the wyvern's skeleton knows. This recipe ships no game data:
the player's machine makes the clips from its own game.

```json
{ "format": 1, "tool": "animcook",
  "inputs": {
    "wyvern":     { "type": "keen::ModelHierarchyResource", "guid": "5b1b513b-aa4f-4be7-ad3b-c7eb2a92edb0" },
    "twin":       { "type": "keen::ModelHierarchyResource", "guid": "1308ebc6-a4d9-4115-b6b3-0f974bfc5306" },
    "drake":      { "type": "keen::ModelHierarchyResource", "guid": "e1e7d316-e730-44e3-9ba0-7dc5fe3928f7" },
    "drake_walk": { "type": "keen::JointAnimation", "guid": "3849adfb-470d-4362-a05c-b7465dbe037d" } },
  "steps": [
    { "op": "clips", "skeleton": "@wyvern", "clips": { "wyvern_walk": { "from": "@drake_walk", "fromSkeleton": "@drake", "loop": true } } },
    { "op": "clips", "skeleton": "@twin",   "clips": { "twin_walk":   { "from": "@drake_walk", "fromSkeleton": "@drake", "loop": true } } } ] }
```

Cooked from server 27410843's data: 74 of the wyvern's 138 joints pair (the legs, the body and part of the upper body),
the walk is 1.7 times the drake's and 1.67 s long, the body stays at its height, both legs stride about 4.4 m, and the
drake's two foot plants come along. At their lowest the toes go up to 0.7 m into level ground (the wyvern is 11.5 m tall),
and the other 64 joints keep their rest pose: the tail does not sway. Nobody has seen it in the game yet. The Young Dragon
shares more joints with the wyvern, but its "walk" is a flight: its feet never touch the ground.

The clip alone does not make the creature walk:

- **Its graph needs a Walk state** (and a Run state, the same clip faster, if it should run), in each of the two graphs
  (`db95b006-5da5-4b67-9828-c1780ff09a14`, `f7167426-cc59-4d55-adbc-2a8409249aad`). A `graph` step with
  `from` and `add` [copies a game graph with states of your own](#one-of-the-games-graphs-with-states-of-your-own), but
  each gets an id of its own, and the game asks for its walk by the id of Walk; neither graph has a layer an overlay could
  use either. A graph of the mod's own can stand in if it declares every state of the game's under its number
  (`"id": "0x..."`, the ids are in the [catalog](catalogs.md)), which is 25 states for the wyvern, and be given to the
  creature with a [resource patch](resource-patches.md) that sets
  `AnimationGraphResourceComponent2.animationGraph` on its template (`68896cf6-c23c-4cf0-ba8f-886c60fbf9ae`, twin
  `67a47b1c-d594-427d-80c7-7369d2dbbf3b`). Server and players need the same graph. Not tried.
- **It must move.** Its template lacks the `Move` feature, so its AI never walks it: enable it
  (`Creatures.Of(e).Features.Enable(EnemyFeatures.Move)`) or drive the body with
  [`CreatureControl`](controlled-creatures.md). Without a walk state it slides in its idle pose.

**Proven offline** (`tools/animcook/tests/test_clipops.py`, no game): on the sample golem and on an asymmetric rig of the test
(right arm's rest frames turned 90 degrees about the bone, a finger only on the left, a prop only on the right), through the
encoder: mirror twice is the source within 0.3 degrees and 1 mm; mirror once puts the left arm's model-space motion on the right
arm; reverse twice is the source, reverse once has frame k equal to the source's n - k; speed 2 and 0.5 halve and double the
length and match the source at 2t and t/2; trim keeps the span; a blend by mask takes each joint from the clip it names, by weight
0, 0.25, 0.5 and 1 it is the source, a quarter, half and all the way to the other clip in model space; an offset turns its joint by
the angle given and leaves every other joint's values alone; root motion and events through each operation as in the table; the
refusals (unknown `from`, `from` with `animation`, a `with` of another skeleton, a trim outside the clip, speed 0, an unknown joint,
an ambiguous mirror). Each test was checked to fail with its operation broken. `fromSkeleton` is checked on two skeletons
that know the same joints by name hash in another order, one twice the size and with a joint more: every paired joint follows
the source within 1 degree and 1 cm, the extra one rests, and root motion doubles.

**Proven on the game's clips** (`tools/animcook/tests/game_clipops_check.py`, reads the installed game, writes only its report):
41 of the 1,216 clips of the player's skeleton, among them the block idle `263941ec-3361-42b0-96e2-35a29f22224b`, 16 with root
motion and 25 with events, each operation through the encoder and compared with the game's own clip in model space. Worst (median):

| Round trip | Rotation | Position | Root motion | Events |
|---|---|---|---|---|
| mirror twice | 0.47 (0.28) degrees | 6.0 (2.4) mm | exact | all back, same times |
| reverse twice | 0.47 (0.30) degrees | 5.8 (2.4) mm | exact | all back, same times |
| trim of the whole span | 0.35 (0.21) degrees | 4.5 (1.8) mm | exact | all back |
| speed 2 alone, against the game's clip at 2t | 0.31 (0.20) degrees | 3.5 (1.7) mm | exact | all kept |
| speed 0.5 alone, against the game's clip at t/2 | 0.34 (0.22) degrees | 5.5 (1.7) mm | exact | all kept |
| speed 2 then 0.5 | 178 (4.4) degrees | 504 (14) mm | 0.29 m | all back |

A trim of the whole span is the encoder's own error (one pass); the others add a second pass or a resampling. Speed 2
then 0.5 loses what 30 samples a second cannot hold: the worst clips have joints that snap 120 to 173 degrees within one frame.

**Not proven:** anything drawn or felt in the client: a mirrored block or a slowed idle on the player, root motion of a reworked
clip moving the body, a mirrored clip's foot plants landing on the right foot. The LveAnimation's exact use by the engine was
never read (as for authored clips).

The step's `retarget` plays a file authored on another rig on `skeleton`: see [Retargeting](#retargeting).

### Retargeting

Without `retarget`, a clips file must carry the skeleton's own joints and rest pose (for a game skeleton, joints `j<index>` from a `kfc.py` export).
With it, the file may be any rig: an animation pack, another tool's skeleton, a creature of other proportions.

```json
{ "op": "clips", "skeleton": "@vukah", "gltf": "src/anim-pack.glb",
  "retarget": { "map": { "mixamorig:Hips": "j1", "mixamorig:Spine": "j2", "mixamorig:Head": "j17" } },
  "clips": { "idle": { "animation": "Idle", "loop": true } } }
```

`@vukah` is an input of the recipe of type `keen::ModelHierarchyResource` ([cook.json](schemas/cook.md)); a skeleton step's name works the same.

| Key | Meaning |
|---|---|
| `map` | The file's joint -> the skeleton's joint (`j<index>` on a game skeleton). Joints of the same name pair by themselves |
| `byName` | `false`: only `map` pairs |
| `skin`, `root` | Which armature of the file is the source rig, as in a `skeleton` step |
| `reference` | `{ "animation", "at" }`: a frame of the file that shows the skeleton's rest posture, when the file's rest pose doesn't (an A-pose rig for a T-pose skeleton) |
| `translate` | The file's joints whose movement carries over, or `"all"`. Default: the topmost paired joints, and the hips below a root bone on the ground |
| `scale` | How far translations go; default `"auto"`, the rigs' hip heights (or whole heights) |

How it works: each paired joint turns in model space as its source joint turns away from the reference pose, so rest orientations and bone lengths
may differ freely. Joints of the skeleton with no pair keep their rest pose on their parent. Positions come from the skeleton's own bones, except on the
`translate` joints, whose travel is scaled. Both rigs must face +Z with y up, as glTF files do. The report's `retarget` section lists what paired and what
didn't.

`retarget: {}` enables pairing by name with the defaults; `false` disables retargeting. Invalid parent chains, zero joint scales and non-finite
transforms are refused. If both rigs have zero usable height, automatic translation scaling uses 1; an explicit positive, finite `scale` overrides it.

Not done here: foot or hand IK after the transfer (feet may slide when legs differ in length), and mirroring left onto right.

Proven offline: `tools/animcook/tests/test_retarget.py` plays the sample's animations on rigs with other names, rest frames turned up to 120 degrees, 1.5
times the size and joints left out or added, and every joint lands where it must within 0.01 mm. `tools/animcook/tests/game_retarget_check.py` takes 55
of the game's clips on 5 skeletons (4 to 112 joints), re-expresses each on a rig of other names, turned rest frames and 1.3 times the size, and
retargets it back through the encoder: with `"translate": "all"` it is the game's clip again within 0.32 degrees and 13 mm, the encoder's own tolerance.
With the default, rotations still match; joints the game moves by translation (props, IK helpers) stay at their rest offset, as designed.

Proven on a dedicated server: `mods/tests/retarget-test` (assets from its `build-assets.py`, no game data) gives a creature a body and clips retargeted
from a rig of other joint names and 1.3 times its size. Its graph runs, it stands in Idle, and its slam attack raises the engine's right hand to 2.09 m,
against 2.11 m for the motion as authored on the body's own rig (the bigger rig's bones would give 2.44 m): 5 PASS. Not seen drawn in the client.

### `graph`

A state's source is one of `clip` or `blend`; a state's id comes from `engine` (a name the engine knows, below), `id`, or
its name.

To keep one of the game's graphs and add states to it, use `from` and `add` instead of `states`:
[One of the game's graphs with states of your own](#one-of-the-games-graphs-with-states-of-your-own).

| Key | Meaning |
|---|---|
| `engine` | this state is what the engine asks for: `Idle`, `Walk`, `Run`, `Sprint`, `IdleCombat`, `Fall`, `IdleSneak`, `Sneak`, `Dead`, `Stun` |
| `clip` | a clip's key |
| `blend` | `{ "input", "clips": { "value": clip }, "circular", "smoothing" }`: a blend space on a float input. A value may be [a blend again](#a-blend-inside-a-blend) |
| `then` | moves on to that state when its clip ends |
| `loop`, `speed`, `blendIn`, `restart` | playback and how it is entered |
| `blendCurve` | how the fade into this state goes over `blendIn`: [a curve of the engine](#the-curve-of-a-fade), `Linear` without it |
| `timed` | `true`: the server's clock says where in its clip it is, so it can begin [at the same moment as a player's pose](../services/playeranim.md#two-bodies-from-one-moment). For a state that a sequence declared with `ActorAnimations.DefineTimedSequence` plays. Since 0.2.0-dev.33.28 |

A float input is an engine name (`moveDirection`, `leanYaw`, `lookPitch`, `groundSpeed`, ...), a name of your own, another mod's
(`other-mod:turn`) or a literal `0x...` id. Your own numbers are set [from C#](#a-creatures-numbers-from-c), or by a
sequence's `SetAnimationFloatInputEvent` (with a `duration`, on a body with Locomotion).

`circular` (default `true`) says the input wraps around, as a direction does: write `false` for a number with ends.
`smoothing` is the engine's smoothing of the input (default 0.2). `-1`, as the game's own graphs have it, stands for none:
use it for a number that already changes smoothly. How long another value takes to follow the input is not measured.

#### The curve of a fade

Since 0.2.0-dev.33.28. `blendIn` says how long the fade into a state takes, `blendCurve` how its weight goes over that
time, in a recipe and in [`blocks/animations.json`](npc-blocks.md) alike:

```json
"crash": { "clip": "crash", "blendIn": 0.1, "blendCurve": "SmoothStep" }
```

The engine has thirteen: `Linear` (without the key), `SmoothStep`, `SmootherStep`, `CubicInOut`, `QuinticInOut`,
`SineIn`, `SineOut`, `CubicIn`, `CubicOut`, `QuinticIn`, `QuinticOut`, `ExponentialIn`, `ExponentialOut`. The fade of a
`then` into a state goes by that state's curve too. What each looks like in the game has not been compared yet.

#### A state that begins in the stride

Since 0.2.0-dev.33.28. A state begins at the first picture of its clip. With `"sync": true` it takes over the place in
the stride: it begins as far through its clip as the state before it was. **While the two are being faded, neither moves
on**, so use it with no fade or a very short one (`blendIn` under about 0.1 s). Write the `blendIn` yourself: without the
key a creature's state fades over 0.2 s with `sync` too, twelve pictures of standing still at 60 a second (only a
[player's pose](../services/playeranim.md#a-pose-that-keeps-the-step) with `sync` has no fade by itself). For gaits that
change while the body keeps running, put them into one state with a `blend` and change
[its number](#a-creatures-numbers-from-c).

```json
"trot": { "clip": "trot", "loop": true, "sync": true, "blendIn": 0 }
```

Give it to each state that should hand the stride on, and cut their clips so that the same foot lands at the same share of
the length. It goes by shares, not seconds, so the clips may differ in length.
Out of a `then` chain it goes by the clip the chain shows at that moment, and `ActorAnimations.Restart` still begins a
state at its first picture.
A state that a `then` leads into begins when the clip before it is at its end, so with `sync` it would begin near its own
end: leave the key out there (by the rule above, not measured).

#### A blend inside a blend

A value of `clips` may be `{ "blend": { ... } }` with an input of its own, so one picture follows two numbers: how sharp
a creature turns and how fast it goes. In a recipe, and in [`blocks/animations.json`](npc-blocks.md) without `"engine"`
(there the key `run` says it):

```json
"run": { "engine": "Run", "blend": { "input": "turn", "circular": false, "clips": {
    "-1": { "blend": { "input": "groundSpeed", "circular": false, "clips": { "5.4": "canter_slow_left", "9": "canter_fast_left" } } },
    "0":  { "blend": { "input": "groundSpeed", "circular": false, "clips": { "5.4": "canter_slow", "9": "canter_fast" } } },
    "1":  { "blend": { "input": "groundSpeed", "circular": false, "clips": { "5.4": "canter_slow_right", "9": "canter_fast_right" } } } } } }
```

`groundSpeed` is the game's smoothed ground speed in metres per second, which it fills on every creature that moves (id
`0x251ea4f4`; the name is known since 0.2.0-dev.33.28). In blocks, `AnimationBlock` in C# writes the inner blends as
`BlendSpace.Nested`.

- A blend inside has its own `input` (required), `circular` and `smoothing`. A value without a blend beside it stays a
  clip's name. A state's `speed`, `loop` and `blendIn` stay the state's: they cover the whole blend.
- A blend inside mixes two clips or more. Kiln sets no depth: the game's own graphs go three deep, and a `blocks/*.json`
  holds eighteen (JSON files are read 64 levels deep).
- Clips that are mixed should be as long as each other, or feet slide. The cook warns at the level where they differ.

The cook writes what the engine's own nested blends hold, an item that points at another blend node.

Layers play over the states: always on, through an `overlay` such as `hit`, the one the engine fires on a hit reaction, or
with [an animation of its own per state](#a-layer-with-states-of-its-own).
Additive layers need a `reference` clip. `bones` limits a layer to exactly those joints, not their children: a list, or
`{ joint: weight }`. `weight`, `fadeIn`, `fadeOut` and `mode` (`additive`, `override`) tune it. In `blocks/*.json` a
layer's clip plays once and holds its last picture unless it says `"loop": true`, so a layer that always plays wants it (a
recipe's layer loops as its clip was cooked). Since 0.2.0-dev.33.28 a mod with `mode` or `loop` in a layer of its blocks
loads; before, the cook took both and the game refused the block. Keep the `fadeIn` of a replacing layer with an `overlay`
short (0.05 seconds without the key): when the overlay fires again while the layer fades out, the game skips that time and
shows the layer in full at once.

A movement of your own on top of the gait, such as a tail swish or heavy breathing, with a strength of your own, is such
a layer: blend from the reference pose, which adds nothing, to the movement, and hold the number
[from C#](#a-creatures-numbers-from-c). At 0 the gait plays as it is, at 1 the whole movement is added.

An adding layer is worked out in local space, each joint against its parent (the cook writes the game's
`Additive_LocalSpace`): how a joint of the layer's clip differs from the same joint in the `reference` clip is put on top
of what plays below. Which of the two turns the engine applies first has not been measured, so where large turns about
different axes meet, look at the result in the game.

```json
"layers": [ { "name": "swish", "reference": "Still", "bones": ["tail_01", "tail_02"], "loop": true,
  "blend": { "input": "swish", "circular": false, "clips": { "0": "Still", "1": "Swish" } } } ]
```

**A chest's lid and a door.** A graph step with `furniture` in place of `states` takes the clips of the closed pose and of each way it opens, and makes the graph a chest or a door of the game plays: [world-blocks.md](world-blocks.md#a-lid-and-a-door-of-your-own). The cook refuses a missing clip and an opening or closing clip that loops or moves the whole thing, and it warns when a door's `leaf` joint stands still, when `blend` exceeds 60 s or a clip's length, or when two clips that follow each other do not meet ([limits](limits.md#known-to-work-and-above-it)). Such a graph takes no `feet`, and its layers no `states`.

#### A layer with states of its own

Since 0.2.0-dev.33.28. `states` gives a layer a clip or blend for some states of the same animation: legs that trail while
a creature glides and tuck while it dives, and in every other state the legs that state's own clip has. In
`blocks/*.json` (the clips' names are yours):

```json
{ "format": 1, "animations": { "drake-moves": {
  "clips": "models/drake.glb", "idle": "idle", "walk": "walk",
  "states": { "glide": { "clip": "glide", "loop": true, "blendIn": 0.4 }, "dive": { "clip": "dive", "blendIn": 0.2 }, "land": "land" },
  "layers": [
    { "name": "legs", "mode": "override", "bones": ["leg_r"], "states": {
        "glide": { "blend": { "input": "bank", "circular": false,
                              "clips": { "-1": "legs_left", "0": "legs_still", "1": "legs_right" } }, "loop": true },
        "dive": "legs_tucked" } },
    { "name": "breath", "clip": "breathe", "reference": "idle", "bones": ["spine"], "loop": true } ] } } }
```

- **The keys are state names** of this animation, the engine's too (`idle`, `walk`, ...; in a recipe, the names its
  `states` have). An unknown name stops the cook and lists the names there are. A state that is not named shows what plays
  below the layer. The states every graph gets by itself (`idleCombat`, `fall`, `Stagger`, `stun`, `dead`) are states too:
  name them where the layer should play in them.
- **An entry takes** what a state's clip takes: `clip` or `blend` (blends inside blends too), `speed`, `events`, `loop`
  (without it, as the state of that name) and `sync`. With `sync` its clip begins as far through as the layer's clip before
  it was; what is said of a fade [there](#a-state-that-begins-in-the-stride) goes for the layer's own fade. After a state the layer does not name, a replacing layer keeps step with the body while it fades in, as far through
  its clip as the body is through its own; an adding layer stands at its first picture until it is in, then plays.
- **It changes over when the body does,** over that state's `blendIn` and `blendCurve`. An entry's own `blendIn` or
  `blendCurve` gives the layer another time or curve into that state: legs that take longer than the body to come forward.
  A state of a `then` chain is entered
  from outside over the chain's first state's time, the layer as the body. The layer goes by the name that was set: while a
  chain moves on by itself, the layer keeps what it has for the first. The cook says so when the entries differ.
- **Beside `states`** a layer has no `clip`, `blend`, `overlay`, `loop`, `speed`, `events`, `fadeIn` or `fadeOut`.
  `bones`, `weight` and `mode` work as on other layers, `reference` as well for an adding one.
- A replacing layer rests on a saved copy of what plays below, not on an empty pose: when a fade with an empty pose is broken
  off by the next change, the game shows the layer at full strength for the rest of it.
- A machine holds 34 changes from anywhere. A layer with more writes the rest from each of its states: no time is moved.
  A layer counts in [the poses the cook adds up](#a-blend-inside-a-blend).

`LayerBlock` in C# says the same with `States`, `Mode` and `Loop`:

```csharp
public static LayerBlock Legs { get; } = new()
{
    Name = "legs", Mode = "override", Bones = ["leg_r"],
    States = new Dictionary<AnimState, Clip>
    {
        ["glide"] = new Clip("legs_still") { Loop = true },
        ["dive"] = "legs_tucked",
    },
};
```

**What the compiler does for you:**
- **More than 34 states.** A machine holds at most 34 global transitions. Past that, states go into nested machines, each
  entered on a list of ids. You name states; the graph's shape is not your concern. A change keeps its state's `blendIn`
  also when it leads from one of these groups into another (since 0.2.0-dev.33.28; before, it took the longest of the whole
  group): cook again to get that. A group holds one way in for each different `blendIn` among its states, 34 ways for all
  groups together; with more, the two closest times share the longer one and the cook says which states.
- **Chains.** A `then` sequence becomes its own machine, entered from outside. Inside one machine a global transition on the
  first state would pull it back as long as the input holds that id.
- **Layers.** An overlay becomes the rest, play, play-again pattern of the game's own graphs; `states` becomes a machine
  of its own over the same state number.

**Limits it reports:**
- **Errors (format / missing input):** at most 255 joints in a skeleton (u8 bone indices); a clip's joints must match its skeleton (by hierarchy hash); unknown clip or bone names in a blend or layer; pose stack overflow above 131,072 bytes on a graph with nested blends or a foot solver (fixed engine stack buffer without bounds check).
- **Warnings (known to work, and what happens above it):**
  - **Float inputs:** an entity holds 16 float inputs and locomotion fills 12 on a moving creature, leaving 4 known to work (own inputs plus up to 2 for timed states). Above 4 the cook warns and writes the graph as asked; extra inputs may be dropped or read 0.
  - **Clip compression error:** known to work within 2 degrees, 1 cm position, and 0.01 scale. Clips above that warn and still cook (`ok: true`), though joints may visibly drift. A clip with a number that is not finite is an error.

**Words.** A word an animation block does not know (`weigth`) stops the cook, which says the place and the words there are: the
game would refuse the whole block and the mod would not load. In an installed copy it is a warning and the cook goes on. Since
0.2.0-dev.33.28.

**Poses while it blends** (since 0.2.0-dev.33.28). The game gives each animated creature 131,072 bytes to stack poses
in, whatever its skeleton, and does not check the end: with 92 joints 29 poses fit, with 164 joints 16, with 255 joints 10.
A clip costs one pose (two if it is additive). A blend by a number works out its two neighbouring items one after the
other and holds the first meanwhile, so a blend of two clips costs two. A state machine costs one more than its deepest
state, however many of its changes run at once (the game works them off one after the other), and one more again if a
change has `"blendIn": 0`. A layer and a leg solver cost one more too. The cook counts the most a graph can need and puts
it in its report (`poses`: `most`, `room`). It warns when fewer than three poses are left to spare. It refuses a graph
that needs more than fit only when the graph has a blend inside a blend or a foot solver; every graph that cooked before
still cooks. A `raw` graph is never refused for it, and one with a node the count does not know is not counted: the warning names it.

### Foot solvers

Since 0.2.0-dev.33.28. `"feet"` on a graph puts the game's own foot solver behind it, so that a creature's feet stand on
the ground that is there. It goes in [`blocks/animations.json`](npc-blocks.md#animation) beside `states`, or on a recipe's
`graph` step, with the same keys. An older Kiln refuses the block, so put `"kiln": ">=0.2.0-dev.33.28"` under
[`dependencies`](manifest.md#requiring-a-particular-kiln-dev-release).

```json
"feet": {
  "legs": [ ["arm_L", "forearm_L", "frontshank_L", "fronthoof_L"], ["arm_R", "forearm_R", "frontshank_R", "fronthoof_R"],
            ["thigh_L", "shin_L", "hindshank_L", "hindhoof_L"], ["thigh_R", "shin_R", "hindshank_R", "hindhoof_R"] ],
  "off": ["jump"]
}
```

| Key | Meaning |
|---|---|
| `legs` | each leg's joints, from the one the solver starts with down to the foot. A leg of two has no knee and does not move. Up to 255 legs, and 256 joints in all of them together (a top joint that legs share counts for each): the game copies them into a list of 256 and ends itself with more, so the cook refuses that |
| `along` | joints that hang on a leg's joint and go where it goes, such as a sole: `{ "joint": "the one it hangs on" }`. For a rig whose legs the cook makes |
| `off` | states in which the solver rests, by your names or the engine's |
| `strength` | a number of yours, 0 to 1, that sets how much of the solver shows |
| `settings` | the game's `FeetIKSettings`, field by field, each optional |

**What it does.** Each leg bends until its foot is as high over the ground there as the clip has it over level ground, and
the foot tilts with the ground. The body stays at its height. So a foot goes down only as far as its leg still
stretches: let the creature stand and walk with its knees a little bent.

**The legs.** The solver wants joints that hang on each other. A skeleton whose legs hang like that stays as it is. In a
skeleton whose **joints all hang on the root** (each clip says where each joint stands in the body, and so they mix, which
keeps a foot on its spot in a blend), the cook makes the legs after all mixing: the cooked skeleton says what hangs on
what, and the graph works out each joint from the one it hangs on. Your model and clips stay as they are. For that the
root is neither moved nor turned, and a joint comes after the one it hangs on among the root's children. A skeleton with
some joints hung and others not is refused. Name every joint that belongs to a leg: a twist joint or a sole that is in
neither `legs` nor `along` stays where the clip has it while the leg moves, and the mesh between stretches. The cook
warns of one that stands on a leg. It says nothing of a second joint in the very place of the foot: such a mark keeps
the place the clip gives the foot, so code can read how far the ground moved it.

Legs the cook makes have one limit. A fade or a blend between two poses mixes the joints' places in a straight line, which
makes a bent leg's bones shorter for that moment, and the solver then moves the foot a little even on level ground. Measured
on a leg of 1.2 m: under 1 cm when the feet of the two poses are up to 10 cm apart in height, 2 cm at 20 cm, up to 11 cm at
40 cm. Name states that pull the legs up high in `off`, or hang the legs on each other in the model: there it does not
happen.

**Scale (known to work at 1).** No joint of a leg, and none above it, should have a scale of its own: the solver does not know of scale and puts the foot where no ground is. On an already-hung skeleton the cook warns and writes the graph as asked (apply the armature's scale in the model). When the cook hangs a flat-root skeleton's legs itself, a scaled parent bone stays refused in this version.

**The axis (known to work along +x within 1 mm).** The solver builds a leg's joints anew along their x axis, so each joint's x axis should run down its bone.
As the glTF file has it, that is the joint's **-x** (the game mirrors x): the next joint of the leg lies on the -x axis of
the one above it. The cook warns and names any joint that does not fit while still writing the graph; it turns none for you. Blender's bones lie along their own y
and the export keeps that, so a leg bone that ends at the next joint does not fit. It has to stand across the leg, not
connected, with its -x aimed at the next joint's head (Armature > Viewport Display > Axes shows them).

**`off`** goes by the state the game or your mod asked for. A state reached by `then` counts as the one its chain began
with, so name that one; the cook warns when you name only a later one. The solver goes out over `blendOutTime`, at once
by default, and is back at once.

**`strength`.** Without it the solver shows all of itself. With it, 0 leaves the clips as they are, 1 is the solver's work,
and between them is a blend of the two. **A number nobody set reads 0**, so the solver does nothing until your mod holds
it on each creature: `ActorAnimations.HoldGraphInput(creature, ActorAnimations.GraphInputId("hooves"), 1)`
([A creature's numbers from C#](#a-creatures-numbers-from-c)). It is one of the graph's 4 numbers of its own. The game's
code does this outside the game; in the game it has not been tried.

**The creature.** A creature with a body of your own and such a graph gets the game's `GenericFeetIKComponent`, with the
solver's name and the number of legs, and `hasPostProcessGraph`, by itself. What you set yourself in `ai.tune`,
`addComponents` or `tweak` stays. An NPC has the game's template, which lacks the component: its feet stay as the clips
have them, and the log says so. A creature with a game body plays the game's graph, and a graph from a `template` or a
`raw` step takes no `feet`.

The solver comes last, after all layers, also those over leg joints, and stands the feet the layers leave. It works on the
finished pose: three poses in all, four with `strength`, so it adds to [the most a graph needs](#a-blend-inside-a-blend) only
where that is less.

**`settings`.** What you leave out is Kiln's for a four-legged creature, the values a creature mod is played with. The
names are the game's. What each does was measured with the game's own solver outside the game, on a four-legged rig that
stood, walked and fell on level ground, slopes and steps.

| `computeSettings` | Default | What it does |
|---|---|---|
| `blendPlaneVelocity` | 0.4 | the share of the way to newly found ground a foot goes in each frame: 1 is at once, less is softer. Above 1 it overshoots, and **from 2 on the legs fly apart** |
| `blendOutTime` | 0 s | the time the solver goes out over when a state of `off` begins |
| `reachTolerance` | 0.01 m | how far from its place a foot may end: a larger value leaves it that much off |
| `angleValidityThreshold` | 45 degrees | steeper ground is not followed |
| `heightDifferenceSettings`: `maxFootHeightDifferenceAllowedStand` | 1 m | how far the ground may lie below the feet and still be followed, counted from the foot's joint. Higher ground is always followed |

| `raycastSettings` | Default | What it does |
|---|---|---|
| `updateRate` | 1 | a count, 0 to 255: 1 looks for the ground in each frame, 5 in about every fifth |
| `startOffset` | 0.7 m | how far above a foot it looks down from: ground higher than that is not found |
| `distanceThreshold` | 0.01 m | how far a foot has to move before it looks again |

The others changed nothing there, which does not say that they never do: `blendInTime` 0.3, `pelvisVerticalVelocity` 10,
`floatGroundBlendingVelocity` 5, `poleDistance` 0.4, `flatGroundMaxAngle` 10,
`heightDifferenceSettings.maxFootHeightDifferenceAllowedCrouch` 1, `disableIKFootMinDistance` 0.15,
`disableIKFootMaxDistance` 0.35 and `maxSpeedForPelvisMotionBlending` 5, and all of `advancedFootPositionSettings`:
`minFootAnkleAngle` 115, `maxFootAnkleAngle` 125, `horizontalHeelMaxOffset` 11, `verticalHeelMaxOffset` 10,
`blendInVelocity` 10, `blendOutVelocity` 25.

A field the game does not have is an error. Only four legs with these values have been seen in the game (a creature mod);
outside the game, 1 to 60 legs of 3 to 12 joints work.

### What it writes

Into `<out>` (default `cooked/`), listed in `assets/assets.json` with `--update-manifest`:

| File | What |
|---|---|
| `<name>.skeleton.bin`, `<name>.skeleton.json` | the skeleton, and a description of it for other tools |
| `clip_<name>.bin`, `.rootmotion.bin`, `.lve.bin`, `.events.bin`, `.notify.bin` | the clip and its siblings under its GUID; `.events.<i>.bin` when a reworked game clip has several event sequences |
| `clips.json` | each clip's guid, duration, loop |
| `graph_<name>.bin`, `<name>.graph.json` | the graph, and its states with ids and GUIDs, nodes, inputs, overlays, warnings; with `furniture`, what Kiln checks before it shows the lid or the door |
| `mask_<graph>.<layer>.bin` | a layer's bone mask |
| `cook-report.json` | sources and hashes: what makes a later cook skip |

A sequence or template names a state by the GUID in `<name>.graph.json`. The game's own graphs and states are in the
`graphs` section of the [catalog](catalogs.md).

## A creature's numbers from C#

`ActorAnimations` (`Kiln.PlayerAnim`, server, tick thread) sets the numbers a creature's graph reads, the same ones a blend
names as its `input`:

- `GraphInputId("turn")`: the number's id: your own name, `other-mod:turn`, one of the game's (`leanYaw`, ...) or `0x...`;
- `HoldGraphInput(creature, id, value, priority)`: holds it from the next step on, until you release the lease, your mod
  unloads or the creature is gone. A refusal says why in `Reason`, and so does the lease while it waits or when it ended;
- `SetGraphInput(lease, value)`: a new value; cheap enough for every step;
- `GraphInputOf(creature, id)` and `GraphStateOf(creature)`: what the graph was given in the last step, by the game or a mod.
  Null: nothing gave it that number (the graph then reads 0), which is not the same as a 0 somebody gave.

A number travels to the players in the game's own data, as the game's numbers do, and each player's game plays the graph
it has by it: your mod's graph where the player has the mod; for a number the game's own graphs read (`leanYaw`), also a
game without Kiln. While held it also wins over a number the game writes itself; after the release the game's value is
back with the next step. Of two holds of one number, the higher priority wins, and of equal ones the first.

A creature that leans into its turns, with a blend on the input `turn` from `-1` to `1`:

```csharp
public sealed class Leaning : Mod
{
    private sealed class Lean { public required AnimationLease Lease; public double Yaw; }

    private readonly Dictionary<EntityId, Lean> _leaning = new();
    private uint _turn;

    public override void OnLoad()
    {
        _turn = ActorAnimations.GraphInputId("turn");
        Context.Tick.Pre += (in TickInfo tick) => Step(tick.ClockDeltaTime.TotalSeconds);
    }

    // On the server tick, once for each creature that should lean.
    private void Start(EntityId creature)
    {
        if (World.Transform(creature) is not { } at) return;
        var held = ActorAnimations.HoldGraphInput(creature, _turn, 0);
        if (held.Lease is { } lease) _leaning[creature] = new() { Lease = lease, Yaw = at.YawDegrees };
        else Log.Warn($"It turns without leaning: {held.Reason}");
    }

    private void Step(double seconds)
    {
        if (seconds <= 0) return;
        foreach (var (creature, lean) in _leaning)
        {
            if (lean.Lease.Status == AnimationPlaybackStatus.Unavailable || World.Transform(creature) is not { } at)
            {
                ActorAnimations.Release(lean.Lease);
                _leaning.Remove(creature);
                continue;
            }
            // degrees per second, the shorter way round; full lean at a quarter turn a second
            var turning = Math.IEEERemainder(at.YawDegrees - lean.Yaw, 360) / seconds;
            lean.Yaw = at.YawDegrees;
            ActorAnimations.SetGraphInput(lean.Lease, (float)Math.Clamp(turning / 90, -1, 1));
        }
    }
}
```

Which of `-1` and `1` is left is what your clips make it: if it leans outward, swap them.

**Limits.**
- `Capabilities.Get("creatures.animation")` says whether this game build takes held numbers.
- A creature's graph holds **16 numbers** at once, the game's included. A creature that moves takes about 12, so 4 are left
  for all mods together. The game's numbers come first: with no place free, a hold is refused, or waits (`Status` Waiting,
  and the lease's `Reason` says so) while the game needs the place. On a player one place more stays the game's.
- Only bodies the game moves by itself (with Locomotion) take numbers: not props or puppets.
- A hold is refused when the creature's graph lists no number with that id (and the game gives it none), so a mistyped
  name is found at once. Where Kiln cannot read the graph's list, the hold is taken and the graph simply never reads it.
- The number goes to other players as it is, not smoothed in between: give the blend a `smoothing`, or change the value in
  small steps.

## A head that watches somebody

Since 0.2.0-dev.33.28. No call turns a joint: a creature turns its head with a layer of your own clips over whatever it
is playing, and your mod moves the layer's numbers. Make short clips of one standing pose: head and neck as usual
(`LookAhead`), turned all the way to one side and to the other, bent all the way down and up. In `blocks/*.json`, beside
`states`:

```json
"layers": [
  { "name": "look", "reference": "LookAhead", "bones": ["neck", "head", "jaw"],
    "blend": { "input": "watchYaw", "circular": false, "clips": { "-1": "LookLeft", "0": "LookAhead", "1": "LookRight" } } },
  { "name": "nod", "reference": "LookAhead", "bones": ["neck", "head", "jaw"],
    "blend": { "input": "watchPitch", "circular": false, "clips": { "-1": "LookDown", "0": "LookAhead", "1": "LookUp" } } } ]
```

The layer adds the difference between its clip and the reference to whatever the states play, on the joints in `bones`
only (not their children: name everything that sits on the head). How far the head turns is what the outer clips hold,
how fast is how fast your mod moves the number.

```csharp
public sealed class Watching : Mod
{
    // What the outer clips hold, and how fast the head moves.
    private const double MostAside = 70, MostUp = 30, DegreesASecond = 120;

    private sealed class Head { public required AnimationLease Aside; public required AnimationLease Up; public double NowAside, NowUp; }

    private readonly Dictionary<EntityId, Head> _heads = new();
    private uint _aside, _up;

    public override void OnLoad()
    {
        _aside = ActorAnimations.GraphInputId("watchYaw");
        _up = ActorAnimations.GraphInputId("watchPitch");
        Context.Tick.Pre += (in TickInfo tick) => Step(tick.ClockDeltaTime.TotalSeconds);
    }

    // On the server tick, once for each creature that should watch people.
    private void Start(EntityId creature)
    {
        if (ActorAnimations.HoldGraphInput(creature, _aside, 0).Lease is not { } aside) return;
        if (ActorAnimations.HoldGraphInput(creature, _up, 0).Lease is { } up) _heads[creature] = new() { Aside = aside, Up = up };
        else ActorAnimations.Release(aside);
    }

    private void Step(double seconds)
    {
        foreach (var (creature, head) in _heads)
        {
            if (head.Aside.Status == AnimationPlaybackStatus.Unavailable || World.Transform(creature) is not { } at)
            {
                ActorAnimations.Release(head.Aside);
                ActorAnimations.Release(head.Up);
                _heads.Remove(creature);
                continue;
            }
            var (aside, up) = Toward(at, Nearest(at.Position));
            head.NowAside = Closer(head.NowAside, aside, DegreesASecond * seconds);
            head.NowUp = Closer(head.NowUp, up, DegreesASecond * seconds);
            ActorAnimations.SetGraphInput(head.Aside, (float)(head.NowAside / MostAside));
            ActorAnimations.SetGraphInput(head.Up, (float)(head.NowUp / MostUp));
        }
    }

    // The nearest player within 12 metres.
    private static WorldPosition? Nearest(WorldPosition from)
    {
        if (!Capabilities.Is("kiln.players")) return null;
        WorldPosition? best = null;
        var bestSquared = 12.0 * 12.0;
        foreach (var player in Players.All)
        {
            if (player.Position is not { } at) continue;
            double x = at.X - from.X, z = at.Z - from.Z;
            if (x * x + z * z < bestSquared) (best, bestSquared) = (at, x * x + z * z);
        }
        return best;
    }

    // Degrees aside and up from where the body faces. Straight ahead with nobody there, or with somebody far behind.
    private static (double Aside, double Up) Toward(EntityTransform body, WorldPosition? target)
    {
        if (target is not { } to) return (0, 0);
        double x = to.X - body.Position.X, z = to.Z - body.Position.Z;
        var aside = Math.IEEERemainder(Math.Atan2(x, z) * 180 / Math.PI - body.YawDegrees, 360);
        if (Math.Abs(aside) > 120) return (0, 0);
        // positions are at the feet: the player's eyes against the creature's head
        var up = Math.Atan2(to.Y + 1.7 - (body.Position.Y + 1.8), Math.Sqrt(x * x + z * z)) * 180 / Math.PI;
        return (Math.Clamp(aside, -MostAside, MostAside), Math.Clamp(up, -MostUp, MostUp));
    }

    private static double Closer(double now, double to, double most) => now + Math.Clamp(to - now, -most, most);
}
```

Which of `-1` and `1` is which side is what your clips make it: if the head turns away, swap them.

- The layer lies over every state, a death clip too: put the numbers back to 0 when the creature dies.
- The two numbers are two of the four a graph has of its own.
- A skeleton whose head and jaw hang under the neck turns cleanly. Where every joint hangs on the root, each clip has to
  place every joint itself, and a turn made for a standing pose is only roughly right with the head down at the grass.

## The same look again

Since 0.2.0-dev.33.28. A graph changes its look when the state it is asked for changes, so asking for the same state
twice does nothing. `ActorAnimations.Restart(creature)` (server, tick thread) begins the state the graph is in once more
from its first picture, on every screen, over that state's `blendIn`: two strong wing beats or two blows one after the
other without a second state of the same clips. It works whoever chose the state: the game, `OverrideLocomotion`, or a
clip from `Play`. A state cooked with `"restart": false` stays as it is.

```csharp
public static class Beats
{
    // On the server tick, when the second beat of two begins.
    public static bool Again(EntityId flyer) => ActorAnimations.Restart(flyer);
}
```

## A clip that ends, and one that is let go

`ActorAnimations.Play` gives a lease on the creature. To let a clip finish, do not release it: the clip ends by itself
after the duration its sequence was declared with. `Release` cuts it off where it is, and the creature fades to the state
it goes back to over that state's `blendIn`. There is no separate fade for the way out.

## What this screen shows

Since 0.2.0-dev.33.28. A game client plays every creature's graph itself, from what the server sends it. Three calls of
`ActorAnimations` (`Kiln.PlayerAnim`, client, any thread) work on that copy:

- `ScreenGraphOf(creature, id)`: the state the graph is asked for here, for how many seconds, and the number it is given,
  with `ShownByMod` saying whose it is, all as of the last frame. Null: this screen has no such creature. The first call
  for a creature starts watching it and answers with `Waiting`: the next frame's has the rest. So call it once when you
  first know of the creature. Only creatures a mod asks about or shows a number on cost anything; one nobody asked about
  for 256 frames is no longer watched.
- `ShowGraphInput(creature, id, value)`: gives the graph a number on this screen only, for what no other player needs.
  It stays until you hide it, your mod unloads, or the creature or its world is gone. False when this screen has no such
  creature (yet).
- `HideGraphInput(creature, id)`: the server's or the game's number is back. Without an id: every number you show on it.

```csharp
public static class Shivers
{
    // From client code: this player sees their mount shiver, and nobody is sent anything.
    public static void Cold(EntityId mount, bool cold)
    {
        var shiver = ActorAnimations.GraphInputId("shiver");
        if (cold) ActorAnimations.ShowGraphInput(mount, shiver, 1);
        else ActorAnimations.HideGraphInput(mount, shiver);
    }

    // When the player gets on: Kiln watches a creature from the first call on, and that call only answers Waiting.
    public static void Mounted(EntityId mount) => _ = ActorAnimations.ScreenGraphOf(mount);

    // Later, how far into its state's clip the mount is on this screen, in seconds. Null: not known.
    public static double? Into(EntityId mount) =>
        ActorAnimations.ScreenGraphOf(mount) is { Waiting: false } graph ? graph.Seconds : null;
}
```

- A number the server holds (`HoldGraphInput`) too: this screen shows yours, everybody else the server's, and hiding
  yours brings the server's back here. It also wins over a `Systems.Wrap` of a mod on `client_update_animation_graph_2`
  that writes the same number. Of two mods, the one that began showing last wins.
- A creature's graph holds 16 numbers at once, the game's included. With none free the number is not shown:
  `ScreenGraphOf` then answers with no value, and `ShownByMod` is false.
- `Seconds` counts from the last time the state was asked for or began again (`Restart`). For a clip that plays once that
  is how far in it is; a repeating clip is at that modulo its length, and clips blended by a number share a pace of their
  own. Null: the state began before a mod first asked about the creature. The next change of state is timed, and so is
  the first state of a creature that was asked about before it came into view.

## Where in its clip a creature is

Since mod API 0.2.80 (0.2.0-dev.33.37). For what has to keep step with a clip (the push of a swimming stroke, a footfall, the moment a bite lands) ask
the creature instead of running a clock of your own, which drifts:

- `ActorAnimations.TimeOf(creature)` (server, tick thread): how far into its clip the creature is, from 0 to 1, as its
  graph played it in the last step;
- `ActorAnimations.ScreenTimeOf(creature)` (client, main thread): the same for what this player's screen shows.

The server and every player's game play their graphs on their own clocks, so their numbers are close, not equal: decide
rules on the server's, and draw by the screen's. Nothing is sent: each side reads its own creatures, so a server's mod can
ask whatever Kiln its players have.

A swimming creature that pushes where its stroke does:

```csharp
public sealed class Paddling : Mod
{
    // The swim state's GUID, from your cooked/<name>.graph.json: states["swim"].guid.
    private static readonly uint Swim = PlayerAnimStates.IdOf(new Guid("6f1c2a52-9d0e-4f8b-9c2e-1a7b4e0d5c31"));

    // Each swimmer's place in the stroke at the last tick.
    private readonly Dictionary<EntityId, float> _swimmers = new();

    public override void OnLoad() => Context.Tick.Pre += (in TickInfo _) => Step();

    // On the server tick, once for each creature that should push itself along while it swims.
    private void Start(EntityId mount) => _swimmers[mount] = 0;

    private void Step()
    {
        foreach (var (mount, before) in _swimmers)
        {
            var stroke = ActorAnimations.TimeOf(mount);
            if (stroke.Status == ActorAnimationTimeStatus.NoCreature) _swimmers.Remove(mount);
            if (!stroke.Known || stroke.State != Swim) continue; // stroke.Status says why there is no number
            // the legs push 40% into the clip: once in every stroke, however long the clip is
            if (before < 0.4f && stroke.Share >= 0.4f) Log.Info($"{mount} pushes");
            _swimmers[mount] = stroke.Share;
        }
    }
}
```

**What the number is about.** The clip or blend that counts for the state that plays now, found the way the game's own
graphs find it (their "relevant animation time" nodes): under a layer the base, never the layer; in a choice the picked
input; in a state machine the state it is in.

- In a blend by a number, `Share` is the blend's as a whole (its clips run at one share) and `Length` is the two clips'
  lengths mixed as the blend mixes them.
- `Length` is the seconds from start to end at speed 1, and `Seconds` is `Share` of it. A clip played faster goes through
  them faster.
- `Loops`: it wraps from 1 to 0. A clip that does not repeat stays at 1.
- In a [part of a clip](../services/playeranim.md#playing-part-of-a-clip) `Share`, `Length` and `Seconds` are the whole
  clip's: seconds 1 to 2 of a three-second clip go from 0.33 to 0.67. A part without a last second goes to 1 and stays
  there, or begins again at its first second. `Loops` is about the state's own clip, not the part.
- `Fading`: the creature is on the way from one state to another, and the number is already the new state's. A state that
  has just been entered reads 0 for one step.
- `Node` changes when another clip or blend takes over, also inside one state (a choice between clips): then `Share` counts
  something new.

**What it can't say.**

- Nothing about a layer over the state (a head that looks, a mouth that opens), and nothing about the old state's clip
  while it fades out.
- Not the time left or how fast it runs: watch `Share` move. There are no events at a place in the clip: compare two
  steps, as above.
- `Length` is null for a blend with an item whose own length cannot be told (another blend feeds it). `Share` is there.
- For a player it is the lowest layer of their graph, as a rule the legs, not what the arms play.

Without a number `Status` says why: `NoCreature`, `NoGraph`, `NotRunYet` (only just spawned), `NoClip` (what plays has
nothing to be far into), `InsideStep` (asked in the middle of the game's step: from a program or a wrap, or while the
graph was being played), `Unreadable` (named once in kiln.log), `Unavailable` (this game build, or a screen's call on a
server). Nothing is watched or kept before or after a call. A call walks the creature's graph down to the clip, a hundred
or so small reads (more for a deep graph), and is made to be asked every step.

Read in the game's code on the server and on the player's side. Kiln's answer was compared with the game's own function on
2,656 made-up graph states and was the same every time. Not yet tried in the running game.

## One of the game's graphs with states of your own

Since 0.2.0-dev.33.33. For a creature or villager that should keep everything its graph does and get a few states more,
a `graph` step names one of the game's graphs (`from`) and lists the new states (`add`) in place of `states`. Every
player's computer and the dedicated server cook the new graph from their own game's graph: your mod ships its clips and
nothing of the game. The game's graph itself stays as it is, so only the templates you point at the new one use it.

### A whole example: the melee Vukah with a throw of its own

`assets/cook.json`:

```json
{
  "format": 1,
  "tool": "animcook",
  "inputs": {
    "rig":   { "guid": "aa1770ef-e285-453c-a5c5-2356d2c3b7be", "type": "keen::ModelHierarchyResource" },
    "vukah": { "guid": "6d44ec65-6ae2-405f-9f62-12a10d721eb7", "type": "keen::anim_graph::runtime_graph::AnimationGraphResource2_0" }
  },
  "steps": [
    { "op": "clips", "skeleton": "@rig", "gltf": "src/vukah.glb", "clips": { "throw": { "animation": "Throw" } } },
    { "op": "graph", "name": "thrower", "skeleton": "@rig", "from": "@vukah",
      "add": { "rock-throw": { "like": "SM_Alive/Attack_01", "clip": "throw", "blendIn": 0.15 } } }
  ]
}
```

The first cook writes `cooked/thrower.graph.json`: the graph's `guid`, and under `states` the `guid` of `rock-throw`.
Both follow from your mod's id and the names, so they are the same on every computer and after every game update: write
them into the files below.

The data pack, `content/thrower.json`, points a template at the new graph
([kiln.gamedata](../services/gamedata.md)):

```json
{
  "format": 1,
  "templates": {
    "Enemy_Vukah_Melee": { "AnimationGraphResourceComponent2.animationGraph": "<guid of cooked/thrower.graph.json>" }
  }
}
```

That gives every melee Vukah the new graph. For a creature of your own, put the same field on a template clone
(`templates.add`) and leave the game's alone. The new graph keeps the skeleton of the game's graph it was made from, so
point only creatures with that skeleton at it. A creature takes its graph when it comes into the world: one that stood
there before the rule came keeps the game's until it is loaded again.

Something then has to ask for the state. A sequence of your own does, declared in C#:

```csharp
// The state's guid, from cooked/thrower.graph.json: states["rock-throw"].guid.
private static readonly Guid RockThrowState = new("00000000-0000-0000-0000-000000000000");

public override void OnBoot(BootContext boot)
{
    if (!ActorAnimations.DefineSequence(boot, "rock-throw", RockThrowState, TimeSpan.FromSeconds(1.4)))
        Log.Warn("Could not declare the throw");
}

// On the server tick. The lease says how the sequence is doing.
public AnimationLease? Throw(EntityId creature)
{
    var request = ActorAnimations.Play(creature, "rock-throw");
    if (!request.Ok) Log.Warn($"The throw was refused: {request.Reason}");
    return request.Lease;
}
```

Such a sequence shows the clip and nothing else ([server actor animation](../services/playeranim.md#server-actor-animation)).
For a sequence with hits and sounds, copy one of the creature's own in the data pack (`sequences.add`) and set its
`events[SetAnimationEvent#0].animationName` to the state's guid.

The mod's manifest:

```json
{ "side": "both", "clients": "mod", "boot": true, "dependencies": { "kiln": ">=0.2.0-dev.33.33" } }
```

`boot` is for `DefineSequence`. Every player needs the mod, because their own computer cooks the graph. An older Kiln
does not know `from` and its cook fails, so ask for the version.

Where the graph could not be cooked, that one computer or server refuses the data rule: kiln.log says that the graph's
guid `is not a loaded keen::ObjectReference<keen::anim_graph::tool_graph::AnimationGraph2_0>`. The creature keeps the
game's graph there and moves as always, without your states.

### The keys

`from` is `"@input"`, an input that names one of the game's graphs. `add` holds your states by name (1 to 64 characters,
no `/`):

| Key | Meaning |
|---|---|
| `like` | the state yours is added beside, `State` or `Machine/State` (`Machine/State#2` for the second of two with one name): yours goes into that machine, is entered the way that one is entered and leaves the way it leaves |
| `clip` | a clip of this recipe by its key, for the same skeleton, or `"@input"` (one of the game's clips) |
| `blendIn` | seconds the fade into it takes; without the key, as for `like` |
| `loop` | without the key, as your clip is |
| `speed` | without the key, as `like` plays its clip (1 where only your clip is taken, see below) |
| `sync` | `true`: it [begins in the stride](#a-state-that-begins-in-the-stride). Both stand still while they are faded, so it has no fade unless `blendIn` gives one; the cook warns above 0.1 s |
| `comment` | for you |

A step with `from` takes no `states`, `furniture`, `layers`, `entry`, `slots`, `raw`, `flightRoles` or `feet`: all of
that is the game graph's.

### Which states a `like` may name

```
python3 tools/animcook/animcook.py graph-states 6d44ec65-6ae2-405f-9f62-12a10d721eb7
```

lists them for a graph of your game, by the names `like` takes, and says for each other state why it can't be one. A
`like` has to be a state that something asks for, by its state id or as an overlay. A state the graph goes to by itself
(the end of an attack), the first state of a machine, and a state that is entered by a number or a bool alone can't: name
the state that is asked for. The game's graphs and their ids are also in the `graphs` section of the [catalog](catalogs.md).

`cooked/<name>.graph.json` says each state's `kind`. A `state` is asked for by a `SetAnimationEvent` (which is what
`DefineSequence` makes), an `overlay` by a `SetAnimationOverlayEvent`, so it needs a sequence copied from one that has
that event.

### What your state takes over, and what not

- The way in and out, with its conditions and blend times. A condition that needs something besides the state (a bool)
  still needs it.
- Where `like` is entered from some states only (a chest opens when it is closed), yours is entered from those only. Asked
  for in another state, it begins once the graph gets to one of them. The cook names them.
- An `overlay` that is asked for again while it plays begins again. For its own hits the game often has two states and goes
  from one to the other; yours stays your clip.
- A pose that is one clip, or a clip over the upper body, is copied with its mask. Where `like` plays a blend by speed, a
  choice by gender or weapon, or a machine of its own, your state plays your clip alone, without that. The cook warns.
- Your state has one clip: it takes no `blend`.
- What else in the graph looks at `like` does not know yours: another machine with a state for the same id (a second
  `Idle`, say), a way that is open as long as `like` is asked for, a pose chosen by it. The cook names each:
  `the graph also takes X/Y when its neighbour is asked for`.
- A machine takes 34 ways in from anywhere, the game's included. When yours are more than it has left, all your states of
  that machine go into one of their own inside it, without `like`'s ways on to other states: they last until another state
  is asked for. From the game's states they all fade in as the first of them by name does. The cook warns.

### Two mods, one creature

Graphs made this way do not add up. Each is a whole graph, and a creature uses the one its template names, so of two
mods that point the same template at their own graphs only one shows its states. Where several mods want states on one
body, use the graph Kiln merges for all of them: [player states](#player-states-states-of-your-own-in-the-players-graph)
for the player, and the same with `"villagers": true` for villagers.

A copy of the villagers' graph (`402df515-5965-4b01-a17b-17d482a91af4`) is made with Kiln's own villager moves in it
(the combat and mining moves), so villagers you point at it keep them. A copy under a guid of its own, as the example
makes it, does not get the states other mods add [for villagers](#for-villagers-too): those go into the villagers' graph
alone. Point templates of your own at the copy and leave the villagers' graph to all mods.

Kiln asks the graph a template names, not the graph it was copied from (since 0.2.0-dev.33.33): a creature on a copy keeps
its points for [creature visuals](creature-attachments.md), and [villager combat](../services/villager-combat.md) and the
downed poses ask the copy which states it enters. The points are the game's slots (`HandR`): the
[named points](npc-blocks.md#named-attachment-points) of a cooked body stay with the graph they were cooked for.

### After an update

After a game update the graph is cooked again from the new game's, as [every cooked file](cooking.md) is: by the launcher,
and on a dedicated server by `kiln cook`. If the state a `like` names is gone, the cook fails with the state's name and the
names the graph has, and keeps the files of the last good cook.

A Kiln update alone cooks nothing again. A copy of the villagers' graph therefore has the villager moves of the Kiln that
cooked it; ask for a newer Kiln in the manifest, and it is cooked again.

## Player states: states of your own in the player's graph

This is about the player's **animation graph**. The game's own player states (gliding, sitting, ...) are something else:
[player-states.md](player-states.md). For a clip laid over some of the player's bones while the game's graph runs as it does
(legs from your file under the game's aim and blows), or for bones of your own, see [character-bones.md](character-bones.md):
it changes no graph.

The player is animated by one graph of the game's: a set of state machines in which each state plays a clip, and the game
moves to a state when a sequence (an attack, a guard, a cast) asks for it. A weapon of your own that swings, guards or casts in
its own way needs states of its own in that graph. List them in `assets/player-states.json` or call
`PlayerAnimStates.Define` in your mod's `OnBoot`. Each state is placed **like** a state of the game's.
Kiln adds the states of every enabled mod to the game's graph when the game starts.

### The file

`<mod>/assets/player-states.json` (a whole mod to copy: `mods/samples/PlayerStates`, a sword whose first attack, heavy attack
and guard are states of its own, with their clips written by a script):

```json
{
  "format": 1,
  "states": {
    "cinder-slash-1":  { "clip": "cinder_slash_1", "like": "Attack_Sword_Shield_01" },
    "cinder-slash-2":  { "clip": "cinder_slash_2", "like": "Attack_Sword_Shield_02", "blendIn": 0.12 },
    "cinder-uppercut": { "clip": "cinder_uppercut", "like": "SM_Attack_Sword_Shield_FullBody/Attack_Jump_Uppercut", "speed": 1.1 },
    "cinder-guard":    { "clip": "cinder_guard", "like": "Block_FullBody", "loop": true },
    "cinder-cast":     { "clip": "cinder_cast", "like": "Staff_Cast_U_Shoot" }
  }
}
```

| Key | Meaning |
|---|---|
| the state's name (the key) | 1 to 64 characters, no `/`, upper and lower case differ, unique in the mod |
| `clip` | a clip of your mod's cook, by its key in the recipe's [clips](#clips) step; or a clip's GUID written out (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`), one that the game or another mod serves |
| `like` | the game's state yours is placed like (its **neighbour**): its name, or `Machine/State` when several machines have a state of that name |
| `blend` | a pose only, instead of `clip`: clips mixed by numbers your mod sets while the pose runs ([a pose that follows numbers](../services/playeranim.md#a-pose-that-follows-numbers)). Known to work up to 4 deep (the game's own graphs go 3 deep); 5 to 8 deep warn and still merge. Deeper than 8 the state is refused: every mod's poses share the player's one graph, each blend inside a blend stacks one pose more in the game's 131,072 bytes, and the game does not check the end. Since 0.2.0-dev.33.28 |
| `blendIn` | seconds to blend into your state, 0 or more (known to work from 0 to 5; longer blends warn and still merge). Default: the neighbour's; none with `sync` |
| `kind` | Set to `"pose"` for a whole-body pose that plays until your mod ends it. Use a supported full-body neighbour in `SM_Main` for `like`, such as `Parry_FullBody`. Omit `kind` for ordinary states. |
| `loop` | A pose defaults to `true`. With `false` it plays once and holds its last frame ([a pose that plays once](../services/playeranim.md#a-pose-that-plays-once)), since 0.2.0-dev.33.28. Other states default to the clip's own loop flag. |
| `timed` | a pose only: `true` places the clip by the server's clock, so every screen shows the same place of it. Always so with `"loop": false`. Since 0.2.0-dev.33.28 |
| `sync` | a pose only: `true` takes over the place in the stride. While two poses are faded neither moves on, so it has no fade unless you give it a `blendIn` ([a pose that keeps the step](../services/playeranim.md#a-pose-that-keeps-the-step)). Not with `timed` or `"loop": false`. Since 0.2.0-dev.33.31 |
| `speed` | how fast the clip plays, above 0. Default: the neighbour's, which is 1 in every state of the game |
| `villagers` | `true`: the state goes into the villagers' graph as well ([for villagers too](#for-villagers-too)). Since 0.2.0-dev.33.33 |

Strict JSON: no comments, no trailing commas, no key twice, no key outside the table. The mod's id comes from its
`kiln.mod.json`; the file has none. Schema: `schema/player-states.schema.json`.

### `like`: where your state goes

Your state goes into the neighbour's machine and takes the neighbour's part in everything around it:
- it is entered and left as the neighbour is: the same blend times, the same ways out to other states (after a dodge roll, the
  same cancel into the dodge attack), and back to rest when an overlay ends;
- it plays your clip as the neighbour plays its own: the same layer and bone mask (a guard like `Block_FullBody` plays over the
  legs that keep walking while you block);
- wherever the game lists the neighbour (the lists that open its machine, reset the upper body, or switch off foot placement),
  your state is listed too.

The neighbours that load. The names are the game's; all of them are in the `graphs` section of the [catalog](catalogs.md),
and `PlayerAnimStates.FindGameStates` (below) finds them.

| Machine | What it plays | States you can name | Kind |
|---|---|---|---|
| `SM_Attack_Unarmed_FullBody` | unarmed attacks | every state (2) | `state` |
| `SM_Attack_Sword_Shield_FullBody` | melee attacks of the sword-and-shield family | every state (8) | `state` |
| `SM_Attack_Hammer_FullBody` | melee attacks of the hammer family (its states include axe attacks) | every state (16) | `state` |
| `SM_Attack_Greatsword_FullBody` | melee attacks of the greatsword family | every state (12) | `state` |
| `SM_Attack_Dual_Daggers_FullBody` | melee attacks of the dual-dagger family | every state (13) | `state` |
| `SM_Jump_Attack_FullBody` | the attack out of a jump, in three parts | `Jump_Attack_Start_FullBody`, `Jump_Attack_Loop_FullBody`, `Jump_Attack_End_FullBody` | `state` |
| `SM_Main` | the whole body | `Block_FullBody` (the guard), `Parry_FullBody`, `DodgeRoll_FullBody`, `Dodge_Attack_FullBody` (the attack out of a dodge), `Sneak_Attack_FullBody`, `Attack_Skill_Kick_FullBody` (the kick) | `state` |
| `SM_Attack_Staff_FullBody` | staff attacks of the whole body | every state (4) | `state` |
| `SM_Attack_Wand_FullBody` | wand attacks of the whole body | every state (2) | `state` |
| `SM_Staff_Overlay` | staff casts, channels and reloads, over a body that keeps moving | 12 of its 14 states | `overlay` |
| `SM_Wand_Overlay` | wand casts and reloads | 5 of its 6 states | `overlay` |
| `SM_Ground_Bow_Overlay`, `SM_Air_Bow_Overlay` | bow shots and reloads, on the ground and in the air | 4 states each | `overlay` |
| `SM_Ranged_Attack_Additive` | bow shots and reloads while sneaking | `Bow_Sneak_Shoot`, `Bow_Sneak_Reload`, `Bow_Sneak_Reload_Fast` | `overlay` |

Refused, each with its reason:
- `Idle_Block` and `Move_Block`: the legs while blocking, chosen by how the player moves, never by a sequence. A guard of your
  own is like `Block_FullBody`.
- The `DoNothing` of an overlay machine: the rest state every cast or shot goes back to; nothing enters it.
- `Ground_Bow_Overlay`, `Staff_Overlay` and `Air_Bow_Overlay` in `SM_Ranged_Attack_Additive`: each holds a whole machine. Name
  one of that machine's states.
- `Attack_Magic_Wand_01_bis`: no overlay of its own; the game enters it only from `Attack_Magic_Wand_01`.
- `Staff_Channel_U_Loop`: entered on two overlays, not on one of its own.
- Every state of the other machines (walking, swimming, climbing, tools, ...).

### How a sequence enters your state

Each of your states has a GUID, made from your mod's id and the state's name: UUIDv5 of `<mod>:state:<name>` in Kiln's
namespace, the same rule as `BlockIds.Derive(mod, "state", name)` and `PlayerAnimStates.GuidOf(mod, name)`. A sequence names
that GUID:
- kind `state` (the state takes over what the body does): in a `SetAnimationEvent`, as `animationName`;
- kind `overlay` (the state plays over whatever the body does, a cast while walking): in a `SetAnimationOverlayEvent`, as
  `overlayName`.

The kind follows from the neighbour's machine (the table above), and `cooked/player-states.json` lists it. A sequence of your
mod that sets the event plays your state; the proof runs below used copies of the game's own sequences with the GUID changed.
The graph compares a number made from the GUID (FNV-1a-32 of its 16 bytes): a name whose number the game already uses is
refused, and another name fixes it.

### For villagers too

Since 0.2.0-dev.33.33. The game's villagers on the player's skeleton use one graph of their own, not the player's. With
`"villagers": true` (in code, `Villagers = true` in `Define` or `DefinePlayerPose`) Kiln adds your state to that graph too, on
every machine that has your mod, over its own merge of the player's combat moves into it
([villager-moves.md](../services/villager-moves.md)). That merge runs when one state asks for it, also in a start without a
fighting villager.

`like` is looked up in the villagers' graph on its own, and that graph has less than the player's:

| `like` | For villagers |
|---|---|
| a state of `SM_Attack_Unarmed_FullBody`, `SM_Attack_Sword_Shield_FullBody`, `SM_Attack_Greatsword_FullBody`, `SM_Attack_Hammer_FullBody` or `SM_Attack_Dual_Daggers_FullBody` | the same place |
| `Block_FullBody` | the same place; `SM_Main/Block_FullBody` names it too |
| a pose like `Parry_FullBody` | beside the villagers' hit state: they have no parry |
| a supported staff, wand or bow state or overlay present in both graphs | the same place since 1.0. The built-in shots need no added state. |
| jump attack, dodge, sneak attack, kick, overlays missing from the villager graph | refused for villagers. The player's graph still takes them. |

The [eight crafters with separate skeletons](../services/villager-moves.md#the-eight-crafters) receive the built-in combat moves.
`Villagers = true` adds your own states only to the shared graph on the player skeleton.

An attack, a guard and a pose, whole. `assets/player-states.json`, with three clips of the mod's own cook:

```json
{
  "format": 1,
  "states": {
    "war-shout":  { "clip": "shout", "like": "Attack_Sword_Shield_01", "villagers": true },
    "high-guard": { "clip": "guard", "like": "Block_FullBody", "loop": true, "villagers": true },
    "kneel":      { "clip": "kneel", "like": "SM_Main/Parry_FullBody", "kind": "pose", "villagers": true }
  }
}
```

A villager plays a state as any creature does, through a sequence the mod declares in `OnBoot`. `RequestPose` is for players only.

```csharp
public sealed class VillagerMovesMod : Mod
{
    private const string Id = "my-mod";

    // How long each one lasts when nobody ends it before: the shout as long as its clip, the others up to an hour.
    public override void OnBoot(BootContext boot)
    {
        ActorAnimations.DefineSequence(boot, "war-shout", PlayerAnimStates.GuidOf(Id, "war-shout"), TimeSpan.FromSeconds(1.4));
        ActorAnimations.DefineSequence(boot, "high-guard", PlayerAnimStates.GuidOf(Id, "high-guard"), TimeSpan.FromMinutes(5));
        ActorAnimations.DefineSequence(boot, "kneel", PlayerAnimStates.GuidOf(Id, "kneel"), TimeSpan.FromHours(1));
    }

    // On the server tick. The lease ends the guard or the pose (ActorAnimations.Release); without one, Reason says why.
    public static AnimationRequest Show(Villager villager, string name)
    {
        if (PlayerAnimStates.Find(Id, name) is not { } state) return new(null, $"{name} is no state of {Id}");
        if (state.VillagerStatus != PlayerAnimStateStatus.Live) return new(null, state.VillagerReason);
        // a data rule can give a villager another graph: ask the one he uses
        if (villager.AnimationGraph is { } graph && !graph.Enters(state.Id)) return new(null, $"{graph.DisplayName} does not have {name}");
        return ActorAnimations.Play(villager.Entity, name);
    }
}
```

- **Status.** `PlayerAnimStates.Find(mod, name)` gives `Status` for the player's graph and `VillagerStatus` with
  `VillagerReason` for the villagers'. One can be live and the other refused.
- **It plays the move and nothing else.** A hit, a parry or a block that stops damage is the sequence's or the fight's, not the
  state's. The game's own actions come first, and a villager on the ground stands still while a sequence plays. Kiln's fighting
  villagers choose from their own moves ([villager-combat.md](../services/villager-combat.md)).
- **`timed`, `"loop": false` and `blend`** work as for a player's pose. Declare such a pose's sequence with
  `DefineTimedSequence` when it is `timed` or plays once, and set a blend's numbers with
  `ActorAnimations.HoldGraphInput(villager.Entity, ActorAnimations.GraphInputId("<name>"), value)`.
- **`sync`** carries the stride from one of your poses to the next on a villager. From the villager's own walk it does not: that
  change is the game's, with its own short fade.
- **Which graph.** `Villager.AnimationGraph` is the one a villager uses, or null when Kiln cannot tell.
  `PlayerAnimStates.VillagerEnters(id)` asks Kiln's merged graph only.
- **Room** is the villagers' graph's own: states are taken in mod and name order, whatever the load order, and the ones left out
  are named in kiln.log.
- **Joining.** The state changes the villagers' graph, so server and players need the mod alike, as for player states. A player
  without it is told that the server's villager animations don't match and to join with the same mods.
- **A mod that replaces the villagers' graph** (`402df515-5965-4b01-a17b-17d482a91af4`) with a copy of its own and these states
  go together: Kiln adds them to that copy where its moves fit it, or are in it already ([villager-moves.md](../services/villager-moves.md#the-villager-graph)).

### The clip

- It is made for the player's skeleton (102 joints). The merge compares it with the neighbour's own clip and refuses a clip of
  another skeleton.
- It is served: cooked by your mod and listed in `assets/assets.json` (`--update-manifest`), or a GUID the game or another
  enabled mod serves.
- It is blended in and out where the neighbour's clip is, with the neighbour's blend times: start and end it in poses of the
  same family as the neighbour's (an attack from the combat stance and back to it, a guard held up), or the blends show.
- For an overlay and for a block, your clip plays in the neighbour's layer, under its bone mask: the arms of a cast, the guard
  over the legs. The rest of the body plays what the game plays.
- Its length, loop, root motion and events are the clip's own.
- A clip sampled from a glTF writes every joint it does not animate at the skeleton's bind pose, so a full-body state built from
  an arm motion alone shows the body standing stiff while the arm moves. To keep the body moving, make the state's clip `from` the
  game clip of its `like` and blend your own motion in by `bones` (`j70` to `j74` for the sword arm: upper arm, forearm and hand
  with their twist joints): the body, the other arm, the grip, the root motion and the events stay the game's.
  `mods/samples/PlayerStates` and `mods/samples/WeaponMoves` do it; `mods/samples/check_player_clips.py` decodes the cooked clips
  and checks that no joint the game clip moves is left at the bind pose.

### Checking it

```
python3 tools/animcook/animcook.py player-states assets/player-states.json
```

checks one file against the player's graph of the installed game: each state live, or refused with its reason (exit code 1
when one is refused). `--graph FILE.bin` gives it a graph to check against; with neither a game nor `--graph` it checks the
file's shape and names only and says what it could not check.

The cook checks it too: `animcook.py recipe assets/cook.json` with a `player-states.json` beside the recipe checks it after its
own steps (so your clips exist), prints one line per state, writes `cooked/player-states.json` (per state its `guid`, `id`,
`kind`, `machine`, `like`, `status` and `reason`) and fails when a state is refused. A recipe without the file cooks as
before.

```
python3 tools/animcook/animcook.py player-graph --mod DIR [--mod DIR ...] --out DIR
```

merges the states of several mods into the game's graph as the game does at boot, and writes the graph
(`player-graph.bin`) and its report (`player-graph.report.json`) into `--out`. The graph is made from the game's files, so
`--out` may not be inside a git work tree.

### At boot

When the game or the server starts, Kiln reads the player's graph once, adds the states of every enabled mod, and serves the
result for the whole run, on the server and on every player's game: the same mods with the same cooked clip resources give
the same graph, byte for byte. If no mod supplies states in `player-states.json` or declares states or poses in
`OnBoot`, Kiln skips the player merge and keeps the game's graph. Kiln can still read type layouts for animation playback
when the game's resources come up. If the start includes villager combat bodies, the villager merge also reads the
game's own player graph. Kiln leaves out any state it cannot load and loads the rest. `PlayerAnimStates.Find` gives
the reason. A merge that cannot be proven on the installed game (a game update changed the format) serves nothing: the
game's graph stays. A state already refused for its own reason keeps it; only the remaining states are reported
unavailable.

What kiln.log says, one of these per start (when only `OnBoot` states or poses define states, the second line comes first and the
merge's own line follows it), and a warning line with the reason for each refused state:

```
playeranim: 3 state(s) of 1 mod(s) merged into the player's graph: 3 machine(s), 437260 -> 438620 bytes, 67 ms (types 4.7, clip facts 0.1, merge 62.4, put 0.1), hash b92020749983197c
playeranim: no mod defines a player state in a player-states.json: the game's graph is untouched unless a mod defines a player state or pose in OnBoot
playeranim: no player state could be merged (1 refused): the game's graph is untouched
playeranim: off: <reason>: the game's graph is untouched, 3 state(s) unavailable
```

The same, with every state's status and reason, is in `<game>/kiln/data/playeranim/status.json`. The service is
`kiln.playeranim`; `"enabled": false` in `<game>/kiln/config/playeranim.json` turns it off (the game's graph is served,
`anim.player_states` is unavailable, and no mod's player states are read, so `PlayerAnimStates.Find` returns null).

### Your manifest, and joining a server

`kiln.mod.json` has to state both keys, written out:

```json
"side": "both", "clients": "mod"
```

The server plays every player's graph and every player's game draws it, so your mod has to be on both. Without both keys
every player state of the mod is refused with that reason. With them, a player without Kiln, or with Kiln but without your
mod, cannot join a server that runs it unless the server sets `modSync` to `off` ([network.md](../network.md#join-handshake-and-mod-sync),
[manifest.md](manifest.md#clients)). A player whose player graph differs from the server's (another version of your mod, other
mods with player states) is refused at join too, also with `modSync` set to `warn`.

**A dedicated server needs the cooked player clips too.** Install the same mod versions, `assets/player-states.json`,
`assets/assets.json`, and every cooked clip resource those states use on the server and every client, including root motion
and sequence resources when present. Run the mod's cook against the installed game on each machine before starting; merely
importing a mod in the launcher or copying its source files does not cook it. Keep game-derived cooked output local, not in
a distributed mod archive. A missing clip refuses its states; if clients have it and the server does not, their graph hashes
differ and the join check refuses them. This is different from a held model's visual animation graph, which a dedicated
server does not run ([models.md](models.md#on-a-dedicated-server)). Player states are evaluated by the server.

On the server, cook against the server's own folder: `kiln cook <mod folder> --game <server folder>` (the folder with
`enshrouded_server.kfc`). It needs Python 3.14 (or an older Python 3 with the `zstandard` package) and the Kiln source: set
`KILN_REPO` to a Kiln checkout (the cook tools are its `tools/`). The cook makes everything a server uses: the clips with their root motion and sequences, skeletons, graphs and
visual templates, and it checks your player states against the server's player graph. It skips the model steps (a server has
no models; only a game client draws them), one line each:

```
step 5 model moves_blade_anim: skipped on a dedicated server: only a game client draws it
```

The cook leaves `assets/assets.json` as the mod ships it: the skipped models' entries stay in it unmarked, and kiln.assets
on a server skips a model's entries by their type, with one line (`… entries for clients only, skipped on this server`). The
cook of 0.2.0-dev.26 marked them `"side": "client"` in the server's copy instead, which made that copy another file than the
clients'; a cook takes such a mark out again. So outside `assets/cooked` a mod cooked on a server is the same as one cooked
in a player's game, and the hash a server advertises for it (its identity, which leaves `assets/cooked` out) is the one the
player's game has ([dedicated-servers.md](../dedicated-servers.md)). A resource the server's files should have and do not (a
game update) still stops the cook, as on a client.

You can also copy the cooked files instead of cooking on the server, when the server and the clients run the same game
build: the same Enshrouded update on both (`game.version` in `cook-report.json` names the build a cook read). Cooked from a
server's and a client's files of build 1287369, the WeaponMoves and PlayerStates samples gave byte-identical clips,
skeleton, graph, `cooked/clips.json` and `cooked/player-states.json` (neither sample has root motion or events, so those
were not compared); only `cook-report.json` differs (the game's path, its exe and the side), and nothing at boot reads it.
A copied client folder also holds the models; a server skips them by their type.

### From C#

`Kiln.PlayerAnim`, the static class `PlayerAnimStates` (both sides, any thread):
- `Find(mod, name)`: your state as a `PlayerAnimStateInfo`, with its GUID, id, kind, machine, `Status` (`Live`, `Refused`,
  `Unavailable`) and `Reason`;
- `FindGameStates(name)`: the game's states of that name, with their machine, kind and the ids that enter them;
- `GuidOf(mod, name)`: a state's GUID, by the rule alone;
- `Graph` and `GraphHash`: which graph this side serves; `VillagerGraph`, `VillagerGraphHash` and `VillagerEnters(id)`, the
  same for the villagers' graph, and `AnimationGraph(guid)` for any graph resource (since 0.2.0-dev.33.33);
- the capability is `anim.player_states`: `Capabilities.Is("anim.player_states")` says whether player states work on
  this game build, `Capabilities.Why` says why not, and a mod that cannot do without them can name it under `features` in
  its `kiln.mod.json` (it is then not loaded where they are off, with the reason in kiln.log);
- `Define(PlayerAnimState)` in your mod's `OnBoot` (`"boot": true`): the same definition as an entry of the file, checked
  at once and staged for this start's merge (`Pending`); `Find` after the merge says whether it is live, or why not. A
  state of the same name in the file wins. Outside your `OnBoot` it returns `Refused` and keeps nothing
  ([player animation](../services/playeranim.md#a-state-from-onboot)).

For a [looping player pose](../services/playeranim.md#looping-player-poses), you can instead call
`PlayerAnimStates.DefinePose(boot, name, clip)` during `OnBoot` with `"boot": true`. The server and clients
need the same mod and boot graph. Check the served state with `Find` after boot. On the server tick, call
`PlayerAnimStates.RequestPose(player, name)` and keep the returned lease until you release it with
`ActorAnimations.Release`. Reloading the mod cannot change the running graph.

### Limits

- **You cannot override the player graph: Kiln refuses it.** The key is GUID `21319e83-5087-4fff-8795-22997843649e`,
  type `keen::anim_graph::runtime_graph::AnimationGraphResource2_0`, part 0. Only kiln.playeranim serves it: it merges
  every mod's `assets/player-states.json` and `OnBoot` states into the game's graph once at boot and pins the result for the session.
  `Assets.Override` and `Assets.Register` with that key throw `ArgumentException` and put nothing. A `resource` entry
  for it in `assets.json` (or through `Assets.LoadManifest`) is refused at boot, and kiln.log names the key and your
  mod's folder: `assets: <mod folder>: resource <file>: refused: 21319e83-5087-4fff-8795-22997843649e:keen::anim_graph::runtime_graph::AnimationGraphResource2_0:0
  is the player's animation graph, reserved for kiln.playeranim (...)`. A field change through `ReflectedResource.Set`
  comes back not `Ok`, and `Assets.RemoveResource` leaves the graph as it is. This holds for every mod, with player
  states or without, and also when kiln.playeranim is off or has nothing to merge (the game's own graph stays then).
  The reason: replacing the graph after boot would make the graph hash Kiln reports wrong, and replacing it while a
  player exists can end the server. Define states in `assets/player-states.json` or in `OnBoot` instead.
- **No hot reload.** A change (to the file, to a state defined in `OnBoot`, to the set of enabled mods) applies from the next start of the game
  or server: a player graph served while a player's graph runs ends the server, so the graph, and every clip a served state
  plays, stays as it was at boot. A mod with player states that is unloaded or reloaded while the game runs keeps its states
  and their clips in the game, and kiln.log says so (`playeranim: mod <id> was reloaded: its player states stay as they were
  at this start; a change to them applies from the next start`). The same line appears for every mod with
  player states when the game or server shuts down, where it means nothing. Don't register a resource from code under the GUID of a
  clip one of your states plays: nothing stops it, and the clip would change under the running graph.
- **34 ways in per machine.** A machine holds 34 global transitions (one per state that can be entered from any state), and
  the game's own take many of them. A full-body machine that would go past 34 takes all of its mod states into nested
  machines of up to 34 states each (a machine inside one state of the machine). When its free ways in are too few for that,
  each of them holds up to 34 such machines, a second level (since 0.2.0-dev.33.31). An overlay machine does not nest: it
  has room for 21 (`SM_Staff_Overlay`), 30 (`SM_Ground_Bow_Overlay`), 30 (`SM_Air_Bow_Overlay`), 28
  (`SM_Ranged_Attack_Additive`) and 29 (`SM_Wand_Overlay`) states across all mods, and the states past that, in order of mod
  id and then state name, are refused.
- **`SM_Main` has six free ways in.** Six states like its states load as they are; with a seventh, all of its mod states
  nest, and a nested state loses the neighbour's ways out to other states: a mod's dodge roll then no longer cancels into the
  game's dodge attack. Nested, the six take 6 x 34 = 204 states on one level and 6 x 34 x 34 = 6,936 on two.
- **The graph as a whole has an end too.** The game counts a graph's state machines and saved poses up to 255, and the
  player's own graph has 81 today: the nested machines of all mods share the 174 left, which is room for about 5,700 nested
  states. What is past that, in the machines' order in the graph and then by mod id and state name, is refused, each state
  with its reason.
- **Every state costs memory, once per player.** The game keeps the animation of all players, villagers and creatures in one
  block of a fixed size: 25 MiB on a client and 44 MiB on a server, 8 MB of either taken from the start. A player takes about
  0.6 MB of it without mods. 250 mod states add about 0.04 MB to every player, 480 add 0.24 MB, 2,000 add 0.8 MB and 5,700
  add 2 MB (worked out from the game's code, not measured). Since 1.0 Kiln adds memory when the block is full:
  [Room for animated bodies](#room-for-animated-bodies-since-10).
- **More states can move others** to another nested machine at a later start. State ids stay, and nothing needs doing. A
  nested state's own `blendIn` counts when the state before it sits in the same nested machine; coming from anywhere else,
  the fade takes the length of the way in of one neighbour: the `like` of the first state in the machine it goes into, not
  always its own. Poses with `sync` have nested machines of their own; the way into one takes the shortest `blendIn` in it.
- **One clip for every weapon.** The game picks the clip of a jump attack or a guard per weapon family; your state plays its
  one clip for every weapon.
- **No way from one mod state to another** but the next sequence: your states copy the game's transitions, never each
  other's, so a mod's dodge roll cancels into the game's dodge attack and not into a mod's.
- **No twin for a second wand cast.** A second cast of your wand state started before the first has ended continues the
  clip instead of restarting it; after the first has ended it plays from the start.
- **Unarmed states don't chain back.** The unarmed attacks are entered only from each other, so a state like
  `Attack_Unarmed_01` goes on to `Attack_Unarmed_02` but not straight on to `Attack_Unarmed_01`.
- **Game updates.** A neighbour the game renames or removes refuses the states that name it; a format the merge cannot prove
  on a new game build turns all player states off, and the game's own graph stays.

### Room for animated bodies (since 1.0)

Players, creatures and villagers share a fixed heap in each world. A failed allocation can leave a body still or end the
game. These estimates for player bodies come from the game code. Nobody has measured them in a running game.

| States of mods in the player's graph | One player's body | On a server (44 MiB) | On a player's screen (25 MiB) |
|---|---|---|---|
| none | 0.60 MB | 63 | 30 |
| 480 | 0.83 MB | 45 | 21 |
| 2,000 | 1.38 MB | 27 | 12 |

A creature costs what its own graph and skeleton need, so ask instead of guessing (below).

**When Kiln adds memory.** Mods with player states, villager states, animation graphs or higher limits request growth for
worlds opened after the request. An existing store keeps its policy until it closes. With no request Kiln leaves new stores
alone. The normal steps start at 32 MiB and double up to 256 MiB. The size of a request and available memory can change
the step. Kiln returns the extra memory when the heap closes.

Each process handles its own stores. A 33.x client joining a 1.0 server keeps its 25 MiB display heap. A 1.0 client on a
33.x server can request growth locally. Neither limit changes the join requirements. Only client 27410447 and server
27410843 have been checked in code. If growth is off after a request, `AnimatedBodies.OffReason` explains why.

**When a mod only spawns many of the game's own creatures,** nothing asks by itself. Ask with the
[limits registry](registries/limits.md): `animatedBodyMemory` in bytes, and `animatedBodies` for more than 2,048 bodies in one
world.

**Read it.** `AnimatedBodies.Read` gives one world's room, and `AnimatedBodies.Kinds` what one body of each kind costs:

```csharp
[Command("bodies", Description = "Room for animated bodies on this server")]
public void Bodies(CommandContext ctx)
{
    if (AnimatedBodies.Read(WorldKind.Server) is not { } store)
    {
        ctx.Reply(AnimatedBodies.Room == AnimatedBodyRoom.Off
            ? $"Kiln adds no room here: {AnimatedBodies.OffReason}"
            : "No watched server store is open");
        return;
    }
    ctx.Reply($"{store.Bodies} of {store.Places} bodies, {store.UsedBytes >> 20} of {store.RoomBytes >> 20} MiB " +
              $"(the game's own {store.GameBytes >> 20}), at most {store.PeakBytes >> 20}, {store.Refused} failed requests");
    foreach (var kind in AnimatedBodies.Kinds(WorldKind.Server))
        ctx.Reply($"{kind.Count} on graph {kind.Graph}: {kind.BytesEach >> 10} KiB each");
    foreach (var source in AnimatedBodies.Sources())
        ctx.Reply($"{source.Mod} brings {source.What}");
}
```

`WorldKind.Server` answers on a server and in a hosting player's game, `WorldKind.Client` and `WorldKind.Prediction` in a
player's own game. `Room` describes new stores. A late request can yield `Grows` while `Read` still returns null. After
withdrawal, `Read` can still see a store opened earlier. `Kinds` scans every occupied record and estimates memory from its
pointers. Counts can change during a read. Use it occasionally. `Sources` lists current state and graph requests.

**When memory runs low.** After peak use reaches 85% of the original heap, Kiln logs a sample of up to 256 bodies on a
world tick. Several expansions can appear in one report. The peak includes the check for extra places at creation.
`Refused` counts failed allocation requests. Some failures leave a body still. Others can end the game even when Windows
reports free memory. Across all body heaps Kiln can borrow one piece of up to 4 MiB from the reserve.

**Other limits.** A world starts with 2,048 places. `limits.animatedBodies` requests more, up to the 16-bit limit of
65,535. Each place takes a 4,048-byte record. Kiln warns about untested increases and keeps the original count if the
larger array cannot fit in one allocation. Prediction keeps eight places. On screen the separate 8 MiB joint buffer holds
about 1,700 models with the player's 102 joints. A model without room there may be skipped.

Growth and higher counts still need in-game testing.

### Status

**Proven on a dedicated server.** Lab server svn 1287369, a spawned `1_Player` (the game's player character) with no client
behind it, the right hand's slot (`HandR`) read from the server every 2 steps (both hands for the staff, wand and bow cases),
the merged graph served in place of the game's as an
override, sequences copied from the game's with the event's GUID changed. "Control" is the same run with the game's own
graph:
- A state like `Attack_Sword_Shield_02` playing the hammer's `Attack_Heavy_01` clip. Control: the state's id reaches the
  graph, the hand moves at most 0.22 m and stays 0.569 m on average from the game's own state with that clip. Merged: the
  hand moves 1.20 m and stays 0.116 m on average from it; the same game sequence on two players differs by 0.05 m. The game's
  own states still enter, a second player spawned later behaves the same, and the game's log is the same with and without
  the merged graph.
- Entered, each in its own graph and run: a state like `Block_FullBody` (with the game's own guard clip it gives the game's
  block pose within 0.019 m; the game against itself, 0.015 m), a state like `DodgeRoll_FullBody`, 30 states nested beside a
  hammer state (the first, a middle and the last), and `SM_Main` with 7 nested states.
- Staff, wand and bow states (the overlays set by edited copies of the game's casts), the hands' mean distance to the game's
  own state with the same clip:

  | A state like | Control | Merged | The game against itself |
  |---|---|---|---|
  | a staff overlay state | 0.53 m | 0.17 to 0.25 m | 0.22 m |
  | a wand overlay state | 0.67 m | 0.13 m | 0.09 m |
  | a bow overlay state | 0.30 to 0.36 m | 0.07 to 0.12 m | 0.14 m |
  | a staff full-body state | 0.37 m | 0.035 to 0.042 m | 0.10 m |

  The staff overlay case is the weakest: its two shoot clips are hard to tell apart in its 0.4 s window, and it rests on the
  hands moving 1.1 to 1.2 m merged against 0.28 m in the control. `SM_Staff_Overlay` filled to its 21 states: the first and
  the last enter. Each overlay state goes back to the rest state when its overlay ends, and the game's casts still play.
- A player graph served while a player's graph runs ends the server; served before any player exists, it is used.
- The service itself, from the committed lab test (`mods/tests/player-anim-test/run.py`, one server start per scenario,
  authored clips cooked on the lab machine): each of a mod's states is `Live` and entered, and the pose follows its authored
  clip within 0.08 m where the same sequence on the game's graph is 1.2 to 3.0 m off; a guard like `Block_FullBody` with the
  game's own guard clip gives the game's block pose within 0.003 m; the game's own states play as without mods (0.008 to
  0.068 m; two boots of the game's graph differ by 0.136 m); two mods' seven states all load, each plays its own clip, and
  the served graph's hash is the one `animcook.py player-graph` gives for the same folders; removing one mod gives the other
  mod's graph alone; a wrong `like`, a clip of another skeleton and a manifest without `clients` are each refused with their
  reason while the other states load; with the merge switched off the game's graph is served and every state is
  unavailable; with no mod, nothing is put; a state id no state has leaves the pose where it is; a mod unloaded, loaded
  and reloaded keeps its state playing. Ten boots with seven states: the merge takes 80 ms on average (worst 167 ms, on a
  loaded machine), and the time from process start to the world running is the same with and without player states (13.4 s
  against 13.5 s).

**Proven offline.** `python3 -m unittest discover -s tools/animcook/tests` (no game) checks each rule of the merge and each
refusal on a small graph, and each test was checked to fail with its rule broken. `tools/animcook/tests/game_playergraph_check.py`
runs the merge on the game's own graph: a state beside each of the 94 neighbours, every refusal, two mods in both orders
giving the same bytes, nesting, a full overlay machine. Kiln's native merge gives the same bytes and the same report as
animcook's for every kind of neighbour (`native/services/playeranim/tests/run.sh`, 369 checks: 63 merge cases, 82 definition
cases, 160 generated graphs, and the game check's scenarios on the game's own graph). In C++ on the game's graph, merging a
state beside every neighbour takes 24 to 32 ms.

**Not proven:** anything a client draws, a second player seeing a mod's state, root motion of a mod's clip moving the body,
and a player who joined (every run used a `1_Player` with no client behind it). An overlay state entered through a sequence
copy made with Kiln's content service has not run either (the runs served edited copies of the game's casts as resources).
The guided checks for a real client are in the sample, `mods/samples/PlayerStates` (seven `[ClientCheck]` methods, built,
not yet run).

## Skeleton output for mesh tools

A tool that binds a mesh reads either of these, not the binary.

**From Python**, `tools/animcook/anicook/skeleton.py`:

```python
sk = skeleton.from_gltf("src/golem.glb")       # or load_sidecar("cooked/golem.skeleton.json")
sk.names, sk.parents                           # joint order is the one clips and vertex weights must use
sk.rest                                        # (translation, rotation xyzw, scale) per joint, parent-relative, game space
sk.joint_of_node(gltf_node)                    # None when the node is no joint: map skins[i].joints through this
sk.hierarchy_hash, sk.name_hashes
```

**From anything else**, `<name>.skeleton.json`:

```json
{ "format": 1, "tool": "animcook", "guid": "...", "source": "src/golem.glb", "hierarchyHash": "0x...",
  "joints": [ { "index": 0, "name": "root", "parent": null, "nameHash": "0x...", "translation": [0,0,0], "rotation": [0,0,0,1], "scale": [1,1,1] } ] }
```

tools/modelcook binds meshes to a recipe's `skeleton` step without the sidecar: see [Skinned models](models.md#skinned-models). The sidecar exists only after the `skeleton` step ran, so any other
tool should run after it. The compiled form's
`skinToJointMatrices` are the inverse of the chained rest pose, columns x, y, z, so a mesh's inverse bind matrices have to agree
with it after the same mirror on X.

## Tools

```
python3 tools/animcook/animcook.py recipe assets/cook.json [--update-manifest] [--check]   # what `kiln cook` runs
python3 tools/animcook/animcook.py info FILE.glb                                           # its armatures and animations
python3 tools/animcook/animcook.py clip cooked/clip_idle.bin                               # a cooked clip, decoded
python3 tools/animcook/animcook.py player-states assets/player-states.json                # player states against the game's graph
python3 tools/animcook/animcook.py player-graph --mod DIR --out DIR                        # the merged player graph, outside git
python3 tools/animcook/animcook.py graph-states GUID                                      # the states a graph step's "like" may name
python3 tools/kfc/kfc.py graph GUID                                                        # a game graph, readable
python3 -m unittest discover -s tools/animcook/tests                                       # needs no game
python3 tools/animcook/tests/game_retarget_check.py                                        # retargeting on the game's clips
python3 tools/animcook/tests/game_playergraph_check.py                                     # the player-state merge on the game's graph
python3 tools/animcook/tests/run_blender_check.py                                          # needs Blender
```

A cook needs no installed game, unless a recipe names one of its resources; the type layouts are bundled and compared with the
game's when there is one.

## Manual checks

These need your eyes in the game client. They deploy Kiln into your game folder and run on a local world, so the steps back up
your saves first.

**1. A cooked clip plays** (the Vukah's idle, its head turned 30 degrees):

```
python3 tools/animcook/samples/clip_override.py --check head
dotnet build mods/tests/clipcheck/ClipCheck.csproj -c Release -o /tmp/clipcheck
tools/client/client.sh backup-saves
tools/client/client.sh deploy --real --policy any --mod /tmp/clipcheck
```

Start the game and load a local world. Once in the world, with `<game>` your Enshrouded folder:

```
echo 'clipcheck spawn' > <game>/kiln/control/console/c.cmd
```

A Vukah appears 4 m from you, friendly and standing still (`<game>/kiln/control/console/c.result.json` says where).

- **Pass:** its head is tilted about 30 degrees through the whole idle, and moves smoothly, with no jump about once a second
  (those would be the clip's 63-frame segment joins).
- **Fail:** the head is untilted (the override isn't served: see `assets:` lines in `<game>/kiln/logs/kiln.log`), the body is
  scrambled, or it jumps at the joins.

**2. The mesh follows a bone** (a Fogger's arm bends away and back over its idle):

Quit the game, run `clip_override.py --check arm`, build and deploy again as above, and spawn again.

- **Pass:** the arm bends slowly away and back, and the mesh follows the bone with no spikes.

**Afterwards:** quit the game, then `tools/client/client.sh undeploy --real`.

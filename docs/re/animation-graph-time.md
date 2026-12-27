# Where a graph keeps its place in a clip [static] (server 27410843, client 27410447)

Read for "where in its clip a creature is, 0 to 1" (`ActorAnimations.TimeOf` and `ScreenTimeOf`, since mod API 0.2.80 (0.2.0-dev.33.37)). Addresses are
S (server) / C (client). The functions named here were compared instruction by instruction and are the same on both sides, so the
offsets are too. Older builds were not read. No game was started for this. The game's own function
was run outside it ("Not settled", point 2).

## Both sides play the graph

`server_update_animation_graph_2` writes `ServerAnimationGraphComponent2.animationGraphHandle`, `client_update_animation_graph_2`
the `AnimationGraphComponent2` of a client's world. Each world has its own `AnimationGraphSystem`, its own instances and its own
time: neither is replicated.

The programs only hand over inputs. `server_update_animation_graph_system` / `update_animation_graph_system` (S `0x787580` /
C `0x94de80`) evaluates: it returns a task group over the system's list of instances (`+0xa8`, count `+0xb0`), one job each
(S `0x787aa0` / C `0x94e3a0` → `speed/GraphEval` S `0x76df30` / C `0x935870`). `StepPrograms` waits for the world's queue before it
returns (docs/re/world.md), so on the world's thread, outside programs, an instance is whole.

**A graph at rest is not evaluated** (rest hash `+0x428` not 0, `+0xf52` 0, inputs unchanged): time, counter and pose stand still.

## From an entity to its instance, without a hook

The handle is the u32 at `+0` of either component: 24 bits of index, 8 bits of generation + 1. In the world's singleton
`AnimationGraphSystem`: generations (u8) at `+0x50`, compared modulo 255; instances at `+0x38`, 0xfd0 bytes each
(`@anim/LookupSlots`; `kiln.creatures` does this in `hit_shapes.cpp`).

## The instance

| offset | what |
|---|---|
| `+0x10` | base of the per-node state data |
| `+0x1b8` / `+0x418` | simulation time now / at the last evaluation, ns. The step's delta is their difference |
| `+0x420` | update counter; 0: never evaluated. Moves by one **at the end** of an evaluation (S `0x76e4df`), see "While it is evaluated" |
| `+0x480` / `+0x488` | ids of the nodes of the last update, and their count |
| `+0x4b0` | map node id to entry (S `0x76f300` / C `0x936c40`): occupancy bits `+0x8`, capacity `+0x10` (power of two), keys `+0x28`, 16-byte values `+0x40`, count `+0x54`; linear probing from `id & (capacity - 1)` |
| map value `+8` / `+0xc` | u16 index of the node's definition, u32 offset of its state |
| `+0x50c` | four 16-byte slots {node id, share, counter, valid}, only for the graph's `syncNodes`: no general source |
| `+0x560` / `+0xf70` | the graph resource's handle and the resource system. The definition is looked up for each update and given back |
| `+0xfc6` | force loop (clips only) |

## The definition

Root id `+0x88`, post-process root `+0x8c`, node count `+0xa0`, at `+0x9c` a self-relative offset to 12-byte entries, each with a
self-relative pointer at `+4` to the node: id `+0`, type byte `+4`. Node lookup: S `0x772020` / C `0x939920`; S `0x771ee0` /
C `0x9397e0` begins with the same code, so a pattern on it matches twice.

`kiln.assets`' `resource_data` gives the same bytes by the graph's GUID.

## The game's own answer

Node types 71 `RelevantAnimTimeRatio` and 72 `RelevantAnimTimeRemainingRatio` (S `0x770950` / C `0x938290`) ask
**S `0x772250` / C `0x939b50`** `float (u32 node, ctx*)` and clamp the result to 0..1; 72 is 1 minus it. The context holds the
instance at `+0` and the definition at `+0x10`. The function goes down from a node to the clip or blend that counts:

| node type | goes on to |
|---|---|
| 1 `PoseResult`, 57 `Container`, 58 `ContainerInput`, 60, 61, 63 to 70 (IK, retarget, cached poses, bone offsets) | the id at definition `+8` |
| 55 `LayerBlend`, 56 `LayerBlendCharacterSpace` | the id at `+8`: **the base, never the layer** |
| 26 `StateMachineState`, 62 `GenericFeetIKSolver` | the id at definition `+0x10` |
| 25 `StateMachine` | the id at state `+8`, the current state |
| 41 `SelectPoseByBool` | the id at state `+8` (0: the answer is 0) |
| 42 `SelectPoseByUint`, 43 `SelectPoseByParameterId` | `inputPoses[state +8]`, list at definition `+0xc` |
| 59 `PostProcessInput` | the graph's root |
| 2 `SampleAnimationClip` | ends: state `+0x18` / definition `+0xc` |
| 5 `BlendSpace_1D` | ends: state `+8` |
| 27 `StateMachineTransition` | ends: state `+8` / definition `+0x10` |
| 3, 4 (empty poses) | ends: 1 |
| all others | ends: 0 |

S `0x7717d0` / C `0x9390d0` goes the same way and also gives the clip's handle, its length and the definition's `loop`
(without the loop mode and the force loop, so it does not say whether the clip repeats). For a blend it picks one item, so
that length is not the mixed one.

The longest way in the player's graph (2,944 nodes) is 41 nodes.

## The states

Every node's state begins the same: `+0` float, the time it has run; `+4` u32, the update counter when it was last evaluated.
All 26 node evaluators on each side write that stamp before they change anything else (a pose result's: S `0x766076` /
C `0x92d9b6`).

| state | the time |
|---|---|
| `SampleAnimationClip` | `+0x18` float: seconds. Over the definition's `+0xc` (the clip's length) it is the share |
| `BlendSpace_1D` | `+8` float: **the share, 0 to 1**, one for all its clips. `+0x10` weight of the upper item, `+0x18` / `+0x1c` index of the lower and upper item (-1: none) |
| `StateMachine` | `+8`: node id of the current state, **the target as soon as a transition begins**. Eight transitions from `+0xc`, 0x28 bytes each: from `+0`, to `+4`, duration `+0xc`, elapsed `+0x10`, order `+0x25` (0: free) |

- **A clip** adds speed × delta. At its end it wraps when it loops, else it is held there. It loops by `loopMode` (definition
  `+0x8e`: 0 as `loop` at `+8`, 1 yes, 2 no) or the instance's force loop. With a `progressionPin` (`+0x94`) the pin's value is the time: the game
  stores it as it is and then wraps or holds it like any other (S `0x773090`). Measured in the client's code (27410447, clips of
  1.2, 1.5 and 2 s): a pin exactly at the length of a clip that loops becomes 0, the first picture, and 2.5 of 2 s becomes 0.5;
  one that doesn't loop is held at the length from there on. A float's last bit below the length stays as it is in both.
- **Speed** below 0 is clamped to 0. Only a speed mapped from a number could be negative; the time then falls below 0, and the
  game's reader clamps it.
- **A blend** loops by `loopMode` (definition `+0x1c`) and `loop` (`+0x94`) alone, not by the force loop. It adds speed × delta over the mixed length (S `0x75bac0` / C `0x923a00`): lower × (1 - weight) + upper × weight. Items are
  64 bytes, list at definition `+8`: mode `+0`, length `+0xc`, and for mode 1 (`Advanced`) an input id at `+0x3c` whose own length
  counts. Measured in the client's code (dev.33.31): 0.6 s and 1.0 s, half and half, move by 0.8 s.
- **A state's first step** reads 0.
- **`syncStartTime`** on the target: neither pose moves during the fade (docs/re/models.md).

## While it is evaluated

An evaluation begins at the graph's root, whose stamp becomes the counter's value, and the counter moves when all is done. So for
a root with stamp `s` and a counter `c`:

- `s == c`: an evaluation is under way (or the last one broke off, which is not counted);
- else: the numbers are the ones of the last whole evaluation. `c` is `s + 1`, or `s + 2` where both passes are counted.

A graph with a post-process root (`+0x508`) is evaluated twice in a step, first from its root, then from `+0x8c`; unless `+0xfc4`
is 3 only the second is counted, so between the two `s == c` as well. The second pass is a stage of the same system on both sides
(S `0x7877d0`), and a clip only moves on when the counter has moved since its last evaluation, so a graph with that flag needs it
to play at all.

The way to the clip that counts is evaluated in every whole evaluation: a pose result, a state, a container and a layer's base
are passed on without a condition (S `0x765fd0`, `0x767f10`, `0x768470`), and a transition evaluates its target from its first
step (S `0x76e745`).

## What Kiln does with it

`kiln.creatures` `graph_time_get` and `graph_screen_time_get`. No hook, no game call, nothing kept per creature: an entity's
handle, the graph's bytes by the GUID its template names, and guarded reads.

- The walk is `native/services/creatures/anim_time.h`, a copy of the table under "The game's own answer". The offsets of the
  instance, the map and the states come from `sigdb/symbols/server.d/anim-time.json` (feature `creatures.animation_time`, the
  same patterns for both sides); the definitions' from the game's reflection, held against what the code reads.
- Every node is checked: the description's id must be the id asked for, a machine must lead to a state, indexes and pointers
  stay inside the graph. The update counter is read before and after, the root's stamp after the numbers, and the handle's
  generation again: a running evaluation, or one that ended meanwhile, is "inside the step", never a half-read number.
- The creature's record comes from the world's entity map by guarded reads (`record_read.h`), not by the game's own find: that
  call is let through on the tick thread only, and a hosting player's screen world is stepped on another thread.
- Where Kiln answers otherwise than the game's function: "nothing there" and "an empty pose" are both "no clip", not 0 and 1;
  a length of 0 is "no clip"; a blend whose "Advanced" item does not end in a clip has a share and no length.
- A blend's length is the mixed one (below), not the one item `0x9390d0` gives.

## Not settled

1. The same offsets on older builds: the sigdb test says per build whether the read is on.
2. Kiln's copy of the walk was compared with the game's own function outside a running game (client 27410447): 2,656
   questions in 21 cases, the same answer every time. The function clamps its answer to 0..1, so this says nothing about a
   pin past the end. Not compared on graphs a running game plays.
3. The read in a client's world has not run on a client. By the code it is the same there: the entity map's find is the same
   function (S `0x6541d0` / C `0x8500e0`), and `client_update_animation_graph_2` takes the graph's GUID from the same
   template component (docs/re/character-editor-body.md 4.3).
4. Whether a client leaves out graphs of creatures that are far away or hidden.

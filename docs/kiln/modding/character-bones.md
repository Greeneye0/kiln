# Bones of your own on the player

Since 0.2.0-dev.33.34 (mod API 0.2.79), experimental (`KILNX037`). Swinging bones have been seen working in a
real game, by the player who wears them (a skirt in the legs slot, ten chains of four bones with balls on the thighs). Not yet
seen in a real game: clips, turns by code, and any of it on another player.

A mod can add bones to the player's skeleton, weight a worn model to them, move them with clips and turn them by code, and lay
clips and turns over the player's own bones. Everything is drawn by each player's own game: a player without Kiln sees the plain
character, and the server knows nothing of where bones are ([below](#what-the-server-knows)). It needs `clients: mod`. Everything
else a mod can do to the body: [player-body.md](player-body.md).

| You want | You write |
|---|---|
| Bones of your own that swing and hang by themselves | a [bone set](#bone-sets) with `swing` |
| Bones of your own that you animate | a bone set and [clips](#clips) |
| The player's own bones posed or animated over what the game plays | a clip without a set |
| A bone turned, moved or sized from code | [`CharacterBones`](#code) |

## Making the file

1. `kiln skeleton player player.glb --body female` (or `male`, `none`) writes the player's skeleton and a body to look at. Both
   bodies have the same 102 bones at the same places.
2. Import it in Blender with the default settings, add your bones **to that armature**, weight your mesh, delete the
   `reference_body` mesh, export glTF with the default settings. A trip through Blender with the defaults keeps every player bone
   where it was.
3. The body is the game's: it never goes into your mod. The cook skips it, but the file you ship would still hold it.

| Bones | |
|---|---|
| **Parent** | Each of your bones hangs on a player bone or on another of your own bones. A player bone never hangs on yours. |
| **Player bones** | Keep all 102 with their names, places and parents. The names are `j` and a number, some with a word behind it (`j17_Head`); write them exactly like that. |
| **Your names** | Letters, digits and `_`. Each name once. Not `j` with a digit behind it, no `.001`. Capitals count. Two mods may use the same names. |
| **Same in every file** | All your files and LODs that use a set have the same bones: same names, parents and places. The set is read from the one file its `model` names. |
| **Rest pose** | The pose the mesh is bound in, arms out as in the exported file. Export the armature in its rest pose. A player bone more than 2 mm off its place shifts the mesh by that much (the cook warns). |
| **Size** | 1 unit is 1 metre. Scale 1 on the armature, the mesh and every bone (Blender: Apply Scale). No negative scale: mirror with "Symmetrize" and look at the result. |
| **How your bones are turned** | Free. The player's own bones do **not** point along the limb; leave them like that. |
| **How many** | At most 153 of your own in one set. One mesh can be weighted to 256 different bones, player bones included. Use few: every player who wears the set pays for all of its bones every frame. A handful is plenty for most shapes. |

**Axes.** glTF: up is +Y, the face looks to +Z. Blender: up is +Z, the face looks to -Y. The character's left is +X in both. A
place `(x, y, z)` in glTF is `(x, -z, y)` in Blender. Kiln turns it into the game's own axes.

**Some player bones** (glTF places in metres):

| Bone | Place | Bone | Place |
|---|---|---|---|
| `j1_Pelvis` hips | 0, 0.99, -0.01 | `j39` left collarbone (`j69` right) | shoulders |
| `j15_Chest` | 0, 1.37, -0.04 | `j40` left upper arm (`j70`) | ±0.18, 1.44, -0.07 |
| `j16` neck | 0, 1.53, -0.07 | `j44_HandPalmL`, `j74_HandPalmR` | palms |
| `j17_Head` | 0, 1.67, -0.01 | `j2` left thigh (`j6`) | ±0.10, 0.96, -0.02 |
| `j35` jaw | 0, 1.67, 0 | `j5_FootL`, `j9_FootR` | toes |

**Weights and file.**

- At most 4 bones per vertex, adding up to 1. Any mix of player bones and your own. No vertex without a weight. For a soft join,
  share the first ring between the player bone and your first bone.
- A piece that doesn't bend needs no weights: a mesh with no skin and `"attach": "<bone>"` in its look sits on one bone, a
  player's or one of the set's.
- `.glb` or `.gltf`, triangles, in the mod's folder. In the exporter leave "Export Deformation Bones Only" and "Flatten Bone
  Hierarchy" off, or bones go missing. Shape keys named after the game's (`Female`, `Hat`, `Tight`) work as on any worn model
  ([cosmetics.md](cosmetics.md#making-the-model)).

**If it should move.**

- By itself (swings and hangs): one line of **2 to 8 bones**, each away from the one before. No side branches, nothing below the
  last one. Several lines are fine; a longer line isn't. The first bone sits where it hangs on the body.
- End every line with a small tip bone at the very end of the mesh. glTF doesn't say how long a bone is, so without it the last
  piece has no end.
- By animation: put each clip in a file of its own with the same armature. Kiln samples it 30 times a second, from its first key to
  its last. A clip may turn, move and size bones, and may move your bones and the player's together.
- A bone either swings or is animated, not both. Animate the first bones and let the ones behind them swing.
- What the mesh doesn't fall through: balls you place on bones, up to 4 per line (in a set whose bones all swing, on the player's
  bones). Capsules don't work for bone lines.

**Avoid:** renaming, moving, deleting or "cleaning up" a `j…` bone; a second armature; a new root bone; the importer's bone
directions "Temperance" or "Fortune" (they turn the player's bones); a bone at the same place as its parent in a line that swings;
two versions of one set in different files (change one, then copy the armature into the others).

## Bone sets

A `boneSets` block (`BoneSetBlock`) names the file. Its full name is `mod:block`, its bones are `mod:block/bone`. What the cook
checks in the file and writes from it: [models.md](models.md#own-bones).

```jsonc
// blocks/bones.json
{
  "boneSets": {
    "braid": {
      "name": "Long Braid",
      "model": "models/braid.glb",
      "swing": [ { "rootJoint": "braid_1", "tipJoint": "braid_4", "bendStiffness": 60,
                   "colliders": [ { "type": "sphere", "x": 0, "y": 1.45, "z": -0.08, "radius": 0.14, "joint": "j15_Chest" } ] } ]
    },
    "frill": { "name": "Neck Frill", "model": "models/frill.glb" }
  }
}
```

| Field | What |
|---|---|
| `name` | The set's name as players read it. Default: the block's name |
| `model` | The `.glb` or `.gltf` with the player's bones and yours. Required |
| `swing` | Lines of your bones the game swings by itself, 2 to 8 bones each: the fields of a [chain](models.md#assetsphysicsjson) (`rootJoint`, `tipJoint`, ..., `gravityScale`, `angleLimit`, `reach`, `inertia`, and since 0.2.0-dev.33.42 [`wind`](models.md#wind-on-a-chain)) |
| `was` | The block's former name, after a rename |

**Wearing it.** A worn look names the set it is weighted to with `bones`, by block name:
`"look": { "model": "models/braid.glb", "bones": "braid" }`. The set is one of the same mod: another mod's models can't be
cooked on it. A set whose bones **all swing** works wherever the player's own models
do: armour, cosmetics, hair, beards and body parts. A set with bones that don't swing is worn as a body part with a place of its
own ([cosmetics.md](cosmetics.md#parts-in-places-of-your-own-since-020-dev3334)); the game's own slots refuse it with an
error. A glTF file is used with one set, or with none, everywhere it appears.

## Clips

A `boneClips` block (`BoneClipBlock`) is one animation of a glTF made from the same armature. Without a `set` it moves the player's
bones only. How the cook reads the animation: [models.md](models.md#clips-for-bones).

```jsonc
{
  "boneClips": {
    "open":   { "gltf": "models/frill_open.glb", "set": "frill", "loop": false },
    "tucked": { "gltf": "models/tucked.glb", "bones": [ "Legs", "Hips" ], "keepsDirection": [ "Spine" ], "while": "Sneaking" }
  }
}
```

| Field | What |
|---|---|
| `name` | The clip's name as players read it. Default: the block's name |
| `gltf` | The animated file. Required |
| `animation` | The animation's name in the file. Needed when it has several |
| `set` | The bone set whose bones it moves, by block name. Another mod's set (`other-mod:name`): the clip moves the player's bones only |
| `while` | Kiln plays it by itself: `"always"`, or a [player state or action](player-states.md) (`"Sneaking"`, `"Sprinting"`). Without it only code starts it |
| `bones` | The bones it moves and how much each takes, 0 to 1: `["Head"]` (each 1) or `{ "Head": 1, "j40": 0.5 }`. A single bone's weight wins over its group's. Default: all the file moves |
| `keepsDirection` | Player bones that keep the direction the game gave them, whatever turns above them |
| `loop` | Start over at the end. Default true |
| `speed` | 1 is as made; 0 holds the first frame |
| `weight` | How much of the pose it takes, 0 to 1. Default 1 |
| `fade` | Seconds in and out. Default 0.2 |
| `order` | Among the clips a character plays, a higher order lies over a lower one |
| `was` | The block's former name, after a rename |

Bones and groups:

| Name | Joints | Name | Joints |
|---|---|---|---|
| `Hips` | 1 | `ArmL` / `ArmR` | 40-43, 67, 68 / 70-73, 96, 97 |
| `Spine` | 10-15, 98, 99 | `HandL` / `HandR` | 44-66 / 74-95 |
| `Shoulders` | 39, 69 | `LegL` / `LegR` | 2-4 / 6-8 |
| `Neck`, `Head` | 16; 17-38 | `FootL` / `FootR` | 5 / 9 |

`Arms`, `Hands`, `Legs` and `Feet` are both sides, `Body` is every bone but `j0`, `j100` and `j101`. Those three are in no group:
`j0` carries the character's place, and a clip moves it only when `bones` names it.

`while` starts the clip when the player enters the state and stops it when they leave. Kiln acts on changes: a clip your code stops
is not started again until the state is entered again, and `while` never stops a clip it didn't start.

### Cooking

`kiln cook` reads `boneSets` and `boneClips` in `blocks/*.json` by itself and writes `assets/cooked/<set>.kbones`,
`<clip>.kbclip` and, for a set with bones that don't swing, `<set>.skeleton` (made from your game's data on your machine, so it
ships with no mod). A set or clip written only in code needs a step in `assets/cook.json`:

```json
{ "format": 1, "tool": "modelcook", "steps": [
  { "op": "boneSet", "name": "frill", "model": "models/frill.glb" },
  { "op": "boneClip", "name": "open", "gltf": "models/frill_open.glb", "set": "frill", "loop": false }
] }
```

An uncooked set or clip loads with a warning, and nothing of it moves.

The same blocks in code:

```csharp
Blocks.Define("braid", new BoneSetBlock
{
    Model = "models/braid.glb",
    Swing = [new ModelChainBlock { RootJoint = "braid_1", TipJoint = "braid_4", BendStiffness = 60 }],
});
Blocks.Define("frill", new BoneSetBlock { Model = "models/frill.glb" });
Blocks.Define("tucked", new BoneClipBlock
{
    Gltf = "models/tucked.glb",
    Bones = new Dictionary<string, float> { ["Legs"] = 1, ["Hips"] = 0.5f },
    While = PlayerStateId.Sneaking,
});
```

## Code

`CharacterBones` (client and server). Every name a method takes is `mod:name`, or the name alone for your own mod's.

**Clips** are started on the server, on the tick thread, and everyone with Kiln sees them; a player who joins later sees them at
the same point. A clip that runs sends nothing more, and what you change on a character in one server step is sent once, so a
`SetPlace` every step costs one small message per step.

```csharp
CharacterBones.Play(player, "open");                                    // the block's weight, speed and fade
CharacterBones.Play(player, "open", new() { Weight = 0.8f, Fade = 0.3f });
CharacterBones.SetPlace(player, "open", 0.5f);                          // held half way: one number, sent only when it changes
CharacterBones.Stop(player, "open");                                    // fades out
foreach (var clip in CharacterBones.Playing(player))
    Log.Info($"{clip.DisplayName} {clip.Weight}");
```

`Play` on a clip that already plays takes the new options: one that loops goes on where it is, one with `loop: false` **starts
over** (without another started event, as it never ended), and one held at a place goes on from there. So call it when
something happens, not every step. `SetPlace` is how to drive a clip by a value of your own (how far something opens, how much someone is scared).

**Turns** are this PC's own (client), stay until cleared, and apply after clips. A turn is added in the bone's own frame, or
replaces the pose with `Replaces` (`BoneTurn.To`). The axes are the game's, which mirror Blender's and glTF's X: a turn about a
bone's X goes as it does there, one about its Y or Z the other way round, and an `Offset`'s X points the other way. Clips need no
thought about it: the cook turns them.

```csharp
CharacterBones.Set(me, "j17_Head", BoneTurn.Euler(0, 0, 10));           // degrees, added to the pose
CharacterBones.Set(me, "frill/frill_l", new BoneTurn { Rotation = BoneTurn.Euler(0, 25, 0).Rotation, Weight = 0.5f });
CharacterBones.Set(me, "Head", new BoneTurn { Scale = new(1.2f, 1.2f, 1.2f) });
var turns = CharacterBones.Of(me, "j17_Head");                          // every mod's, in the order they apply
if (CharacterBones.Drawn(me, "frill/frill_l") is { } drawn)             // null while it isn't drawn
    Log.Info($"{drawn.Position}");
CharacterBones.Clear(me, "j17_Head");
CharacterBones.ClearAll(me);                                            // all of this mod's on the character
```

A swinging bone is the game's: a turn on it does nothing (`Set` returns false), and a clip that names one is refused when it
loads. Turns go when your mod unloads, you leave the world, or the character leaves this client's world. Turning the camera
away keeps the turns. If the game unloads a distant character and later creates it again, apply the turns again, even if you
see the same entity id. A respawn with a new id also ends the old character's turns. See
[Try-ons and turns](player-body.md) for local respawns and gaps in the client's entity events.

**Events** (server and clients, tick thread): `BoneClipStartedEvent` and `BoneClipEndedEvent`, with `Character`, `Clip` and
`DisplayName`. A joined client also gets a start for clips that already played when it learned of them. **Ended is raised when a
clip begins to fade out**, so it is still drawn for its `fade`; it also comes when the character is gone or the clip's mod
unloads, but not when the world ends.

```csharp
[Subscribe]
private void Opened(BoneClipStartedEvent e)
{
    if (e.Clip == "my-mod:open") Log.Info($"{e.Character} opens");
}
```

**Lists.** `CharacterBones.Sets` and `CharacterBones.Clips` are every loaded mod's, with their display names, so another mod can
offer or play them. A set's `Lines` (since 0.2.0-dev.33.42, mod API 0.2.82) are its swinging lines, each with its first and last bone and its `Wind`.
Ask whether this game draws them with `Capabilities.Is(CharacterBones.OwnBonesCapability)` (own bones) and
`Capabilities.Is(CharacterBones.LayerCapability)` (the player's).

## The order of motion

1. The game's pose, with its own body retarget and foot placement.
2. Clips of mods, by `order`, then mod id, each blended by its weight.
3. Code turns, in the order of the mod ids.
4. [Proportions](../services/appearance.md#proportions-since-020-dev3334), then held items and slots, then the body.
5. Your own bones: rest, clips, code.
6. Swinging bones, which hang from the last moved one.

**Two mods on one bone:** clips blend; for code turns the later one wins. `Of` shows both and Kiln logs it once.

## What the server knows

Nothing of the bones. It holds which clips play and tells the clients. Hits, reach and collision are the game's pose: a clip
that raises an arm does not move where a blow lands.

Clips and turns are never saved. Removing the mod leaves nothing behind in a save.

## Limits

| Limit | |
|---|---|
| Own bones in one set | 153 (the player has 102, and the game counts to 255) |
| Bones one mesh is weighted to | 256 |
| Clips one character plays at once | 32 on the player's bones, 64 on sets' own; past that the highest `order`s are kept |
| A swinging line | 2 to 8 bones, at most 4 balls; nothing in the world stops it (`angleLimit` and `reach` hold it back) |
| Simulated models the game swings at once | 1,024 per frame |
| Sets of characters with a pose of their own | 1,024 at once (the game's scene holds 4,096 poses) |
| One clip file | 32 MiB, 36 minutes |

**Costs** are estimates, not measurements: about 5 KB copied and one more chain of bones per character and set every frame. For
16 players with two sets each, about 0.2 to 0.3 ms of CPU time per frame, spread over the game's threads. A mod that uses none of this
costs nothing.

**Not covered:** a whole skeleton of your own with the game's animations; springs of your own (more than 8 bones in a line,
changes while running); clips, turns and swinging in the game's
character previews (inventory, creator, barber) and in the launcher's 3D preview. See [limits.md](limits.md).

The glider wing has its own model. Use [GliderWing](player-body.md#turn-a-glider) to turn it.
For a one-shot cast on the player's arms, see [a casting clip](player-body.md#cast-with-an-animation-of-your-own).

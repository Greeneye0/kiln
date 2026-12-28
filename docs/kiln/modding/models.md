# Custom 3D models

## Folder and package installs

Model manifests and files included in a `.kiln` package are read through Kiln’s host-owned content cache, including `assets/assets.json` and included cooked files. The archive itself is read-only; do not direct a cooker or a runtime cache into it.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

A mod can:
- give a vanilla item a new mesh (an override of its `keen::RenderModel`);
- give a new item a model of its own;
- cook a [skinned model](#skinned-models) for a creature, on a skeleton of its own or one of the game's.

You model in Blender (or anything that writes glTF 2.0). The cook recipe `assets/cook.json` turns the glTF into the
game's format on the player's machine with `tools/modelcook`. kiln.assets serves the result to the game at boot.
The format is documented in `docs/re/models.md`.

Status:
- **Offline: proven.** Decode, cook and re-decode all work; the vanilla Bronze Sword re-cooks to nearly the same
  bytes.
- **In game: an overridden weapon model renders**. Still to check: the handedness marker read
  upright, icons, and a crafted new item.
- **Skinned models: proven offline, on a dedicated server, and drawn in a client as a held model with moving parts**
  (2026-11-11, Kiln Equipment's Sunspire). Players have also seen a mod's creature body in the game. See [Skinned models](#skinned-models). Blend shapes are written (morph targets,
  [cosmetics.md](cosmetics.md)). Cloth and bone chains are written since 0.2.0-dev.31 (on, not yet confirmed in a game client):
  [Physics](#physics).

## The rule: ship sources and a recipe, never game data
A mod folder holds only what its author made:
- glTF, PNG, JSON;
- the code;
- `assets/cook.json`: how to make the game-derived files from the player's own installed game.

The cook runs locally:
- today `tools/modelcook/modelcook.py recipe <mod>/assets/cook.json`;
- later the launcher, at install time.

It reads the game read-only and writes `assets/cooked/`. That folder is never committed or shipped
(`.gitignore`: `assets/cooked/`). This applies to anything taken from the game:
- base fields of a vanilla model;
- material and template references;
- a modified copy of a vanilla template.

Each such thing is named in the recipe by GUID and type. `assets/assets.json` (committed) names the cooked files by
their paths under `cooked/`.

```
mods/MyWeapons/
  kiln.mod.json                 side "both", clients "mod" (models are drawn by every player's client)
  MyWeapons.dll                 any managed code (a tiny one is fine)
  content/swords.json           item definitions (kiln.content), referencing the GUIDs below
  assets/
    assets.json                 kiln.assets entries, committed (files under cooked/)
    cook.json                   the recipe, committed
    src/frost_sword.gltf        your model, committed
    cooked/                     made on the player's machine: *.bin, *.blob, cook-report.json
```

### cook.json (format 1)
The file is plain JSON: the cook tools read it with Python's `json` module, so no comments and no trailing commas
(`kiln lint` reports KL002 and KL003).
```json
{
  "format": 1,
  "tool": "modelcook",
  "out": "cooked",
  "game": { "side": "client", "madeOn": "1285601" },
  "inputs": {
    "bronze_model":  { "guid": "9c38c7f0-fd0a-41a6-b91e-9a16287b8f59", "type": "keen::RenderModel" },
    "bronze_visual": { "guid": "fc562683-2a8e-472b-8c37-db2dfb36d449", "type": "keen::ecs::TemplateResource" }
  },
  "steps": [
    { "op": "model", "gltf": "src/frost_sword.gltf", "lods": [], "pixelSizes": [],
      "base": "bronze_model",
      "guid": "@bronze_model",
      "mode": "override",
      "name": "frost_sword", "stem": "frost_sword",
      "material": "<GUID or @input>",
      "materialMap": { "blade": "<GUID>" } },
    { "op": "visual", "base": "bronze_visual", "model": "<the new model GUID>", "guid": "<a new fixed GUID>",
      "name": "Visuals_Frost_Sword", "stem": "frost_sword_visual" }
  ]
}
```
File level:
- `tool`: the cooker that runs the steps.
- `out`: the output folder, relative to cook.json.
- `game`: informational.
- `inputs`: vanilla inputs, read from the installed game: GUID + type (+ part).

`op: "model"` turns a glTF (+ coarser LOD files) into `cooked/<stem>.bin` (RenderModel) and `cooked/<stem>.blob` (GPU
data):
- `base`: the template for every non-geometry field (materials unless set below).
- `guid`: `"@input"` is that input's GUID (an override), or give a new fixed GUID.
- `mode`: `"override"` or `"new"`.
- `material`: optional, one material for every primitive: a game material's GUID or `@input`, or the name of a [material block](materials.md) of this mod.
- `materialMap`: optional, glTF material name -> the same.
- `materials`: `"gltf"` makes a material block of every glTF material the map doesn't cover ([materials.md](materials.md)). No `base` or game material is needed then.

`op: "visual"` makes a visual template for a new item: a copy of `base` whose ModelResource points at `model`.

`op: "region"` makes the files that hide a part of the player's own body: [Regions of the player's body](#regions-of-the-players-body).

**One recipe for models and sounds.** A step may name its own cooker with `"tool"`, which defaults to the file's
`tool`, which defaults to `modelcook`. A mod with models and sounds keeps one `cook.json`:
```json
{ "format": 1, "tool": "modelcook", "out": "cooked", "guidNamespace": "<uuid, for the sound steps>",
  "inputs": { "bronze_model": { "guid": "9c38c7f0-…", "type": "keen::RenderModel" } },
  "steps": [
    { "op": "model", "gltf": "src/frost_sword.gltf", "base": "bronze_model", "guid": "@bronze_model", "mode": "override" },
    { "tool": "soundcook", "op": "sound", "name": "frost_hum", "src": "../audio/frost_hum.wav", "cue": { "loop": true } } ] }
```
- Each tool runs only its own steps; a step's index stays its position in `steps`.
- `modelcook.py recipe` hands the other steps to `tools/soundcook/soundcook.py`, and vice versa; `--no-dispatch`
  turns that off.
- An input used only by another tool's steps is left to that tool.
- Reports: the file's default tool writes `cooked/cook-report.json`, the other writes `cooked/cook-report.<tool>.json`.

Recipes without step tools cook exactly as before. ModelSample's re-cook is byte-identical: `.bin`, `.blob`,
`assets.json` and the report. The sound steps are documented in `docs/kiln/modding/sounds.md`.

Running it:
- `modelcook.py recipe assets/cook.json` cooks, validates every model (below) and writes `cooked/cook-report.json`.
- `--update-manifest` writes the matching entries into `assets.json`; without it, a mismatch is reported.
- `--check` says whether a cook is needed, without reading the game.

When to cook again, from `cook-report.json`:
- the recipe's sha256 changed;
- the game's `.kfc` version or exe sha256 changed;
- an input resource's sha256 or its type's layout hash changed;
- an output is missing or changed.

A game update that moves or removes an input stops the cook with a clear error: "input … is not in …", or a layout
mismatch.

### What a cook writes

Players do not run the cook by hand: the launcher cooks a mod before the game starts when it was installed, updated or
switched on, or when the game was updated ([launcher/app.md](../launcher/app.md), "Cooking mods"). Authors run
`kiln cook` (and `kiln build` does); a server's operator runs `kiln cook <mod> --game <server folder>`. A game loads
only the cooked files a cook of that game made: [cooking.md](cooking.md).

A cooked mod is the same mod on every machine: a dedicated server and each player's game cook it from their own game
files, and outside one folder nothing differs.

- **Everything made from the game goes into `assets/cooked/`**, with the cook's reports and index files
  (`cook-report*.json`, `clips.json`, `audio.json`, `<name>.model.json`). That folder is never shipped (`kiln pack` and a
  server's modpack leave it out) and does not count as the mod: the hash a server advertises for a mod and the one a
  player's game compares it with leave `assets/cooked` out (the mod's identity,
  [launcher/contracts.md](../launcher/contracts.md) 5.11). A server's cook makes no models and its report names the
  server's files; neither makes it another mod.
- **The reports name nothing of your computer** (since 0.2.0-dev.33.28): files by their path in the mod, the game as
  `<game>`, a home folder as `~`. A mod that ships its cooked files ships the reports with them. `kiln pack` takes the
  folders out of a report an older cook wrote, so nothing has to be cooked again for it.
- **`"out"` is `assets/cooked` or a folder in it.** `"cooked"` in `assets/cook.json`, `"../assets/cooked/impact"` in
  `impact/cook.json`. Every cook tool refuses another place and says what to change:
  `"out": "built" is …, outside the mod's assets/cooked folder (…). A cook writes only there …`. The same check
  (`cookpaths.py`, one text in the four tools) is made for every file before the first one is written: a step's `stem` or
  `name` with `..` or a `/` in it is refused, the two folders have to be spelled `assets/cooked` in lower case (on
  Windows `Cooked` would be another folder to the mod's hash), and no folder or file on the way may be a link. The
  manifest a cook writes is the mod's `assets/assets.json` and no other file.
- **Outside it a cook writes only what follows from your own files**, the same bytes on every machine, and only when they
  differ from what is there:
  - the entries of the cooked files in `assets/assets.json` (`--update-manifest`, which `kiln cook` passes). They name
    files, GUIDs and types, not bytes, so they are the same on a server (which writes a skipped model's entries as a
    client's cook does) and after a game update;
  - the material blocks made from a glTF, `blocks/<stem>.materials.json` (`"materials": "gltf"` and the looks of
    [cosmetics.md](cosmetics.md); [materials.md](materials.md));
  - the steps of your sound blocks in `assets/cook.json` ([sounds.md](sounds.md)).

  Cook once before you ship and ship these files (`kiln build` and `kiln pack` cook first): then no cook on any
  machine changes your mod, and a machine that has not cooked yet has the same mod as one that has. A mod that ships
  without them still cooks to the same files everywhere, but an uncooked copy of it is another mod than a cooked one.
- A manifest a hand wrote is left as it is: a cook that finds every entry there does not write the file again.
- **Looks of one mesh are stored once** (since 0.2.0-dev.33.28). Model steps with the same glTF files (`gltf` and
  `lods`), `skeleton` and `attach` make the same `.blob`, whatever their materials (only looks that make different parts
  transparent have one each), so the cook writes it once and each
  model's entry in `assets.json` names that one file. Twenty coats or armour mixes of a creature add one small `.bin`
  each. There is nothing to write in the recipe. Worn looks that name one file in different ways share it too
  ([cosmetics.md](cosmetics.md#the-cook)). Where a package leaves the cooked files out, `kiln pack` gives each
  model its own file name again, so that every player's cook agrees with the manifest. So give players what `kiln pack`
  makes, not a copy of your project or build folder: a Kiln before 0.2.0-dev.33.28 that cooks such a copy rewrites its
  `assets.json`, and that player then has another mod than the server.
  A manifest that already names a copy per model is left as it is: to have it written the shared way, take the models'
  entries out of `assets.json` and cook once; the cook deletes the copies it made that nothing names any more. If you
  ship the cooked files, also empty your build's output folder once, or the old copies in it are packed.
  A cook on a player's PC or a server never changes a mod to share its meshes.

What happens after a game update: the cooked bytes change (cook again), `assets/assets.json` does not, unless the update
changes which files a step makes. That is the one case a cook adds entries on a player's machine: a clip taken from one of
the game's (`"from": "@input"`) carries that clip's root motion and events when the game has them, each a file of its own.
A server and its players on the same game build get the same entries; across builds they could differ until both are
updated, as the cooked clips do.

## Modelling conventions (weapons)
- **Units and origin.** Metres. The origin is the hand grip: the game places the model's origin in the hand's
  attachment slot (`SlotAttachment HandR`).
- **Axes (Blender):** the blade points up (Blender +Z, glTF +Y). The crossguard lies along Blender ±Y (glTF ±Z). The
  flat of the blade faces Blender ±X.
- **Size.** The vanilla one-handed Bronze Sword spans 0.07 × 1.12 × 0.31 m: grip at 0, tip at +0.94, pommel at −0.17.
- **Handedness.** Export with Blender's defaults: glTF, +Y up, "Apply transforms". The game is left-handed, and
  modelcook mirrors x for you. The glTF exporter of tools/kfc does the inverse, so an exported vanilla model
  re-imports where it was.
- **Geometry limits.**
  - One glTF primitive per material.
  - Each primitive at most 65,535 vertices: indices are u16.
  - Triangles only. A skinned glTF needs `skeleton` in its step. Morph targets named after the game's blend shapes (`Female`, `Hat`, `Tight`, ...) are written on a model with a
    `skeleton`, and left out with a warning elsewhere; sparse ones (Blender's shape keys) are read.
  - A mesh node named `reference_*` is left out: a body to model around.
  - Node transforms are applied.
  - Everything else that is only more than we know to work is a warning, never an error: see [Limits](#limits).
- **UVs.** Top-left origin, as glTF. With the base model's material, your UVs sample its textures. ModelSample maps
  its cubes onto the Bronze Sword's steel and leather.
- **LODs.** One LOD is fine (346 vanilla models have one). For more, add coarser files in `lods` and thresholds in
  `pixelSizes` (vanilla sword: 0, 0.0104, 0.0166, 0.0273, …).
- **Attributes.** Normals and tangents are computed when the glTF has none. Colours default to white.

## A new item with its own model
1. In cook.json: a `model` step with a new fixed GUID (`"mode": "new"`), and a `visual` step copying the base item's
   `equipment.visualEntity` template with `model` = that GUID.
2. In the item definition (kiln.content data pack or C#), point the references at them. `refs` accepts GUIDs that
   kiln.assets serves:
```json
{ "guid": "56f83e52-ac3b-4f15-ada8-67702ce8e9e6", "name": "Kiln_Sample_TowerSword",
  "base": "Weapon_T1_1H_SwordEpic_01", "displayName": "Kiln Tower Sword",
  "refs": { "equipment.visualEntity": "699ccb5f-97a5-4f31-b257-f13c61952589",
            "equipment.equipmentEntityModelSetup.model": "08525f9a-f6f9-46f4-8c3e-003e481d740d",
            "iconModel": "08525f9a-f6f9-46f4-8c3e-003e481d740d" } }
```
GUIDs are forever:
- pick them once (`python3 -c "import uuid; print(uuid.uuid4())"`) and never change them;
- the item's GUID gives its ItemId, which saves store.

## Validation (every cook)
Each model is decoded again with tools/kfc and checked:
- re-encodes byte for byte;
- the content hash matches the blob (kiln.assets' SHA-256 rule);
- ranges and indices are valid;
- the materials exist in the game, or are blocks of this mod;
- the model has normals. When more than 5 % of the faces point away from theirs, the cook warns and goes on. A back face with a front twin
  (the same three places, the other way round: a hair or a leaf lit alike on both sides) doesn't count;
- the fields, vertex format and renderData category are the same as the base's;
- positions come back within the quantization step (≈ 1 µm on a sword), normals within 0.5 %, UVs within f16
  precision.

The report lists every check. To look at the result:
```sh
python3 tools/kfc/kfc.py model cooked --bin assets/cooked/frost_sword.bin --gltf /tmp/check.gltf   # then open in Blender
python3 tools/kfc/kfc.py model 9c38c7f0-fd0a-41a6-b91e-9a16287b8f59 --gltf bronze.gltf  # a vanilla one
python3 tools/kfc/kfc.py find-items 'Sword'     # item -> model / visual template GUIDs
```

## Skinned models

A glTF with a skin cooks to a skinned model when its step names a `skeleton`, either a `skeleton` step of the same recipe or one of the game's skeletons:

```json
{
  "format": 1,
  "tool": "modelcook",
  "inputs": { "fur": { "guid": "<a keen::RenderMaterialResource>", "type": "keen::RenderMaterialResource" } },
  "steps": [
    { "tool": "animcook", "op": "skeleton", "name": "golem", "gltf": "src/golem.glb" },
    { "op": "model", "gltf": "src/golem.glb", "lods": ["src/golem_lod1.glb"], "pixelSizes": [0, 0.05],
      "skeleton": "golem", "materialMap": { "fur": "@fur" }, "name": "golem", "stem": "golem" }
  ]
}
```

The animation steps are in [animations.md](animations.md). The order of the steps doesn't matter: a model step reads the skeleton step's glTF itself, so it binds to the same joints and the same
GUID whichever tool runs first.

| Key | Meaning |
|---|---|
| `skeleton` | The name of a `skeleton` step, `"@input"` of type `keen::ModelHierarchyResource`, or `"@player"`, the player's |
| `attach` | A mesh with no skin, rigid on one joint of the skeleton: a slot's name (`Head`, `Chest`, `HandPalmR`, ...) or `j<index>`. The file's origin is the joint |
| `material`, `materialMap`, `base` | What to draw with. One is needed. `base` (a game model) gives the default materials, and is optional on a skinned model |
| `guid`, `mode` | Without `base` or with `"mode": "new"`, the GUID follows from `<mod>:model:<name>`. For an override: `"guid": "@input"`, `"mode": "override"` |
| `globalScale` | Rarely needed, see [below](#globalscale) |
| `shapedInPose` | `true`: the model was shaped on bones that stand in another pose than the skeleton's rest pose, for example [a wing in flight](#a-gliders-wing). See [below](#a-model-shaped-in-another-pose). Since 1.0 |
| `bounds` | A wider box for a model that moves past its bind pose, see [below](#bounds) |

### A glider's wing

A wing model for `Visual.Animated` on a glider block ([item-blocks.md](item-blocks.md#a-gliders-wing), since 1.0) is cooked on the skeleton of the game's glider, so that the glider's own animation graph poses it:

```json
{ "format": 1, "tool": "modelcook",
  "inputs": { "wing": { "guid": "6b5e94b1-8e15-4355-84ec-8471bd680fe2", "type": "keen::ModelHierarchyResource" },
              "cloth": { "guid": "<a keen::RenderMaterialResource>", "type": "keen::RenderMaterialResource" } },
  "steps": [ { "op": "model", "name": "drake_wing", "stem": "drake_wing", "gltf": "src/drake_wing.glb", "skeleton": "@wing", "shapedInPose": true, "material": "@cloth" } ] }
```

**Shape the wing for the flight.** The game's flying clip bends a glider like a cloth sail, far away from its rest pose. A stiff wing modeled in the rest pose crumples in the air, and its tips stand up. So model it as it shall look in flight:

1. `kiln skeleton glider glider.glb` writes a file from your own game: the bones of the glider as they stand in flight, the gliding player (`reference_body`) and the game's own wing (`reference_wing`) in place. `--body female` gives the other body, `--glider Tool_Glider_T4_REWARD` another glider.
2. Import it in Blender with the default settings. Set the armature to **Rest Position** (Object Data, Pose): that is the flying pose here. The flyer's head points to +Y, their right hand to +X.
3. Model the wing around the bones and the player, and weight it:
   - Give every stiff part (a feather, a plate) one set of weights for all its points: the middle bone `j2`, going over to the hand bone (`j6_HandL` or `j9_HandR`) the closer the part is to that hand.
   - What the hands hold is weighted to the hand bone alone.
   - A long bar is one smooth tube with weights that change along it, not a row of pieces.
4. Look at it in motion. Set the armature to **Pose Position** and play `reference_fly`, then `reference_dive`, `reference_lean_left` and `reference_lean_right`. The dive and the leans move the hand bones a lot. Points shared by several bones can end up a centimetre or two elsewhere in the game than in this preview; in the flying pose itself they are exact.
5. Set the armature back to Rest Position. Delete everything named `reference_*`, the actions too: it is the game's, and `kiln pack` warns when a file still has it. Export the armature with your wing as glTF.
6. Cook it with `"shapedInPose": true`, as in the step above. In flight the game bends the wing back to the shape you made.

The pose in the file is the average of the whole flying loop, bone by bone, so the wing sways evenly around your shape. Each bone stays within about 12 cm of it.

| Glider | Skeleton | Its graph |
|---|---|---|
| `Tool_Glider_T1`, the one a glider block starts from, and the T2 and T3 gliders | `6b5e94b1-8e15-4355-84ec-8471bd680fe2` | `da286ade-733d-46cf-9316-d4903d2ad4d7` |
| `Tool_Glider_T4_REWARD` | `b24a2c2b-dc5c-4d3e-822a-8d14282be701` | `627e44a5-9f8b-4cf7-82a7-371073c021b9` |

- The bones are found by name, `j<index>`, with or without the rest (`j9_HandR`). Keep the names.
- A soft wing can also be modeled in the rest pose, on a game glider's model with its armature (`python3 tools/kfc/kfc.py model <guid> --gltf wing.gltf --skin`). It is cooked without `shapedInPose`; with it the result is the same.
- A model on another skeleton, for example on the T4 glider's, is not posed by the T1 glider's graph. Name that skeleton's graph too (`"graph": "627e44a5-9f8b-4cf7-82a7-371073c021b9"`), or cook the model on the first one.
- Seen in a real game (0.2.0-dev.33.39) by the player who flies: a wing of a mod's own, shaped for the flight this way, with a script in place of the command and the setting. Those two are checked by Kiln's own tests so far. Another player's view of such a wing hasn't been checked yet.

### A model shaped in another pose

Since 1.0. The game stores a skinned model in the rest pose of its skeleton. `"shapedInPose": true` on a model step says that you shaped yours on bones that stand differently. The cook reads that pose from the file itself, from the bind of its skin, and stores every vertex where it has to be at rest, with its normals, tangents and morph targets. When the game puts the bones in your pose, the model has the shape you made.

- It needs a `skeleton`, and doesn't go with `attach`.
- The file has to say its pose: a skin with inverse bind matrices, as Blender and other editors write it.
- Each bone's place, turn and size in the file count. Where the armature stands doesn't.
- A file bound in the rest pose may have the setting too. It changes nothing then, and nothing is said.
- A vertex shared by two bones that are turned far apart (near half a turn) can't always be taken back. The cook then uses its heaviest bone alone, or stores it far from its bones, and warns with the names of the bones. Give such vertices to one bone, or put a bone in between.
- Colliders of [cloth and chains](#physics) move with their bones. Lengths and distances are measured in the rest pose, and a warning says so.
- The [`worn` step](cosmetics.md) takes the setting too.

### bounds

A cooked model's box is the exact size of its vertices in the bind pose, as in the game's own models. A wing that is raised, a neck that stretches or a long cloth goes outside that box. Give the
box the model needs, and the cook stores the larger of the two:

```json
{ "op": "model", "gltf": "src/dragon.glb", "skeleton": "dragon", "material": "@some_material",
  "bounds": { "min": [-4.0, -0.2, -2.5], "max": [4.0, 4.5, 2.5] } }
```

- Metres, in the glTF file's axes (`+Y` up), with the model's origin where the file has it. With `attach` the box moves to the joint together with the model.
- It only grows the box. A `max` below the vertices' own leaves that side as it was.
- The model's bounding sphere, every mesh's sphere and `wholeModelRadius` follow the box. Positions and the blob are stored as without it.
- With `shapedInPose` the box is that of the stored model, in the rest pose, and `bounds` is a box around that one. It isn't the shape you see in your editor. If a wing disappears at some angles, give it a box that holds both.
- `<stem>.model.json` keeps the exact box, so a creature's `size` and what the server aims by don't change.
- A step of `cook.json` takes it. A look or a body that only `blocks/*.json` names has no step: write one for its file, and it wins over the block.
- Whether this cures a model that disappears at some angles hasn't been seen in a game: how the renderer culls an animated mesh wasn't read.

### Authoring

- **Bind in the rest pose.** Export with the armature at rest. glTF allows a mesh bound in another pose; the game can't store that, so the cook stops and says which joints disagree. If you shaped the model in that pose on purpose, say [`"shapedInPose": true`](#a-model-shaped-in-another-pose).
- **Vertices.** The file's skin decides where they go, so an armature object that is moved, turned or scaled is fine (the skeleton step bakes it into the root). A skinned mesh node's own
  transform is ignored, as in glTF.
- **Joints are matched by name**, so LOD files with their own node order bind the same way. On a game skeleton the names are `j<index>`, since the game's names are stripped. Start from
  an export of one of its models, which keeps the armature and bind pose: `python3 tools/kfc/kfc.py model <guid> --gltf body.gltf --skin`.
- **A mesh with no skin under a bone** follows that bone (a club parented to the hand). A mesh with no skin and no joint above it stops the cook, which also catches the startup cube.

The sample `tools/modelcook/samples/rigged_figure.py` writes such a creature with no outside data; `samples/mannequin.py` writes a mesh for one of the game's skeletons.

### Limits

The cook refuses a model only when the file format can't hold it or the file doesn't say what to write. Everything else is yours to
try: the cook warns and writes the model as asked, even if the game may draw it wrong or end on it. Until 0.2.0-dev.33.29 it
refused most of the second table.

**Errors: the format can't hold it**

| What | Value | Where it comes from |
|---|---|---|
| Joints in a model | 256 with weight | the stream's u8 index; the client's own path has no fixed cap |
| Joints in a skeleton | 255 | u8 bone indices in masks and IK chains (animcook). The largest in the game has 172, and more is untested in a client |
| Weights of a vertex | 4, summing to 255 | the stream. A vertex without any would collapse to the origin |
| Vertices per primitive | 65,535 | u16 indices |
| `pixelSizes` | one per LOD, 0 first, rising | the game's data |

**Warnings: what is known to work, and what happens above it**

| What | Known to work | Above it |
|---|---|---|
| LODs | 8, the most of the game's 10,470 models | not known. No limit was found in the engine |
| Materials | 12, the most of the game's models | not known. The loader keeps a growing array, and the whole game has room for 4,096 |
| Meshes of a model **without a skin**, all LODs together (a mesh is one primitive of one LOD) | any number on a placed block: Flamebound Ledger has 122 | as fixed scenery **the game ends on a 65th**. A skinned model's meshes are not counted |
| Weights per vertex | 4 | the heaviest 4 are kept. A vertex that loses more than 10 % of its weight visibly moves differently than in your tool |
| Material's effect on a skinned model | `Pbr`, as every skinned model of the game | not known |
| Cloth colliders of a model | 32 spheres, a capsule counting as two | **the game uses none of them**: the cloth passes through the model |
| Colliders of a bone chain | 4 spheres | **the game uses none of them**: the chain passes through the model |
| Rest pose matching the skeleton | within 2 mm of the skeleton's bind pose | the game poses the mesh from the skeleton's bind pose, so vertices shift by the difference. With [`shapedInPose`](#a-model-shaped-in-another-pose) the cook takes it out |
| `globalScale` with cloth or chains | 1 | the game multiplies cloth colliders by `globalScale`, so colliders and simulation may sit wrong; untested on chains |
| Bone chain length | up to 32.7675 m | the game keeps twice the length in millimetres, in 16 bits: it holds the joints of a longer chain within 65.535 m of the joint it hangs from. A chain that spans more than 65.535 m at rest is an error |
| Bone chains on the character in the inventory, at the barber and in character creation | 256, everything it wears together (since 0.2.0-dev.33.42; the game alone has room for 32) | the ones past it hang still there, and `kiln.log` says once how many the character wants. In the world they swing: there the game simulates 512 at a time, of everybody around, and the others keep their last shape |
| Swinging chain joint with child bones, clip animation, chain collider, or cloth weights | none of those on a swinging joint | the game simulates swinging joints instead of playing their clip channels, while child bones, collider spheres and cloth simulation skin still follow the animated pose |
| Cloth and chain tuning numbers | the known-to-work ranges in [Physics](#physics) | written as asked; extreme values may freeze, collapse or destabilize the solver |

How many animated bodies a world holds is another limit, by their graphs and skeletons:
[Room for animated bodies](animations.md#room-for-animated-bodies-since-10).

A coarser LOD may use fewer materials (101 of the game's models do) and any joints of the skeleton. Primitives with identical vertices share a vertex group, as the game's LODs do.

Not written: sleeves, card clusters, and a skinned tree. None of them is needed for a creature. Cloth and bone chains are written when a mod asks for
them: [Physics](#physics).

### globalScale

`globalScale` doesn't resize a model. The game's models carry a size their skeleton was cooked at (1.3 on the Vukah) and it's already in their vertices and joints. At run time the client
multiplies only the cloth colliders by it, so without cloth the value does nothing. The cook stores what the `base` or the game's models on that skeleton store, and 1 on a skeleton of your own.
To change a creature's size, scale the glTF, or its `ScaleComponent` per entity.

### Status

- **Proven offline.** All 1,342 of the game's skinned models go through glTF and this cooker: indices identical, positions within about one quantum, the same joints and weights, and posed by a
  clip of their own they stay within 0.021 mm of the original. A creature authored and exported by Blender, cooked and posed, stays within 3.05 mm of Blender's own armature modifier
  (weights are stored in 255ths); its rest pose within 0.01 mm.
- **Proven on a dedicated server** (`mods/tests/skincheck`, 9 checks): the sample figure's own skeleton, clips and graph run in the server's animation engine, and model vertices skinned by the
  engine's joints land within 0.26 mm of the cook's numbers. The states a clone's AI asks for answer. A kill with no player around sets no Dead state, on the game's own Vukah either, so that part
  is left for the client.
- **Proven in a client:** a mod's own skinned held model with its own skeleton, clip and graph, drawn in a real client
  and seen by the owner on 2026-11-11: Kiln Equipment's Sunspire, a skinned model on a 2-joint skeleton with a looping
  clip and a one-state graph, in a copy of `Visuals_Staff_01_Magic_Basic01`.
- Since 2026-12-27, players have seen a custom creature model in a released mod.
  Its far LOD and shadow still need a client check.
  See [Manual checks](#manual-checks).

### On a dedicated server

A held model with moving parts is a template (a copy of one of the game's staffs) with a skinned model, a skeleton, a
clip and a graph. What a dedicated server does with it, from lab runs on server svn 1287369 with a mod whose files are
all its author's (a staff of 2 joints, one looping clip, a one-state graph), held by a `1_Player` with no client behind it:

| What | Does the server need it for a held model? | What happens without it |
|---|---|---|
| The template, under its GUID | **Yes.** The server spawns the held entity from it (a child of the player). Clients create that entity by the same GUID (read from `docs/re/content.md` 8.3, not run) | If the server has a different template (a mod that leaves the moving one out where nothing is cooked), every client shows the server's choice. A client that lacks the server's template does not create the held weapon at all ([network.md](../network.md), "A Kiln client that lacks a template"; read from the docs, not run) |
| The graph, skeleton and clip | **No.** The held entity has the server's graph components, but the server never starts its graph: its handle stays 0 for 15 s, for the game's own staff the same | Nothing for the held entity. kiln.assets warns once per missing file, and kiln.content refuses the template's graph field (`... is not a loaded keen::ObjectReference<keen::anim_graph::tool_graph::AnimationGraph2_0>`), so the copy keeps the base staff's graph |
| The skinned and rigid `RenderModel`s and blobs | **No.** A server has no `RenderModel`; kiln.content takes a model GUID there without checking it | kiln.assets warns per file, nothing else |

A template spawned by itself (not held) is different: then the server does run its graph. With the cooked files it runs
the mod's own (the head joint turns about 45 degrees every 10 steps, at 1.4 m as authored). Without them a copy made by
kiln.content runs the base staff's graph instead, and a template served raw that names a graph nobody serves gets an
instance that never becomes ready: the game logs `Trying to reset animation graph instance[graph ID = …] … but not
ready!`, and nothing crashes.

So a server needs no cooked files for a held model with moving parts, but it must define the same template GUIDs as the
clients. Define the moving template on every machine, cooked or not: where the cooked graph is missing, give it the
rigid model and leave the graph field out. The server then spawns the moving template, and each client draws it with
what it cooked. Not seen yet: a joined player's held entity (the runs used a `1_Player` with no client behind it), and
what a client shows when its cook differs from the server's.

### Validation

Besides the checks above, a cook reads the stream back: every vertex covered, weights sum to 255 in descending order, indices inside the map, offsets cumulative, the skeleton's GUID and joint
count. The report's `skin` section gives the joint counts and how far vertices are from their heaviest joint.

| Check | What it does | Needs |
|---|---|---|
| `python3 -m unittest discover -s tools/modelcook/tests` | Reading, the limits, cooked data posed as the client poses it against the glTF per its specification | nothing |
| `python3 tools/modelcook/tests/run_blender_check.py` | A creature authored and exported by Blender, cooked, posed, against Blender's own armature modifier | Blender |
| `python3 tools/modelcook/tests/game_skin_check.py stream` | Every skinned game model's stream through the writer, against the game's bytes | the game folder (`--game` or `KILN_GAME`) |
| `python3 tools/modelcook/tests/game_skin_check.py cook` | Every skinned game model exported to glTF, cooked, compared, posed by one of its clips | the game folder (`--game` or `KILN_GAME`), some minutes |
| `python3 tools/modelcook/tests/skin_render.py` | Draws cooked or game models in a pose, for your eyes | Pillow |
| `mods/tests/skincheck` on a dedicated server | The server's animation engine runs the skeleton, clip and graph; vertices skinned by its joints against the cook's numbers. Prints `skincheck: PASS` lines by itself. Servers have no models, so kiln.assets warns that the Vukah's override is skipped | a server |

### Building on it

What a tool that generates creature bodies needs:

**Input.** A model step as above. `name` is what the GUID follows from, `stem` what the files are called.

**Output**, in the recipe's `out` folder:

| File | What |
|---|---|
| `<stem>.bin`, `<stem>.blob` | The RenderModel and its GPU data, listed in `assets.json` with `--update-manifest` |
| `<stem>.model.json` | `{ guid, name, skeleton, joints, lods, materials, boundingBox, globalScale, morphs, attach }`: what a template or a block needs, without the binary. A dedicated server makes no model, but writes this file for one a creature can have, with `guid`, `name`, `skeleton`, `boundingBox` and `attach` only |
| `cook-report.json` | `steps[i]`: `guid`, `mode`, `checks`, `warnings`, `skin` |

**Using it in a template:**
- `ModelResource.model` is the model's `guid`.
- `AnimationGraphResourceComponent2.animationGraph` is the graph's `guid` (`<name>.graph.json`).
- **The graph's skeleton has to be the model's.** Each frame the client poses a model only if its `hierarchy` equals the pose's skeleton GUID, by value; otherwise the mesh gets no joints. A
  `<stem>.model.json` and a `<name>.graph.json` must name the same `skeleton`.
- A clone of a game creature also needs a graph that answers the state ids its AI and arsenal ask for. `mods/tests/skincheck/assets/cook.json` lists the Vukah's, and
  [animations.md](animations.md) says how a state takes an `id`. `mods/tests/skincheck/build-assets.py` makes the template copy.
- Gear on slots needs `slots` in the graph step: `SlotAttachment` and `SpawnImpact` colliders read them.

**From Python:** `cook/steps.py` `model(k, t, gltf_files, base, guid=..., target=..., global_scale=...)` is what a step runs, with `target` from `cook/skin.py` `Target.from_skeleton(sk, guid)` or
`steps.game_target(k, t, guid)`. `cook/skin.py` raises `SkinError` for what would draw wrong, with a message meant for the author, and returns warnings for the rest.

### Manual checks

These two sample creatures still need a client check (see [Status](#status)).
The checks deploy Kiln into your game folder and run on a local world, so the steps back up your saves first. They are
checks H3 and H4 of docs/re/npc-internals.md section 8.

```
python3 mods/tests/skincheck/build-assets.py
dotnet build mods/tests/skincheck/SkinCheck.csproj -c Release -o /tmp/skincheck
tools/client/client.sh backup-saves
tools/client/client.sh deploy --real --policy any --mod /tmp/skincheck
```

Start the game and load a local world, on the LOCAL tab. Commands go to a file, with `<game>` your Enshrouded folder; the answer is in `<game>/kiln/control/console/c.result.json`:

```
echo 'skincheck vukah still' > <game>/kiln/control/console/c.cmd
```

`kiln.log` is `<game>/kiln/logs/kiln.log`. At boot it should say `assets:` with no errors for the mod. In every check, look there for `[model_loader]`, `failed to initialize Animation Graph
Instance` and `Could not find description`: none should appear.

**1. A cooked mesh on the game's skeleton** (H3). `skincheck vukah still` puts a Vukah 5 m from you, friendly and standing still. It's a stick figure of tan tubes, the size of a Vukah.

- **Pass:** its limbs and head move through the Vukah's idle, smoothly, the tubes staying joined at the joints. Then `skincheck clear` and `skincheck vukah`: a hostile one walks to you and
  attacks, and hits land about where the arm swings. `skincheck kill` shows it die.
- **Fail:** vertices shoot off to the world's origin or far away (spikes: the joint map or weights are wrong); limbs swap sides or the figure is mirrored (the bind matrices); the mesh stands
  still while the shadow or the hit boxes move (no joints arrive: compare the model's `hierarchy`); it disappears at some angles when an arm swings out (culling: see below).

**2. A creature of our own files** (H4). `skincheck clear`, then `skincheck figure still`. A figure of tubes about 2 m tall, with a club in its **right** hand. Its own skeleton, clips, graph and
model; only the behaviour is a copy of the Vukah's.

- **Pass, standing:** it breathes slowly: chest and arms move about 4 degrees over 2 seconds.
- **Pass, as an enemy:** `skincheck clear`, then `skincheck figure`. It sees you, comes at you with its legs swinging (the walk or the run), and swings the club overhead and down when close. Hitting it
  flinches its chest. `skincheck kill`, or your own weapon: it falls on its back and stays, then disappears as any enemy does.
- **Fail:** T-pose or stuck in one pose (the graph isn't running, see the log lines above), a state it never leaves (a state id the AI asks for is missing from the recipe: note what it was
  doing), the club in its left hand (mirrored).

**If the first check fails and you want the second:** quit, `build-assets.py --no-override`, build and deploy again. The Vukah then keeps its own model.

**What to note even when it passes:**
- a culling pop: the model's box is the exact bind-pose bounds, as in the game's own models (a step's [`bounds`](#bounds) widens it), and how the renderer culls a mesh animated outside it wasn't read;
- whether the far LOD (back away about 50 m) is the coarser body, with no jump in pose;
- whether the shadow follows the pose.

**Afterwards:** quit the game, then `tools/client/client.sh undeploy --real`. Don't use `level`, `xp` or `skillpoints` for these checks: on a real client they can fire Steam achievements.

## Regions of the player's body

Since 0.2.0-dev.33.34. Not yet seen in a real game.

A **region** is a part of the game's own body that a mod can hide: the ears, say, so that the mod's own can take their place. The mod says
where the part is. The cook on the player's PC does the rest: for every model of that body slot in the player's game (every head, of both
sexes) it makes a patch that closes the skin over the part, curved like the skin around it. The player keeps their own face and skin. The
files are made from the game's data, so they stay in `assets/cooked/` and no package holds them (`kiln pack` stops at one, KILN047).

A `bodyRegions` block needs no step in `cook.json`:
```json
{ "format": 1,
  "bodyRegions": {
    "human-ears": { "name": "Ears", "of": "Head",
      "volumes": [ { "center": [0.1, 1.733, -0.024], "radii": [0.034, 0.076, 0.056], "mirror": true } ] } } }
```
A region that code defines needs a step, since the cook can't see code: `{ "op": "region", "name": "human-ears", "of": "Head", "volumes": […] }`,
with the same values as in the code. A step wins over a block of the same name.

- `of`: the body slot whose models the part is cut from: `Head`, `Hair`, `EyeBrow`, `Beard`, `Neck`, `Collar`, `Chest`, `Waist`, `Crotch`,
  `UpperArms`, `LowerArms`, `Hands`, `UpperLegs`, `LowerLegs` or `Feet`.
- `volumes`: ellipsoids, each with a `center` and `radii` in metres. They are written in the rest pose of the glTF that
  `kiln skeleton player` writes: y up, +z forward. `"mirror": true` takes the other side of the body too.
- `model`: a closed glTF mesh of yours in the same space, for a shape that ellipsoids don't fit. What is inside it is the region.
- `bone`: a bone of the player (`j17_Head`) or a group (`Head`, `Neck`, `Spine`, `Arms`, `Hands`, `Legs`, `Feet`, `Body`, …): everything
  weighted at least half to it.

Give at least one of `volumes`, `model` and `bone`; with several, the region is all of them together.

**What the cook writes:** `assets/cooked/<model>.<shape>.region`, one for each model the region touches. `<shape>` follows from the region's
values and its mesh file, so two mods with the same region share it. The cook report lists the models it patched and the ones it left, with
the reason. A file an earlier cook made of a region that has changed or gone is deleted. A dedicated server makes none.

**Limits:**
- A region that touches no model of its slot is an error, in one line that names it. A player's cook goes on without that region.
- One region hides one part of a model. Where it reaches into a part with another material, those vertices stay, and the cook says so.
- Cloth is not patched.
- Hair and beards are loose strips rather than a skin, so they get no patch: a strip goes whole when at least half of it, or its root on the
  scalp, is inside the region, and otherwise stays as it is (the cap under the hair stays too).
- The patch does not move with the model's own shapes (the ones a hood or hat uses).
- A piece that lies in the region as a whole (nothing of it sticks out to join) is only folded away.
- Try your volumes on several heads: their shapes differ, and a volume that is too tight leaves a rim or a hollow.

## Physics
Since 0.2.0-dev.31 the cook writes **cloth** (a primitive the game simulates as cloth: a banner, a cape, a skirt) and **bone chains** (2 to 8 joints
of the model's own skeleton that swing: a pendant, a tail, a braid) into a mod's models. The game simulates them on each player's machine with its
own cloth and chain code; a dedicated server only serves the cooked files, and Kiln adds no hook and no runtime call, except for chains with a
[`wind`](#wind-on-a-chain). Players need the mod.

**On, not yet confirmed in a game.** The two cook features, `modelcook.cloth` and `modelcook.chains2`, are on: a model with an entry in
`assets/physics.json` or a body with `cloth`/`chains` is cooked with them, no switch needed. The game has not yet been seen to draw a Kiln-cooked
cloth or chain (guided check `16e-cc16e`): if yours hangs wrong, the cook's fabric or the fixed tuning below may be why; please report it. A
recipe that lists them under `"experimental"` still cooks: that key only matters for a cook feature a release holds.

### Step by step
1. **Model it.** Cloth is one glTF primitive of its own (its own material slot in Blender), with real triangles: a quad strip, a cape, a skirt.
   Chains are a line of bones of **your own skeleton** (or your [own bones on the player](#own-bones)), each link with a length, nothing hanging
   below the last. Keep scale 1 everywhere.
2. **Say what moves.** Write the model's entry in `assets/physics.json` (below): for cloth, `pin` per vertex (1 on the edge that holds, 0 on what
   hangs); for a chain, its first and last swinging bone. Or let the Blender helper write it from a painted vertex group
   ([From Blender](#from-blender)). For a creature's body, put the same entries in the body block instead
   ([npc-blocks.md](npc-blocks.md#model-physics)).
3. **Cook it** as any model: a `model` step in `assets/cook.json` names the glTF (a worn look and a body's model are model steps too), then
   `kiln build` (or `kiln cook` in the mod's folder). The cook finds the entry by the model file's path and refuses, with the field named,
   anything it cannot write; nothing is written then.
4. **Look at it in the game**: place, wear or spawn the thing, walk past it, turn, teleport and reload. The cook's report (`assets/cooked/cook-report.json`)
   lists each model's cloth particles and chain joints.

### assets/physics.json
One file names every model's physics, by the model file's path in the mod (as a recipe step, a worn look or a body names it). A body block's
`cloth` and `chains` are the same entries ([npc-blocks.md](npc-blocks.md#model-physics)); a model that both name is refused. Schema:
[schemas/physics.md](schemas/physics.md).
```json
{ "format": 1,
  "models": {
    "models/banner.gltf": { "cloth": [ { "mesh": 0, "primitive": 0, "particleIds": [0, 1, 2, 3], "pin": [1, 1, 0, 0], "massKg": 0.3 } ] },
    "models/pendant.glb": { "chains": [ { "rootJoint": "pendant_0", "tipJoint": "pendant_2" } ] } } }
```
| Field | Default, known to work | Meaning |
|---|---|---|
| `mesh`, `primitive` | required, 0 or more | the glTF mesh and its primitive, by their indices in the file (one node may use it) |
| `particleIds` | every vertex its own | one id per POSITION element: equal ids weld the copies a UV or normal seam made (within 1e-6 m, the same skin). Particles are numbered in the order their id first appears |
| `pin` | required, [0, 1] each | one per particle: 1 holds it on the model (it follows its joint, or stays put on an unskinned model), 0 lets it hang; between makes it heavier and limits its motion |
| `massKg` | 1, [0.001, 100] | the whole cloth's mass (must be > 0, float32), spread over its particles by the area around each; values outside [0.001, 100] warn |
| `gravity` | 9.81, [0, 50] | m/s², downwards (float32); values outside [0, 50] warn |
| `damping` | 0.4, [0, 0.99] | float32; values outside [0, 0.99] warn |
| `stiffness` | 0.8, (0, 1] | one stiffness for stretch and bend (float32); values outside (0, 1] warn |
| `colliders` | none | spheres `{ "type": "sphere", "x", "y", "z", "radius", "joint" }` and capsules `{ "type": "capsule", "a": {…}, "b": {…} }` in bind pose (metres, glTF axes; on a model attached to one joint, in the file's space like its vertices, the joint at the origin), radius > 0 (known to work up to 8 m; larger radii warn); on a skinned model each names the joint it follows (both ends of a capsule the same one), on an unskinned one none. All colliders of a model: up to 32 spheres work, a capsule counting two ([Limits](#limits)) |
| `rootJoint`, `tipJoint` | required | a chain from the first joint that swings to the last, along one branch of the skeleton |
| `particleMassKg` | 1, [0.001, 100] | one moving joint's mass (must be > 0, float32); values outside [0.001, 100] warn |
| `damping` (chain) | 0.01, [0, 0.99] | float32; values outside [0, 0.99] warn |
| `stiffness`, `bendStiffness` (chain) | 10000, [1, 1000000]; 5, [0, 1000000] | the game's own coefficients (float32); values outside warn |
| `particleRadius` | 0, [0, 1] m | stored in u16 millimetres (up to 65.535 m); values above 1 m warn |
| `gravityScale` (chain, since 0.2.0-dev.33.34) | 1, [0, 2.55] | how much of gravity pulls on the chain; 0 floats |
| `angleLimit` (chain, since 0.2.0-dev.33.34) | none, [0, 180] | the degrees each link may bend away from its rest |
| `reach` (chain, since 0.2.0-dev.33.34) | 1, 2, 3, 3… m | how far each joint may get from where the pose has it: one number, or up to 7 from the root on, the last standing for the joints after it |
| `inertia` (chain, since 0.2.0-dev.33.34) | 0.2, [0, 2] | how much of the body's own motion the joints take over |
| `wind` (chain, since 0.2.0-dev.33.42) | 0, [0, 10] | how much the game's breeze moves the chain: 0 not at all, 1 a little, for long hair ([Wind on a chain](#wind-on-a-chain)); values above 10 warn |
| `colliders` (chain, since 0.2.0-dev.33.28) | none; up to 4 work ([Limits](#limits)) | spheres `{ "type": "sphere", "x", "y", "z", "radius", "joint" }` the chain does not pass through, written like a cloth's. Spheres only: the game reads no capsule for a chain, and gives a chain with more than 4 none of them (the cook warns) |

Everything else is fixed: cloth wind 2, drag 0.6, lift 0.3, linear inertia 0.6, angular and centrifugal inertia 0.3, tether stiffness 0.6, phase
compression 0.8 and stretch 1, motion stiffness 1, friction 0.5, solver 300 Hz, motion radii 4 m; chains gravity 9.81 (times `gravityScale`), angular
and centrifugal inertia 0.2, friction 0.1, drag 0 (but for `wind`), compression 0.7, stretch 1, and, unless the chain gives its own, linear inertia 0.2, motion radii
1, 2, 3, 3, 3, 3, 3 m and no angle limit.

### A mane and a tail
A horse of the mod's own, with a mane of three joints hanging from the second neck joint and a tail of four hanging from the pelvis:

```json
{ "format": 1,
  "models": {
    "models/horse.gltf": {
      "chains": [
        { "rootJoint": "mane_0", "tipJoint": "mane_2", "particleMassKg": 0.3, "particleRadius": 0.03,
          "colliders": [ { "type": "sphere", "x": 0, "y": 1.45, "z": 0.45, "radius": 0.14, "joint": "neck_1" },
                         { "type": "sphere", "x": 0, "y": 1.65, "z": 0.62, "radius": 0.11, "joint": "neck_2" } ] },
        { "rootJoint": "tail_0", "tipJoint": "tail_3", "particleMassKg": 0.6, "damping": 0.05,
          "colliders": [ { "type": "sphere", "x": 0, "y": 1.1, "z": -0.55, "radius": 0.24, "joint": "pelvis" },
                         { "type": "sphere", "x": 0, "y": 0.8, "z": -0.6, "radius": 0.17, "joint": "pelvis" } ] } ] } } }
```

The sphere centres are in the model file's own coordinates, in the pose it was bound in: put an empty where the neck and the
rump are in Blender and copy its place (glTF has y up, so Blender's z is `y` here and Blender's -y is `z`). A sphere
follows its joint, so it stays with the neck when the clips move it. Weight the mane's and the tail's vertices to their
own joints.

**What the game does with chains and with cloth** (read in the client's code; nobody has seen a Kiln-cooked one move yet):

| | Bone chains | Cloth |
|---|---|---|
| Gravity | Yes | Yes |
| Wind | With the chain's own [`wind`](#wind-on-a-chain); the game itself works out the wind for a chain and does not use it | Yes (fixed strength) |
| What it does not pass through | Spheres, up to 4 per chain | Spheres and capsules, up to 32 spheres a model |
| Together with animation | The joint the chain hangs from follows the clips; the chain's own joints only swing (no clip may move them) | Pinned particles follow the animated model, the rest swing around it |
| LODs | Any number | One |

### Wind on a chain
Since 0.2.0-dev.33.42 (mod API 0.2.82). Long hair, a tail or a ribbon hangs dead still while the character stands. A `wind` on its chain lets the game's breeze move it, the same
one that moves the game's capes and banners: the chain leans a little and swings as gusts come and go over seconds.

```json
{ "rootJoint": "hair_0", "tipJoint": "hair_5", "wind": 1 }
```

| `wind` | Leans on average | In lulls and gusts | Good for |
|---|---|---|---|
| 0.3 | 4 degrees | 0 to 9 | a thick braid, a heavy tail |
| 0.5 | 7 | 0 to 15 | hair that should only just live |
| 1 | 14 | 0 to 28 | long loose hair, a light tail |
| 3 | 37 | 5 to 62 | ribbons, strips of thin cloth |
| 10 | 68 | 45 to 78 | something that nearly flies |

These numbers are worked out with the game's own formula, for a chain of 5 joints with nothing holding it back. Nobody has judged them in a game yet,
so start at 0.5 to 1 and try. A higher `bendStiffness` and an `angleLimit` hold a chain stiller, a smaller `gravityScale` lets it lean further, and
the mass changes nothing.

- **Neighbours don't move in step.** Each chain of a model meets a gust at a moment of its own, and so do two characters who stand apart.
- **The limits hold:** `angleLimit`, `reach` and the chain's spheres hold it back as before. Past 10 a chain only follows the air more closely. No
  number throws it about.
- **The direction is the game's**, the same for everybody and always. The weather doesn't change it, nor does a roof.
- **Who sees it:** every player with the mod, on characters and creatures. It is only drawn, nothing is sent. In the game's code the character in the
  inventory, at the barber and in character creation goes the same way, with room for 256 chains on the whole figure; nobody has seen it there yet.
- **0 or no `wind`** cooks the same bytes as before, and a mod without one costs nothing.
- **Can this game do it?** `Capabilities.Is(Visuals.LineWindCapability)`. On a game version Kiln doesn't know yet, the chains hang as if they had no
  `wind`, and the log says so once.
- **An older Kiln** can't cook the field: its cook stops and names it.

**Rules the cook checks** (errors when the format or this version can't write it; warnings for everything else):
- **Cloth:** every triangle has an area and three particles (after welding), a face once (no back faces), an edge in at most two triangles, every
  particle in a triangle, and every connected piece holds a particle with pin 1. At most 65,535 particles and render vertices per cloth mesh, 255
  cloth meshes per model, 255 colliders per model (u8/u16 field widths). A model with cloth has **one LOD** and **no morph target on a cloth
  primitive** in this version. Shapes on the model's other parts are fine, but the cloth doesn't follow them, so a small gap at the seam is possible
  (measured on the game's armor: 6 to 23 mm at the median). A non-unit `globalScale` or tuning numbers outside the known-to-work ranges warn and cook as asked.
- **Chains** need a **skeleton of the mod's own** (a skeleton step or a body's model): the game's skeletons, the player's too, are moved by the
  game's animations, so none of their joints can swing; bones of your own on the player's skeleton can ([Own bones](#own-bones)). The root's parent stays animated (the anchor, joint index < 256), a chain is 2 to 8 joints
  (more would overrun the game's fixed storage), no joint swings in two chains, bones are rigid and unit scale in this version, links have a
  length, and the rest shape spans 1 to 65,535 mm (u16). Chains longer than 32.7675 m, children hanging below a swinging joint, clips animating a
  swinging joint, chain collider spheres on a swinging joint, non-unit `globalScale`, and tuning numbers outside the known-to-work ranges all warn
  and cook as asked.
- **Cloth and chains on one model:** a cloth vertex weighted to a swinging joint warns and cooks as asked (the cloth's simulation skin follows the
  joint's animated pose, not the swing).
- Not written, refused where asked: sleeves, simulated morph targets, per-vertex stiffness, a second cloth LOD, non-rigid chain bind poses.

**The fabric** is Kiln's own, not the game's cooker: every triangle edge is a distance constraint, every pair of triangles sharing an edge adds one
between their far corners, constraints run in independent batches, each particle is tethered to its nearest pinned particle along the mesh, and
the mass is spread by area. It may hang stiffer or looser than the game's own cloth.

**Chains** keep the model's whole skeleton. Vertices on a swinging joint are skinned to a slot of its own after the model's other joints; the cook
writes each chain's rest shape from the joints' bind pose. A chain's id follows from the mod, the model file and its root and tip.

**A game update** that moves the game's cloth or chain types makes the cook refuse physics for that build ("this game's cloth types differ …");
models without physics cook as before.

### From Blender
`tools/modelcook/blender/kiln_physics_export.py` writes a model's entry from what you painted: a vertex group `pin` (1 holds, 0 hangs) on the
cloth's mesh objects, and the bone names of each chain. In Blender it exports the glTF too, so the ids match that file:
```
blender -b scene.blend --python tools/modelcook/blender/kiln_physics_export.py -- \
    --gltf MOD/models/cape.gltf --key models/cape.gltf --object Cape --pin-group pin --mass 0.8 --chain tail_0:tail_3 --out MOD/assets/physics.json
```
Without `--object` it reads a glTF exported with Attributes on, from a float point attribute named `_KILN_PIN`. The physics.json it writes is
read back with the cook's own reader; edit it by hand as you like.

### What the cook checks of a cooked model
Next to the [validation](#validation-every-cook) of every model: cloth selectors one-based and complete, every cloth array the size its partners
say (all 320 cloth meshes of the game keep these relations), totals; every swinging joint's slot after the others, and
each chain's packed rest shape within half a code of its stored matrices. Engine facts: [docs/re/models.md](../../re/models.md) section 9.

Sample: `mods/samples/ModelPhysics` (a banner from `assets/physics.json` and a three-joint pendant from a body block). Lab test: `mods/tests/model-physics-test` (a dedicated server: the cooked files through kiln.assets and the game's reflection; nothing is drawn there). Guided check `16e-cc16e` with its fixture `mods/tests/model-physics-client` (a banner to place, a worn cape, a creature with a pendant; [client-pass.md](../client-pass.md)).

## Own bones
Since 0.2.0-dev.33.34, not yet seen in a real game. A mod gives the player's character bones of its own: a **bone set** hangs them below any of the
player's 102, models are skinned to them as to any bone, and they swing by themselves, are moved by [clips](#clips-for-bones) and code, or both.
The game goes on playing its own animations on the player's bones. The blocks, the code (`CharacterBones`) and the limits:
[character-bones.md](character-bones.md).

### The set's file
1. Write the player's skeleton from your game: `kiln skeleton player player.glb --body none`. A body written with it is the game's: it never goes
   into your mod.
2. In Blender, add your bones to the armature below any of the player's. Name them with letters, digits and `_` (`tuft_0`), not `j` and a digit; 1 to
   153 of them. Keep scale 1 (Ctrl+A, All Transforms).
3. Keep all 102 of the player's bones, each on its parent. Where one is more than 2 mm from where the game has it, the cook warns: your bones are
   placed against the game's.
4. Export as glTF. A mesh in this file isn't read, but it ships with the file: leave `reference_body` out of the export.

Name the file in a blocks file, or declare the set in code and give it a step in `assets/cook.json`
(`{ "op": "boneSet", "name": "tufts", "model": "models/tufts_bones.gltf", "swing": [ … ] }`):
```json
{ "boneSets": {
    "tufts": { "model": "models/tufts_bones.gltf",
               "swing": [ { "rootJoint": "tuft_0", "tipJoint": "tuft_2", "particleMassKg": 0.1,
                            "colliders": [ { "type": "sphere", "x": 0, "y": 1.62, "z": 0, "radius": 0.11, "joint": "j17_Head" } ] } ] } } }
```
A line under `swing` is written like a chain of [physics.json](#assetsphysicsjson), with the same numbers and limits (2 to 8 joints a line), over
bones of your own. It hangs on the bone above `rootJoint`: a bone of the player's, or one of yours that doesn't swing.

### Models on a set
A look names the set it is weighted to: `"look": { "model": "models/plume.glb", "bones": "tufts" }`. A step of `cook.json` takes `"bones"` too.
Export the model from the same armature, weighted to the player's bones and yours; it needs none of your bones it has no weight on. `attach` may name a
bone of the set for a mesh without a skin. Cloth of the model is written in `assets/physics.json` as ever, weighted to bones that don't swing; its
chains come from the set, so it names none of its own there. One glTF file is cooked on one skeleton: give a second look with another set, or none, a
copy of the file. A set is of the mod that declares it: another mod's models can't be cooked on it.

**Where a look on a set can be worn** depends on the set:

| The set | Where |
|---|---|
| Every bone of yours swings | Anywhere a look goes, the game's own slots too (armor, cosmetics, hair and beards, body parts) |
| Some bone doesn't swing (for a clip or code to move) | A part in a place of your own (`bodyParts` with `"place"`). In the game's own slots the game poses the model itself, so Kiln refuses the look there and names the bone |

### What the cook writes
`assets/cooked/<set>.kbones` (your bones, their rest and what swings), and for a set with a bone that doesn't swing `assets/cooked/<set>.skeleton`, the
player's skeleton with your bones after it, under a GUID that follows from the mod's id and the set's name (`"was"` keeps it through a rename), with
its entry in `assets.json`. That file is a copy of the game's skeleton, made on each machine from its own game: it is in `assets/cooked/`, which never
ships (`kiln pack` stops at one, KILN047). A server's cook writes the same files.

## Clips for bones
Since 0.2.0-dev.33.34, not yet seen in a real game. A clip is one animation of a glTF file, for the player's bones, a set's own, or both: Kiln lays it
over the game's animation, while a state you name lasts or when code plays it.

Animate the armature of `kiln skeleton player` (with your set's bones added, for those). Export the animation; nothing else in the file is needed.

```json
{ "boneClips": {
    "nod": { "gltf": "models/nod.glb", "bones": { "Head": 0.7, "Neck": 0.3 } },
    "wag": { "gltf": "models/wag.glb", "set": "tufts" } } }
```
| Key | Meaning |
|---|---|
| `gltf` | The file. A clip holds your motion only, no game data |
| `animation` | Which animation, when the file has several |
| `set` | The bone set whose bones it moves too |
| `bones` | The bones it moves, a list or each with a weight 0 to 1: bones (`j17`, `j17_Head`, a set's bone by name) and groups (`Head`, `Neck`, `Shoulders`, `Spine`, `Hips`, `ArmL`, `ArmR`, `HandL`, `HandR`, `LegL`, `LegR`, `FootL`, `FootR`, `Arms`, `Hands`, `Legs`, `Feet`, `Body`). A single bone's weight wins over its group's. Left out: every bone the animation moves |
| `keepsDirection` | Bones of the player's that keep the direction the game gave them while the ones above them move |
| `loop` | Default true |

The cook takes what each bone does relative to its parent, 30 times a second, from where the file has it at rest, and carries it onto the game's own
bones, so a file whose bone axes an editor turned moves the same way. A bone gets a track when the animation takes it away from its rest; a bone
`bones` names also when it only holds it there. A swinging bone is left to swing. `j0`, the bone the character stands on, is left out unless `bones`
names it, and a moving object that is no bone (the armature itself) is left out with a warning. It writes `assets/cooked/<name>.kbclip`, at most
65,535 frames (36 minutes) and 32 MiB. A recipe step for a clip declared in code: `{ "op": "boneClip", "name": "nod", "gltf": "models/nod.glb" }`.

## Sample
`mods/samples/ModelSample`:
- the Bronze Sword becomes a cube-blade sword (override);
- `Kiln_Sample_TowerSword` (crafted by hand from one twig) has its own tower model and visual template.

Building: `build-assets.sh` runs the recipe. The managed part only logs PASS/FAIL for the new item's references.

The cube sword carries a chirality marker, a right-handed spiral of small cubes. With the blade upright, the strands
nearest the camera rise to the right ("/") when the handedness conversion is right.

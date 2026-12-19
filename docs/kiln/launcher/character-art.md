# Character art: the data contract (Game art kind `character`), format 1

What `kiln_manage::gameart::extract_character` writes into `<data>/character-assets/` for the launcher's 3D character
preview, and what the renderer (`launcher/src/editor/kiln/`) and the look → parts resolver
(`launcher/src/editor/kiln/look-parts.js`) read. How it is made: [gameart.md](gameart.md#the-character-recipe-charactermodrs-recipe-1).
Origin: the dev33 character preview study's spike (`tools/charpreview/extract.py`, branch `dev33/char-preview-study`).
Compared with the spike: ALL character art at once (not one look), one file per model / texture (shared by every
look), morphs NOT baked (the renderer applies them), the mesh NOT posed (the pose is baked bone transforms), BCn kept
(KTX2) with a WebP fallback, ids instead of slot-named files.

## 1. Where it is

- Folder: `<data>/character-assets/` (the launcher's data folder; `$KILN_CHARACTER_ASSETS` overrides, debug builds also
  look in `launcher/assets-local/character/`).
- URL: the `kiln-asset` protocol, prefix `character/`: `kiln-asset://localhost/character/index.json`
  (Windows: `http://kiln-asset.localhost/character/index.json`). Same helper as the editor's art
  (`convertFileSrc("", "kiln-asset")` + `character/<rel>`). A missing file answers 404.
- Made by `app_assets_import(kind: "character")` (task "Prepare character art"); `app_assets_status().character` says
  whether it is there and current (same fields as `editor`: `present`, `bytes`, `source`, `build`, `gameBuild`,
  `current`, `canExtract`, `task`, `counts`, `extracted`, plus `problems`: the first 50 problem lines). Rust:
  `kiln_manage::gameart::extract_character`. TS: `AssetsStatus.character` (optional), `appAssetsImport("character")`.
- Never in the repo, never downloaded, never written into the game folder. A dedicated server has no client art: no 3D.
- Size on the real client (data 1326332 / Steam 27410447): 25 creator + 29 NPC presets, 61 colours, 118 items,
  141 models, 58 materials, 238 textures, 23 gradients; 275 MB (KTX2 215 MB with mips, WebP 30 MB, geometry 29 MB);
  under 3 s on the PC.

```
character-assets/
  .source.json          kind "character", recipe, game build, counts, bytes, problems (like the other Game art kinds)
  index.json            everything below (section 3); the only file a renderer must read first
  geo/<modelId>.bin     one RenderModel, LOD 0, all its vertex groups (section 4)
  tex/<texId>.ktx2      one material texture, BCn kept as the game stores it, top mip capped at 1024 (section 5)
  tex/<texId>.webp      the same texture decoded to 8-bit, lossless WebP, capped at 512 (the fallback, section 5)
  grad/<colorId>.webp   a hair/beard colour gradient (256x1 RGBA, sRGB), lossless WebP
```

All ids are 8 lower-case hex digits unless said otherwise:
- presets, colours, items: the game's own ids (`presetId`, `colorPresetId`, item id = FNV-1a-32 of the item GUID's 16
  bytes as stored). These are the ids of the save's look bytes, Kiln's look layer and
  `launcher/src/editor/data/character-looks.json`. Item `00000000` = "none" (the beard None).
- models, materials, skeletons: FNV-1a-32 of their GUID (the same function). The extractor refuses a collision.
- textures: 16 hex digits = the content hash's `h0` and `h1` (`ContentHash`), so two materials that share a texture
  share the file.
- `guid` fields are the canonical lower-case GUID text (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`).

## 2. Space and units

- **Right-handed, metres, y up, the character faces +z.** The game is left-handed; every position, normal, tangent,
  morph delta, bound, bone transform and matrix here is already mirrored on x (as tools/kfc's glTF export and the
  spike): `p = (-x, y, z)`, normals the same, tangent xyz the same and **w negated**, quaternion `(x, -y, -z, w)`,
  matrix `S·M·S` with `S = diag(-1, 1, 1, 1)`. Index order is kept: triangles are counter-clockwise around their normals
  (three.js front faces).
- **Cameras: `index.yawSign` = -1.** The creator's `yaw` (degrees) is negated in this space (the spike's tile match).
  `pitch`, `fov` degrees; `distance` metres; `lookAt` is in game space as the game stores it: mirror its x like
  everything else (`[-x, y, z]`). The extractor writes `lookAt` already mirrored and says so (`mirrored: true`).
- Matrices are column-major 16 floats (three.js `Matrix4.fromArray`).

## 3. `index.json`

```jsonc
{
  "format": 1,                 // this contract; a renderer refuses a different major (the first number)
  "recipe": 1,                 // the extractor's recipe (re-extract when it changes; status says so)
  "game": { "build": "1326332", "kfcVersion": "1326332|^/game38/...", "steamBuild": "27410447",
            "unpatched": false },  // true: read from a mod loader's kept originals (section 7)
  "yawSign": -1,
  "texCap": 1024, "fallbackCap": 512,
  "blendShapes": ["Female", "Hat", "Hood", "Jaw01", ..., "LegsFeetTight01"],  // keen::BlendShapeFlags, bit i = name i
  "partSlots": [ ... ],        // the model-choice table (below)
  "views": { "pregame": { "fullBody": View, "head": View, "eyeColorView": View, "presetView": View, ... },
             "ingame":  { ... } },
  "presets": [ Preset, ... ],  // the creator's order (number 1..N), then the presets it does not offer (number 0)
  "lists": { "skin": [colorId], "hair": [colorId], "eyes": [colorId], "eyebrows": [colorId],
             "hairstyles": [itemId], "beards": [itemId /* "00000000" = None */], "voices": [voiceId] },
  "colors":    { "<colorId>": Color },
  "items":     { "<itemId>": Item },
  "itemNames": { "<debugName>": "<itemId>" },     // for a mod's `Like` / `Model = "item:<name>"`
  "models":    { "<modelId>": Model },
  "materials": { "<materialId>": Material },
  "textures":  { "<texId>": Texture },
  "skeletons": { "<skeletonId>": Skeleton },
  "poses":     { "male": Pose, "female": Pose },  // the creator's still pose (section 6); a missing one = bind pose
  "problems":  ["..."]          // what could not be made (also in .source.json); the rest is still usable
}
```

**View** (`FbUiCharacterView`, 28 B, fields by the game's names):
`{ "lookAt": [x, y, z], "distance": m, "pitch": deg, "yaw": deg, "fov": deg, "mirrored": true }`. The game's own
numbers except `lookAt` x (mirrored, section 2). Every view of `characterCustomizationPregame` / `…Ingame` is listed
under its reflection field name (pregame: `fullBody`, `head`, `eyeColorView`, `presetView`, and the others the game
has). The yaw is NOT negated in the file: apply `yawSign`.

**Preset**:
```jsonc
{ "id": "8dda1c5c", "guid": "...", "number": 1,          // number: the creator's tile number, 0 = not offered (NPCs)
                                                         // guid: the preset object's GUID, creator presets only
  "gender": "male" | "female",
  "voice": "28c5c26c",
  "parts": { "head": itemId, "hair": itemId, "beard": itemId, "neck": ..., "collar", "chest", "waist", "crotch",
             "upperArms", "lowerArms", "hands", "upperLegs", "lowerLegs", "feet",
             "armourHead", "armourUpperBody", "armourArms", "armourLowerBody", "armourFeet" },   // "00000000" = empty
  "colors": { "skin": colorId, "hair": colorId, "beard": colorId, "eyes": colorId, "eyebrows": colorId },
  "previewImage": "<UiTextureResource guid>",   // creator presets only; the picture is the editor art's
                                                // looks/preset/<id>.webp (kiln-asset prefix editor/)
}
```
`parts` keys are the field names of `CharacterPreset.references` (the game's); a key the game does not have is left out.
The `armour*` parts are the creator's starter clothes (owner decision 4: the creator look).

**Color**:
```jsonc
{ "kinds": ["hair"],                 // the creator lists it is in (skin, hair, eyes, eyebrows); [] = NPC only
  "number": { "hair": 3 },           // its 1-based number per list
  "color": [r, g, b],                // HdrColorRgb × intensity, floats as stored (hair colours: 0, they use the gradient)
  "tint": [r, g, b],                 // the bytes the game puts in the instance (study 3.5 "linear" reading):
                                     // round(clamp(color, 0, 1) × 255); the shader uses tint / 255 unconverted
  "ui": [r, g, b],                   // uiDisplayColor (the creator's swatch, sRGB floats) or null
  "gradient": { "file": "grad/<colorId>.webp", "size": [256, 1], "srgb": true } | null,
  "knowledge": "00000000" }          // knowledgeRequirementQuery id (0 = always offered)
```
Hair and beard draw through the gradient (owner decision 3: a mod colour draws the `Base` colour's gradient, as the game
does today). Skin, eyes and eyebrows use `tint`.

**Item** (an `ItemInfo` of a body part, hairstyle, beard or starter clothes):
```jsonc
{ "guid": "...", "name": "VC_Hair_PonyBun",            // debugName
  "slot": "BodyPart_Hair",                             // equipment.slot (keen::EquipmentSlot name)
  "visualModel": modelId | null,
  "visualModels": [ { "mask": ["Female"], "model": modelId | null } ],   // EquipmentModel entries in order, all kept
  "hideMask": ["BodyPart_Hair", ...],                  // equipment.hideMask names
  "blendShapeMask": ["Jaw03", ...],                    // equipment.blendShapeMask names
  "tints": [[r, g, b], [r, g, b], [r, g, b]] | null }  // the item's own colours (below)
```
Which items are in the set: every non-Dummy `VC_*` item (body parts, hairstyles, beards, haircaps) and every item a
CREATOR preset (`number` ≥ 1) names (the starter clothes; owner decision 4). An NPC preset (`number` 0) is listed with
all its parts, but only its `VC_*` items are extracted: its own clothes are not in `items` (with them the art is
614 MB of KTX2 instead of 215). Nothing else: a mod's `Like` naming another game item is not in the set. The preview
then draws the game's own part for that slot (the look bytes' item, else the preset's) and lists it as
`mod-undrawable`; it does not draw the stand-in figure for it.
A `visualModel` / `visualModels[].model` id may be missing from `models` when that model could not be extracted (it
is named in `problems`), and a `visualModels` entry may have `"model": null` (an entry of the game's data without a
model: it is kept because it still wins step 3's first match). **Never a blank slot** (owner rule): for a part that
should draw and has no model here, the resolver draws the next fallback (the look's part → the part the look bytes name
→ the preset's part) and reports it. Only a hidden part (step 2) or an empty armour slot draws nothing.

**Item colours** (`tints`; docs/re/building.md 3.2 step 4 and 3.2.2): a worn item in an `Armor_*` slot (the starter
clothes) draws with its own three colours when its `itemColorCombinationSetup.isSet` is set: `color0..2`
(`keen::Color` 0xAABBGGRR) as RGB bytes. The client copies them into the slot's instance and the shader multiplies them
as bytes/255, with no conversion (the same unit as a colour preset's `tint`), into the material's tint masks
`tint0..tint2` that its `tintBits` enable (char-preview-study REPORT 3.5, 3.6 step 1). `null`: the item sets none
(`isSet` clear) and the game keeps no colours for the slot; draw its albedo as it is (white tints, the identity). A
material with `tintBits` 0 has no tint masks: its colours are in its albedo and `tints` changes nothing. (Client
27410447: the creator presets' only starter item, `Armor_T0_Starter_Legs`, is such a case twice over: `isSet` clear with
white colours, and its material `armor_n_ear_rags_02` has no tint masks.) Body parts (`BodyPart_*`) take the
character's colour presets instead. In game a dye on the worn item (`ColorPaletteItem.paletteItemId`) replaces the item's own colours;
the index holds the item's own only.

**partSlots** (the model choice, docs/re/building.md 3.2 and the spike's `choose_model`), in the game's order:
```jsonc
[ { "part": "head", "hide": "BodyPart_Head", "mask": ["Female"] },
  { "part": "hair", "hide": "BodyPart_Hair", "mask": ["Female", "Hat", "Hood"] },
  { "part": "beard", "hide": "BodyPart_Beard", "mask": ["Female", "Jaw01", ..., "Jaw16"] },
  ... "neck" .. "feet" (hide BodyPart_<Part>, mask ["Female"]),
  { "part": "armourHead", "hide": null, "mask": ["Female"] },
  { "part": "armourUpperBody", "hide": null, "mask": ["Female", "Tight", "ArmsTight01"], "shield": true },
  { "part": "armourArms", "hide": null, "mask": ["Female"], "shield": true },
  { "part": "armourLowerBody", "hide": null, "mask": ["Female", "NoArmor", "LegsBeltTight", "LegsFeetTight", "LegsFeetTight01"] },
  { "part": "armourFeet", "hide": null, "mask": ["Female"] } ]          // "shield": false on every other entry
```
The rule (the client's, docs/re/building.md "Per frame" steps 2, 3, 5 and "Shapes and weights"; `look-parts.js`
implements it):
1. `charMask` = {`Female`} for a female body, plus the union of every worn item's `blendShapeMask`.
2. `hidden` = the union of every worn item's `hideMask`; a part whose `hide` name is in it is not drawn.
3. `slotMask(part, item)` = the entry's `mask`, plus `Shield` when the entry has `"shield": true` and the item worn
   there does NOT name `Shield` in its own `hideMask` (client `0xe8fe00`). A part's model: the first `visualModels`
   entry whose `mask` equals `charMask ∩ slotMask` (as sets), else `visualModel`; no model there (a null entry, no
   `visualModel`, or an id missing from `models`) = the resolver's fallback above, never a blank slot.
4. Active morphs of a drawn model: the flags of `charMask ∩ slotMask` (the same slot mask as step 3) that the model
   lists in its `blendShapes`, in `index.blendShapes` order (keen::BlendShapeFlags), at most 4, weight 1 each
   (client `0x383700` + `0x1161ae`). A shape of the model outside its slot's mask stays at 0.
   (`Female` on the starter clothes, the head's `Jaw*` on the beard.)

**Model** (`RenderModel`, LOD 0 only):
```jsonc
{ "guid": "...", "name": "char_player_female_01_chest", "file": "geo/<modelId>.bin", "bytes": 123456,
  "skeleton": skeletonId | null,       // RenderModel.hierarchy (the player skeleton 87b29df6… for every VC_ model)
  "bounds": { "min": [x, y, z], "max": [x, y, z] },   // of every vertex in the groups LOD 0 uses, mirrored
  "blendShapes": ["Female"],            // the model's shapes by name (bit order of `index.blendShapes`); an unknown id
                                        // is its GUID text
  "groups": [ Group ],                  // vertex groups LOD 0 uses (a group may hold more vertices than LOD 0 indexes)
  "submeshes": [ { "group": 0, "material": materialId, "index": Stream /* u16, local to the group */,
                   "effect": "Pbr", "flags": ["..."] /* RenderMaterialFlagMask names */ } ] }
```
`submeshes[].flags` are the game's own `RenderModelMaterial.materialFlags`, read right. Every character submesh
carries `Foliage` (bit 6 by reflection) because the game sets it on 3,325 of its 3,471 Pbr materials: swords, armour
and every character material. The 146 without it are mostly grass and newer area props. No game code found reads the
bit (`docs/re/vfx.md` §5.3): the game picks a mesh's pipelines from AlphaTested, DoubleSided, DisableShadows and
HashedAlpha only. The character view reads AlphaTested, DoubleSided and HashedAlpha from these flags (next to the block's
Pbr flags) and never `Foliage`, so the bit changes nothing drawn. The decode checks out: `HashedAlpha` and the block's
`EnableHashedAlpha` agree on every material (45 set both, none only one).

**Group**: `{ "vertexCount": n, "streams": { name: Stream }, "morphs": { shapeName: Stream } }`.
**Stream**: `{ "offset": bytes, "count": elements, "type": "f32" | "f16" | "i16" | "u16" | "u8", "size": components,
"normalized": bool }` → three.js: f32 `new BufferAttribute(new Float32Array(file, offset, count * size), size)`; f16
`Float16BufferAttribute` over a `Uint16Array` (or turn the halves into f32 on load); i16 normalized
`new BufferAttribute(new Int16Array(...), size, true)` (value / 32767); u16 and u8 over `Uint16Array` / `Uint8Array`.
Recipe 2 (the compact encodings below; recipe 1 had every float stream f32 and `joints` u16): nothing the game holds
is lost. `uv` and the morphs are the game's own half floats; normals and tangents have 10 bits per component in the
game (steps of 2/1023), and i16 steps of 1/32767 are 64 times finer.

| stream | type × size | notes |
|---|---|---|
| `position` | f32 × 3 | metres, mirrored |
| `normal` | i16 × 3, normalized | unit, mirrored |
| `tangent` | i16 × 4, normalized | xyz mirrored, w = handedness already negated (±1 exactly) |
| `uv` | f16 × 2 | the game's halves, bits unchanged (origin top-left, as the textures are stored: no flip; three.js `flipY = false`) |
| `color` | u8 × 4, normalized | the vertex colour RGBA (hair: rgb × albedo, alpha × alpha with MultiplyAlphaByVertexAlpha) |
| `joints` | u8 × 4 | skeleton joint indices (already through `skinningMap`); u16 × 4 for a skeleton past 256 joints |
| `weights` | u8 × 4, normalized | the game's bytes (they sum to 255) |
| morph `<shape>` | f16 × 3 | position deltas, the game's halves, x mirrored by the sign bit; only shapes with data in this group (a missing one = zeros) |

A stream is absent when the model has no such data (rigid models: no `joints`/`weights`). Offsets are 4-byte aligned.

**Material** (`RenderMaterialResource` with a `PbrRfxRenderMaterial` block):
```jsonc
{ "guid": "...", "name": "char_player_male_face_01_tint", "effect": "Pbr",
  "flags": ["EnableHashedAlpha", "EnableGradientMap", ...],   // the block's PbrMaterialFlags by name (the client
                                         // reflects them as a number: the bit names are character::PBR_FLAGS)
  "tintBits": 3,                         // albedoTintShaderData[0].enableLayerBitMask
  "texCoordScaling": [u, v],             // texCoordScaling[0]: every block field is per layer; layer 0 is drawn
  "constantReflectance": 0.497,          // constantReflectance[0]
  "albedoVertexColorSwizzle": 0,          // multiplyAlbedoVertexColorChannelSwizzle (0 rgb, 1..4 one channel, else 1)
  "maps": { "albedo": texId, "normal": texId, "params": texId, "height": texId, "aniso": texId,
            "tint0": texId, "tint1": texId, "tint2": texId, ... },   // roles below
  "slots": { "<role>": "<reflection field path>" },   // where each map sits in the block (diagnostics)
  "block": { "<field>": value, ... } }   // the whole decoded block by the game's field names (diagnostics: structs
                                         // as objects, arrays as lists, enums by name, PbrMaterialFlags as their number)
```
Roles (byte offset in the block → role, measured on layout `0x1220f31f`, study 3.3): `0x04 blend`, `0x14 albedo`,
`0x18 albedo1`, `0x1c normal`, `0x20 normal1`, `0x24 emissive`, `0x28 emissive1`, `0x2c params`, `0x30 params1`,
`0x34 height`, `0x38 height1`, `0x4c aniso`, `0x50 aniso1`, `0x70 tint0`, `0x74 tint1`, `0x78 tint2`, `0x80 tint0_1`,
`0x84 tint1_1`, `0x88 tint2_1`, `0xa4 translucency`, `0xb8 overlayNormal`, `0xbc overlayAo`; any other offset is
`slot0x<hex>`. The shader rules that use them: study §3.6 (tint, instance colour, vertex colour swizzle, gradient,
params x/y/z/w, normal z rebuild, alpha thresholds).

**Texture**:
```jsonc
{ "format": "BC7_srgb_block",        // keen::PixelFormat name
  "vkFormat": 146,                   // the KTX2 vkFormat (= Vulkan VkFormat)
  "srgb": true,                      // sample as sRGB (albedo); false = linear data (normal, params, masks)
  "channels": 4 | 2 | 1,             // BC5 = 2 (rg: rebuild z), BC4 = 1 (r)
  "gameSize": [2048, 2048], "gameLevels": 12,
  "size": [1024, 1024], "levels": 11, // what the .ktx2 holds: the first mip ≤ texCap and every smaller one
  "ktx2": "tex/<texId>.ktx2", "bytes": n,
  "fallback": { "file": "tex/<texId>.webp", "size": [512, 512], "color": "rgba" | "rgb" | "l" } }
```
`ktx2`, `size`, `levels` and `bytes` are absent when the format has no KTX2 mapping or the block-compressed chain
breaks WebGL's size rule (section 5; then only `fallback`), and `fallback` is absent when the texture could not be
decoded; a texture with neither is not in the index (a problem line), and a material's `maps` never names a texture
that is not in `textures`. A texture with no level at or under texCap (one big level only) is a problem line too: it
is never shipped above the cap.

**Skeleton** (`ModelHierarchyResource`):
```jsonc
{ "guid": "87b29df6-6518-43ef-9298-e3f85a6204b9", "jointCount": 102,
  "parents": [-1, 0, 1, ...],                    // -1 = root
  "nameHashes": ["xxxxxxxx", ...],               // jointNames (the names are stripped; hashes only)
  "hierarchyHash": "16 hex",                     // FNV-1a-64 of the name hashes (a JointAnimation's hierarchyHash)
  "inverseBind": [[16 floats], ...],             // skinToJointMatrices, mirrored: what the game multiplies by
  "rest": [ { "t": [x, y, z], "r": [x, y, z, w], "s": [x, y, z] } ] }   // defaultPoseJoints, parent-relative, mirrored
```

## 4. `geo/<modelId>.bin`

The streams of one model, back to back, little-endian, each starting on a 4-byte boundary; the index's Stream entries
give every offset. No header. `index.models[id].bytes` is the file's length (check it).

## 5. Textures

- **`tex/<texId>.ktx2`**: KTX 2.0 (Khronos), one 2D image, `vkFormat` = the game's format (BC1/BC4/BC5/BC7, unorm or
  srgb; RGBA8 when the game stores it plain), no supercompression, a basic Data Format Descriptor, levels from the first
  mip ≤ 1024 (texCap) down to the game's smallest. Level data is the game's bytes unchanged (BCn passthrough). Read the
  level index (header +80: per level `u64 byteOffset, u64 byteLength, u64 uncompressedByteLength`, level 0 first) and
  upload each level with `compressedTexImage2D` (three.js `CompressedTexture` with `mipmaps[]`). WebGL extensions:
  BC1 `WEBGL_compressed_texture_s3tc(_srgb)`, BC4/BC5 `EXT_texture_compression_rgtc`, BC7 `EXT_texture_compression_bptc`.
  Those extensions take level 0 only with both sides a multiple of 4 and every smaller level only at 0, 1, 2 or a
  multiple of 4 (else INVALID_OPERATION); a chain that breaks this gets no KTX2. Client 27410447 has one: the 1084²
  params of `char_player_hairstyle_04_08` (capped: 542, 271, 135 ...).
  A texture of one colour all over (every block of its first level ≤ texCap the same, and that block's 16 texels equal:
  eyelash and hair params) keeps only the game's own levels from 4x4 down, mips and fallback included: it draws the
  same. Its entry has `"flat": true`; `size` and `levels` describe what was written, `gameSize` the game's.
- **`tex/<texId>.webp`**: the fallback when an extension is missing: the same texture decoded (bcdec) to 8 bits, top
  mip ≤ 512 (fallbackCap; the GPU makes the mips), lossless WebP. A texture without a KTX2 has its fallback at
  texCap instead (≤ 1024: it is all there is of it). `color`: `l` (BC4: grey = r), `rgb` (BC5: r, g, b = 0;
  BC1 and opaque images), `rgba`. sRGB-ness as `srgb` says.
- **`grad/<colorId>.webp`**: a `CustomizationColorResource.colorGradient` (`RenderTextureResource`, 256x1
  `R8G8B8A8_srgb`), lossless, alpha kept. The shader samples it at `(albedo.r, 0.5)` (study 3.6 rule 3).

## 6. The still pose (`poses`)

The creator's UI idle clip `Idle_Ui_FullBody` sampled ONCE (owner decision 2), as baked bone transforms:
```jsonc
{ "clip": "dfce565d-b089-4104-a888-6f08a40f2e5a",   // female: 44eb186f-839c-4726-872a-80c26960760a (animationGenderAlternative)
  "skeleton": skeletonId, "time": 0.0, "frame": 0, "fps": 60, "frames": 399,   // the clip's (real client: 60, 399)
  "local": [ { "t": [x, y, z], "r": [x, y, z, w], "s": [x, y, z] } ],   // per joint, parent-relative, mirrored
  "skin": [[16 floats], ...] }   // per joint: world(pose) × inverseBind, mirrored: skinned = Σ wᵢ · skin[jointᵢ] · v
```
Two ways to use it: (a) three.js `Skeleton`: bones with `local` TRS in `parents` order, `boneInverses` =
`skeletons[id].inverseBind`; (b) CPU or a custom vertex shader: `skin[j]` directly. They give the same result. Morphs
apply BEFORE skinning (bind-space deltas), as in the game's vertex shader.

Which pose: a female body (`gender` female, or the look's body) takes `female`, a male body `male`. The look's
`newProportions` and the female retarget (`RetargetSolver`, `RetargetDataResource`) are NOT applied: open RE
(`char-re-body` question 4), same as the spike, whose female preset tile matched with the female clip on the shared
skeleton. Checked on the real client: skinning every part of the spike's three looks (p01 male, p02 female, p05 male
with a Jaw03 beard) with `skin` gives the spike's posed vertices to under 1e-6 m. What is still wrong: the game runs a
`RetargetSolver` after sampling for every body except old-proportions male (new+female `e2c3117b`, new+male `76987d05`,
old+female `d0c829ba`; `char-re-body` R5); the pose here is the raw clip, as in the spike.

Animation later: the clip GUIDs are in the pose entries; a later change decodes the whole clip into its own file.
Nothing here needs to change for it.

## 7. Versioning and failure

- `format` changes only when a field changes meaning or goes away (a renderer refuses an unknown major). Fields may be
  ADDED at any time; ignore unknown fields.
- `recipe` changes when the extractor's output changes; `status` then reports the art as outdated (`current: false`).
- The extractor reads by field name through the exe's reflection and checks, per resource type, that the exe's layout
  hash equals the `.kfc`'s: a changed layout stops the kind with a reason (`Unsupported`/`Conflict`), never garbage.
  The material block must be `PbrRfxRenderMaterial` layout `0x1220f31f` (the role table above is measured on it); the
  idle clip must be `JointAnimation` layout `0x6f67dedc` (the codec's); a different one drops `poses` with a problem
  line, the rest still extracts.
- A game folder whose archive a mod loader (EML, or Kiln's own archive patcher) patched is read through the originals
  it kept aside (`enshrouded.kfc.bak` + `enshrouded.kfc_resources.bak`), so the art is the game's own. A stale backup
  (kept before an update, a rollback or a branch switch replaced the archive) is ignored: the installed archive is then
  the game's own data. "Stale" is the Doctor's one notion (`kiln_manage::doctor::backup_stale`): against Steam's file
  list when it is on the machine (the backup header's size and SHA-1, the resources' size), else the two KFC4 build
  tags differ. It is asked before the backup is read. `game.unpatched` says which was read.
- A model, texture or material that fails is left out and named in `problems`; the index never names a file that was
  not written.
- Every size and count the archive states is checked before anything is allocated for it: a texture or gradient side
  ≤ 8192 and no level past 1×1, a model's render data ≤ 256 MiB, a zstd chunk ≤ 256 MiB, a content blob ≤ 1 GiB and
  inside its `.dat`, a resource inside the resource stream, a reflected decode at most 8 values per blob byte, a clip's
  segments no more bytes than the clip holds. A damaged or hostile archive gives an error or a problem line, never a
  crash or a huge allocation.

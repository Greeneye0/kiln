# Models and meshes: the KFC4 files, keen::RenderModel, skeletons (for tools/kfc, tools/modelcook)

Client Steam build 26404966 / svn 1285601 (`enshrouded.exe` sha256 `ce6fdba6…`, `enshrouded.kfc` version
`1285601|^/game38/branches/release_1.0|2026-11-03T10:13:01.005543Z`), dedicated server 1285601 (`c5c9fe50…`) for
comparison. Sources:
- EMF 0.3.3's MIT outline of the files (`engine_parts/re_content.md` 1.1);
- Kiln's own reading of the game files with `tools/kfc`, the game's own reflection (read offline from the exe);
- capstone over the model loader;
- Blender renders of decoded models.

kfc-parser's documentation (KFC2 era) was read as hypotheses only; no kfc-parser code was read or used.

Evidence tags:
- **[data]**: checked over the game files, with counts;
- **[refl]**: the game's reflection records;
- **[dis]**: disassembly;
- **[render]**: decoded geometry rendered and inspected;
- **[inf]**: inferred, not verified;
- **[rt]**: seen in game (see "Proof status").

## Short answers
- **Weapon model chain:**
  - ItemInfo `equipment.visualEntity` → a `keen::ecs::TemplateResource` with `ecs::ModelResource{model}` and `ecs::SlotAttachment{HandR}`. ItemInfo `equipment.equipmentEntityModelSetup.model` and `iconModel` hold the same GUID.
  - That GUID names a **`keen::RenderModel`** resource. `keen::Model` is the editor type and is never cooked: 0 resources.
  - The RenderModel's single content blob `renderData` holds every GPU buffer. **[data] [refl]**
- **Vertices:** planar, one stream per attribute, in the order of the format letters. For `PNTCT` (99.4 % of all meshes):
  - P: 8 B, 21-bit unorm x/y/z in the model's quantization box;
  - N, T: 4 B each, 10:10:10:2 snorm;
  - C: 4 B, RGBA8;
  - T: 4 B, UV as 2 × f16.

  Indices are u16, local to their vertex group. **[data] [render]**
- **LODs:** `lods[]` = {first mesh, mesh count, pixel size}. Each LOD has its own index range and usually shares the vertex group of LOD 0. **[data]**
- **Materials:** `materials[]` = {RenderMaterialResource GUID, effect, flags}. A material holds a `PbrRfxRenderMaterial` parameter block (identified by its layout hash) and its textures inline: BC7 albedo, BC5 normal, BC1 parameters. **[data] [refl]**
- **Attachment:**
  - A weapon's origin is its grip. Visual template `SlotAttachment {HandR, FirstValid, identity offset}`.
  - The animation graph maps slot HandR to joint 94 of the player skeleton (`slotBoneIndexMapping`).
  - Blade along +y, guard along z, thickness along x. **[data]**
- **Spaces are left-handed** (x right/east, y up, z forward/north). Both sides convert: tools/kfc exports glTF by mirroring x, and modelcook cooks back the same way. **[data]**
- **Skinned armor:**
  - Uses ItemInfo `equipment.visualModel` (a RenderModel GUID directly), plus `hideMask` (body parts) and `blendShapeMask`.
  - The RenderModel names the player skeleton (`hierarchy`). It carries 4 × u8 joint indices + 4 × u8 weights per vertex, a joint map into the skeleton, blend shapes and cloth. **[data]**
- **The format is proven offline, both ways:**
  - The decoder/encoder re-encodes **91,904 of 91,909** game resources byte for byte (all 146 types).
  - modelcook re-cooks the vanilla Bronze Sword from its glTF export. LOD 0 indices come back identical, positions within 1 quantum (0.6 µm), UVs and colours identical. **[data]**
- **In game, it renders** (client 1285601):
  - kiln.assets served ModelSample's cooked RenderModel and its renderData blob;
  - the held Bronze Sword drew the cube-blade sword with its spiral of small cubes;
  - no model loader errors **[rt]**.

  Still open: the handedness marker read upright, the icon, and crafting the new item (section 6).

## 1. KFC4 files **[data]**
Three kinds of files:
- `enshrouded.kfc` (9.4 MB): the directory;
- `enshrouded.kfc_resources` (215 MB): every resource, zstd compressed;
- `enshrouded_000..063.dat`: content blobs. 64 containers, a power of two; 055–063 are empty.

The server's are `enshrouded_server.*`: 10 containers, 43,958 resources, 85 types. The server has no RenderModel and
no RenderMaterialResource: models are client-only.

**Header.** Little-endian. A location is {u32 offset relative to the location field itself, u32 count}.

| Offset | Content |
|---|---|
| 0x00 | `"KFC4"`, u32 end of the tables (0x8f5e08), u32 12, u32 0 |
| 0x10 | version string (65 bytes, no NUL) |
| 0x18 | containers {u64 size, u64 content count} × 64 |
| 0x20, 0x28 | empty |
| 0x30 | resource stream (one 20-byte entry) {u32 decompressed size 482,311,432, u32 compressed size 214,937,276 (= sum of the chunks' compressed sizes), u32 resource count 91,909, u32 0, u32 chunk count 59} |
| 0x38 | resource order: u32 × 91,909, indices into the key list; bundles slice this list |
| 0x40/0x48/0x50 | content map: buckets {u32 first, u32 count} × 131,072; keys `ContentHash {u32 size, h0, h1, h2}` × 101,492; values {u32 offset, u16 flags 0, u16 container, u64 0} |
| 0x58/0x60/0x68 | resource map: buckets × 131,072; keys {guid[16], u32 type hash, u32 part, u64 0} × 91,909; values {u32 offset in the decompressed stream, u32 size} |
| 0x70/0x78/0x80 | bundles: buckets × 256; keys u32 type hash × 146; values {u32 **type layout hash**, u32 first, u32 count} |
| 0x88 | resource chunks {u32 file offset, u32 stored size (4 KiB aligned), u32 compressed size, u32 decompressed offset, u32 decompressed size} × 59: zstd frames of 8 MiB (the last real one 4.0 MiB, then an empty 9-byte frame) |

Notes:
- Keys and values are parallel arrays, so a reader needs no bucket hash. tools/kfc builds its own dictionaries.
- Resources in the decompressed stream are 16-byte aligned and may cross chunk borders.
- Content offsets are 4 KiB aligned. A content blob's size is the first u32 of its hash.
- GUID bytes are in `keen::Guid` memory order (.NET `Guid.ToByteArray`). Bronze Sword `1d622bd9-8170-41b1-822e-d3984b386d95` = `d92b621d7081b141822ed3984b386d95`, and FNV-1a over those bytes = 0x43108313 = its ItemId.
- The bundle value's first u32 equals the type record's `+0x54` (layout hash) for all 146 client and 85 server bundles. tools/kfc `info` checks this, so a reflection/data mismatch shows at once.
- Mod blobs: kiln.assets keys them as `{size, sha256[0:4], [4:8], [8:12]}`. The game never re-hashes ordinary content at run time. Shader code is the exception: Keen's content hash is solved in `docs/re/vfx.md` §6, for what needs it.

## 2. Reflection and the blob layout **[refl] [data]**
The records `content/TypeByHash` returns at run time are static data in `.data`/`.rdata`, and their pointers are
preferred-base VAs. So `tools/kfc/kfc/refl.py` reads them from the exe file. It scans 8-aligned positions whose
`+0x20/+0x28` name hashes (FNV-1a) to `+0x50`. That gives 12,658 records on the client, with no unresolved field type.

Record layout (`docs/re/settings.md`) plus:
- `+0x44` u16 alignment;
- `+0x54` u32 layout hash (= the .kfc bundle value);
- `+0x4C` upper bits are flags (e.g. 0x412, 0xe12, 0x218).

A struct's `inner` is its **base**:
- its own fields do not repeat the base's;
- offsets are absolute;
- base fields come first.

1,345 structs have a base with fields, e.g. `AimSnapModifierSettings : OptionalCameraModifierSettings{enabled}`.
`keen::Vector3`'s inner `float3` has the same fields at the same offsets, a harmless alias.

**Serialized resources** are the root struct, then its out-of-line data. Every rule below is confirmed by decoding
and re-encoding every resource of the client KFC: 91,904 of 91,909 come back byte-identical. The 5 others are large
arrays the decoder caps.
- **Order and alignment:** out-of-line data is appended in field order, depth first. A `BlobArray` reserves its whole element block, then the elements' own data follows. Each block is aligned to its element type's alignment.
- **Self-relative offsets:**
  - `BlobArray {i32 rel, u32 count}`, `BlobString {i32 rel, u32 len}`, `BlobOptional {i32 rel}` (0 = none): `rel` counts from the field itself.
  - `BlobVariant {u32 type hash, i32 rel, u32 size}`: `rel` counts from the `rel` field (header + 4). `size` is the variant struct's own size, without its out-of-line data (the case kfc-parser's notes leave open).
- **No padding** at the end: a resource ends with its last data byte.
- **Values:**
  - Bitmask values are bit indices of the flag enum (155 of 155 bitmask enums);
  - `object_reference` and `guid` are 16 bytes;
  - `ContentHash` is the struct {size, hash0..2};
  - `ResourceContentReference` = {ContentHash hash, HashKey32 category, u32 bundleId, u64 sortKey}.

## 3. keen::RenderModel (352 bytes, layout hash 0x0a4db420; 10,470 resources) **[refl] [data]**
| Offset | Field | Notes |
|---|---|---|
| 0x00 | `debugName` string | `wpn_sword_01` |
| 0x10 | `boundingBox` AxisAlignedBox {Vector3 min, max} | exact bounds of all vertices (cooker checked: equal to the decoded positions) |
| 0x30 | `boundingSphere` Sphere | conservative; the game's algorithm is not the box centre (sword: centre y 0.248, box centre 0.384) |
| 0x40/0x4c | `positionScale`, `positionOffset` float3 | the quantization box: offset = min − m, scale = size + 2m with m = 0.2 × the largest half extent (10,390 of 10,390 quantized models, relative error < 1e-5) |
| 0x58 | `wholeModelRadius` | the largest vertex distance from the origin (sword 0.941778 = its tip; the cooker reproduces it exactly) |
| 0x5c | `materials` BlobArray<RenderModelMaterial 20 B> | {ObjectReference<RenderMaterialResource>, RenderEffectId u8 (Pbr = 1), RenderMaterialFlagMask u8} |
| 0x64 | `meshlets` BlobArray<RenderModelMeshlet 20 B> | empty in all 10,470 models (meshletData is always 0 bytes) |
| 0x6c | `meshes` BlobArray<RenderModelMesh 56 B> | below |
| 0x74 | `lods` BlobArray<RenderModelLod 12 B> | {meshOffset, meshCount, f32 pixelSize}; 1–8 LODs (346 models have 1); LOD 0 has pixelSize 0 |
| 0x7c | `foliageAnimationShaderData` BlobOptional | |
| 0x80 | `hierarchy` ObjectReference<ModelHierarchyResource> | skeleton (null for rigid models) |
| 0x90 | `blendShapes` BlobArray<RenderBlendResourceData {BlendShapeId ref}> | 0x98 `blendShapeMask` u32 |
| 0x9c | `globalScale` f32 | 1.0 on 10,050 models; what a skeleton was cooked at (section 5). Only cloth colliders use it |
| 0xa0 | `hasCardClusterLod` bool | loader then also opens 2 `CardClusterResource`s **[dis]** |
| 0xa4 / 0xac | `sdf`, `skinnedTree` | empty for weapons |
| 0xd4 | `skinningMap` BlobArray<u16> | model joint → skeleton joint |
| 0xdc / 0xe0 / 0xe4 / 0x100 | `cloth`, `chain`, `collider`, `sleeves` | cloth: `RenderModelClothData` (NvCloth meshes) |
| 0x108 / 0x10a | `jointCount`, `hierarchyJointCount` u16 | wand 2/3, armor chest 22/102 |
| 0x110 | `renderData` ResourceContentReference | the GPU blob; `category` 1497973154 in all 10,470, bundleId 0, sortKey 0 |
| 0x130..0x150 | `indexData`, `meshletData`, `vertexData`, `skinningData`, `blendShapeData` Range32 {u32 start, u32 bytes} | byte ranges in renderData |

`RenderModelMesh` (56 B):
- `boundingSphere`;
- `materialIndex`, `vertexCount`;
- `indexOffset`, `indexCount`, counted in indices;
- `meshletOffset`, `meshletCount`;
- `vertexDataByteOffset`: the start of the vertex group in vertexData;
- `blendShapeByteOffset`;
- `skinVertexOffset`: the vertex index of the group in the skinning stream, the cumulative vertex count of the previous groups;
- `vertexFormat` u8: P 0, PC 1, PCT 2, PNT 3, PNTCT 4, Vfx 5;
- `vertexStride` u8;
- `clothMeshIndex` u8;
- `positionQuantization` u8: none 0, x21y21z21_unorm 1.

Survey of all meshes:

| Format | Stride | Quantization | Meshes |
|---|---|---|---|
| PNTCT | 24 | x21y21z21 | 76,627 (16,419 of them skinned) |
| P | 8 | none | 425 |
| PCT | 16 | none | 48 |

PNT and PC do not occur.

**renderData layout:**
- Order: vertexData at 0, then skinningData, then blendShapeData, then indexData. Ranges are 4-byte aligned. The blob ends with the last range.
- Empty ranges: blendShapeData and, on rigid models, skinningData are {0, 0}. meshletData is {the end of indexData rounded up to 4, 0}, so on a blob of odd length it starts past the end.
- The loader (`0xe0070` on the client, "[model_loader] could not create gpu vertex data of model '%k'!" …) handles each non-empty range the same way. It allocates GPU memory of `count` bytes ("could not allocate %d bytes of mesh data"). It then queues a content read of `renderData` limited to {start, count}, and the bytes are uploaded as they are. **[dis]**
- So the formats below are what the shaders read.
- The loader also checks:
  - `lods` must not be empty: state 0x16, the model is not loaded;
  - every material is acquired through the material system (`0xcf470`); a failure stops the load.

### Vertex streams **[data] [render]**
A vertex group starts at `vertexData.start + vertexDataByteOffset` and has `vertexCount` vertices. Its streams follow
one another, each holding `vertexCount` elements. For PNTCT:

| Stream | Bytes | Encoding |
|---|---|---|
| position | 8 | `lo` = u32 at +0, `hi` = u32 at +4: x = `lo >> 11`; y = `(lo & 0x7FF) << 10 \| (hi >> 21) & 0x3FF`; z = `hi & 0x1FFFFF`; bit 63 unused (0 in every vertex). p = offset + q / (2^21 − 1) × scale |
| normal | 4 | 10:10:10:2 snorm: x bits 0–9, y 10–19, z 20–29 (two's complement, / 511), w bits 30–31 = 01 (+1) |
| tangent | 4 | same; w = handedness (+1 = 01, −1 = 11) |
| colour | 4 | RGBA8 unorm (0xffffffff on weapons) |
| texcoord | 4 | u, v as float16; origin top-left (the albedo maps onto the sword correctly without a flip) |

How the encodings were checked:
- The 21-bit split was found by searching every bit offset. Only this layout puts the decoded positions exactly on the stored bounding box: x 0.3854..0.6146, y 0.0833..0.9167 and z 0.21..0.79 of the box, symmetric as the model is.
- Decoded normals have length 1.0000 ± 0.0005 as snorm; unorm gives 1.14 ± 0.18.
- For quantization `none` (formats P, PCT) the position is 4 × f16 (x, y, z, 1). PCT is P, C, T(2 × f16).

**Indices** are u16 in all 10,470 models: indexData bytes = 2 × the sum of indexCount. They are local to the mesh's group: per mesh, min 0 and max < vertexCount. Triangle lists.

**Winding / handedness:** the component cross product (b − a) × (c − a) points against the stored normals for 100 % of the triangles of every model checked. That is a left-handed frame with counter-clockwise front faces, or a right-handed one with clockwise faces. Two independent facts decide it:
1. The player skeleton (`87b29df6…`, 102 joints, bind pose from `defaultPoseJoints`; `skinToJointMatrices` agree) has eye, brow and jaw joints at z +0.09..+0.12 m and hair joints at z −0.09..−0.16 m: it faces +z. The joint that slot `HandR` maps to is at x +0.54 and HandL at −0.54: right = +x, up = +y, forward = +z, i.e. left-handed.
2. The world map has x east and z north (the Interactive Map's port of the game's map, pixel y = 10240 − z): left-handed.

Exporting to glTF (right-handed, front +Z):
- mirror x on positions, normals and tangents, and flip tangent w;
- keep the index order.

The triangles then wind counter-clockwise around their normals, and characters still face +Z.

### LODs and groups
- **Bronze Sword:** 8 LODs over one vertex group of 374 vertices: 536, 348, 226, 146, 94, 60, 38, 24 triangles; pixelSize 0, 0.0104, 0.0166, 0.0273, 0.0410, 0.0614, 0.0922, 0.1382.
- **Multi-material models** (e.g. `global_trophies_lizard_boss_t4`): one group per material, and each LOD lists one mesh per material.
- **Selection:** pixelSize is the threshold for each LOD. That the engine uses the projected size against it is inferred **[inf]**; a single-LOD model always draws LOD 0.

### Materials **[refl] [data]**
`keen::RenderMaterialResource` (40 B; 3,458 resources):
- `effectId`, `flags`;
- `data`: a BlobArray<u8> parameter block;
- `dataTypeSignature` = the layout hash of the block's type. 0x1220f31f = `keen::PbrRfxRenderMaterial` (244 B) in 3,403 materials, plus TerraformingCursor 48, SkyTexture 7;
- `images` {u32 `dataOffset` = the texture slot in the block, `RenderStreamedTexture` inline: size, mip count, `PixelFormat`, content reference, mip-tail content, per-mip `mipChainContentRanges`};
- `textureFeedbacks`, `debugName`.

The Bronze Sword's material `71165a08…`:
- `albedoMap[0]` at +20: BC7 sRGB 2048² (12 mips);
- `normalMap[0]` at +28: BC5;
- `materialParamsMap[0]` at +44: BC1;
- `constantReflectance` 0.503.

The albedo decoded with Pillow (DDS wrapper, mip 2): steel and a leather grip wrap. **[render]**

Material flags: 2,104 of 3,000 sampled models carry flag bit 6, which reflection names `Foliage`, the sword included. Either the name lies or the bit means more than foliage **[open]**. The cooker copies the base material's flags.

## 4. Attachment to the hand **[data] [refl]**
- **The visual template.** `Visuals_Sword_01_Grassland01` (`fc562683…`) holds these components: `DoNotSave`, `Hide`, `ModelComponent`, `ModelResource{model 9c38c7f0…}`, `RenderTransform` (identity), `SlotAttachment{offset identity, attachmentTarget FirstValid, attachmentSlot HandR}`, `VisualEquipment`.
- **The model's origin is placed in the HandR slot frame.** The sword's bounding box runs from y −0.17 (pommel) to +0.94 (tip): the hand holds the origin.
- **Slots to joints.** `keen::AttachmentSlot` has 36 values (Root 0, Head 1, …, HandR 8, HandL 9, …, HandPalmR 14, Generic00..19). `AnimationGraphResource2_0.slotBoneIndexMapping` (StaticArray<AnimationJointIndex, 36>) maps each slot to a joint of the graph's hierarchy. For the player skeleton `87b29df6…`: HandR → 94, HandL → 64, HandPalmR → 74, Head → 17, Pelvis → 1.
- **At run time** the slot transforms live in `ecs::AnimationGraphSlotComponent.localSlots[36]` (float3x4). That the visual entity follows `localSlots[HandR]` with its `SlotAttachment.offset` is inferred **[inf]**.
- **Bind pose** of joint 94: (0.54, 0.933, −0.103) m.
- **Item-level offsets.** `ItemInfo.equipment.equipmentEntityModelSetup` = {model, animation, `ecs::Offset {localOffset, worldOffset, orientationOffset}`, isSet}; the Bronze Sword's offset is identity. The icon uses `iconModel`, `iconScene` and `iconRenderOffset`.
- **For custom weapons:** grip at the origin, blade along +y, guard along z, thickness along x. Vanilla one-handed sword: x ±0.033, y −0.17..0.94, z ±0.15.

### Temporary visibility of independent attachments

Client 27234833 and server 27235125 archives contain four concrete Skeleton Heavy attack attachments with a separate model, a server slot (8 or 9) and network toggle state. They have their own animation and no `Hide` component. The two dagger templates share a model GUID. Filtering for rigid meshes would lose all four, and matching only the model GUID could hide both hands. Of 569 equipment visuals in the slot scan, client model data identified 406 rigid and 152 skinned models. Eleven lacked model data. The server archive has the model references and no RenderModel payloads.

On client 27234833 and Hotfix 9 client 27410447, `dynamic_render_model` at RVA `0x30caa0` keeps ProgramContext in R14 (all 352 instructions match apart from 17 `call rel32` target relocations). At `0x30cca4` RBX and RDI hold the selected model GUID, including overrides. RCX is the optional visibility input. The complete 22-byte predicate at `0x3c0000` (byte-identical on 27234833 and 27410447) reads the first two bytes when the pointer is present and returns whether either is nonzero. Only this caller is redirected. Its true branch at `0x30cf6d` retires the handle via `0x30cff9` and clears it at `0x30d02e`. The ordinary creation path reads CurrentEntityId at `0x30cd80` (`0x9c6640` on 27234833, `0x9c6710` on 27410447).

The checked tap can supply a two-byte hidden input for this call. It never writes the ECS component or queues a restoration. Dropping the request lets the next draw evaluate the game's current input. The call, register origins (`kiln-fptool` site contract), predicate and parent offset (`0x14`) match all seven archived clients from 26404966 through Hotfix 9 27410447, and all eleven attachment/visibility reflected types match between 27234833/27235125 and Hotfix 9 27410447/27410843. The exact ECS read profile (`world.ecs_read`) is a separate requirement. Its client record field called `entityGeneration` is the parent ID at +20 on these builds (including 27410447). The server world alone substitutes ledger incarnations. A host verifies both incarnations before redirecting. A joined client relies on the server's short, ordered grants plus local identity checks.

This establishes candidates and the static control flow. Live child parenting, render scheduling, visible disappearance and recreation on host and joined clients remain unverified.

## 5. Skinned models (armor) **[data]**
`Armor_T1_Mage_Wizard_DPS_Chest` (`3f94668d…`):
- **Item fields:** `equipment.visualModel` = `b83610ec…` (`armor_m_ear_garments_01_chest`, also `iconModel`), `equipment.hideMask` [BodyPart_Chest, Waist, UpperArms, LowerArms], `blendShapeMask` [NoArmor]. It has no visual template and no equipment model setup.
- **The model:**
  - 7 LODs × 2 materials;
  - `hierarchy` = the player skeleton `87b29df6…` (102 joints);
  - `jointCount` 22, `skinningMap` 22 × u16 skeleton joint indices (1, 2, 3, 6, 7, 10, …);
  - `skinVertexOffset` 0 / 189 per group;
  - one blend shape (`BlendShapeId 3ec83c3b…`, mask 1; blendShapeData 11,694 B; `blendShapeByteOffset` per mesh);
  - cloth on the 189-vertex group (`clothMeshIndex` 1; `RenderModelClothData` with NvCloth parameters).
- **Skinning stream** (8 B per vertex, 1,342 skinned models): 4 × u8 joint indices into `skinningMap`, then 4 × u8 weights.
  - Unused slots have weight 0. Over all 1,342 skinned models and 5,857,527 vertices the weights sum to 255 and descend, and no used slot follows an unused one. An unused slot's index is 0 in 99.8 % of cases; the others keep the index of a weight that rounded to 0.
  - Groups index it from `skinVertexOffset`.
  - Check on the chest: map each vertex's heaviest index through `skinningMap` to a skeleton joint. The joint lies
    0.18 m from the vertex (median; 95 % within 0.28 m). Reading the index directly as a skeleton joint gives 0.98 m,
    and a random joint 0.62 m. So the indices go through `skinningMap`.
  - Exported as a skinned glTF with `kfc.py model <guid> --gltf F --skin` (102 joints, bind pose from
    `defaultPoseJoints`, inverse binds from the same chain) and imported into Blender:
    - the bind pose deforms the mesh by at most 1 µm, so the joint transforms and the mesh's bind space agree;
    - rotating the HandR chain's upper arm by 60° bends the robe's sleeve smoothly **[render]**;
    - the robe faces the front camera (glTF +Z), and the HandR arm is on the character's right: a second check of the
      handedness conversion.
- **`skinningMap`** is ascending in 1,287 of 1,342 models and carries exactly the joints with weight in 1,341. Of the 55 others, 52 have chains: their trailing entries are 0, and vertices use them, so a model joint there means more than its map entry (presumably the chain simulation moves it). The other 3: two head armors with 0 entries like that, and a turkey with one joint listed last.
- **Equal weights:** the order among them has no rule by index (19,445 ascending, 20,387 descending). It doesn't change what's drawn.
- **LODs on skinned models:** 1,315 of 1,342 share one vertex group between LODs. 101 drop a material in a coarser LOD. At most 8 LODs, 12 materials, 30,861 vertices in a group, 163 model joints, 172 skeleton joints.
- **How the client poses it [dis]** (client svn 1287369, RVAs):
  - `0x119993` runs over a pose's model instances. It reads the model's `hierarchy` and goes on only if those 16 bytes equal the GUID of the pose's skeleton (`[rdx]`, `[rdx+8]`), so a model on another GUID gets no joints. `jointCount` 0 also skips.
  - The skeleton's `jointCount` sizes a scratch array of 64-byte matrices. It grows by a callback; a failed grow logs `[render_system] out of skin matrix scratch memory`. So there's no fixed joint limit here.
  - `0x171b20` chains the local pose to globals through `jointParentIndices`. `0x1716f0` multiplies each by its `skinToJointMatrices` entry (`[hierarchy+0x28]`). So **`skinToJointMatrices` is the inverse bind the client uses**, on every skeleton.
  - Then per `skinningMap` entry it copies `matrices[entry]` as 3x4 (48 B per joint) into a ring buffer of `jointCount` entries (`0x1716b0`).
  - The joint limit in the format is the stream's u8 index: 256 model joints.
- **The bind pose isn't always the default pose [data].** On 248 of 257 skeletons `defaultPoseJoints` chained is the inverse of `skinToJointMatrices` within 0.001. One more is off by 0.027. On 8 (wands `beccb0be`, a watering can, a villager, rabbits, capybaras, a test cube) some joints differ by a half turn or a scale, and weights do sit on them (50 models). Since the client multiplies by `skinToJointMatrices`, clips must take those joints away from their default pose **[inf]**. So a bind is checked against `skinToJointMatrices`, and `kfc.py model --skin` writes its rest pose from it on these.
- **`globalScale` [data] [dis].** 420 models have one other than 1.0, 152 of them skinned, from 0.01 to 100. It's a value of the skeleton: `keen::ModelHierarchyData.globalScale` in the source type, and none of the 249 skeletons with models has two values. It's already in the stored vertices and joints: a Fogger at 1.15 stands 2.45 m, a Scavenger at 1.1 stands 2.12 m, and vertices at any value agree with their joints without it. At run time the model system reads it in `0xe6dee`, `0xe74ea`, `0xe93d0`, `0xe9ace`, `0xeccdd` and `0xedfff`, which pass it to `0xe8770`, `0xec170` and `0xebf80`. Those multiply the centres and radii of the cloth collider spheres and capsules by it (`collider` at `+0xe4`). 31 other functions read a float at this offset and weren't traced; they sit outside the model system's code. So as far as read it matters only with cloth colliders, and the cooker writes what the skeleton's other models have, for fidelity.
- **Materials:** no skinning-specific flag: 245 materials are used by both rigid and skinned models. All skinned models use effect `Pbr`. The loader keeps material slots in a growing array (`0xe0fbd`); a material that fails to resolve fails the load.
- **`ModelHierarchyResource`** (72 B; 257 client, 246 server):
  - `hierarchyId`, `jointNames` (u32 hashes);
  - `jointParentIndices` (u16, 0xffff = root);
  - `unbendableJoints`;
  - `skinToJointMatrices` (Matrix43: inverse bind; the joint origin solves Rᵀx + p = 0 and matches the chained pose);
  - `jointCount`, `defaultPose`, `defaultPoseJoints` ({quaternion, position, scale}, parent-relative).
- **Joint names:** the hashes are not FNV-1a or CRC-32 (plain or lower-case) of any of 555,684 strings in the resources or 93,953 in the exe. The names are stripped **[open]**.
- **Skinned weapons exist** (`wpn_wand_t4_01`: 2 joints of a 3-joint hierarchy `beccb0be…`).

## 6. Proof status
| Claim | Evidence |
|---|---|
| KFC4 directory, chunks, contents | tools/kfc reads all 91,909 resources and every content blob it was asked for; synthetic-fixture tests |
| The bytes the game keeps in memory are the KFC bytes | asset-layer's lab (server 1285601): kiln.assets `resource_read` of the Bronze Sword's `keen::ItemInfo` (5,409 B) is byte-identical to `kfc.py get` of the same resource from the server KFC **[rt]** |
| Reflection from the exe; blob layout rules | 12,658 records; 146/146 layout hashes match the .kfc; 91,904 / 91,909 resources re-encode byte-exact |
| Vertex / index format | positions on the bounding box exactly (3 models), unit normals, correct texture mapping in Blender (sword + albedo), u16 index ranges in all 10,470 models |
| Handedness | skeleton facing + HandR side; map axes; 100 % consistent winding |
| Cooker | vanilla sword re-cooked: LOD0 indices identical, positions ≤ 1 quantum, normals 4/1496 bytes and tangents 5/1496 bytes differ (rounding), UVs/colours identical, wholeModelRadius identical; cube sword: decode → re-encode byte-exact, round trip error 0.36 µm |
| Cook recipes | `assets/cook.json` run by `modelcook.py recipe`: a synthetic-game test cooks override, new model and visual template; ModelSample's recipe cooks against the real game with every check passing |
| Hand attachment | template components; slotBoneIndexMapping; bind pose |
| Skin stream writer | `tools/modelcook/tests/game_skin_check.py stream`: the 1,290 skinned models without chains, 5,367,310 vertices, through the writer. Every vertex keeps its joints and weights. 1,063 models byte-identical; in the others the bytes differ in unused slots (29,234 keeping an old index) and in 5 models whose map repeats or leaves out an entry |
| Skinned cooker on game models | `game_skin_check.py cook`: all 1,342 skinned models exported to glTF and cooked (5.85 M vertices). Indices identical in all; same ranges; same `globalScale`; positions within 1.42 quanta (float32 in the glTF), normals dot ≥ 0.999998. The 1,285 with a clip, posed by their largest clip: at most 0.021 mm from the game's model (dragon boss, moving 62 m), and 0.019 mm on the 152 with `globalScale` other than 1. Same map in 1,280 of the 1,284 without chains. 6 models trip a check for reasons in the data: 3 have a vertex with a zero normal, and 3 have a quantum (5-76 nm) below float32 precision. Cloth, chains and blend shapes are left out, so this says nothing about those |
| Skinning math against an independent evaluator | `tools/modelcook/tests/run_blender_check.py`: a creature authored in Blender (armature object moved, turned and scaled; mesh object with its own transform; smooth weights of 4 influences), exported by Blender, cooked, posed with the client's math: 0.01 mm from Blender's armature modifier at rest, at most 3.05 mm in poses that move 1 m (weights are in 255ths) |
| Skinning against the glTF | `tools/modelcook/tests/test_skin.py`: the sample figure posed by its cooked clips against the glTF per its specification: 0.6 µm at rest, at most 2.4 mm in a pose |
| Inverse binds on a running engine | `mods/tests/skincheck`, dedicated server svn 1287369, no player, 9 PASS: the figure's skeleton, clip and graph run in the engine, slots HandR, Head and Pelvis within 0.0005 of the cooked clip's joints, and model vertices skinned by those joints within 0.26 mm of the cook's numbers **[rt]**. The engine's joint and the client's math agree on this; the client's GPU skinning itself wasn't run |
| **Skinned in game** | **Held model proven** (client, 2026-11-11): Kiln Equipment's Sunspire, a skinned model on a 2-joint skeleton with a looping clip and a one-state graph in a copy of `Visuals_Staff_01_Magic_Basic01`, seen drawn by the owner. A creature body has not been drawn yet; the manual checks are in `docs/kiln/modding/models.md` |
| **In game** | **renders** (client). Boot: "modelsample: icons 0, textures 0, resources 3, blobs 2, errors 0" and "content map rebuilt: 101492 game blobs + N Kiln entries". At world load: no `[model_loader]` errors. The held Bronze Sword (override of `9c38c7f0`) draws the cooked cube-blade sword; the screenshot shows the spiral of small cubes and the box grip at the right hand **[rt]**. Not checked yet: the chirality marker read upright (the blade hung down, seen along its axis); whether the icon re-renders from the new model (the hotbar icons looked like thin vanilla blades, but it is not known whether those items were Bronze Swords: open); crafting `Kiln_Sample_TowerSword` (registered with its recipe, model and template per the log; the crafting UI lists "2542 + 7 new" recipes) |

Renders (local, never committed): `export/bronze_sword.lod0.gltf` (vanilla, decoded),
`export/cooked_cube_sword.gltf` (decoded back from modelcook's output). Headless Blender (`blender -b`, Workbench) with the
decoded albedo.

## 7. What skinned armor needs
Creature bodies are cooked today (docs/kiln/modding/models.md, Skinned models). Armor adds the following.

1. **Skeleton binding.** Done: cook against the player skeleton GUID (`87b29df6…`) by joint index. `kfc.py model <armor> --gltf F --skin` writes joints `j<index>` (the name hash is in `extras`) and the skin, artists weight to those bones, and modelcook maps the glTF joints to skeleton indices.
2. **Body hiding and blend shapes.**
   - `hideMask` decides which body parts the armor hides. Copy it from the base armor item.
   - `blendShapeMask` and per-model blend shapes adapt the armor to body shapes. Done: the format is in docs/re/building.md 3.4, and modelcook writes morph targets.
3. **Cloth.** NvCloth data (`RenderModelClothData`, `RenderClothMeshResource`): leave it out, since `clothMeshIndex` 0 and `cloth` null are valid on most models.
4. **Gender / body variants.** `armor_m_*` names suggest per-body models; find where the female variant is chosen (`EquipmentModel {BlendShapeMask mask, model}` lists, `CharacterPresetCollection`).
5. **Animations.**
   - `keen::JointAnimation` (5,461) = {u64 hierarchyHash, position/scale factors, headers, compressed `vf32_data`, fps, frameCount, jointCount}.
   - Plus `AnimationSequenceContainer`, `LveAnimation`, `RootMotionAnimation` and the anim graph (`AnimationGraphResource2_0`, 279).
   - The codec is solved (5,461 of 5,461 clips byte-identical) and `tools/animcook` cooks glTF clips onto any skeleton, the player's included, with
     retargeting from another rig (docs/kiln/modding/animations.md). Replacing one of the player's clips works today (`"guid": "@input"`): every
     state that samples it plays the new one, for every weapon that uses it.
   - **A weapon's own attacks: built (dev.26)** as states mods add to the player's graph (`21319e83…`: 2,944 nodes, 59 state
     machines, 396 states). Reference merge `tools/animcook/anicook/playergraph.py`, its C++ port `native/services/playeranim/merge.cpp`;
     for mod authors docs/kiln/modding/animations.md, "Player states". The graph is one resource for every player, so the
     `assets/player-states.json` of every enabled mod is merged into one override.
     - **Where and when.** At boot, in the native service kiln.playeranim (fixed by its header
       `native/core/abi/services/kiln_playeranim.h`; `native/services/playeranim/playeranim.cpp`): in kiln.assets'
       `when_resources_ready`, on the game's thread before the game reads the graph, served once with `resource_put` and never
       changed. Why once: an override of the player's graph registered while a player's graph instance is live kills the server
       (`animation::jointStackGetBlockInternalWeight blockIndex (1) is > count (1)`, then a fatal error); registered before any
       player exists it is used **[rt]**. The same holds for every clip a served state names. Server and clients merge the same
       mods to the same bytes; `graph_hash` (the first 8 bytes of SHA-256) is what the join compares.
     - **How a state is entered** (the state input `1563163402` holds FNV-1a-32 of a `SetAnimationEvent.animationName` GUID) **[data]**:
       - one id: a global transition on `IdParameterEqualsConstant`: the sword, hammer, greatsword and dagger machines, staff and
         wand full-body, and in `SM_Main` `Block_FullBody`, `Parry_FullBody`, `DodgeRoll_FullBody`;
       - an id list, `IdParameterEqualsConstantList`: the three jump-attack states (4 ids each, one per weapon family; the clip
         is then picked by a `SelectPoseByParameterId` on a second id input), `Dodge_Attack_FullBody` (4), `Sneak_Attack_FullBody`
         (3), `Attack_Skill_Kick_FullBody` (1), and every state that holds a nested machine;
       - local transitions only (`StateMachineTransition` on `IdParameterEqualsConstant`, no global transition): the two
         states of `SM_Attack_Unarmed_FullBody`;
       - an overlay: `IsOverlayActive` / `IsOverlayActiveList` on FNV-1a-32 of `SetAnimationOverlayEvent.overlayName`: the five
         overlay machines (38 `IsOverlayActive`, 7 lists, 35 overlay ids);
       - a float: `SM_Block_Locomotion` (`Idle_Block`, `Move_Block`), the legs while blocking, never by an id.
     - **Where a state's id is listed** **[data]**: the wrapper list that opens its machine (one per weapon family in
       `SM_Melee_Attack_FullBody`), a list under `SM_Main`'s transition to `Melee_Attack_FullBody`, the 250-id and 262-id lists
       that reset `SM_UpperBodyOverride` and `SM_RightArmOverride`, and for some the 107-id list that switches feet IK off. A
       melee state is in 4 or 5 lists, a jump-attack state in 7, a staff full-body state in 9, an `SM_Main` neighbour in 2 or 3,
       an overlay state in 0 to 2 overlay lists. A new state's id goes into every list on the same input that holds all of its
       neighbour's ids, except the neighbour's own entry condition.
     - **`usedInputIds`** **[data]**: 1,552 entries, 349 distinct, among them all 340 state ids the graph compares; none of the
       35 overlay ids. A new state's id is appended once; an overlay state's is not.
     - **Clip nodes, all 1,064** **[data]**: `animationDuration` = `frameCount / fps` of the `JointAnimation` (float32);
       `rootMotionAnimation` is the clip's GUID exactly when a `RootMotionAnimation` exists under it; `hasSequences` exactly when
       an `AnimationSequenceContainer` does; `loop` is bit 0 of the clip's `flags`; `additiveType` None and
       `additiveReferenceAnimation` the clip itself; raw speed multiplier 1; every clip on the player skeleton (102 joints, one
       hierarchy hash); 266 with a gender alternative. So a definition needs only a clip GUID: the new clip node is a copy of the
       neighbour's with these fields from the clip's own resources and no gender alternative.
     - **Shape** **[data]**: every reference points back in `nodeDefinitions` except a state's `parentStateMachineId` and a
       machine's `parentStateMachineStateId`, so new nodes go just before their machine and nothing else moves. Every condition
       node and every pose node but a `SaveCachedPose` has one user in the game's graph; the merge gives two kinds a second user
       (a neighbour's outgoing transition's condition; `Block_FullBody`'s `UseCachedPose`, under two layer blends), and the
       server takes both **[rt]**. Every new node is a
       copy of a game node with named fields set, so a field the game adds is carried.
     - **34 and nesting** **[refl] [data]**: `globalTransitions` is a `StaticArray` of 34; `SM_Main` uses 28. A full-body machine
       past 34 takes all of its mod states into nested machines of up to 34, each behind a new state entered on an
       `IdParameterEqualsConstantList` of its states' ids; nested states keep no local transitions (they don't cross machines).
       An overlay machine does not nest (a nested state could not go back to the machine's rest state): room for 21, 30, 30,
       28, 29 states across all mods. When a machine's free ways are fewer than its nested machines, a second level of
       outer machines takes them (33.31), 34 nested machines behind each way.
     - **Machines in machines, and what a graph holds** **[dis] [data]** (client Steam build 27410447, server 27410843,
       game build 1326332; client RVAs): the game evaluates machines inside machines to any depth, by plain recursion (node
       visitor `0x92d910`, machine update `0x934710`). 119 of the game's 282 graphs have a machine inside a machine, and the
       player graph goes five deep (`SM_Main` > `SM_GroundedLocomotion` > `SM_Ranged_FullBody` > `SM_Attack_Ranged_FullBody` >
       `SM_Attack_Staff_FullBody`). A transition resets its target's subtree (`0x941260`), and a machine just reset takes its
       first true transition without a blend, so a state two levels down plays in the frame its id is set. The graph's limits:
       a node's index is 16 bits (`0x922170`), and the `StateMachine`, `SaveCachedPose` and direct-blending `BlendSpace_1D`
       nodes are counted in 8 bits (`0x94c5f6`; server `0x785e76`). An instance gets that many places for kept poses (saved
       poses and interrupted fades), 64 at most (`+0x590`): at 256 the count wraps to none. The player graph has 81. The stack
       the poses are worked out on is another one: 131,072 bytes whatever the graph (`0x920670`), its end not checked, 26 poses
       for the player's 102 joints. The player graph itself takes about 13 at its deepest, and a nested machine one more, two when
       one of its changes takes no time.
     - **A state that begins in the stride** **[dis] [rt]** (`StateMachineState.syncStartTime`, the byte at offset 33 of the
       node; client build 27410447): read from the definition of the state that *begins* (`0x9350a1`), never of the one it
       comes from. With it that state starts at the left state's share of its length (0 to 1), by its own length. A blend has
       one share: with its number on a clip that clip's, between two that of the mixed length. Between machines the flag of
       the outermost level that differs decides: a change between states of one machine goes by the target state's flag, a
       change into a nested machine from outside by its wrapper state's. While a state with the flag fades in, **neither pose
       moves on** for the whole fade (0.1 s: 6 steps of 1/60 s, 0.25 s: 15), whatever the transition's event mode, root motion
       mode or curve; a state without the flag runs from its start at once. With a fade of 0 the picture of the change itself shows
       the new clip at the left one's share, also through one or two wrappers whose way in takes 0, and for a state that is not
       its machine's first: so the merge gives the way into a nested machine of such states the shortest fade of theirs. Local transitions are tried before global ones
       (`0x945390`, `0x945100`, from `0x934710` and `0x937510`). No state of the game's graphs sets the flag. Measured by
       running the game's animation code on graphs Kiln's merge makes from a small stand-in of the player's graph, and on a
       creature's graph; not seen in the game.
     - **What an instance takes of the heap** **[dis]**, sizes worked out, not measured: every instance lives in one TLSF heap of
       a fixed size, `AnimationGraph_Client` 26,214,400 bytes (`0x84adb5`; `AnimationGraph_Prediction` 16,777,216 for 8 instances)
       and `AnimationGraph_Server` 46,137,344 (`0x4a21b0`). It doesn't grow and has no fallback (flags 6, `0x8c2f70`); what
       happens when it is full, and Kiln's growth of it: `docs/re/build.md` section 20. 2,048 instance records take 8,290,304 of
       it. A player takes about 596,000: 313,344 the 64 kept poses, about 112,000 the nodes' data, and 164,864 the node
       map (`0x94a650`): 20 bytes and a bit for each slot, twice the next power of two of the node count. The pose stack's
       131,072 come from the thread's temporary memory, not from this heap. The map doubles past
       4,096 nodes (2,944 today, a nested mod state adds about 4.3) and again past 8,192 and 16,384. More for each player: about
       236,000 at 480 states in `SM_Main`, 787,000 at 2,000.
     - **A model or graph that isn't there** **[dis]** (client Steam build 27410447; not seen in a running game): a render model that
       doesn't resolve gives its record handle 0, the set-up is skipped and nothing is drawn. A graph that doesn't resolve makes
       `0x94be40` answer 2, so the check in front of the evaluation (`0x9400c0`) says no, and `speed/GraphEval` (`0x935870`) never
       runs for that instance; `0x94dd00` goes through the same check, and `0x94e3a0` leaves when the skeleton (`+0x588`) is 0.
     - **Proof** **[rt]** (lab server svn 1287369, a `1_Player` with no client, the hand slot from the server every 2 steps):
       a state like `Attack_Sword_Shield_02` with the hammer's `Attack_Heavy_01` clip: control (the game's graph) moves the hand
       at most 0.22 m, 0.569 m on average from the reference; merged 1.20 m, 0.116 m from the game's own state with that clip
       (two players, same sequence: 0.05 m). Entered too: `Block_FullBody` (the game's guard clip: 0.019 m from the game's pose,
       the game against itself 0.015 m), `DodgeRoll_FullBody`, 30 states nested beside a hammer state, `SM_Main` with 7 nested.
       Both hands, overlays set by edited copies of the game's casts: staff overlay 0.17 to 0.25 m (control 0.53, the game
       against itself 0.22; the weakest case), wand overlay 0.13 m (0.67, 0.09), bow overlay 0.07 to 0.12 m (0.30 to 0.36,
       0.14), staff full-body 0.035 to 0.042 m (0.37, 0.10); `SM_Staff_Overlay` at its 21: first and last enter; a second wand
       cast before the first ends continues the clip. Offline, the two merges give the same bytes for every kind of neighbour
       (369 host checks). On the lab the service's merge takes 52 to 65 ms of a boot (three boots). Not seen: anything drawn,
       a joined player, root motion moving the body.
6. **Validation route.** Done for geometry and skin, over every skinned model (section 6); the client test is open.

## 8. Open questions
- In game:
  - the chirality marker of the cube sword, read with the blade upright (spiral strands nearest the camera rise "/"
    when the conversion is right);
  - whether weapon icons re-render from an overridden model. Weapon icons are drawn from `iconModel` through the
    item icon scene (render to texture). If that render runs, or is cached, before the override's renderData is
    streamed, the icon keeps the vanilla shape while the held model is new (asset-layer's documented upload limit)
    **[inf]**. Check: look at the Bronze Sword's inventory icon on a save past the intro;
  - the new item `Kiln_Sample_TowerSword`: craft it, hold it, read its icon, and check ModelSample's three PASS
    lines.

  Settled there: the streamer reads a kiln.assets blob for renderData.
- `boundingSphere` algorithm (the cooker writes a conservative sphere); meshlets (never cooked: `createMeshlets` exists as a converter option).
- Material flag bit 6 ("Foliage") on weapons; `RenderModelMaterial.materialFlags` = the material's own flags (sword: equal).
- Joint name hash remains open. Blend-shape format is in [building.md](building.md) §3.4; dev.28 cloth/chain
  containers, packed scalars and chain frame are below. New authored cosmetic simulation still needs a client check.
- How the renderer culls a skinned mesh animated outside its stored `boundingBox`, which is the exact bind-pose bounds on the game's own models.
- Pickup models (an item lying on the ground): which reference the pickup entity draws (`overridePickupEntity` is null on weapons).

## 9. Cloth and chains2 (dev.28; client 26430625 / server 26430253)

C `5d9ef2f1…`, S `f0d824be…`; dossier chapter 16e, blocks-b REPORT delta/VERIFY. Backend pairing was corrected
by VERIFY; later chapter closes the chain canonical frame and extent clamp. These are format/inspection contracts,
not an installed physical cooker or proof of a novel model being drawn.

### Containers [refl] [data]

RenderModel 0x160 B/align16: hierarchy GUID `+0x80`, globalScale `+0x9c`, skinningMap `+0xd4`, optional cloth/chain
`+0xdc/+0xe0`, colliders `+0xe4`, sleeves `+0x100`, joint counts u16 `+0x108/+0x10a`. Mesh 56 B has clothMeshIndex
byte `+0x36`: **0 rigid, 1..N selects cloth mesh**, not zero-based. Corpus: 235/10470 models, 320 cloth meshes;
particle counts 22–817 are observations, not engine maxima. Matrix43 is **64 B/align16**, three padded rotation
columns plus translation `+0x30`, not packed 12 floats.

ClothData 20 B: hasSkinning `+0`, meshes BlobArray `+4`, total simulation triangles/render vertices `+0xc/+0x10`.
RenderClothMesh 232 B begins with 164-byte MeshResource; gravity/wind/drag/lift/damping `+0xa4..+0xb4`, inertias
`+0xb8/+0xbc/+0xc0`, tether stiffness `+0xc4`, phase stiffness/compression/stretch `+0xc8/+0xcc/+0xd0`, motion stiffness
`+0xd4`, friction `+0xd8`, solver frequency `+0xdc`, unlimited/max motion radii `+0xe0/+0xe4`.
MeshResource: Fabric 68 B `+0`, simulation float3 positions/inverse masses/stiffness/weights `+0x44/+0x4c/+0x54/+0x5c`,
triangles `+0x64`, blend deltas `+0x6c`, skin records 8 B `+0x74`, pinned indices u16 `+0x7c`, render positions/UV/
triangles/render-to-simulation indices `+0x84/+0x8c/+0x94/+0x9c`.
Fabric: particle count u32 `+0`, BlobArrays phases/sets/rest values/stiffness/pair indices/anchors/tether lengths/
triangles `+4/+0xc/+0x14/+0x1c/+0x24/+0x2c/+0x34/+0x3c`. Pair count=2×rest count; final set endpoint=rest count;
parallel particle/render arrays must agree; pinned skinned indices address inverse-mass-zero particles.

ClothColliderData 28 B: flags `+0/+1`, spheres/capsules/instances `+4/+0xc/+0x14`. Sphere 24 B has center/radius `+0/+0xc`,
skin `+0x10`; Capsule 40 B has center/radius pairs `+0/+0xc` and `+0x10/+0x1c`, skin `+0x20`. Skin is four u8 joints
then four u8 weights. Runtime allows **spheres+2×capsules<=32** after expansion, otherwise clears collision lists;
raw lists>32 reject setup. globalScale multiplies centers/radii; do not scale bind geometry twice.

### Chain2 palette, packing and frame [refl] [data] [static]

All 52 chain-bearing models use **chains2** (139 chains); legacy chains/config arrays are empty. ChainData 104 B
has chains2 `+8`, anchors (u8 hierarchy joints/default Matrix43/rest float3) `+0x20/+0x28/+0x30`, joints/modelMatrices/
inverse binds/rest positions `+0x38/+0x40/+0x48/+0x50`. Chain2 stride 140: rotation flag `+0`, gravity `+4`, Config2
108 B `+8`, GUID `+0x74`, collider index byte `+0x84`, half-open joint range u16 `+0x86/+0x88`.

**joints index reserved skin-palette slots**, not hierarchy bones. All 52 models satisfy skinningMap[joint]==0 at
these placeholders; sorting/deduplicating them with ordinary bones destroys physical slots. Range length=config.count,
rest-position count=count−1. Config2: packed rests BlobArray `+0x30`, motionRadius[7] `+0x38`, extentRest u16 `+0x54`,
extentMaxAllowedDist u16 `+0x56`, radius u16 `+0x58`, tip/gravity bytes `+0x5a/+0x5b`, angleCos u16[7] `+0x5c`,
count u16 `+0x6a`; horizontal/vertical linear inertia u16 `+0x18/+0x1a`.

- Signed 10-bit XYZ in bits 0/10/20 → component×extentRestPosition/**511000** metres. Not half-floats.
- Linear inertia=u16×2/65535; angleCos=u16×2/65535−1; radius=u16×0.001 m; tip=u8/255; gravity=u8/100.
- Setup C `0xe7e30` copies count−1 into seven-slot fixed arrays **without a bounds check**. Writer must reject
  count>8 (shipped 2..8); malformed data can overrun, not safely fail.
- **extentMaxAllowedDist is radial post-solve millimetres**, not rest quantization. C **`0x11e4b20`**, read
  `0x11e4bf7`, expands to R=u16×0.001 and clamps particles 1..count−1 about canonical root 0: if |p|²>R²,
  p*=R/|p| before serializing queued packet. Direct solver add does not use this field as a bound.

Canonical frame (C `0xe6320`, matrix multiply `0xe8fa0`, quaternion `0xe5370`): column vectors; game X reflected
from glTF. A=anchor global bind, B_i=physical global binds, stored M0=A^-1 B0, Mi=B_(i−1)^-1 Bi. Reconstruct those
B_i. Shortest-arc Q rotates (0,−1,0) to normalize(B1.pos−B0.pos); rest r_i=R(Q)^T(B_i.pos−B0.pos), root=0.
Antiparallel branch uses perpendicular axis (0,0,−1), w=0. Anchors/default poses and inverse binds remain distinct.
[data] Canonical reconstruction covered all 139; re-encoding with each stored extent and signed saturation agrees
within one integer code step. Vanilla truncates extent to whole mm (within 1.001 mm); safer ceil-based authored policy
in chapter 16e is not byte-identical vanilla cooking. Full tuning/encoder algorithms remain there, not copied here.

### Runtime ownership and backend correction [static]

| C RVA | Reconstructed inspection contract |
|---|---|
| `0xe7360` | `bool CreateCloth(RenderSystem*,ClothFactory*,RenderInstance*)` |
| `0xe8770` | `void GatherColliders(out,sphereScratch,capsuleScratch,const RenderModel*,float globalScale)` |
| `0x11ddfa0` | `ClothFactory*(Allocator*,TaskQueueSetup*)`, null on failure |
| `0x11e0e50` | `void StepCloth(adapter*,s64 deltaNs)`, **upper-only 100000000 ns clamp** |
| `0xe7e30` | `bool CreateChains2(RenderSystem*,RenderInstance*)`, expands config to 128 B |
| `0x11e2480` | `u16 AddSoftwareChain(pool*,const Config128*,const InitialStateViews*)`, 0xffff exhausted |
| `0x11e6c30` | direct pool step `(pool,opaque0,opaque0,s64 dt)`, upper 33 ms clamp → `0x1cd30` |
| `0x11e1ca0` / `0x11e44a0` | queued add / `void StepQueuedChains(frontEnd*)`; not direct-pool step |

Render pass `0xee380` uses software pool RenderSystem `+0x9e0`, or optional job front end `+0x9e8` (setting
cfg byte `+0x3e`, pool held at frontEnd+8). Queued path calls `0x11e6e80` then `0x11e44a0`; both add/unpack paths
use extent/511000. Chains are **not NvCloth**. Cloth begins solver, executes queued chunks, ends; OS-thread split was
not observed. Do not call render-task solvers from a managed tick, retain instance pointers or mutate loaded bytes.
No server counterpart is qualified; reflected server types alone do not prove cosmetic simulation. Novel authored
cloth/chain behavior remains unverified in client. Scratch `models.cloth.readers` / `models.chain2.readers` are
inspection features, not production capabilities.

### The figure's 32 lines, and the ends of the other stores (client 27410447) [dis]

A pool of lines (`0x12112f0(allocator, blocks)`) has blocks of 32 lines, 0x5100 bytes each, and a list of free places, u16 each. Its size is a
setting of the scene (settings `+0x38`, read at `0x1063c2`), and every function works with any number of blocks. Two scenes make one: the world
(`0x853200`) with 16 blocks and a queue in front, and the figure of the inventory, the barber and character creation (`0x244280`) with **one** block
and no queue.

When no place is free, the add (`0x1211810`) answers 0xffff. `0xe92b0` keeps the answer plus one as the line's id, 0x10000. The figure's scene then
hands on the id's low 16 bits less one, **0xffffffff**, and the pool's functions leave exactly 0xffff alone. So from the 33rd line on each of them
writes at block 0x7ffffff, 2.7 TB past the pool: a crash, on the frame the line appears. Taking such a line out (`0xe9a3d`) also puts 0xffff on the
list of free places.

| Function | What | The jump after `cmp place, 0xffff` | Called from |
|---|---|---|---|
| `0x1212c70` | takes a line out | `0x1212c76` `0f 84` | `0xe9a4a`, the queue |
| `0x1215db0` | its spheres | `0x1215dbd` `0f 84` | `0xee739` |
| `0x1215ea0` | its gravity | `0x1215ea6` `74` | `0xee7cb` |
| `0x1215ef0` | its air speed | `0x1215ef6` `74` | nothing |
| `0x1216470` | moves what it hangs on | `0x1216476` `0f 84` | `0xf0540` |
| `0x12163d0` | puts what it hangs on somewhere else | `0x12163d6` `0f 84` | `0xf058d`, the queue |
| `0x1214f40` | reads its joints | `0x1214f6c` `75`, to the read | `0xf188f` |

`visuals.figure_lines` (`native/services/visuals/figure_lines_core.h`) changes one byte in each: `84` to `83`, `74` to `73`, `75` to `72`, "0xffff or
above". The read then writes the joints' rest pose. An eighth byte, `0x244453`, makes the figure's scene ask for 8 blocks.

The other functions that take a place have no guard. `0x1214b50` reads joints: the read above calls it after its jump, and the queue with 16-bit
places. Nothing in the game calls the rest: `0x12106f0` (adds to a line's weight, the only one that writes), `0x1213550` (draws the joints),
`0x1214c80` and `0x1214dc0` (joints), `0x1214ac0`, `0x1214b00` and `0x1214f00` (one number each). A mod that calls one has to compare the place itself.
The queue's own functions compare 16 bits, and it adds a line only while a place is free or after it took one out (`0x1210b94`, `0x1210bec`).

- **Cost:** 145,152 bytes and 448 for the list. The step (`0x1215fc0`) goes through every block, used or not: about 90,000 instructions a block with
  AVX2 (counted, not measured), so 7 more are roughly 0.1 ms for each frame in which the figure's scene runs.
- **The world:** its queue knows 2,112 lines (`0x121272c`). A line past them gets id 0, and every function of the queue leaves id 0 alone: it
  hangs in its rest shape. Of those it knows, 512 have a place in the pool: each frame it sorts them in two orders (`0x1215930`) and takes the first
  384 of one and 128 more of the other. What the orders go by wasn't read. The others have 0xffff in the queue's table, which it compares as 16 bits,
  and keep their last shape (`0x1215380`). Neither end writes anywhere else.
- **Cloth** has no such store: each piece is an NvCloth solver and cloth of its own (`0xe8d7c`, `0xe8dab`) out of the scene's allocator, in both
  scenes. Within one piece more than 32 spheres or 32 capsules undo all cloth of that model (`0xe8f14`, `0xe8f22`).

### What Kiln's cook relies on (tools/modelcook, 0.2.0-dev.30) [refl] [data]

Structure and index spaces only; the authoring side is [docs/kiln/modding/models.md#physics](../kiln/modding/models.md#physics).
The cook writes cloth and chains2 against these layouts and refuses physics when the reflected types of the exe it reads
differ in size, offset or field type (`cook/rendermodel.py` `PHYSICS_LAYOUTS`; layout hashes of client 26430625:
RenderModel `0x0a4db420`, ClothData `0x2ced6d9a`, RenderClothMesh `0xffeba681`, MeshResource `0x9bd855cf`, Fabric
`0x3be74eb9`, ClothColliderData `0x1e7244a8`, ChainData `0xa051aa1c`, Chain2 `0xa411726a`, Config2 `0x7e592e98`).

| Field | Index space | Corpus evidence |
|---|---|---|
| RenderModelMesh `clothMeshIndex` | 0 rigid, 1..N the cloth mesh (one-based) | every index ≤ its model's cloth mesh count |
| MeshResource `simulationSkinningData` joints | **skeleton (hierarchy) joint**, u8 | 83,724 of 83,726 render/simulation skin pairs agree through skinningMap |
| render skin stream | skin-palette slot (skinningMap index) | all skinned models |
| collider sphere/capsule skin joints | **skeleton joint**, u8 | 55 of 105 models with skinned colliders use indices at or above their palette size |
| ChainData `joints` | skin-palette slot, after the sorted slots; skinningMap 0 there | all 52 chain models |
| ChainData `anchorHierarchyJoints` | skeleton joint, u8 | all 52 |

- `skinnedVertexIndices` lists exactly the particles with inverse mass 0, in ascending order (320 of 320 meshes).
- The fabric's `triangles` are the simulation triangles flattened; the render triangles map onto them through
  `renderSimulationVertexIndices` in the same order and winding (319 of 320 meshes; the other has different counts).
- `stiffnessValues` and `simulationStiffnesses` are empty in all 320 meshes; ClothData's two totals are the sums of the
  meshes' simulation triangles and render vertices (235 of 235 models).
- Collider `instances`: one per cloth mesh, in cloth order, each listing its sphere and capsule indices, whenever the
  model has colliders; none when it has none (all 110 models with colliders; 125 without).
- `chainColliders`: one per chain, and chain i names collider i (`colliderIndex`), in all 52 chain models; 22 of the
  139 colliders are empty (no shape, `hasSkinning` false). CreateChains2 (`0xe7e30`) does not read `colliderIndex`.
- Runtime anchor index of chain i is the legacy chain count + i (`0xee380`); the legacy list is empty everywhere.
- Every chain re-encodes within one code step through the cook's own frame and quantizer
  (`tools/modelcook/tests/game_chain_check.py` on client 26430625: 139 of 139, worst error 1 code).

### Chains on the player's skeleton (client 27410447) [dis] [data]

29 of the game's models on the player skeleton swing extra joints that aren't in it, each line hung on a player bone: the anchor follows the
animated pose, the line's joints are slots of the model's palette. So a mod's own bones can swing on the player without a skeleton of their own
(cook/boneset.py, [models.md](../kiln/modding/models.md#own-bones); the mod's side:
[character-bones.md](../kiln/modding/character-bones.md)). Read in this build's client:

| Address | What |
|---|---|
| `0xe92b0` | CreateChains2 (was `0xe7e30`); its loop at `0xe9586` copies count−1 rests with no bounds check: 2 to 8 joints a line |
| `0xee3d3` | a chain with more than 4 collider spheres gets none of them |
| `0xefa95` | the queued chain front end takes at most 1,024 (`0x400`) models a frame |

The chain's `gravityScale`, `angleLimitCos`, `motionRadius` and linear inertia of a mod's chain may differ from the table above
(models.md#assetsphysicsjson); the cook writes them into the same Config2 fields.

### Wind (client 27410447) [dis]

The solver has an air speed per chain and a setter for it, and nothing calls the setter. `visuals.line_wind` makes that call
(`native/services/visuals/line_wind_core.h`, `sigdb/symbols/client.d/line-wind.json`).

| Address | What |
|---|---|
| `0xee0b0` | `void(RenderSystem*, RenderInstance*, model data*, pose span*)`: per model and frame, on the pose job's threads, before the step: each chain's colliders and gravity. It works out the breeze at its start and drops the result |
| `0x1215ea0` / `0x1215d30` | a chain's gravity, straight into a pool (index) / through the queued front end (id) |
| `0x1215ef0` / `0x1215f40` | a chain's air speed, the same arguments, m/s in the world's axes. **No caller** |
| `0x1212c70` | takes a chain out of a pool (both front ends) and sets its gravity and air speed to 0: the next chain in that place starts without wind |
| `0x100ff0` | where the breeze blows: (−sin 1°, 0, cos 1°). Its speed is 4 + 2.5 × the mean of three cosines (5.87, 2.33 and 0.94 s) of the simulation's clock: 1.5 to 6.5 m/s |
| `0x197e0`, `0x11340`, `0x89a0` | the step for AVX2, SSE4 and SSE2, chosen at `0x1cd30`: 32 chains a block, three substeps h of a third of the frame (at most 50 ms queued, 33 ms direct) |

- A substep turns the air into the chain's frame and mixes min(1, inverseMass × `dragCoefficient` × h) of (air × h − the joint's motion) into each
  joint's motion, then come a cap of 1.5 m, damping, gravity, and after them distances, spheres, bend and angle limits; the reach once at the end.
  A joint's inverse mass is the config's × (1 + 0.35 (i − 1) / (n − 2)), the root's 0.
- Kiln cooks `dragCoefficient` = 0.5 × `wind` × mass, so the lean doesn't depend on the mass, and marks the chain with `KW1` in the bytes +1 to +3
  of Chain2: the game reads `propagateRotation` at +0 as one byte. A chain without `wind` keeps drag 0 and no mark. Kiln leaves chains without the
  mark alone, the game's own too.
- **Front ends:** the player's world (scene `0x853200`) has the queued one, 512 chains simulated at once out of 2,112 known. The scenes of a figure
  (inventory, barber, character creation, `0x244280`) step a direct pool of one block, 32 chains for all the figure wears; Kiln makes it 8 blocks, 256 chains (`visuals.figure_lines`).

## 10. Changing a living creature's model (33.28; client Steam build of 27410447 / server 27410843) **[dis]**

The client program `dynamic_render_model` (rva `0x30caa0`) gives a creature its body: it takes `ModelResource.model`,
makes a render instance and keeps its handle in `ModelComponent` (handle first). `r14` is the context, `[rsp+0x78]`
points at the component, `[rbp-0x20]` holds the RenderScene, and `rbx:rdi` is the model GUID that the instance is
compared with and created with. `ModelResource` and `ModelDynamic` exist on the client only; the server knows no model.

- **The tap** is at `0x30cca4` (`call IsHidden`), after hiding's lookup by the creature's own model. Writing another GUID
  into `rbx:rdi` while the handle is 0 makes the game create the body with it.
- **The game's own "model changed" branch** (`0x30cbf3` to `0x30cc7e`) removes the instance, writes handle 0 and comes
  back to the tap in the same pass, so one body goes and the next is made with no step between. It touches neither `rbx`
  nor `rdi` nor `xmm6` and loads what it needs from the frame.
- **Renderer:** internal scene = `[RenderScene+0xa0]` (`+0x98` on 26430625), model manager = `[internal+0x18]`,
  instance by handle = sigdb `outline/Instance`, instance `+0x108` = model. The manager is made once per application,
  so a reference held across a world change is released through the same manager.
- **Model:** `+0x10` reference count, `+0x14` set up, `+0x18` GUID, `+0x68` mesh handle (generation and index).
  `AcquireModel` and `ReleaseModel` take no lock, nor does the game's create: call them only inside a client render
  program that holds RenderScene (the world's thread).
- **Mesh there:** loader = `[manager+0x16448]`, entry = `[loader+0x198]` + index x `0xd0`; ready when the loads running
  (`+0x13`) and the error byte (`+0x14`) are 0 and the index's bit of the waiting set `[loader+0x200]` is clear.
- **Order in a client step:** animation graph, slots, pose, `arachnophobia_swap` (631), `static_render_model` (632),
  `dynamic_render_model` (633), `move_model`, `pose_model_2`, fade, VFX. The new body gets the running pose and the
  attached effects in the same step, because they hang on the animation graph, not on the model.
- `static_render_model` takes only entities without `Hide`, `ClientToggleState`, `HighlightColor`, `ModelDynamic` and
  `Transparency`. The game's own arachnophobia swap uses `rbx:rdi` too, so it wins over a mod's model while it is on.

### Creatures drawn once (33.31) **[dis] [data] [static]**

Most creatures never reach `dynamic_render_model`. A scan of all 12,454 templates of this build: 9,735 have a model, 786
are creatures, and **757 of the 786** carry none of the five components above, so `static_render_model` (an INIT
program) draws them once. `Base_Enemy`, `Enemy_Vukah_Melee` and every mod creature cloned from them are among these.
Until 0.2.0-dev.33.31 a change to such a creature's model did nothing.

- **Where Kiln reaches them:** a stage after `move_model` and one before `pose_model_2` (kiln.world program wraps). Both
  programs write RenderScene and read `ModelComponent` on the client world's thread, after `dynamic_render_model`. Of the
  757, 738 have `AnimationGraphComponent2` (posed) and the other 19 have no `StaticTransform` (moved), so each creature is
  met. A stage gets no slice, and no component pointer, for an entity its program doesn't match, so a stage on
  `dynamic_render_model` itself could not reach them. Of the other templates with a model and none of the five, 4,976
  have `StaticTransform` and no animation graph: neither program meets those.
- **Instance record** (`0x1b0` bytes): previous transform `+0x00` (56 bytes), current transform `+0x38`, model `+0x108`,
  flag byte `+0x13c`.
- **The swap** is the game's own create and remove. Create `visuals/CreateInstance` (rva `0xfe9d0`): renderer, model
  GUID, transform, returns the handle, 0 on failure; it takes its own model reference and marks the instance for upload.
  Remove `visuals/RemoveInstances` (rva `0x111760`): renderer and a span `{u32* handles; u64 count}`. Kiln copies the old
  body's transform, creates, writes the new handle into `ModelComponent` (client only) and then removes the old one.
- **Handles:** 24-bit place in a pool of fixed size, 8-bit generation above it. The records never move. A removed body's
  handle is dead at once and does nothing in any later call; its place is free again after the frame's upload. A full
  pool gives handle 0 without a log line, so Kiln tries a swap five times, 60 steps apart, before it refuses the row.
- **Going and coming back:** when the entity goes from the client world, `ModelComponent`'s remove handler (rva
  `0x28a9b0`) removes the body the component names then, Kiln's too. INIT programs run over the list of new entities at
  `storage+0x1e0` (`RunInitPrograms`, rva `0x9b3e00`), which only `CreateEntity` (rva `0x98eb20`) fills. So a creature
  that comes back is a new entity with a body of its own model, and Kiln changes it again; one that is only out of the
  picture keeps its body.
- **A body that would not be drawn:** see section 5, a posed instance on another skeleton or with `jointCount` 0 gets no
  joints, and the upload leaves it out in every frame without a log line. Kiln compares both models when the row is set
  and, for a creature drawn once, again right before the swap, where both are loaded.
- **What `static_render_model` sets once:** the flag byte, through `visuals/SetUnanimated` (rva `0x114490`), on a body
  whose entity has no `ClientAnimationGraphInput`. Kiln copies the byte and marks the new instance for upload (flag 2).
  The group and transparency values it passes are the create's defaults. `ArachnophobiaModelToggle` is on none of the 757.

### Placed pieces (1.0.0) **[dis] [data] [static]**

The same swap serves placed props (`PropModels`, rows of their own). They differ from creatures in three things:

- **Who meets them:** plain props (`StaticTransform`, no animation graph) are met by neither `move_model` nor
  `pose_model_2`. A new one is met by `static_render_model`: `ModelComponent` in its WRITE list and `RenderScene` in
  SYS_WRITE, right after its body was made, on the client world's thread. For a piece that is already there Kiln asks the
  game's own `GetComponent` for the entity's `ModelComponent` (4 bytes, the handle) from inside the two stages above, for
  a bounded number of listed pieces a step.
- **What fits:** 3,965 `Prop` templates are rigid and unposed: the upload never asks for joints, so any model is drawn. A
  posed one has `AnimationGraphComponent2`, `ItemCollectionComponent` or `DynamicItemCollectionComponent`; there the skeletons are compared
  right before the swap, as for a creature.
- **A highlighted piece** gets one of the five components, so `dynamic_render_model` draws it. Its own model-changed test
  (client rva `0x30cbca`) compares two GUIDs of its own component, not the instance's model, so it leaves a body that Kiln
  chose alone. On 27410447 the tap at `0x30cca4` runs before the program reads the handle for visibility, highlight and
  transparency. Its model-changed branch removes the instance at `0x30cc46` and clears the handle at `0x30cc7b` before
  trying to make a new one at `0x30cdd7`. For a prop Kiln uses the same create-first swap here as in the stages and
  leaves the program counter alone. A creature still takes the program's own branch.
- **Who owns the handle on 27410447.** The static program stores the create result in the component at `0x31d4ab`.
  It reads it back for the group, transparency and unanimated setters. The component remove handler at `0x28a9b0`
  hands its current handle to the scene's remove forwarder at `0xf7d70`. The renderer checks the generation at
  `0xf99a0`, releases the model and advances the generation at `0x11197f`. Kiln checks the component and handle
  again after creating a replacement. If they changed, Kiln discards the new instance. The upload at `0x1175c0`
  reads the model from the instance. This reading does not establish how a swap looks in a fade or at a distance.

#### Kiln's other stages that stood on `dynamic_render_model` (33.31) **[data] [static]**

- **Model colours** (`native/services/ui/model_colors.cpp`, `g_stages`) had their only stage there, so nothing showed on
  the 757. Now also after `move_model` (priority 1) and before `pose_model_2` (priority -1): after the swap above in the
  same step, whichever of the two registered first.
  - Both programs have flags `0x601` (pinned to the world's thread) and interval 1, and their loops (rva `0x315500`,
    `0x317a30`) have no change test: a body that stands still, or is never seen, is met in every step all the same.
  - The upload pass (rva `0x1175c0`) goes over the marked instances and knows no camera: it packs a body out of view too.
    It leaves one marked for a later frame while its model loads, while its cloth isn't made, and while a posed one has no
    joints yet. The record is built anew from the instance each time, so a colour is multiplied in once per packing.
  - By the templates: loot and storage chests, doors, Flame Altars and production machines are met; 4,991 of the 9,751
    with a model (plain props, `Craftingstation_Workbench`) by none of the three.
- **Outlines** (`outline.cpp`, `stage`) work on any body (the handle is read from `ModelComponent` through the ECS), but
  took the `RenderScene` only from a `dynamic_render_model` slice: none in a client world where no body has one of the
  five. The other two programs give it now, in a step the first didn't run in.
- **Held-weapon mesh glow** (`mesh_glow.cpp`, `stage_dyn`) needs nothing: its targets are `VisualEquipment` bodies in a
  hand, and of 651 such templates 650 have `Hide` (only `test_torch_toon_stack` has none of the five). No creature
  template has a sub-entity with a model in a hand (the 13 hand sub-entities are effects): a creature's weapon is part of
  its body, which weapon glow can't single out.
- **Invisible players** (`self_invisible.cpp`) doesn't stand on `dynamic_render_model`: its stages are on
  `render_equipment_models_ag2` and `local_visual_equipment_hide`, and what it hides gets `Hide`.

# VFX, particles, materials and shaders (for kiln.vfx)

Client Steam build 26430625 / svn 1287369 (`enshrouded.exe` sha256 `5d9ef2f1…`, `enshrouded.kfc` version
`1287369|^/game38/branches/release_1.0|2026-11-04T11:17:54Z`); dedicated server Steam 26430253 (`f0d824be…`) for
comparison. RVAs are client RVAs (image base `0x140000000`). Sources:
- the game's own reflection, read offline from the exe with `tools/kfc`;
- every VFX, material and shader resource of the client KFC, decoded with `tools/kfc`;
- SPIR-V read with `spirv-dis`/`spirv-val` (local tools, nothing kept in the repo) and the new `tools/kfc/kfc/spirv.py`;
- capstone and Ghidra 12.1.2 headless decompiles without auto-analysis;
- the client's own `enshrouded.log` and the headers of its cache files.

One client session, hosting an offline throwaway world, measured §4.5; everything else was read offline. No game files, no kfc-parser
code and no third-party code are in the repo.

Evidence tags:
- **[refl]** the game's reflection records;
- **[data]** checked over the game files, with counts;
- **[dis]** disassembly / decompile of the client;
- **[spv]** read from the game's SPIR-V;
- **[log]** the client's own log;
- **[gpu]** run on real GPUs in the standalone harness, with no game involved (§3.8);
- **[rt]** seen in a running game;
- **[hyp]** hypothesis, not verified.

**Only §4.5 is [rt].** Whether the game accepts Kiln's modules, and how they look in the world, needs the running game.

## Short answers
- **Particles run on the GPU, in compute.** Every `VfxParticleResource` names one compute shader by content hash: a raw
  SPIR-V 1.5 module, entry `cs_main`, `LocalSize 32 1 1`, generator "Google spiregg" (DXC), so the source was HLSL. All
  14,352 particle entries, 2,921 unique modules, 156.8 MB. The module simulates and appends draw records to GPU lists;
  a fixed set of raster pipelines draws them. **[data] [spv] [dis]**
- **"Particle shader" means that compute module.** It is not a vertex/fragment pair. The look of a sprite particle comes
  from fields it writes into `keen::TransparentInstanceData` (176 B, named in reflection), drawn by the game's fixed
  `Transparent_Forward*` pipelines. **[refl] [spv]**
- **The game's node graph is compiled away.** Reflection still holds the editor types (`VfxDefinition`, `VfxNode`,
  `VfxExpression*`), but no graph or bytecode ships. `useNewVm` is false in all 1,575. What ships is SPIR-V, one
  variable-length parameter stream per particle (`gpuResourceData`) and patch points that write resource indices into
  that stream at load. **[refl] [data] [spv]**
- **Shared modules are parameterised interpreters.** The largest module (1.76 MB) serves 1,260 particles and reads a
  stream with a phi-driven cursor: each value has a mode word and takes more or fewer words. Stream length varies per use
  of the same module (812–840 B). So a colour is not at a fixed offset, and hand-editing floats needs a decoder per
  module. The compact modules are the opposite: fixed offsets, most values baked in as SPIR-V constants. **[data] [spv]**
- **The particle protocol is read in full (§3.5), and runs on the CPU.** A SPIR-V interpreter runs the game's own emitter,
  sprite and `VfxPrepare` modules against the CPU side as read from the exe, with every list and counter invariant checked.
  Kiln's starter modules (`native/services/vfx/shaders`) pass the same harness, on the CPU and on real GPUs. **[gpu]** They
  have not run inside the game.
- **Shaders live in `keen::GpcResource`** (74 resources): pipelines, layouts, descriptor names, and a code blob of
  concatenated SPIR-V modules, 1,485 modules in 28.7 MB. Debug code is referenced but not shipped. Pipelines are found by
  index, not by name. **[refl] [data] [dis]**
- **The game verifies shader code at run time.** Its pipeline streamer recomputes `ContentHash` over code that covers a
  whole blob and checks an XXH3-64 checksum over ranges. A mismatch logs "[pipeline_streaming] Checksum error…", and for
  VFX ends in a fatal "error streaming vfx pipeline". kiln.assets' sha256 hash rule is therefore wrong for shader blobs.
  **[dis]**
- **Keen's ContentHash is solved.** It is a 128-bit AES-round hash; `tools/kfc/kfc/contenthash.py` reproduces it for
  4,473 of 4,473 blobs tried, and the empty-input result equals the three constants the game tests against. `keen::
  XxHash64` is XXH3-64: 1,485 of 1,485 module checksums match. **[data] [dis]**
- **Unknown GUIDs are fatal.** Asking for a VFX GUID the VFX system did not register at init aborts the process
  ("corrupted vfx resource reference"). Too many resources, a missing pipeline blob or a failed pipeline compile abort too.
  There is no soft failure anywhere in this path. **[dis]**
- **New resources work through kiln.assets, if they are there early.** The VFX system enumerates VFX, mesh and curve
  resources once, through `ResourcesByType` (`S+0x7d0`), a slot kiln.assets hooks. So `assets.json` entries are seen, and
  `Assets.Register` after that point is not, unless the enumeration is re-run (it looks safe to, **[hyp]**). **[dis]**
- **Materials do not choose shaders.** `RenderEffectId` (11 values) plus flag bits choose among fixed pipelines. A
  clone can change every parameter and texture of the PBR block and the flags, and nothing about the code. Vanilla uses
  3 of the 11 effect ids. **[refl] [data]**
- **The server has no VFX.** No `VfxResource`, `RenderMaterialResource` or `GpcResource`, and no `[vfx]` strings beyond the
  shared program names. Its templates and sequences hold the GUIDs anyway. Clients make every effect from replicated
  state. **[data]**
- **Vulkan only.** No D3D imports; DX12 strings exist only for a DXGI present path behind `--enable-dxgi`. Shaders are
  SPIR-V only on this PC build. **[dis] [log]** (`docs/re/client-render.md`.)
- **"Processing Vulkan shaders" is Steam's**, a Fossilize replay in `steamapps/shadercache/1203620`, not game code. The
  game's own cache is `%LOCALAPPDATA%/enshrouded/caches/vk_pipeline_cache.bin`, tagged with the build number. **[data]**

## 1. Inventory **[refl] [data]**
The brief's "VfxResource 2,044" is the number of sound patch points inside VFX (`docs/re/audio.md`). There are 1,575
`VfxResource`s.

| Type | Size, layout hash | Client / server | What |
|---|---|---|---|
| `VfxResource` | 216 B, `0xf6128527` | 1,575 / 0 | One effect (§2). 16 have no particles |
| `VfxMeshResource` | 56 B, `0xe79cbc08` | 638 / 279 | Particle mesh: counts, bounding sphere, blob (§2.5) |
| `VfxCurveResource` | 16 B | 8 / 0 | `samples[]` over a time range. Only 3 are used by patch points |
| `VfxJointCollectionResource` | 24 B | 30 / 4 | Skeleton + joint list for emitting from a body |
| `VfxSystemResource` | 16 B | 1 / 0 | Holds the 3D simplex noise texture |
| `NotifierResource` | 124 B, `0x688596e9` | 2,319 / 2,319 | `defaultVfx` (1,909 set), parameters, `defaultSound` |
| `RenderTextureResource` | 72 B, `0xef11efbc` | 304 / 0 | 272 2D, 28 3D, 4 cube; 263 `bindless`. What VFX images name |
| `RenderDecal` | 44 B | 52 / 0 | Decal data block with texture patch points |
| `RenderMaterialResource` | 40 B, `0x7804bc58` | 3,458 / 0 | §5 |
| `RenderModel` | 352 B | 10,470 / 0 | `docs/re/models.md`. Vertex format `Vfx` has 0 meshes: VFX meshes are a separate type |
| `GpcResource` | 136 B, `0x3ea062ce` | 74 / 0 | §6 |
| `RenderResources`, `RenderSystemResource` | 168 B, 304 B | 1 / 0 | `gpcResources` list, global noise, snow, blue-noise maps |
| `Game38ClientResources` | 2400 B | 1 / 0 | Seven global VFX (`grassVfx`, `waterVfx`, `areaLootVfx`, build gizmos…), LUTs |
| `AmbientVfxCollectionResource` | 32 B | 1 / 0 | 48 ambient effects by environment, weather, time |
| `AmbientPostProcessingResource`, `CharacterScenePostProcessingResource` | 144 B, 96 B | 1, 1 / 0 | Data-only grading (§6.8) |
| `MaterialFeedback` + collection, `WaterSurfaceEffectMaterialResource`, `FishingEffectResource`, `VoxelMaterialVfxDataResource` | | 274 + 1, 2, 1, 1 / 193 + ?, 0, 0, 1 | Tables naming VFX |

Editor-only types exist in reflection but have no resources: `VfxDefinition`, `VfxNode`, `VfxImage`, `VfxMeshObject`,
`VfxJointCollection`, `VfxExpression`, `VfxParameterExpression`, `VfxStateExpression`, 26 `VfxExpressionValue_*`, 21
`VfxEffectParameter*`, `Material`, `PbrMaterial`. `keen::ds::*` mirrors them. References in cooked data keep the editor
type's name: `VfxReference` = `ObjectReference<VfxDefinition>`, and the runtime resource has the same GUID, as with
sounds. The exe has the tool's file names (`vfx_definition_node_list.kbf`, `vfx_particle_node_list.kbf`) and the string
"Enable combined shaders", but no compiler.

**VFX have no names.** `VfxResource` has no `debugName` and a particle's `debugName` is a GUID. Of 1,575, 704 can be named
from a referring template and 1,042 from a template or a sequence. **[data]** A catalog has to derive names.

### Who references VFX (census over the client's resources) **[data]**
| Referrer | Hits | Field |
|---|---|---|
| `MaterialFeedbackCollectionResource` | 6,277 | `collisionEffectMatrixEntry[].effects[].vfx` |
| `TemplateResource` | 5,264 + 16 + 1 | `components[].value.vfx` (`VfxComponentResource` and similar), `levels[].vfx`, `errorVfx`. 4,400 templates |
| `MaterialFeedback` | 1,114 + 740 + 407 × 4 | collision, environment, and per-size event effects |
| `ActorSequenceResource` | 1,993 + 104 | `VfxNotifierEvent.vfx`, `SpawnEntityEvent.vfxOnSpawn` |
| `NotifierResource` | 1,909 | `defaultVfx` |
| `ItemInfo` | 1,429 + 132 | `cursorConfig.addFxConfig.oneShotVfx`, `cursorVfx` |
| `SequenceResource` | 343 | `VfxNotifierEvent` in animation clips |
| `BuffTypeCollectionResource` | 147 + 29 | `whileApplied[].vfx`, `onCreate[].vfx` |
| `AmbientVfxCollectionResource`, `SceneResource`, water, fishing, global | 48, 20, 14, 13, 7 | |

## 2. keen::VfxResource **[refl] [data]**
| Offset | Field | Notes |
|---|---|---|
| 0x00, 0x04 | `cullingDistanceMin/Max` f32 | 50–75 m in 1,214 of 1,575 |
| 0x08 | `killTimeInSeconds` u32 | 10 in 1,547 |
| 0x0c | `emitterCount` u32 | 0–11+ |
| 0x10 | `useNewVm` bool | false in all |
| 0x14 | `particles` BlobArray<`VfxParticleResource` 104 B> | 14,352 in total, up to 55 per VFX |
| 0x1c | `stateInfos` BlobArray<`VfxParticleStateBufferInfo`> | parallel to `particles`: names, types and offsets of state members (§2.2) |
| 0x24 | `springs` BlobArray<`VfxSpringResource` 184 B> | ropes; 7 of 1,611 VFX in 27410447 use one. `endPoint` (+0x94) is 0 or 1, also in the 4 without a particle, and all 7 have two `parameters`: it doesn't name a particle |
| 0x2c | `gpuResourceData` BlobArray<u8> | the parameter stream (§2.3) |
| 0x34..0x64 | `meshes`, `models`, `decals`, `images`, `lightFilters`, `sounds`, `curves` | patch points (§2.4) |
| 0x6c | `parameters` BlobArray<`VfxUserEffectParameterDescription` 12 B> | §2.6 |
| 0x74 | `defaultParameterData` u32[16] | the 64-byte block user parameters live in |
| 0xb4 | `defaultParameterDataResourceReferences` | meshes, models, joint collections that parameters may name |
| 0xcc, 0xd4 | `effectJointCollections`, `jointCollectionCount` | |

All 1,575 re-encode byte for byte through `tools/kfc` (§8).

### 2.1 VfxParticleResource (104 B)
- `debugName` (a GUID), `depth` u16, `stateSizeInBytes` u16 (32–320, median 144), `parent` u32 (`0xffffffff` = none),
  `child` u32, `maxCount` u32 (1–20,000; 8,783 entries are 1, i.e. emitters).
- `code` ResourceContentReference (+0x18): the debug SPIR-V; **not in the KFC** for any of 14,352. Category 1483009432.
- `strippedCode` ResourceContentReference (+0x38): the module the game loads. `category` 2603049049, `bundleId` **1**,
  `sortKey` its index. The selector `0xabde30` returns this one unconditionally. **[dis]**
- `initialState` BlobArray<u8> (present in 1,824), `initializeStateGpuResourceDataRange`,
  `evaluateParametersGpuResourceDataRange` Range16: slices of `gpuResourceData`.

8,858 entries are at depth 0, 5,494 at depth 1. Depth 0 is mostly an emitter (`maxCount` 1) that spawns into its `child`.

### 2.2 State members
`stateInfos[i].members[]` = {name, componentCount, componentType (Float, SignedInt, UnsignedInt, BoolMask), offsetInBytes}.
506 distinct name/type pairs: the graph's vocabulary. Every state starts with `VfxBaseParticleState` (20 B: `emitterIndex`,
`myParentEmitterIndex`, `instanceIndex`, `rngState`, `tickCount`), so user members start at +20. Most common: `age`
14,277, `position` 14,030, `lifetime` 13,946, `ageNormalized`, `timer`, `aux`, `velocity`, `color`, `brightness`, `alpha`,
`scale`, `orientation`, `flipbookFrame`, `spin`. These names are debug data: the shader does not read them.

### 2.3 gpuResourceData
Per VFX: median 3,136 B, largest 24,324 B, 5.67 MB in total. Copied to a GPU buffer at activation (`0x1afb50`) with patch points applied, then read
by the compute shader through `g_resourceDataBuffer`.

The stream is **not a fixed struct per module [data] [spv]**:

| Module (bytes of SPIR-V) | Particles using it | Eval stream length, most common | Words that vary between uses |
|---|---|---|---|
| 1,760,180 | 1,260 | 836, 840, 820, 812 | 158 of 209 |
| 828,880 | 1,142 | 788, 796, 800, 784 | 137 of 197 |
| 700,720 | 952 | 924, 912, 932, 916 | 144 of 231 |
| 731,588 | 763 | 700, 708, 704, 712 | 132 of 175 |
| 1,045,544 | 667 | 424, 420, 416, 412 | 79 of 106 |
| 99,944 | 430 | 140, 152, 128, 132 | 19 of 35 |

Reads go through a cursor built from phis: `srl(add(phi(add(prev, 12), phi(…)), 4), 2)`. Only the first few values have a
constant offset (a taint trace of the 828,880-byte module found 12 words at fixed offsets out of 197). So each value
carries a mode that decides how many words follow. The shipped modules behave like interpreters over an option stream.
**[spv]** The stream format has not been decoded. Reading it means following one module by hand: 48,172 instructions for
the 828,880-byte one.

### 2.4 Patch points **[dis]** (`0x1afb50`)
`VfxPatchPoint{Range16 resourceDataRange}`. The game copies `gpuResourceData`, then writes at `start`:

| Array | Stride | Written | Counts |
|---|---|---|---|
| `meshes` | 20 B | u32 mesh index (resolved through `0x19e8c0`: fatal "invalid vfx mesh reference" on a null GUID, index 0 on an unknown one, which draws nothing) | 25,226 points, 360 unique |
| `models` | 20 B | u32 model handle | 10,017, 801 unique |
| `decals` | 20 B | u32 decal handle | 1,770, 52 unique |
| `images` | 24 B | u32 bindless texture index + u32 sampler index (from `VfxSamplerParameters`) | 24,926, 145 unique |
| `lightFilters` | 20 B | u32 bindless index | 2 |
| `sounds` | 20 B | u32 sound index (`VfxSoundEvent` from the shader → `SoundStart` on the CPU) | 2,044, **6 unique** |
| `curves` | 20 B | 5 words: curve location and time scale | 3 |

So the safe, fully understood knobs on an existing VFX are its textures, meshes, models, decals and sounds.

### 2.5 VfxMeshResource blob **[data]** (`meshData`, category 2543730610)
Vertices at 0, then u16 indices. 28 B per vertex, as `Transparent_Forward`'s `vs_main` decodes it **[spv]**:

| Bytes | Field | Decode |
|---|---|---|
| 12 | position | f32×3 |
| 4 | UV | f16×2, origin top-left |
| 4 | normal | 11:11:10: x = bits 0–10 / 1023.5 − 1, y = bits 11–21 / 1023.5 − 1, z = bits 22–31 / 511.5 − 1 |
| 4 | tangent | 10:10:10:2: each / 511.5 − 1, w = bits 30–31 / 1.5 − 1 |
| 4 | colour | RGBA8 unorm. The fragment shader squares rgb |

These are not `RenderModel`'s encodings. Blob size is a multiple of 28 (638 of 638): vertices, indices, then zeros up to the
next multiple. The game relies on it: `0x1ae46b` computes `vertexOffset` as allocation offset / 28 and `indexOffset` as (allocation offset + 28·V) / 2 **[dis]**, so one
blob off the grid shifts every mesh allocated after it. Mesh memory is 0x1100000 B and vanilla's meshes take 17,567,564 of it, about 240 KB of room for all mods (client
27410447: 17,789,548, about 20 KB: §4.3), and running out is fatal **[dis]**. Billboards use a quad in the XY plane, normal −Z: `e55ea493-…`, at
(∓0.5, ±0.5, 0), UV (0,0) top-left, indices 0 1 2 2 3 0, normal word `0x00200400`, tangent word `0x200803ff`, colour
`0xffffffff`, sphere (0, 0, 0, 0.7071068), 140 B. `25b068a4-…` is the same quad in XZ.

## 2.6 User parameters **[refl] [data]**
`VfxUserEffectParameterDescription` = {`nameHash` FNV-1a of the name, `typeId` DsTypeId, `dataRange` into the 64-byte block,
`jointCollectionIndex`}. 8,049 descriptions on 1,344 VFX, 415 distinct names. 32 names are recovered by hashing strings
(covering 1,486 uses): `radius` 384, `duration` 204, `color` 160, `speed` 113, `count` 83, `lifetime` 77, `targetPosition`
47, `distance` 44, `height` 41, `direction` 36, `brightness` 26, `size` 18, `alpha` 17, `spawnRate` 4, … The rest are
unnamed so far.

Game data 1321983 (client 27234833, 0.2.0-dev.32.37): the catalog (`tools/kfc/kfc.py vfx-params`) has 8,128 descriptions on
1,371 VFX, 415 distinct names; 77 named before this pass (2,859 uses), 338 unnamed. A dictionary search over the unnamed
hashes (words from the exe's and the VfxResources' strings and the known names, joined snake_case, camelCase or PascalCase
up to three deep, with a/b/c and digit suffixes; the game's three-colour families end in `_a`/`_b`/`_c`, whose hashes the
last character's xor by 1 and 3 gives away) named 19 more, kept only where the type and the VFX using it fit the words:
`flame_gradient_a/b/c` (133 VFX each), `color_gradient_a/b/c`, `spell_charge_duration` (the casting VFX), `zone_radius_alpha`
and `zone_radius_enabled` (zones, fuses), `pivot_offset`, `joint_collection_b/c`, `fog_density_falloff`, `fog_absorption`,
`isWaterHit`, `shockwaveEnabled`, `debris_crystals`, `data_animation_id`, `building_trigger_type_is_box`: 3,513 of 8,128
uses named. A search this wide also finds nonsense preimages for any hash (about one per hash at three words), so the rest
stay hashes; a hash names its parameter as well as a name does. `VFX_Ability_Casting_Heal_Channel`'s are still
`#6ab9f04c`, `#0b4a53d6`, `#a3cfbf36` (floats), `#1935f309` (a bool) and three colours `#f6fed1f8`/`#f7fed38b`/`#f9fed6b1`
(a family ending `_b`/`_c`/`_a` or `1`/`0`/`2`); it has no `radius`.

Setter: `VfxSetParameter 0x1a4d50(scene, instance, nameHash, typeId, {ptr,size})`. FxController wrappers `0x29d920`–`0x29db60`.
The FxController itself sets `targetPosition` (`0x539c5c1b`) for targeted effects at start (`0x2a1b50`). Callers can also
pass a whole 64-byte block at creation (`hasVfxParameters`), as templates (`VfxParametersTemplateComponent`,
`VfxParametersOverwriteComponent`), sequences and notifiers do.

A value set after the start reaches only what reads it later **[hyp]**. `VFX_Dummy_Impact` (also named `Base_Impact_Explosion_VFX`; `color` at byte 12,
default `#ff00ffff`) is one burst emitter whose particles keep their own `color` state member: with `color` set one FxController update after the
start, its burst showed the default magenta in a client **[rt]**. So kiln.vfx writes the values a VFX describes into `FxParams` (the
block, then `has` = 1) and keeps `VfxSetParameter` for later changes.

**Reading it back (0.2.0-dev.33.28)** **[static]**. Only Kiln's own `VfxSetParameter` calls write the block of an instance Kiln played (call graph on
27410447: the setter's callers are the render layer's wrappers, reached from the FxController's parameter wrappers on handles the
game made, from `FxStart`/`FxUpdate` for targeted entries only, which Kiln never makes, and from one system with an instance of its
own). An instance's block is the 64 bytes at its slot+0x74; `VfxCreateInstance` fills them from the start block when `has` is set, else
from the resource's defaults (res+0x74). So kiln.vfx keeps its own copy (the start block, then each later value the layout accepts)
and `Vfx.TryGet`/`Vfx.ParametersOf` read that copy, with no signature. A new instance the FxController makes for an entry starts
from the entry's start block again; kiln.vfx sends its later values to it (`fresh` in `update()`, since 0.2.0-dev.33.24). A read of the game's own
block (`[scene+0x50] + (instance & 0xffff) * 0xc0 + 0x74`, the generation at +0x8 checked first; the same offsets on the seven client
builds 26404966 to 27410447) is the cross-check, not shipped. [kiln.vfx](../kiln/services/vfx.md#reading-a-parameter-back)
has the API.

### 2.7 Textures a VFX names **[data]**
All 145 are `bindless`, untiled, BC7 (131) or BC5 (14), with `content` category 4010512636, `bundleId` 0, `sortKey` 0 and channel mapping Identity. 136 are Texture2D,
9 Texture3D. The blob holds the mip chain, largest level first. `mipChainContentRanges` has one range per level with more than 4 KiB left to the end of the blob, each
running to the end; a texture with no more than 4 KiB in all has none. That rule holds for every 2D texture checked, with any format that has a chain.

## 3. The simulation: compute modules and draw lists
### 3.1 Passes **[data] [dis]**
`vfx/vfx.gpc` (`ad606c3f-…`) holds the fixed helpers: `VfxPrepare`, four `*Writeback` sorters, `VfxCullInstances`,
`VfxCullInstancesMeshlets`. It also holds `VfxUpdatePipelineLayout`, the layout of every particle module, which has no
pipelines of its own. `vfx/vfx_cpu_drawcall.gpc` holds 6 raster pipelines for model particles (Visibility, GBuffer, Shadows,
each also DoubleSided).

The tick `Vfx_Tick` (`0x1a6660`, from `0x1a5240`) binds each chunk's module and dispatches with the push constant
`data = chunkIndex·4 | phase`. **[dis]** The phases **[dis] [spv]**:

| Phase | When | A module does |
|---|---|---|
| 0 | The last simulation step of a frame, game running | Update and draw |
| 1 | Earlier steps of the same frame (the tick loop catches up in steps) | Update only: modules skip all draw lists |
| 2 | Paused: the step is a fixed 1/60 s (`0xfe502b` ns) | Draw only: no state writes, no spawns, nothing dies. A chunk new this tick gets phase 0 instead |

Update flow in a module, read from the smallest one (9,496 B, three uses; the bigger ones have the same frame) **[spv]**:
1. `chunk = g_chunkUpdate[data >> 2]`;
2. if `GlobalInvocationID.x >= counter[activeParticleCounterByteOffset]`, stop;
3. `id = stateData[oldActiveParticleIndicesOffset + 4·i]`, `state = particleStatesOffset + stateSize·id`;
4. read parameters from `g_resourceDataBuffer` at `evaluateParametersResourceDataOffset`, instance data from
   `g_instanceParameters[state.instanceIndex]`;
5. simulate, write state back;
6. alive: `atomicAdd(nextActiveParticleCounter)`, append to `newActiveParticleIndices`; dead: append to
   `freeParticleIndices`, decrement the emitter's count;
7. append draw records to the feature lists.

The whole protocol, CPU side included, is §3.5.

### 3.2 The ABI **[refl] [data] [spv]**
`VfxUpdatePipelineLayout`: `useBindlessDescriptors = true`, sets {0: `GlobalDescriptorSetLayout`, 1:
`VfxUpdateDescriptorSetLayout`, 4: bindless}, push constants `VfxPushConstants` (8 B: `data`, breadcrumb marker offset).

Every one of the 2,921 modules fits this: all (set, binding) pairs are in the layout. Bindings 83–90 of set 1 are the
layout's 8 static samplers. Set 4 = binding 0 `image[32768]`, binding 1 `sampler[256]`. **[spv]**

The numbers here are client 26430625's (83 bindings, list hash `e69e178e`). Clients 27054636 and 27063612 (game update
2026-12-01, list hash `f4783aed`) add `g_cellData` (StructuredBuffer, stride 16, fragment and compute) at 81, with the world-SDF
bindings 72–80; the breadcrumbs move to 82 and 83 and the static samplers to 84–91. Bindings 0–80 are unchanged. Which layout each
build has, and where Kiln's modules' bindings sit on it: `native/services/vfx/cook/bindings.json`
([vfx-cook.md](../kiln/services/vfx-cook.md#binding-layouts)). **[data]**

Kiln's contract covers every descriptor its modules reference: the 13 used set-1 bindings and set 0 binding 2, `g_counterBuffer`
(`RWByteAddressBuffer`, type 10, stride 0). `gpc_fixtures.py contracts` generates each layout's per-set facts from its GPC fixture and the
committed SPIR-V decorations. The layout key remains the set-1 list hash. The late check reads both the global and VFX-update lists and
refuses any used binding whose number, game name, type or stride differs; only set-1 binding numbers can be remapped. The old
`e69e178e` fixture is reconstructed from the new resource without `g_cellData`: its **set 0 is assumed unchanged and was not captured**
from client 26430625. **[data] [spv]**

Capabilities used by all 2,921: `Shader`, `SignedZeroInfNanPreserve`, `GroupNonUniform`, `GroupNonUniformArithmetic`;
extension `SPV_KHR_float_controls`. Scalar block layout (`spirv-val` needs `--scalar-block-layout`). All have push constants
and no `OpName`s.

Set 1, by what a particle does (particles using each, of 14,352; the full binding list is in `vfx/vfx.gpc`, `kfc.py decode ad606c3f-f737-51b2-9617-e0c5aba82b11 GpcResource`):

| Binding | Name | Stride | Used by |
|---|---|---|---|
| 0 | `g_update` | UBO 1392 (`VfxUpdateBuffer`: time, camera, sun, wind, capacities, counter offsets) | 14,349 |
| 1, 2, 3, 4 | `g_transparentInstance{Unlit,Lit}{Unshaded,Shaded}List`, sort data | 176, 8 | 5,990; 5,489; 7,063 |
| 5, 6 | water mesh, flow mask lists | 144, 60 | 1,412; 1 |
| 7, 8 | `g_injectInstanceList` (volumetric fog) | 116 | 167 |
| 9, 10 | `g_pointLightList` | 52 | 1,025 |
| 11, 12, 35, 36 | decal lists | 112 | 204; 256 |
| 13 | `g_emitterStates` | 32 | 14,345 |
| 17–20 | `g_vfxMeshes`, `g_meshData`, joints | 32, -, 4, 76 | 7,065; 5,245; 2,506 |
| 22, 23 | simplex noise, world height map | | 5,178; 3,505 |
| 24–26, 29, 30, 37, 43–45 | model instances, culling, previous transforms | 128, 48… | 1,280 |
| 27, 28 | sky texture, terraforming cursor instances | 44, 80 | 6; 120 |
| 31, 33, 34 | grass, water displacement, water SDF bodies | 24, 24, 32 | 567; 1,420; 6 |
| 39, 40 | `g_chunkUpdate`, `g_instanceParameters` | 68, 128 (`VfxCombinedEffectParameters`) | all |
| 41, 42 | `g_resourceDataBuffer`, `g_chunkStateDataBuffer` | | all |
| 46–50 | surface pickers, voxel material info | | 2,530; 1,934 |
| 52, 53 | `g_soundEvents`, count | 16 | 980 |
| 54–63 | water bricks, fronts, splash | | 6,587 |
| 72–76 | SDF atlas, BVH (collision) | | 6,891 |
| 81, 82 (82, 83 since 27054636) | breadcrumbs | | all |

The game's `VfxFeature` enum names what a module may do: DrawTransparentMesh, DrawWaterMesh, DrawWaterFlowMaskMesh,
DrawModel, DrawTerraformingCursor, AddDecal, AddScatterDecal, DrawSkyTexture, InjectVolumetricFog, AddPointLight, PlaySound,
AddGrassMovement, AddSnowDisplacement, AddWaterDisplacement, AddWaterSdf, WorldChunks, WaterFallPoints, WaterSplashPoints,
WaterWaveFrontPoints, DynamicHeightmap, WorldSdf. Launch flags `--disable-vfx` and `--disable-vfx-feature-%s` exist
(`0x859320`).

### 3.3 The draw records **[refl] [spv]**
`keen::TransparentInstanceData` (176 B, layout `0x510d10ef`) doubles as indirect draw arguments and per-instance data:
`indexCount`, `instanceCount`, `indexOffset`, `vertexOffset`, `instanceOffset`, `meshIndex`, `image`, `normals` (bindless
texture), `imageSampler`, `uvDistortionMapSampler`, `edgeFadeOutFactor`, `cameraRelativePosition`, `depthFadeDistance`,
`rotation`, `scale`, `color`, `alpha`, `perceptualRoughness`, `uvOffset`, `uvScale`, `uvDistortionOffset`, `uvDistortionScale`,
`uvDistortionStrength`, `uvDistortionMap`, `alphaClipValue`, `alphaClipHalfRange`, `flags`, `motionVectorImage`,
`motionVectorScale`, `flipbookTime`, `encodedFlipbookSize`. The SPIR-V struct has the same offsets.

The `flags` bits have no names in the game. What `fs_main` does with them **[spv]**; values vanilla writes: 0, 1, 2, 3, 5, 6,
0x15, and those with 0x100 **[data]**:

| Bit | Effect | Name used here |
|---|---|---|
| 0 | Output alpha 0, so with premultiplied blending the colour adds | Additive |
| 1 | Colour takes ambient and sun light through the fog volume | Lit |
| 2 | `alpha` becomes a soft erode through `alphaClipValue` and `alphaClipHalfRange` | Clip |
| 3 | The erode reads vertex alpha | ClipVertex |
| 7 | Full shading with the `normals` map | Shaded |
| 8 | Not read by the draw shaders. `SeparateTrianglesByWaterSurfaceAndSize` tests it | Unknown: Kiln leaves it 0 |

Other fields: `image` 0 = white. `encodedFlipbookSize` = columns | rows << 16, `flipbookTime` is fract'd to a frame.
`depthFadeDistance` soft-fades against scene depth above 0.001. `edgeFadeOutFactor` above 0 is a view-angle fade exponent. Colour
result = vertex rgb² × texture rgb × `color`. The draw is `DrawIndexedIndirect` with `gl_InstanceIndex` = `instanceOffset`.

Others: `PointLightData` (52 B), `VolumetricFogInjectInstanceData` (116 B), `ForwardDecalData` (112 B),
`VfxTerraformingCursorInstance`, `VfxSkyTextureInstance`, `WaterFlowMaskMeshInstanceData`, `VfxCullingInstance`.

**Which list [spv].** `g_update.splitTransparentDrawPipelines` = 0: one list (binding 3), counter
`transparentInstanceCounterByteOffset`, capacity `transparentInstanceBufferCapacity`, plus sort data (binding 4) `{key, index}`,
where `h = half(-distance)`, `key = ((h ^ (-(h >> 15) | 0x8000)) & 0xffff) << 16 | (id & 0xffff)`. Not 0: bit 7 goes to binding 3, else
bit 1 to binding 2, else binding 1, each with its own counter and capacity, with no sort data. A full list: `n = atomicAdd(counter, 1)`;
`n >= capacity` undoes the add and skips.

**A point light [spv]** (`PointLightData`, 52 B, sort data `{f32 distance, index}`): `position`; `radiusAndSqrRadius` = half(r²) |
half(r) << 16; `colorAndShadowPositionOffset` = {half(r) << 16 | half(g), half(b) << 16 | half(ox), half(oy) << 16 | half(oz)};
`uniqueId` = instance << 16 | particle id; `orientation` = the quaternion (0,0,0,1) as 4 halves; `spotScaleAndOffset` 0 and flag
bit 1 unset for a point light; flag bit 0 (shadowed) from data; `filterTexture` 0.

**What reads a point light's `flags`, and what the fog does with a light [spv].** Bit 0 = shadowed (the game's `castShadows`),
bit 1 = spot. The fog populate pass and the deferred lighting pass read only those two, cluster culling reads only bit 0,
and all three mask the rest, so bits 2-31 are ignored by the game's own shaders. (Bits 8-15 now carry Kiln's fog cut, see the
last bullets.) Evidence: the SPIR-V of those passes, extracted from the
2026-12-02 client (`1317040|^/game38/branches/release_1.0`), in `dev32/out/research-light-fog/kfc/spv/` (wave folder); ids are
`spirv-dis --raw-id`.
- **Cluster culling** (`cullpl.spvasm`, `ClusterCullingCullPointLights` in `renderer/cluster_culling/cluster_culling.gpc`,
  resource `ed7f9983-cf8c-572b-a6b5-c59e82540fb0`): `flags` is member 6 of the 52-byte record (`%356`). `flags & 1` (`%359`) adds
  the shadow position offset to the position the light is culled at, the half3 in `colorAndShadowPositionOffset` (`%364`-`%377`).
- **Deferred lighting** (`deferred.spvasm`, `renderer/renderer.gpc`, resource `40e6ba42-a397-5790-a5c9-a4151fffe1c5`): `flags`
  is loaded once (`%2270`, byte +44) and tested twice, `& 2` for the spot cone (`%2298`) and `& 1` for the shadow, found by hashing
  `uniqueId` (`%2259`, byte +28; `%2335`-`%2353`). Falloff inside the radius is `(1 - d²/r²)² / (d² + 0.125)` (`%644`-`%649`).
- **Fog** (`populate.spvasm`, `VolumetricFog3ViewVolumePopulate`, pipeline 15 of `volumetric_fog3/volumetric_fog3.gpc`, resource
  `fb5705ec-0808-51c8-b4cf-f819645c33cf`): the only fog pipeline that reads lights (bindings 31-33: `g_clusterCullingVisibleLightBits`,
  `g_lightCellData`, `g_lightData`). It writes the 3D texture `g_outputAmbientAndPointLightRadiance`; the in-scatter
  (`inscatter.spvasm`), ray-march, ground, water and transparent fog passes only sample it. Per light it reads the 52-byte record
  (stride `%685`): `position`, the radius and the colour; `flags`; `orientation` and `spotScaleAndOffset` for a spot; `uniqueId` and
  the shadow position offset for the shadow; `filterTexture`. None of these is a fog switch. `flags` is loaded once (`%1367`)
  and used twice: `& 2` (`%1380`) the spot cone from `orientation` and `spotScaleAndOffset`, `& 1` (`%1407`) the shadow atlas,
  looked up by `uniqueId` when `g_manyLightsParameters` word 0 is above 0 (`%1407`-`%1556`). The falloff is the deferred one
  (`%352`-`%356`): the factor is 8 at the light itself (1 / 0.125), falls off roughly as 1/d² and reaches 0 at the radius, which
  is the soft ball of glow around a light. Scattering is a Henyey-Greenstein phase with a constant g = 0.6 (`%704`). A non-zero
  `filterTexture` multiplies the colour (`%1574`-`%1635`).
- **No per-light fog value.** `PointLightData` has no field for one, and no light carries one. The only fog scales are global: the
  sum over all lights is multiplied by `pointLightFactor` (member 20, `0x1d0`, of `VolumetricFog3ViewVolumePopulateParameters`),
  and `maxPointLightCount` (`0x7a0`, `%1235`) at 0 turns all of them off. (`RenderLightFactors.pointLights` is global too;
  `affectScattering` exists only on decals.) So no template, resource or VFX data can make a light skip the fog; the one thing that
  does is Kiln's own change to the populate shader (last bullet).
- **The same list for all three [inferred].** The deferred and transparent descriptor set layouts (b15-17, b6-8) bind buffers
  with the same three names and strides, filled by `ClusterCullingCullPointLights` from `g_pointLights` (stride 52). That one
  buffer feeds all of them is from the names and strides: the CPU side wasn't traced.
- **Unused bits [spv].** The three readers above mask bits 2-31, so setting one changes nothing they draw. The base
  `Transparent_Forward` fragment shader doesn't read `PointLightData`. **Flags audit** (every module of the 2026-12-02 client's 1,502,
  looked for the load `lights[0][(i * 52 + 44) >> 2]`): 24 read a light's `flags`, `DeferredLighting` ×2, `VolumetricFog3ViewVolumePopulate`
  and 21 `Transparent_Forward` variants (the plain, `Merged`, `EarlyWaterPass` and `LateWaterPass` ones, with the OIT Lit Unshaded and
  Shaded ones). Each mask is `& 1`, and the deferred and fog ones also `& 2`: nothing else uses the loaded word. So bits 8-15
  are ignored by all of them. (Cluster culling reads `flags` as a struct member, above, and masks `& 1`.)
- **Kiln's light writes bits 0 and 1 as 0** (`KL_FLAGS` in `kiln_vfx_params.h`, stored by `kiln_light.hlsl`): not shadowed, not a
  spot. It casts no shadow and shines through walls. **Bits 8-15 now carry Kiln's fog cut**, `round((1 - fog) * 255)` (`KL_FOG_SHIFT`;
  0 for a light with no `fog`). The game's shaders mask them out, so a light's drawing and lighting are unchanged by them; only
  kiln.ui's fog patch reads them, in the populate shader's light loop, where it scales the light's radiance by `(255 - cut) / 255`
  ([kiln/render.md](../kiln/render.md#the-fog-shader-patch-kiln203)). Without that patch the fog lights it like any other.

### 3.4 Data only versus fixed
| Change | How | Status |
|---|---|---|
| Texture, mesh, model, decal, sound of a VFX | Patch point GUIDs | Understood [dis] |
| User parameters (colour, radius, duration…) | Default block, or per play | Understood where a VFX exposes them [refl] [dis] |
| Cull distances, kill time, `maxCount` | Fields | Understood; `maxCount` also drives memory (§ Allocation) |
| Literal rates, sizes, colours in the stream | Words in `gpuResourceData` | Needs a per-module stream decoder (§2.3) |
| Behaviour (forces, shapes, spawn rules) | The SPIR-V | Not data: a different module |
| Sprite look | Fields written to `TransparentInstanceData`, drawn by fixed `Transparent_Forward*` | Fixed unless the raster shader is replaced (§6.6) |

### 3.5 The particle protocol
**Read** from the compact vanilla pair of VFX `54347d4a-…` (emitter 15,544 B, sprite 25,472 B), the 16,836-B light, `VfxPrepare`, and
the CPU side `0x197a20`, `0x1b1aa0`, `0x1a6660`, `0x1a5240`. **Tested** by running those modules in a SPIR-V interpreter
(`native/services/vfx/shaders/test/`) and on real GPUs (§3.8), with the invariants below. Not tested inside the game.

Two levels only: 5,494 of 5,494 children have a depth-0 parent whose `child` points back. `emitterCount` = entries with a child, 1,575 of
1,575 VFX. `child` 0 means none, so a child is never entry 0.

**Allocation [dis] (`0x197a20`, per entry, when an instance gets its memory):**
- Count: **a depth-0 entry always gets 1 state**, whatever `maxCount` says. Others get `maxCount`.
- In the shared state buffer, each block 16-aligned: states, active list A, active list B, free list (u32 each).
- Counters: active A, active B, both start at 1 for depth 0 and 0 otherwise. Free starts at count minus that.
- With a child: an emitter slot, and two more counters at 0 (particle, spawn).
- The state buffer is one for all effects (client 26430625 `0x199dc0`, client 27410447 `0x19c0d0` the same): the caller's chunk count, 1,024 at `0x109f77` (or the scene's own if that is
  smaller), times 65,536 bytes, so 64 MiB at most. A block takes `align16(count * state) + 3 * align16(4 * count)`, worked out in 32 bits: with a
  72-byte state 798,914 is the largest count that fits. One that does not fit gets no memory and the effect does not show; from about 51 million the
  size wraps round, the block is too small, and Init writes the free list past its end.

**Init [dis] (`0x1b1aa0`):** two `VfxChunkUpdateBuffer` tables, one per frame parity, swap A and B everywhere (active counter with next
counter, old list with new list, the child's and parent's active lists). `VfxEmitterState` = {particle counter, spawn counter,
`maxParticleCount` = child count, 0, `particleChunkIndex` = child, instance slot}. Depth 0 is seeded: `emitterIndex` = slot or
0xffffffff, `myParentEmitterIndex` 0, instance slot, random `rngState`, tick 0, then `initialState` or zeros; lists hold 0..count-1.
Other entries: the free list holds count-1..0.

**Tick [dis]:** `VfxPrepare` per active emitter: `maxSpawnCount = min(free, maxParticleCount - particleCount)`, spawn counter = 0. Each
entry's next-active counter = 0. Dispatch sorted by depth with a barrier between depths, ceil(count / 32) groups, so invocation ids cover
0..count-1 rounded up. The module's own test ends the extra ones. Then the parity flips.

**A module's duty [spv]:**
1. `chunk = g_chunkUpdate[data >> 2]`. `i = GlobalInvocationID.x`. Stop if `i >= counter[active]`.
2. `id = data[old + 4i]`, `state = particleStates + stateSize * id`. `rng = state.rngState + i`. First tick when `tickCount == 0`.
3. Alive, or phase 2: write state back unless phase 2 (`tickCount + 1`), `n = atomicAdd(counter[next], 1)`, `data[new + 4n] = id`.
4. Dead: `n = atomicAdd(counter[free], 1)`, `data[freeIndices + 4n] = id`, and `atomicAdd(counter[g_emitterStates[myParentEmitterIndex].particleCounter], -1)`.
   Vanilla does this for roots too, so a dying root decrements emitter slot 0's count. Kiln's roots don't.

**A spawn, from a root, not in phase 2 [spv]:**
1. `emitterIndex >= g_update.emitterStateCount`: skip.
2. `atomicAdd(counter[e.spawnCounter], 1) >= e.maxSpawnCount`: undo, skip.
3. `f = atomicAdd(counter[child.free], -1)`, `newId = data[chunk.childParticleFreeList + 4(f - 1)]`.
4. `a = atomicAdd(counter[child.active], 1)`, `data[chunk.childActiveParticleIndices + 4a] = newId`. The child runs in this same tick.
5. `atomicAdd(counter[e.particleCounter], 1)`.
6. Write the whole child state: 0, parent's `emitterIndex`, `e.instanceIndex`, a new seed, tick 0, zeros.

**Other facts [spv]:**
- RNG: `s = s * 0x2c9277b5 + 0xac564b05`; output `x = ((s >> ((s >> 28) + 4)) ^ s) * 0x108ef2d9; (x >> 22) ^ x`.
- World positions in floats; `cameraRelativePosition = (int(round(p * 131072)) - cameraWorldPosition) / 131072`, so ±16,384 m at most.
- Cull: `dot(c, plane.xyz) + plane.w > radius` for 5 planes means outside.
- Billboard: `rotation = cameraOrientation * rollZ`, on the XY quad.
- Instance flags: bit 0 IsActive, bit 1 IsHidden. Vanilla's compact children die at once when not active.
- The CPU also culls: an instance beyond `cullingDistanceMax` loses its memory (`0x1ad320`), and regains it from the start when near.

**End of an instance [dis]:** `VfxDestroyInstance 0x1a93e0` is the stop: when `killTimeInSeconds` is 0 or the instance has no memory, it goes
at once. Otherwise it stays until now + kill time at most, then all its chunks go, whatever is alive. No API reports that an effect has
finished, so a one-shot played from code needs a stop from Kiln. In practice instances go well before the kill time (§4.5). That
IsActive clears at the stop is **[hyp]**, as the upload was not traced.

### 3.6 Kiln's starter modules and their data
`native/services/vfx/shaders`: `kiln_emitter`, `kiln_sprite`, `kiln_light`, ABI header `kiln_vfx.hlsl`, compiled with `glslc` to
`build/*.spv` (12.9, 33.2, 14.2 KB; `Shader` capability only). **The parameter layout is `kiln_vfx_params.h`**, plain `#define`s for both HLSL
and C++.

Every buffer is declared as raw words with explicit offsets, so struct packing can't differ between compilers. Conservative limits, because
these buffers are shared with every other effect: spawn loop 64 per tick, bursts carried over, a clamped child state clear, frustum loop of 5,
all loops fixed.
Non-finite or out-of-world particles die and never draw. Size is clamped to 64 m.

**What a builder writes for a `VfxBlock`:**

| Field | Value |
|---|---|
| `particles` | For each `ParticleBlock`, two entries: root, then child. A `LightBlock` is one more root |
| root | `depth` 0, `parent` 0xffffffff, `child` = next index, `maxCount` 1, `stateSizeInBytes` `KE_STATE_SIZE`, module `kiln_emitter` |
| child | `depth` 1, `parent` = root index, `child` 0, `maxCount` the block's (derived: ≤ `KILN_VFX_MAX_PARTICLES`; asked for: ≤ 798,914), `stateSizeInBytes` `KS_STATE_SIZE`, module `kiln_sprite` |
| light | `depth` 0, no parent or child, `maxCount` 1, `stateSizeInBytes` `KL_STATE_SIZE`, module `kiln_light` |
| `strippedCode` | The module's real `ContentHash`, category 2603049049, `bundleId` 1, `sortKey` the entry index, as vanilla |
| `code` | Zeros: never selected |
| `debugName` | A GUID as text, as vanilla |
| `initialState` | Empty: state starts zeroed and the modules initialise on tick 0 |
| `evaluateParametersGpuResourceDataRange` | The block's `{start, count}` in `gpuResourceData` |
| `initializeStateGpuResourceDataRange` | `{start, 0}` |
| `stateInfos` | One per entry: the `*_S_*` members and size. Debug data, but keep it correct |
| `gpuResourceData` | The blocks, in order. Total a multiple of 4 (all 1,575 vanilla are) and under 64 KB (Range16) |
| `images` | `{start + KS_IMAGE, 8}`, the `RenderTextureResource`, `VfxSamplerParameters` |
| `meshes` | `{start + KS_MESH, 4}`, a `VfxMeshResource`: Kiln's quad by default, built from §2.5's numbers |
| `sounds` | Later: needs a `kiln_sound` |
| `emitterCount` | The number of roots with a child |
| `cullingDistanceMin/Max` | The block's, default 50, 75 (vanilla's most common) |
| `killTimeInSeconds` | At least the longest particle life + light fade out, rounded up. Vanilla's most common is 10 |
| `useNewVm`, `parameters`, `springs`, `curves`, joints | Empty, false |

Curves are sampled by the builder to 8 evenly spaced values. Colours are linear RGB, so the builder converts sRGB. A burst-only block:
`duration` small and above 0, or the emitter waits for a stop.

### 3.7 Driving a game module instead
Binding particles to one of the game's modules rather than Kiln's gives far less than it looks like.
- The large shared modules take a variable-length stream, undecoded, per module, and the names stay partly guesses.
- The compact modules have fixed offsets but little in them: the 25,472-B sprite exposes draw flags, image, sampler, mesh, an RGBA8 colour, a
  size. Everything else (lifetimes 0.3–0.6 s, upward drift, its curves) is baked in as constants.
- So a `ParticleBlock` can't be expressed on them. What's possible is a retinted, retextured copy of that one effect, tied to one module hash
  that any game update may remove.
- **Its use is diagnostic:** the same VFX with its entries swapped to the 25,472-B module tells the data path (resources, patches, meshes,
  textures) apart from the shader. A builder only has to change the entry's hash and block.

### 3.8 Run on real GPUs **[gpu]**
`native/services/vfx/shaders/test/test_gpu.py` and `gpu/vfxgpu.cpp`: headless Vulkan with no window, swapchain or game. It runs on an NVIDIA RTX 3080 Ti and an AMD iGPU through
RADV (subgroup sizes 32 and 64). With the game's files present, pipeline layouts and comparison shaders come from them at run time. Without
them it derives the layout from Kiln's modules and draws with `test/render_fallback.hlsl`.

| What ran | Result on both GPUs |
|---|---|
| The protocol of §3.5 with real dispatches: chunk seeding, the A/B flip, depth order, barriers between depths and none within | Lists stay a partition of the states and emitter counts match, every tick |
| The CPU suite's scenarios: bursts, rate, loop, overflow, full lists, all phases, stop, hidden, split lists, NaN and huge data | 47 of 47 |
| The game's own emitter, sprite, light and `VfxPrepare` through the same checks | Hold |
| Contention: 32 instances spawning in one depth, all appending to one list, 4,096 particles live | No lost or duplicated slot, no torn or stale state read back, list overflow settles exactly at capacity |
| Draw records as real `vkCmdDrawIndexedIndirect` arguments, drawn by the game's `Transparent_Forward` `vs_main` and `fs_main` | Billboards face the camera at any camera rotation, upright and unmirrored; flipbook frames, additive and alpha blending as §3.3 |
| Kiln's sort keys through the game's `VfxTransparentDrawWriteback` | Nearest on top. The sort itself was done by the test, ascending |
| Cooked output of `kiln-vfxcook` patched as the game patches it | Hashes, wiring and stop times hold. Each effect draws with the cooked quad and the BC7 texture it names, whole mip chain uploaded |

Pipeline compile time, no cache, on the same two GPUs:

| Module | NVIDIA | RADV |
|---|---|---|
| `kiln_emitter`, `kiln_sprite`, `kiln_light` | 19–68 ms | 4–11 ms |
| The game's median module, ~48 KB | 94 ms | 15 ms |
| The game's largest, 1.76 MB | 9.9 s | 3.4 s |
| `Transparent_Forward` (graphics) | 91 ms | - |

**What this leaves open:** whether the game accepts the modules and serves them through kiln.assets; its real camera, exposure and fog values; its radix sort; which queue it
dispatches on; the Lit and Shaded paths with real lighting; the sampler modes a cooked effect names, since the harness draws with one sampler; Windows drivers. (Effects have since been seen in the game, so it does take the modules: [modding/vfx.md](../kiln/modding/vfx.md).)

**Validation.** `test_gpu.py --validate` runs any stage under `VK_LAYER_KHRONOS_validation`. `sync`, the default, adds synchronization validation. `gpuav` adds GPU-assisted
validation with robust access off, unlike the game, so it can see out-of-bounds shader access and bad descriptors. Each run first breaks a rule on purpose and stops if the layer
doesn't report it, and a missing layer stops the run with a message. Findings go to `validation-<stage>.json`.

With layer 1.4.363, both modes, on both GPUs, with and without the game's files: no errors in any stage (the cooked stage ran only with them). The only warnings are GPU-assisted
mode's own notes on its settings and speed. This covers the harness's Vulkan calls and the shader paths its scenes run. It says nothing about the game's own calls, and the
game's modules in the compile stage are built, not run.

### 3.9 Ground decals **[refl] [data] [dis] [spv]**
Client 27410447 unless said. The path is: a VFX compute module appends to an unsorted list and its sort data, the game's radix sort orders it,
`VfxDecalsInstanceWriteback` copies the records in that order, `ClusterCullingCullDecals` marks the view clusters each can touch, and
`DeferredLighting` blends them into the surface before lighting it. Water and transparent surfaces never take one.

- **Record** `keen::ForwardDecalData`, 112 B, binding 35 of set 1, with `{u32 key, u32 index}` on binding 36 (bindings 12 and 11 are a second pair for
  decals that shrink scattered grass, below). +0x00: three rows of `decalTransform` (world position relative to the camera to box coordinates, each -1 to 1);
  +0x30: world bounding sphere (what the cull reads); +0x40: colour, premultiplied; +0x50: emissive tint; +0x60: material index; +0x64: `normalFade`;
  +0x68, +0x6c: `layerMask` and `enableTransparencyCompositionMask`, read by no shader and written 0 by the game.
- **Projection [spv].** `u = x*0.5+0.5`, `v = 0.5-y*0.5`, the weight falls off as `1-|z|^8`, the painted side is the box's `-row2`. Blend:
  `out = before*(1 - colour.a*fade) + decal*fade`, so albedo is premultiplied. A material without a normal map is read as a tilted normal that is always
  blended in, so a flat one has to be given.
- **Surfaces [spv] [dis].** The material's `decalLayerMask` is tested against the pixel's layer: terrain 1, building 2, roof 4, static model 8, skinned
  model 0x10, building decoration 0x20, scatter decoration 0x40, VFX model 0x80. A model with a skeleton gets 0x10, any other 8.
- **Order [spv].** The radix sort is ascending and the later record paints over the earlier. The game's own decal modules key on the decal's age, so
  its older decals cover its newer ones.
- **Material** `keen::RenderDecal` (a render data block with its textures), named by the `VfxResource` through a `VfxDecalPatchPoint` list at +0x44:
  the loader writes the material index into the block, and 0 means not loaded. 2,048 decal materials can be loaded at once.
- **Limit [dis].** 1,024 visible records a frame, counted after frustum culling; an append past it is taken back.
- **Headless proof.** The game's `DeferredLighting` on a real GPU over a made-up G-buffer (`tools/vfxcook/tests/decal_gpu.py`; a surface flagged unlit
  leaves right after the decal loop, showing the blended emissive), and the game's writeback and cluster culling over Kiln's records on the CPU
  (`native/services/vfx/shaders/test/test_decal.py`, with `KILN_GAME`). A Windows
  client draws them; tall grass covers them, which is what the second list is for.

#### The second list: decals that shrink grass **[data] [spv] [dis]**
- **Record** the same `ForwardDecalData`, binding 12 of set 1, with `{u32 key, u32 index}` on binding 11. The game's modules key it on the distance to the
  camera (float bits); order does not matter, the factors multiply.
- **Who appends [spv] [data].** The game's decal modules of 55,668 and 223,076 B, 1,612 of its 1,778 decal entries, the four boss zone decals among them,
  on the same conditions as the first list, with a counter and capacity of its own. The sphere's radius is twice the box's half diagonal plus
  `VfxUpdateBuffer.detailScatteringSizeOffset` (+0x28c); grass planted outside the view looks up the nearest cell at the view's edge, so the sphere has to
  reach further than the box. The module does not look at the scatter map.
- **Capacity [dis]** 4,096 (+0x26c, counter +0x270); past it the append is taken back. `ClusterCullingCullDetailScatterDecals` culls them into clusters.
- **Effect [spv].** Read by `ScatterObjectVoxelWorld_X/Y/Z` and `ScatterObjectVoxelBuilding_PX..NZ` only. For each grass instance, where it is planted and
  inside the box: `scale *= mix(1, texel * scatterScaleFactor, colour.a * (1-|z|^8))`. `scale` multiplies the instance's size; 0 removes it, a value between
  shrinks it. `normalFade` and `decalLayerMask` are not read. Instances are made from the voxels anew each frame, so grass returns when the decal is gone.
- **Shape [spv] [data]** `DecalMaterialData.scatterScaleMap` (+0x18), mip 0, lying as the image does; without one nothing changes. The game's are BC4,
  mostly 64 px. With factor 1, black removes and white leaves; a few use 2 (127 leaves, white doubles). The boss decals' maps are 0 over the painted shape,
  hard-edged, and fuller than the albedo's alpha: close to `1 - min(1, 2 * alpha)`.
- **Which grass [data] [spv]** all of the two `DetailScatterResource`s (world 1,387 models, building 319), the 1.3 to 1.4 m grassland high grass and the
  wetland grass up to 2.4 m included. `BrickCulling_LateDetailScattering` and `BrickDetailScatterCullVoxels` read no decals. **[hyp]** plants and bushes
  that are placed objects are not reached.
- **Kiln** writes it for a decal with `flattenGrass` above 0 (`kiln_decal_grass.spv`). `test_decal.py` runs that module on the CPU, and
  with `KILN_GAME` the game's own `ClusterCullingCullDetailScatterDecals` over its records: it marks the right cells. The shrinking itself is read from
  the SPIR-V, and a Windows client has shown it (2026-12-23, build 27410447): grass gone under the painted part within a second, back with the fade-out, no trail
  behind a decal that follows a character. Tufts planted beside the cleared part still lean in over it, by up to about 0.5 m in tall meadow grass.

## 4. How VFX start and stop
### 4.1 The layers **[dis]**
```
ECS programs, UI, game code
  → EcsFxController: VFX at a transform 0x2a0f30 (floats: 0x2a1040), attached 0x2a0e00, targeted 0x2a0c80
                     one-shot wrappers 0x2a0b80 0x2a0bf0 0x2a0b10 0x2a0a90 (lifetime at most 60 s)
                     loop wrappers 0x2a1ef0 0x2a1f20 0x2a1ec0 0x2a1e80 (no end time)
                     FxStop 0x2a1f70 (78 callers), start 0x2a1b50 (entry type 0 = sound, 1 = VFX), update 0x2a28c0
                     (sounds: 0x2a0700, 0x2a0940, wrappers 0x2a05d0 0x2a0650 0x2a1df0 0x2a1e30)
    → RenderCreateVfx 0xf3910 (jump to 0xfd9d0)
      → VfxCreateInstance 0x197de0(out, scene, const Guid*, transform, params)
        → VfxResolve 0x1a0200: GUID → resource handle; refcount; first use calls VfxActivate 0x1afb50
```
- `VfxCreateInstance` takes an instance slot from a free list (0xc0 B each). An empty pool returns handle 0: that is a soft
  failure. Without user parameters it copies the VFX's defaults.
- Stop: `0x1a93e0`, reached through `0xf7250`. Destroy at once: `0x19c9f0`, reached through `0xf6820`. Flags: `0x196100` sets
  `VfxBaseEffectParametersFlag` (`IsActive`, `IsHidden`).
- Corrected 2026-11 (dev.28 RE [static], caps VERIFY): map `+0x1bd8`, occupancy bits `+0x1be0`, **physical slot
  count** u64 `+0x1be8` = 4096, keys `+0x1c00` (16 B), u32 values `+0x1c18`, **count limit** u32 `+0x1c28` = 2048,
  current count `+0x1c2c`. Initial bucket = low GUID u32 & (slots-1), then linear probing. A value indexes the heap
  VFX table at `+0x1c38` (stride 0xc0, resource +0x10); base alias `+0x2118`, pending bitset `+0x20f8`.
  Neither map slot count nor table metadata `+0x1c40` is the enforcing count limit. See §4.3.1.
  The other identified `VfxResolve` caller is the system's 11 global VFX, from static table `0x1b1610`.
- FX entries, in a pool at `FxController+0x98`: type `+0`, parameters `+4` (72 B), transform or attachment `+0x50`, second one `+0xc8`, GUID
  `+0x160`, VFX instance `+0x170`, sound `+0x174`, end time `+0x180` with flag `+0x188`, finish time `+0x190` with flag `+0x198`.
- An attachment is {u32 entity, u8 `AttachmentSlot`, `keen::ecs::Offset` at +8, u8 follow at +0x30}, 52 B. An unresolved one waits.
- **A start that gets no instance retries every frame for ever**, and an end time doesn't stop it (`0x2a28c0`). An entry with an empty GUID
  finishes at once (`0x2a1b50`). A guard that only returned handle 0 would leave unknown GUIDs holding pool slots, which sounds share.
- The start copies "has an end time" into the instance as flag `+0x68` bit 0. Beyond `cullingDistanceMax` such an instance is destroyed
  rather than parked (`0x1ad320`).
- Handles are `slot | generation << 16`. A stale handle is a no-op; an out-of-range one is fatal ("corrupted vfx instance
  handle").
- Nothing here takes a lock, and callers are client ECS programs and game code. The FxController's update runs on the client world's
  thread (§4.5).

### 4.2 Triggers **[refl] [data] [dis]**
| Trigger | Data | Program | Attachment |
|---|---|---|---|
| Entity with `VfxComponent` + `VfxComponentResource{vfx}` (or `VfxResourceDynamic`) | templates | `update_vfx` `0x31e480`, `update_vfx_volatile` `0x31ed90`, targeted `0x31e770` | `slot`, `attachmentOffset`, `attachedToEntity`, `attachToParent`; `ToggleModifier` |
| Sequence event `VfxNotifierEvent` (256 B) | `ActorSequenceResource`, `SequenceResource` | `handle_notifier_events` `0x30d1a0` | `slot`, `notifierOffset`, `attach`, `cancelFromActorSequence`, optional `vfxParameters`, tag filters |
| Spawn | `SpawnEntityEvent.vfxOnSpawn` + `overwriteVfxParameters` | actor programs | spawn transform |
| Notifier | `NotifierResource.defaultVfx` via `ecs::NotifyEvent{type Vfx, typeGuid, transform, slot, offset, attach, vfxParameters}` | `handle_notifier_events` | as the event |
| Buff | `BuffType.onCreate[]`, `whileApplied[]` {slot, offset, sfx, vfx, parameters} | client buff programs | yes |
| Item | `cursorVfx`, `addFxConfig.oneShotVfx`, enemy, material tables | various | |
| Ambient, scene | `AmbientVfxResource`, `SceneVfx` | `ambient_effects` `0x302e30`, scene | position |

**Impact programs do not play VFX.** They spawn templates (config `Template`), and those templates carry the VFX, like
`Explosion_Player_Spell_Fireball_1` (`Impact`, `LifeTime` 1 s, `VfxComponent`, `VfxComponentResource`,
`docs/re/abilities.md`). **[data]**

Bones: `AttachmentSlot` (36 values) goes through the animation graph's `slotBoneIndexMapping` (`docs/re/models.md` §4).
Emitting from a whole body uses `VfxJointCollectionResource` (`g_vfxJoints`).

### 4.3 Lifetime and limits **[dis]** (`VfxSystemCreate 0x198590`)
| Thing | Capacity | Vanilla use | On overflow |
|---|---|---|---|
| VFX resources | 0x800 = 2,048 (Kiln makes it 4,096 when mods need more, §4.3.3) | 1,575 (room 473); client 27410447: 1,611 (room 437) | **fatal** "too many vfx resources" |
| Meshes | 0x400 = 1,024 | 638; client 27410447: 655 (room 369) | **fatal** "too many vfx meshes" |
| Mesh memory | 0x1100000 = 17,825,792 B | 17,567,564 B, all loaded at init; client 27410447: 17,789,548 B (36,244 free, 19,860 after Kiln's 16 KB margin) | **fatal** "out of vfx mesh memory". The allocator (`0x1ae2f0`) takes `meshData.hash.size` at alignment 1 |
| Curves | 0x10 = 16, 0x2000 data | 8 | **fatal** |
| Sounds | 0x10 = 16 | 6 unique | **fatal** "too many vfx sounds" |
| Pipelines loaded at once | 0x800 = 2,048 | 2,921 unique modules | LRU: frees an idle VFX and retries (`0x1ac360`) |
| Instances | from config | | handle 0 (soft) |

**Mesh memory on client 27410447** (`enshrouded.exe` sha256 `189a2b13…`; found by the string "out of vfx mesh memory") **[dis] [data]**: `0x19a8a0`
still creates the mesh allocator with 0x1100000 B. `0x1b0330` passes `meshData.hash.size` (resource `+8`) with
alignment 1 to `0xfe9f30` → `0x8c3560`, an offset allocator: it rounds a request up only to choose a free bin, takes exactly the size
asked and puts the rest back, so the use is the plain sum. It allocates once per mesh resource: 655 resources name 653 distinct blobs,
and the two that repeat are counted twice (17,789,548; 17,738,700 distinct). Kiln holds this sum as `GameCounts::mesh_bytes`.

All VFX, meshes, curves and sounds are registered at init whether used or not. Refcounts free a VFX's GPU data when idle.
`killTimeInSeconds` is the upper limit between a stop and the instance going (§3.5, §4.5).

### 4.3.1 Resource-count storage (dev.28; client 26430625, `5d9ef2f1…`)

Source: dev.28 dossier chapter 17.1 and caps VERIFY (claim 1 corrected; former four-site expansion plan **refuted**).
Server 26430253 `f0d824be…` has zero VfxResource assets and no identified counterpart of this render registry [data]
[static]; no server patch-site mapping is asserted.

[static] VfxSystemCreate C `0x198590` allocates the GUID map, **heap** record table and separate pending-activation
bitset. This is not an inline array or an established 11-bit resource id. Records use u32 index/LRU links and u16
refcount `+0xc`; the examined callers store the index as a dword. Resource-file VfxResource size 216 B differs from
runtime slot size 192 B. [refl] [data]

| Operand instruction (C RVA) | Vanilla | Role |
|---|---|---|
| `0x199574` | `0x800` | map reserve request/count limit; reserve `0x196ab0` at `0x19957d` allocates twice the rounded slots |
| `0x19959c` | `0x60000` bytes | record-table allocator call `0x1995b1`; base stored to sys+0x1c38 at `0x1995b6` |
| `0x1995bd` | `0x800` | record initialization count, stride 0xc0 |
| `0x1995c2` | `0x800` | table capacity metadata sys+0x1c40, copied to +0x2120, not the enforcement test |
| **`0x1996ea`** | **`0x800` bits** | pending set resize `0x437b0` at `0x1996fa`, pointer sys+0x20f8 / bit count +0x2100 |

**Five**, not four, coordinated operands are needed for any boot expansion. The pending set is only 256 B at
vanilla. Resolve `0x1a0200` indexes it without a bounds check at `0x1a0311`; expanding the table/map alone permits
out-of-bounds read-modify-write at index>=2048, and pending iteration at `0x1b181c` never visits those indices.
This is a statically demonstrated heap-corruption path, not a safe capacity patch. No expansion/client boundary
run was done in this wave. The alias/lifetime audit is §4.3.2 (dev.29); no runtime growth or relocation is established.

Enforcement: find-slot `0x1a2500` compares current count with map+0x50 (=sys+0x1c28) at `0x1a258a`; grow `0x1ab9e0`
fails because the map allocator is null; find-slot returns physical slot count as sentinel. RegisterVfx `0x1981d0`
compares it at `0x198212` and reaches fatal `0x198348`. `void RegisterVfx(VfxSystem*,const Guid*)` requires a nonzero
GUID and initialized resources, on the owning engine path, not an arbitrary worker call. [static]

Resolve is **an acquire**, not a read-only lookup: increments refcount, sets pending bit and may activate
`0x1afb50`; pair with matching release. The table's constructor initializes alias sys+0x2118. A 32-direct-access /
19-pdata-body census excluded 13 alias readers and pending-bitset consumers: it is not whole-program completeness.
Soft LRU resource-data heap at sys+0x1c60 is a separate budget, as are the mesh, pipeline, sound and curve limits.

Scratch `caps/VfxCreateSystem`, `caps/VfxInitResources` (`0x1b0ed0`), `caps/VfxRegisterGuid`,
`caps/VfxTableAllocationSite`, `caps/VfxMapReserveSite` (`0x199563` anchor; operand `0x199574`), and
`caps/VfxPendingResizeSite` (`0x1996e2` anchor; operand `0x1996ea`) resolve uniquely on this client. These are
inspection/patch-site signatures, not callable APIs or proof an expansion is installed. See dossier chapter 17.1
for the complete safety gates rather than copying the superseded REPORT four-site summary.

### 4.3.2 Alias, bitset, index-width and lifetime audit (dev.29; client 26430625) **[static]**
A full linear sweep of `.text` (pdata bodies and gaps, 5.40 M instructions; no decode stop in the module
0x190000-0x1b4000), read as a file. Verdict: **the five operands of §4.3.1 are the complete set** for this build;
changed together before VfxSystemCreate runs they give a consistent 4,096-resource registry. Signatures:
`sigdb/symbols/client.d/vfx.json` (each site once; feature `caps.vfx.expansion_sites`).

| Storage | Indexed by | Sized by |
|---|---|---|
| GUID map sys+0x1bd8 (slots +0x1be8, keys +0x1c00, u32 values +0x1c18, count limit +0x1c28, count +0x1c2c) | GUID hash, value = resource index | operand `0x199574` (limit = request, slots = 2 x pow2) |
| record table sys+0x1c38, alias sys+0x2118 (set once at `0x19973a`) | u32 index x 0xc0 | operands `0x19959c` (bytes), `0x1995bd` (init loop) |
| table count sys+0x1c40 (sub-object sys+0x1c30 = {allocator, base, count}) | - | operand `0x1995c2`; read by the table release 0x19c3b0 (constructor `0x199589`, destructor `0x195142`) as its loop count; copied to +0x2120 (no reader) |
| pending-activation bits sys+0x20f8, count +0x2100 | u32 index, unchecked in Resolve `0x1a0311` (bts), evict `0x1ac6ed` / activate `0x1b0dbe` (btr) | operand `0x1996ea`; iterator `0x1b180d` bounded by +0x2100 |
| LRU head/tail/count sys+0x2128/+0x212c/+0x2130, record links +0/+4 | u32 index + 1 | - |

Every resource index is 32 bits (map values, instance+0x70, the 11 built-ins at sys+0x1c8, RegisterVfx's count,
VfxActivate 0x1afb50 and evict 0x1ac360 take u32); u16 values in the module are instance-handle indices and
refcounts. Index recovery from a record pointer (`(p - base) * 0x2aaaaaaaaaaaaaab >> 69`, 12 sites, alias - base)
needs base == alias, which the constructor guarantees. The other 2,048-sized objects of the constructor are not
resource-indexed: the pipeline cache (sys+0x1ab8 map, +0x1b10 free list, +0x1b40 0x800 x 64 B, +0x1b50 bits; keyed
by code hash; full = -1, evict and retry), the resource-data heap sys+0x1c60 (0x80000 B, 0x800 descriptors, one per
loaded effect: §11 gives it 4,096 with the larger table; errors 0x26/0x27, evict and retry, else the activation waits), the GPU block at sys+0x1a8 (byte sizes) and the scene's
per-frame list scene+0x6b8 (0x800 x 84 B, bounded append). VfxSystemCreate's only call path is 0x101ea0 <- 0x8520a0
(an entry of the application's virtual table at .rdata 0x1d68b38); the image has no TLS callback and its entry
point 0x2a05310 is in `.bind`. The constructor runs the VFX update 0x1b1610 at `0x199d5a`, so InitResources can
register everything inside it. Not shown statically: GPU shader indexing, and every runtime effect (activation at
indices 2,048 and 4,095, a second world, teardown with 4,096 records): guided checks 17-vfx-boot-order and
17-vfx-boundary.

### 4.3.3 The larger table on client 27410447 (`189a2b13…`) **[static]**
`VfxSystemCreate` is `0x19a8a0`. The same five values as §4.3.1, and no sixth:

| Order Kiln writes | Instruction (RVA) | Value at | Stock | For 4,096 |
|---|---|---|---|---|
| 1 record memory (192 B each) | `0x19b8ac` | `0x19b8ad` | `0x60000` | `0xc0000` |
| 2 pending bits | `0x19b9fa` | `0x19b9fc` | `0x800` | `0x1000` |
| 3 records initialised (loop) | `0x19b8cd` | `0x19b8ce` | `0x800` | `0x1000` |
| 4 record capacity | `0x19b8d2` | `0x19b8d9` | `0x800` | `0x1000` |
| 5 GUID map request | `0x19b884` | `0x19b886` | `0x800` | `0x1000` |

- Against 26430625: 274 of the 280 functions of the VFX module are identical once call targets are masked, the constructor among
  them; the others differ in moved field offsets, two enum values and the stack frame of the VFX tick.
- All of `.text` swept (4,627,208 instructions) for every access to the map, table, alias, pending bits and release list: the
  users are the same functions. The only reader outside the known list, `0x1b3ce0`, copies buffer handles from another structure.
- The index is 32 bits in every reader (instance `+0x70`: 13 functions checked one by one).
- None of the VFX GPU structures has an effect-definition field (from their field names; the shaders were not disassembled).

The order of writing keeps every partly written state safe: the record memory is never smaller than the loop that fills it or the
capacity that empties it, and the map's limit is raised last. Kiln writes before the game's entry point (the image has no
`.bind` section and is not protected there). It reads the table at `VfxInitResources`, state 0, where it wrote the values or they
are not the game's own; an ordinary start has no hook there
(`native/services/vfx/expand{,_runtime}.cpp`, [services/vfx.md](../kiln/services/vfx.md#the-larger-table-since-020-dev3329)).
**Not established:** any effect at index 2,048 or above in a running game (activation, a second world, teardown).

### 4.4 Activation **[dis]**
1. `VfxInitResources 0x1b0ed0`, state `+0x2138`: 0 → enumerate through `S+0x7d0` three lists (mesh, curve, VFX), register all;
   1 → wait for mesh and curve data; 2 → ready. **While the state is not 2, activation does nothing.**
2. `VfxActivate 0x1afb50`: per particle, `VfxRequestPipeline 0x1a0010(sys, &strippedCode, &name)`: map by content hash,
   refcounted, async. An empty `strippedCode` skips the entry; empty means size 0 with the three empty-hash constants. Size 0 with other words, or a size with all three
   words zero, is fatal ("invalid vfx pipeline code hash"). Failing requests evict and retry.
3. Resolve meshes, models, decals, images, sounds, curves; allocate and upload patched `gpuResourceData`.
4. Until all pipelines exist, nothing runs, so a first play starts late rather than hitching.

### 4.5 Measured in a running client **[rt]**
Client 26430625, hosting an offline world, kiln.vfx hooked on `VfxCreateInstance`, `FxStart` and `FxUpdate`. This says what the code does;
nothing here judges how an effect looks.

- **Thread.** `FxUpdate` ran on the thread the client and prediction worlds step on (the main thread); the hosted server world steps on its
  own. Its first update came about 4 s before the client world's first logged step, at game time 0.
- **One controller.** One `EcsFxController` for the whole session, so one per client world. `FxController+0x20` is the world pointer the
  game's entity lookups take: the local player (entity 1) resolved through it.
- **The registered set** reads as above: 1,575 entries, capacity 4,096, the occupancy bits add up to the count.
- **An unknown GUID, on the game's own paths:** through the FxController it is refused at the start, gets handle `0x4100017e` with instance 0, and
  the entry is gone at the next update. Straight into `RenderCreateVfx`, the detour on `VfxCreateInstance` returns 0. Neither aborts.
- **Calls that ran without a fault:** play at a transform, attached to entity 1 at slot `HandR`, `VfxSetParameter`, `FxStop`, a finish
  written into an entry, `FxLookup`. All from inside the FxController's update.
- **How long an entry lives.** Time from the play until the FxController dropped the entry, all with a kill time of 10 s:

| VFX | Stopped after | Dropped after |
|---|---|---|
| `b0b78a7d…` (a template's explosion) | 0.2 s | 5.6 s |
| | 1 s | 6.1 s |
| | 3 s | 6.1 s |
| | 10 s | 10.0 s, at the stop |
| `081baeeb…` (an impact explosion) | 0.1 s | 1.4 s |
| | 10 s | 10.0 s, at the stop |
| `0717d2bc…` (a zone) | 1.5 s | 3.6 s |
| `3217214c…` (a torch flame, a loop) | 1 s | 2.9 s |

So instances go on their own, well before the kill time, whether stopped early or not, and a stop doesn't end what's already alive at once. The
explosion's three early stops ended within 0.5 s of each other, and it was already gone at 10 s. **[dis]** `0x1ad320` destroys an instance whose
memory slot isn't marked in use that frame; marked means its chunk isn't stopped, or a value read through a pointer per chunk is still ahead
of the chunk's own (a fence or a readback, **[hyp]**). The entry itself is only released once its end time has passed and the instance is gone
(`0x2a28c0`). An entry with no end time isn't released until something stops it.

### 4.6 Moving a live instance **[static]** (0.2.0-dev.32.12; client 27063612 unless named)
`VfxSetTransform(scene, u32 instance, const WorldTransform* t)` (sigdb `vfx/SetTransform`, feature `vfx.move`; c25 `0x1a50b0`, c27a and
c27 `0x1a7460`). The reading and the pattern are Radiance 1.2.0's (Greeneye0, MIT), which calls it `FxMove` and moves its torch lights
with it; Kiln's sigdb entry is that pattern, checked to match once on all three client builds.

- **The function.** Handle 0 returns. The slot (`instance & 0xffff`) is checked against the instance count at `[scene+0x58]`; past it is the
  game's fatal "corrupted vfx instance handle" path, as for every instance call (4.1). The table at `[scene+0x50]`, 0xc0 bytes a slot: the
  generation at `+8` must equal the handle, else it returns (a stale handle is a no-op). The 0x38-byte transform at slot `+0x18` is compared
  with `t`; when it differs it is copied in and the slot's bit set in a dirty set reached from `scene+0x80` (a culling or bounds update, **[hyp]**).
- **Who calls it.** One reference, the render layer's wrapper `0xf87a0(render, instance, t)`: instance 0 returns, else
  `render+0xa0 -> +0x950` is the scene (the chain kiln.vfx reads as `render.holder` / `holder.scene`) and it jumps in. Its callers: the
  FxController's own `0x2a3fc0` / `0x2a4030` (fxc, fx handle, t: `FxLookup` the entry, then the instance's transform, or the sound's at `+0x174`;
  neither writes the entry's transform at `+0x50`), `FxUpdate` at `0x2a565b`, and two others (`0xfa441`, `0x125db9c`).
- **The FxController does not undo a move.** `FxUpdate` sets an entry's transform on its instance (`0x2a565b`) only when a flag byte of the
  entry has bits `0x8` and `0x10`, then clears `0x10`: once per change, not every frame. A moved instance played at a position stays where it was
  moved. Kiln moves only its own instances, read from a live entry of its own (`fx.vfx_handle`), so no handle it passes is out of range. An entry
  whose start is retried makes a new instance from the entry's transform (the old place): kiln.vfx moves a new instance of a moved entry again.
- **Attached entries** follow their entity through the attachment; Kiln does not move them (`Vfx.Move` answers `Attached`).
- **Not run in a client yet:** the calls above are read from the code (no game client in this wave).

## 5. Materials **[refl] [data] [dis]**
`RenderMaterialResource` = {`effectId`, `flags`, `data`, `dataTypeSignature`, `images`, `textureFeedbacks`, `debugName`}:

| `RenderEffectId` | Vanilla materials | Block |
|---|---|---|
| `Pbr` 1 | 3,403 | `PbrRfxRenderMaterial` (244 B, `0x1220f31f`) |
| `TerraformingCursor` 9 | 48 | `TerraformingCursorRfxRenderMaterial` (44 B) |
| `SkyTexture` 10 | 7 | `SkyTextureRfxRenderMaterial` (12 B) |
| `Billboard` 0, `PbrTerrain` 2, `PbrBuilding` 3, `PbrRoof` 4, `Gizmo` 5, `Grid` 6, `VfxGrid` 7, `Transparent` 8 | 0 as resources | Terrain and buildings use their own tables; `GridRfxRenderMaterial` 40 B exists |

- `images[]` = {`dataOffset`, `RenderStreamedTexture`}: inline streamed textures whose bindless handles are written into the
  block at `dataOffset`. Formats in use: BC7 (albedo), BC5 (normal), BC1, BC4, BC6H.
- `RenderMaterialFlag`: Tessellated, AlphaTested, DoubleSided, DisableShadows, CanDissolve, Translucent, Foliage, HashedAlpha.
  They and `RenderMeshDrawData2.pipelineBits` route a mesh to a pipeline: `Model_{Visibility,GBuffer,Shadow}[_Discard]
  [_DoubleSided][_HashedAlpha]_GpuCulling2_*`. **[data]**, routing detail **[hyp]**.
- `PbrRfxRenderMaterial`: two layers of albedo, normal, emissive, params, height maps with tint, plus blend map, overlay
  normal, translucency, dissolve glow, anisotropy, vertex-colour swizzles, and `flags` (dissolve, gradient map, AO, opacity,
  contact shadows, anisotropy, disable frost/snow/wetness, glitter, translucency).
- **A clone can change all of that**, including flags. It cannot change the code.

### 5.1 The loader **[dis]**
`MaterialAcquire 0xcf540` (from the model loader, `0xe105f`) finds or adds a GUID in a map, allocates a record of `0xb0` B, and `MaterialUpdate 0xd1490` walks it through states 0 to 3; 4 is failed.
- **The block type is checked.** The loader keeps one table per effect, set at render system create (`0x103678`): {Pbr `PbrRfxRenderMaterial`, **4,096**}, {Gizmo, Grid, VfxGrid, TerraformingCursor, SkyTexture, 128 each}. A material whose `dataTypeSignature` isn't its effect's, or an effect with no table (Billboard, PbrTerrain, PbrBuilding, PbrRoof, Transparent), goes to state 4.
- **Slots come from a free list.** No slot left: state 4. A model with a material in state 4 stays unloaded and doesn't draw; nothing is logged and nothing aborts. Materials hold slots while a model holds them, so 4,096 is what's alive at once, of 3,403 Pbr materials in the game.
- **A block is at most `0x800` B** (fatal), **a feedback list at most 8 images** (fatal, "SmallDynamicArray is out of elements").
- **A material can't bring a new texture late.** It looks each image up by `content.hash` (`0xb5580`) in the map the renderer filled at boot, and a texture that isn't there is fatal: "corrupted streamed texture parameters". So a material has to be there when the map is filled.
- State 1 waits for the mip tail of every image. Then the block is copied, the bindless handle of each image is written at its `dataOffset` and the handle of each feedback list at its own, and the block is uploaded to `g_rfxMaterials`. So every texture and feedback slot is 0 in the data, 13,207 of 13,207.

### 5.2 Textures **[dis] [data]**
`RenderInit 0xbe410` runs once at boot. It lists 8 resource types through `ResourcesByType` (`S+0x7d0`, the slot kiln.assets answers): `BuildingMaterialBlendingResource`, `CardClusterResource`, `RenderDecal`, `DetailScatterResource`, `GiVoxelBuildingMaterialResource`, `RenderMaterialResource`, `SimpleWorldMaterialResource`, `WorldMaterialBlending2Resource`. Every `RenderStreamedTexture` in them goes to `0xb2fb0`, deduplicated by `content.hash`.

| Limit | Value | Over it |
|---|---|---|
| Streamed textures | 16,384 slots (`0x1027d6`), slot 0 reserved. The game uses 13,930 distinct ones, so 2,453 are left | Fatal at boot: "too many streamed textures" |
| Mip ranges of one texture | 16 | Fatal |
| An empty `content.hash` | | Fatal: "invalid streamed texture parameters" |
| A format or size the driver refuses | | Fatal: "could not create texture" |
| Mip tail not served | | Fatal: "error loading streamed texture mip tail: %k" |
| Texture feedback lists alive | 4,095 | Handle 0: nothing logged, and the textures stay at their mip tail |

The rules of a texture in a material, all holding for 13,207 of 13,207 images: a full chain, largest first; `content` holds it all; one range per level with more than 4 KiB left, each to the end; the levels no range starts at are the tail, a second blob, the end of the chain, or the chain itself with no ranges; both blobs under their real `ContentHash`. `content.category` 1840640251, `bundleId` the material GUID's first field, `sortKey` the image's index. Tail category 1185060183, `bundleId` 0, `sortKey` its `hash2`. What reads `bundleId` wasn't followed. 9 images aren't a power of two, so the game takes those.

Image order in vanilla: emissive, albedo, normal, params, height, then the second layer, then tint masks, anisotropy, translucency. A feedback list names a layer's images, height and tint masks too, without anisotropy or translucency. Kiln's names the anisotropy map as well while there is room (eight): what isn't listed asks for no finer level.

Tint masks (`albedoTintShaderData[0].maskMaps`, 0x70, 0x74, 0x78) in the installed client **[data]**: 579 Pbr materials have some, 1,630 masks, all BC4 unorm. All 579 name every one of them in the first layer's feedback list, in image order, and `enableLayerBitMask` (0x6c) has bit *i* exactly where mask *i* has an image. The second layer's are never used. All three on 503 materials, two on 45, one on 31. 1,586 masks are as wide as the albedo, the others from 1/2 down to 1/128 of it. The longest feedback list has 8 images, the loader's limit (15 materials: emissive, four maps, three masks).

**Light under the skin [data] [spv].** Of 3,526 materials in KFC version 1326332, 158 list a `translucencyMap`
(image `dataOffset` +0xa4). All 158 list it last as BC4 UNORM (139), and none names it in `textureFeedbacks`.
Kiln uses the same slot and order for a combined mask and thickness map, with `translucencyStrength` (+0xa0)
set to 1/1024. The map uses 0 to 1/8 for the mask. Above 0.14 it carries thinness at full strength.
A BC4 block spanning both ranges needs care at a sharp edge. A palette from 0 to 255 would round 32
(full strength on a thick surface) to 36. The six-step mode can keep 0, 32 and 255 exact.

Bit 31 of the PBR flags (+0xf0) marks a material. The first float of `heightBlendingRange` (+0x8c) was always
1 and none of the 84 shaders with this block read it. Kiln stores five bits each of red, green, blue, strength
and log radius there, with fixed bits for a finite normal float and the sign bit for map presence.
[shaders.md](shaders.md) §6 follows it through the model and lighting shaders.

For `edits`, the boot scan only has the keys. At `when_resources_ready`, before the game lists textures,
kiln.vfx reads the bytes through `resource_read` once per key, before serving any of its own replacements of
that key (including standbys). As with resource copies, an existing override outside kiln.vfx can be the
source. Without a map it changes only the two words in a copy. Adding or replacing an
image also changes the two translucency fields and can move arrays. Kiln requires a byte-exact round trip of
the input before doing that. A missing or incompatible original leaves the edit out.

### 5.3 What the flags pick **[dis] [spv]**
`0xe1390` makes each mesh's `RenderMeshDrawData2.pipelineBits` from the **model's** `RenderModelMaterial`: `effectId | AlphaTested << 8 | DoubleSided << 9 | DisableShadows << 10 | HashedAlpha << 11`. `Culling2_Instanced` reads a table at `pipelineBits`, or'ing in 256 while the instance is dissolving, and takes 6 bits per pass: 0 means not drawn in that pass. So a model must carry the flags of its materials, as 14,339 of 14,339 do. The table's contents are C++ and weren't read: which pipeline a bit means is from the names, `Model_{Visibility,GBuffer,Shadow}[_Discard|_HashedAlpha][_DoubleSided]_GpuCulling2_*`.

`Foliage` is set on 93 % of Pbr materials, weapons and armour included, and no code found reads it. Over the data, `CanDissolve` is `EnableDissolve` and `HashedAlpha` is `EnableHashedAlpha`, without exception; `AlphaTested` comes with `SampleOpacity`, `FlipBackfaceNormals` with `DoubleSided`, `Translucent` with a `translucencyStrength` above 0.

### 5.4 What the shader reads **[spv]**
`fs_main` of `Model_GBuffer_GpuCulling2_Instanced`, for one layer:

| Field | Use |
|---|---|
| `albedoMap` | Read unconditionally. rgb is the colour. The alpha is what `Model_Visibility_Discard_*` tests: `a < 0.5` kills, fixed in the shader |
| `normalMap` | Read unconditionally. RG × 2 − 1, z rebuilt, against the vertex's tangent frame, with bitangent = w × N × T |
| `materialParamsMap` | Read unconditionally. R metallic, G perceptual roughness, B occlusion if `SampleAo`, A reflectance if `constantReflectance` < 0 |
| `emissiveMap` | Only if not 0. rgb × `intensity` × mix(1, scene exposure, `exposureCorrectionFactor`), × the instance's emissive factor |
| `texCoordScaling` | Multiplies UV 0. The sampler is `g_rfxSamplers[0]`, always wrap |
| Vertex colour | `multiplyAlbedoVertexColorChannelSwizzle` 0 multiplies albedo by linear vertex rgb; 255 is none |

For each bit *i* of `enableLayerBitMask`, mask *i* (R) weighs the instance's colour *i*, its bytes over 255 with no conversion: `T = sum((colour, 1) * mask)`, and where `T.w > 0` the linear albedo becomes `albedo * (saturate(1 - T.w) + T.rgb)`. A body part's colours are the skin, eyebrow and eye colour, armour's the dye's or the item's. A `MaterialBlock` writes the masks from `tintMask`.

What hair adds **[spv]**, in the shader's order. 23 Pbr materials have `EnableGradientMap` and 22 of those `EnableAnisotropicSpecular`: the hair and beards, and a few props of one cairn that are drawn with no gradient at all.

| Field | Use |
|---|---|
| `EnableGradientMap` (bit 2) | After the tint masks, the dissolve, the instance's tint and the vertex colour: if the instance has a gradient (its `+0x24`, a texture handle), `albedo = gradient.Sample(float2(albedo.r, 0.5)).rgb`, the whole colour. With handle 0 the albedo stays. So the place is the red in linear light, and a tint or a mask before it only moves the place |
| `EnableAnisotropicSpecular` (bit 6) | `d = anisotropyMap × 2 − 1`, `direction = normalize(T·d.x + B·d.y + N·d.z)`, `strength = anisotropyStrength (+0x54) × anisotropyMap.a`. With map handle 0 the strength is 0, so a constant map is needed for a plain one. Direction (octahedral, 8 bits) and strength (8 bits) go to the target that otherwise holds the emissive colour: such a surface has no glow and no dissolve rim |
| `MultiplyAlphaByVertexAlpha` (bit 8) | In the `_Discard` and `_HashedAlpha` visibility shaders: alpha × the vertex colour's alpha, before the cut |
| `heightMap` (+0x34, R) | With one layer only for the film of rain: it collects by `1 − height²`. No map counts as 1 |

`DeferredLighting` takes the direction as the strand: `T = cross(direction, N)`, `at = max(α(1 + s), 0.04)` along T, `ab = max(α(1 − s), 0.04)` along the direction. The highlight is wide across the strands and narrow along them. glTF's `anisotropyTexture` holds the wide direction, a quarter turn from the game's, and scales it another way (`at = mix(α, 1, s²)`): the cook turns the direction and hands the strength on as it is. The game's maps are close to (0, 1, 0) in tangent space, strands along V, BC1 or BC7, with alpha 1; strengths on hair 0.29 to 1, on furs 0.05 to 0.5 **[data]**. Only the light of the sun and of lamps uses it, not reflections of the surroundings.

The gradient of the instance is there by slot (hair 1, beard 3, `docs/re/character-editor-body.md` 2.1), whatever the material is.

There is **no tint in the block**: `albedoTintShaderData` masks tint with colours from the instance (player dyes), and a material has no constant colour, roughness or metallic. All of that comes from textures. So a block's plain values are built into constant 16 × 16 textures, as the game's own constant maps are.

Checked on real GPUs, headless, with the game's own `fs_main` behind a small vertex shader (`tools/vfxcook/tests/material_gpu.py`): Kiln's block and BC7, BC5 and BC1 textures give the expected albedo, roughness, metallic, reflectance, occlusion, normal and emissive in the G-buffer, on an RTX 3080 Ti and an AMD iGPU. **[gpu]** The gradient with and without a texture on the instance, a tint mask before it, the direction and strength of the shine, back faces without a flip and vertex alpha: the same way, on the RTX 3080 Ti. **[gpu]**

### 5.5 Walls, floors and terrain
They are not `RenderMaterialResource`. See `docs/re/building.md` §1.4: each surface is a slot in `BuildingMaterialBlendingResource` or `WorldMaterialBlending2Resource`, with shaders of their own. They share `RenderStreamedTexture` and these limits, so what writes a material's textures fits them too, and their textures count against the same 16,384. A `MaterialBlock` doesn't reach them.

## 6. Shaders
### 6.1 GpcResource **[refl] [data]**
74 resources, GUIDs are UUIDv5 of the path (`renderer/renderer.gpc` = `40e6ba42-…`). Loaded by GUID through the resource
service (`GpcOpen 0xab97d0`, type `0x647628d6`), so kiln.assets can override one. **[dis]**

Contents: `vertexFormats`, `descriptorSetLayouts` (named bindings, stages, stride, static samplers), `pipelineLayouts`
(bindless flag, push constant type), `rasterPipelines`, `computePipelines`, `debugCode` (not shipped), `strippedCode` (one
blob). `*Offset` fields: where this GPC's own objects start after imported ones.

Totals: 217 raster, 648 compute, 1,485 SPIR-V modules, 28.66 MB. Largest: `renderer/renderer.gpc` (132 raster, 7.7 MB),
`renderer/gi/gi.gpc` (6 + 156, 7.5 MB).

A shader = `GpcShaderResource{variants[], entryPoint}`, a variant = `{mask, code, strippedCode}`, and `GpcShaderCode` =
`{Range32 range, XxHash64 checksum}`. `GpcVariantFlag`: `Debug`, `Float16`. So the only permutations at this level are debug
and float16 (23 compute, plus a few others): features are separate named pipelines instead (the 132 in `renderer.gpc`).

Modules: SPIR-V 1.5, generator spiregg. Capabilities across GPCs include `ShaderNonUniform`, `RuntimeDescriptorArray`,
`Float16`, `MeshShadingEXT`, `RayQueryKHR`. Extensions `SPV_KHR_float_controls`, `SPV_EXT_descriptor_indexing`,
`SPV_EXT_mesh_shader`, `SPV_KHR_ray_query`. **[spv]**

Lookup is by index: neither the pipeline `hash` values nor the `signatureHash` occur in the exe. **[data]** C++ knows each GPC
by generated index tables, so reordering breaks the game and replacing code does not. `signatureHash` is compared only
against what was loaded before ("[gpc] incompatible gpc signature", a reload path). **[dis]**

### 6.2 ContentHash and checksums **[data] [dis]**
`0xf9b750` = `{size, h[4:8], h[8:12], h[12:16]}` of `0xf99800` (AES-NI) / `0xf999c0` (software). Algorithm:
`tools/kfc/kfc/contenthash.py`.

| Check | Blobs | Result |
|---|---|---|
| VFX modules | 2,921 | 2,921 match |
| GPC code blobs | 57 | 57 match |
| Random other content (691 MB) | 1,495 | 1,495 match |
| Empty input | - | equals the game's empty-hash constants in `0x1a0010` |
| `keen::XxHash64` = XXH3-64 (Python `xxhash`, verification only) | 1,485 modules | 1,485 match |

`docs/re/models.md` says the algorithm "was not studied" and `docs/re/resources.md` that the game never re-hashes content.
That stays true for ordinary content, and not for shaders:

### 6.3 Pipeline streaming **[dis]**
`PipelineStreaming` (created `0xab2af0`; "[graphics] Created pipeline compilation task queue using group '%k' with %k worker
threads"; `Task-Shader00..06` in the log). Job `0xab1350`, helper `0xab39f0`, for each stage:
1. if the request's checksum is non-zero, XXH3-64 of the code must match;
2. if the range starts at 0 and covers the whole blob, `ContentHash` of the code must equal the blob's hash;
3. on failure: log "[pipeline_streaming] Checksum error in shader pipeline code! Please check your installation files for
   corruption!" and return error 9.

Consumers treat errors as fatal: "error streaming vfx pipeline: %k" and "error creating vfx compute pipeline" (`0x1af940`),
"Error compiling gpc pipeline %d/%d of gpc '%s'" (`0xabcd10`). Content arrives via the content reader, so kiln.assets' blob
path applies: the streamer's blob was read through the same `ContentSubmit` **[hyp, strong]**. VFX requests carry `bundleId`
1; what a bundle id changes for a mod blob is **[hyp]**. No SPIR-V validation happens in game code: bad code reaches the
driver.

**Consequence for Kiln:** a mod's SPIR-V must be registered under its real ContentHash. `assets.json` can do that today:
`{"kind":"blob","hash":"<size>-<h0>-<h1>-<h2>","file":…}` goes to `op_blob_override`, which takes any hash whose size
matches the file. The docs call it "override", and its use for a hash the game does not have is unexercised. A GPC override
must give each module a correct checksum, or 0 (which skips the check).

### 6.4 Pipeline creation details **[dis]**
For VFX (`0x1af940`): name = the particle's debug name, group size hard-coded `{32, 1, 1}`, layout the shared one, entry
`cs_main` (string referenced from the VFX block `0x195b40`; all modules use it). The async job calls `0xfd3fb0`, then the
result goes to `0x1029bd0` (a slot in a 0x58-byte pipeline table).

### 6.5 The frame's fixed layouts **[refl] [data] [log]**
Device: robustBufferAccess, robustImageAccess and nullDescriptor enabled; scalar block layout, descriptor indexing, BDA
available; "Vulkan breadcrumbs are disabled". Queues: graphics family 0, compute family 2, transfer family 1. Depth is
`D32_sfloat`, reverse-Z (`Greater`).

| Pass | Targets | Blend, depth | Pipelines (renderer.gpc) |
|---|---|---|---|
| Visibility | `R32_uint`, `R32G32_uint` | depth write, Greater | `Model_Visibility_*`, `Terrain_Visibility_*`… |
| G-buffer | `R8G8B8A8_srgb`, `A2B10G10R10_unorm`, `R8G8B8A8_uint`, `R32_uint`, `R16G16_snorm`, `R8_unorm` | no blend, depth Equal | `Model_GBuffer_*` (6 targets) |
| Shadows | none | | `Model_Shadow_*` |
| Transparent forward | `R16G16B16A16_sfloat`, 3 × `R8_unorm` | premultiplied (`One`, `InvSrcAlpha`), no depth write | `Transparent_Forward[_Merged][_NoFog]…` |
| Transparent OIT | the same + `R16_unorm` | `One, One`; revealage `Zero, InvSrcColor` | `…_Oit_{Unlit_Unshaded,Lit_Unshaded,Lit_Shaded}` (24) |
| Rfx transparent | as forward | no depth write, cull None | `GridRfx_Transparent_GpuCulling2_Instanced` |
| Sky | `R16G16B16A16_sfloat` | additive, depth Equal | `VfxSkyTexture_Forward` |

`Model_GBuffer_GpuCulling2_Instanced`: layout `PbrModelRfxGBufferPipelineLayout` = {`GlobalDescriptorSetLayout`,
`GBufferPassDescriptorSetLayout`, `PbrModelRfxDescriptorSetLayout`, bindless}. Materials reach the fragment shader as
`g_rfxMaterials` (stride 244, indexed by `materialDataIndex`). `vs_main` 48,504 B, `fs_main` 48,092 B. Scene constants:
`RenderGBufferConstants` (1,024 B, named).

`Transparent_Forward`: `TransparentPipelineLayout`, `g_instanceData` (stride 176), `g_constants` (2,320 B), plus lights, fog,
water and probes. `vs_main` 10,064 B, `fs_main` 23,264 B.

### 6.6 What selects a raster pipeline **[refl] [hyp]**
Model draws are GPU-driven: `culling_2.gpc` reads `RenderMeshDrawData2.pipelineBits` and writes per-pipeline indirect
batches; `VfxCullingPassConstants{normalPipelineShift, dissolvePipelineShift}` and
`VfxWriteCulledDrawCommandsPushConstants.pipelineCount` show the shape. Which C++ tables hold the pipeline order was not read.

### 6.7 Caches **[data] [log]**
- `…/AppData/Local/enshrouded/caches/vk_pipeline_cache.bin` (128 MB here). Header: `VKPC`, a u32, version 6, **1287369 (the
  svn build)**, then the Vulkan header with vendor `0x10de`, device `0x2208`. So a game update invalidates it.
- `0x113fe0`: if the cache is incomplete, "Preload all vfx pipeline once to fill the cache" → `0x1a9390` → `0x1aedb0` walks
  every VFX pipeline. Otherwise "Found complete and up to date pipeline cache - skipping vfx preload". The UI strings
  (`compilingShaders`, `shaderCompileProgress`, `shaderCompileCoreCountHint`) belong to this first-run step.
- A mod's module is not in that preload unless it is registered first (it walks the VFX list **[hyp]**). Otherwise it compiles
  on first use, in the background, and enters the same cache **[hyp]**.
- Steam's **"Processing Vulkan shaders"**: `steamapps/shadercache/1203620/fozpipelinesv6/` (`steam_pipeline_cache.foz`,
  `steamapprun_pipeline_cache.*`, `replay_cache.*`). Steam replays recorded pipelines ahead of launch. It is not game code and
  knows nothing of mods. Fossilize records what the game creates, so mod shaders likely land in the local `steamapprun_*` files
  **[hyp]**. Kiln never touches this folder (user rule: click Skip).

### 6.8 Post-processing **[data] [refl]**
All compute, no push constants. `renderer/post/post_processing.gpc`: Histogram, BilateralGrid (Fill, Blur XYZ), Bloom (Down,
Up, TransparentDownsample), Sharpness, FXAA, `Composite_PreUpscale`, `Composite_PostUpscale`. `composite_frame.gpc`:
`CompositeFrame` = {`g_constants` 48 B, `g_scene`, `g_ui`, `g_result`}, 6,672 B of SPIR-V, entry `cs_main_composite_frame`:
the last step, joining scene and UI. FSR3, DLSS and `depth_of_field` (8 raster) sit around them.

Data-only levers: `AmbientPostProcessingResource` and `CharacterScenePostProcessingResource` (saturation, tone, grading per
situation), the LUTs `colorGradingFogRegular/FogDangerous/LowHealth` (`RenderTextureResource`).

`PostProcessingCompositeConstants` (336 B) holds `colorFilter`, `vignetteColor`, `flashColor`, `toneMapping`.

## 7. The server and networking **[data] [dis]**
- The server's KFC has 0 `VfxResource`, `RenderMaterialResource`, `RenderDecal`, `GpcResource`, but 2,319 `NotifierResource`
  and 279 `VfxMeshResource`, and its templates still list `VfxComponent` + `VfxComponentResource`. The program table is shared,
  so program names prove nothing. It has no `[vfx]` strings.
- No "play VFX" message is known. Clients derive effects from replicated entities (created by template GUID, client's own
  copy), `NetworkActor` sequence ids (client plays its copy), buffs (`BuffNetworkData`), and client-side simulation. Whether
  ECS events such as `ecs::NotifyEvent` cross the network is **[hyp: no]** (`docs/re/audio.md` §5).

**A server-triggered VFX:**

| Client | What can show | How |
|---|---|---|
| Vanilla | Only game VFX | The server spawns a vanilla template carrying it, plays a vanilla sequence, applies a vanilla buff |
| Vanilla, sent a new GUID | Must never happen | Unknown template: "Could not lock template resource" (`docs/re/creatures.md`). Unknown VFX GUID: **abort** at `0x1a0200` |
| Kiln with the mod | Anything | The same data routes with the mod's own templates, sequences, buffs, or a Kiln channel |
| Kiln without the mod, `clients: "kiln"` synced definitions | **Danger**: a synced template naming a mod VFX aborts the client unless a guard is in place | A detour on `VfxCreateInstance` that ignores unregistered GUIDs |

## 8. Proof status
| Claim | Evidence |
|---|---|
| VFX resources read and written back byte-identical | `tools/kfc` decode + encode: `VfxResource` 1,575/1,575, `VfxMeshResource` 638/638, `VfxCurveResource` 8/8, `VfxJointCollectionResource` 30/30, `VfxSystemResource` 1/1, `GpcResource` 74/74, `RenderMaterialResource` 3,458/3,458, `RenderTextureResource` 304/304, `RenderDecal` 52/52, `NotifierResource` 2,319/2,319, `AmbientVfxCollectionResource`, `RenderResources`, `RenderSystemResource`, `VoxelMaterialVfxDataResource`, `WaterSurfaceEffectMaterialResource` 2/2, `AmbientPostProcessingResource`, `CharacterScenePostProcessingResource`, `FishingEffectResource`, `MaterialFeedback` 274/274, `MaterialFeedbackCollectionResource` |
| Shader container understood | Module ranges in every GPC extract to valid SPIR-V; checksums match (§6.2); `spirv-dis` output reads as compute/raster code |
| Particle ABI | All 2,921 modules fit `VfxUpdatePipelineLayout`. The instance layouts match reflection |
| A Kiln-compiled module has the same outer shape | A stub compiled locally with `glslc` (GLSL and HLSL) and `glslangValidator`: SPIR-V 1.5, `LocalSize 32 1 1`, `spirv-val --target-env vulkan1.2 --scalar-block-layout` passes, interface inside the layout, HLSL gives entry `cs_main` (GLSL gives `main`, a one-word rename). Not run on a GPU |
| Content hash | §6.2 |
| Kiln's built VFX have the game's shape | `tools/vfxcook/tests`: decoded and re-encoded byte-identical through `tools/kfc`; the rules in `tools/kfc/kfc/vfx.py` pass on 1,575 of 1,575 game VFX, 638 of 638 meshes, 145 of 145 textures, and on what `kiln-vfxcook` writes. Effects seen in a game since (0.2.0-dev.33.28), not every kind |
| VFX mesh format | Quad and triangle decode exactly; positions fit the stored bounding spheres |
| Kiln's materials have the game's shape | `tools/vfxcook/tests/test_material.py`: all 3,458 game materials read and rewrite byte-identical through the builder's own writer, the rules in `tools/kfc/kfc/material.py` hold for all of them and for what `kiln-vfxcook` writes. The game's G-buffer shader reads them on real GPUs (§5.4). Not seen in a game |
| **In the game** | The game's own VFX played through kiln.vfx, and its guards: §4.5. Kiln's modules and materials: nothing yet. Offscreen on real GPUs: §3.8, §5.4 |

Tests: `python3 -m unittest tools/kfc/tests/test_contenthash.py`.

## 9. Open questions
RE, offline:
- `TransparentInstanceData.flags` bit 8.
- Point lights and the fog: where `pointLightFactor` comes from (C++ or a settings value); whether the deferred, transparent and fog
  passes get one and the same light buffer (§3.3: inferred from names and strides); `PointLightData.flags` is answered: bit 0 shadowed,
  bit 1 spot, and the OIT and Lit transparent variants mask only `& 1` (§3.3).
- The parameter stream's format for the top modules (level H only).
- `pipelineBits` and the C++ pipeline tables.
- How `VfxResourceDynamic`, `ToggleModifier` and `VfxTargetedComponent` are driven.
- Whether IsActive clears when an instance is stopped, and how `upload_vfx_effect_parameters` fills `VfxBaseEffectParameters`.

In the running game:
- A kiln.assets blob under a Keen hash; `bundleId` on mod blobs; first-play latency; whether re-running the enumeration is safe.
- What the value behind `0x1ad320`'s per-chunk pointer is, which decides when an instance goes.

## 10. The effects' texture pool **[dis] [logs]**
Addresses are RVAs of client 27410447 (exe `189a2b13…`); the six builds from 26430625 on have the same shape
(`native/services/vfx/tests/texture_pool_sigdb_test.py`). 26404966 was not checked: no copy of its executable.

- The textures of every effect live in **one device memory allocation**, made with the effects' texture loader
  (constructor `0x18a0a0`, called from `VfxCreateSystem` at `0x19ab85`). Its settings: config `+0x20` pool bytes (u64),
  `+0x28` mip levels to leave out, `+0x2c` texture slots; `+0x00` is the device.
- The values come from the renderer's settings (`+0x58` pool, `+0x60` levels, `+0x50` slots), filled by a table picked by the
  card's graphics memory (`0xfb740`; table at `0x14057e0`): below 4,596 MiB **80 MiB with one level left out**, else
  **256 MiB** at full size. **512 slots** (written at `0x859b2a`). A larger card does not get a larger pool.
- The game's 1,611 effects name 147 textures: 256.4 MiB at full size, 64.1 at half. The pool is made for the game alone.
- No room: the loader logs `[graphics] Could not create texture '<name>'` (`0x18ca6d`; the offset allocator of the pool,
  loader `+0x30`, said no) and the record keeps its error (`+0x38` = 14) **as long as anyone holds it** (references `+0x34`;
  freed at `0x189c30`). A texture is only made when its record is new (acquire `0x18b020` -> create `0x18c6d0`), so room that
  appears later does not heal a record that is still held. Effects that are not playing keep their textures until the game
  evicts them.
- The pool charges a texture what the driver asks for its image (size and alignment), in pages of what it asks for a 128x128
  image, and reserves up to one alignment step more (`0x18c6d0`, `0x8c3560`). So a texture can take more than its levels.
- **The allocation itself (`0x18a535`) can fail**, and a second call is then safe:
  - `0xfff160` logs `[graphics] vkAllocateMemory of ... failed`, gives its record back and returns null. No device-lost state,
    no abort.
  - The constructor logs `failed to allocate texture loader device memory`, destroys the half-made loader (`0x18a7b0`) and
    returns null. Its loader is its own allocation, zero-filled (allocator flag 8), so the destructor meets only zeros and what
    was made: it frees the bindless range (deferred, by the game's own ring), the tables and the loader.
  - Its first argument is the allocator, not an object: every call builds a loader from nothing. The config is a local of the
    caller, written right before the call and not read after it; the constructor keeps no pointer to it.
  - `VfxInitResources` stores the null without a look, so a game without this loader has no effects or stops soon after.
  - The constructor and the destructor are instruction for instruction the same on the six builds (the test pins them).
- It is called once a start: `VfxInitResources` (`0x19a8a0`) from the renderer's init (`0x103600`).
- A second loader of the same kind exists (`0x104b8b`, fixed 128 MiB and 512 slots, not the effects'; whose it is was not
  traced). Its call and the effects' are the constructor's only two.
- The slots are a range of bindless descriptors (device `+0x8d0`, `+0x8c8` on 26430625; a free list of `{u32 offset, u32 count}`
  nodes, head `+0x50`, next `+0x8`, range `+0x10`). The loader's tables are all sized from the config's slot count. When no range
  is free the allocator (`0xfea160`) answers `{0, 0}` and the loader does not look: it would write over other textures'
  descriptors. Kiln leaves the slots alone.
- Graphics memory: `*(u64*)(device + 0x280 + 0x188)`, **the sizes of all device-local heaps added up** (`0xffe458`; `+0x180`: of
  all heaps). The whole card, not what is free; with integrated graphics it is main memory the card may use. The game does not
  start below 3,968 MiB of it.

kiln.vfx (`texture_pool.h`, `texture_pool_hook.cpp`) hooks the constructor once mods bring effect textures, and only for the
effects' call puts a pool size into the config that holds the mods' textures too; the game's own value is back in it right after
the call. When the game cannot allocate that pool, the call is made once more with the game's own. Nothing of this was seen in a
running game yet.

## 11. The effects' data store **[dis]**
Every loaded effect's `gpuResourceData` (§2.3; the bytes are at VfxResource `+0x30`) takes one block of **one buffer of 0x80000
bytes (512 KiB)**, handed out by an offset allocator of 0x800 blocks. `VfxCreateSystem` makes both once a process, after the
texture loader (§10):

```
desc.size = 0x80000                                   ; a local {u64 size; u32 usage; u8 ...}
buffer    = GpuBufferCreate(device, &desc)            ; null when the device refuses
view      = the whole buffer
OffsetAllocatorInit(sys+0x1c60, host, 0x80000, 0x800) ; size, blocks
```

`GpuBufferCreate` has 7 callers and `OffsetAllocatorInit` 26, so a hook answers only for this function's two return addresses.
The allocator sizes its own lists from the `blocks` argument (`(blocks + 2)` nodes of 24 B, as many free indices and bits, from
the host allocator; node indices are 32 bits), and allocate answers no space when no node is left: the number is the most
effects that can be loaded at once, the free runs between them counted.

| Build | GpuBufferCreate | its return | OffsetAllocatorInit | its return | Activate's block code |
|---|---|---|---|---|---|
| 26430625 | `0xfd34c0` | `0x19969b` | `0x8be1d0` | `0x1996e2` | `0x1b0010` |
| 27054636 | `0xff6000` | `0x19ba4b` | `0x8c45d0` | `0x19ba92` | `0x1b22f0` |
| 27063612 | `0xff6ae0` | `0x19ba4b` | `0x8c4540` | `0x19ba92` | `0x1b22f0` |
| 27093864 | `0xff7370` | `0x19b95b` | `0x8c4640` | `0x19b9a2` | `0x1b2200` |
| 27234833 | `0xff76a0` | `0x19b9ab` | `0x8c4a30` | `0x19b9f2` | `0x1b2250` |
| 27410447 | `0xff7770` | `0x19b9ab` | `0x8c4ac0` | `0x19b9f2` | `0x1b2250` |

Fields, the same on the six builds:

| Where | What |
|---|---|
| sys `+0x1c60` (`vfx/sys.data_store`) | the allocator: `+0x08` u32 size, `+0x10` u32 free bytes, `+0x14` u32 used bytes, `+0x18` u32 effects in it, `+0x1c` u32 most effects so far |
| sys `+0x2130` (`vfx/sys.idle_count`) | u32: loaded effects nobody uses, which the game throws out when it needs room |
| sys `+0x20f8` (`caps/vfx.pending`) | pointer to one bit per index of the VFX table (2,048, or 4,096 in the larger table; the count at `+0x2100`, `caps/vfx.pending_count`): wanted, not loaded yet |
| VfxResource `+0x30` | u32: the bytes this effect takes in the store |
| VFX table record `+0x58` | u32: the block the effect has in the store, 0: none yet (Activate tries for it every frame while the effect is pending) |

- **Full store.** Activate (`0x1b1d90` on 27410447) throws out the effect unused longest, one after another, until the new one
  fits. An effect in use, and one somebody holds a reference on, is never thrown out. When nothing is left to throw out, the
  effect stays not ready: it is tried again every frame, **without any log line**, and a play that ends before there is room
  never shows. A reference taken with Resolve and never given back (Kiln's preload) keeps its block for the session.
- **A bigger store is safe by reading.** 0x80000 stands in the effect code at the two places above only. The buffer's view takes
  the whole buffer, the draw binding takes its size from the view, the destructor (`0x19f130`) uses no size, offsets per layer
  are full u32 byte offsets, and the shader reads `g_resourceDataBuffer.Load(offset)`.
- The game's 1,611 effects have 5,743,972 bytes of data together (median 3,060, largest 24,324), so the store holds about 147 of
  them at a time.

kiln.vfx (`data_store.h`, `data_store_hook.cpp`) hooks both functions once mods bring effects, the allocator's first, and only
for these two calls: the buffer and then the allocator get 512 KiB + the mods' bytes + 64 KiB (steps of 64 KiB, at most 4 MiB).
The allocator takes its size from the grown buffer only, made right before it on the same thread, so it is never larger than the buffer. Where the
VFX table is the larger one (§4.3.3), the grown store's allocator also gets 4,096 blocks for 2,048: Kiln can then hold 2,485 mod
effects, and with the game's number few or none would be left for any other effect. The number is read from the constructor's five
values, so it also follows a table another loader made (at most 4,096); in every other start it is the game's. When the device refuses, the
buffer is made once more at the game's size. Kiln holds effects only up to the added part (at most 128 KiB when the store is not
grown). `native/services/vfx/tests/data_store_sigdb_test.py` pins the site and the allocator's code on the six builds. Nothing of
this was seen in a running game yet.

## 12. What starting an effect takes **[dis]**
**At most 64 entries in one effect.** The start of an instance (client 26430625 `0x1a9520`, client 27410447 `0x1aba50`) collects the effect's entries in two arrays on
its stack with room for 0x40 each and no allocator. The 65th entry goes to their growth code (`0x1590f0` → `0x15da50`), which ends the game: "No
allocator set in BaseDynamicArray". Kiln refuses such a block.

**An instance that never fits the state buffer** (§3.5, Allocation) is tried again each frame, and each try takes the memory of effects farther from the camera
(`0x1ad320`), so one oversized effect makes others vanish. Kiln refuses an effect whose entries together need more than 64 MiB. Not known: the
size of the upload chunk the first free list goes through (`0x1b2040` to `0x1b205c` handles a chunk that is too small as null), so a count between the game's own largest (20,000)
and the limit is not known to work.

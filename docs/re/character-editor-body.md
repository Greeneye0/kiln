# Character editor, body: tints, scale and the retarget selection

Client Steam build 27410447 (`enshrouded.exe`, sha256 189a2b13...), dedicated server 27410843 (`enshrouded_server.exe`,
8fbc801b...). RVAs are given as C (client) / S (server) on those builds unless another build is named. Static evidence only:
the exe bytes read with `tools/sigport` (peimg, sigdb_check's resolver), capstone 5, the `.pdata` unwind table, the program
descriptors and the reflected layouts in `sigdb/types/`, plus read-only `kfc` decodes of the game's resources (the player
template `1_Player`, animation graph `21319e83-...`, the three `RetargetDataResource`s, `CharacterPresetCollection`). Nothing
was run, and no lab was started (section 4.7 says why).

This is lane "body" (R3, R4, R5) of the character editor's phase 0 (`out/character-editor-proposal/PROPOSAL.md` sections 3.2,
3.3 and 3.7). Lane "creator" (R1, R2, R6) writes `character-editor-creator.md`.

- Kiln's definitions: `sigdb/symbols/server.d/character-body.json` (both exes),
  `sigdb/symbols/client.d/character-body-render.json` (client only),
  `sigdb/symbols/server.d/body-physics.json` (both exes, phase 1B part 2) and
  `sigdb/symbols/client.d/body-camera.json` (client only, phase 1B part 2) and
  `sigdb/symbols/client.d/body-attach.json` (client only, held items under unequal axes, 3.8).
- Checks: `native/services/characters/tests/character_body_sigdb_test.py` (run by `characters`'s `tests/run.sh`),
  `native/services/visuals/tests/body_physics_sigdb_test.py` (all 11 measured exes) and
  `native/services/visuals/tests/body_attach_sigdb_test.py` (all 6 measured clients).

Evidence marks, per claim:
- **known**: already written down in a Kiln doc, cited.
- **read**: read in the bytes or the data here, with the RVA and the build.
- **tested**: seen in a lab or a game. No claim here is tested; the owner's real-client checks are in section 6.

## 1. Answers

| Question | Answer | Evidence |
|---|---|---|
| R3: body-slot colours | One set of three colours per character: skin, eyebrow and eye, looked up once per pass from `CharacterSetup +0x1c/+0x20/+0x24`. Body slots 0..14 get that set; other slots take the dye's or the item's colours. The three go to the slot's render instance as shader parameters 0, 1 and 2. There is no per-part body tint in the game. | read, C 0x38e520 |
| R3: `AppearancePrefix` | The preview's own copy of the same rule: setup ids with the preset's ids as fallback, the same lookup, records 0..14 get the colours at +0x48/+0x4c/+0x50. | read, C 0x1250770 |
| R3: hair gradient | Hair (slot 1) and beard (slot 3) bind one gradient texture each: `hairColorId` / `beardColorId` go through the gradient registry to a 32-bit texture handle, stored in the instance at +0x1a0. The three colours are bound as well; the gradient is the extra. | read, C 0x38eb4e; preview C 0x2472df |
| R4: collider record pointer | The collider record keeps the template's shape element at +0x68 and the scale at +0x74. The per-step update writes +0x68 back to the template element **every step**, so a pointer swap there does not hold. Shapes already follow the transform's uniform scale (`scale.x`), at creation and on every move. | read, S 0x61f2e0, 0x6c0980, 0x6c0ed0 |
| R4: the step's template slots | `rules/ResolveActorCollider`'s 5th argument is the row's template slot array: `[+0]` `Locomotion`, `[+8]` `MovementColliderConfig`. It is read every step and no transform scale is read in the step. | read, S 0x96910 (`[rbp+0x630]`); slot order known, `players.md` |
| R4: camera pivot source | The camera program reads no transform scale. Pivot, offset and distance come from the per-`CameraId` profile. | read, C 0x2b8ec0; the guess is confirmed |
| R4: `UiOffsets` readers | 14 programs read the entity's own `UiOffsets`, none writes it, none reads the template's. | read, both program catalogs |
| R4: hand `visualEntity` scale | On the client the slot matrices carry the holder's drawn scale, so held items and every slot attachment draw at the holder's scale, times the attached entity's own `ScaleComponent` when it has one. | read, C 0xfa29b0, 0x3202b0, 0x3254f0 |
| R4: the drawn model's scale | The GPU instance (`keen::RenderInstanceData`) carries one float scale: the largest axis of the `RenderTransform` scale (by magnitude when the axes differ). The slot matrices keep all three axes, so under unequal axes the body draws at its largest axis while held items sit at the per-axis hands. Kiln's drawn body shape is uniform since bug-body-scale-3319; a separate drawn width needs another path (3.1, 7). | read, C 0x118b60, 0x1175c0 (+0xc at 0x11790c), 0xf9d960; seen, requiredfield 33.19 |
| R4: held items under unequal axes | `speed/SlotToWorld`'s split keeps the slot's z row and builds y from z × x, so under a holder scale with unequal axes the item's y axis (the grip line, a sword's blade) turns away from the sheared hand's: up to 30° at (1.3, 0.75, 1.3), 4.6° at (1.3, 1.2, 1.3), none when the axes are equal. The grip point (the position) is exact. Armour, hair and other skinned parts follow the shear exactly. Kiln's `visuals.body_attach` replaces the split's orientation and scale for sheared slots (3.8). | read, C 0x3254f0, 0xfa4350, 0xfa45d0; host test |
| R4: scale under replication and prediction | Not settled statically. `CurrentTransform` replicates and carries the scale (known); the codec's scale handling and the local prediction's writes are not traced. Needs a real client. | open |
| R5: the retarget nodes | Three `RetargetSolver` nodes in the player graph's post-process chain, chosen by two bool inputs: "new proportions" and "female". Old proportions + male has **no** retarget (the raw pose). | read, graph `21319e83-...` |
| R5: what selects them | `locomotion_animation` sets both bools every step from `CharacterSetup` (`gender == Female`, `useNewProportions`), on the server and in the client's prediction. Nothing else writes those two inputs. | read, C 0x42cbc0 / S 0x1ca260 |
| R5: where clips are sampled | Inside the per-instance graph evaluator job (`speed/GraphEval`). The graph and its retarget profile are fixed at the instance's creation, from the template's `AnimationGraphResourceComponent2`. The sampler function itself is not isolated. | known (`action-speed.md`), creation read C 0x30ae10 |

## 2. R3: body-slot colours and the hair gradient

### 2.1 The world path: `render_equipment_models_ag2`'s worker **[read, C 27410447]**

The program's row loop C 0x38dd30 (begin 0x9ce8d0, next 0x9c94b0, a 0xC0-byte iterator) builds a parameter block on its
stack and calls the worker C 0x38e520 (`body/EquipmentWorker`) once per row. The block (`r15` in the worker):

| Offset | Content |
|---|---|
| +0x00 | the program context (the update's `rcx`); `world/CurrentEntityId` takes this to give the row's entity, as in `client_update_animation_graph_2` (C 0x30aea5) |
| +0x20 | `CharacterSetup*` (44 B, `sigdb/types`) |
| +0x58 | `RenderEquipment*`: 24 slots; per slot a 16-byte model key at +0x60 + 16·i, the instance handle at +4·i, the three colours at +0x1e0 + 12·i |
| +0x60 | the render instance set |
| +0x70 | `ColorGradientRegistry` |
| +0x90 | the colour preset registry |

What the worker does, in order:
1. `visuals/ResolveEquipmentVisuals` (C 0x388dc0, call at 0x38e619) picks each slot's model.
2. Three lookups through `body/ColorPresetLookup` C 0xeaf6d0 `(u32 colorPresetId, registry)` -> u32 colour:
   - skin `[cs+0x1c]`, return 0x38e665;
   - eyebrow `[cs+0x20]`, return 0x38e690;
   - eye `[cs+0x24]`, return 0x38e6b7.
   - With no `CharacterSetup` all three are 0xffffffff.
   The registry is an open-address map: count +0x8c, capacity +0x48, occupancy bits +0x40, keys +0x60, values +0x78.
3. The slot loop, 24 slots. At 0x38e838: slot index <= 14 (`body/slot.body_last`) with a `CharacterSetup` -> the three colours
   go to `RenderEquipment +0x1e0 + 12·i`, so **every body slot gets the same skin, eyebrow and eye colours**. Otherwise they
   come from the item visual's `+0x73c/+0x740/+0x744` (dye or item colours), or are zero with the colours flag clear.
4. With the colours flag set, the three colours go to the slot's instance as parameters 0, 1 and 2 through
   `body/InstanceColorThunk` C 0xf8340 (`mov rcx,[rcx+0xa0]; jmp`) -> `body/InstanceSetColor` C 0x113c00, which stores at
   instance `+0x1a4 + 4·index` and marks it dirty only on a change. Calls at 0x38ea16 (`r8d = 0`), 0x38ea29 (`r8b = 1`),
   0x38ea3e (`r8b = 2`). This runs on every pass of the worker, not only when the model changes.
5. The gradient, at 0x38eb4e: slot 1 (hair) reads `[cs+0x14]` (`hairColorId`), slot 3 (beard) `[cs+0x18]`
   (`beardColorId`). A non-zero id goes to `body/GradientLookup` C 0x2535c0 `(registry, id)` -> u32 texture handle (0 on a
   miss; return 0x38eb73), then `body/InstanceGradientThunk` C 0xf8400 -> `body/InstanceSetGradient` C 0x114140, which
   stores the handle at instance `+0x1a0` (call at 0x38eb7c). The gradient registry's map: count +0x6c, capacity +0x28,
   bits +0x20, keys +0x40.

The gradient registry is created by C 0x253330 and refilled by C 0x253f00 from each `CustomizationColorResource.colorGradient`
(a `RenderTextureResource`) **[read]**. The thunks read the instance set's `+0xa0` on 27054636 and later and `+0x98` on
26430625 (`body/render.instances`, captured per build).

Data **[read, kfc]**: `CharacterPresetCollection` holds 54 presets and 61 colour presets, 23 of them with a gradient (the hair
and beard colours).

What it means for the proposal:
- "Skin is one tint over the skin texture" is right in shape: the body's material takes three colours, and which channel each
  one drives is the shader's business (not read).
- A per-part tint (`BodyHead` ... `BodyFeet`) is not something the game does, but nothing stops it: the colours are written
  per slot (step 3), so a hook can give each body slot its own three colours.
- Hair needs a gradient texture for a free colour. Three colours alone change only what the hair shader takes from parameters
  0..2; the gradient handle at +0x1a0 is separate. An arbitrary hair colour means a Kiln-made gradient texture registered in
  the gradient registry (or returned by a hook on `GradientLookup`).
- What the hair shader does with the gradient, and what the albedo has to hold for it: `docs/re/vfx.md` 5.4.

### 2.2 The preview path **[read, C 27410447]**

- `preview/AppearancePrefix` C 0x1250770 (already Kiln's, `docs/re/building.md` 737-800, **known**): for each of skin,
  eyebrow and eye it takes the setup's id, or the preset's (`preset +0x1bc/+0x1c0/+0x1c4`) when the setup's is 0, then the same
  `ColorPresetLookup` (returns 0x1250a7b, 0x1250a89, 0x1250a98). Records 0..14 get the colours at +0x48/+0x4c/+0x50 and the
  colours flag.
- `preview/Update` C 0x2464a0 binds the gradient at 0x2472df (return 0x2472e4) with the registry at `[r14+0x18]`.

### 2.3 Hook points for phase 1A **[design, on read anchors]**

| Need | Where | Anchor |
|---|---|---|
| Whole-body skin, eyebrow or eye colour, world | AFTER `body/ColorPresetLookup`, filtered on the three world return addresses; the entity is `world/CurrentEntityId(*(void**)r15)` in the worker's frame | `body/ColorPresetLookup`, `@body/EquipmentWorker.colors` |
| Per-slot body tints | MID at the body-slot write (C 0x38e845, `rbx` = slot, `r12` = `RenderEquipment`, `r13` = 0x1e0 + 12·slot) | `@body/EquipmentWorker.body_slots` |
| Hair and beard colour | AFTER `body/GradientLookup` (return 0x38eb73): return a Kiln texture handle | `body/GradientLookup`, `@body/EquipmentWorker.gradient` |
| Creator and barber try-on | kiln.visuals' existing AppearancePrefix AFTER hook rewrites records +0x48..+0x50; the gradient in `preview/Update` (return 0x2472e4) | `@body/AppearancePrefix.colors`, `@body/PreviewUpdate.gradient` |

The lookups are shared code (other callers exist), so a hook keyed on the return address is the safe filter. A vanilla client
keeps drawing the game's colours (D1).

## 3. R4: scale

### 3.1 The drawn size **[read, C 27410447]**

`body/RenderTransformMatrix` C 0xfa29b0 builds the world matrix from `RenderTransform` and multiplies the rotation's three
rows by `scale +0x28`, `+0x2c` and `+0x30`. `update_animation_graph_slots_2` (C 0x3202b0) builds the 36 slot matrices from
that scaled matrix, so the slots (and everything hung on them) take all three axes.

**The drawn model takes ONE scale [read, C 27410447; seen, requiredfield 0.2.0-dev.33.19] (bug-body-scale-3319).** This
section said before that "all three axes count, so a non-uniform scale draws non-uniformly"; that is true of the slot
matrices only. The model itself:
- `render_equipment_models_ag2`'s worker (C 0x38e520) hands the row's `RenderTransform.transform` (its context +0x68) to
  the render scene's set-instance-transforms (C 0xf75e0 → C 0x10ea40 → C 0x118b60, the call at C 0x38e9d3; `move_model`
  calls it at C 0x3155db, the preview at C 0x2473a0 and C 0x2474b9). C 0x118b60 copies the whole 56-byte WorldTransform
  into the instance (+0x38..+0x6f) and marks it dirty (C 0xf9b50, flag 2).
- The GPU upload (the per-instance packer C 0x1175c0; copy C 0x117830..0x117851) fills the 128-byte
  `keen::RenderInstanceData` with the position (three int32, world position >> 15) at +0, **one float scale at +0xc**
  (C 0x11790c) and the orientation at +0x10 (C 0x11791b). Nothing else in the 128 bytes holds a scale (+0x20 colour and
  gradient, +0x30 and +0x40 from instance +0x88 and +0x84, the slot colours at +96..+104).
- That one scale is the largest axis when C 0xf9d960 calls the three uniform (|max − min| ≤ max(0.001 · max(|max|, |min|),
  0.001)), else the largest magnitude; the packer also writes it back over the three lanes of its copy (C 0x117869 ..
  0x117897).

The same paths on C 27234833 use the same upload sites, with the uniform test at 0xf9d890 and the 0.001 constant
at 0x140525c. Both clients call the slot worker at 0x3203a2 → 0x324b10. Its call at 0x324be0 goes to 0xfa29b0
on 27410447 and 0xfa28e0 on 27234833. Each scales the three rows separately.

So an uneven `RenderTransform` scale draws the body, its armour and hair at the **largest axis**, while the slots keep
the per-axis size: the held item sits at the hand of a body that is not drawn. Seen: requiredfield's `BodyShape` Height 0.8,
Width 1.048 on 33.19 drew the body unchanged (1.048, about 5 % larger) with the sword at a 0.8-high hand beside the knee;
`BodyShape.Uniform(0.8)` drew right. It also accounts for the 33.17 `World.SetTransformScale` reports in 3.8 better than
the tilt alone: at (1.3, 0.75, 1.3) the body draws at 1.3 and the hand slot at 0.75 ("down by the feet"); at (1.3, 1.2,
1.3) the body draws at 1.3 and the slot at 1.2 ("slightly low"). Kiln's `visuals.body_scale` therefore writes one scale on
all three axes since bug-body-scale-3319 (`body_scale_core.h` `drawn_scale`): the scale the game would draw the entity at,
times the shape's height; this path draws no `Width` (since 0.2.0-dev.33.34 the bones' sizes do, 3.9).

### 3.2 Colliders: they already follow the scale **[read, S 27410843, C 27410447]**

The proposal's guess (shapes come from the template, so they don't follow the scale) is **wrong**:
- The collider creation program (S 0x6bd3f0 / C 0xa23360) reads `CurrentTransform` (and the last transform) with the scale at
  `+0x28` (`@body/Collider.scale`) and calls the create function `body/ColliderCreate` S 0x61f2e0 / C 0x9864e0.
- Create stores the template's shape element at record `+0x68` and the scale at `+0x74` (`@body/ColliderCreate.record`), then
  builds the shape through S 0x6c0ed0 / C 0xa276b0.
- The builder takes the pose's fourth float (`scale.x`), keys its shape cache on `round(log(scale) · 20)` (S 0x6c1413,
  `logf` S 0xbb7ea0), and wraps the shape in the scaled-shape decorator (S 0x1fa20, call at S 0x6c1bf2) when the scale
  is not 1.
- The move program (S 0x6bde30) passes the entity's position and `scale.x` (transform `+0x28`) every step to the update
  `body/ColliderUpdate` S 0x6c0980 / C 0xa27160. The update hashes the 32-byte pose (FNV-1a) against record `+0x7c` and calls
  the same builder. That moves the bodies; it does not resize them: the builder rebuilds shapes only when the shape count
  or a template hash differs (part 2 below), so a scale change after creation keeps the size the shape was built at.
- The update also writes `+0x68` back to its template element argument whenever they differ (`@body/ColliderUpdate.template`,
  S 0x6c0a22). A Kiln pointer to a scaled copy there is undone the next step.

Only `scale.x` is used: colliders scale uniformly. A collider scale different from the drawn scale needs a hook on the pose
the move passes (or on the builder's scale), not data copies.

**Part 2 static proof (`body/ShapeBuilder`, S 0x6c0ed0 / C 0xa276b0) [read, all 11 builds]:**
- `body/ShapeBuilder(ColliderRecord* record, const ColliderPose* pose, const PoseHashOpt* hashOpt, ColliderWorld* world)`
  is called by both `ColliderCreate` (at S 0x61f440, 0x61f9b2) and `ColliderUpdate` (at S 0x6c0c6e, 0x6c0cb4 — including on
  stationary ticks when the pose hash matches `record + 0x7c`), and by the collider mirror (S 0x615570, sites 0x615ee1 and
  0x616072; C 0x97c770, sites 0x97d0e1 and 0x97d272; review of char-1b2-body).
- The collider mirror copies main-world colliders that a broadphase query finds into a second `ColliderWorld`. Its pose
  scale is the SOURCE record's `+0x74` (`movss xmm0, [r14+0x74]`, S 0x615e7c), not a transform. A record it makes gets bit
  2 of `record + 0x78` (S 0x61603d, the only writer of that bit; the record allocator S 0x61ff70 clears the byte and leaves
  `+0x74` unset), and it reuses a record only when that bit is set (S 0x615eb7). Four other walks over a world's records
  skip records with that bit (S 0x602b7a, 0x6368eb, 0x65ab92, 0x68f1cc). Nothing else in the collider code writes `+0x74`
  after `ColliderCreate`, and only the mirror and a collider query (S 0x611eab, which reports it as the collider's scale)
  read it. So `+0x74` is "the scale the Jolt shape was built at", and Kiln keeps it that way.
- A hook that multiplied every `ShapeBuilder` pose would scale a mirror record twice (factor squared: its pose already
  carries the source's Kiln-written `+0x74`), on a dedicated server where the hook has no world filter. Kiln reads the
  mirror bit (`@body/ColliderMirror.flags`: `body/collider.flags` `+0x78`, `body/collider.mirror_flag` 2, both mirror call
  sites, their calls checked to target `body/ShapeBuilder` on all 11 builds) and never multiplies a mirror record's
  pose; it only rebuilds a mirror record whose pose scale differs from its own `+0x74` (the source's scale changed).
- Inside `ShapeBuilder`, the rebuild flag `r12b` is set ONLY when `record->shape_count (+0x50) != template->shape_count`
  or `record->shapes[i].template_hash (+0x04 + 0x10*i) != template->shapes[i].hash` (S 0x6c0f09..0x6c0f56). It does **not**
  compare `record->scale (+0x74)` against `pose->scale (+0x0c)`. When `r12b == 0` and the pose hash differs, it only calls
  `SetPositionAndRotation` (S 0x6c11ad, 0x6c11ce); when `r12b == 0` and the pose hash matches, it exits at S 0x6c113b.
- When `r12b == 1`, `ShapeBuilder` takes the rebuild path (S 0x6c11f6) BEFORE the pose-hash early exit, destroys old bodies
  through `0x640e60` (which reads only `shape_count (+0x50)`, `BodyID (+0x00)` and `cache_key (+0x0c)`, never
  `template_hash (+0x04)`), creates Jolt `ScaledShape` (`0x1fa20`) from `pose->scale (+0x0c)`, and writes back the true
  `template_hash` (S 0x6c133f).
- Therefore, hooking `body/ShapeBuilder` BEFORE, replacing `pose` with a thread-local copy scaled at `+0x0c`, updating
  `record+0x74`, and XOR-flipping `record+0x04` whenever `shape_count > 0` and `record+0x74 != scaled` rebuilds Jolt shapes
  on both moving and stationary ticks without ever touching `CurrentTransform.scale` or triggering navmesh churn via
  `hashOpt`. The entity id lives at `record+0x54` (`body/collider.entity_id`, written in `ColliderCreate`).
- On hosted clients (`enshrouded.exe`), `KILN_WORLD_SERVER`'s `collider` / `move_colliders` (reading `CurrentTransform`)
  and `KILN_WORLD_CLIENT`'s `collider_client` (reading `RenderTransform`) both call `body/ShapeBuilder` with distinct
  `ColliderWorld*` (`r9`) instances; wrapping `KILN_WORLD_SERVER`'s two programs isolates the server `ColliderWorld*`.

This contradicts `docs/kiln/services/world.md` ("What it is not": colliders, attachments and `ScaleComponent` keep their
size). That page is not this lane's to edit; the report flags it.

### 3.3 Step height and width: the template slots **[read, S 27410843]**

`rules/ResolveActorCollider` (S 0x96910 / C 0x2861b0, Kiln's `rules.resolveActorCollider` seam, **known**
`game-functions.md`) loads its 5th argument (`[rbp+0x630]`) into `r12`: the row's template slot array. `[r12+8]` is
`MovementColliderConfig`, kept at `[rbp-0x28]` and read for `width` (+0), `height` (+4), `maxStepHeightVoxels` (+8),
`maxStepHeightProps` (+0x0c), `enableCollideAndSlide` (+0x11) and by the sweep query builders (`0x3b110` / `0x3b290`,
which subtract a `0.005f` margin from radius at S 0x3b198 and divide by `height` at S 0x98228). The step reads no
transform scale. The array belongs to the iterator, shared by every row of the template; callers reload stack arguments
before every call, and the `MovementColliderConfig*` is never stored past the call (S 0x980a4 only formats a slow-move
warning log). A BEFORE hook on `rules.resolveActorCollider` replaces `arg5` with a thread-local two-pointer array
`{Locomotion*, scaled MovementColliderConfig*}` (flooring `width >= 0.01f` and `height >= 0.02f`), never writing the
shared array or template. `MovementColliderConfig` is also read as `tpl` by 34 programs on both exes; other readers
outside `ResolveActorCollider` were not traced (open).

### 3.4 The camera **[read, C 27410447]**

`player_camera_control` (C 0x2b8ec0) reads no transform scale; the pivot, offset and distance come from the per-`CameraId`
profile. The proposal's guess is **confirmed**.

**Part 2 static proof (`body/CameraEvaluateProfile`, C 0xe97270) [read, all 6 client builds]:**
- Call chain: `player_camera_control` (C 0x2b8ec0, local player only) -> `camera_update` (C 0xee6320, call at 0x2ba7f5) ->
  profile blend stack (C 0xee1f50, call at 0xee6754) -> `body/CameraEvaluateProfile(cameraTable, cameraState, EvaluatedCameraProfile* outProfile, const void* evalCtx)`
  (C 0xe97270, only callers at 0xee2417 and 0xee2847).
- `EvaluatedCameraProfile` (0x50 bytes, written to `r8` / `outProfile`):
  - `+0x14`: FOV (float, untouched);
  - `+0x18..+0x2f`: world anchor / target (untouched);
  - `+0x30`: `pivot_y` (float, world-up pivot offset);
  - `+0x34..+0x38`: `local_xy` (float2, camera-local horizontal/vertical offset);
  - `+0x3c`: `local_z` (float, camera-local depth offset);
  - `+0x40`: `distance` (float, boom arm length; `0.0f` in first-person stays `0.0f`).
- `0xee1f50` computes a pure convex combination of evaluated profiles (`dst = prev + sum_i (eval_i - prev) * w_i`,
  `sum w_i = 1`), so scaling `outProfile` in an AFTER hook on `body/CameraEvaluateProfile` has zero frame-to-frame
  accumulation, runs before camera collision raycasts and before `kiln.camera` overrides, and unwinds cleanly when the
  factor returns to 1 or the hook disarms.

### 3.5 `UiOffsets` **[read, both catalogs]**

Readers (14, the entity's own copy, never the template's): `animal_ui`, `factory_station_info` (other), `fill_hardlock_ui`,
`fill_ui_healthbar`, `locomotion_animation` (other), `logic_entities_in_range`, `player_ui` (own and other), `ui_custom_name`,
`ui_custom_name_visibility`, `ui_dialog`, `ui_non_modal_hints` (other), `ui_npc_status`, `ui_possible_interactions`. No
program writes it, so each entity keeps what its template held at creation (as `SlopeConfig` does, **known** `players.md`).
Whether it is in the network set was not checked; since nothing writes it after spawn, a Kiln client can write its own copy
per entity.

### 3.6 Held items and slot attachments **[read, C 27410447]**

The proposal's guess (held weapons stay at scale 1) is **wrong on the client's draw path**:
- The slot matrices come from the scaled render matrix (3.1), so every slot already carries the holder's scale.
- The client slot attachment compute (C 0x3254f0) copies the slot's 3×4 matrix and, when the attached entity has a
  `ScaleComponent`, multiplies it in (C 0x325660). `speed/SlotToWorld` (C 0xfa4350) then splits the matrix into rotation and scale.
  So a held item draws at holder scale × its own scale. With `ignoreOrientation` set only the position is taken.
- The server's rigged slot carry forcing scale 1 (**known** `mounts.md`) is the server-side attachment, a different thing.

`ScaleHeldItems = true` is what the game does by itself; `false` needs a counter-scale (the item's own `ScaleComponent`, or a
hook on the compute). That holds for a uniform scale; with unequal axes the split tilts the item (3.8).

**Riders (`client_entity_attachment`, C 0x309200) [read, C 27410447]:**
- `client_entity_attachment` copies the parent entity's `RenderTransform` directly onto the child when the parent exists,
  and when the parent lookup fails (C 0x30927d -> `0x9b0220`) it skips writing `RenderTransform` altogether.
- An in-place AFTER multiply stage on `client_entity_attachment` is therefore **unsafe**: missing parents would compound
  scale every frame, and a scaled mount's parent `RenderTransform` already carries the mount's scale (double-scaling).
  Kiln's own wrap of `client_entity_attachment` (kiln-world, `client_attachment_slots.cpp`) scales nothing. By contrast, `render_transform_init` has the exact same
  `read: ["CurrentTransform"]`, `write: ["RenderTransform"]` contract as `render_transform` and is wrapped to avoid the
  1-frame spawn pop.

### 3.7 Replication and prediction: open; why no lab run

- `CurrentTransform` replicates with its own codec and the client holds it rounded (**known** `replication.md` line 331,
  `mounts.md`). The codec's descriptor table is filled at runtime; no static reference to its scale field was found.
- `1_Player` has `omitTransformReplication: false`, `predictEntity: true` and a `LerpTransform` that carries the scale
  **[read, kfc]**.
- Whether a remote client draws a player's scale, and whether the local player's prediction keeps it, needs a client that
  decodes the stream. A lab's fake players have no client world ("nothing received", `replication.md`), so the one allowed lab
  run could not answer it. It was not spent. The check is the existing guided client check `13-world.transform-scale` with the
  TransformScale sample (`/tscale <entity> x y z`) on a real client, by the owner.

### 3.8 Held items under unequal scale axes **[read, C 27410447; the same code on all 6 measured clients]**

The report (requiredfield, #mod-dev, 0.2.0-dev.33.17, `World.SetTransformScale` on a dedicated server): uniform 0.75 and 0.8
keep the held sword in the hand; X/Z 1.3 with Y 0.75 puts it "far lower than the hand, down by the feet"; X/Z 1.3 with Y 1.2
"slightly low, the fist just above the grip". A `BodyShape` with `Width != Height` took the same path in 33.18 and 33.19 (3.1).

**The held item's chain [read, C 27410447].** `Visuals_Sword_20` (template `2e43fa0d-77dd-4cd3-9ee7-9e20549b7815`, model
`9e39ca13-...`): slot `HandR` (8, skeleton bone 94), zero offset, `ignoreOrientation` false; a client entity with
`RenderTransform`, `SlotAttachment` and `ModelComponent`, drawn by `dynamic_render_model` from its `RenderTransform`.
1. `update_animation_graph_slots_2` (update C 0x3202b0, row worker C 0x324b10) builds E = `RenderTransformMatrix` of the
   holder's `RenderTransform` with its own position as origin: the quaternion's rows (C 0x449f0) times scale x, y, z, no
   translation. Each slot is the graph's model-space bone matrix L (uniform bone scale: the graph's slot builder C 0x92b3f0
   broadcasts each bone's scale.x) times E (C 0xea420, the full affine product), packed into
   `AnimationGraphSlotComponent.localSlots` (+0x20 + 0x30 × slot; origin +8 = the holder's position).
2. The slot attachment step C 0x3254f0 (`attach/SlotAttachmentCompute`; the updates of `slot_attachment` C 0x31c300 at
   0x31c454, `slot_attachment_init` and both ammunition programs call it) copies the slot's 3×4 to `[rsp+0x20]`, multiplies
   its nine rotation floats by the item's `ScaleComponent` when it has one (C 0x325660), and calls `speed/SlotToWorld` at
   C 0x3256a5 with the item's `RenderTransform` (r14).
3. `speed/SlotToWorld` C 0xfa4350: position = origin + translation (int64, 2^32 per metre: exact), then the split C 0xfa45d0
   (main path C 0xfa4bda): z = row 2 / |row 2|, y = normalise(z × row 0), x = normalise(y × z), orientation from (x, y, z),
   scale = (|row 0|, |row 1|, |row 2|) with the sign of dot(axis k, row k). Its closing 0.01 test checks only that the built
   basis is orthogonal; it never sees the shear. It fails only on a row of length ≤ 1e-20.
4. On success (C 0x32575b) the offset step C 0x96c870 runs: C 0x96d530 adds the attachment's local offset
   (`SlotAttachment` +0) turned by that orientation and its world offset (+0xc) as it is, neither scaled (also with a
   uniform scale); then the offset's rotation (+0x18) is composed into the orientation. The item is drawn with
   `RenderTransformMatrix` again.

**The body [read; corrected in bug-body-scale-3319].** The skinned palette is in model space (uploaded by
`update_animation_graph_pose_2`), and the body's render instances take the holder's whole `RenderTransform` (C 0x118b60).
This lane read that the instance is drawn with the full matrix, so that the hand's vertices sit at v × L × E like the
slot. **Wrong:** the GPU instance carries one scale, the largest axis (3.1). Under unequal axes the drawn hand is at
v × L × (m·R) with m the largest axis, not at the slot's v × L × E: the grip point the split returns is off the drawn hand,
by (s − m) per axis. The tilt below is real in the slot's math, but it is the smaller error.

**Where they disagree: the split.** With the holder's scale S = diag(sx, sy, sz) and the bone's unit axes a_k (rows of L),
the slot's rows are r_k = (a_k ⊙ s) × R. The sheared hand carries the item's axis k to r_k. The split keeps z on r2 but
builds y ∝ r2 × r0, and a cross product of two scaled vectors is det(S) S⁻¹ times the cross product: y ∝ (a1 ⊘ s) × R,
while the hand's own y is ∝ (a1 ⊙ s) × R. The item's y axis (the grip line; the sword's mesh runs along +y from y −0.2229 to
1.1761 with the grip at the origin) turns away from the hand's by the axis ratio squared. With X = Z > Y the blade swings
toward the vertical (down when the hand points it down); with Y > X = Z toward the horizontal. With equal axes a1 ⊘ s ∥
a1 ⊙ s: no error, which is why uniform 0.75 and 0.8 hold. The scale part (row lengths) also changes with the bone's angle,
so the item's length pulses as the hand turns. Neither the position, the bone matrices nor the hand IK differ (the
search for a second cause is below the measured cases).

Worst grip-axis tilt over six hand poses, three holder turns and two item scales (`tests/body_attach_test.cpp`, the chain
above rebuilt): (1.3, 0.75, 1.3) 30.0°; (1.4, 1, 1.4) 18.9°; (0.8, 1.2, 0.8) 22.6° (upward); (1.3, 1.2, 1.3) 4.6°;
uniform 1, 0.75, 0.8 and 1.3: 0.

The measured cases, assuming bone 94 at 0.95 m model height (an idle hand of a 1.8 m character; grip at 0.95 × Y in the
world) and the blade pointing forward 20° or 45° down; heights in metres above the holder's feet:

| Holder scale | Blade | Grip | Tip on the hand's line | Tip, game | Game tip off by |
|---|---|---|---|---|---|
| (1.3, 0.75, 1.3) | 20° down | 0.712 | 0.411 | −0.071 | 0.52 |
| (1.3, 0.75, 1.3) | 45° down | 0.712 | 0.089 | −0.369 | 0.65 |
| (1.3, 1.2, 1.3) | 20° down | 1.140 | 0.657 | 0.584 | 0.08 |
| (1.3, 1.2, 1.3) | 45° down | 1.140 | 0.142 | 0.059 | 0.12 |
| (0.75, 0.75, 0.75), (0.8, 0.8, 0.8) | both | 0.71, 0.76 | as the game | as the game | 0 |

That fits "down by the feet" (the blade into the floor) and "slightly low", and the drop growing as Y falls below X/Z. In
the game's own math the grip point stays on the hand bone; "the fist just above the grip" reads as the handle turned about
5° out of the fist's line. If a real client shows the item's origin itself below the hand, that is a second cause this read
did not find.

**A second cause for the grip point: searched, none found [read, C 27410447; review 0.2.0-dev.33.18, 2026-12-19].** Every
place that could move the item's origin off the drawn hand, checked in the bytes:
- The position: `SlotToWorld` writes origin + the slot's translation times 2^32 (C 0xfa446d, 0xfa4489, 0xfa4496) and
  nothing else; the split's orientation and scale never feed it.
- The slot matrix: the row worker C 0x324b10 multiplies the graph's slot matrix by E from C 0xfa29b0 (the quaternion's rows,
  C 0x449f0, times scale x, y, z: the same code and the same `RenderTransform` the body's instances take, 3.1). The graph's
  slot builder broadcasts each bone's scale.x (C 0x92b4c7 `shufps xmm8, xmm8, 0`), so L is a rotation times one scale and
  only E can shear. The server's slots (`server_update_animation_graph_slots_2`, C 0x34ec00) take the same C 0xfa29b0 with
  `CurrentTransform`, scale included.
- Hand IK: the retarget solvers' `applyLeft/RightHandIk` (4.1) move hand bones 44 and 74 to targets 95 and 65, bones of
  the same model-space pose, before anything is scaled. The slots (`update_animation_graph_slots_2`) and the skinned body
  (`update_animation_graph_pose_2`) both read that pose from `AnimationGraphComponent2`. The graph's only read of the
  holder's transform is `client_update_animation_graph_2`'s `RenderTransform` (with the optional feet-IK components), so
  whatever it changes in the pose moves the hand and the slot together.
- The offset step after the split (step 4 above): `Visuals_Sword_20`'s offset is identity, so nothing moves.
- `ignoreOrientation` (`SlotAttachment` +0x2a, tested at C 0x3255c7): the position only (origin + translation, C 0x3255cd
  to 0x32565b), then the offset (C 0x96d530); the item keeps its own orientation and scale. Exact under any scale, and
  Kiln's tap (on the other branch) never sees it.
- The quaternion: C 0x449f0 (quaternion to rows, what `RenderTransformMatrix` draws with) matches body_attach_core.h's
  `rows_from_quat` term for term, so the orientation Kiln writes is drawn as it was built.

So under unequal axes the game's own math keeps the grip point on bone 94. "The fist just above the grip" stays the turned
handle (and the item's per-axis scale) unless a real client shows the origin itself off the hand (section 7).

**Other attachments under unequal axes [read, C 27410447]:**

| What | Path | Under unequal axes |
|---|---|---|
| Armour, body parts, hair, beard, headgear | skinned `RenderEquipment` instances (worker C 0x38e520, instance transform C 0x118b60) | drawn at the largest axis, uniformly (3.1; this row said "follow the shear exactly" before bug-body-scale-3319) |
| Held weapons, shields (`ArmL`), torches and lights (`Visuals_Ring_Of_Light`), back and hip items | `slot_attachment` / `slot_attachment_init` → C 0x3254f0 → `SlotToWorld` | tilted by the split; Kiln fixes it (below) |
| Ammunition on the bow | `slot_attachment_ammunition(_init)` → C 0x3254f0 | the same; fixed |
| Riders and seats (`EntityAttachment`) | `client_entity_attachment` C 0x309200: the parent's whole `RenderTransform` (position, orientation, scale), then the offset rotated, not scaled (C 0x96c870) | the rider is drawn with the mount's unequal axes (the game's behaviour); its own held items then take the slot step above (fixed). The seat offset is never scaled, also with a uniform scale. |
| Other `SlotToWorld` users in the client world, on its slots (they carry the drawn scale): client colliders on a slot (`collider_client` C 0xa23ba7), the fishing line from the rod (`client_player_fishing` C 0x39fc50), a camera on a slot (`animated_camera` C 0x306c0d) | the game's split; Kiln's tap is only in C 0x3254f0 | tilted the same way for `World.SetTransformScale`. A body shape now scales uniformly. Not changed: the line takes only the position (exact); the camera keeps its z axis (the split's exact one). |
| Other `SlotToWorld` users on the server's slots (`server_update_animation_graph_slots_2` C 0x34ec00: `CurrentTransform` through C 0xfa29b0, scale included): slot colliders (`move_colliders` C 0xa24585), `server_slot_attachment` and its `_init` and `_moving_platform` twins (C 0x328440, the call at C 0x3287dc), spawns at a slot (`spawn_sub_entities` C 0x350083; `actor_spawn_entity` through C 0x224970 at C 0x224ae1), fishing (C 0x3a1935), target points (`update_selected_targets_transforms` and three other callers of C 0x3bf090, the call at C 0x3bf11d), `energy_waterwheel` (C 0x385e90 at C 0x38601e), the script native `GetSlotTransform` (C 0x3eb910 at C 0x3eba91) | the game's split, on whichever world runs them | tilted the same way for `World.SetTransformScale` only (a `BodyShape` never reaches the server). Not changed: gameplay, not drawing (section 7). |

**Kiln's fix (`visuals.body_attach`, `native/services/visuals/body_attach.cpp`) [design, on read anchors; host-tested].**
An observe tap with memory writes (`visuals.slotAttachment.slotWorld`, sigdb `attach/SlotWorldTap`) on the success branch
C 0x32575b: r14 is the WorldTransform `SlotToWorld` just wrote, `[rsp + attach/compute.matrix_local]` (0x20) the matrix it
split. When that matrix is a rotation times one scale (rows orthogonal and of equal length within 1e-4) nothing is written,
so every uniformly scaled slot stays byte for byte the game's. Otherwise the orientation becomes the matrix's y-first
orthonormal basis (y along row 1, the hand's sheared grip line; x in the plane of rows 0 and 1; z = x × y) with the game's
quaternion sign kept, and the scale the matrix's uniform part, the cube root of its determinant (the holder's mean scale
times the bone's and the item's own: the same whatever the bone's angle). The position stays the game's; the offset step
after the tap then turns the offset with the new orientation. Why these: the fingers close around the hand's y axis and a
held weapon's grip and blade run along it, so y-first keeps the grip line in the fist; a rigid item cannot follow a shear,
and a uniform scale keeps it rigid and steady; the polar rotation (the animator's unscaled angle) would leave half the
error. Mirrored, flat or non-finite matrices are left to the game. Host test: Kiln's grip axis is within 0.00002° of the
hand's in every case above; the blade is the item's own length times the mean scale (at (1.3, 0.75, 1.3) the sheared hand
would squash a blade pointing straight down to 0.75 of its length; the fixed one is 1.08 everywhere).

The tap is linked only while a holder in the client world is drawn with unequal axes: the client program
`kiln_visuals_body_attach_scan` (reads `AnimationGraphSlotComponent` and `RenderTransform`) iterates the holders every 20
client steps while unlinked (every 60 while linked) and nothing between; three clean scans in a row unlink it. Until the
first link in a run of the game no Kiln code runs in the attachment step. The first link patches C 0x32575b
(kiln.gate.functions, game threads stopped for the write); unlinking takes Kiln's subscriber off but leaves the patch, so
from then on each attachment passes the gate's stub, which finds no subscriber and returns (read:
`native/core/src/services/game_functions_core.cpp`, one install per tap, the `live_subs == 0` return).

### 3.9 Proportions and the drawn width, 0.2.0-dev.33.34 **[design; not yet seen in a real game]**

A model has one scale (3.1) but a joint has three, so the width and `BodyShape.Proportions` are drawn on joints:

- Managed (`Looks/BodyProportions.cs`) resolves the parts, the names and groups and `Width / Height` into one length and
  one thickness per joint of the player's 102, and hands the joints that aren't (1, 1) to `BoneSinks.Proportions`. A host
  does that for its own world; joined clients get the list on `kiln:body-proportions` (`Looks/ProportionSync.cs`).
- Native (`bone_layer`, capability `visuals.body_proportions`): a length moves the joints that follow, in the finished
  pose of the graph evaluator. A thickness can't go into the pose, where children inherit a joint's scale and a bent
  elbow would shear the hand: it is multiplied onto the finished matrices, joint by joint.
- In the pose a joint's place is multiplied by its parent's (length, thickness, thickness), so a thickness also moves the joints
  that follow out to the sides, without making them thicker. The head (joints 18 to 38 under joint 17) is one block by joint 17's
  two factors: a single face joint's length is not read. On the matrices the thickness goes across the bone, for the head and
  the two shoulders (39, 69) on all three axes (`body_proportions_core.h`).
- A length on a joint that none follows (5, 9, the finger ends, the helpers from 95 up) moves nothing; managed logs the name once.
- Colliders, step height and camera are untouched by it (3.2 to 3.4 go by `BodyShape`'s factors).

### 3.10 Feet on the ground **[read, C 27410447; measured offline; not yet seen in a real game]**

A character's ground reaches the foot solver in two steps:

- `client_biped_feet_ik_raycast` (C 0x308470 → 0x38ee60) sends a ray down from each foot, placed in the world with the
  instance's transform (`+0x3d8`, a copy of `RenderTransform` with its scale). It stores the hits and normals in world space in the
  instance's biped ray results (`+0xf58`): the collider's normal at +0x68, the left and right foot's at +0x90 and +0xb8.
  `client_generic_feet_ik_raycast` (C 0x3095c0 → 0x38f220) does the same for creatures (`+0xf60`), with a list of feet at +0x98
  (0x1c bytes each, the normal at +0xc).
- The solver nodes (biped C 0x92df80, creature C 0x930140) begin with `anim/FeetPlanes` (C 0x91bff0) and its twin
  `anim/PawPlanes` (C 0x91c230). They bring normals and places into the character's space with the inverse of the drawn
  matrix, **scale and all**, and keep each as a plane (n, d).

At a drawn scale s a normal therefore comes out 1/s long, and nothing makes it one long again at that point; d comes out as
h/s² where the character's own measure is h/s. What follows takes n for a unit vector:

- **Level ground** (C 0x92e59f): with both feet near their rest height the biped solver fades out between n.y = 1 and
  n.y = cos(`flatGroundMaxAngle`), 10 degrees for the player. From s = 1/cos 10° = 1.0154 on it is never level: the solver stays in
  and lifts the feet. Below 1 the ground counts as level too easily, on slopes as well.
- **Valid planes**: n.y must be over cos(`angleValidityThreshold`), 45 degrees. From s = 1.414 on no ground is valid.
- **Heights** are off by the factor 1/s.

Measured by calling these functions of the client's program outside the game (nothing started): a player standing on level ground,
the feet against their place at size 1, in centimetres as drawn.

| Drawn at | 0.95 and less | 1.05 | 1.06 | 1.25 | 1.48 |
|---|---|---|---|---|---|
| old proportions | 0 | 1.5 | 1.5 | 1.8 | 2.1 |
| new proportions | 0 | 4.7 | 4.8 | 5.6 | 6.7 |

Kiln (`body_feet_core.h`, capability `visuals.body_feet`) links both functions and hands them the normals times the shape's height,
then puts the game's values back. The planes come out as at the game's own size, d in the character's measure. With it the whole pose
stays within 0.06 cm of the one at size 1, for heights from 0.5 to 2 on level ground, slopes up to 50 degrees and a 12 cm
step. Only Kiln's own factor is taken out: a creature the game itself scales keeps what the game does there, and so does an
entity scaled with `World.SetTransformScale`.

An instance knows its entity (`+0xfb0`) and which kind of update it gets (`+0xfc4`). `client_update_animation_graph_2` asks for kind 1,
the server world's program (C 0x34e650) for 0 or 3. A game that hosts has both instances of one character with the same
entity id, so the link goes by the kind too: the server's pose has the game's size and stays the game's.

| Build | `FeetPlanes` | `FeetSides` | `PawPlanes` | `PawFeet` |
|---|---|---|---|---|
| C 27410447 | 0x91bff0 | 0x91c470 | 0x91c230 | 0x91c940 |
| C 27234833 | 0x91bf20 | 0x91c3a0 | 0x91c160 | 0x91c870 |
| C 27093864 | 0x91bb30 | 0x91bfb0 | 0x91bd70 | 0x91c480 |
| C 27063612 | 0x91ba30 | 0x91beb0 | 0x91bc70 | 0x91c380 |
| C 27054636 | 0x91bac0 | 0x91bf40 | 0x91bd00 | 0x91c410 |
| C 26430625 | 0x915490 | 0x915910 | 0x9156d0 | 0x915de0 |
| C 26404966 | 0x9153b0 | 0x915830 | 0x9155f0 | 0x915d00 |

All offsets are the same on all seven (`native/services/visuals/tests/body_feet_sigdb_test.py`).

## 4. R5: the retarget nodes and what selects them

### 4.1 The graph **[read, kfc: `21319e83-5087-4fff-8795-22997843649e`, 2944 nodes, skeleton `87b29df6...`]**

```
PoseResult 0x5f555671
  <- BipedFeetIK 0xec49cba7
    <- SelectPoseByBool [new proportions 0xcbfe8470], blend 0.3 s
         true:  SelectPoseByBool [female 0xd62f6dd5]
                  true:  RetargetSolver -> RetargetData e2c3117b  (new, female)
                  false: RetargetSolver -> RetargetData 76987d05  (new, male)
         false: SelectPoseByBool [female]
                  true:  RetargetSolver -> RetargetData d0c829ba  (old, female)
                  false: UseCachedPose "MaleInputPose"            (old, male: no retarget)
  "MaleInputPose" = SaveCachedPose <- PostProcessInput
```

- Input hashes are FNV-1a 32 of the input's GUID. Hand IK on the solvers (`applyLeft/RightHandIk`) is
  `IdParameterEqualsConstant` on the weapon-set input 0x6287fe46 (== 0xb9dc0386 or 0x5d873232); hand bones 44 and 74,
  targets 95 and 65.
- The retarget data: e2c3117b 19 entries, `verticalOffset` 0.04; 76987d05 17 entries, 0.04; d0c829ba 16 entries, 0.0. Scale
  0.915-1.084, elongation 0.90-1.03. The male skeleton (102 joints) is the base pose every solver starts from.
- `hasGenderMapping` is true: the graph's `SampleAnimationClip` nodes carry male and female clip alternatives.

### 4.2 The selector **[read, C 27410447 / S 27410843; every measured build via sigdb]**

`locomotion_animation` (C 0x43d250 / S 0x1da950) calls `body/GraphGenderInputs` (C 0x42cbc0 / S 0x1ca260, byte-identical,
called at C 0x4422c6 / S 0x1df9c6) every step:
- `female = (gender == 0)`: `keen::Gender` Female = 0, Male = 1; the `CharacterSetup` comes from the context `+0x30`;
- `new proportions = CharacterSetup +0x28` (`useNewProportions`);
- no `CharacterSetup`: male, old proportions;
- the context's `+0x48` override record (use byte +0, gender +4) is checked first, but `locomotion_animation` always clears it.

It writes both through `body/GraphSetBool` (C 0x93f730 / S 0x778470), which finds the hash among
`ServerAnimationGraphInput`'s 17 bool inputs (`+0xc0`, 8 bytes each). No other code holds those two hashes. Because the
program runs on the server and in the client's prediction, both sides agree. The proposal's guess (`useNewProportions`
selects the retargets) is **confirmed**, with one refinement: gender selects too, and old + male uses no retarget at all.

### 4.3 The entity retarget profile **[read, C 27410447]**

- `AnimationGraphResourceComponent2` (40 B, template): `animationGraph` +0, `retargetData` +0x10, `maxSnapshotPoses` +0x20,
  `hasServerLogic` +0x24, `hasFootstepSyncLogic` +0x25.
- `client_update_animation_graph_2` (C 0x30ae10) copies both GUIDs into the graph's create parameters
  (`@body/ClientGraphUpdate.retarget`), with the gender (`rbp-0x30` in C 0x30aaf0; male when no `CharacterSetup`), and passes
  them through `speed/GraphWrap` (C 0x2886b0) to C 0x926610 (request +0x18).
- The exe's own description: "specify a retarget data profile to be specifically applied on this entity. other retarget
  profiles will be ignored". Players leave it zero.
- Gender also picks the cloth collider (C 0x30ad75; `update_animation_graph_pose_2` from C 0x31ff92).
- How the profile is applied at run time was not traced (open). Since old + male bypasses every solver node, a per-entity
  profile also needs a solver branch selected: for example an AFTER hook on `body/GraphGenderInputs` that sets the
  new-proportions bool for that entity.

### 4.4 Where clips are sampled **[known; read]**

Clips are sampled inside the per-instance graph evaluator job, `speed/GraphEval` (C 0x935870 / S 0x76df30; **known**
`action-speed.md`, `game-functions.md`). The instance's graph and retarget profile are fixed at creation (4.3); the bool,
state and id inputs are bound each step through `speed/GraphWrap` / `speed/GraphBind`. Per-entity substitution points:
- the graph GUID or the retarget GUID in the create parameters, at `speed/GraphWrap` (a different graph must keep the join
  hash: proposal section 3.7);
- the bool, state and id inputs at `speed/GraphBind` (today's `OverrideLocomotion` route);
- the clip sampler itself, inside the evaluator: not isolated (open).

## 5. The sigdb anchors

Both fragments resolve on all 11 measured exes; no anchor had to be marked off on an older build. `body/render.instances` is the
one captured value that differs by build (0x98 on 26430625, 0xa0 on 27054636 and later). Fixed values are checked on every
build by the test.

| Feature | Fragment | Names | What it pins |
|---|---|---|---|
| `body.graph_inputs` | server.d (both exes) | `body/GraphGenderInputs`, `@body/GraphSetBool.inputs`, captured `body/GraphSetBool` | the two input hashes, `useNewProportions` at +0x28, 17 bool inputs at +0xc0 |
| `body.collider_scale` | server.d (both exes) | `@body/Collider.scale`, `@body/ColliderCreate.record`, `@body/ColliderUpdate.template` | `CurrentTransform.scale` +0x28, record template +0x68, record scale +0x74 |
| `body.tints` | client.d | `body/EquipmentWorker`, `@body/EquipmentWorker.colors/.body_slots/.params`, `@body/AppearancePrefix.colors`, `@body/ColorPresetLookup.map`, `@body/InstanceColorThunk.target`, `body/InstanceSetColor`, captured `body/ColorPresetLookup`, `body/InstanceColorThunk` | setup and preset colour offsets, slot counts (24, body 0..14), the map layout, instance +0x1a4 |
| `body.hair_gradient` | client.d | `@body/EquipmentWorker.gradient`, `@body/PreviewUpdate.gradient`, `@body/GradientLookup.map`, `@body/InstanceGradientThunk.target`, `body/InstanceSetGradient`, captured `body/GradientLookup`, `body/InstanceGradientThunk` | hair slot 1, beard slot 3, setup +0x14/+0x18, instance +0x1a0 |
| `body.render_scale` | client.d | `body/RenderTransformMatrix`, `@body/RenderTransformMatrix.scale`, `@body/SlotAttachment.scale` | `RenderTransform` scale +0x28..+0x30 |
| `body.graph_retarget` | client.d | `@body/ClientGraphUpdate.retarget`, `speed/GraphWrap` | `AnimationGraphResourceComponent2.retargetData` +0x10 |
| `visuals.body_colliders` | server.d/body-physics.json (both exes) | `body/ShapeBuilder`, `@body/ShapeBuilder.template_hash`, `@body/ColliderCreate.entity_id` | `body/collider.entity_id` (+0x54), `shape_count` (+0x50), `template` (+0x68), `template_hash` (+0x04), `scale` (+0x74) |
| `visuals.body_camera` | client.d/body-camera.json (client) | `body/CameraEvaluateProfile`, `@body/CameraEvaluateProfile.distance`, `@body/CameraProfileOffsets` | `body/camera.pivot_y` (+0x30), `local_xy` (+0x34), `local_z` (+0x3c), `distance` (+0x40) |
| `visuals.body_attach` | client.d/body-attach.json (client) | `attach/SlotAttachmentCompute`, `attach/SlotWorldTap`, `@attach/SlotWorld.call` (its `jne` must land on the tap, its call on `speed/SlotToWorld`), `@attach/SlotMatrix.copy` | `attach/compute.matrix_local` (+0x20, two votes) |

RVAs on each measured build **[read, resolver]**:

| Build | `EquipmentWorker` | `ColorPresetLookup` | `GradientLookup` | `InstanceSetColor` | `InstanceSetGradient` | `RenderTransformMatrix` | `GraphGenderInputs` | `GraphSetBool` | `ShapeBuilder` | `CameraEvaluateProfile` |
|---|---|---|---|---|---|---|---|---|---|---|
| C 27410447 | 0x38e520 | 0xeaf6d0 | 0x2535c0 | 0x113c00 | 0x114140 | 0xfa29b0 | 0x42cbc0 | 0x93f730 | 0xa276b0 | 0xe97270 |
| C 27234833 | 0x38e520 | 0xeaf600 | 0x2535c0 | 0x113c00 | 0x114140 | 0xfa28e0 | 0x42cbc0 | 0x93f660 | 0xa275e0 | 0xe971a0 |
| C 27093864 | 0x38e430 | 0xeaf2d0 | 0x2535c0 | 0x113bb0 | 0x1140f0 | 0xfa25b0 | 0x42ca60 | 0x93f270 | 0xa27370 | 0xe96e70 |
| C 27063612 | 0x38e300 | 0xeaec40 | 0x253490 | 0x113cc0 | 0x114200 | 0xfa1d20 | 0x42c930 | 0x93f170 | 0xa26e20 | 0xe967e0 |
| C 27054636 | 0x38e300 | 0xeae160 | 0x253490 | 0x113cc0 | 0x114200 | 0xfa1240 | 0x42c930 | 0x93f200 | 0xa26eb0 | 0xe95d00 |
| C 26430625 | 0x389ac0 | 0xe8e790 | 0x2511e0 | 0x112540 | 0x112a80 | 0xf7e670 | 0x427810 | 0x938bd0 | 0xa20310 | 0xe76340 |
| S 27410843 | - | - | - | - | - | - | 0x1ca260 | 0x778470 | 0x6c0ed0 | - |
| S 27235125 | - | - | - | - | - | - | 0x1ca210 | 0x778410 | 0x6c0e70 | - |
| S 27094742 | - | - | - | - | - | - | 0x1ca220 | 0x778580 | 0x6c0fe0 | - |
| S 27054986 | - | - | - | - | - | - | 0x1ca220 | 0x7781d0 | 0x6c0c30 | - |
| S 26430253 | - | - | - | - | - | - | 0x1c7070 | 0x771930 | 0x6bcbc0 | - |

`visuals.body_attach` on the six clients **[read, resolver; body_attach_sigdb_test.py]** (`SlotToWorld`, 0x166 bytes, and its split,
0x990 bytes, decode to the same instructions on all six with addresses masked):

| Build | `SlotAttachmentCompute` | `SlotWorldTap` | `SlotToWorld` | the split |
|---|---|---|---|---|
| C 27410447 | 0x3254f0 | 0x32575b | 0xfa4350 | 0xfa45d0 |
| C 27234833 | 0x3254f0 | 0x32575b | 0xfa4280 | 0xfa4500 |
| C 27093864 | 0x325400 | 0x32566b | 0xfa3f50 | 0xfa41d0 |
| C 27063612 | 0x3252d0 | 0x32553b | 0xfa36c0 | 0xfa3940 |
| C 27054636 | 0x3252d0 | 0x32553b | 0xfa2be0 | 0xfa2e60 |
| C 26430625 | 0x3215e0 | 0x32184b | 0xf80010 | 0xf80290 |

The test also decodes the code around the anchors: the selector's order (female, then new proportions) and its reads; the
collider record's stores and the update's write-back; three lookups then three parameters in the world worker, three lookups
in the preview; hair and beard sharing one gradient bind; the slot matrices' scale. Ten one-byte mutations check that each
feature turns off when its bytes change.

## 6. Real-client checks (owner)

- `13-world.transform-scale` with the TransformScale sample on a player: the remote view, the local view while moving
  (prediction), collisions (doorways, steps), held weapon size, nameplate height, camera.
- Creator and barber after phase 1A: skin, eye and hair colours in the preview and in the world.

## 7. Open

- The scale's codec in `CurrentTransform` replication and the local prediction's writes (3.7): real client.
- `MovementColliderConfig.width` and `height`'s other readers among the 34 `tpl` programs outside `ResolveActorCollider` (3.3).
- How the entity retarget profile is applied at run time (4.3).
- The clip sampler inside the evaluator (4.4).
- Which colour each of the three parameters drives in the body and hair shaders (2.1).
- Under `World.SetTransformScale` with unequal axes, the other `SlotToWorld` users (slot colliders, spawns at a slot,
  fishing, `server_slot_attachment`, target points, `GetSlotTransform`) still take the game's split (3.8): a weapon's hit
  shape tilts like the old drawn item. Gameplay, not drawing; unchanged. On the client, `collider_client` and
  `animated_camera` take it too. A separate `BodyShape.Width` no longer affects these slots.
- Whether a real client shows any offset of the grip point itself under unequal axes: yes, it must (3.1, corrected): the
  body draws at the largest axis and the slot at each axis. `BodyShape` no longer makes an uneven drawn scale; under
  `World.SetTransformScale` with unequal axes the game's own drawing still puts held items at the per-axis hand, and
  `visuals.body_attach` only turns them (open: make the drawn `RenderTransform` uniform for such holders too, then retire
  the tap).
- A drawn `Width` separate from the height: answered in 0.2.0-dev.33.34 by a thickness per bone (3.9), not by a model
  scale; not yet seen in a real game.
- Slot items modelled along another axis than +y under unequal axes (3.8). Weapons and tools run along +y (models.md),
  which Kiln's y-first split keeps on the hand's line. The game's split keeps z exact instead, so an item whose long axis
  is z or x (bow ammunition, back items, shields: not checked) may now lean off its slot's line by up to the angle the
  game tilted the sword.

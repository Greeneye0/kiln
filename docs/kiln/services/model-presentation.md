# Model presentation (since 0.2.0-dev.33.3)

Model particles (kiln.vfx) put game models on screen as VFX particles. Kiln UI can also
preview a character with its equipment. See the author guide at
[modding/model-presentation.md](../modding/model-presentation.md).
The shared model reference is geometry's `GameModelRef` ([prop-geometry-and-attachments.md](prop-geometry-and-attachments.md)).

| Row | Producer | State |
|---|---|---|
| `vfx.model_particles` | kiln.vfx (native) | available wherever kiln.vfx runs while `kiln_model` passes its module check; faulted otherwise |
| `vfx.model_particle_motion` | kiln.vfx (native) | as `vfx.model_particles` |
| `ui.character_preview.entity` | kiln.ui and kiln.preview | client with the preview backend, equipment renderer, entity lifetime hooks, ECS and model reads (since 0.2.0-dev.33.7) |

Model particles are VFX blocks: a play on the server is relayed (`vfx.relay`) and each game client draws it, a host once.
A dedicated server builds the blocks without models, because it draws nothing. There is no dedicated-only hold.

**Held parts have no API.** A public member that can only refuse is permanent API debt, so the held parts of this plan (a
model per play and the local silhouette) ship no member, no data-file key and no capability row,
as the scene lane's held parts don't. Each arrives with its evidence.

## Model particles

### Surface

- `ParticleBlock.Model : GameModelRef?`: JSON `"model"`, the reference's `Key` (`"item:0x%08x"` for the item's icon model,
  `"prop:<template name>"`;
  `"item:<decimal>"` is read too). C# writes the hex key. `"none"`, `"live"`, a zero item, a key longer than 127 bytes and a
  padded key are refused. A `LiveVisual` reference is never serialized (`ModelKeyConverter` throws), because it is bound to one
  entity in one world session.
- `ParticleBlock.FallbackTexture` takes an optional `VfxTexture` and requires `Model`. In JSON, use
  `"fallbackTexture": "vfx/spark.png"` or `"fallbackTexture": {"file": "vfx/spark.png", "linear": true}`.
  The sprite faces the camera. Size is in metres (omitted `size` uses the model's default of 1, so 1 m across), spin is in
  the plane of the sprite and the model's orbit is inactive.
- Since 1.0, [`ParticleBlock.Space`](../modding/vfx.md#keep-a-particle-on-a-joint) selects the coordinates of the path.
  A model's fallback sprite uses the same space.
- `ParticleBlock.SpinAxis : Vector3?`: JSON `"spinAxis": [x, y, z]`, normalized by the builder. A zero or non-finite axis is an
  error.
- `ParticleBlock.Orbit : ParticleOrbit?`: JSON `"orbit": {"axis": [x, y, z], "radius": m, "degreesPerSecond": n | [min, max],
  "phaseDegrees": n}`. `axis`, `radius` and `degreesPerSecond` are required, and `phaseDegrees` defaults to 0.
  `record ParticleOrbit(Vector3 Axis, float Radius, VfxRange DegreesPerSecond, float PhaseDegrees = 0)`, with `DisplayName`.

Kiln.Blocks' `CheckVfx` and the native builder (`cook/define.cpp` `parse_model`) apply the same rules, in the same words.
`spinAxis` and `orbit` need `model`. With it, the quad's look is refused: `texture`, `sampler`,
`flipbook`, `mesh`, `material`, `shader`, `blend`, `lit`, `faceCamera`, `align`, `stretch`, `depthFade` and `emissive`.
`gameSpriteModule` with a model particle is an error. A quad particle's JSON is unchanged: none of the new keys is written,
so existing blocks keep their ids and the boot build's comparison.

### Space, units and order

Emitter-local space is the effect instance's space: its position, orientation and scale (`KI_*`). y is the effect's up.
Angles are degrees in data and radians in the block. A positive angle is clockwise seen from the axis's tip (the world is
left-handed): a quarter turn about +y takes +x to -z. Per particle, at spawn: `life`, `speed`, `roll`, `spin` and the
orbit rate are drawn from their ranges with the particle's seed, and the orbit angle starts at `phaseDegrees`. Each step:

1. The simulation is the sprite's: acceleration, drag, then position.
2. `roll += spin * dt` and `orbitAngle += orbitRate * dt`, both wrapped to [0, 2π) with `a - 2π·floor(a / 2π)`.
3. Orientation = `instanceRotation * axisAngle(spinAxis, roll)`: the model turns about its own centre first.
4. The orbit arm is `axisAngle(orbitAxis, orbitAngle) * start(orbitAxis) * radius`, where `start(a)` is +x projected
   onto the orbit's plane (+z when the axis is ±x). In world space the position is `simulated + instanceRotation * arm * instanceScale`.
   In local space it is `instancePosition + instanceRotation * (simulated + arm) * instanceScale`. The stored path stays in
   unscaled local metres. A local draw outside ±16,000 m on any axis is skipped until it comes back inside.
5. Scale = `sizeCurve(t) * instanceScale * play.size`, clamped to `KILN_VFX_MAX_SCALE`. `size` defaults to 1 (the model's own
   size) for a model particle and 0.25 for a quad.

Colour is `colorCurve(t) * play.tint * play.brightness` (written as packed sRGB), and alpha is
`saturate(alphaCurve(t) * play.alpha)`. A particle with alpha 0 or size 0 is not drawn. Alpha is written as the instance's
dissolve amount (0..255, 255 whole), with the dissolve parameters a vanilla model particle writes (`-0.3, 0.7, 0, 1`, edge 1).
A material without `CanDissolve` is expected to ignore it and draw whole. That is inferred from the material flags
([re/vfx.md](../../re/vfx.md)) and not yet seen in a client.

### How it draws

`kiln_model` and `kiln_model_local` are built from `native/services/vfx/shaders/kiln_model.hlsl`. Each is served only
when a model particle uses it. For each live,
shown particle it appends one `keen::RenderInstanceData` (128 B) as the game's own model modules do (`KR_*` in
`kiln_vfx_params.h`):

- The list is at set 1 binding 24, its counter at 26. The append is capped by `maxModelInstanceCount` (update buffer
  0x4b4), and an append past the cap undoes the counter.
- Position is int3 `round(p * 131072)`, then orientation, scale, packed colour and alpha, and the model handle.
- The previous transform goes in the game's motion-vector hash map at bindings 37 and 43 to 45: the key is
  `chunk << 20 | instance << 12 | particle << 4 | 1`, hashed with murmur fmix & 131071, with 32 linear probes, CAS insert and
  0xffffffff for an empty slot.
- `KI_FLAG_HIDDEN` and an update-only step draw nothing.

The model handle comes from the game. The VFX resource lists the model in its `models` patch points (`VfxModelPatchPoint`,
20 B at VfxResource 0x3c: a range {offset of `KMP_MODEL`, 4} and the RenderModel GUID), and the game writes the u32 handle
there at activation. `KMP_MODEL` holds `KMP_NO_MODEL` (0xffffffff) until then. A null GUID is never written (the game treats
one as fatal). For a missing model, the client registers a sprite with mesh and image patch points instead.

Both layouts in `cook/bindings.json` declare the seven slots. The slot-move path rebuilds `kiln_model` with the other modules.

### When a model is known

The game lists VFX once, at boot, before a world exists. Resolving a `GameModelRef` to a RenderModel GUID needs
`kiln.internal.model_ref`, and that answers only once kiln.gamedata is ready in a world, on a server or a client world.
So:

1. At boot a game client's cook asks `model_of(key)` for each model particle. Two sources answer it:
   - The carried table `<data>/vfx/cache/model-particles.json`: `{"format":1,"game":<exe SHA-256>,"side":…,"models":{key:
     {"model":<GUID hex>} | {"refused":<why>}},"named":{key:<GUID hex>},"late":[key]}`, at most 1 MiB and 4096 keys. A table for
     another exe or side is ignored. A dedicated server has no model source: it builds the particle without a model and doesn't warn.
   - Since 0.2.0-dev.33.35 the installed mods' own files (`model_claims.h`), read at the first key asked: a `templates.add`
     with `fields."ModelResource.model"`, an `items.add` with its own `iconModel`, a `props` block's `visual.model`, and the
     cooked `keen::RenderModel` files `assets/assets.json` ships. A named model is judged by its own cooked bytes
     (`kiln.internal.model_ref` `describe`), by the rules a world's answer is (rigid, with geometry). A definition with no model
     of its own, one two definitions answer differently and a game model (nothing of it is loaded yet) say nothing.

   `start_answer` (model_particle_core.h) picks: the table's answer while the files name what they named when it was learned
   (`named`), or name its very model; else what the files name now. So a world's answer wins over the files, and a model a
   mod's update replaced is not drawn again.

   Both sources can name a model that is not there in this session. The game starts an effect only when every model it names is
   loaded, and it waits without an end for one that is not there: the effect never shows, and by the client's code the next
   world would not finish loading (read in client 27410447, not seen in a game). So when the game's resources start, before the
   game lists its VFX, `model_missing.cpp` asks kiln.assets for each model the served effects name. One that neither the game nor
   Kiln has is taken out of those effects and named in kiln.log: its particles draw nothing in this session, the rest of the
   effect plays, and the next start uses the fallback sprite unless a world had the model after all. That one was put later, by a
   mod's code: its key goes into `late`, and from the next start on it stays in.
2. For a key neither answers, the client builds the normal sprite emitter and child, with one shared quad
   and the particle's fallback PNG or the default soft glow. A missing or unreadable PNG warns and uses the glow.
   The block keeps the same identity. A known rigid model needs no fallback texture lookup. Once learned, the model
   can draw at the next game start. There is no change to the active effect in a running world.
3. While a world runs, `model_particle.cpp` resolves the keys the cooks asked for (at boot, and from code later) on the post
   tick of the world kiln.content serves, because kiln.gamedata answers only on that world's thread. It listens to both the
   server world's tick and the client world's: a joined client has no server world, and a host steps both. A key the other
   world's tick asks for (`KILN_ERR_WRONG_THREAD`) goes back in the queue with the rest of that tick's batch. It resolves at
   most 16 per tick and starts again after a generation change. When none is pending or in flight and an answer changed, it
   writes the table atomically (serialized across world threads, `.tmp` and replace, with bounded retry on transient write
   failure), this session's keys first, within the reader's 1 MiB and 4096 keys. A boot rollback (`build_forget`) or prepare
   retry clears queued keys from the discarded build. With every key answered it only looks for a new generation, twice a
   second.
4. A refused model keeps the sprite and logs the reason. Refusals include `NOT_FOUND`, `INVALID_ARGUMENT`, `NO_MODEL`,
   `NO_RESOURCE`, `MODEL_MISSING`, `SKINNED` and `EMPTY`. Other failures stay unknown and are asked again.

Unknown and refused models are **warnings**, never errors. A cook error would hold a required mod's boot over game data that
a game update may change. The block itself is always built, so a play never fails because of its model.

### Not built: a model per play

A model chosen when an effect plays (the plan's `UsePlaybackModel` and a `WithModel` on `VfxParams`, for example the sword a creature
holds now) must be resolved on every recipient from a source that the recipient's own client world can prove: a live visual
incarnation of the same entity. No such per-recipient source is qualified (`kiln.internal.model_ref` v1 resolves a live
reference only in the server world), and a live reference is never stored or sent. So this release has no API, no data-file
key and no capability row for it: a data file with `"usePlaybackModel"` is refused as an unknown field. Qualifying it needs a
client-world incarnation ledger and a per-recipient binding at play time; the API arrives with that evidence.

## Character preview of an entity

Since 0.2.0-dev.33.7, `Ui.CreateEntityPreview(EntityId subject, int width, int height)` opens a reference to a
live client entity. Check `Ui.CharacterPreviewEntityCapability` before creating it. `Subject` retains the requested id.
`Ui.CreateCharacterPreview(int width, int height)` stays a single-overload method for the local character and returns null for `Subject`. Both expose a nonempty `DisplayName`.

The optional `kiln.preview` v2 tail appends `create_entity` at byte 64. Check for version 2 or newer, a table
size of at least 72 bytes and a non-null slot. The 56-byte v1 prefix and the rotation slot at byte 56 stay
in place. `info.player` continues to name the local player. A host uses the client replica too.

Kiln checks the client entity for `RenderEquipment`, `CharacterSetup` and `SlotSelection` before allocating an
image. A missing id returns `KILN_ERR_NOT_FOUND`. A fixed body without these components returns
`KILN_ERR_UNAVAILABLE`. Both give managed callers `UiCharacterPreviewState.Unavailable` with a diagnostic
in `Detail`. A character with a fixed model **and** equipment components can still supply a preview.

Kiln tracks the client binding, ECS world session, generation and template identity when present. It observes
retirement and insertion in client storage so even a replacement with the same id, parent and template ends
the old handle. As in the world service, a map insertion attempt for an existing id counts as a new
binding. A change of layout alone keeps the preview if the identity and required components still
match. The observers leave the actor and the hosted server's lifetime ledger untouched.

The equipment renderer supplies the setup, selections, colours and masks after visual overrides. Only copied
values reach the recording stage. Kiln checks the entity again and compares each visible skinned model's
hierarchy with the preview animation's using `kiln.types` and `kiln.assets`. A mismatch gives `Failed` with
a skeleton diagnostic. An unreadable entity, a missing model resource or an explicitly empty result hides
the picture and returns to `Waiting`. Two skipped equipment updates are tolerated. On the third recording
stage without fresh equipment, Kiln hides the image and queues its meshes and targets for release after
their last use. The same character can resume with the requested size and rotation. It never shows the
local player as a fallback.

## Local silhouette (not built)

A faint, tinted copy of the local player's animated pose that only this player sees while the body is hidden (the plan's
`LocalSilhouette(Color tint) -> IDisposable` on `Ui.World` and `ui.local_silhouette`) has no API and no capability row in this
release. `ui.self_invisible` is unchanged. The plan's design stays for when the evidence exists: leases composed in mod load
order (newest on top within a mod), ended by disposal, mod retirement and a new client world; no lease, no extra pass; no
write to the game's Hide, state flags, materials or dissolve, and no network message. A first implementation of those leases
is in the history (`0031cd8bd`).

Held because a pass needs four things that aren't proved: the hidden local body's evaluated pose and skin palette before the
game's visibility discard, a material-independent mask drawn at that pose, a per-frame match of the local body, and scene
occlusion. kiln.render's mesh silhouette reads a model instance's pose only for a shown instance, as a projected hull. An
unverified pass is withheld.

## Renderer lifetime and frame facts these rely on

- Kiln's own targets are recorded inside the game's frame (`preview/RecordHook`), on the one thread that records, submits and
  presents. They are never recorded in a UI or managed callback.
- Device frame clock: kiln.render's `render.gpu_frames`. Overlay generation: `kui::vk::external_generation()`. A preview
  registers its image again from its next frame.
- Retirement is by fence. A texture is released only when no overlay frame that sampled it is in flight. Zero live handles
  means zero work.
- `preview/TeardownHook` destroys Kiln's instances before the client shuts down the services they borrow.
- Model particles add no hook. They are data and a module that the game's own VFX update runs.

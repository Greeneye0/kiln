# Model presentation (33.x)

Three surfaces that put game models and characters on screen: model particles (kiln.vfx), a character preview of an entity
(kiln.preview) and the local silhouette (Kiln.Ui). How to use them: [modding/model-presentation.md](../modding/model-presentation.md).
The shared model reference is geometry's `GameModelRef` ([prop-geometry-and-attachments.md](prop-geometry-and-attachments.md)).

| Row | Producer | State in 33.x |
|---|---|---|
| `vfx.model_particles` | kiln.vfx (native) | available wherever kiln.vfx runs while `kiln_model` passes its module check; faulted otherwise |
| `vfx.model_particle_motion` | kiln.vfx (native) | as `vfx.model_particles` |
| `vfx.model_particle_binding` | kiln.vfx (native) | unavailable, reason policy (held) |
| `ui.character_preview.entity` | kiln.ui (native) | unavailable: policy in a client (held), wrong-side elsewhere |
| `ui.local_silhouette` | kiln.ui (native) | unavailable: policy in a client (held), wrong-side elsewhere |

Model particles are VFX blocks: a play on the server is relayed (`vfx.relay`) and each game client draws it, a host once.
A dedicated server builds the blocks without models, because it draws nothing. The preview and the silhouette are client
presentation: a hosted world presents on the host's own client world and a joined client on its own replica. Neither reads
the server world, so their rows answer wrong-side on a dedicated server. There is no dedicated-only hold.

## Model particles

### Surface

- `ParticleBlock.Model : GameModelRef?`: JSON `"model"`, the reference's `Key` (`"item:0x%08x"` for the item's icon model,
  `"prop:<template name>"`;
  `"item:<decimal>"` is read too). C# writes the hex key. `"none"`, `"live"`, a zero item, a key longer than 127 bytes and a
  padded key are refused. A `LiveVisual` reference is never serialized (`ModelKeyConverter` throws), because it is bound to one
  entity in one world session.
- `ParticleBlock.UsePlaybackModel : bool`: JSON `"usePlaybackModel"`, left out when false.
- `ParticleBlock.SpinAxis : Vector3?`: JSON `"spinAxis": [x, y, z]`, normalized by the builder. A zero or non-finite axis is an
  error.
- `ParticleBlock.Orbit : ParticleOrbit?`: JSON `"orbit": {"axis": [x, y, z], "radius": m, "degreesPerSecond": n | [min, max],
  "phaseDegrees": n}`. `axis`, `radius` and `degreesPerSecond` are required, and `phaseDegrees` defaults to 0.
  `record ParticleOrbit(Vector3 Axis, float Radius, VfxRange DegreesPerSecond, float PhaseDegrees = 0)`, with `DisplayName`.
- `VfxParams.WithModel(GameModelRef) -> VfxParams`: `[RequiresCapability("vfx.model_particle_binding")]`. On this build it
  always throws `KilnUnavailableException` (after an `ArgumentException` for `GameModelRef.None`).

Kiln.Blocks' `CheckVfx` and the native builder (`cook/define.cpp` `parse_model`) apply the same rules, in the same words.
`spinAxis` and `orbit` need `model` or `usePlaybackModel`. With either, the quad's look is refused: `texture`, `sampler`,
`flipbook`, `mesh`, `material`, `shader`, `blend`, `lit`, `faceCamera`, `align`, `stretch`, `depthFade` and `emissive`.
`gameSpriteModule` with a model particle is an error. A quad particle's JSON is unchanged: none of the new keys is written,
so existing blocks keep their ids and the boot build's comparison.

### Space, units and order

Emitter-local space is the effect instance's space: its position, orientation and scale (`KI_*`). y is the effect's up.
Angles are degrees in data and radians in the block. A positive angle is right-handed about its axis (counter-clockwise seen
from the axis's tip): a quarter turn about +y takes +x to -z. Per particle, at spawn: `life`, `speed`, `roll`, `spin` and the
orbit rate are drawn from their ranges with the particle's seed, and the orbit angle starts at `phaseDegrees`. Each step:

1. The simulation is the sprite's: acceleration, drag, then position.
2. `roll += spin * dt` and `orbitAngle += orbitRate * dt`, both wrapped to [0, 2π) with `a - 2π·floor(a / 2π)`.
3. Orientation = `instanceRotation * axisAngle(spinAxis, roll)`: the model turns about its own centre first.
4. Position = `simulated + instanceRotation * (axisAngle(orbitAxis, orbitAngle) * start(orbitAxis)) * radius * instanceScale`,
   where `start(a)` is +x projected onto the orbit's plane (+z when the axis is ±x).
5. Scale = `sizeCurve(t) * instanceScale * play.size`, clamped to `KILN_VFX_MAX_SCALE`. `size` defaults to 1 (the model's own
   size) for a model particle and 0.25 for a quad.

Colour is `colorCurve(t) * play.tint * play.brightness` (written as packed sRGB), and alpha is
`saturate(alphaCurve(t) * play.alpha)`. A particle with alpha 0 or size 0 is not drawn. Alpha is written as the instance's
dissolve amount (0..255, 255 whole), with the dissolve parameters a vanilla model particle writes (`-0.3, 0.7, 0, 1`, edge 1).
A material without `CanDissolve` is expected to ignore it and draw whole. That is inferred from the material flags
([re/vfx.md](../../re/vfx.md)) and not yet seen in a client.

### How it draws

`kiln_model` (`native/services/vfx/shaders/kiln_model.hlsl`) is a fourth starter module beside the emitter, the sprite and the
light. It is served only to a build that has a model particle, so a quads-only build's blobs are as before. For each live,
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
one as fatal), so a model that isn't known leaves no patch point and draws nothing.

Both layouts in `cook/bindings.json` declare the seven slots. The slot-move path rebuilds `kiln_model` with the other modules.

### When a model is known

The game lists VFX once, at boot, before a world exists. Resolving a `GameModelRef` to a RenderModel GUID needs
`kiln.internal.model_ref`, and that answers only once kiln.gamedata is ready in a world, on a server or a client world.
So:

1. At boot a game client's cook asks `model_of(key)` for each model particle. The answer comes from the carried table
   `<data>/vfx/cache/model-particles.json`: `{"format":1,"game":<exe SHA-256>,"side":…,"models":{key:{"model":<GUID hex>} |
   {"refused":<why>}}}`, at most 1 MiB and 4096 keys. A table for another exe or side is ignored. A dedicated server has no
   model source: it builds the particle without a model and doesn't warn.
2. A key not in the table: the block is built without the model, and the cook warns that it draws from the next start.
3. While a world runs, `model_particle.cpp` resolves the keys asked for at boot on the post tick of the world kiln.content
   serves, because kiln.gamedata answers only on that world's thread. It listens to both the server world's tick and the
   client world's: a joined client has no server world, and a host steps both. A key the other world's tick asks for
   (`KILN_ERR_WRONG_THREAD`) goes back in the queue with the rest of that tick's batch. It resolves at most 16 per tick and
   starts again after a generation change. When none is pending it writes the table atomically (`.tmp` and a replace).
4. Refused, which is a warning that the particle draws nothing: `NOT_FOUND`, `INVALID_ARGUMENT`, `NO_MODEL`, `NO_RESOURCE`,
   `MODEL_MISSING`, `SKINNED` or `EMPTY`. Any other failure stays unknown and is asked again.

Unknown and refused models are **warnings**, never errors. A cook error would hold a required mod's boot over game data that
a game update may change. The block itself is always built, so a play never fails because of its model.

### Held: a model per play (`vfx.model_particle_binding`)

A per-play model (`usePlaybackModel`, `VfxParams.WithModel`) must be resolved on every recipient from a source that the
recipient's own client world can prove: a live visual incarnation of the same entity. No such per-recipient source is
qualified, and a live reference is never stored or sent. Until one is, the row is off with reason policy, `WithModel` throws,
and `usePlaybackModel` draws the block's `model` (or nothing) with a build warning.

## Character preview of an entity (`ui.character_preview.entity`)

`Ui.CreateCharacterPreview(EntityId subject, int width, int height)`, `UiCharacterPreview.Subject` and
`UiCharacterPreview.DisplayName`:

- `subject` equal to the local player's entity (Kiln.Client's `LocalPlayer`, which is the same id in a host's client and
  server worlds): the local-character preview of kiln.preview, with all of its rules (session and incarnation binding,
  `BINDING_CHANGED`, retirement). `DisplayName` is "Local character preview".
- Any other entity: an Unavailable preview (reason 1) whose `Detail` names the row. No native handle is created, and
  nothing is drawn in its place. `DisplayName` is "Character preview of entity N".
- `EntityId.None` throws `ArgumentException`. Sizes are checked first, 1..4096.
- `Ui.CreateCharacterPreview(width, height)` sets `Subject` to the local player's entity at creation, or `None` where Kiln
  can't tell.

Held because the preview renderer's inputs for another character are not proved. The local preview copies the 0x840-byte
appearance prefix that `preview/AppearancePrefix` builds from a `CharacterSetup` and a 24-slot equipment-visuals array. For
a villager, an NPC or another player, the client-world source of its `CharacterSetup`, dyes, hidden slots and resolved
equipment overrides has no evidence in the tree. Kiln never copies an inventory or mutates an actor to stage a portrait.
`kiln_preview.h` is unchanged (v2). A subject backend would add a `create_subject` slot and report the row from its
qualification.

## Local silhouette (`ui.local_silhouette`)

`Ui.World.LocalSilhouette(Color tint) -> IDisposable`, `[ClientOnly, AnyThread, RequiresCapability]`:

- A tint with alpha 0 throws `ArgumentException`. While the row is off, which is always on this build, the call throws
  `KilnUnavailableException` naming the row.
- The leases (`LocalSilhouettes`) are ordered by the owning mod's load index (Kiln's own first, -1), then by creation. The
  top lease of the current client world (`Client.ClientWorldSession`) is the one drawn, and disposing it shows the one below.
  Disposal is idempotent. A mod's retirement ends its leases, a new client world ends every lease, and a retired mod can't
  take one. No lease means no extra pass.
- No write to the game's Hide, state flags, materials or dissolve, and no network message. `ui.self_invisible` is unchanged.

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

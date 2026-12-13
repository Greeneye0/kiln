# Prop geometry, collider rays and creature attachments

Since 0.2.0-dev.33. Four building blocks that answer "where is this thing's model and what does it look like":

- `GameModelRef` (Kiln.Api) names a game model: an item's model, a prop template's model, or a live model that a Kiln
  service hands out.
- `Build.PropBounds` and `Build.PropsOverlapping` (Kiln.Build) return a prop's world box and find the props whose box meets
  a query box.
- `Queries.RaycastColliders` (Kiln.Queries) is the collider ray. It is reported **unavailable on every game build** for now.
- `CreatureAttachments.List` and `CreatureAttachment.Hide` (Kiln.Visuals) list a creature's rigid visual attachments, such
  as a held weapon or a lantern, and hide one without touching anything else.

How to use them in a mod: [Prop geometry and attachments](../modding/prop-geometry-and-attachments.md).

## Units and axes

All positions and boxes are in **world metres** on the game's axes: **+Y is up**, and X and Z are horizontal. A
`WorldAabb` is an axis-aligned box in world space. It is **closed**, so faces, edges and corners that only touch still
overlap. A rotated prop's box is the axis-aligned box around all eight corners of each part's model box after that part's
own transform (scale, rotation and position). The box is therefore larger than the model whenever the prop is rotated off
the axes.

## Members

| Member | Side, thread | Capability | Answers |
|---|---|---|---|
| `GameModelRef.Item(item)`, `GameModelRef.Prop(propKey)`, `TryParse`, `Key`, `DisplayName` | any, any thread | none (a value) | a portable model reference you can store, send or put in JSON |
| `Build.PropBounds(entity)` | server world (dedicated or host), tick thread | `kiln.build`; extents: `build.prop_model_bounds`, `build.prop_collider_bounds` | one prop's model and collider boxes, its part count and whether it draws anything; null for no such entity, a player, a creature or an NPC |
| `Build.PropsOverlapping(min, max, extent = Either, filter = Placed)` | server world, tick thread | `kiln.build`; answer: `build.props_overlap` | every loaded top-level prop whose extent meets the closed box, ascending entity id, with `Complete` and `Reason` |
| `Queries.RaycastColliders(from, to, realm = 0)` | `[ServerOnly]`, tick thread | `queries.collider_ray` (off on every build) | the nearest physics surface on the segment, or that the segment is clear |
| `CreatureAttachments.List(creature)`, `TryList(creature, out list, out reason)` | `[ServerOnly]`, tick thread | `visuals.creature_attachments` | the creature's rigid visual attachments now, ascending child id |
| `CreatureAttachment.Hide()` | `[ServerOnly]`, tick thread | `visuals.attachment_visibility` | a lease that keeps one attachment hidden until you dispose it |

Every new type has a `DisplayName` that is never null or empty: `WorldAabb` ("1.2 x 3 x 0.5 m at (10, 4, -2)"),
`PropGeometry` (the prop's name), `PropOverlap` ("3 props (maybe more)"), `PropExtents.DisplayName(extent)`,
`ColliderHit`, `ColliderRayResult` ("hit …", "clear", "unknown (reason)"), `CreatureAttachment` ("Visuals_Sword_01 on
HandR"), `CreatureAttachments.DisplayName` and `GameModelRefKinds.DisplayName(kind)`.

## Capability rows

| Row | Producer, sides | On when | Off |
|---|---|---|---|
| `visuals.model_ref` | kiln.visuals, client and server | kiln.gamedata, kiln.assets and kiln.types are up. Identity (template and model GUIDs) comes from game data; the box and mesh counts come from the game's own resident cooked `RenderModel` | a dedicated server has no `RenderModel` data, so it answers identity only (reason `NO_MODEL_DATA`) and never a guessed box |
| `kiln.internal.model_ref` | kiln.visuals, client and server | as `visuals.model_ref`. A Kiln-internal table for Kiln's own services, not for mods | as above |
| `build.prop_model_bounds` | kiln.build, server | the server world's step on a **host** (a game that hosts has the client data resident) | on a dedicated server it is off as wrong-side: `PropGeometry.Model` is unknown with a reason, never empty |
| `build.prop_collider_bounds` | kiln.build, server | never yet | **every build**: no qualified reading of prop physics shapes. `PropGeometry.Collider` stays null with `ColliderKnown` false |
| `build.props_overlap` | kiln.build, server | `build.prop_model_bounds` and `queries.collider_residency` | the call still answers, with the matches it can prove and `Complete` false |
| `queries.collider_ray` | kiln.queries, server | never yet | **every build**: no qualified narrow-phase collider cast with an owner mapping. `RaycastColliders` throws `KilnUnavailableException` naming the row |
| `visuals.creature_attachments` | kiln.visuals, server world | kiln.spawn, kiln.world, kiln.types, `visuals.model_ref` and `world.entity_incarnation` (the 1321983 client and server builds have it) | `List` throws `KilnUnavailableException`; `TryList` returns false with the reason. Never an empty list in place of a refusal |
| `visuals.attachment_visibility` | kiln.visuals, server world | `visuals.creature_attachments`, `world.tracked_writes`, the `Hide` layout, and kiln.visuals declared its tracked writes of `Hide` at start | `Hide()` throws `KilnUnavailableException` |

Ask with `Capabilities.Is(row)` and read the reason with `Capabilities.Why(row)`. A row says whether this build and
these services can do the job. It does not say a server world is running. These members read and change only the server
world, and a joined client never supplies authority. A joined client has no server world, so the calls refuse there.
`CreatureAttachments.List` and `Hide()` throw `KilnUnavailableException` ("no server world runs in this process"), and
`Build.PropBounds` and `Build.PropsOverlapping` throw `BuildException` ("world not running"). They never read the
client's own copy of the world.

## Hosted worlds

Everything here works on a **hosted world** (the server world of a game that hosts) as it does on a dedicated server.
On a host, prop model boxes come from the same build's cooked data, so `build.prop_model_bounds` is on there. On a
dedicated server it is off. There is no dedicated-only behaviour.

## Prop extents

`PropGeometry` keeps **unknown** separate from **none**:

| `Model` | `ModelKnown` | Meaning |
|---|---|---|
| a box | true | the world box around every part's drawn model |
| null | true | known to draw no model (no model, or only an empty one) |
| null | false | unknown. `Reason` says why: a dedicated server, a model that is not resident yet, a layout Kiln could not read |

`Collider` and `ColliderKnown` work the same way. Today `ColliderKnown` is always false.

`HasVisibleModel` is true when some part draws known geometry and is not hidden (the game's `Hide` flag). It is false
when the prop is known to draw nothing (no model, an empty model, or hidden). It is null when that is not known. It does
not depend on the camera or on occlusion.

`Parts` is the number of entities measured: the prop and its loaded child parts. The model box unites every part.

`Build.PropBounds` walks the loaded entities once per call. For many props, use one `PropsOverlapping` call.

## Overlaps

`Build.PropsOverlapping(min, max, extent, filter)` compares **every loaded top-level prop of the filter by its extent,
never by its origin**. A large prop whose origin is outside the box still matches. This is unlike
`Queries.EntitiesInBox`, which compares origins. The corners may be given in any order. A point box (min == max) is
allowed. A NaN or infinite coordinate throws `ArgumentException`.

- `Model`: match when the model box meets the query box. A miss needs the model known.
- `Collider`: match when the collider box meets the query box. It is never known today, so a `Collider` query lists
  nothing and is never `Complete`.
- `Either` (the default): a known overlap of either extent is a match. A **miss needs both extents known**, so while
  collider extents are unknown, any prop whose model misses is counted in `Undecided` and the answer is not `Complete`.
  Ask with `PropExtent.Model` when you need a complete answer today.

`Matches` lists every prop known to match, even when the answer is incomplete. `MatchedBy` says which extent matched.
`Complete` is true only when every candidate's requested extent was known **and** kiln.queries proved that every
streaming cell within 256 m of the box is resident on that step. Otherwise `Reason` says what is missing: an unknown
extent, a cell that is not loaded, or a busy terrain lock. Never read an incomplete answer as "nothing else is there".
`Scanned` counts the candidates and `Undecided` the ones that could not be decided.

Both calls are read-only. They write nothing, hook nothing, call no game function and need no graphics device. There is
no change event.

## Collider rays

`Queries.RaycastColliders(from, to, realm = 0)` is published with its final shape so mods can be written against it, but
the row `queries.collider_ray` is **off on every game build**. Kiln has not yet qualified the game's narrow-phase collider
cast and its mapping from a shape to its owning entity. Until it does, the call throws `KilnUnavailableException`. For a
box test against props now, use `Build.PropsOverlapping` with `PropExtent.Model`. For walls, floors and the ground, use
`Queries.RaycastVoxels`.

What an answer will mean once the row is on:

- `Ok` with a `Hit`: the nearest physics surface on the segment. `Hit.Position` is where the segment meets it.
  `Hit.Distance` is the metres from `from` (0 when `from` is inside the shape). `Hit.Normal` is the unit surface normal,
  turned to face `from`. `Hit.Entity` is the owning entity, or `EntityId.None` for static world geometry with no owner.
  `Hit.IsProp` says whether that owner is a prop.
- `Ok` without a `Hit`: the whole segment was proven clear of **resident** colliders.
- Not `Ok`: nothing is known (`ColliderRayUnavailable`, `NotResident`, `RealmUnavailable`, `InsideProgram` …). **Never
  read a refusal as clear**: an unqualified answer must not pass a placement or visibility check.

The same rules as the voxel rays apply. The segment must be finite, have a length, and be at most `Queries.MaxRayLength`
(256 m). Realm 0 is the overworld; no other realm is served. The call is refused off the tick thread and inside a world
program's update, a wrap stage or a game system hook.

## Creature attachments

`CreatureAttachments.List(creature)` reads the server world's direct children of a creature or NPC that hang on a slot of
its rig (`ServerSlotAttachment` or `SlotAttachment`) and carry a rigid model of their own. These are never listed:

- hit zones, weak spots and anything else with combat flags or damage susceptibility;
- VFX links and children with no model;
- skinned models (part of the creature's own body) and empty models.

An empty list is a real answer: the creature has no separate attachment. Its weapon, if it has one, is baked into its own
model, and Kiln cannot tell that case apart from a creature that carries nothing. A creature with an attachment Kiln
cannot classify is refused rather than listed without it.

- `Point` is the slot as this game build's own slot catalog names it ("HandR", "HandL", "Generic03" …). It is for display
  and grouping. It never selects another child.
- `Model` is a live `GameModelRef` bound to that child incarnation. It is not portable and is never saved, and it stops
  resolving when the child ends.
- Each `CreatureAttachment` names exactly the child incarnation it was listed with. When the child is despawned or
  replaced, even under the same entity id, `Hide()` refuses, and any leases on it end.

`List` throws `ArgumentException` for no creature: `EntityRef.None`, a stale reference, an entity that is not loaded, or
one that is not a creature or NPC. Players and props have no creature attachments. It throws `KilnUnavailableException`
when Kiln cannot list here (no server world, no incarnation ledger, a layout or model resolver that is missing).
`TryList` returns false with the same reason instead of throwing.

### Visibility leases

`CreatureAttachment.Hide()` returns an `IDisposable` **lease**. While any mod holds a lease, the attachment's `Hide` flag
stays set. Nothing else changes. The child is never despawned, moved or edited otherwise. The creature, its other
attachments, its combat, its AI and its drops stay as they are.

- **Composition by owner.** Two mods can hide the same attachment. It stays hidden until the last lease is released.
- **Restore.** The last release writes back the visibility that is in effect without the leases. That is the game's own
  value, including when the game changed it while the attachment was hidden. Kiln writes only when the hide is its own and
  the flag is still set.
- **Ownership and unload.** Leases belong to the mod whose code called `Hide()`. When that mod unloads, Kiln releases its
  leases and the attachment comes back. The writes are tracked writes under kiln.visuals' own declared name, made from
  Kiln.Visuals' service tick rather than inside a mod, so an unloading mod's writes are never cancelled halfway.
- **Lifetime.** A lease ends by itself, without writing, when the child or the creature ends, when the child leaves its
  slot, or when the world session changes. It is not kept across worlds.
- **Timing.** `Hide()` hides in the same step. `Dispose()` may be called from any thread; the restoring write follows on
  the next service tick. Disposing twice does nothing.
- **Failures.** A write that fails is retried on later ticks. After three failures in a row, Kiln stops writing that
  attachment, and a restore that cannot land retires the entry. Kiln never retries forever.
- **Refusals.** `Hide()` throws `KilnUnavailableException` when `visuals.attachment_visibility` is off. It throws
  `InvalidOperationException` when the attachment has no `Hide` component or is no longer this child on this creature's
  slot (list it again).

Kiln cannot tell its own hide apart from the game hiding the same attachment for its own reasons during a lease. In that
case the last release restores what the game last set.

### Replication

The server writes the game's own `Hide` component, which the game replicates to clients, so joined players and players
who join later see what the server shows. That is static evidence from the component's replication flag. Real-client
observation is still owed (see the lane report).

## Model references

`GameModelRef` is a `readonly struct`:

- `GameModelRef.Item(item)` is the item's model (its `iconModel`), the same route a creature visual block uses for
  `item:<name>` looks.
- `GameModelRef.Prop(propKey)` is a prop template's model, by its exact template name (1 to 127 UTF-8 bytes).
- `Key` is the stable text form: `item:0x1234abcd`, `prop:<name>` or `none`. `TryParse` reads it back. Use `Key` and
  `TryParse` for JSON and config.
- `IsPortable` is true for item and prop references; those may be stored, serialized and sent to peers.
- A **live** reference (`Kind == LiveVisual`) is only handed out by Kiln services, such as `CreatureAttachment.Model`. It
  has no public constructor, is never portable, and `TryParse("live")` is false.
- Equality covers kind, item, key, and for a live reference its instance, session and world. It does not cover the
  display name.

The resolver behind it (`kiln.internal.model_ref`) is internal to Kiln. It reads only data the game already keeps resident.
Live references resolve only on the server world, while the same entity incarnation is alive and the session matches.

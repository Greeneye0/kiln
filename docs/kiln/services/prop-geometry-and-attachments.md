# Prop geometry and creature attachments

The [modding example](../modding/prop-geometry-and-attachments.md) shows how to query props, inspect rigid attachments and hide an independent visual for a limited time.

| API | Required context | Availability |
|---|---|---|
| `GameModelRef.Item`, `Prop`, `Key`, `TryParse` | Any thread | Values need no service. Kiln resolves models through `visuals.model_ref`. |
| `Visuals.TryGetModelBounds(model, out min, out max)` | Tick thread, render data in this process | `visuals.model_ref` can identify a model even when its box is missing. Check the return value. |
| `Build.PropBounds(entity)` | Server tick and `kiln.build` | `build.prop_model_bounds` covers model boxes. Individual models may be missing. |
| `Build.PropColliderBounds(entity)` | Server tick and `kiln.build` | `build.prop_collider_bounds` reads template shapes on hosts and dedicated servers. |
| `Build.PropsOverlapping(min, max, extent = Model, filter = Placed)` | Server tick and `kiln.build` | `build.props_overlap` for models or `build.props_overlap_collider` for colliders. Both need `queries.collider_residency` to check coverage. |
| `CreatureAttachments.List` and `TryList` | Server tick | `visuals.creature_attachments` requires a slot catalog, model data and verified entity lifetimes. |
| `CreatureAttachments.ListForHiding` and `CreatureAttachment.Hide` | Server tick | `visuals.attachment_visibility` checks the child and parent. The viewing Kiln client needs `visuals.attachment_draw`. |

## Limits

There is no physics ray against colliders. A box or a resident cell never proves collision, placement clearance or a clear line of sight. Hiding a visual leaves combat, item drops and the game's own visibility state alone.

## Sides

A host reads the running server world. The menu and a joined client have no authoritative world. A dedicated server can measure collider boxes. It lacks cooked render models, so model boxes and visibility are unknown, model overlaps are incomplete and rigid attachment enumeration is unavailable. It can use `ListForHiding` because the client checks the model at draw time. An older native service can still support its original calls. New calls that need a missing table member report unavailability.

## Cost

Use these queries on demand. Both prop calls walk all loaded entities to connect parts with their parents. A smaller selection reduces the number of matches, but the walk still covers the whole world. Use one overlap query per region. Each attachment call checks both slot components across the entity map using Kiln's bounded world lookup. If either scan fails or the world service lacks this lookup, the attachment list is unavailable. Choose one creature before calling. If the initial buffers fill, a query may repeat the walk. Results are snapshots and can change between calls.

## Model boxes

Positions are in world metres. Y points up. A `WorldAabb` includes both corners, and touching faces, edges or corners intersect. Each part's local model box is scaled on its own axes, rotated and translated using that part's world transform. The result encloses all eight transformed corners of every loaded part. Hidden parts still contribute their boxes.

`PropBounds` returns null for a missing entity, player, creature, pet, farm animal, NPC, active projectile, animal bait, or a child attachment of one of those (standalone building props placed by a player in the current session are measured as their own top-level prop, not as player attachments). For a returned `PropGeometry`, interpret `Model` together with `ModelKnown`.

| ModelKnown | Model | Meaning |
|---|---|---|
| true | Box | Bounds of the loaded model parts |
| true | null | No model extent |
| false | null | Missing evidence. Read `Reason`. |

`HasVisibleModel` describes first-LOD model geometry and the known hide flag, independent of camera position or occlusion. An indexed mesh with missing vertices or an invalid material reference leaves the model unknown. Visibility can also be unknown when the box is known. `Parts` counts the measured entities.

## Collider boxes

`Build.PropColliderBounds(entity)` and `Build.PropsOverlapping(min, max, PropExtent.Collider)` use each loaded part's current world position, rotation and uniform collider scale. Kiln encloses the template's enabled root boxes, spheres, capsules and cylinders, including trigger shapes. The box can include gaps between parts. It describes authored geometry and cannot tell which shapes are registered or blocking at this instant. `PropColliderBounds` returns null for a missing entity, player, creature, pet, farm animal, NPC, active projectile, animal bait, or a child attachment of one of those.

Read `Collider` when `ColliderKnown` is true. A null box then means every part lacks shapes. Missing data, shapes on a slot other than the root or in several modes, a disabled or unrecognized shape, or an unreadable part leaves the extent unknown. See `Reason` for details. A collider request leaves `ModelKnown` false and `HasVisibleModel` null. A model request leaves `ColliderKnown` false.

Kiln keeps a template's shapes between calls while the template's data stays the same. A collider request reads only the templates it has not met since the world started and those edited since. It still examines every loaded entity.

## Overlaps

Pass finite corners in either order. The default compares model boxes of placed props. The filter follows `Build.Props` (living creatures, pets, farm animals, NPCs, active projectiles, animal bait and player attachments are excluded under every filter; loose pickups and expiring `LifeTime` entities are excluded under every filter except `All`; `Placed` also excludes `DoNotSave` entities; legitimate props such as session-placed building props and animal feeders in `TemplateFamily.Container` are preserved). A giant prop can reach into the selection from outside it. When the server can track entity lifetimes, replacing a measured root or child during the read leaves that prop undecided. Results are sorted by entity id. Use one overlap call for a region because each call examines the loaded entities. One pass returns up to 1,024 matches; more need a second one.

`Matches` retains known hits even when `Complete` is false. `Scanned` counts candidates and `Undecided` counts unresolved candidates. `Complete` concerns the loaded prop set and requires coverage of the query cells. It cannot rule out an unloaded giant whose origin is elsewhere. Check `Reason` for missing evidence. Neither a model box nor a resident cell establishes collision or clearance.

A collider query can decide one kind of unknown prop by distance. Some templates have shapes Kiln can read but not place: they hang on a slot other than the root (the secret bookshelf doors), or there are several modes. Such a part can reach 10 m plus the furthest point of its shapes, times its largest scale, on each axis from its own position. Kiln takes the box around that reach and the prop's other parts. If the box misses the query, the prop is no match and does not make the answer incomplete. If the box meets the query, the prop is undecided. It is never a match, and `PropColliderBounds` still reports it as unknown. Every other unknown leaves the query incomplete wherever the prop stands, and so does every unknown in a model query.

## Creature attachments

`List` returns separate rigid visual children of the specified creature or NPC, sorted by child id. Each snapshot names its `Parent`, slot label `Point`, live `Model` and `DisplayName`. A label is for display and grouping. Rigid props can include lanterns. Combat helpers and skinned body parts are excluded. Geometry baked into the body has no separate attachment. A successful empty list only means there are no qualifying separate children.

`List` throws `ArgumentException` for an absent, stale or invalid creature and `KilnUnavailableException` for missing evidence. `TryList` returns false and a reason for these cases. Both require the tick thread. Neither changes the original child, its visibility, combat or drops.

### Timed visibility

`ListForHiding(creature)` returns independent visual candidates in child ID order. It accepts a child's own animated model, checks the slot target and excludes combat helpers. A dynamic model can have no `Hide` component. A dedicated server can check the model reference alone. An empty list means no matching child was found. Failure to read the required evidence throws `KilnUnavailableException`.

Call `attachment.Hide(duration)` from mod code on the server tick. The duration must be positive. It runs in elapsed real time, rounded up to milliseconds. The returned `IDisposable` can release the request early from any thread. Overlapping requests last until the last one ends. The server rechecks each active attachment between steps. A changed slot, reparenting, lost identity, world change, expiry or owner unload ends the corresponding request.

The server publishes changes at the next service tick and refreshes active sets every half second. A host applies its own set directly. Ready peers with the optional `kiln:attachments` channel receive complete, ordered snapshots, including after joining. Each client grant lasts at most two seconds from receipt without a refresh. A missed clear or network delay can briefly extend the effect. A joining client has no copy of the server's lifetime ledger. It checks the local world, child, parent, template and displayed model. An identical replacement before the next server update can briefly share the effect. Clients without Kiln or the requisite draw support see the game's normal model.

The original native table through `creature_attachments` is 96 bytes. Check for 120 bytes before reading `creature_drawables`, `attachment_current` and `hide_attachments` on v2. The [renderer evidence](../../re/models.md#temporary-visibility-of-independent-attachments) is static. Live draw and restore still need confirmation.

## Model references

`GameModelRef.Item(itemId)` selects an item's icon model. A held or dropped item may look different. `GameModelRef.Prop(propKey)` takes the exact case-sensitive template name, up to 127 UTF-8 bytes. Creation validates the key. Consumers resolve the resource when needed.

Since 0.2.0-dev.33.7, `Visuals.TryGetModelBounds` measures a portable reference before placement. It returns two local corners in metres relative to the model pivot, with Y up. It reads the current model resource and excludes child models, animation and colliders. Ask when the selection changes. Rotation or movement alone can reuse the local box. Refresh the measurement if a mod replaces the model.

Both outputs are zero on failure. This includes empty, missing or unreadable geometry, live references, older services and a dedicated server without render data. A hosting or joined client with the resource can draw a preview. The server still checks placement using its own rules.

Portable references round-trip through `Key` and `TryParse` as `item:0x1234abcd` or `prop:Prop_Lantern_01`. The default is `None`. A live reference is bound to one child incarnation in one server world session. It expires on replacement or world change. Never serialize or send it. `TryParse("live")` fails.

Use each result's `DisplayName` for labels, and `GameModelRefKinds.DisplayName` or `PropExtents.DisplayName` for the enums.

# Prop geometry and creature attachments

These APIs return read-only snapshots. The [modding example](../modding/prop-geometry-and-attachments.md) lists props and inspects rigid attachments.

| API | Required context | Availability |
|---|---|---|
| `GameModelRef.Item`, `Prop`, `Key`, `TryParse` | Any thread | Values need no service. Kiln resolves models through `visuals.model_ref`. |
| `Build.PropBounds(entity)` | Server tick and `kiln.build` | `build.prop_model_bounds` covers model boxes. Individual models may be missing. |
| `Build.PropsOverlapping(min, max, extent = Model, filter = Placed)` | Server tick and `kiln.build` | `build.props_overlap` also needs `queries.collider_residency` to check coverage. |
| `CreatureAttachments.List` and `TryList` | Server tick | `visuals.creature_attachments` requires a slot catalog, model data and verified entity lifetimes. |

## Not in this release

These APIs only read. There are no collider boxes, no physics ray against colliders and no way to hide, show or change a creature's attachment. `PropExtent` has one value, `Model`. `CreatureAttachments` lists children and cannot change them. A model box or a resident cell never proves collision, placement clearance or a clear line of sight.

## Sides

A host reads the running server world. The menu and a joined client have no authoritative world. A dedicated server lacks cooked render models. Its prop boxes and visibility are unknown, overlaps are incomplete and attachment enumeration is unavailable. An older native service can still support its original calls. New calls that need a missing table member report unavailability.

## Cost

Use these queries on demand. Both prop calls walk all loaded entities to connect parts with their parents. A smaller selection reduces the number of matches, but the walk still covers the whole world. Use one overlap query per region. Each attachment call checks both slot components across the entity map using Kiln's bounded world lookup. If either scan fails or the world service lacks this lookup, the attachment list is unavailable. Choose one creature before calling. If the initial buffers fill, a query may repeat the walk. Results are snapshots and can change between calls.

## Model boxes

Positions are in world metres. Y points up. A `WorldAabb` includes both corners, and touching faces, edges or corners intersect. Each part's local model box is scaled on its own axes, rotated and translated using that part's world transform. The result encloses all eight transformed corners of every loaded part. Hidden parts still contribute their boxes.

`PropBounds` returns null for a missing entity, player, creature, pet, farm animal, NPC, active projectile, animal bait, or a child attachment of one of those. For a returned `PropGeometry`, interpret `Model` together with `ModelKnown`.

| ModelKnown | Model | Meaning |
|---|---|---|
| true | Box | Bounds of the loaded model parts |
| true | null | No model extent |
| false | null | Missing evidence. Read `Reason`. |

`HasVisibleModel` describes first-LOD model geometry and the known hide flag, independent of camera position or occlusion. An indexed mesh with missing vertices or an invalid material reference leaves the model unknown. Visibility can also be unknown when the box is known. `Parts` counts the measured entities.

## Overlaps

Pass finite corners in either order. The default compares model boxes of placed props. The filter follows `Build.Props` (living creatures, pets, farm animals, NPCs, active projectiles and animal bait are excluded under every filter; loose pickups and expiring `LifeTime` entities are excluded under every filter except `All`; `Placed` also excludes `DoNotSave` entities; legitimate props such as animal feeders in `TemplateFamily.Container` are preserved). A giant prop can reach into the selection from outside it. When the server can track entity lifetimes, replacing a measured root or child during the read leaves that prop undecided. Results are sorted by entity id. Use one overlap call for a region because each call examines the loaded entities.

`Matches` retains known hits even when `Complete` is false. `Scanned` counts candidates and `Undecided` counts unresolved candidates. `Complete` concerns the loaded prop set and requires coverage of the query cells. It cannot rule out an unloaded giant whose origin is elsewhere. Check `Reason` for missing evidence. Neither a model box nor a resident cell establishes collision or clearance.

## Creature attachments

`List` returns separate rigid visual children of the specified creature or NPC, sorted by child id. Each snapshot names its `Parent`, slot label `Point`, live `Model` and `DisplayName`. A label is for display and grouping. Rigid props can include lanterns. Combat helpers and skinned body parts are excluded. Geometry baked into the body has no separate attachment. A successful empty list only means there are no qualifying separate children.

`List` throws `ArgumentException` for an absent, stale or invalid creature and `KilnUnavailableException` for missing evidence. `TryList` returns false and a reason for these cases. Both require the tick thread. Neither changes the original child, its visibility, combat or drops.

## Model references

`GameModelRef.Item(itemId)` selects an item's icon model. A held or dropped item may look different. `GameModelRef.Prop(propKey)` takes the exact case-sensitive template name, up to 127 UTF-8 bytes. Creation validates the key. Consumers resolve the resource when needed.

Portable references round-trip through `Key` and `TryParse` as `item:0x1234abcd` or `prop:Prop_Lantern_01`. The default is `None`. A live reference is bound to one child incarnation in one server world session. It expires on replacement or world change. Never serialize or send it. `TryParse("live")` fails.

Use each result's `DisplayName` for labels, and `GameModelRefKinds.DisplayName` or `PropExtents.DisplayName` for the enums.

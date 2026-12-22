# Drive a creature and attach a prop

Use the creature-control lease for movement and an attachment handle for a relation. A mod can use either by itself.

## Check the running server

Check `world.entity_incarnation` and the capability for the operation in the current world. Kiln tracks when a body appears and retires so that an old command cannot reach a new body with the same numeric ID. Capture a fresh key after a respawn or world change. `OwnedEntityRecords.Restore` also needs a build that can keep temporary bodies out of the world save. Since 0.2.0-dev.33.20 this includes client builds 27234833 and 27410447 when hosting or playing alone. Keep the record if you see `OwnedTransientSpawnUnavailable` or `OwnedLifetimeUnverified`. [Attachments](../services/attachments.md) · [Creature control](../services/creature-control.md) · [Owned body restoration](../services/character-data.md#restoring-the-body)

Since 0.2.0-dev.33.21, ground seats can carry players by default. Since 0.2.0-dev.33.28 they can
[fly on a creature](../services/ride-seats.md#flying-on-a-creature-since-020-dev3328); `"riding": {"playerFlight": false}` turns
that off. Server owners can turn player carry off with `"riding": {"playerCarry": false}` in `kiln/kiln.json` and a restart.
Check `Capabilities.Is("attachments.player")` before offering a seat. Wait for `Active` before starting a pose or camera.

## Drive an unseated actor

Run `dotnet build -c Release` in the CreatureControlSample directory and deploy the sample to a disposable server. On a server reporting `creature_control.ground` available, join as an administrator, stand by a clear stretch of ground and run `/stroll`. The sample spawns a temporary sabertooth four metres to the east, drives it east at its configured walk speed for 45 server steps, lets its feed expire, releases the lease and removes the body. The command reports the measured horizontal distance and the lease result. [Sample project](../../../mods/samples/CreatureControlSample/CreatureControlSample.csproj) · [ScriptedStroll.cs](../../../mods/samples/CreatureControlSample/ScriptedStroll.cs)

**Research run.** Stock dedicated executable 27054986, Kiln baseline `9ac714c1` with research ground-drive overlay `eb892e08`, and sample source `468e78f6`. The body moved 0.70 m in the final run and the lease released.

The complete example checks the build and captures the body's `EntityRef` before requesting control. It asks for `ControlRole.PetFollow` because that grants input under a temporary base lease. Its script chooses the motion. It waits for `CreatureControl.WaitActive` after admission and gives up the lease if that wait fails. Every command uses a fresh `CreatureControl.Inspect` result.

```csharp
var walkEast = new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Walk);
if (CreatureControl.Inspect(lease) is { CanDrive: true } authority)
{
    var queued = CreatureControl.DriveGround(authority, walkEast);
    if (queued != GroundDriveResult.Queued) Log.Warn($"Ground drive declined ({queued})");
}
```

`Move` and `Look` are world X/Z vectors. `Move` is clamped to unit length. `Look = Vector2.Zero` preserves facing input. `GroundGait` selects the body's configured movement speed. The command applies for one update. When the lease still owns input and you skip a refresh, Kiln supplies neutral movement on the next update. The body can coast. Releasing revokes drive permission immediately and completes after the broker restores or hands off the body. [Creature control](../services/creature-control.md)

## Fly an authored creature

**Build availability.** Since 0.2.0-dev.33.20, scripted flight without a rider can run on dedicated servers and in hosted and solo worlds. Check `creature_control.flight` in the current world. Kiln checks entity lifetime tracking every server step.

Since 0.2.0-dev.33.28 [controlled landing](../services/creature-control.md#controlled-landing) is available: known shapes, terrain and buildings are checked, but a shape the game hasn't registered yet isn't seen ([why](../../re/collider-registration.md)). Check `creature_control.flight.landing` before choosing a flight route, and offer `SafeFall` to a rider when a landing isn't possible.

[Paperwing](../../../mods/samples/Paperwing/PaperwingMod.cs) uses a six-joint rig made by [a Python script](../../../mods/samples/Paperwing/make-paperwing.py). Its [block definition](../../../mods/samples/Paperwing/blocks/paperwing.json) has two creatures on one body: `paperwing` connects five animation roles to the native flying controller and flies a route by itself, and `paperwing-mount` is a ground creature (its `ai` is the vukah's) that can [fly](npc-blocks.md#flying-creatures): it picks its own looks and carries a player. The wings have independent joints, and the takeoff clip supplies root motion.

The source package includes the glTF, blocks and cook recipe. The first command below is optional. It regenerates the checked-in model after edits to the generator. Run the cook from the repository root with a disposable copy of the game data and use matching cooked content on the server and Kiln clients.

```sh
python3 mods/samples/Paperwing/make-paperwing.py
python3 tools/animcook/animcook.py --game /path/to/game-data recipe mods/samples/Paperwing/assets/cook.json --update-manifest
dotnet build mods/samples/Paperwing -c Release
```

An in-game administrator can run `/paperwing ride` beside a level clearing to mount it: Sprint and Jump take off at a run, you steer by looking, Jump lands, Sneak and Jump lets go in the air without fall damage, and holding Sneak on the ground gets you off. `/paperwing sky` carries you 80 m up, hovers there and asks the game to save the world, and `/paperwing off` takes the mount away ([MountFlight.cs](../../../mods/samples/Paperwing/MountFlight.cs)). `/paperwing hover` (the default) or `/paperwing momentum` fly a route with no rider. The sample probes 5 m along world +X from the administrator. The voxel ray only locates a possible floor. The full placement check must also clear the wing span, body depth and height. A blocked or unloaded site can fail that check.

The route modes require `creature_control.flight` and `creature_control.flight.landing`. One temporary, unmounted Paperwing takes off from the ground under a single `PetFollow` grant. The [route check](../../../mods/samples/Paperwing/FlightRun.cs) requires at least 0.5 m of climb after becoming airborne, then a leg along +X and a turn toward +Z. A diagonal drift fails. The command reports success only after the controller confirms supported ground contact. It stops if the administrator leaves or the original control grant expires. On exit it releases that lease and removes the temporary body if its spawn serial still matches.

The automated checks cover the rig, mesh winding, animation roles, the flying math, command policy and cleanup. Takeoff, steering, touchdown and the look of the rider still need confirmation in a game client.

## Attach a cosmetic prop to a joint

In the CreatureBlocks sample's directory, run `python3 make-creature.py --game /path/to/disposable-game-data` to generate the source mesh and cook it. Run `dotnet build -c Release`, deploy the sample and use the same authored content on the players' Kiln clients. On a server reporting `attachments.slot` available, run `/jointprop` as an administrator on clear ground. The command spawns its own Stoneling and one temporary Twigs pickup as the badge. Use a noninteractive prop for a package that must prevent pickup. [CreatureBlocks project](../../../mods/samples/CreatureBlocks/CreatureBlocks.csproj) · [JointPropDemo.cs](../../../mods/samples/CreatureBlocks/JointPropDemo.cs)

**Research run.** Stock dedicated executable 27054986, Kiln baseline `9ac714c1` with research World overlay `ecec4914`, and sample source `468e78f6`. The server confirmed the live Chest relation and the example removed both transients. Client joint rendering still needs observation.

The sample's body maps its `Chest` slot to the authored `chest` joint. The named point gives the joint a local offset at body scale 1.

```json
{
  "slots": { "Chest": "chest" },
  "attachmentPoints": [
    { "name": "badge", "slot": "Chest", "offset": [0, 0.15, 0.45] }
  ]
}
```

Read `creature.AttachmentPoints["badge"]` from the compiled `CreatureHandle`. The example spawns from that same handle to use the point's graph and skeleton. Verify the live rig when attaching to a body supplied by another mod. Live slot initialization is separate from having a matching cooked graph. Capture both `AttachmentEntity` keys in the current world. A pending result still needs `handle.Current.Status == AttachmentStatus.Active` before you report success.

```csharp
// Resolve once for the current build when preparing this attachment.
if (GameTypes.Find("keen::AttachmentSlot") is not { Kind: GameTypeKind.Enum, Size: 1 } slots ||
    slots.EnumValues.Count != slots.FieldCount) return;
var slotName = point.Slot.ToString();
byte? resolved = null;
foreach (var (name, value) in slots.EnumValues)
{
    if (name != slotName) continue;
    if (resolved.HasValue || value is < 0 or >= 36) return;
    resolved = (byte)value;
}
if (resolved is not { } serverSlot) return;

var offset = new AttachmentOffset(point.OffsetMetres(parentScale), Quaternion.Identity);
var relation = new AttachmentRelation(parent, prop, AttachmentTarget.Point(serverSlot),
    offset, InheritScale: false);
var pending = Attachments.Attach(relation);
if (!pending.Ok) Log.Warn($"Badge attachment declined ({pending.Reason})");
```

`point.Slot` uses [Kiln's stable slot IDs](../services/vfx.md#attachment-slot-mapping-since-020-dev3215). `AttachmentTarget.Point` takes the running server's slot number. A direct cast assumes the two numberings agree. Skip the attachment if the name cannot be resolved uniquely.

`parentScale` is the current uniform body scale. Multiply the point offset once through `OffsetMetres`. The animated point supplies a unit-scale frame, so the prop keeps its own scale. The engine applies the relation as it updates the parent. Keep the handle and request `End()` on teardown. Despawning an endpoint also forces teardown. The sample owns both transient entities and removes them on completion or unload. [Named attachment points](npc-blocks.md#named-attachment-points) · [Attachments](../services/attachments.md)

## A creature interaction from offer to cleanup

1. Register your offer on the authoritative server tick. Keep offers tied to a specific live body and decide who can use it in the callback. One live Kiln offer fits on each entity. A stock interactable can take precedence.
2. For a ground root seat, use `RideSeats.Board` from the offer callback. It reserves the seat and checks the exact player's eligibility, range and current body. It owns the ride's ground lease, input, action hold and attachment, and requires qualified rider protection and recovery before carrying the player. A stand-alone mover can skip boarding and own a ground lease directly.
3. Keep the returned `RideSessionId`. `Boarding` is an admission. Read `RideSeats.Inspect` until it is `Active` before starting the presentation you own. An attachment for a cosmetic prop has its own handle and teardown.
4. For a creature with authored speed gaits, call `creature.StartGaits(rideId)` once the seat is active. This uses the seat's current ground authority and stops when the seat leaves active control. The method returns null when the block declares no speed gaits. For a separate scripted ground lease, feed fresh samples yourself and use `creature.StartGaits(lease)`. Reacquire after a reconnect or handoff. Each login and body spawn has its own identity.
5. Call `RideSeats.End` once and inspect the result. A ground seat needs no landing spot. A watch can veto the request. When the ride ends, clear the pose and view and restore or remove the offer. The mount can resume its usual AI. See [getting off](../services/ride-seats.md#getting-off). A mount that flies adds `RideSeats.TakeOff`, `Land` and `ReadFlight` to the same ride; see [flying on a creature](../services/ride-seats.md#flying-on-a-creature-since-020-dev3328).

## Units in the pack

| Setting | Unit and frame |
| --- | --- |
| `body.scale` | Uniform multiplier applied to the authored body. `1` preserves source size. |
| `body.size`, `colliders`, `attachmentPoints[].seat` | Authored metres. Seat radius and full capsule height describe a rest-pose clearance check. Movement collider, navigation size and render bounds describe different geometry. |
| `attachmentPoints[].offset` | Unscaled joint-local metres on X/Y/Z. The cooked joint supplies its own orientation. |
| `AttachmentOffset.Position` | Local metres. Select the root or animated point explicitly. Supply a finite unit quaternion for `Orientation`. |
| `visualBounds` | Unscaled render extents in body-local metres. Supply scale when framing a live body. The bounds exclude collision and terrain queries. |
| `animation.gaits[].enterAt` and `leaveBelow` | Horizontal metres per second. List the bands in ascending order and give each its own lower exit threshold. Measure over game time and clear the speed history after repositioning or a control handoff. |
| Camera distance and height | Absolute metres. `Camera` follows sampled transforms. Calibrate clipping and blend timing separately from body navigation. |

## Compatibility and failures

| Operation | Before asking | What to do on refusal |
| --- | --- | --- |
| Script a ground body | `creature_control` and `creature_control.ground` on the authoritative server. A near, ready actor with ground locomotion data. | Check `Capabilities.Why("creature_control.ground")` and skip setup if unavailable. A Pending or Preempted lease grants no drive permission. On `UnsupportedBody` or `Unavailable`, stop feeding input and release. On `NoAuthority`, read the current snapshot and resume only after a new active transition. |
| Attach a prop to the root | `attachments.root` and two live entity keys. Root carry inherits scale. | Skip setup if the capability is unavailable. Recheck stale keys or occupied relations. Get explicit scale consent from the prop's author. |
| Attach a prop to an animated point | `attachments.slot`, a live initialized slot on the expected cooked rig and a nonplayer child. | Skip setup if the capability is unavailable. `PointUnavailable` can mean initialization is pending. Retry briefly with the same live keys. Recook a mismatched rig or choose another valid point. |
| Restore a saved owned body | A current owned record, transient spawn and lifetime support, and full placement clearance on the authoritative server, or registered-collider clearance while collider registration is unqualified ([Owned body restoration](../services/character-data.md#restoring-the-body)). | Keep the record if transient spawning or lifetime checks are unavailable. Retry pending placement when the destination is loaded. |
| Carry or recover a player | Qualified rider protection, movement hold and recovery for the world and placement. | `RideReason.ProtectionUnavailable` means the seat did not have qualified protection or recovery. `RideReason.ActionsUnavailable` means the action hold could not be confirmed. Direct attachment reports `AttachmentReason.GuardUnavailable` when the rider safety provider is unavailable. |
| Publish custom offer text | The clients must know the current verb text through their supported content channel, with content sync enabled. | Preserve a stock verb for a pack with no custom text requirement. A removed or replaced offer needs its current ID and live target checked when accepted. |
| Show a pose, cooked graph or camera view | Match the required mod and boot content on the relevant clients. Check the camera capabilities for the requested endpoint. | Keep the stock view when the client declines an optional camera profile. A required cooked graph is a pack admission condition. |

Declare `"side": "both"` and `"clients": "mod"` in a riding pack and distribute the same mod and cook inputs. The dedicated server can verify control, relation state, range and cleanup. Seeing the joint motion, prompt, pose and view requires a real client. Check hosted and joined play and ask a joined observer to confirm what they see. [Client requirements](manifest.md#clients) · [Riding observations on server 27054986 and client 27063612](../../re/current-build-riding.md)

## Migrate an existing mod

- **Pets.** Keep acquisition, saved pet records, follow orders and dismissal on the [Pets API](pets.md). The pet system already owns its normal control lease. Use an eligible higher role for a temporary control handoff. Wait for its new transition and let Pets resume when it is released. Avoid a second owner taking over the same base role.
- **Offers.** Keep the [Offers API](offers.md) callback and its target entity. Add the interaction on the creature itself and handle the refusal reason. Use a stock verb by passing `text: null`. Custom text belongs to the offer on that entity and is shared by its viewers. Use `Remove` before adding a different label and wait for the next offer to become active.
- **Camera.** Keep a [camera lease](../services/camera.md) for the current driver or observer. Use `SetLocal` for that client's own visual or `Set` for the qualified remote endpoint. Recompute an authored bounds profile when body scale changes and end the view on teardown. Camera changes leave aim and server movement under their separate controls.

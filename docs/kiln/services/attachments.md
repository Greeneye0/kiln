# Entity attachments

For a model that only needs to follow a joint, see [creature visuals](../modding/creature-attachments.md).

`Kiln.World` exposes `Attachments` on the server tick for mods that need an entity to follow another entity's transform. The engine applies root carry during its own attachment program. Kiln owns admission, generation checks, updates, and teardown. Check the `attachments.root` capability before using root carry.

The [creature author guide](../modding/controlled-creatures.md#attach-a-cosmetic-prop-to-a-joint) shows a named-point prop example, the capabilities it needs, and the revision used for its research run.

Capture both endpoints in the active server world with `Attachments.Capture`. The key makes a later relation specific to that world session and entity generation. A player's key also includes that incarnation of the login. Capture again after a respawn, a reconnect or a world change.

Both root and point attachments require Kiln to track the lifetime of each endpoint. Check `world.entity_incarnation` in the running world. When Kiln cannot distinguish the original body from a new spawn that reused its ID, capture and attachment are unavailable.

```csharp
if (!Attachments.RootAvailable) return;
if (Attachments.Capture(EntityRef.Of(carrier)) is not { } parent ||
    Attachments.Capture(EntityRef.Of(prop)) is not { } child) return;

var relation = new AttachmentRelation(parent, child, AttachmentTarget.Root,
    new AttachmentOffset(new Vector3(0, 1.4f, 0), Quaternion.Identity), InheritScale: true);
var start = Attachments.Attach(relation);
if (start.Handle is { } handle)
{
    // Keep this handle and check Current on subsequent server ticks.
}
```

A root applies the parent rotation to the offset in metres and composes the local orientation with the parent orientation. The child inherits the parent's scale. Root carry requires explicit consent to that scale because it overwrites the child's transform. A direct teleport of an attached creature can be overwritten during carry. A teleported player leaves the seat instead (since 0.2.0-dev.33.28): the relation ends with `Voluntary` and they arrive. The relation is transient. Offsets beyond ±1,000,000 m per axis (up to ±2^31 m) and tables past 1,024 links or 256 watches warn once and proceed ([limits](../modding/limits.md#known-to-work-and-above-it)).

An accepted `Attach` returns a handle immediately. Wait for `AttachmentHandle.Current` to show `Active` or for the `Attached` notice from `Attachments.Watch`. Dispose the watch on the tick thread when finished.

- `Update` proposes a new offset on the same handle. While the proposal is pending, `Current` can still show the previous offset as `Active`. Check `handle.Current.Relation.Offset` against the requested offset or wait for `Updated`.
- To reparent, call `Attach` with a new parent. Keep both handles until the proposal settles. The new handle starts `Pending` while the old one still identifies the current relation. A voluntary `End()` can return `Busy` during the change. Once the replacement succeeds, the old handle cannot detach it.

Watches can veto a planned end or attach. On reparenting they see `BeforeEnd` followed by `BeforeAttach`, and Kiln revalidates the proposal after those calls. A refused replacement leaves the current relation in place. The old relation's `FinalEnd` precedes the new handle's `Attached` notice. Actor death, despawn, disconnection, mod unload, and server-world change can force teardown. Final notices are delivered on the server tick. Teardown checks the exact child before removing the owned engine component.

Late calls (since 1.0): code of a mod that already unloaded (its own thread, a timer, an await) or of a boot mod after its
`OnBoot` captures, attaches, updates and ends nothing: `Capture` answers null, `Attach` and the handle's members a refusal
with `OwnerUnloaded`, and `Watch` a watch that never calls (disposing it does nothing). None of them throws there. The mod's
own code that Kiln still runs while it unloads, after `OnUnload`, gets what it got before 1.0: "requires a live Kiln mod
context" on the tick ("must be called on the tick thread" elsewhere).

Since 0.2.0-dev.33.21 a player can be the child of a root or point attachment. Kiln checks the exact
in-game record and provides fall protection and recovery even for direct attachment calls. A server
owner can disable player carry with `"riding": {"playerCarry": false}` in `kiln/kiln.json` and a restart.
An unqualified rider gets `GuardUnavailable`. Check `Capabilities.Why("attachments.player")` for
server-wide availability. It is pending while a world starts. Where nothing can be attached at all it is unavailable too, with
the reason of `attachments.root` (since 0.2.0-dev.33.42; before, it could say available there). A voluntary end needs no landing spot. A forced end can set the rider down
nearby. Since 1.0 a rider who gets off can walk in the next step, with no fall damage until they stand. While the creature is in the air a forced end protects the fall instead of placing them (since
0.2.0-dev.33.28). See [getting off](ride-seats.md#getting-off).

A seated player stays in their own game's prediction when they or their mount are moved far in one step and they stay
seated (since 0.2.0-dev.33.28): the server goes by where the seat holds them, not by where the move aimed.

Native callers: since 0.2.0-dev.33.28 `kiln.attachments` also has `end_as` (offset 72; the table is 80 bytes). `0` is the ordinary
end, `1` a safe fall (no fall damage until they stand, swim or hang on something; in the air a rider who is stuck in
something is placed) and `2` lets go with no protection. A
watch can veto it like `end`.

The generic reparent operation currently applies to prop and creature children.

**What a hung thing costs.** The server sends its place to every player near in each step in which it moves, about 1.8 kB/s for each
thing (measured on [hit shapes](../modding/npc-blocks.md#joint-attached-hit-shapes-since-mod-api-0280) when their place was still sent).
Give the template of a thing that shows nothing, such as a collider of your own, `omitTransformReplication: true` among its `fields` (since
0.2.0-dev.33.37, for things spawned after the change): the server moves it as before and doesn't send where it is. A thing that shows a
model or an effect needs its place on the player's side, and so does a point the player's camera locks on to.

## Server animation slots

Check `Capabilities.Is("attachments.slot")` before using `AttachmentTarget.Point(slot)`. Pass the [server slot number](../modding/controlled-creatures.md#attach-a-cosmetic-prop-to-a-joint) for a slot initialized on the live parent and set `InheritScale: false`. The child stays at unit scale. The offset is in metres in the animated joint frame. For a named body point, match its cooked graph and skeleton to the live parent and use the point's `OffsetMetres(parentScale)` conversion once. A numeric slot follows that slot on the parent. An unavailable slot refuses the request, and losing the slot after activation ends the relation.

Point attachments accept creatures, props and admitted player riders (the same admission, protection and recovery as a root). Live rider prediction and rendering at a point are not yet checked in a game client. Switching between root and point requires ending the current relation before attaching the new one. A same-kind reparent uses one checked engine write. The server exposes the current confirmed relation and its revision through a read-only native service. Client prediction, render positioning, camera and prompt behavior require separate qualification.

## Easing in

Since mod API 0.2.80 (0.2.0-dev.33.37), set `EaseIn` on a root `AttachmentRelation` before `Attachments.Attach`, just as on
[a ride seat](ride-seats.md#catching-a-falling-player). Read it back with `handle.Current.Relation.EaseIn`.
The server uses the full offset from the start. A client takes the child's last drawn position and orientation into the
current parent's frame and approaches the live offset there. The default `AttachmentCurve.EaseOut` slows to a stop.
Use `AttachmentCurve.Even` for a steady pace. Give a positive duration and a finite, nonnegative `MaxDistance` in metres.

`Attachments.ScreenArrival(child)` describes this screen. `handle.Arrival` on the server describes the child player's
own screen. Its `State` is `Waiting` until the answer, `Easing` on the way and `Seated` at the end. Check the other answers too.

- `TooFar` means the gap to the seat exceeded `MaxDistance` (16 m by default). The child sat at once.
- `NotDrawn` means a picture was missing or the attachment did not appear within a second. The game draws it as usual.
- `Unavailable` on the server covers a server point, a child without a screen, no answer, and a player with 33.x or no Kiln.
  An older server never asks, so a 1.0 screen reports `None`. Without a request there is no extra message.
- Losing the attachment interrupts the move. Its end or a world change clears the request. Nothing eases out on removal.

**Choosing `MaxDistance`.** The gap is the one on the screen, and it is longer than the reach on the server. The player's own game
has let them fall or run on for a whole round trip, and it draws the parent a little behind. With 150 ms each way, add
0.3 seconds of the child's speed and 0.15 seconds of the parent's to your reach. A reach of 4.5 m, a fall at 20 m/s and a
creature at 24 m/s make 14 m, which the default of 16 covers. Kiln does not work the number out from the parent's speed: a
limit that moves would sit the same catch smoothly on one day and at once on the next. Give a higher one for faster
bodies, a lower one where a long slide would look wrong.

A joined screen needs the request before it first draws the attachment. If the game's replication wins that race, a
picture already shown cannot be taken back. These paths have been simulated and have yet to be seen in a game.

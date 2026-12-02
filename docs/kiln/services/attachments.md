# Entity attachments

`Kiln.World` exposes `Attachments` on the server tick for mods that need an entity to follow another entity's transform. The engine applies root carry during its own attachment program. Kiln owns admission, generation checks, updates, and teardown. Check the `attachments.root` capability before using root carry.

Capture both endpoints in the active server world with `Attachments.Capture`. The key makes a later relation specific to that world session and entity generation. A player's key also includes that incarnation of the login. Capture again after a respawn, a reconnect or a world change.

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

A root applies the parent rotation to the offset in metres and composes the local orientation with the parent orientation. The child inherits the parent's scale. Root carry requires explicit consent to that scale because it overwrites the child's transform. A direct teleport of an attached child can be overwritten during carry. The relation is transient.

An accepted attach or offset update starts pending. Read `AttachmentHandle.Current` or subscribe with `Attachments.Watch` for confirmation. Dispose the watch on the tick thread when finished. A mod can update or end its own relation. It can also reparent the child by proposing a new relation. Reparenting gives the child a new handle after the engine change is verified. The previous handle records the end of the earlier relation and cannot detach its replacement.

Watches can veto a planned end or attach. On reparenting they see `BeforeEnd` followed by `BeforeAttach`, and Kiln revalidates the proposal after those calls. A refused replacement leaves the current relation in place. The old relation's `FinalEnd` precedes the new handle's `Attached` notice. Actor death, despawn, disconnection, mod unload, and server-world change can force teardown. Final notices are delivered on the server tick. Teardown checks the exact child before removing the owned engine component.

Player children use Kiln's core rider safety and recovery provider for all attachment calls. Without qualified protection and recovery, they return `GuardUnavailable`. A player relation can defer a requested end while recovery prepares a destination. The generic reparent operation currently applies to prop and creature children. `AttachmentTarget.Point` reserves the target used by named-slot authoring. Check `attachments.slot` for availability.

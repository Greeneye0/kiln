# Prop geometry and attachments

Since 0.2.0-dev.33 you can ask how much room a placed prop takes up, find the props whose model reaches into an area, and
hide a creature's held weapon or lantern for as long as you need. Contract, capability rows and edge cases:
[services/prop-geometry-and-attachments.md](../services/prop-geometry-and-attachments.md).

Use `Build`, `Creatures`, `Visuals` and `World` in your mod's `KilnServices`.

**Availability in dev.33.** Everything runs on the server world's tick: a dedicated server, or the world of a game that
hosts. Prop model boxes need the game's model data, which a **host** has and a dedicated server does not. On a dedicated
server `PropGeometry.Model` is unknown with a reason, and overlap answers are incomplete. Collider boxes and collider rays
(`queries.collider_ray`) are off on every game build for now. Check `Capabilities.Is(...)` and show
`Capabilities.Why(...)` when a row is off.

## Units and axes

Positions are world metres. **+Y is up**; X and Z are the ground plane. A `WorldAabb` is an axis-aligned box from `Min` to
`Max`. Boxes are closed, so touching faces count as overlapping. A rotated prop's box is the axis-aligned box around its
rotated model, so it is a little larger than the prop.

## Look around, then hide what a creature holds

The first command lists the props whose **model** reaches into a box around you. It is read-only and changes nothing in
the world. The second hides the weapons and lanterns of creatures within 10 m, and the third puts them back. Each hide is
a lease. Disposing it restores the attachment, and Kiln also restores everything your mod hid when the mod unloads.
`OnUnload` releases the leases anyway, so the cleanup is visible in your own code.

```csharp
using Kiln;
using System;
using System.Collections.Generic;

public sealed class Disarm : Mod
{
    // One lease per hidden attachment. Disposing a lease shows the attachment again.
    private readonly List<IDisposable> hidden = new();

    [Command("props-here", Description = "list the props whose model reaches within 4 m of you", Permission = CommandPermission.Admin)]
    private void PropsHere(CommandContext c)
    {
        if (!Build.Available) throw new CommandException($"kiln.build is off: {Capabilities.Why("kiln.build")}");
        var at = World.Position(c.Source.Player) ?? throw new CommandException("your position is not known");
        var min = new WorldPosition(at.X - 4, at.Y - 1, at.Z - 4);   // +Y is up: 1 m below your feet ...
        var max = new WorldPosition(at.X + 4, at.Y + 3, at.Z + 4);   // ... to 3 m above them
        // Model: compared by the prop's model box, never by its origin, so a long wall whose origin is far away still counts.
        var found = Build.PropsOverlapping(min, max, PropExtent.Model);
        foreach (var prop in found.Matches)
            c.Reply($"{prop.DisplayName}: {prop.Model?.DisplayName ?? "no model"}");
        // Not complete: an extent was unknown (a dedicated server has no model data) or nearby cells are not loaded.
        c.Reply(found.Complete ? found.DisplayName : $"{found.DisplayName}: {found.Reason}");
    }

    [Command("disarm", Description = "hide the weapons and lanterns of creatures near you", Permission = CommandPermission.Admin)]
    private void DisarmNear(CommandContext c)
    {
        if (!Capabilities.Is(CreatureAttachments.ListCapability))
            throw new CommandException($"attachments are off: {Capabilities.Why(CreatureAttachments.ListCapability)}");
        if (!Capabilities.Is(CreatureAttachments.VisibilityCapability))
            throw new CommandException($"hiding is off: {Capabilities.Why(CreatureAttachments.VisibilityCapability)}");
        var at = World.Position(c.Source.Player) ?? throw new CommandException("your position is not known");
        var before = hidden.Count;
        foreach (var creature in Creatures.Near(at, 10))
        {
            if (!CreatureAttachments.TryList(EntityRef.Of(creature), out var attachments, out var why))
            {
                c.Reply($"skipped {creature}: {why}");
                continue;
            }
            foreach (var attachment in attachments)
                hidden.Add(attachment.Hide());   // only this model: the creature still fights and drops loot as before
        }
        c.Reply($"hid {hidden.Count - before} attachments");
    }

    [Command("rearm", Description = "show everything this mod hid again", Permission = CommandPermission.Admin)]
    private void Rearm(CommandContext c)
    {
        var count = hidden.Count;
        ShowAll();
        c.Reply($"showing {count} attachments again");
    }

    public override void OnUnload() => ShowAll();

    private void ShowAll()
    {
        foreach (var lease in hidden) lease.Dispose();   // any thread; the restoring write follows on the next tick
        hidden.Clear();
    }
}
```

What to expect:

- `found.Matches` lists every prop known to match, even when `found.Complete` is false. `Complete` is true only when every
  nearby prop's model was known and every streaming cell within 256 m of the box was loaded on that step. Never read an
  incomplete answer as "nothing else is there".
- `PropExtent.Either`, the default, also accepts collider boxes. Collider boxes are unknown on every build today, so an
  `Either` answer is incomplete whenever some prop's model misses the box. Pass `PropExtent.Model` when you need a
  complete answer.
- For one prop you already have, use `Build.PropBounds(entity)`. `Model` null with `ModelKnown` true means the prop draws
  no model. `Model` null with `ModelKnown` false means it is unknown, and `Reason` says why. `HasVisibleModel` says
  whether the prop draws anything at all (null: not known).
- An empty attachment list is a real answer: the creature has nothing separate to hide. Its weapon, if it has one, is part
  of its own model.
- Leases compose. If two mods hide the same lantern, it comes back only when both let go, and it comes back to whatever the
  game itself wants it to be. A lease also ends by itself when the creature or the attachment despawns, so you never need
  to track deaths.
- A `CreatureAttachment` is a snapshot of one child. If the creature swaps weapons, `Hide()` on the old one throws
  `InvalidOperationException`. List the creature again.

## Collider rays

`Queries.RaycastColliders(from, to)` has its final shape: the nearest physics surface on the segment, with the owning
entity, the hit point, the surface normal facing `from`, and the distance from `from`. It is **off on every game build**
until Kiln qualifies the game's collider cast, and calling it throws `KilnUnavailableException`. Check the row before you
call it, and never treat a refusal as a clear line:

```csharp
if (Capabilities.Is("queries.collider_ray"))
{
    var ray = Queries.RaycastColliders(eye, target);
    if (ray.Ok && ray.Hit is { } hit) Log.Info($"blocked by {hit.DisplayName}");
    else if (ray.Ok) Log.Info("clear");
    else Log.Info($"unknown: {ray.Reason}");   // not clear: nothing is known
}
```

Until then, use `Build.PropsOverlapping` with `PropExtent.Model` for props, and `Queries.RaycastVoxels` for walls, floors
and the ground.

## Model references

`GameModelRef.Item(itemId)` and `GameModelRef.Prop("PropTemplateName")` name a game model. They are plain values you can
store, compare and put in JSON: `Key` gives `item:0x…` or `prop:<name>`, and `GameModelRef.TryParse` reads that text back.
`CreatureAttachment.Model` is a **live** reference to one attachment's model. It is never portable and stops resolving
when the attachment ends, so do not save it.

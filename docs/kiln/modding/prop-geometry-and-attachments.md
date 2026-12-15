# Find props and inspect creature attachments

Call these APIs on the server tick. A host reads its server world. A dedicated server can measure collider boxes but lacks model data. A joined client cannot perform either query.

Add `Build`, `Creatures`, `Spawn`, `Visuals` and `World` to your mod's `KilnServices`. These commands read snapshots and have nothing to dispose.

```csharp
using Kiln;

public sealed class InspectModels : Mod
{
    [Command("props-here", Description = "List placed props reaching this area", Permission = CommandPermission.Admin)]
    private void PropsHere(CommandContext c)
    {
        if (!Build.Available) throw new CommandException(Capabilities.Why("kiln.build"));
        if (!Capabilities.Is("build.props_overlap")) throw new CommandException(Capabilities.Why("build.props_overlap"));
        var at = World.Position(c.Source.Player) ?? throw new CommandException("Position unavailable");
        var min = new WorldPosition(at.X - 4, at.Y - 1, at.Z - 4);
        var max = new WorldPosition(at.X + 4, at.Y + 3, at.Z + 4);
        var found = Build.PropsOverlapping(min, max);
        foreach (var prop in found.Matches)
            c.Reply($"{prop.DisplayName} — {prop.Model?.DisplayName}");
        if (!found.Complete) c.Reply($"Partial result — {found.Reason}");
    }

    [Command("inspect-attachments", Description = "List rigid attachments on the nearest creature", Permission = CommandPermission.Admin)]
    private void InspectAttachments(CommandContext c)
    {
        if (!Capabilities.Is(CreatureAttachments.ListCapability))
            throw new CommandException(Capabilities.Why(CreatureAttachments.ListCapability));
        var at = World.Position(c.Source.Player) ?? throw new CommandException("Position unavailable");
        var nearby = Creatures.Near(at, 10);
        if (nearby.Count == 0) throw new CommandException("No creature within ten metres");
        if (!Capabilities.Is("identity.entities")) throw new CommandException(Capabilities.Why("identity.entities"));
        if (!CreatureAttachments.TryList(EntityRef.Of(nearby[0]), out var items, out var why))
            throw new CommandException(why);
        if (items.Count == 0) c.Reply("No separate rigid attachments");
        foreach (var item in items) c.Reply(item.DisplayName);
    }
}
```

The box extends four metres to each side, one metre below your feet and three above them. A long wall can match even when its origin is outside the area. A model box can include open space, such as a doorway. Never use this result to decide whether a placement is safe or a physics ray is clear.

For one known prop, use `Build.PropBounds(entity)`. Check `ModelKnown` before interpreting a null `Model`. For a group, make one overlap query to avoid repeated scans.

To find props on a dedicated server, check `build.props_overlap_collider` and call `Build.PropsOverlapping(min, max, PropExtent.Collider)`. Each hit carries a `Collider` world box. For one prop, call `Build.PropColliderBounds(entity)` and check `ColliderKnown`. [The build example](../services/build.md#find-props-by-their-bounds) shows how to handle an incomplete selection.

Both commands only read. Neither casts physics rays.

The second command inspects only the nearest creature because each list call scans two component maps. A creature's rigid children can include lanterns and other props. A slot label alone does not tell you what a child does. Keep live references only for their original session. For portable references use `GameModelRef.Item(itemId)` or `GameModelRef.Prop(templateName)` and save their `Key`.

## Temporarily hide a held model

For a timed disarm effect, select an independent model on the server tick. A hand slot can also hold a lantern. The example matches both the slot and a template chosen by your mod, then returns the handle so you can cancel the effect early.

```csharp
using System;
using Kiln;

public static class HeldModels
{
    public static IDisposable? HideRightHand(EntityRef creature, string templateName)
    {
        if (string.IsNullOrEmpty(templateName) || !Capabilities.Is(CreatureAttachments.VisibilityCapability)) return null;
        foreach (var item in CreatureAttachments.ListForHiding(creature))
            if (item.Point == "HandR" && item.TemplateName == templateName)
                return item.Hide(TimeSpan.FromSeconds(5));
        return null;
    }
}
```

Keep the handle until you want to release it. Disposing it immediately cancels the request. Expiry, unload and replacement of either entity also release it. Hiding changes only the appearance on supported Kiln clients. Your mod controls any combat changes separately. Models baked into the body have no separate attachment to hide.

## Preview a prop before placing it

On the mod tick thread (from `Client.Tick` or UI, schedule it with `Context.Scheduler.Post`), pass the exact template name to `Visuals.TryGetModelBounds(GameModelRef.Prop(templateName), out var min, out var max)`. Only draw the box if the call succeeds. An unavailable box can fall back to a pivot marker. A dedicated server normally has no render models.

For an oriented box, the local centre is `(min + max) * 0.5f` and the half-size is `(max - min) * 0.5f`. Scale and rotate the centre offset before adding the planned position. Give the box the same rotation and scale the half-size by the absolute scale. Centring every box on the pivot can put a standing prop halfway underground.

This preview covers the selected model. Use `Build.PropBounds` for all loaded parts after placement. Keep permission and placement checks on the server.

See [Prop geometry and creature attachments](../services/prop-geometry-and-attachments.md) for capability names, multiplayer timing and the limits of each result.

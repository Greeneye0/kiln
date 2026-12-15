// Made by tools/docs-site/snippets.py from docs/kiln/modding/prop-geometry-and-attachments.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_prop_geometry_and_attachments_1
{
    using Kiln;
#line 8 "docs/kiln/modding/prop-geometry-and-attachments.md"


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
#line default
}

namespace DocSnippets.docs_modding_prop_geometry_and_attachments_2
{
    using System;
    using Kiln;
#line 58 "docs/kiln/modding/prop-geometry-and-attachments.md"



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
#line default
}

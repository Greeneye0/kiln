// Made by tools/docs-site/snippets.py from docs/kiln/modding/prop-geometry-and-attachments.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_prop_geometry_and_attachments_1
{
    using Kiln;
    using System;
    using System.Collections.Generic;
#line 29 "docs/kiln/modding/prop-geometry-and-attachments.md"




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
#line default
}

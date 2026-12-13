// SPDX-License-Identifier: MIT
using System.Text;

namespace Kiln;

/// <summary>One existing rigid visual attachment of a creature (since 0.2.0-dev.33): a child entity the game attached to a
/// slot of the creature's rig, with a model of its own (a weapon, a lantern). Hit zones, weak spots, VFX links and parts of the
/// creature's own skinned model are never listed. An attachment names exactly the child incarnation it was listed with: after
/// that child is despawned or replaced, its live model reference expires. This snapshot is read-only.</summary>
public sealed class CreatureAttachment
{
    internal readonly VisualsNative.AttachmentData Row;

    internal CreatureAttachment(EntityRef parent, in VisualsNative.AttachmentData row, string point, string templateName)
    {
        Row = row;
        Parent = parent;
        Point = point;
        TemplateName = templateName;
        var shown = templateName.Length > 0 ? templateName : $"attachment {row.Child}";
        DisplayName = $"{shown} on {point}";
        Model = GameModelRef.Live(new EntityRef(new EntityId(row.Child), row.Incarnation), row.Session, clientWorld: false,
            displayName: shown);
    }

    /// <summary>The creature the attachment hangs on (the reference <see cref="CreatureAttachments.List"/> was given).</summary>
    public EntityRef Parent { get; }

    /// <summary>The slot on the creature's rig, as the game build's own slot catalog names it (keen::AttachmentSlot: "HandR",
    /// "HandL", "Generic03" ...). For display and grouping; it never selects another child.</summary>
    public string Point { get; }

    /// <summary>The attachment's look: a live model reference bound to this child incarnation (not portable, never saved).
    /// It stops resolving when the child ends.</summary>
    public GameModelRef Model { get; }

    /// <summary>"Visuals_Sword_01 on HandR": the child's template and its slot. Never null.</summary>
    public string DisplayName { get; }

    /// <summary>The child's template name ("" when kiln.spawn did not name it).</summary>
    internal string TemplateName { get; }

    /// <summary>The child's server entity id (Kiln-internal: a mod holds the attachment, not the id).</summary>
    internal EntityId Child => new(Row.Child);

    /// <inheritdoc/>
    public override string ToString() => DisplayName;
}

/// <summary>Lists a creature's existing rigid visual attachments (since 0.2.0-dev.33). See
/// docs/kiln/modding/prop-geometry-and-attachments.md.</summary>
public static class CreatureAttachments
{
    /// <summary>The capability row of <see cref="List"/>.</summary>
    public const string ListCapability = "visuals.creature_attachments";

    /// <summary>"Creature attachments". Never null.</summary>
    public static string DisplayName => "Creature attachments";

    /// <summary>The creature's rigid visual attachments now, ascending by child (an empty list: it has none: its weapon,
    /// if any, is part of its own model). Server (a dedicated server or the host), tick thread.</summary>
    /// <exception cref="ArgumentException">No creature: none, a stale reference, not loaded, or not a creature or NPC
    /// (players and props have no creature attachments).</exception>
    /// <exception cref="KilnUnavailableException">Kiln cannot list attachments here now (the reason says why: no server
    /// world, no entity incarnation ledger on this build, a layout or model resolver that is missing): never an empty
    /// list.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(ListCapability)]
    public static IReadOnlyList<CreatureAttachment> List(EntityRef creature)
    {
        var result = Read(creature, "CreatureAttachments.List");
        if (result.Error is { } error) throw error;
        return result.List!;
    }

    /// <summary><see cref="List"/> without exceptions for an unsupported or absent creature: false with the reason instead
    /// (an empty list and true is a valid answer: no attachments).</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(ListCapability)]
    public static bool TryList(EntityRef creature, out IReadOnlyList<CreatureAttachment> attachments, out string reason)
    {
        var result = Read(creature, "CreatureAttachments.TryList");
        attachments = result.List ?? [];
        reason = result.Error?.Message ?? "";
        return result.Error is null;
    }

    private readonly record struct Answer(IReadOnlyList<CreatureAttachment>? List, Exception? Error);

    private static unsafe Answer Read(EntityRef creature, string api)
    {
        Services.RequireTickThread(api);
        if (creature.IsNone) return new(null, new ArgumentException("EntityRef.None names no creature", nameof(creature)));
        if (creature.HasSerial && !creature.IsAlive)
            return new(null, new ArgumentException($"{creature} is gone: the reference names an earlier creature", nameof(creature)));
        var t = VisualsNative.TAttach;
        if (t == null || t->CreatureAttachments == null)
            return new(null, VisualsCaps.Off(ListCapability, VisualsNative.T == null
                ? "kiln.visuals is not loaded"
                : "kiln.visuals is older than 0.2.0-dev.33: no creature attachments"));
        var capacity = 16u;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var rows = new VisualsNative.AttachmentData[capacity];
            for (var i = 0; i < rows.Length; i++) rows[i].Size = (uint)sizeof(VisualsNative.AttachmentData);
            var list = new VisualsNative.AttachmentList { Size = (uint)sizeof(VisualsNative.AttachmentList) };
            int rc;
            fixed (VisualsNative.AttachmentData* p = rows)
                rc = t->CreatureAttachments(creature.Id.Value, p, capacity, &list);
            if (rc == VisualsNative.ErrWrongThread)
                return new(null, new InvalidOperationException($"{api} runs on the tick thread"));
            if (rc != VisualsNative.Ok)
                return new(null, ServiceCaps.Unavailable(ListCapability, $"kiln.visuals refused the list ({rc})"));
            if (list.Ok == 0)
            {
                var why = VisualsNative.AttachReasonText(list.Reason);
                return list.Reason is VisualsNative.AttachNotFound or VisualsNative.AttachNotACreature
                    ? new(null, new ArgumentException($"{creature}: {why}", nameof(creature)))
                    : new(null, ServiceCaps.Unavailable(ListCapability, why));
            }
            if (list.Total > capacity)
            {
                capacity = list.Total;  // more children than rows: ask again with room for all of them
                continue;
            }
            var found = new CreatureAttachment[list.Total];
            for (var i = 0; i < found.Length; i++)
            {
                var row = rows[i];
                found[i] = new CreatureAttachment(creature, row, Text(row.Point, 32), Text(row.TemplateName, 128));
            }
            return new(found, null);
        }
        return new(null, ServiceCaps.Unavailable(ListCapability, "the creature's children kept changing while they were listed"));
    }

    internal static unsafe string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return n == 0 ? "" : Encoding.UTF8.GetString(p, n);
    }
}

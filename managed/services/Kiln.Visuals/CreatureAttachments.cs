// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kiln;

/// <summary>A snapshot of an independent attachment on a creature's rig. The live model reference expires
/// when this child is despawned or replaced. Since 0.2.0-dev.33.3.</summary>
public sealed class CreatureAttachment
{
    internal readonly VisualsNative.AttachmentData Identity;

    internal CreatureAttachment(EntityRef parent, in VisualsNative.AttachmentData row, string point, string templateName)
    {
        Identity = row;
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

    /// <summary>The game's slot label on the creature's rig, such as "HandR" or "Generic03".
    /// Use it for display and grouping only.</summary>
    public string Point { get; }

    /// <summary>The child's template name when the game supplies it, otherwise an empty string.
    /// Use this with <see cref="Point"/> to distinguish different attachments on the same slot.</summary>
    public string TemplateName { get; }

    /// <summary>The attachment's look: a live model reference bound to this child incarnation (not portable, never saved).
    /// It stops resolving when the child ends.</summary>
    public GameModelRef Model { get; }

    /// <summary>"Visuals_Sword_01 on HandR": the child's template and its slot. Never null.</summary>
    public string DisplayName { get; }

    /// <summary>Asks matching Kiln clients to hide this attachment for the given real time. Call on the
    /// server tick with an attachment from <see cref="CreatureAttachments.ListForHiding"/>. Dispose to release
    /// early. Requests compose and end on mod unload or replacement of either entity. Combat is unchanged.</summary>
    /// <remarks>The next service tick publishes changes. A joined client needs the optional
    /// <c>kiln:attachments</c> channel and a supported renderer. The game still controls its own visibility.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The duration is zero or negative.</exception>
    /// <exception cref="InvalidOperationException">Wrong thread, wrong side, no active mod or a stale attachment.</exception>
    /// <exception cref="KilnUnavailableException">The visibility service is unavailable.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(CreatureAttachments.VisibilityCapability)]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public IDisposable Hide(TimeSpan duration) =>
        VisualsRuntime.HideAttachment(this, duration, Assembly.GetCallingAssembly());

    /// <inheritdoc/>
    public override string ToString() => DisplayName;
}

/// <summary>Lists a creature's existing visual attachments (since 0.2.0-dev.33.3). See
/// docs/kiln/modding/prop-geometry-and-attachments.md.</summary>
public static class CreatureAttachments
{
    /// <summary>The capability row of <see cref="List"/>.</summary>
    public const string ListCapability = "visuals.creature_attachments";

    /// <summary>Server discovery and timed visibility requests for independent attachment models.</summary>
    public const string VisibilityCapability = "visuals.attachment_visibility";

    /// <summary>Independent slot children with a dynamic model, including children with their own animation.
    /// Runs on a host or dedicated server. Can never select a part baked into the creature's own model.</summary>
    /// <remarks>Scans two whole-world component maps. Query on demand and select the intended slot and model.
    /// A candidate can be hidden only while a matching model is drawn on a supported Kiln client.</remarks>
    /// <exception cref="ArgumentException">The creature reference is missing, stale or names another kind of entity.</exception>
    /// <exception cref="KilnUnavailableException">The server cannot supply a complete list.</exception>
    /// <exception cref="InvalidOperationException">Called outside the tick thread.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(VisibilityCapability)]
    public static IReadOnlyList<CreatureAttachment> ListForHiding(EntityRef creature)
    {
        var result = Read(creature, "CreatureAttachments.ListForHiding", drawables: true);
        if (result.Error is { } error) throw error;
        return result.List!;
    }

    /// <summary>"Creature attachments". Never null.</summary>
    public static string DisplayName => "Creature attachments";

    /// <summary>Independent rigid attachments in ascending child order, on the hosted server world's tick thread.
    /// An empty result says nothing about baked-in meshes. Dedicated servers lack the required model data.</summary>
    /// <remarks>Searches two whole-world component maps per creature. Use on demand.</remarks>
    /// <exception cref="ArgumentException">No creature: none, a stale reference, not loaded, or not a creature or NPC
    /// (players and props have no creature attachments).</exception>
    /// <exception cref="KilnUnavailableException">Kiln cannot list attachments here now (the reason says why: no server
    /// world, no entity incarnation ledger on this build, a layout or model resolver that is missing): never an empty
    /// list.</exception>
    /// <exception cref="InvalidOperationException">Called outside the tick thread.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(ListCapability)]
    public static IReadOnlyList<CreatureAttachment> List(EntityRef creature)
    {
        var result = Read(creature, "CreatureAttachments.List");
        if (result.Error is { } error) throw error;
        return result.List!;
    }

    /// <summary><see cref="List"/> without exceptions for an unsupported or absent creature: false with the reason instead
    /// (an empty list and true is a valid answer: no attachments).</summary>
    /// <remarks>Has the same whole-world scan cost as <see cref="List"/>.</remarks>
    /// <exception cref="InvalidOperationException">Called outside the tick thread.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(ListCapability)]
    public static bool TryList(EntityRef creature, out IReadOnlyList<CreatureAttachment> attachments, out string reason)
    {
        var result = Read(creature, "CreatureAttachments.TryList");
        attachments = result.List ?? [];
        reason = result.Error?.Message ?? "";
        return result.Error is null;
    }

    private static Func<EntityRef, bool, IReadOnlyList<CreatureAttachment>>? _offlineList;
    internal static Func<EntityRef, bool, IReadOnlyList<CreatureAttachment>>? OfflineList
    {
        get => _offlineList;
        set
        {
            _offlineList = value;
            if (value != null)
            {
                ServiceCaps.TakeBackOff(ListCapability);
                ServiceCaps.TakeBackOff(VisibilityCapability);
            }
        }
    }

    private readonly record struct Answer(IReadOnlyList<CreatureAttachment>? List, Exception? Error);

    private static unsafe Answer Read(EntityRef creature, string api, bool drawables = false)
    {
        var capability = drawables ? VisibilityCapability : ListCapability;
        Services.RequireTickThread(api);
        if (creature.IsNone || creature.Id.IsPlayer)
            return new(null, new ArgumentException($"{creature} is not a creature or NPC", nameof(creature)));
        if (!ServerWorldLinks.Here)
            return new(null, ServiceCaps.Unavailable(capability, "no authoritative server world on this thread"));
        try
        {
            if (OfflineList is { } offline) return new(offline(creature, drawables), null);
            if (creature.HasSerial && !creature.IsAlive)
                return new(null, new ArgumentException($"{creature} is gone: the reference names an earlier creature", nameof(creature)));
        }
        catch (KilnUnavailableException e) { return new(null, e); }
        var t = VisualsNative.TAttach;
        if (t == null || t->CreatureAttachments == null)
            return new(null, VisualsCaps.Off(capability, VisualsNative.T == null
                ? "kiln.visuals is not loaded"
                : "kiln.visuals is older than creature attachments (0.2.0-dev.33.3)"));
        var read = t->CreatureAttachments;
        if (drawables)
        {
            var visibility = VisualsNative.TVisibility;
            if (visibility == null)
                return new(null, VisualsCaps.Off(capability, "kiln.visuals lacks timed attachment visibility"));
            read = visibility->CreatureDrawables;
        }
        var capacity = 16u;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var rows = new VisualsNative.AttachmentData[capacity];
            for (var i = 0; i < rows.Length; i++) rows[i].Size = (uint)sizeof(VisualsNative.AttachmentData);
            var list = new VisualsNative.AttachmentList { Size = (uint)sizeof(VisualsNative.AttachmentList) };
            int rc;
            fixed (VisualsNative.AttachmentData* p = rows)
                rc = read(creature.Id.Value, p, capacity, &list);
            if (rc == VisualsNative.ErrWrongThread)
                return new(null, new InvalidOperationException($"{api} runs on the tick thread"));
            if (rc != VisualsNative.Ok)
                return new(null, ServiceCaps.Unavailable(capability, $"kiln.visuals refused the list ({rc})"));
            if (list.Size < sizeof(VisualsNative.AttachmentList))
                return new(null, ServiceCaps.Unavailable(capability, "truncated attachment list"));
            if (list.Ok == 0)
            {
                var why = VisualsNative.AttachReasonText(list.Reason);
                return list.Reason is VisualsNative.AttachNotFound or VisualsNative.AttachNotACreature
                    ? new(null, new ArgumentException($"{creature}: {why}", nameof(creature)))
                    : new(null, ServiceCaps.Unavailable(capability, why));
            }
            if (list.Ok != 1 || list.Reason != 0 || list.Total > int.MaxValue / sizeof(VisualsNative.AttachmentData))
                return new(null, ServiceCaps.Unavailable(capability, "invalid attachment list"));
            if (list.Total > capacity)
            {
                capacity = list.Total;  // more children than rows: ask again with room for all of them
                continue;
            }
            var found = new CreatureAttachment[list.Total];
            for (var i = 0; i < found.Length; i++)
            {
                var row = rows[i];
                var point = Text(row.Point, 32);
                if (row.Size < sizeof(VisualsNative.AttachmentData) || row.Parent != creature.Id.Value ||
                    row.Child == 0 || new EntityId(row.Child).IsPlayer || row.Child == row.Parent ||
                    row.Incarnation == 0 || row.ParentIncarnation == 0 ||
                    row.Session == 0 || row.Slot > byte.MaxValue || string.IsNullOrWhiteSpace(point) ||
                    (row.Flags & (drawables ? VisualsNative.AttachDynamic : VisualsNative.AttachRigid)) == 0 ||
                    (drawables && !AttachmentWire.ValidIdentity(row)) ||
                    (i > 0 && (row.Child <= rows[i - 1].Child || row.Session != rows[0].Session ||
                              row.ParentIncarnation != rows[0].ParentIncarnation)))
                    return new(null, ServiceCaps.Unavailable(capability, "incomplete or inconsistent attachment"));
                found[i] = new CreatureAttachment(creature, row, point, Text(row.TemplateName, 128));
            }
            return new(found, null);
        }
        return new(null, ServiceCaps.Unavailable(capability, "the creature's children kept changing while they were listed"));
    }

    internal static unsafe string Text(byte* p, int cap)
    {
        var n = 0;
        while (n < cap && p[n] != 0) n++;
        return n == 0 ? "" : Encoding.UTF8.GetString(p, n);
    }
}

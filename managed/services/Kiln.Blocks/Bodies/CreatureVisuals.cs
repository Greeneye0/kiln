// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>A reusable rigid visual on an animated creature point. Define in C# during OnLoad.</summary>
public sealed record CreatureVisualBlock : IBlock
{
    /// <summary>A model step name in your cook, or <c>item:Material_T1_Twigs</c> for a game's item model.</summary>
    public required string Model { get; init; }
    /// <summary>Exact stock slot name such as <c>Chest</c>, or a name in <see cref="BodyPoints"/>. When
    /// <see cref="BodyPoints"/> is set, only its names are accepted.</summary>
    public required string Point { get; init; }
    /// <summary>For a cooked body, pass its <see cref="CreatureHandle.AttachmentPoints"/>. Only its graph can use this look.</summary>
    public IReadOnlyDictionary<string, BodyAttachmentPoint>? BodyPoints { get; init; }
    /// <summary>Uniform body scale used to convert an authored point's offset into metres, once.</summary>
    public float BodyScale { get; init; } = 1;
    /// <summary>Additional metres along the animated joint's axes.</summary>
    public Vector3 Offset { get; init; }
    /// <summary>Local unit quaternion. Defaults to the joint's orientation.</summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;
    /// <summary>Positive uniform scale of the attached model, independent of the body scale.</summary>
    public float Scale { get; init; } = 1;
    /// <summary>The model name, or a fallback for an incomplete definition.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? "Creature visual" : Model;
}

public static partial class Blocks
{
    /// <summary>Defines one reusable visual template. A cooked model requires the mod on every client.</summary>
    public static CreatureVisualHandle Define(string name, CreatureVisualBlock block) =>
        (CreatureVisualHandle)Define<CreatureVisualBlock>(name, block);
}

internal static partial class Compiler
{
    // The stock template has DoNotSave, Hide, a rigid model, a slot and uniform scale.
    // Keep its client render path and no pickup, collider, equipment item or server transform.
    internal const string VisualBase = "Visuals_Shield_Skink";

    private static CreatureVisualHandle DefineCreatureVisual(BlockContext ctx, Lowered low, string name, CreatureVisualBlock b)
    {
        var offset = b.Offset;
        var q = b.Rotation;
        Slot slot;
        Guid graph = default;
        if (string.IsNullOrWhiteSpace(b.Point)) throw new BlockError(ctx.Block, "point", "give an animation point name");
        if (!float.IsFinite(b.BodyScale) || b.BodyScale <= 0) throw new BlockError(ctx.Block, "bodyScale", "a positive finite body scale");
        if (b.BodyPoints is { } points)
        {
            var point = points.FirstOrDefault(p => p.Key == b.Point).Value
                ?? throw new BlockError(ctx.Block, "point", $"no cooked point named '{b.Point}'");
            slot = point.Slot;
            graph = point.Graph;
            offset += point.OffsetUnscaled * b.BodyScale;
        }
        else if (!Enum.TryParse(b.Point, out slot) || !Enum.IsDefined(slot) || slot.ToString() != b.Point)
            throw new BlockError(ctx.Block, "point", $"unknown stock animation point '{b.Point}'");
        if (!BodyPoints.Finite(offset)) throw new BlockError(ctx.Block, "offset", "three finite coordinates in metres");
        if (!float.IsFinite(q.LengthSquared()) || MathF.Abs(q.LengthSquared() - 1) > 0.001f)
            throw new BlockError(ctx.Block, "rotation", "a unit quaternion");
        if (!float.IsFinite(b.Scale) || b.Scale <= 0) throw new BlockError(ctx.Block, "scale", "a positive finite model scale");
        if (string.IsNullOrWhiteSpace(b.Model)) throw new BlockError(ctx.Block, "model", "a model step name or item:<name>");

        var template = $"{ctx.Mod.Id}.visual.{name}";
        var guid = BlockIds.Derive(ctx.Mod.Id, "creature-visual", name);
        var fields = new JsonObject
        {
            ["SlotAttachment.attachmentSlot"] = slot.ToString(),
            ["SlotAttachment.offset.localOffset.x"] = offset.X,
            ["SlotAttachment.offset.localOffset.y"] = offset.Y,
            ["SlotAttachment.offset.localOffset.z"] = offset.Z,
            ["SlotAttachment.offset.orientationOffset.x"] = q.X,
            ["SlotAttachment.offset.orientationOffset.y"] = q.Y,
            ["SlotAttachment.offset.orientationOffset.z"] = q.Z,
            ["SlotAttachment.offset.orientationOffset.w"] = q.W,
            ["ScaleComponent.uniformScale"] = b.Scale,
        };
        Guid model = default;
        if (b.Model.StartsWith("item:", StringComparison.Ordinal))
        {
            if (!ValidName(b.Model[5..])) throw new BlockError(ctx.Block, "model", "item:<game item name>");
            low.TemplateRules(template, new JsonObject { ["ModelResource.model"] = $"{b.Model}.iconModel" });
        }
        else
        {
            ctx.Need(ClientsLevel.Mod, "model", "the cooked model must be on every player's game");
            if (!CookName(b.Model) || Guid.TryParse(b.Model, out _))
                throw new BlockError(ctx.Block, "model", "a model step name from assets/cook.json");
            model = BlockIds.Derive(ctx.Mod.Id, "model", b.Model);
            fields["ModelResource.model"] = model.ToString();
        }
        low.Clone("templates", guid, template, VisualBase, fields);
        return new(ctx.Mod.Id, name, guid, template, b, ctx.Mod.Owner, graph, slot, model);
    }
}

/// <summary>A defined visual, shared by all creatures wearing this look.</summary>
public sealed class CreatureVisualHandle : BlockHandle<CreatureVisualBlock>
{
    internal CreatureVisualHandle(string mod, string name, Guid guid, string template, CreatureVisualBlock block,
        ulong owner, Guid graph, Slot slot, Guid model) : base(mod, name, guid, template, block)
        => (Owner, Graph, Slot, Model) = (owner, graph, slot, model);

    internal ulong Owner { get; }
    internal Guid Graph { get; }
    internal Slot Slot { get; }
    internal Guid Model { get; }

    /// <summary>This look's definition name.</summary>
    public string DisplayName => Name;

    /// <summary>Requests a visual on this live creature. Null for a stale creature, unready template, unsupported point or unavailable service.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("attachments.visuals")]
    public CreatureVisualAttachment? Attach(EntityRef creature) => CreatureVisuals.Attach(this, creature);
}

/// <summary>One transient child of a specific live creature. It ends with the body, mod or world.</summary>
public sealed class CreatureVisualAttachment
{
    internal CreatureVisualAttachment(ulong owner, ulong id, CreatureVisuals.Rig rig, string name)
        => (Owner, Id, Parent, DisplayName) = (owner, id, rig, name);

    internal ulong Owner { get; }
    internal ulong Id { get; }
    internal CreatureVisuals.Rig Parent { get; }
    /// <summary>The original definition name of this attachment.</summary>
    public string DisplayName { get; }

    /// <summary>Pending until the server sees the child, then Active. Removed and stale handles report Ended.</summary>
    [ServerOnly, TickThreadOnly]
    public AttachmentStatus Status => CreatureVisuals.Status(this);

    /// <summary>Requests another look on the same creature. A refused request leaves this attachment alone.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("attachments.visuals")]
    public bool Change(CreatureVisualHandle look) => CreatureVisuals.Change(this, look);

    /// <summary>Requests teardown. False when the attachment has already ended or belongs to another mod.</summary>
    [ServerOnly, TickThreadOnly]
    public bool Remove() => CreatureVisuals.Remove(this);
}

/// <summary>Animated rigid visuals on stock, tamed and authored creatures. Use on the server tick.</summary>
public static unsafe class CreatureVisuals
{
    /// <summary>The service name for a menu or log.</summary>
    public static string DisplayName => "Creature visuals";

    /// <summary>Whether the running server supports parented visual children.</summary>
    public static bool Available => Capabilities.Is("attachments.visuals") && Content.GameDataAvailable && Native != null;

    /// <summary>Initialized point names on the live rig. For authored names pass the cooked creature's AttachmentPoints.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("attachments.visuals")]
    public static IReadOnlyList<string> Points(EntityRef creature, IReadOnlyDictionary<string, BodyAttachmentPoint>? bodyPoints = null)
    {
        var owner = Caller();
        if (!Probe(owner, creature, out var rig)) return [];
        // slotsInitialized uses this game's enum. The generated masks and BodyPoints use Kiln slot ids.
        ulong slots = 0;
        foreach (var slot in Enum.GetValues<Slot>())
            if (VfxSlots.TryNative(slot, out var bit, out _) && bit < 36 && (rig.Slots & (1UL << (int)bit)) != 0)
                slots |= 1UL << (int)slot;
        return Names(rig.Graph, slots, bodyPoints);
    }

    internal static IReadOnlyList<string> Names(Guid graph, ulong slots, IReadOnlyDictionary<string, BodyAttachmentPoint>? points)
    {
        if (points != null)
            return points.Where(p => p.Value != null && p.Value.Graph == graph && Has(slots, p.Value.Slot))
                .Select(p => p.Key).Order(StringComparer.Ordinal).ToArray();
        var mapped = slots & CreatureRigs.Slots.GetValueOrDefault(graph);
        return Enum.GetValues<Slot>().Where(s => Has(mapped, s)).Select(s => s.ToString()).ToArray();
    }

    private static bool Has(ulong mask, Slot slot) => (mask & (1UL << (int)slot)) != 0;

    // The private table is published by kiln.world and available only to the same-build host.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rig
    {
        internal uint Entity, Generation;
        internal ulong World, Player;
        internal Guid Graph;
        internal ulong Slots;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal uint Size, Version;
        internal delegate* unmanaged[Cdecl]<ulong, uint, Rig*, int> Probe;
        internal delegate* unmanaged[Cdecl]<ulong, Rig*, Guid*, uint, ulong, ulong> Set;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, uint> Status;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, uint> Remove;
    }

    private static Table* Native
    {
        get
        {
            var table = (Table*)BlocksBridge.ServiceTable("kiln.internal.creature_visuals", 1);
            return table != null && table->Size >= sizeof(Table) && table->Version == 1 &&
                table->Probe != null && table->Set != null && table->Status != null && table->Remove != null ? table : null;
        }
    }

    private static ulong Caller()
    {
        Game.AssertTickThread();
        return ModContext.CurrentMod is { Alive: true } mod ? mod.Owner : 0;
    }

    private static bool Probe(ulong owner, EntityRef creature, out Rig rig)
    {
        rig = default;
        if (owner == 0 || creature.IsNone || creature.Id.IsPlayer || !Available ||
            (creature.HasSerial && !creature.IsAlive)) return false;
        var native = Native;
        fixed (Rig* result = &rig)
            return native != null && native->Probe(owner, creature.Id.Value, result) == 0;
    }

    internal static CreatureVisualAttachment? Attach(CreatureVisualHandle look, EntityRef creature)
    {
        var owner = Caller();
        if (!Probe(owner, creature, out var rig)) return null;
        var id = Set(look, owner, rig, 0);
        return id == 0 ? null : new(owner, id, rig, look.Name);
    }

    internal static bool Change(CreatureVisualAttachment handle, CreatureVisualHandle look)
    {
        ArgumentNullException.ThrowIfNull(look);
        var owner = Caller();
        return owner != 0 && owner == handle.Owner && Available && Set(look, owner, handle.Parent, handle.Id) == handle.Id;
    }

    private static ulong Set(CreatureVisualHandle look, ulong owner, Rig rig, ulong replace)
    {
        if (owner != look.Owner || (look.Graph == Guid.Empty
                ? !Has(CreatureRigs.Slots.GetValueOrDefault(rig.Graph), look.Slot)
                : look.Graph != rig.Graph)) return 0;
        if (!VfxSlots.TryNative(look.Slot, out var bit, out _) || bit >= 36) return 0;
        var guid = look.Guid;
        // Refuse an unregistered clone, a failed item lookup or a fallback to the donor's model.
        try
        {
            if (Content.Templates.Get(guid) is not { IsClone: true } entry || entry.Name != look.GameName ||
                entry.GetJson("DoNotSave") is not JsonObject tag || tag["absent"] != null) return 0;
            var model = look.Model == Guid.Empty ? Content.ItemData.Get(look.Block.Model[5..])?.Get("iconModel").Guid : look.Model;
            if (model is null || model == Guid.Empty || entry.Get("ModelResource.model").Guid != model ||
                entry.GetJson("SlotAttachment.attachmentSlot")?["value"]?.ToString() != look.Slot.ToString()) return 0;
        }
        catch (Exception e) when (MoveRuntime.Readable(e)) { return 0; }
        var native = Native;
        return native == null ? 0 : native->Set(owner, &rig, &guid, bit, replace);
    }

    internal static AttachmentStatus Status(CreatureVisualAttachment handle)
    {
        var owner = Caller();
        var native = Native;
        return owner == handle.Owner && native != null ? (AttachmentStatus)native->Status(owner, handle.Id) : AttachmentStatus.Ended;
    }

    internal static bool Remove(CreatureVisualAttachment handle)
    {
        var owner = Caller();
        var native = Native;
        return owner == handle.Owner && native != null && native->Remove(owner, handle.Id) != 0;
    }
}

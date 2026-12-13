// SPDX-License-Identifier: MIT
using System.Collections.Frozen;
using System.Numerics;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A name for an animation slot mapped in the body's <see cref="BodyBlock.Slots"/>.</summary>
public sealed record BodyPointBlock
{
    /// <summary>The case-sensitive lookup name.</summary>
    public required string Name { get; init; }
    /// <summary>The engine slot whose joint supplies the point's origin and axes.</summary>
    [JsonConverter(typeof(NamedEnumConverter<Slot>))]
    public required Slot Slot { get; init; }
    /// <summary>Metres along the unscaled joint's local axes. The default is the joint's origin.</summary>
    public Vector3 Offset { get; init; }
    /// <summary>An optional rider capsule for the cook's rest-pose clearance checks.</summary>
    public BodySeatBlock? Seat { get; init; }
}

/// <summary>An upright rider capsule with its base at the seat, in unscaled body metres for cook diagnostics.</summary>
/// <param name="Radius">Positive radius.</param>
/// <param name="Height">Full height including caps, at least twice the radius.</param>
public sealed record BodySeatBlock(float Radius, float Height);

/// <summary>A point resolved for one cooked graph and skeleton, independent of any entity or attachment lifetime.</summary>
public sealed class BodyAttachmentPoint
{
    internal BodyAttachmentPoint(Slot slot, Guid graph, Guid skeleton, string joint, int jointIndex, Vector3 offset)
    {
        Slot = slot;
        Graph = graph;
        Skeleton = skeleton;
        Joint = joint;
        JointIndex = jointIndex;
        OffsetUnscaled = offset;
    }

    /// <summary>The engine slot to follow on this rig.</summary>
    public Slot Slot { get; }
    /// <summary>The cooked animation graph that defines this mapping.</summary>
    public Guid Graph { get; }
    /// <summary>The graph's skeleton.</summary>
    public Guid Skeleton { get; }
    /// <summary>The source rig's mapped joint name.</summary>
    public string Joint { get; }
    /// <summary>The joint's index on that skeleton.</summary>
    public int JointIndex { get; }
    /// <summary>Metres along the joint's local axes at body scale 1.</summary>
    public Vector3 OffsetUnscaled { get; }

    /// <summary>The offset in attachment-frame metres for the animated slot path, which has a unit-scale frame.
    /// Supply the parent's current uniform scale once.</summary>
    public Vector3 OffsetMetres(float parentScale)
    {
        var scaled = OffsetUnscaled * parentScale;
        if (parentScale <= 0 || !float.IsFinite(parentScale) || !BodyPoints.Finite(scaled))
            throw new ArgumentOutOfRangeException(nameof(parentScale), "Scale must be positive and produce a finite point offset.");
        return scaled;
    }
}

internal static class BodyPoints
{
    private const int SlotCount = 36;
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal static void Validate(BlockContext ctx, BodyBlock body, string path)
    {
        if (body.Slots != null)
            foreach (var (slot, joint) in body.Slots)
                if (!Enum.IsDefined(slot) || string.IsNullOrWhiteSpace(joint))
                    throw new BlockError(ctx.Block, (path.Length == 0 ? "" : path + ".") + $"slots[{slot}]",
                        "a recognized animation slot mapped to a named joint");
        if (body.AttachmentPoints is not { Count: > 0 } points) return;
        var field = string.IsNullOrEmpty(path) ? "attachmentPoints" : $"{path}.attachmentPoints";
        if (body.Model == null) throw new BlockError(ctx.Block, field, "named points require an authored model");
        if (points.Count > SlotCount) throw new BlockError(ctx.Block, field, "at most 36 named points");
        if (body.Slots == null || body.Slots.Count > SlotCount)
            throw new BlockError(ctx.Block, field, "an authored model with up to 36 recognized slots mapped to named joints");

        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < points.Count; i++)
        {
            var at = $"{field}[{i}]";
            var point = points[i];
            if (point?.Name is not { Length: >= 1 and <= 64 } name || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                throw new BlockError(ctx.Block, $"{at}.name", "1 to 64 ASCII letters, digits, periods, underscores or hyphens");
            if (!names.Add(name)) throw new BlockError(ctx.Block, $"{at}.name", $"duplicate name '{name}'");
            if (!Enum.IsDefined(point.Slot) || !body.Slots.ContainsKey(point.Slot))
                throw new BlockError(ctx.Block, $"{at}.slot", $"{point.Slot} is not a known slot declared in slots");
            if (!Finite(point.Offset)) throw new BlockError(ctx.Block, $"{at}.offset", "three finite coordinates in metres");
            if (point.Seat is { } s && (!float.IsFinite(s.Radius) || !float.IsFinite(s.Height) || s.Radius <= 0 || s.Height < 2.0 * s.Radius))
                throw new BlockError(ctx.Block, $"{at}.seat", "positive radius and height at least twice the radius");
        }
    }

    internal static IReadOnlyDictionary<string, BodyAttachmentPoint> Cooked(BlockContext ctx, BodyBlock body, NpcCompiler.Graph graph)
    {
        if (body.AttachmentPoints is not { Count: > 0 } points) return FrozenDictionary<string, BodyAttachmentPoint>.Empty;
        var result = new Dictionary<string, BodyAttachmentPoint>(StringComparer.Ordinal);
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var slot = point.Slot.ToString();
            var joint = body.Slots![point.Slot];
            if (graph.Game || graph.Guid == Guid.Empty || graph.Skeleton == Guid.Empty || graph.JointCount is < 1 or > 255 ||
                !graph.Slots.TryGetValue(slot, out var index) || index < 0 || index >= graph.JointCount ||
                graph.SlotJoints == null || !graph.SlotJoints.TryGetValue(slot, out var cookedJoint) || cookedJoint != joint)
                throw new BlockError(ctx.Block, $"body.attachmentPoints[{i}].slot",
                    $"graph {graph.Name} does not verify slot {slot} on joint '{joint}': cook again");
            result.Add(point.Name, new BodyAttachmentPoint(point.Slot, graph.Guid, graph.Skeleton, joint, index, point.Offset));
        }
        return result.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

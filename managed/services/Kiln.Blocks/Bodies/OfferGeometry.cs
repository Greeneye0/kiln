// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The same unscaled bounds the creature compiler uses for targeting. A joint that carries a slot is
/// taken where the animation has it. Other joints use the cooked model pose.</summary>
internal sealed class OfferGeometry(BodyBlock body, NpcCompiler.Graph graph, JsonNode? box)
{
    private readonly BodyVisualBounds? _bounds = body.VisualBounds ?? Cooked(box);
    private readonly double _post = body.Colliders is { Count: > 0 } cs ? cs[Math.Min(1, cs.Count - 1)].Radius : 0;

    private static BodyVisualBounds? Cooked(JsonNode? box)
    {
        if (box is not JsonObject b) return null;
        float Coordinate(string end, string key, int index)
        {
            var value = b[end] switch { JsonArray { Count: >= 3 } a => a[index], JsonObject v => v[key], _ => null };
            return value is JsonValue n && n.TryGetValue<double>(out var d) ? (float)d : float.NaN;
        }
        Vector3 At(string end) => new(Coordinate(end, "x", 0), Coordinate(end, "y", 1), Coordinate(end, "z", 2));
        return new BodyVisualBounds(At("min"), At("max")) is { IsValid: true } bounds ? bounds : null;
    }

    internal static OfferReach.Body? Read(EntityId entity, OfferOrigin origin)
    {
        if (CreatureVariants.Of(entity) is not { } variant || NpcRuntime.Of(variant.Id) is not { PromptBody: { } geometry } ||
            !World.Available || World.Transform(entity) is not { } frame) return null;
        return geometry.Measure(entity, origin, frame);
    }

    internal OfferReach.Body? Measure(EntityId entity, OfferOrigin origin, EntityTransform frame)
    {
        var root = frame.Position.ToVector3();
        var post = _post * Math.Max(Math.Abs(frame.Scale.X), Math.Abs(frame.Scale.Z));
        if (origin.JointName is { } name)
        {
            if (graph.SlotJoints != null)
                foreach (var (key, value) in graph.SlotJoints)
                    if (value == name && BodySlots.Number(key) is { } slot && BodySlots.Place(entity, slot) is { } at)
                        return Point(root + Vector3.Transform(at.Position, frame.Rotation));
            if (graph.Joints is { } names && graph.JointRest is { } rest)
                for (var i = 0; i < Math.Min(names.Count, rest.Count); i++)
                    if (names[i] == name)
                        return Point(root + Vector3.Transform(rest[i].Pos * frame.Scale, frame.Rotation)) with { AtRest = true };
            return null;
        }
        if (_bounds is not { } bounds) return null;
        var pose = OfferReach.Box(frame, bounds.Min, bounds.Max);
        var far = Vector3.Max(Vector3.Abs(bounds.Min), Vector3.Abs(bounds.Max)) * frame.Scale;
        return new(pose, Math.Max(Math.Abs(far.X), Math.Abs(far.Z)), post);

        OfferReach.Body Point(Vector3 p) => new(new(root, p, Vector3.Zero, Quaternion.Identity), Vector3.Distance(p, root), post);
    }
}

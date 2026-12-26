// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>The same unscaled bounds the creature compiler uses for targeting. A slot or an
/// attached collider gives a joint's animated pose. Other joints use the cooked model pose.</summary>
internal sealed class OfferGeometry(BodyBlock body, NpcCompiler.Graph graph, JsonNode? box)
{
    private readonly BodyVisualBounds? _bounds = body.VisualBounds ?? Cooked(box);
    private readonly bool _useParts = body.VisualBounds == null;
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
        if (CreatureVariants.Of(entity) is not { } variant || NpcRuntime.Of(variant.Id) is not { PromptBody: { } geometry } info ||
            !World.Available || World.Transform(entity) is not { } frame) return null;
        IReadOnlyList<LiveHitShape> live = [];
        if (info.HitShapeGroups.Count != 0 && (origin.JointName != null || geometry._useParts))
        {
            try { live = HitShapesRuntime.GetNative(entity); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or KilnUnavailableException)
            {
                // A body without live parts still has its model bounds and slots.
            }
        }
        return geometry.Measure(entity, origin, frame, live, World.Transform, info.HitShapeGroups);
    }

    internal OfferReach.Body? Measure(EntityId entity, OfferOrigin origin, EntityTransform frame,
        IReadOnlyList<LiveHitShape> parts, Func<EntityId, EntityTransform?> transform, IReadOnlyList<HitShapeGroup>? groups = null)
    {
        var root = frame.Position.ToVector3();
        var post = _post * Math.Max(Math.Abs(frame.Scale.X), Math.Abs(frame.Scale.Z));
        if (origin.JointName is { } name)
        {
            foreach (var part in parts)
                if (part.Active && part.Joint == name && transform(part.PartEntity) is { } joint)
                    return Point(joint.Position.ToVector3());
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
        if (_useParts && groups != null && parts.Count != 0 && Envelope(frame, parts, groups, transform) is { } skin)
            return new(skin, Vector3.Distance(root, skin.Center) + Math.Max(skin.Half.X, skin.Half.Z), post);
        if (_bounds is not { } bounds) return null;
        var pose = OfferReach.Box(frame, bounds.Min, bounds.Max);
        var far = Vector3.Max(Vector3.Abs(bounds.Min), Vector3.Abs(bounds.Max)) * frame.Scale;
        return new(pose, Math.Max(Math.Abs(far.X), Math.Abs(far.Z)), post);

        OfferReach.Body Point(Vector3 p) => new(new(root, p, Vector3.Zero, Quaternion.Identity), Vector3.Distance(p, root), post);
    }

    // Enclose the active combat primitives in one box aligned with the server root.
    // Project each primitive's half axes into root space, including the joint turn.
    private static OfferReach.BoxPose? Envelope(EntityTransform frame, IReadOnlyList<LiveHitShape> parts,
        IReadOnlyList<HitShapeGroup> groups, Func<EntityId, EntityTransform?> transform)
    {
        var root = frame.Position.ToVector3();
        var rotation = Quaternion.Normalize(frame.Rotation);
        var inverse = Quaternion.Conjugate(rotation);
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var part in parts)
        {
            if (!part.Active || transform(part.PartEntity) is not { } joint) continue;
            var relative = inverse * joint.Rotation;
            var at = Vector3.Transform(joint.Position.ToVector3() - root, inverse);
            foreach (var group in groups)
            {
                if (group.JointIndex != part.JointIndex || group.Name != part.Name) continue;
                foreach (var shape in group.Shapes)
                {
                    var center = at + Vector3.Transform(shape.Center * joint.Scale, relative);
                    var axes = relative * shape.Orientation;
                    var half = shape.Shape == HitShapeKind.Box ? shape.HalfSize : new Vector3(shape.HalfLength, 0, 0);
                    var radius = new Vector3(shape.Radius);
                    var size = Vector3.Abs(Vector3.Transform(Vector3.UnitX, axes)) * half.X
                        + Vector3.Abs(Vector3.Transform(Vector3.UnitY, axes)) * half.Y
                        + Vector3.Abs(Vector3.Transform(Vector3.UnitZ, axes)) * half.Z + radius;
                    size *= Vector3.Abs(joint.Scale);
                    min = Vector3.Min(min, center - size);
                    max = Vector3.Max(max, center + size);
                }
            }
        }
        return BodyPoints.Finite(min) && BodyPoints.Finite(max)
            ? OfferReach.Box(frame with { Scale = Vector3.One }, min, max) : null;
    }
}

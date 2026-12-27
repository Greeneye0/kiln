// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

internal static class OfferReach
{
    // Kiln.Blocks supplies the cooked body, live parts and the server pose. Keep the
    // dependency in that direction so a plain offer never has to load Blocks.
    // AtRest: a joint nothing animates on the server, at its place in the model.
    internal readonly record struct Body(BoxPose? Pose, double Extent, double Post, bool AtRest = false);
    internal static Func<EntityId, OfferOrigin, Body?>? Geometry { get; set; }

    internal readonly record struct BoxPose(Vector3 Root, Vector3 Center, Vector3 Half, Quaternion Rotation)
    {
        internal bool Valid => float.IsFinite(Root.LengthSquared() + Center.LengthSquared() + Half.LengthSquared()) &&
            Half.X >= 0 && Half.Y >= 0 && Half.Z >= 0 && Math.Abs(Rotation.LengthSquared() - 1) < .001f;

        internal double Distance(Vector3 feet)
        {
            var local = Vector3.Transform(feet - Center, Quaternion.Conjugate(Rotation));
            return Vector3.Max(Vector3.Abs(local) - Half, Vector3.Zero).Length();
        }
    }

    internal static BoxPose Box(EntityTransform frame, Vector3 min, Vector3 max)
    {
        var root = frame.Position.ToVector3();
        var rotation = Quaternion.Normalize(frame.Rotation);
        var center = root + Vector3.Transform((min + max) * .5f * frame.Scale, rotation);
        return new(root, center, Vector3.Abs((max - min) * .5f * frame.Scale), rotation);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Shape(uint Entity, uint Range, double Reach, BoxPose Pose);

    private static readonly Dictionary<uint, Offers.Entry> Tracked = [];
    private static readonly Dictionary<uint, Shape> Active = [];
    private static readonly HashSet<(string Owner, uint Verb, byte Range, double? Reach, OfferOrigin From, string Reason)> Warned = [];
    private static bool _dirty;

    internal static void Track(Offers.Entry e)
    {
        // A freshly spawned creature can reuse a vanished entity id before upkeep.
        Forget(e);
        if (e.Spec.Reach.HasValue && !e.Removing) Tracked[e.Entity] = e;
    }

    internal static void Forget(Offers.Entry e)
    {
        if (!Tracked.Remove(e.Entity)) return;
        if (Active.Remove(e.Entity)) _dirty = true;
    }

    internal static void Reset()
    {
        Tracked.Clear();
        Active.Clear();
        Warned.Clear();
        _dirty = false;
        OfferReachSync.Stop();
    }

    internal static string? Warning(Offers.Spec spec, double extent, double post)
    {
        if (spec.Reach is not { } reach)
        {
            var game = spec.BuildMode ? 2.5 : 1.25;
            return post > 0 && extent > post + game
                ? FormattableString.Invariant($"has skin {extent:0.##} m from its position and a {post:0.##} m collision post. The game reaches only {game} m past that post. Set OfferOptions.Reach from the skin or a joint. RangeMeters alone cannot extend it.")
                : null;
        }
        var far = extent + reach;
        if (far > 10)
            return FormattableString.Invariant($"asks for {reach} m beyond {extent:0.##} m. The game looks for candidates within about 10 m. Use a nearer joint or a shorter Reach. The requested value is kept.");
        if (far > Offers.PressReach(spec))
            return FormattableString.Invariant($"asks for {reach} m beyond {extent:0.##} m. Increase RangeMeters ({spec.Range}) to cover the body and reach. A press stops at {Offers.PressReach(spec)} m from its position.");
        return null;
    }

    private static void Warn(Offers.Entry e, string reason, string message)
    {
        var s = e.Spec;
        if (Warned.Add((ModInvoke.Name(e.Owner), s.Verb, s.Range, s.Reach, s.From, reason))) Offers.Log(e, message);
    }

    private static Body? Measure(Offers.Entry e)
    {
        try
        {
            var body = Geometry?.Invoke(new(e.Entity), e.Spec.From);
            return body ?? (e.Spec.Reach.HasValue ? GameBody(e, e.Spec.From) : null);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void WarnDefault(Offers.Entry e)
    {
        if (e.Spec.Reach is null && Measure(e) is { } body &&
            Warning(e.Spec, body.Extent, body.Post) is { } message) Warn(e, "post", message);
    }

    // Stock creatures have targeting bounds in their AI state, and named animation slots, even without a mod's skeleton
    // sidecar.
    private static Body? GameBody(Offers.Entry e, OfferOrigin origin)
    {
        var entity = new EntityId(e.Entity);
        if (!GameTypes.Available || !World.Available || World.Transform(entity) is not { } frame) return null;
        if (origin.JointName is { } name)
        {
            if (BodySlots.Number(name) is not { } slot || BodySlots.Place(entity, slot) is not { } place) return null;
            var root = frame.Position.ToVector3();
            var at = root + Vector3.Transform(place.Position, frame.Rotation);
            return new(new(root, at, Vector3.Zero, Quaternion.Identity), place.Position.Length(), 0);
        }
        const string component = "Enemy01BehaviorState";
        if (GameTypes.Find("keen::ecs::" + component) is not { } state ||
            state.Field("defaultLocalBoundingBoxMin") is not { Type.Size: 12 } lower ||
            state.Field("defaultLocalBoundingBoxMax") is not { Type.Size: 12 } upper) return null;
        if (Bounds((int)lower.Offset, (int)upper.Offset, (at, into) => World.TryReadAt(entity, component, at, into),
                () => World.ReadTemplateBytes(entity, component), ref e.TemplateBounds) is not (var min, var max)) return null;
        if (min == max || !(max.X >= min.X && max.Y >= min.Y && max.Z >= min.Z) ||
            !float.IsFinite(min.LengthSquared() + max.LengthSquared())) return null;
        var pose = Box(frame, min, max);
        var far = Vector3.Max(Vector3.Abs(min), Vector3.Abs(max)) * frame.Scale;
        return new(pose, Math.Max(Math.Abs(far.X), Math.Abs(far.Z)), 0);
    }

    internal delegate bool ReadOwn(int offset, Span<byte> into);

    // A creature has an AI state of its own only when a mod gave it one; the game's have it in their template, which is
    // read once for an offer.
    internal static (Vector3 Min, Vector3 Max)? Bounds(int lower, int upper, ReadOwn own, Func<byte[]?> template,
                                                       ref (Vector3 Min, Vector3 Max)? known)
    {
        Span<byte> low = stackalloc byte[12], high = stackalloc byte[12];
        if (own(lower, low) && own(upper, high)) return (MemoryMarshal.Read<Vector3>(low), MemoryMarshal.Read<Vector3>(high));
        if (known is null && template() is { } all && Math.Min(lower, upper) >= 0 && all.Length >= Math.Max(lower, upper) + 12)
            known = (MemoryMarshal.Read<Vector3>(all.AsSpan(lower)), MemoryMarshal.Read<Vector3>(all.AsSpan(upper)));
        return known;
    }

    internal static void Step(Dictionary<uint, Offers.Entry> entries)
    {
        if (Tracked.Count == 0 && !_dirty && !OfferReachSync.Sending) return;
        foreach (var (entity, e) in Tracked)
        {
            if (entries.GetValueOrDefault(entity) != e || e.Lost || e.Removing || e.Owner is { Alive: false } or { Unloading: true })
            {
                Forget(e);
                continue;
            }
            if (e.Pending.Count != 0) continue;
            if (!Offers.Complete(e))
            {
                _dirty |= Active.Remove(entity);
                continue;
            }
            var body = Measure(e);
            if (body is not { Pose: { Valid: true } pose })
            {
                _dirty |= Active.Remove(entity);
                Warn(e, "geometry", $"asks for {e.Spec.Reach} m from {e.Spec.From.JointName ?? "the skin"}, but this body has no such geometry. Check the joint name or give the body VisualBounds. Keeping the game's distance.");
                continue;
            }
            var row = new Shape(entity, (uint)Offers.PressReach(e.Spec), e.Spec.Reach!.Value, pose);
            if (Active.GetValueOrDefault(entity) == row) continue;
            if (Warning(e.Spec, body.Value.Extent, body.Value.Post) is { } message) Warn(e, "extent", message);
            Active[entity] = row;
            _dirty = true;
        }
        if (_dirty && !OfferReachSync.Apply(Active.Values.ToArray(), true))
        {
            foreach (var e in Tracked.Values)
                Warn(e, "native", $"asks for {e.Spec.Reach} m, but the picker is unavailable. Check gameplay.offer_reach in kiln.log. Keeping the game's distance.");
            return;
        }
        _dirty = false;
        OfferReachSync.Send(Active);
    }

    // The picker used the same geometry a moment ago: a running creature may have moved on since, as with RangeMeters.
    internal static bool TakesPress(Offers.Entry entry, WorldPosition from)
    {
        if (entry.Spec.Reach is null || !OfferReachSync.Installed || !Active.TryGetValue(entry.Entity, out var shape)) return true;
        var distance = shape.Pose.Distance(from.ToVector3());
        if (distance <= shape.Reach + Offers.MoveMargin) return true;
        Warn(entry, "press", FormattableString.Invariant($"turned down a press from {distance:0.0} m off {entry.Spec.From.JointName ?? "the skin"}. Its Reach is {shape.Reach} m, and a press is taken up to {Offers.MoveMargin} m past that. This is said once for a prompt"));
        return false;
    }

    // SelectedTargets, slot Interaction. Read the root rather than the part a player hit.
    internal static EntityId ReadPick(EntityId player)
    {
        try
        {
            if (player.IsNone || !GameTypes.Available || !World.Available ||
                GameTypes.Find("keen::ecs::SelectedTargets")?.Field("targets") is not { } targets ||
                targets.Type is not { Kind: GameTypeKind.StaticArray, Inner: { } one } ||
                one.Field("targetRootEntityId") is not { } root ||
                GameTypes.Find("keen::ecs::TargetType") is not { } kinds) return EntityId.None;
            foreach (var (name, index) in kinds.EnumValues)
                if (name == "Interaction")
                    return Pick(World.ReadBytes(player, Players.SelectedTargetsComponent), targets.Offset, targets.Type.Size,
                        one.Size, root.Offset, root.Type.Size, index);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return EntityId.None;
        }
        return EntityId.None;
    }

    internal static EntityId Pick(byte[]? targets, int start, int size, int stride, int offset, int width, long slot) =>
        Players.EntityAt(targets, Players.InteractionTargetOffset(start, size, stride, offset, width, slot));
}

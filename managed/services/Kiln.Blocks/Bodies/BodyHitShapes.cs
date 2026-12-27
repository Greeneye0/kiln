// SPDX-License-Identifier: MIT
// Joint-attached creature combat hit shapes (boxes, capsules, spheres): authored on BodyBlock.HitShapes without
// consuming any of the game's 36 attachment slots, lowered to child collider templates driven by native joint export.
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Geometric primitive of a joint-attached combat hit shape (<see cref="HitShapeBlock"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum HitShapeKind
{
    /// <summary>Axis-aligned box in joint-local space (or rotated by <see cref="HitShapeBlock.Orientation"/>).</summary>
    Box = 0,
    /// <summary>Capsule aligned along the joint's local X axis (or rotated by <see cref="HitShapeBlock.Orientation"/>).</summary>
    Capsule = 1,
    /// <summary>Sphere centred at <see cref="HitShapeBlock.Center"/> in joint-local space.</summary>
    Sphere = 2,
}

/// <summary>One combat hit shape attached to a skeleton joint on an authored <see cref="BodyBlock"/>. Multiple shapes
/// may share a joint and consume no attachment slots. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed record HitShapeBlock
{
    /// <summary>Skeleton joint name on the body's model.</summary>
    public required string Joint { get; init; }
    /// <summary>Shape primitive: <see cref="HitShapeKind.Box"/> (default), <see cref="HitShapeKind.Capsule"/>, or <see cref="HitShapeKind.Sphere"/>.</summary>
    [JsonConverter(typeof(NamedEnumConverter<HitShapeKind>))]
    public HitShapeKind Shape { get; init; } = HitShapeKind.Box;
    /// <summary>Shape centre in unscaled joint-local game axes (metres). Defaults to the joint origin.</summary>
    public Vector3 Center { get; init; }
    /// <summary>Box half-extents [hx, hy, hz] in metres. Required when <see cref="Shape"/> is <see cref="HitShapeKind.Box"/>.</summary>
    public Vector3? HalfSize { get; init; }
    /// <summary>Radius in metres. Required when <see cref="Shape"/> is <see cref="HitShapeKind.Capsule"/> or <see cref="HitShapeKind.Sphere"/>.</summary>
    public float? Radius { get; init; }
    /// <summary>Half of a capsule's cylinder length in metres (default 0; full length is <c>2 * HalfLength + 2 * Radius</c>).
    /// Only for <see cref="HitShapeKind.Capsule"/>.</summary>
    public float? HalfLength { get; init; }
    /// <summary>Optional joint-local rotation quaternion [x, y, z, w]. Defaults to identity.</summary>
    public Quaternion? Orientation { get; init; }
    /// <summary>Optional free shape name (up to 63 UTF-8 bytes), reported in combat events (<see cref="PendingHitEvent.HitShapeName"/>,
    /// <see cref="EntityKnockbackEvent.HitShapeName"/>, <see cref="EntityDamagedEvent.HitShapeName"/>) and targeted by runtime
    /// <see cref="CreatureHitShapes.SetEnabled"/>. Multiple shapes may share a name.</summary>
    public string? Name { get; init; }
    /// <summary>Damage multiplier applied to incoming hits on this shape before combat hooks run (default 1; any finite value &gt;= 0).
    /// Reported on combat events as <see cref="PendingHitEvent.HitShapeDamageFactor"/>; hooks can still change <c>Amount</c> or cancel.</summary>
    public float DamageFactor { get; init; } = 1f;
    /// <summary>Whether the shape starts enabled when the creature spawns (default <c>true</c>).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Creates a joint-attached box hit shape.</summary>
    public static HitShapeBlock Box(string joint, Vector3 halfSize, Vector3 center = default, string? name = null,
        float damageFactor = 1f, bool enabled = true, Quaternion? orientation = null) =>
        new() { Joint = joint, Shape = HitShapeKind.Box, Center = center, HalfSize = halfSize, Name = name, DamageFactor = damageFactor, Enabled = enabled, Orientation = orientation };

    /// <summary>Creates a joint-attached capsule hit shape aligned along the joint's local X axis.</summary>
    public static HitShapeBlock Capsule(string joint, float radius, float halfLength, Vector3 center = default, string? name = null,
        float damageFactor = 1f, bool enabled = true, Quaternion? orientation = null) =>
        new() { Joint = joint, Shape = HitShapeKind.Capsule, Center = center, Radius = radius, HalfLength = halfLength, Name = name, DamageFactor = damageFactor, Enabled = enabled, Orientation = orientation };

    /// <summary>Creates a joint-attached sphere hit shape.</summary>
    public static HitShapeBlock Sphere(string joint, float radius, Vector3 center = default, string? name = null,
        float damageFactor = 1f, bool enabled = true) =>
        new() { Joint = joint, Shape = HitShapeKind.Sphere, Center = center, Radius = radius, Name = name, DamageFactor = damageFactor, Enabled = enabled };
}

/// <summary>A verified hit shape resolved against a creature's cooked skeleton (<see cref="CreatureHandle.HitShapes"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class BodyHitShape
{
    internal BodyHitShape(string joint, int jointIndex, HitShapeKind shape, Vector3 center, Vector3 halfSize,
        float radius, float halfLength, Quaternion orientation, string? name, float damageFactor, bool enabled)
    {
        Joint = joint;
        JointIndex = jointIndex;
        Shape = shape;
        Center = center;
        HalfSize = halfSize;
        Radius = radius;
        HalfLength = halfLength;
        Orientation = orientation;
        Name = name;
        DamageFactor = damageFactor;
        Enabled = enabled;
    }

    /// <summary>Skeleton joint name.</summary>
    public string Joint { get; }
    /// <summary>Joint index in the cooked skeleton.</summary>
    public int JointIndex { get; }
    /// <summary>Geometric primitive.</summary>
    public HitShapeKind Shape { get; }
    /// <summary>Centre in unscaled joint-local game axes (metres).</summary>
    public Vector3 Center { get; }
    /// <summary>Box half-extents in metres (zero for capsule and sphere).</summary>
    public Vector3 HalfSize { get; }
    /// <summary>Capsule or sphere radius in metres (zero for box).</summary>
    public float Radius { get; }
    /// <summary>Half of a capsule's cylinder length in metres (zero for box and sphere).</summary>
    public float HalfLength { get; }
    /// <summary>Normalized joint-local rotation quaternion.</summary>
    public Quaternion Orientation { get; }
    /// <summary>Optional shape name, or <c>null</c> when unnamed.</summary>
    public string? Name { get; }
    /// <summary>Configured damage factor (&gt;= 0; default 1).</summary>
    public float DamageFactor { get; }
    /// <summary>Initial enabled state at spawn.</summary>
    public bool Enabled { get; }
    /// <summary>Human-readable label (never null or empty).</summary>
    public string DisplayName => string.IsNullOrEmpty(Name) ? $"{Joint} ({Shape})" : Name;
}

/// <summary>Live runtime state of one child hit-shape part on a spawned creature (<see cref="CreatureHitShapes.Get"/>). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public sealed class LiveHitShape
{
    internal LiveHitShape(EntityId partEntity, int jointIndex, string? joint, string? name, float damageFactor, bool enabled, bool active)
    {
        PartEntity = partEntity;
        JointIndex = jointIndex;
        Joint = joint;
        Name = name;
        DamageFactor = damageFactor;
        Enabled = enabled;
        Active = active;
    }

    /// <summary>The spawned child collider entity carrying this hit shape group. It is on its joint while the part is
    /// <see cref="Active"/>; while the part is off it can lie up to 16 m away from it.</summary>
    public EntityId PartEntity { get; }
    /// <summary>Skeleton joint index driving this part.</summary>
    public int JointIndex { get; }
    /// <summary>Skeleton joint name when known from the creature's definition, else <c>null</c>.</summary>
    public string? Joint { get; }
    /// <summary>Optional shape name, or <c>null</c> when unnamed.</summary>
    public string? Name { get; }
    /// <summary>Damage multiplier applied to hits on this part.</summary>
    public float DamageFactor { get; }
    /// <summary>Desired enabled state of this part (changed by <see cref="CreatureHitShapes.SetEnabled"/>).</summary>
    public bool Enabled { get; }
    /// <summary>True when the child entity currently exists with its collider toggle active.</summary>
    public bool Active { get; }
    /// <summary>Human-readable label (never null or empty).</summary>
    public string DisplayName => !string.IsNullOrEmpty(Name) ? Name : !string.IsNullOrEmpty(Joint) ? Joint : $"joint#{JointIndex}";
}

/// <summary>One child collider template shared by shapes on the same joint with identical metadata and primitive kind.</summary>
internal sealed record HitShapeGroup(
    Guid TemplateGuid,
    string TemplateName,
    int JointIndex,
    string Joint,
    string? Name,
    float DamageFactor,
    bool InitialEnabled,
    Vector3 RestPos,
    Quaternion RestRot,
    HitShapeKind Kind,
    IReadOnlyList<BodyHitShape> Shapes);

internal static class BodyHitShapes
{
    internal const string BaseColliderTemplate = "Enemy_Collider_Fogger_Soldier_Chest_and_Weakspot";
    internal const string FeedbackMaterialTemplate = "Enemy_Weakspot_Vukah_Melee_Head";
    private const uint MaterialFeedbackId = 2508009118u;
    private const uint PropMaterialHash = 3036166657u;
    private const int MaxNonCapsulePerTemplate = 63;  // dataArray[0] stays disabled; 63 + 1 = 64 (growArrays limit)
    private const int MaxCapsulePerTemplate = 64;
    /// <summary>The parts of one creature from which Kiln warns about their cost; it builds more as asked.</summary>
    internal const int WarnAboveParts = 32;
    // -90 deg around Z rotates local +Y (the game's capsule axis) onto joint +X.
    private static readonly Quaternion YToX = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI * 0.5f);

    private static readonly string[] ColliderModes =
    [
        "defaultMode", "sitting", "lying", "evading", "climbingWall",
        "invisible", "swimming", "divingAlive", "flying",
    ];
    private static readonly string[] DisabledColliderModes = ["death", "divingDeath"];

    private static readonly IReadOnlyList<string> AddToggle = ["ServerToggleState"];
    // Only a drawn thing needs it. Without its place sent, a part would keep the one it was made at on the players' side.
    private static readonly IReadOnlyList<string> DropRender = ["RenderTransform"];
    private static readonly IReadOnlyDictionary<string, string> FeedbackCopy =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["CollisionFeedbackMaterialComponent"] = FeedbackMaterialTemplate };

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private static bool ValidQuat(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) &&
        q.LengthSquared() > 1e-12f;

    internal static void Validate(BlockContext ctx, BodyBlock body, string path)
    {
        if (body.HitShapes is not { Count: > 0 } shapes) return;
        var field = string.IsNullOrEmpty(path) ? "hitShapes" : $"{path}.hitShapes";
        if (body.Model == null) throw new BlockError(ctx.Block, field, "hitShapes require an authored model");

        for (var i = 0; i < shapes.Count; i++)
        {
            var at = $"{field}[{i}]";
            var s = shapes[i] ?? throw new BlockError(ctx.Block, at, "a hit shape is required");
            if (string.IsNullOrWhiteSpace(s.Joint))
                throw new BlockError(ctx.Block, $"{at}.joint", "a non-empty joint name is required");
            if (!Enum.IsDefined(s.Shape))
                throw new BlockError(ctx.Block, $"{at}.shape", $"\"{s.Shape}\": box, capsule or sphere");
            if (!Finite(s.Center))
                throw new BlockError(ctx.Block, $"{at}.center", "three finite coordinates in metres");
            if (s.Orientation is { } ori && !ValidQuat(ori))
                throw new BlockError(ctx.Block, $"{at}.orientation", "four finite non-zero quaternion components [x, y, z, w]");
            switch (s.Shape)
            {
                case HitShapeKind.Box:
                    if (s.Radius.HasValue) throw new BlockError(ctx.Block, $"{at}.radius", "only for capsule and sphere shapes");
                    if (s.HalfLength.HasValue) throw new BlockError(ctx.Block, $"{at}.halfLength", "only for capsule shapes");
                    if (s.HalfSize is not { } hs || !Finite(hs) || hs.X <= 0f || hs.Y <= 0f || hs.Z <= 0f)
                        throw new BlockError(ctx.Block, $"{at}.halfSize", "three finite positive half-extents [hx, hy, hz] in metres");
                    break;
                case HitShapeKind.Capsule:
                    if (s.HalfSize.HasValue) throw new BlockError(ctx.Block, $"{at}.halfSize", "only for box shapes");
                    if (s.Radius is not { } cr || !float.IsFinite(cr) || cr <= 0f)
                        throw new BlockError(ctx.Block, $"{at}.radius", "a finite positive radius in metres");
                    if (s.HalfLength is { } hl && (!float.IsFinite(hl) || hl < 0f))
                        throw new BlockError(ctx.Block, $"{at}.halfLength", "a finite non-negative half-length in metres");
                    break;
                case HitShapeKind.Sphere:
                    if (s.HalfSize.HasValue) throw new BlockError(ctx.Block, $"{at}.halfSize", "only for box shapes");
                    if (s.HalfLength.HasValue) throw new BlockError(ctx.Block, $"{at}.halfLength", "only for capsule shapes");
                    if (s.Radius is not { } sr || !float.IsFinite(sr) || sr <= 0f)
                        throw new BlockError(ctx.Block, $"{at}.radius", "a finite positive radius in metres");
                    break;
            }
            if (s.Name is { } nm)
            {
                if (string.IsNullOrWhiteSpace(nm) || nm.Contains('\0') || Encoding.UTF8.GetByteCount(nm) > 63)
                    throw new BlockError(ctx.Block, $"{at}.name", "non-empty UTF-8 name up to 63 bytes without NUL");
            }
            if (!float.IsFinite(s.DamageFactor) || s.DamageFactor < 0f)
                throw new BlockError(ctx.Block, $"{at}.damageFactor", $"{s.DamageFactor} must be finite and at least 0");
        }
    }

    internal static (IReadOnlyList<BodyHitShape> Shapes, IReadOnlyList<HitShapeGroup> Groups) Cooked(
        BlockContext ctx, string mod, string key, string name, BodyBlock body, NpcCompiler.Graph graph)
    {
        if (body.HitShapes is not { Count: > 0 } raw) return ([], []);
        if (graph.Game || graph.Guid == Guid.Empty || graph.Skeleton == Guid.Empty || graph.Joints is not { Count: > 0 } joints)
            throw new BlockError(ctx.Block, "body.hitShapes",
                $"cooked graph {graph.Name} has no joint list for hitShapes: cook the mod again");

        var byJoint = new Dictionary<string, int>(joints.Count, StringComparer.Ordinal);
        for (var j = 0; j < joints.Count; j++) byJoint.TryAdd(joints[j], j);

        var resolved = new List<BodyHitShape>(raw.Count);
        var buckets = new Dictionary<(int JointIndex, string Name, int FactorBits, bool Enabled, HitShapeKind Kind), List<BodyHitShape>>();
        var bucketOrder = new List<(int JointIndex, string Name, int FactorBits, bool Enabled, HitShapeKind Kind)>();

        for (var i = 0; i < raw.Count; i++)
        {
            var s = raw[i];
            if (!byJoint.TryGetValue(s.Joint, out var jidx))
                throw new BlockError(ctx.Block, $"body.hitShapes[{i}].joint",
                    $"joint '{s.Joint}' is absent from the skeleton of graph {graph.Name}");
            var ori = s.Orientation is { } q ? Quaternion.Normalize(q) : Quaternion.Identity;
            var factor = s.DamageFactor == 0f ? 0f : s.DamageFactor;  // normalize -0f to +0f
            var shape = new BodyHitShape(
                s.Joint, jidx, s.Shape, s.Center,
                s.Shape == HitShapeKind.Box ? s.HalfSize!.Value : Vector3.Zero,
                s.Shape == HitShapeKind.Box ? 0f : s.Radius!.Value,
                s.Shape == HitShapeKind.Capsule ? s.HalfLength ?? 0f : 0f,
                ori, s.Name, factor, s.Enabled);
            resolved.Add(shape);

            var gkey = (jidx, s.Name ?? "", BitConverter.SingleToInt32Bits(factor), s.Enabled, s.Shape);
            if (!buckets.TryGetValue(gkey, out var list))
            {
                list = [];
                buckets[gkey] = list;
                bucketOrder.Add(gkey);
            }
            list.Add(shape);
        }

        var groups = new List<HitShapeGroup>(bucketOrder.Count);
        // The game's record of a child template is built once while the game runs; a reload writes only its fields again.
        // So a template is named after what its record holds (the kind and number of its shapes), and a part takes the
        // next one of its make: reordered, added or removed shapes never meet a record built for others.
        var taken = new Dictionary<(HitShapeKind Kind, int Count), int>();
        foreach (var gkey in bucketOrder)
        {
            var shapes = buckets[gkey];
            var maxPer = gkey.Kind == HitShapeKind.Capsule ? MaxCapsulePerTemplate : MaxNonCapsulePerTemplate;
            var (restPos, restRot) = graph.JointRest != null && gkey.JointIndex < graph.JointRest.Count
                ? graph.JointRest[gkey.JointIndex]
                : (Vector3.Zero, Quaternion.Identity);

            for (var start = 0; start < shapes.Count; start += maxPer)
            {
                var chunk = shapes.GetRange(start, Math.Min(maxPer, shapes.Count - start));
                var make = (gkey.Kind, chunk.Count);
                var ordinal = taken[make] = taken.GetValueOrDefault(make) + 1;
                var part = $"{gkey.Kind.ToString().ToLowerInvariant()}{chunk.Count}.{ordinal}";
                var tplGuid = BlockIds.Derive(mod, "hitshape-template", $"{key}:{part}");
                var tplName = $"{mod}.{name}.hs.{part}";
                groups.Add(new HitShapeGroup(
                    tplGuid, tplName, gkey.JointIndex, joints[gkey.JointIndex],
                    gkey.Name.Length == 0 ? null : gkey.Name,
                    BitConverter.Int32BitsToSingle(gkey.FactorBits),
                    gkey.Enabled, restPos, restRot, gkey.Kind, chunk));
            }
        }
        for (var i = 0; i < raw.Count; i++)
        {
            if (!raw[i].Enabled && raw[i].Name == null)
                ctx.Warn($"body.hitShapes[{i}].enabled", "false on a shape without a name: a shape is switched by its name, so nothing can ever switch this one on. Give it a name");
        }
        if (groups.Count > WarnAboveParts)
            ctx.Warn("body.hitShapes", $"{groups.Count} parts are more than {WarnAboveParts}: Kiln builds them as asked, but each part is an entity of its own that the server moves with its joint. Shapes with the same joint, kind, name, damageFactor and enabled share one part (docs/kiln/modding/limits.md)");
        return (resolved, groups);
    }

    // The physics shape's hash. The game keeps a built shape by it for as long as it runs, so other numbers need
    // another hash: under the old one a reload would get the old shape back.
    private static uint PhysicsHash(HitShapeGroup g)
    {
        var text = new StringBuilder(g.TemplateGuid.ToString("N"));
        foreach (var s in g.Shapes)
        {
            foreach (var v in new[] { s.Center.X, s.Center.Y, s.Center.Z, s.HalfSize.X, s.HalfSize.Y, s.HalfSize.Z, s.Radius,
                         s.HalfLength, s.Orientation.X, s.Orientation.Y, s.Orientation.Z, s.Orientation.W })
                text.Append(':').Append(BitConverter.SingleToInt32Bits(v).ToString("x8"));
        }
        return (BlockIds.Fnv(text.ToString()) & 0x7FFFFFFFu) | 1u;
    }

    internal static void LowerTemplates(Lowered low, IReadOnlyList<HitShapeGroup> groups)
    {
        if (groups.Count == 0) return;
        const string Root = "ColliderResourceComponent.colliders[0]";
        var summary = new JsonArray();

        foreach (var g in groups)
        {
            var n = g.Shapes.Count;
            var fields = new JsonObject
            {
                ["CombatFlags.canBeBackstabbed"] = false,
                ["ServerTarget.canBeTargetedByNonPlayers"] = false,
                // Always start disabled at spawn: Spawn.TryEntity spawns at scale 1.0 and parent root before
                // kiln_hit_shapes writes the initial joint pose and parent scale, then toggles 0 -> 1 so Jolt
                // builds once at the exact initial scale and pose with no 1-step flash.
                ["ServerToggleState.state"] = false,
                // The server alone decides what is hit, and a part shows nothing: its place is not sent, as with the game's own weak spots.
                ["omitTransformReplication"] = true,
                [$"{Root}.joltObjects[0].hash.value"] = PhysicsHash(g),
            };
            var grow = new Dictionary<string, JsonNode>(StringComparer.Ordinal);

            if (g.Kind == HitShapeKind.Capsule)
            {
                if (n > 1) grow[$"{Root}.dataArray"] = JsonValue.Create(n);
                if (n > 1) grow[$"{Root}.joltObjects[0].shapeIndexList"] = JsonValue.Create(n);
                for (var i = 0; i < n; i++)
                {
                    var s = g.Shapes[i];
                    var q = Quaternion.Normalize(s.Orientation * YToX);
                    var axis = Vector3.Transform(Vector3.UnitY, q);
                    var offset = s.Center - axis * s.HalfLength;
                    var prefix = $"{Root}.dataArray[{i}]";
                    WriteCommonShapeFields(fields, prefix, offset, q);
                    fields[$"{prefix}.shape.radius"] = s.Radius;
                    fields[$"{prefix}.shape.length"] = s.HalfLength * 2f;
                    fields[$"{Root}.joltObjects[0].shapeIndexList[{i}]"] = i;
                }
            }
            else
            {
                var typeName = g.Kind == HitShapeKind.Box ? "BoxColliderData" : "SphereColliderData";
                grow[$"{Root}.dataArray"] = new JsonObject { ["count"] = n + 1, ["type"] = typeName };
                grow[$"{Root}.joltObjects[0].shapeIndexList"] = JsonValue.Create(n);

                // Base template starts with a CapsuleColliderData at index 0: disable it and omit index 0 from shapeIndexList.
                fields[$"{Root}.dataArray[0].enabled"] = false;
                fields[$"{Root}.dataArray[0].flags.isA"] = new JsonArray();
                fields[$"{Root}.dataArray[0].shape.radius"] = 0.01;
                fields[$"{Root}.dataArray[0].shape.length"] = 0.0;

                for (var i = 0; i < n; i++)
                {
                    var s = g.Shapes[i];
                    var idx = i + 1;
                    var prefix = $"{Root}.dataArray[{idx}]";
                    WriteCommonShapeFields(fields, prefix, s.Center, s.Orientation);
                    if (g.Kind == HitShapeKind.Box)
                    {
                        fields[$"{prefix}.shape.halfSize.x"] = s.HalfSize.X;
                        fields[$"{prefix}.shape.halfSize.y"] = s.HalfSize.Y;
                        fields[$"{prefix}.shape.halfSize.z"] = s.HalfSize.Z;
                    }
                    else
                    {
                        fields[$"{prefix}.shape.radius"] = s.Radius;
                    }
                    fields[$"{Root}.joltObjects[0].shapeIndexList[{i}]"] = idx;
                }
            }

            low.Clone("templates", g.TemplateGuid, g.TemplateName, BaseColliderTemplate, fields,
                addComponents: AddToggle, removeComponents: DropRender, copyComponents: FeedbackCopy, growArraysRaw: grow);

            summary.Add(new JsonObject
            {
                ["template"] = g.TemplateName,
                ["guid"] = g.TemplateGuid.ToString(),
                ["joint"] = g.Joint,
                ["jointIndex"] = g.JointIndex,
                ["kind"] = g.Kind.ToString().ToLowerInvariant(),
                ["name"] = g.Name,
                ["damageFactor"] = g.DamageFactor,
                ["enabled"] = g.InitialEnabled,
                ["shapes"] = n,
            });
        }
        low.Json["hitShapes"] = summary;
    }

    private static void WriteCommonShapeFields(JsonObject fields, string prefix, Vector3 offset, Quaternion orientation)
    {
        fields[$"{prefix}.flags.isA"] = new JsonArray("Combat");
        fields[$"{prefix}.enabled"] = true;
        fields[$"{prefix}.offset.x"] = offset.X;
        fields[$"{prefix}.offset.y"] = offset.Y;
        fields[$"{prefix}.offset.z"] = offset.Z;
        fields[$"{prefix}.orientation.x"] = orientation.X;
        fields[$"{prefix}.orientation.y"] = orientation.Y;
        fields[$"{prefix}.orientation.z"] = orientation.Z;
        fields[$"{prefix}.orientation.w"] = orientation.W;
        fields[$"{prefix}.materialFeedbackId.value"] = MaterialFeedbackId;
        fields[$"{prefix}.propMaterialHash.value"] = PropMaterialHash;
        foreach (var mode in ColliderModes) fields[$"{prefix}.colliderModeSetup.{mode}"] = true;
        foreach (var mode in DisabledColliderModes) fields[$"{prefix}.colliderModeSetup.{mode}"] = false;
    }
}

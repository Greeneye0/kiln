// SPDX-License-Identifier: MIT
// Prop extents (33.x, api-geometry): Build.PropBounds and Build.PropsOverlapping over kiln.build's prop_geometry and
// props_overlapping (native/core/abi/services/kiln_build.h "Prop extents"; docs/kiln/services/prop-geometry-and-attachments.md).
using System.Buffers;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Which extent of a prop a query compares. Since 0.2.0-dev.33.3.</summary>
public enum PropExtent
{
    /// <summary>The prop's model: the box enclosing every part's drawn model.</summary>
    Model = 1,

    /// <summary>The template's authored collision shapes at each part's current pose. This cannot prove physics
    /// registration, contact or clearance.</summary>
    Collider = 2,
}

/// <summary>Names for <see cref="PropExtent"/>. Since 0.2.0-dev.33.3.</summary>
public static class PropExtents
{
    /// <summary>What players call <paramref name="extent"/>; never null or empty.</summary>
    /// <remarks>Any thread.</remarks>
    public static string DisplayName(PropExtent extent) => extent switch
    {
        PropExtent.Model => "Model",
        PropExtent.Collider => "Collider",
        _ => $"Extent {(int)extent}",
    };
}

/// <summary>A closed axis-aligned box in world metres (+Y up). Touching faces, edges and corners overlap. Since 0.2.0-dev.33.3.</summary>
/// <param name="Min">The low corner.</param>
/// <param name="Max">The high corner (not below <paramref name="Min"/> on any axis).</param>
public sealed record WorldAabb(WorldPosition Min, WorldPosition Max)
{
    /// <summary>The box's centre.</summary>
    public WorldPosition Center => new(Midpoint(Min.X, Max.X), Midpoint(Min.Y, Max.Y), Midpoint(Min.Z, Max.Z));

    private static double Midpoint(double a, double b) => double.IsFinite(a + b) ? (a + b) / 2 : a / 2 + b / 2;

    internal bool Valid => double.IsFinite(Min.X) && double.IsFinite(Min.Y) && double.IsFinite(Min.Z) &&
                           double.IsFinite(Max.X) && double.IsFinite(Max.Y) && double.IsFinite(Max.Z) &&
                           Min.X <= Max.X && Min.Y <= Max.Y && Min.Z <= Max.Z;

    /// <summary>Whether <paramref name="position"/> is inside or on a finite, ordered box.</summary>
    public bool Contains(WorldPosition position) =>
        Valid && position.X >= Min.X && position.X <= Max.X && position.Y >= Min.Y && position.Y <= Max.Y &&
        position.Z >= Min.Z && position.Z <= Max.Z;

    /// <summary>Whether the two finite, ordered boxes share any point. Touching counts.</summary>
    public bool Intersects(WorldAabb other) =>
        Valid && other.Valid &&
        Max.X >= other.Min.X && Min.X <= other.Max.X && Max.Y >= other.Min.Y && Min.Y <= other.Max.Y &&
        Max.Z >= other.Min.Z && Min.Z <= other.Max.Z;

    /// <summary>The box as players read it; never null or empty.</summary>
    public string DisplayName => FormattableString.Invariant(
        $"{Max.X - Min.X:0.##} x {Max.Y - Min.Y:0.##} x {Max.Z - Min.Z:0.##} m at ({Center.X:0.##}, {Center.Y:0.##}, {Center.Z:0.##})");
}

/// <summary>A prop's extents. Unknown is never empty: a null <see cref="Model"/> with <see cref="ModelKnown"/> false is
/// unknown (see <see cref="Reason"/>), with <see cref="ModelKnown"/> true the prop is known to draw no model. Since 0.2.0-dev.33.3.</summary>
/// <param name="Prop">The prop (its template, transform and item).</param>
/// <param name="Model">The world box enclosing every part's model box (each part's eight corners moved by its own
/// transform); null when unknown or when the prop has no model.</param>
/// <param name="HasVisibleModel">True: some part draws known geometry and is not hidden (the game's Hide flag); false:
/// known to draw nothing (no model, an empty model, or hidden); null: not known. Independent of camera and occlusion.</param>
/// <param name="Reason">Why the requested extent is unknown. A known extent can still have unknown visibility.</param>
public sealed record PropGeometry(PlacedProp Prop, WorldAabb? Model, bool? HasVisibleModel, string Reason)
{
    /// <summary>The model extent is known: <see cref="Model"/> is the box, or null because the prop has no model.</summary>
    public bool ModelKnown { get; init; } = Model is not null;

    /// <summary>The authored collider box when queried with <see cref="PropExtent.Collider"/>. Null for a known
    /// empty set of shapes, an unknown extent or a model-only query. See <see cref="ColliderKnown"/>.</summary>
    public WorldAabb? Collider { get; init; }

    /// <summary>True if every loaded part's authored shapes were measured or known absent.</summary>
    public bool ColliderKnown { get; init; }

    /// <summary>Which extent matched the query box (<see cref="Build.PropsOverlapping"/> only; null from
    /// <see cref="Build.PropBounds"/> and <see cref="Build.PropColliderBounds"/>).</summary>
    public PropExtent? MatchedBy { get; init; }

    /// <summary>The entities measured: the prop and its loaded parts (children).</summary>
    public int Parts { get; init; }

    /// <summary>The prop's name as players read it (<see cref="PlacedProp.DisplayName"/>); never null or empty.</summary>
    public string DisplayName => Prop?.DisplayName ?? "Prop";
}

/// <summary>The props whose extent meets a box (<see cref="Build.PropsOverlapping"/>). Since 0.2.0-dev.33.3.</summary>
/// <param name="Matches">Every prop known to match, ascending entity id. Known matches are listed even when the answer is
/// incomplete.</param>
/// <param name="Complete">True when every loaded candidate was decided and the query cells were resident. An unloaded
/// prop outside those cells might still reach the box. This does not establish placement clearance. A collider query can
/// decide some props whose extent is unknown: a prop whose shapes can be read but not placed (they hang on a slot other
/// than the root, or the template has several modes) is no match when it cannot reach the box.</param>
/// <param name="Reason">Why the answer is incomplete, as players read it; empty when <paramref name="Complete"/>.</param>
public sealed record PropOverlap(IReadOnlyList<PropGeometry> Matches, bool Complete, string Reason)
{
    /// <summary>Candidates examined (top-level props of the filter that are loaded).</summary>
    public int Scanned { get; init; }

    /// <summary>Candidates whose requested extent could neither match nor be ruled out.</summary>
    public int Undecided { get; init; }

    /// <summary>The answer as players read it; never null or empty.</summary>
    public string DisplayName => Matches is null ? "Props" : Matches.Count == 1
        ? Complete ? "1 prop" : "1 prop (maybe more)"
        : Complete ? $"{Matches.Count} props" : $"{Matches.Count} props (maybe more)";
}

public static partial class Build
{
    // Like Terrain.BackendFactory, installed only by an offline harness and cleared when it ends.
    internal static Func<EntityId, PropExtent, PropGeometry?>? OfflineBounds { get; set; }
    internal static Func<WorldAabb, PropFilter, PropExtent, PropOverlap>? OfflineOverlap { get; set; }

    /// <summary>The capability rows of prop extents (kiln.build reports them; Kiln.Build lowers them for an older table).</summary>
    internal static class GeometryCaps
    {
        public const string ModelBounds = "build.prop_model_bounds";
        public const string Overlap = "build.props_overlap";
        public const string ColliderBounds = "build.prop_collider_bounds";
        public const string ColliderOverlap = "build.props_overlap_collider";
        public static readonly string[] All = [ModelBounds, Overlap, ColliderBounds, ColliderOverlap];
    }

    /// <summary>A prop's model extent and whether it draws anything, read on the server world's step (a host's
    /// too). Null when no such entity exists, or it is a player, creature, pet, farm animal, NPC, active projectile or
    /// animal bait. Each measurement scans the loaded entities, so for many props use <see cref="PropsOverlapping"/>.
    /// On a dedicated server the model extent is unknown (its game data has no models; <c>build.prop_model_bounds</c>).
    /// Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="KilnUnavailableException">kiln.build is not running, or is older than prop extents.</exception>
    /// <exception cref="BuildException">No server world runs in this process (a joined client or the menu).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static PropGeometry? PropBounds(EntityId entity) => ReadPropBounds(entity, PropExtent.Model);

    /// <summary>Measure the authored collision shapes of a prop and its loaded children in world metres, including
    /// on dedicated servers. Uses the current part transforms and leaves model visibility unknown. Returns null for
    /// a missing entity, player, creature, pet, farm animal, NPC, active projectile or animal bait. Read
    /// <see cref="PropGeometry.Reason"/> for an unknown extent.</summary>
    /// <exception cref="KilnUnavailableException">The service or requested extent API is missing.</exception>
    /// <exception cref="BuildException">The server world is not available.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static PropGeometry? PropColliderBounds(EntityId entity) => ReadPropBounds(entity, PropExtent.Collider);

    private static unsafe PropGeometry? ReadPropBounds(EntityId entity, PropExtent extent)
    {
        var collider = extent == PropExtent.Collider;
        var operation = collider ? "Build.PropColliderBounds" : "Build.PropBounds";
        if (OfflineBounds is { } offline)
        {
            Services.RequireTickThread(operation);
            return offline(entity, extent);
        }
        var t = PropGeometryNative.Of(Require(operation));
        var ct = collider ? PropGeometryNative.Colliders(t) : null;
        if (collider && ct == null) throw GeometryOlder(GeometryCaps.ColliderBounds);
        if (t == null) throw GeometryOlder(GeometryCaps.ModelBounds);
        if (!ServerWorldLinks.Here) throw new BuildException("no server world on this thread", BuildNative.Unavailable);
        PropGeometryNative.Geometry g = default;
        g.Size = (uint)sizeof(PropGeometryNative.Geometry);
        var rc = collider ? ct->PropColliderBounds(entity.Value, &g) : t->PropGeometry(entity.Value, &g);
        if (rc is BuildNative.NotFound or PropGeometryNative.InvalidArgument) return null;
        Check(rc, collider ? "prop_collider_bounds" : "prop_geometry");
        var prop = ToProp(&g.Prop);
        if (prop.Entity != entity || entity.IsNone || entity.IsPlayer || prop.Kind is TemplateKind.Creature or TemplateKind.Npc)
            throw new BuildException("invalid prop identity in bounds reply");
        return PropGeometryNative.ToGeometry(&g, prop, matchable: false, extent);
    }

    /// <summary>The props of <paramref name="filter"/> whose <paramref name="extent"/> meets the closed box between
    /// <paramref name="min"/> and <paramref name="max"/> (corners in any order), read on the server world's step (a host's
    /// too). Every loaded prop is compared by its extent, never by its origin: a large prop whose origin is outside the box
    /// still matches. Known matches are listed even when another prop's extent is unknown; <see cref="PropOverlap.Complete"/>
    /// says whether the list is all of them. A collider query rules out by distance a prop whose shapes can be read but not
    /// placed, such as a secret bookshelf door; it stays undecided near the box and is never a match. Since
    /// 0.2.0-dev.33.3.</summary>
    /// <remarks>Scans the loaded entities even for a small box. More than 1,024 matches require a second scan.
    /// Use <see cref="PropExtent.Collider"/> for authored shapes, including on dedicated servers. Each match
    /// carries just the requested extent. A matching box cannot establish a physics contact or placement clearance.</remarks>
    /// <exception cref="ArgumentException">A coordinate is NaN or infinite.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="extent"/> is not a <see cref="PropExtent"/> or the filter has unknown bits.</exception>
    /// <exception cref="KilnUnavailableException">kiln.build is not running, or is older than prop extents.</exception>
    /// <exception cref="BuildException">No server world runs in this process (a joined client or the menu).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe PropOverlap PropsOverlapping(WorldPosition min, WorldPosition max, PropExtent extent = PropExtent.Model,
        PropFilter filter = PropFilter.Placed)
    {
        if (!Finite(min) || !Finite(max)) throw new ArgumentException("a corner is NaN or infinite", nameof(min));
        if (extent is not (PropExtent.Model or PropExtent.Collider))
            throw new ArgumentOutOfRangeException(nameof(extent), extent, "not a PropExtent");
        if ((filter & ~(PropFilter.All | PropFilter.Saved | PropFilter.Placed)) != 0)
            throw new ArgumentOutOfRangeException(nameof(filter), filter, "unrecognized prop filter bits");
        var box = new WorldAabb(new(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z)),
            new(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z)));
        if (OfflineOverlap is { } offline)
        {
            Services.RequireTickThread("Build.PropsOverlapping");
            return offline(box, filter, extent);
        }
        var t = PropGeometryNative.Of(Require("Build.PropsOverlapping"));
        if (extent == PropExtent.Collider && PropGeometryNative.Colliders(t) == null) throw GeometryOlder(GeometryCaps.ColliderOverlap);
        if (t == null) throw GeometryOlder(GeometryCaps.Overlap);
        if (!ServerWorldLinks.Here) throw new BuildException("no server world on this thread", BuildNative.Unavailable);
        var q = new PropGeometryNative.OverlapQuery
        {
            Size = (uint)sizeof(PropGeometryNative.OverlapQuery), Extent = (uint)extent, Filter = (uint)filter,
            Min = new(box.Min.X, box.Min.Y, box.Min.Z),
            Max = new(box.Max.X, box.Max.Y, box.Max.Z),
        };
        return PropGeometryNative.Query(t, &q, box, filter, extent);
    }

    private static bool Finite(WorldPosition p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);

    private static KilnUnavailableException GeometryOlder(string capability)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(capability, capability is GeometryCaps.ColliderBounds or GeometryCaps.ColliderOverlap
            ? "kiln.build is older than authored collider bounds" : "kiln.build is older than prop extents (0.2.0-dev.33.3)");
    }
}

/// <summary>kiln.build's prop extent records and members (kiln_build.h, since 0.2.0-dev.33.3 at offset 240), and their conversion.</summary>
internal static unsafe class PropGeometryNative
{
    public const int InvalidArgument = 1;

    public const uint FModel = 1u << 0, FCollider = 1u << 1, FVisibleKnown = 1u << 2, FVisible = 1u << 3,
        FMatchModel = 1u << 4, FMatchCollider = 1u << 5, FModelNone = 1u << 6, FColliderNone = 1u << 7;

    public const uint IModelUnknown = 1u << 0, IColliderUnknown = 1u << 1, IUnloaded = 1u << 2, IUnproved = 1u << 3,
        IParts = 1u << 4, IFilter = 1u << 5;

    // KilnBuildPropGeometry (288 bytes)
    [StructLayout(LayoutKind.Sequential)]
    public struct Geometry
    {
        public uint Size, Flags;
        public BuildNative.PropInfo Prop;
        public fixed double ModelMin[3];
        public fixed double ModelMax[3];
        public uint ModelReason, Parts, Incarnation;
    }

    // KilnBuildOverlapQuery (64 bytes)
    [StructLayout(LayoutKind.Sequential)]
    public struct OverlapQuery
    {
        public uint Size, Extent, Filter, Reserved;
        public BuildNative.Vec3 Min, Max;
    }

    // KilnBuildOverlapResult (24 bytes)
    [StructLayout(LayoutKind.Sequential)]
    public struct OverlapResult
    {
        public uint Size, Complete, Incomplete, Scanned, Count, Undecided;
    }

    // the table through write_blocks (232) and the two members at 240
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public BuildNative.TableZones Zones;
        public void* WriteBlocks;
        public void* KeptChunks;  // 0.2.0-dev.33.2 at 240 (KeptChunks.cs)
        public delegate* unmanaged[Cdecl]<uint, Geometry*, int> PropGeometry;
        public delegate* unmanaged[Cdecl]<OverlapQuery*, Geometry*, nuint, OverlapResult*, int> PropsOverlapping;
    }

    /// <summary>The table with prop extents when this kiln.build has them, else null.</summary>
    public static Table* Of(BuildNative.Table* t) =>
        t != null && sizeof(Geometry) == 288 && sizeof(OverlapQuery) == 64 && sizeof(OverlapResult) == 24 && sizeof(Table) == 264 &&
        t->Header.Version >= 1 && t->Header.Size >= (uint)sizeof(Table) && ((Table*)t)->PropGeometry != null && ((Table*)t)->PropsOverlapping != null
            ? (Table*)t
            : null;

    [StructLayout(LayoutKind.Sequential)]
    public struct ColliderTable
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<uint, Geometry*, int> PropColliderBounds;
    }

    public static ColliderTable* Colliders(Table* t) =>
        t != null && sizeof(ColliderTable) == 272 && ((BuildNative.Table*)t)->Header.Size >= sizeof(ColliderTable) &&
        ((ColliderTable*)t)->PropColliderBounds != null ? (ColliderTable*)t : null;

    /// <summary>A reason code as players read it.</summary>
    public static string ReasonText(uint reason) => reason switch
    {
        1 => "this process has no model data (a dedicated server)",
        2 => "the game's model layout is not readable on this build",
        3 => "model data is not ready yet",
        4 => "a part's model is not loaded here",
        5 => "a part has no readable transform",
        6 => "the model resolver (kiln.visuals) is not loaded",
        7 => "a part's transform is not finite",
        8 => "a part changed or its parent chain could not be followed",
        9 => "not qualified on this game build",
        10 => "collider data is missing or a shape, mode or slot is unsupported",
        _ => $"unknown ({reason})",
    };

    public static PropGeometry ToGeometry(Geometry* g, PlacedProp prop, bool matchable, PropExtent extent = PropExtent.Model)
    {
        // The reply has always been 288 bytes. A collider request reuses its
        // two corner slots with a distinct set of flags and no model claims.
        var collider = extent == PropExtent.Collider;
        var present = (g->Flags & (collider ? FCollider : FModel)) != 0;
        var empty = (g->Flags & (collider ? FColliderNone : FModelNone)) != 0;
        var visibleSet = (g->Flags & FVisible) != 0;
        var visibleKnown = (g->Flags & FVisibleKnown) != 0;
        var conflicts = collider ? FModel | FModelNone | FMatchModel | FVisible | FVisibleKnown
                                 : FCollider | FColliderNone | FMatchCollider;
        var known = g->Size >= sizeof(Geometry) && g->Prop.Size >= sizeof(BuildNative.PropInfo) &&
                    g->Parts is > 0 and <= int.MaxValue && present != empty && g->ModelReason == 0 &&
                    (g->Flags & conflicts) == 0 && (!visibleSet || (visibleKnown && present));
        for (var i = 0; present && known && i < 3; i++)
            known = double.IsFinite(g->ModelMin[i]) && double.IsFinite(g->ModelMax[i]) && g->ModelMin[i] <= g->ModelMax[i];
        WorldAabb? box = known && present
            ? new(new(g->ModelMin[0], g->ModelMin[1], g->ModelMin[2]), new(g->ModelMax[0], g->ModelMax[1], g->ModelMax[2]))
            : null;
        bool? visible = known && visibleKnown ? visibleSet : null;
        var reason = known ? "" : (collider ? "collider: " : "model: ") +
            ReasonText(g->ModelReason == 0 ? (collider ? 10u : 3u) : g->ModelReason);
        return new PropGeometry(prop, collider ? null : box, visible, reason)
        {
            ModelKnown = !collider && known, Collider = collider ? box : null, ColliderKnown = collider && known,
            MatchedBy = matchable && box is not null && (g->Flags & (collider ? FMatchCollider : FMatchModel)) != 0 ? extent : null,
            Parts = g->Parts <= int.MaxValue ? (int)g->Parts : 0,
        };
    }

    /// <summary>Room for the first pass. A call walks every loaded entity, so a second pass costs as much as the first.</summary>
    public const int FirstRoom = 1024;

    /// <summary>One overlap query over <paramref name="t"/>: one pass for up to <see cref="FirstRoom"/> matches, then one
    /// more sized by the count. The pooled rows never leave this method: every record is copied.</summary>
    public static PropOverlap Query(Table* t, OverlapQuery* q, WorldAabb box, PropFilter filter, PropExtent extent)
    {
        var cap = FirstRoom;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var buf = ArrayPool<Geometry>.Shared.Rent(cap);
            try
            {
                // A rented array holds an earlier query's rows: kiln.build reads each record's size and writes the matches.
                Array.Clear(buf, 0, cap);
                for (var i = 0; i < cap; i++) buf[i].Size = (uint)sizeof(Geometry);
                OverlapResult r = default;
                r.Size = (uint)sizeof(OverlapResult);
                int rc;
                fixed (Geometry* b = buf) rc = t->PropsOverlapping(q, b, (nuint)cap, &r);
                if (rc == BuildNative.BufferTooSmall)
                {
                    if (r.Count <= cap || r.Count > int.MaxValue / sizeof(Geometry))
                        throw new BuildException("invalid prop overlap capacity");
                    cap = (int)r.Count;
                    continue;
                }
                Build.Check(rc, "props_overlapping");
                if (r.Count > cap || r.Scanned > int.MaxValue || r.Undecided > int.MaxValue)
                    throw new BuildException("invalid prop overlap count");
                var list = new List<PropGeometry>((int)r.Count);
                fixed (Geometry* b = buf)
                    for (var i = 0; i < (int)r.Count; i++) list.Add(ToGeometry(b + i, Build.ToProp(&b[i].Prop), matchable: true, extent));
                return ToOverlap(list, r, box, filter, extent);
            }
            finally
            {
                ArrayPool<Geometry>.Shared.Return(buf);
            }
        }
        throw new BuildException("prop overlap changed during the server step");
    }

    public static PropOverlap ToOverlap(IReadOnlyList<PropGeometry> matches, OverlapResult r,
        WorldAabb? box = null, PropFilter filter = PropFilter.All, PropExtent extent = PropExtent.Model)
    {
        var parts = new List<string>();
        if ((r.Incomplete & IModelUnknown) != 0) parts.Add("some props' model extents are unknown");
        if ((r.Incomplete & IColliderUnknown) != 0) parts.Add("some props' collider extents are unknown");
        if ((r.Incomplete & IUnloaded) != 0) parts.Add("a streaming cell of the box is not loaded");
        if ((r.Incomplete & IUnproved) != 0) parts.Add("cell residency could not be checked");
        if ((r.Incomplete & IParts) != 0) parts.Add("a prop's parts could not be followed");
        if ((r.Incomplete & IFilter) != 0) parts.Add("a prop's save flags are unknown");
        // Partial answers may still be consumed. Every returned row must independently prove its match.
        List<PropGeometry>? verified = null;
        uint previous = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var p = m.Prop;
            var measured = extent == PropExtent.Collider ? m.Collider : m.Model;
            if ((extent == PropExtent.Collider ? m.ColliderKnown : m.ModelKnown) && m.MatchedBy == extent &&
                measured != null && (box == null || measured.Intersects(box)) && p.Entity.Value > previous && !p.Entity.IsPlayer &&
                p.Kind is not (TemplateKind.Creature or TemplateKind.Npc) &&
                (p.Kind != TemplateKind.Pickup || filter.HasFlag(PropFilter.All)) &&
                (!filter.HasFlag(PropFilter.Placed) || p.Flags.HasFlag(PropFlags.Placed)) &&
                (!filter.HasFlag(PropFilter.Saved) || p.Flags.HasFlag(PropFlags.Saved)))
            {
                previous = p.Entity.Value;
                verified?.Add(m);
            }
            else verified ??= matches.Take(i).ToList();
        }
        var complete = r.Size >= sizeof(OverlapResult) && r.Complete == 1 && r.Incomplete == 0 && r.Undecided == 0 &&
                       r.Count == matches.Count && r.Count <= r.Scanned && verified == null;
        if (!complete && parts.Count == 0) parts.Add("not every candidate could be decided");
        return new PropOverlap(verified ?? matches, complete, complete ? "" : string.Join("; ", parts))
        {
            Scanned = (int)r.Scanned, Undecided = (int)r.Undecided,
        };
    }
}

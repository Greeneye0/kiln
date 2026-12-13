// SPDX-License-Identifier: MIT
// Prop extents (33.x, api-geometry): Build.PropBounds and Build.PropsOverlapping over kiln.build's prop_geometry and
// props_overlapping (native/core/abi/services/kiln_build.h "Prop extents"; docs/kiln/services/prop-geometry-and-attachments.md).
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Which extent of a prop a query compares. Since 33.x.</summary>
public enum PropExtent
{
    /// <summary>The prop's model: the box enclosing every part's drawn model (keen::RenderModel.boundingBox).</summary>
    Model = 1,
    /// <summary>The prop's physics shapes. No game build has a qualified reading of them yet (<c>build.prop_collider_bounds</c>).</summary>
    Collider = 2,
    /// <summary>Either: a match by one extent is a match; a miss needs both extents known to miss.</summary>
    Either = 3,
}

/// <summary>Names for <see cref="PropExtent"/>. Since 33.x.</summary>
public static class PropExtents
{
    /// <summary>What players call <paramref name="extent"/>; never null or empty.</summary>
    /// <remarks>Any thread.</remarks>
    public static string DisplayName(PropExtent extent) => extent switch
    {
        PropExtent.Model => "Model",
        PropExtent.Collider => "Collider",
        PropExtent.Either => "Model or collider",
        _ => $"Extent {(int)extent}",
    };
}

/// <summary>A closed axis-aligned box in world metres (+Y up). Touching faces, edges and corners overlap. Since 33.x.</summary>
/// <param name="Min">The low corner.</param>
/// <param name="Max">The high corner (not below <paramref name="Min"/> on any axis).</param>
public sealed record WorldAabb(WorldPosition Min, WorldPosition Max)
{
    /// <summary>The box's centre.</summary>
    public WorldPosition Center => new((Min.X + Max.X) / 2, (Min.Y + Max.Y) / 2, (Min.Z + Max.Z) / 2);

    /// <summary>Whether <paramref name="position"/> is inside or on the box.</summary>
    public bool Contains(WorldPosition position) =>
        position.X >= Min.X && position.X <= Max.X && position.Y >= Min.Y && position.Y <= Max.Y &&
        position.Z >= Min.Z && position.Z <= Max.Z;

    /// <summary>Whether the two closed boxes share any point (touching counts).</summary>
    public bool Intersects(WorldAabb other) =>
        Max.X >= other.Min.X && Min.X <= other.Max.X && Max.Y >= other.Min.Y && Min.Y <= other.Max.Y &&
        Max.Z >= other.Min.Z && Min.Z <= other.Max.Z;

    /// <summary>The box as players read it; never null or empty.</summary>
    public string DisplayName => FormattableString.Invariant(
        $"{Max.X - Min.X:0.##} x {Max.Y - Min.Y:0.##} x {Max.Z - Min.Z:0.##} m at ({Center.X:0.##}, {Center.Y:0.##}, {Center.Z:0.##})");
}

/// <summary>A prop's extents. Unknown is never empty: a null <see cref="Model"/> with <see cref="ModelKnown"/> false is
/// unknown (see <see cref="Reason"/>), with <see cref="ModelKnown"/> true the prop is known to draw no model. Since 33.x.</summary>
/// <param name="Prop">The prop (its template, transform and item).</param>
/// <param name="Model">The world box enclosing every part's model box (each part's eight corners moved by its own
/// transform); null when unknown or when the prop has no model.</param>
/// <param name="Collider">The same for the parts' physics shapes; null until a game build qualifies that reading.</param>
/// <param name="HasVisibleModel">True: some part draws known geometry and is not hidden (the game's Hide flag); false:
/// known to draw nothing (no model, an empty model, or hidden); null: not known. Independent of camera and occlusion.</param>
/// <param name="Reason">Why an extent is unknown, as players read it; empty when every extent is known.</param>
public sealed record PropGeometry(PlacedProp Prop, WorldAabb? Model, WorldAabb? Collider, bool? HasVisibleModel, string Reason)
{
    /// <summary>The model extent is known: <see cref="Model"/> is the box, or null because the prop has no model.</summary>
    public bool ModelKnown { get; init; }

    /// <summary>The collider extent is known: <see cref="Collider"/> is the box, or null because the prop has no collider.</summary>
    public bool ColliderKnown { get; init; }

    /// <summary>Which extent matched the query box (<see cref="Build.PropsOverlapping"/> only; null from
    /// <see cref="Build.PropBounds"/>).</summary>
    public PropExtent? MatchedBy { get; init; }

    /// <summary>The entities measured: the prop and its loaded parts (children).</summary>
    public int Parts { get; init; }

    /// <summary>The prop's name as players read it (<see cref="PlacedProp.DisplayName"/>); never null or empty.</summary>
    public string DisplayName => Prop.DisplayName;
}

/// <summary>The props whose extent meets a box (<see cref="Build.PropsOverlapping"/>). Since 33.x.</summary>
/// <param name="Matches">Every prop known to match, ascending entity id. Known matches are listed even when the answer is
/// incomplete.</param>
/// <param name="Complete">True: <paramref name="Matches"/> are all the props of the filter whose requested extent meets the
/// box (every candidate's extent was known, and every streaming cell within 256 m of the box is loaded). False: there may
/// be more; <paramref name="Reason"/> says why.</param>
/// <param name="Reason">Why the answer is incomplete, as players read it; empty when <paramref name="Complete"/>.</param>
public sealed record PropOverlap(IReadOnlyList<PropGeometry> Matches, bool Complete, string Reason)
{
    /// <summary>Candidates examined (top-level props of the filter that are loaded).</summary>
    public int Scanned { get; init; }

    /// <summary>Candidates whose requested extent could neither match nor be ruled out.</summary>
    public int Undecided { get; init; }

    /// <summary>The answer as players read it; never null or empty.</summary>
    public string DisplayName => Matches.Count == 1
        ? Complete ? "1 prop" : "1 prop (maybe more)"
        : Complete ? $"{Matches.Count} props" : $"{Matches.Count} props (maybe more)";
}

public static partial class Build
{
    /// <summary>The capability rows of prop extents (kiln.build reports them; Kiln.Build lowers them for an older table).</summary>
    internal static class GeometryCaps
    {
        public const string ModelBounds = "build.prop_model_bounds";
        public const string ColliderBounds = "build.prop_collider_bounds";
        public const string Overlap = "build.props_overlap";
        public static readonly string[] All = [ModelBounds, ColliderBounds, Overlap];
    }

    /// <summary>A prop's model and collider extents and whether it draws anything, read on the server world's step (a host's
    /// too). Null when no such entity exists, or it is a player, creature or NPC. Each call walks the loaded entities once:
    /// for many props use <see cref="PropsOverlapping"/>. On a dedicated server the model extent is unknown (its game data
    /// has no models; <c>build.prop_model_bounds</c>). Since 33.x.</summary>
    /// <exception cref="KilnUnavailableException">kiln.build is not running, or is older than prop extents.</exception>
    /// <exception cref="BuildException">No server world runs in this process (a joined client or the menu).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe PropGeometry? PropBounds(EntityId entity)
    {
        var t = PropGeometryNative.Of(Require("Build.PropBounds"));
        if (t == null) throw GeometryOlder();
        PropGeometryNative.Geometry g = default;
        g.Size = (uint)sizeof(PropGeometryNative.Geometry);
        var rc = t->PropGeometry(entity.Value, &g);
        if (rc is BuildNative.NotFound or PropGeometryNative.InvalidArgument) return null;
        Check(rc, "prop_geometry");
        return PropGeometryNative.ToGeometry(&g, ToProp(&g.Prop), matchable: false);
    }

    /// <summary>The props of <paramref name="filter"/> whose <paramref name="extent"/> meets the closed box between
    /// <paramref name="min"/> and <paramref name="max"/> (corners in any order), read on the server world's step (a host's
    /// too). Every loaded prop is compared by its extent, never by its origin: a large prop whose origin is outside the box
    /// still matches. Known matches are listed even when another prop's extent is unknown; <see cref="PropOverlap.Complete"/>
    /// says whether the list is all of them. Since 33.x.</summary>
    /// <exception cref="ArgumentException">A coordinate is NaN or infinite.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="extent"/> is not a <see cref="PropExtent"/>.</exception>
    /// <exception cref="KilnUnavailableException">kiln.build is not running, or is older than prop extents.</exception>
    /// <exception cref="BuildException">No server world runs in this process (a joined client or the menu).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe PropOverlap PropsOverlapping(WorldPosition min, WorldPosition max, PropExtent extent = PropExtent.Either,
        PropFilter filter = PropFilter.Placed)
    {
        if (!Finite(min) || !Finite(max)) throw new ArgumentException("a corner is NaN or infinite", nameof(min));
        if (extent is not (PropExtent.Model or PropExtent.Collider or PropExtent.Either))
            throw new ArgumentOutOfRangeException(nameof(extent), extent, "not a PropExtent");
        var t = PropGeometryNative.Of(Require("Build.PropsOverlapping"));
        if (t == null) throw GeometryOlder();
        var q = new PropGeometryNative.OverlapQuery
        {
            Size = (uint)sizeof(PropGeometryNative.OverlapQuery), Extent = (uint)extent, Filter = (uint)filter,
            Min = new(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z)),
            Max = new(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z)),
        };
        var cap = 64;
        while (true)
        {
            var buf = new PropGeometryNative.Geometry[cap];
            for (var i = 0; i < cap; i++) buf[i].Size = (uint)sizeof(PropGeometryNative.Geometry);
            PropGeometryNative.OverlapResult r = default;
            r.Size = (uint)sizeof(PropGeometryNative.OverlapResult);
            int rc;
            fixed (PropGeometryNative.Geometry* b = buf) rc = t->PropsOverlapping(&q, b, (nuint)cap, &r);
            if (rc == BuildNative.BufferTooSmall || r.Count > cap)
            {
                cap = (int)r.Count + 16;
                continue;
            }
            Check(rc, "props_overlapping");
            var list = new List<PropGeometry>((int)r.Count);
            fixed (PropGeometryNative.Geometry* b = buf)
                for (var i = 0; i < (int)r.Count; i++) list.Add(PropGeometryNative.ToGeometry(b + i, ToProp(&b[i].Prop), matchable: true));
            return PropGeometryNative.ToOverlap(list, r);
        }
    }

    private static bool Finite(WorldPosition p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);

    private static KilnUnavailableException GeometryOlder()
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(GeometryCaps.ModelBounds, "kiln.build is older than prop extents (33.x)");
    }
}

/// <summary>kiln.build's prop extent records and members (kiln_build.h, since 33.x at offset 240), and their conversion.</summary>
internal static unsafe class PropGeometryNative
{
    public const int InvalidArgument = 1;

    public const uint FModel = 1u << 0, FCollider = 1u << 1, FVisibleKnown = 1u << 2, FVisible = 1u << 3,
        FMatchModel = 1u << 4, FMatchCollider = 1u << 5, FModelNone = 1u << 6, FColliderNone = 1u << 7;

    public const uint IModelUnknown = 1u << 0, IColliderUnknown = 1u << 1, IUnloaded = 1u << 2, IUnproved = 1u << 3,
        IParts = 1u << 4;

    // KilnBuildPropGeometry (336 bytes)
    [StructLayout(LayoutKind.Sequential)]
    public struct Geometry
    {
        public uint Size, Flags;
        public BuildNative.PropInfo Prop;
        public fixed double ModelMin[3];
        public fixed double ModelMax[3];
        public fixed double ColliderMin[3];
        public fixed double ColliderMax[3];
        public uint ModelReason, ColliderReason, Parts, Incarnation;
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
        public delegate* unmanaged[Cdecl]<uint, Geometry*, int> PropGeometry;
        public delegate* unmanaged[Cdecl]<OverlapQuery*, Geometry*, nuint, OverlapResult*, int> PropsOverlapping;
    }

    /// <summary>The table with prop extents when this kiln.build has them, else null.</summary>
    public static Table* Of(BuildNative.Table* t) =>
        t != null && sizeof(Geometry) == 336 && sizeof(OverlapQuery) == 64 && sizeof(OverlapResult) == 24 && sizeof(Table) == 256 &&
        t->Header.Size >= (uint)sizeof(Table) && ((Table*)t)->PropGeometry != null && ((Table*)t)->PropsOverlapping != null
            ? (Table*)t
            : null;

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
        8 => "a part's parent chain could not be followed",
        9 => "not qualified on this game build",
        _ => $"unknown ({reason})",
    };

    public static PropGeometry ToGeometry(Geometry* g, PlacedProp prop, bool matchable)
    {
        var modelKnown = (g->Flags & (FModel | FModelNone)) != 0;
        var colliderKnown = (g->Flags & (FCollider | FColliderNone)) != 0;
        WorldAabb? model = (g->Flags & FModel) != 0
            ? new(new(g->ModelMin[0], g->ModelMin[1], g->ModelMin[2]), new(g->ModelMax[0], g->ModelMax[1], g->ModelMax[2]))
            : null;
        WorldAabb? collider = (g->Flags & FCollider) != 0
            ? new(new(g->ColliderMin[0], g->ColliderMin[1], g->ColliderMin[2]), new(g->ColliderMax[0], g->ColliderMax[1], g->ColliderMax[2]))
            : null;
        bool? visible = (g->Flags & FVisibleKnown) != 0 ? (g->Flags & FVisible) != 0 : null;
        var reason = new StringBuilder();
        if (!modelKnown) reason.Append("model: ").Append(ReasonText(g->ModelReason == 0 ? 3 : g->ModelReason));
        if (!colliderKnown)
        {
            if (reason.Length > 0) reason.Append("; ");
            reason.Append("collider: ").Append(ReasonText(g->ColliderReason == 0 ? 9 : g->ColliderReason));
        }
        PropExtent? matched = !matchable ? null
            : (g->Flags & (FMatchModel | FMatchCollider)) switch
            {
                FMatchModel => PropExtent.Model,
                FMatchCollider => PropExtent.Collider,
                FMatchModel | FMatchCollider => PropExtent.Either,
                _ => null,
            };
        return new PropGeometry(prop, model, collider, visible, reason.ToString())
        {
            ModelKnown = modelKnown, ColliderKnown = colliderKnown, MatchedBy = matched, Parts = (int)g->Parts,
        };
    }

    public static PropOverlap ToOverlap(IReadOnlyList<PropGeometry> matches, OverlapResult r)
    {
        var parts = new List<string>();
        if ((r.Incomplete & IModelUnknown) != 0) parts.Add("some props' model extents are unknown");
        if ((r.Incomplete & IColliderUnknown) != 0) parts.Add("collider extents are not available on this game build");
        if ((r.Incomplete & IUnloaded) != 0) parts.Add("a streaming cell within 256 m of the box is not loaded");
        if ((r.Incomplete & IUnproved) != 0) parts.Add("cell residency could not be checked");
        if ((r.Incomplete & IParts) != 0) parts.Add("a prop's parts could not be followed");
        var complete = r.Complete != 0 && r.Incomplete == 0;
        if (!complete && parts.Count == 0) parts.Add("not every candidate could be decided");
        return new PropOverlap(matches, complete, complete ? "" : string.Join("; ", parts))
        {
            Scanned = (int)r.Scanned, Undecided = (int)r.Undecided,
        };
    }
}

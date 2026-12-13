// SPDX-License-Identifier: MIT
// Collider rays (since 0.2.0-dev.33, api-geometry): Queries.RaycastColliders over kiln.queries ray_colliders_by
// (native/core/abi/services/kiln_queries.h). No game build has a qualified narrow-phase collider cast with an owner
// mapping yet: kiln.queries reports queries.collider_ray unavailable and the member refuses, so this call throws
// KilnUnavailableException naming the row. A refusal is never "clear": an unqualified answer cannot pass a placement or
// visibility check.
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Where a collider ray met the nearest physics surface (since 0.2.0-dev.33).</summary>
/// <param name="Entity">The entity owning the shape; <see cref="EntityId.None"/> for static world geometry without an owner.</param>
/// <param name="Position">Where the segment meets the surface, in world metres.</param>
/// <param name="Normal">The unit surface normal there, turned to face the segment's start (world axes, Y up).</param>
/// <param name="Distance">Metres from the segment's start to <paramref name="Position"/> (0 when the start is inside the shape).</param>
/// <param name="IsProp">True when <paramref name="Entity"/> is a prop (a non-creature entity with a template).</param>
/// <param name="DisplayName">"prop 4711 at (10.5, 3, -2) after 4.2 m". Never null.</param>
public sealed record ColliderHit(EntityId Entity, WorldPosition Position, Vector3 Normal, double Distance, bool IsProp, string DisplayName);

/// <summary>A collider ray's answer (since 0.2.0-dev.33). <see cref="Ok"/> with a <see cref="Hit"/>: the nearest physics
/// surface on the segment. <see cref="Ok"/> without: the whole segment was proven clear of resident colliders. Not
/// <see cref="Ok"/>: nothing is known, and <see cref="Reason"/> says why (<c>ColliderRayUnavailable</c>, <c>NotResident</c>,
/// <c>RealmUnavailable</c>, <c>InsideProgram</c> ...); never read it as clear.</summary>
/// <param name="Ok">True when the segment was decided: <paramref name="Hit"/> is the answer.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="Hit">The nearest contact; null when clear, and when not <see cref="Ok"/>.</param>
/// <param name="DisplayName">"hit prop 4711 ...", "clear" or "unknown (NotResident)". Never null.</param>
public sealed record ColliderRayResult(bool Ok, string? Reason, ColliderHit? Hit, string DisplayName) : IKilnResult;

public static unsafe partial class Queries
{
    /// <summary>The nearest physics collider surface on the segment from <paramref name="from"/> to <paramref name="to"/>:
    /// props, buildings' colliders and static geometry, unlike <see cref="RaycastVoxels"/>. Since 0.2.0-dev.33; reported
    /// unavailable on every game build until Kiln qualifies the game's narrow-phase cast and its owner mapping
    /// (<c>queries.collider_ray</c>). For a box test on props now, use <c>Build.PropsOverlapping</c> (model extents).</summary>
    /// <param name="from">The segment's start, world metres.</param>
    /// <param name="to">The segment's end; at most <see cref="MaxRayLength"/> metres from <paramref name="from"/>.</param>
    /// <param name="realm">The realm (0, the overworld; no other realm is served).</param>
    /// <exception cref="ArgumentException">A coordinate is not finite, or the segment has no length or is longer than
    /// <see cref="MaxRayLength"/> (also as the floats the game gets).</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.collider_ray</c> is off (on every build today).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(QueriesCaps.ColliderRay)]
    public static ColliderRayResult RaycastColliders(WorldPosition from, WorldPosition to, byte realm = 0)
    {
        const string api = "Queries.RaycastColliders";
        Services.RequireTickThread(api);
        RayRules.Require(from, to, api);
        QueriesCaps.Require(QueriesCaps.ColliderRay);
        var tail = QueriesNative.Colliders;
        if (tail == null) throw QueriesCaps.Off(QueriesCaps.ColliderRay);
        var request = new QueriesNative.RayRequest { Size = (uint)sizeof(QueriesNative.RayRequest), Realm = realm, From = new(from), To = new(to) };
        var result = new QueriesNative.ColliderRayResultData { Size = (uint)sizeof(QueriesNative.ColliderRayResultData) };
        switch (tail->RayCollidersBy(Services.CallerOwner, &request, &result))
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused {from} to {to} in realm {realm}");
            case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.ColliderRay);
            case var rc: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        return ColliderRays.From(in result);
    }
}

internal static unsafe class ColliderRays
{
    internal static ColliderRayResult From(in QueriesNative.ColliderRayResultData r)
    {
        if (r.Ok == 0)
        {
            var why = r.Reason.ToString() is { Length: > 0 } text ? text : "Refused";
            return new ColliderRayResult(false, why, null, $"unknown ({why})");
        }
        if (r.Hit == 0) return new ColliderRayResult(true, null, null, "clear");
        var normal = new Vector3(r.Normal0, r.Normal1, r.Normal2);
        var hit = new ColliderHit(new EntityId(r.Entity), r.Position.Position, normal, r.Distance, r.IsProp != 0,
            HitName(r.Entity, r.IsProp != 0, r.Position.Position, r.Distance));
        return new ColliderRayResult(true, null, hit, $"hit {hit.DisplayName}");
    }

    internal static string HitName(uint entity, bool prop, WorldPosition at, double distance)
    {
        var who = entity == 0 ? "static geometry" : prop ? $"prop {entity}" : $"entity {entity}";
        return string.Create(CultureInfo.InvariantCulture, $"{who} at ({at.X:0.##}, {at.Y:0.##}, {at.Z:0.##}) after {distance:0.##} m");
    }
}

internal static unsafe partial class QueriesNative
{
    /// <summary>KilnQueryColliderRayResult (88 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ColliderRayResultData
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Hit, IsProp;
        public uint Entity, Reserved;
        public Vec3 Position;
        public float Normal0, Normal1, Normal2;
        public uint Reserved2;
        public double Distance;
    }

    /// <summary>Since 0.2.0-dev.33 (api-geometry): coverage (192) and ray_colliders_by (200) after the volume member.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ColliderTail
    {
        public VolumeTail Previous;
        public nint CoverageSlot;
        public delegate* unmanaged[Cdecl]<ulong, RayRequest*, ColliderRayResultData*, int> RayCollidersBy;
    }

    /// <summary>The table with the collider ray, or null when kiln.queries is missing or older.</summary>
    public static ColliderTail* Colliders
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= (uint)sizeof(ColliderTail) && ((ColliderTail*)t)->RayCollidersBy != null
                ? (ColliderTail*)t : null;
        }
    }
}

// SPDX-License-Identifier: MIT
// Queries: read-only questions about the server world (docs/kiln/services/queries.md). Wrapper for kiln.queries.
namespace Kiln;

/// <summary>
/// Questions about the server world, answered at once on the tick thread. The rays are <b>voxel</b> rays: they see terrain
/// and building voxels, not props, chests, creatures or any collider (line of sight also sees the game's doors by their
/// state when asked: <see cref="VoxelSightOptions.SeeDoors"/>); the overlaps look at entity <b>origins</b>, one point
/// each. Every answer keeps "nothing is known" (<c>Ok = false</c> with a reason) apart from "clear".
/// All rays of all mods share one budget per server step (64 rays and 500 microseconds by default): spread work over
/// steps, and treat <c>BudgetExceeded</c> as "ask again next step".
/// </summary>
public static unsafe partial class Queries
{
    /// <summary>The longest ray, in metres.</summary>
    public const double MaxRayLength = RayRules.MaxLength;

    /// <summary>The most entities an overlap returns.</summary>
    public const int MaxEntities = 4096;

    /// <summary>The first voxel surface on the segment from <paramref name="from"/> to <paramref name="to"/>.
    /// A loaded, clear segment is <c>Ok</c> with no hit.</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite, or the segment has no length or is longer than
    /// <see cref="MaxRayLength"/> (also as the floats the game gets).</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.voxel_ray</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook (the world is mid-step there).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.voxel_ray")]
    public static VoxelRayResult RaycastVoxels(WorldPosition from, WorldPosition to, byte realm = 0) =>
        Ray(from, to, realm, QueriesCaps.VoxelRay, "Queries.RaycastVoxels");

    /// <summary>The first voxel surface below <paramref name="from"/>, at most <paramref name="maxDown"/> metres down:
    /// a roof or a floor above the terrain is that surface. Nothing within reach is <c>Ok</c> with no hit.</summary>
    /// <exception cref="ArgumentException"><paramref name="maxDown"/> is not above 0 and at most <see cref="MaxRayLength"/>,
    /// or a coordinate is not finite.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.ground</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook (the world is mid-step there).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.ground")]
    public static VoxelRayResult GroundBelow(WorldPosition from, double maxDown = 100, byte realm = 0)
    {
        if (!(maxDown > 0) || !(maxDown <= MaxRayLength)) throw new ArgumentException($"Queries.GroundBelow: maxDown {maxDown} is not above 0 and at most {MaxRayLength}", nameof(maxDown));
        return Ray(from, new WorldPosition(from.X, from.Y - maxDown, from.Z), realm, QueriesCaps.Ground, "Queries.GroundBelow");
    }

    /// <summary>Whether voxels stand between two entities: a voxel ray from one's position to the other's, each with
    /// its offset (<see cref="VoxelSightOptions"/>). An entity that is gone is <c>Ok = false</c>, <c>EntityGone</c>.
    /// With <see cref="VoxelSightOptions.SeeDoors"/>, the game's doors count too, by their state: a closed one on the line
    /// hides (<see cref="VoxelSightResult.Door"/> names it), an open one does not, and one Kiln cannot judge makes a clear
    /// line <c>Ok = false</c> (<c>DoorStateUnknown</c>, <c>DoorShapeUnknown</c>, or <c>DoorIndexUnavailable</c> when
    /// discovery is incomplete), never visible.</summary>
    /// <exception cref="ArgumentException">An offset is not finite, or the two points are the same or more than
    /// <see cref="MaxRayLength"/> apart.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.line_of_sight</c> is off; with
    /// <see cref="VoxelSightOptions.SeeDoors"/>, also when <c>queries.doors</c> is.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook (the world is mid-step there).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.line_of_sight")]
    public static VoxelSightResult VoxelLineOfSight(EntityId from, EntityId to, VoxelSightOptions? options = null)
    {
        const string api = "Queries.VoxelLineOfSight";
        Services.RequireTickThread(api);
        options ??= new VoxelSightOptions();
        if (!RayRules.Finite(options.FromOffset) || !RayRules.Finite(options.ToOffset)) throw new ArgumentException($"{api}: an offset is not a finite number", nameof(options));
        QueriesCaps.Require(QueriesCaps.LineOfSight);
        var layout = options.SeeDoors ? Doors.Layout(api) : null;
        if (!World.TryGetPosition(from, out var a) || !World.TryGetPosition(to, out var b)) return new VoxelSightResult(false, "EntityGone", false, null);
        var (start, end) = (Add(a, options.FromOffset), Add(b, options.ToOffset));
        if (layout is null)
        {
            var ray = Ray(start, end, options.Realm, QueriesCaps.LineOfSight, api);
            return ray.Ok ? new VoxelSightResult(true, null, ray.Hit == null, ray.Hit) : new VoxelSightResult(false, ray.Reason, false, null);
        }
        return SightWithDoors(start, end, from, to, options.Realm, layout, api);
    }

    /// <summary>Whether voxels stand between two points (since 0.2.0-dev.32.37): the point-to-point form of
    /// <see cref="VoxelLineOfSight(EntityId, EntityId, VoxelSightOptions?)"/>, a voxel ray from <paramref name="from"/> to
    /// <paramref name="to"/> exactly (the options' offsets are for entities and are not added here). Not
    /// <see cref="VoxelSightResult.Visible"/>: <see cref="VoxelSightResult.Obstruction"/> is the first voxel surface on the way
    /// (its position and distance from <paramref name="from"/>; the ray gives no surface normal). With
    /// <see cref="VoxelSightOptions.SeeDoors"/> the game's doors count too, by their state. For a blink: stop short of
    /// <c>Obstruction.Position</c>. One ray of the step's shared budget.</summary>
    /// <exception cref="ArgumentException">A coordinate is not finite, or the two points are the same or more than
    /// <see cref="MaxRayLength"/> apart.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.line_of_sight</c> is off; with
    /// <see cref="VoxelSightOptions.SeeDoors"/>, also when <c>queries.doors</c> is.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook (the world is mid-step there).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.line_of_sight")]
    public static VoxelSightResult VoxelLineOfSightBetween(WorldPosition from, WorldPosition to, VoxelSightOptions? options = null)
    {
        const string api = "Queries.VoxelLineOfSightBetween";
        Services.RequireTickThread(api);
        options ??= new VoxelSightOptions();
        QueriesCaps.Require(QueriesCaps.LineOfSight);
        var layout = options.SeeDoors ? Doors.Layout(api) : null;
        if (layout is null)
        {
            var ray = Ray(from, to, options.Realm, QueriesCaps.LineOfSight, api);
            return ray.Ok ? new VoxelSightResult(true, null, ray.Hit == null, ray.Hit) : new VoxelSightResult(false, ray.Reason, false, null);
        }
        return SightWithDoors(from, to, EntityId.None, EntityId.None, options.Realm, layout, api);
    }

    // SeeDoors: a closed door on the line answers without a ray; else the ray, and a door that cannot be judged keeps a
    // clear line from reading "visible"
    private static VoxelSightResult SightWithDoors(WorldPosition start, WorldPosition end, EntityId from, EntityId to, byte realm, DoorLayout layout, string api)
    {
        RayRules.Require(start, end, api);
        var doors = DoorSight.On(start, end, from, to, layout);
        if (doors.Closed is { } closed)
            return new VoxelSightResult(true, null, false, null) { Door = DoorReads.Result(closed.Door, closed.State, closed.Why, isDoor: true) };
        var ray = Ray(start, end, realm, QueriesCaps.LineOfSight, api);
        if (!ray.Ok) return new VoxelSightResult(false, ray.Reason, false, null);
        if (ray.Hit != null) return new VoxelSightResult(true, null, false, ray.Hit);
        if (doors.Incomplete) return new VoxelSightResult(false, "DoorIndexUnavailable", false, null);
        if (doors.Unknown is not { } unknown) return new VoxelSightResult(true, null, true, null);
        var reason = unknown.State == DoorOpenState.Unknown ? "DoorStateUnknown" : "DoorShapeUnknown";
        return new VoxelSightResult(false, reason, false, null) { Door = DoorReads.Result(unknown.Door, unknown.State, unknown.Why, isDoor: true) };
    }

    /// <summary>The entities whose origin is at most <paramref name="radius"/> metres from <paramref name="center"/>,
    /// nearest first. Origins only: a large thing whose origin is outside is not found.</summary>
    /// <exception cref="ArgumentException">A number is not finite, <paramref name="radius"/> is below 0, or
    /// <paramref name="max"/> is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.overlap_origins</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or (since 1.0) inside a world program's update,
    /// a wrap stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.overlap_origins")]
    public static EntityQueryResult EntitiesInSphere(WorldPosition center, double radius, EntityId exclude = default, int max = MaxEntities)
    {
        if (!double.IsFinite(radius) || radius < 0) throw new ArgumentException($"Queries.EntitiesInSphere: radius {radius} is not a finite number of 0 or more", nameof(radius));
        return Overlap(new QueriesNative.EntityRequest { Shape = QueriesNative.Sphere, Center = new(center), Radius = radius, Exclude = exclude.Value }, center, max, "Queries.EntitiesInSphere");
    }

    /// <summary>The entities whose origin is inside the box around <paramref name="center"/> that reaches
    /// <paramref name="halfExtents"/> along each world axis, nearest to the centre first.</summary>
    /// <exception cref="ArgumentException">A number is not finite, a half extent is below 0, or <paramref name="max"/>
    /// is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.overlap_origins</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or (since 1.0) inside a world program's update,
    /// a wrap stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.overlap_origins")]
    public static EntityQueryResult EntitiesInBox(WorldPosition center, WorldPosition halfExtents, EntityId exclude = default, int max = MaxEntities)
    {
        if (!RayRules.Finite(halfExtents) || halfExtents.X < 0 || halfExtents.Y < 0 || halfExtents.Z < 0)
            throw new ArgumentException($"Queries.EntitiesInBox: half extents {halfExtents} are not finite numbers of 0 or more", nameof(halfExtents));
        return Overlap(new QueriesNative.EntityRequest { Shape = QueriesNative.Box, Center = new(center), HalfExtents = new(halfExtents), Exclude = exclude.Value }, center, max, "Queries.EntitiesInBox");
    }

    private static WorldPosition Add(WorldPosition p, WorldPosition o) => new(p.X + o.X, p.Y + o.Y, p.Z + o.Z);

    // One ray: the order is the native service's (thread, numbers, capability, the call).
    private static VoxelRayResult Ray(WorldPosition from, WorldPosition to, byte realm, string capability, string api)
    {
        Services.RequireTickThread(api);
        RayRules.Require(from, to, api);
        QueriesCaps.Require(capability);
        var request = new QueriesNative.RayRequest { Size = (uint)sizeof(QueriesNative.RayRequest), Realm = realm, From = new(from), To = new(to) };
        var result = new QueriesNative.RayResult { Size = (uint)sizeof(QueriesNative.RayResult) };
        // the asking mod's frame-read budget counts the ray (kiln.queries ray_voxels_by, 0.2.0-dev.32), else as before
        var owned = QueriesNative.Owned;
        switch (owned != null && owned->RayVoxelsBy != null ? owned->RayVoxelsBy(Services.CallerOwner, &request, &result)
                                                              : QueriesNative.T->RayVoxels(&request, &result))
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused {from} to {to} in realm {realm} (not a ray, or no such realm)");
            case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(capability);
            case var rc: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (result.Ok == 0) return new VoxelRayResult(false, Reason(result.Reason), null);
        return result.Hit == 0
            ? new VoxelRayResult(true, null, null)
            : new VoxelRayResult(true, null, new VoxelRayHit(result.Position.Position, result.Distance, result.Material, result.Voxel));
    }

    // `component`: only the entities that have it (EntitiesInSphereWith), else every entity
    private static EntityQueryResult Overlap(QueriesNative.EntityRequest request, WorldPosition center, int max, string api, string? component = null)
    {
        Services.RequireTickThread(api);
        if (!RayRules.Finite(center)) throw new ArgumentException($"{api}: centre {center} is not finite", nameof(center));
        if (max is < 1 or > MaxEntities) throw new ArgumentException($"{api}: max {max} is not 1 to {MaxEntities}", nameof(max));
        QueriesCaps.Require(QueriesCaps.OverlapOrigins);
        request.Size = (uint)sizeof(QueriesNative.EntityRequest);
        var result = new QueriesNative.EntityResult { Size = (uint)sizeof(QueriesNative.EntityResult) };
        var ids = new uint[max];
        int rc;
        var owned = QueriesNative.Owned;  // the asking mod's frame-read budget counts the origins read (entities_by)
        if (component != null) rc = EntitiesWithCall(component, &request, ids, &result);
        else
            fixed (uint* p = ids)
                rc = owned != null && owned->EntitiesBy != null ? owned->EntitiesBy(Services.CallerOwner, &request, p, (uint)max, &result)
                                                                : QueriesNative.T->Entities(&request, p, (uint)max, &result);
        switch (rc)
        {
            case QueriesNative.Ok: break;
            case QueriesNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.queries refused the shape");
            case QueriesNative.WrongThread: throw WrongThread(api, result.Reason);
            case QueriesNative.Unavailable: throw QueriesCaps.Off(QueriesCaps.OverlapOrigins);
            default: throw new InvalidOperationException($"{api}: kiln.queries failed ({rc})");
        }
        if (result.Ok == 0) return new EntityQueryResult(false, Reason(result.Reason), [], 0, false);
        var written = (int)Math.Min(result.Written, (uint)max);
        var list = new EntityId[written];
        for (var i = 0; i < written; i++) list[i] = new EntityId(ids[i]);
        return new EntityQueryResult(true, null, list, (int)result.Total, result.Total > result.Written);
    }

    // The native wrong-thread answer: off the tick thread, or (reason InsideProgram) inside a world program's update, a
    // wrap stage on a game program's slice or a game system hook's callback, where the world is mid-step, also on its own
    // thread.
    internal static InvalidOperationException WrongThread(string api, NativeStr reason) => reason.ToString() == "InsideProgram"
        ? new InvalidOperationException($"{api} cannot be called from inside a world program's update, a wrap stage or a game system hook (the world is mid-step): call it from a tick handler and hand the result in")
        : new InvalidOperationException($"{api} must be called on the tick thread (use Scheduler.Post)");

    // a refusal always has a reason: the service's own word, or that it gave none
    private static string Reason(NativeStr s) => s.ToString() is { Length: > 0 } text ? text : "Refused";
}

// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The checks that passed for a body at the requested position.</summary>
[Flags]
public enum BodyPlacementCoverage
{
    /// <summary>No placement checks have confirmed this site.</summary>
    None = 0,
    /// <summary>Voxel support within 0.5 m under the centre and four corners.</summary>
    VoxelSupportSamples = 1,
    /// <summary>Clear voxel rays from the feet through the body's height at the same five samples.</summary>
    VoxelHeadroomSamples = 2,
    /// <summary>No nonexcluded server entity origin inside the overworld body's box.</summary>
    EntityOrigins = 4,
    /// <summary>All voxel cells intersecting the body volume were loaded and clear.</summary>
    VoxelVolume = 8,
    /// <summary>The engine's collider volume check found no registered entity collider overlapping the resident body box.
    /// A shape born on this step or originating in an unloaded neighbouring scene part may register on a later step; the
    /// result notes <c>RegisteredCollidersOnly</c> so callers can revalidate on a later step when needed.</summary>
    EntityColliders = 16,
    /// <summary>All currently supported samples and the origin check.</summary>
    Sampled = VoxelSupportSamples | VoxelHeadroomSamples | EntityOrigins,
    /// <summary>All checks, including voxel volume and actual entity colliders.</summary>
    FullClearance = Sampled | VoxelVolume | EntityColliders,
}

/// <summary>The answer of a single placement query.</summary>
public enum BodyPlacementStatus
{
    /// <summary>At least one requested check could not give a conclusive answer.</summary>
    Unresolved = 0,
    /// <summary>A check found a voxel or entity-origin obstruction, or found no support in range.</summary>
    Blocked = 1,
    /// <summary>The step's or caller's shared budget refused a check. A later tick can retry.</summary>
    PendingBudget = 2,
    /// <summary>All requested checks passed at the sampled step.</summary>
    Candidate = 3,
}

/// <summary>The upright, axis-aligned space a body would occupy at one proposed site.</summary>
/// <param name="Origin">Centre of the body's feet, in world metres. Placement does not adjust it.</param>
/// <param name="HalfWidth">Extent from the centre in either X direction, 0.05 to 8 m.</param>
/// <param name="HalfDepth">Extent from the centre in either Z direction, 0.05 to 8 m.</param>
/// <param name="Height">Height measured from the feet, 0.05 to 16 m.</param>
public sealed record BodyPlacementRequest(WorldPosition Origin, double HalfWidth, double HalfDepth, double Height)
{
    /// <summary>Voxel realm of the proposed body. 0 is the overworld and the only realm with an origin check.</summary>
    public byte Realm { get; init; }

    /// <summary>Current generation of the body, if it already exists. Its origin is excluded automatically.</summary>
    public ConcurrentEntity Body { get; init; }

    /// <summary>Up to <see cref="Queries.MaxBodyPlacementExclusions"/> other current server entity generations to
    /// exclude from the origin check. Obtain these with <see cref="WorldConcurrent.Open"/> in the calling mod.</summary>
    public ReadOnlyMemory<ConcurrentEntity> Exclusions { get; init; }

    /// <summary>Minimum coverage for a candidate. The default requires full clearance. A caller that can use
    /// advisory samples can explicitly ask for <see cref="BodyPlacementCoverage.Sampled"/>.</summary>
    public BodyPlacementCoverage RequiredCoverage { get; init; } = BodyPlacementCoverage.FullClearance;
}

/// <summary>A placement observation bound to one server world and tick.</summary>
public sealed class BodyPlacementCandidate
{
    internal BodyPlacementCandidate(BodyPlacementRequest request, BodyPlacementCoverage coverage, long session, long binding)
    {
        Origin = request.Origin;
        Realm = request.Realm;
        Body = request.Body;
        HalfWidth = request.HalfWidth;
        HalfDepth = request.HalfDepth;
        Height = request.Height;
        Step = ServiceTick.Step;
        Coverage = coverage;
        Session = session;
        Binding = binding;
    }

    /// <summary>The tested feet position.</summary>
    public WorldPosition Origin { get; }
    /// <summary>The tested voxel realm.</summary>
    public byte Realm { get; }
    /// <summary>The body generation used in the check, or default for a proposed new body.</summary>
    public ConcurrentEntity Body { get; }
    /// <summary>The tested X half extent.</summary>
    public double HalfWidth { get; }
    /// <summary>The tested Z half extent.</summary>
    public double HalfDepth { get; }
    /// <summary>The tested body height.</summary>
    public double Height { get; }
    /// <summary>The server step in which the checks were done.</summary>
    public ulong Step { get; }
    /// <summary>The checks that passed.</summary>
    public BodyPlacementCoverage Coverage { get; }
    internal long Session { get; }
    internal long Binding { get; }
}

/// <summary>The status and positive coverage of a bounded placement check.</summary>
public readonly struct BodyPlacementResult
{
    internal BodyPlacementResult(BodyPlacementStatus status, BodyPlacementCoverage coverage, string? reason,
        BodyPlacementCandidate? candidate = null)
    {
        Status = status;
        Coverage = coverage;
        Reason = reason;
        Candidate = candidate;
    }

    /// <summary>The outcome. Only <see cref="BodyPlacementStatus.Candidate"/> has a candidate.</summary>
    public BodyPlacementStatus Status { get; }
    /// <summary>The groups of checks that finished and passed in this call.</summary>
    public BodyPlacementCoverage Coverage { get; }
    /// <summary>The reason for a noncandidate result, or an advisory note on a candidate (such as <c>RegisteredCollidersOnly</c>).</summary>
    public string? Reason { get; }
    /// <summary>The placement observation, if the requested coverage passed.</summary>
    public BodyPlacementCandidate? Candidate { get; }
}

public static unsafe partial class Queries
{
    /// <summary>The maximum number of voxel rays asked by one placement check.</summary>
    public const int MaxBodyPlacementRays = 10;
    /// <summary>The maximum number of explicit entity exclusions, in addition to the body.</summary>
    public const int MaxBodyPlacementExclusions = 8;

    private const double BodySupportDepth = 0.5;
    private const BodyPlacementCoverage VoxelBodySamples =
        BodyPlacementCoverage.VoxelSupportSamples | BodyPlacementCoverage.VoxelHeadroomSamples;

    /// <summary>Checks one body destination in the current server world. Supports the tick's Pre or Post handlers and
    /// posted work between world steps. See <see cref="BodyPlacementRequest.RequiredCoverage"/> for advisory sampling.</summary>
    [ServerOnly, TickThreadOnly]
    public static BodyPlacementResult CheckBodyPlacement(BodyPlacementRequest request) =>
        CheckBodyPlacementCore(null, request, "Queries.CheckBodyPlacement");

    /// <summary>Repeats the checks with the supplied current request. Geometry, body and realm are taken from this
    /// request and no old coverage is reused. A candidate from another server world is rejected.</summary>
    [ServerOnly, TickThreadOnly]
    public static BodyPlacementResult RevalidateBodyPlacement(BodyPlacementCandidate candidate, BodyPlacementRequest request)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return CheckBodyPlacementCore(candidate, request, "Queries.RevalidateBodyPlacement");
    }

    private static BodyPlacementResult CheckBodyPlacementCore(BodyPlacementCandidate? previous, BodyPlacementRequest request, string api)
    {
        Services.RequireTickThread(api);
        var inProgram = QueriesNative.InsideProgram();
        if (inProgram is true)
            throw new InvalidOperationException($"{api} requires a tick handler between world steps");
        ArgumentNullException.ThrowIfNull(request);
        CheckBodyNumbers(request);

        var coverage = BodyPlacementCoverage.None;
        BodyPlacementResult Fail(BodyPlacementStatus status, string reason) => new(status, coverage, reason);
        BodyPlacementResult Refused(string reason) => Fail(reason is "BudgetExceeded" or "FrameBudget"
            ? BodyPlacementStatus.PendingBudget : BodyPlacementStatus.Unresolved, reason);
        var session = Lifecycle.ServerSession;
        var binding = Capabilities.CurrentBinding.Epoch;
        var step = ServiceTick.Step;
        if (!Lifecycle.IsServerRunning) return Refused("WorldNotReady");
        if (inProgram is null) return Refused("ProgramGuardUnavailable");
        if (previous is not null && (session != previous.Session || binding != previous.Binding))
            return Refused("WorldChanged");
        if ((!request.Body.IsNone || !request.Exclusions.IsEmpty) && !Capabilities.Is(QueriesCaps.PlacementExclusions))
            return Refused("EntityLifetimeUnverified");

        Span<ConcurrentEntity> copiedExclusions = stackalloc ConcurrentEntity[MaxBodyPlacementExclusions];
        var exclusions = copiedExclusions[..request.Exclusions.Length];
        request.Exclusions.Span.CopyTo(exclusions);
        if (IdentityRefusal(request.Body, exclusions) is { } initialRefusal) return Refused(initialRefusal);

        var feet = request.Origin;
        Span<WorldPosition> samples =
        [
            feet,
            new(feet.X - request.HalfWidth, feet.Y, feet.Z - request.HalfDepth),
            new(feet.X + request.HalfWidth, feet.Y, feet.Z - request.HalfDepth),
            new(feet.X - request.HalfWidth, feet.Y, feet.Z + request.HalfDepth),
            new(feet.X + request.HalfWidth, feet.Y, feet.Z + request.HalfDepth),
        ];
        if (!((float)samples[0].X > (float)samples[1].X && (float)samples[0].X < (float)samples[4].X &&
              (float)samples[0].Z > (float)samples[1].Z && (float)samples[0].Z < (float)samples[4].Z) ||
            RayRules.Check(feet, feet with { Y = feet.Y - BodySupportDepth }) != RayNumbers.Ok ||
            RayRules.Check(feet, feet with { Y = feet.Y + request.Height }) != RayNumbers.Ok)
            return Refused("UnrepresentableBody");

        try
        {
            foreach (var sample in samples)
            {
                var below = sample with { Y = sample.Y - BodySupportDepth };
                var ground = Ray(sample, below, request.Realm, QueriesCaps.Ground, api);
                if (!ground.Ok) return Refused(ground.Reason ?? "Refused");
                if (ground.Hit is not { } floor) return Fail(BodyPlacementStatus.Blocked, "NoVoxelSupport");
                if (!RayRules.Finite(floor.Position) || !double.IsFinite(floor.Distance) || floor.Distance < 0 ||
                    floor.Position.Y < (float)below.Y || floor.Position.Y > (float)sample.Y)
                    return Refused("InvalidHit");
                if (floor.Distance == 0 || floor.Position.Y == (float)sample.Y)
                    return Fail(BodyPlacementStatus.Blocked, "VoxelObstruction");
            }
            coverage |= BodyPlacementCoverage.VoxelSupportSamples;

            foreach (var sample in samples)
            {
                var head = Ray(sample, sample with { Y = sample.Y + request.Height }, request.Realm, QueriesCaps.VoxelRay, api);
                if (!head.Ok) return Refused(head.Reason ?? "Refused");
                if (head.Hit is not null) return Fail(BodyPlacementStatus.Blocked, "VoxelObstruction");
            }
            coverage |= BodyPlacementCoverage.VoxelHeadroomSamples;
        }
        catch (KilnUnavailableException)
        {
            return Refused("VoxelQueryUnavailable");
        }
        catch (ArgumentException)
        {
            return Refused("RealmOrRayUnavailable");
        }

        if (!Lifecycle.IsServerRunning || Lifecycle.ServerSession != session || Capabilities.CurrentBinding.Epoch != binding)
            return Refused("WorldChanged");
        if (ServiceTick.Step != step) return Refused("StepChanged");
        if (IdentityRefusal(request.Body, exclusions) is { } finalRefusal) return Refused(finalRefusal);

        Span<uint> excluded = stackalloc uint[MaxBodyPlacementExclusions + 1];
        var count = 0;
        if (!request.Body.IsNone) excluded[count++] = request.Body.Id.Value;
        foreach (var entity in exclusions) excluded[count++] = entity.Id.Value;
        var bodyExclusions = excluded[..count];

        if ((request.RequiredCoverage & BodyPlacementCoverage.EntityOrigins) != 0)
        {
            if (request.Realm != 0) return Refused("EntityRealmUnavailable");
            try { QueriesCaps.Require(QueriesCaps.OverlapOrigins); }
            catch (KilnUnavailableException) { return Refused("OriginQueryUnavailable"); }
            var (known, occupied, reason, _) = BodyOccupied(request, bodyExclusions, api, 0);
            if (!known) return Refused(reason);
            if (occupied) return Fail(BodyPlacementStatus.Blocked, "EntityOriginInBody");
            coverage |= BodyPlacementCoverage.EntityOrigins;
        }

        string? note = null;
        var volume = request.RequiredCoverage & (BodyPlacementCoverage.VoxelVolume | BodyPlacementCoverage.EntityColliders);
        if (volume != 0)
        {
            uint checks = (volume.HasFlag(BodyPlacementCoverage.VoxelVolume) ? 1u : 0u) |
                          (volume.HasFlag(BodyPlacementCoverage.EntityColliders) ? 2u : 0u);
            var (known, occupied, reason, passed) = BodyOccupied(request, bodyExclusions, api, checks);
            if ((passed & checks & 1u) != 0) coverage |= BodyPlacementCoverage.VoxelVolume;
            if ((passed & checks & 2u) != 0) coverage |= BodyPlacementCoverage.EntityColliders;
            if (!known) return Refused(reason);
            if (occupied) return Fail(BodyPlacementStatus.Blocked, reason);
            if (reason.Length > 0) note = reason;
            coverage |= volume;
        }

        if ((request.RequiredCoverage & coverage) != request.RequiredCoverage) return Refused("InsufficientCoverage");
        return new BodyPlacementResult(BodyPlacementStatus.Candidate, coverage, note,
            new BodyPlacementCandidate(request, coverage, session, binding));
    }

    private static string? IdentityRefusal(ConcurrentEntity body, ReadOnlySpan<ConcurrentEntity> exclusions)
    {
        if (!body.IsNone && !ValidPlacementEntity(body)) return "BodyIdentityUnavailable";
        foreach (var entity in exclusions)
            if (!ValidPlacementEntity(entity)) return "ExclusionIdentityUnavailable";
        return null;
    }

    private static bool ValidPlacementEntity(ConcurrentEntity entity) =>
        !entity.IsNone && entity.World == WorldKind.Server &&
        (Services.CallerOwner != 0 || TaskExecutionScope.Current is not null) && WorldConcurrent.Validate(entity) == ReadStatus.Ok;

    private static void CheckBodyNumbers(BodyPlacementRequest request)
    {
        if (!RayRules.Finite(request.Origin) || !(request.HalfWidth is >= 0.05 and <= 8) ||
            !(request.HalfDepth is >= 0.05 and <= 8) || !(request.Height is >= 0.05 and <= 16))
            throw new ArgumentOutOfRangeException(nameof(request), "body position or dimensions are outside their bounds");
        if (request.Exclusions.Length > MaxBodyPlacementExclusions)
            throw new ArgumentOutOfRangeException(nameof(request), "too many body placement exclusions");
        if ((request.RequiredCoverage & VoxelBodySamples) != VoxelBodySamples ||
            (request.RequiredCoverage & ~BodyPlacementCoverage.FullClearance) != 0)
            throw new ArgumentOutOfRangeException(nameof(request), "coverage must include both voxel sample checks and use known flags");
    }

    private static (bool Known, bool Occupied, string Reason, uint Passed) BodyOccupied(BodyPlacementRequest request,
        ReadOnlySpan<uint> excluded, string api, uint checks)
    {
        var placement = QueriesNative.Placement;
        var volume = QueriesNative.Volume;
        if (checks == 0 && placement == null) return (false, false, "OriginQueryUnavailable", 0);
        if (checks != 0 && volume == null) return (false, false, "InsufficientCoverage", 0);
        var shape = BodyPlacementBox(request);
        var answer = new QueriesNative.EntityResult { Size = (uint)sizeof(QueriesNative.EntityResult) };
        int rc;
        fixed (uint* ids = excluded)
            rc = checks == 0
                ? placement->PlacementOriginsBy(Services.CallerOwner, &shape, ids, (uint)excluded.Length, &answer)
                : volume->Check(Services.CallerOwner, request.Realm, &shape, ids, (uint)excluded.Length, checks, &answer);
        if (rc == QueriesNative.WrongThread) throw WrongThread(api, answer.Reason);
        if (rc != QueriesNative.Ok) return (false, false, checks == 0 ? "OriginQueryUnavailable" : "VolumeQueryUnavailable", 0);
        return (answer.Ok != 0, answer.Total != 0,
            answer.Ok != 0 && answer.Total == 0 ? answer.Reason.ToString() : Reason(answer.Reason), answer.Written);
    }

    internal static QueriesNative.EntityRequest BodyPlacementBox(BodyPlacementRequest request)
    {
        var halfHeight = request.Height / 2;
        var centerY = request.Origin.Y + halfHeight;
        // Both the inclusive origin scan and the volume checks must reach the requested
        // faces even if the centre rounded away from one of them.
        var top = request.Origin.Y + request.Height;
        var enclosingHeight = Math.Max(centerY - request.Origin.Y, top - centerY);
        if (enclosingHeight > halfHeight) halfHeight = Math.BitIncrement(enclosingHeight);
        return new QueriesNative.EntityRequest
        {
            Size = (uint)sizeof(QueriesNative.EntityRequest),
            Shape = QueriesNative.Box,
            Center = new(request.Origin with { Y = centerY }),
            HalfExtents = new(new WorldPosition(request.HalfWidth, halfHeight, request.HalfDepth)),
        };
    }
}

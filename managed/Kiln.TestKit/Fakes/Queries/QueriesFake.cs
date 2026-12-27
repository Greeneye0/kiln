// SPDX-License-Identifier: MIT
// The fake kiln.queries (native/core/abi/services/kiln_queries.h, v1) under the real Kiln.Queries: voxel rays answer from
// the test's script, entity origins from the harness's fake world, the ray budget counts per step as the service's does.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

/// <summary>Mirror of <c>kiln_queries.h</c>. The sizes are pinned by tests to Kiln.Queries' private mirrors.</summary>
internal static unsafe class QueriesAbi
{
    public const string Service = "kiln.queries";
    public const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3 { public double X, Y, Z; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RayRequest { public uint Size, Realm; public Vec3 From, To; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RayResult
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Hit, Material;
        public ushort Voxel, Reserved;
        public Vec3 Position;
        public double Distance;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EntityRequest
    {
        public uint Size, Shape;
        public Vec3 Center, HalfExtents;
        public double Radius;
        public uint Exclude, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EntityResult
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public uint Written, Total;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathRequest
    {
        public uint Size, Anchor;
        public Vec3 From, To;
        public double HorizontalSpace, VerticalSpace;
        public uint MaxIterations, ClosestFallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathAdmission
    {
        public uint Size, Ok;
        public ulong Request;
        public uint Status, Reserved;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathUpdate
    {
        public uint Size, Before, After, Status;
        public ulong Request, Sequence;
        public uint Generation, Anchor;
        public uint Terminal, Ok, GameResult, ReachesTarget;
        public uint PointCount, Steps;
        public double Length;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathPoint
    {
        public Vec3 Position;
        public uint RawMove, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<RayRequest*, RayResult*, int> RayVoxels;
        public delegate* unmanaged[Cdecl]<EntityRequest*, uint*, uint, EntityResult*, int> Entities;
        public delegate* unmanaged[Cdecl]<ulong, PathRequest*, PathAdmission*, int> PathSubmit;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> PathCancel;
        public delegate* unmanaged[Cdecl]<ulong, PathUpdate*, PathPoint*, uint, uint*, int> PathPoll;
        public delegate* unmanaged[Cdecl]<ulong, int> PathRetire;
        public nint RayVoxelsBy, EntitiesBy;
        public nint Water, WaterAdd, WaterRemove, WaterClearBox;
        public nint PathSubmitEx, PathPollEx;
        public nint DoorBind, DoorState, DoorSet, DoorLock, DoorReleaseOwner;
        public nint PlayableBounds, ShroudSample;
        public delegate* unmanaged[Cdecl]<ulong, EntityRequest*, uint*, uint, EntityResult*, int> PlacementOriginsBy;
        public nint PlacementVolumeBy, Coverage, WaterLakes, WaterLakeSet;
        public delegate* unmanaged[Cdecl]<RayUsageResult*, RayUse*, uint, int> RayUsage;  // since mod API 0.2.80, offset 216
        public delegate* unmanaged[Cdecl]<ulong, EntityRequest*, uint*, uint, EntityResult*, int> CollidersBy;  // since 1.0, offset 224
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, EntityRequest*, uint*, uint, EntityResult*, int> EntitiesWithBy;  // since mod API 0.2.80, offset 232
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RayUse
    {
        public uint Size, Rays, Refused, Reserved;
        public ulong Owner, Nanoseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RayUsageResult
    {
        public uint Size, Ok;
        public NativeStr Reason;
        public ulong Step;
        public uint Rays, Refused;
        public ulong Nanoseconds;
        public uint MaxRays, MaxMicroseconds, Owners, Written;
    }
}

/// <summary>One step's ray bucket in the fake, per owner in the order each first asked (the service's budget.h Usage).</summary>
internal sealed class FakeRayBucket
{
    public ulong Step;
    public int Rays, Refused;
    public readonly List<(ulong Owner, int Rays, int Refused)> Owners = [];

    public void Count(ulong owner, bool given)
    {
        var i = Owners.FindIndex(o => o.Owner == owner);
        if (i < 0) { Owners.Add((owner, 0, 0)); i = Owners.Count - 1; }
        var o = Owners[i];
        Owners[i] = given ? (owner, o.Rays + 1, o.Refused) : (owner, o.Rays, o.Refused + 1);
        if (given) Rays++;
        else Refused++;
    }
}

/// <summary>One harness's kiln.queries: the script, the record and the step's ray count.</summary>
internal sealed class QueriesFakeState
{
    public readonly object Lock = new();
    public Func<FakeVoxelRay, FakeVoxelAnswer>? Voxels;
    public int MaxRaysPerStep = 64;
    public readonly List<FakeVoxelRay> Rays = [];
    public ulong BucketStep;
    public int Calls;
    public FakeRayBucket Bucket = new(), Last = new();  // the open step's and the one before it, for ray_usage
    public ulong FirstStep;  // the world's first step: nothing has finished before it
    public ulong PlacementStep;
    public int PlacementScans;
    public bool ColliderBufferTruncated;

    // paths
    public Func<FakePathRequest, FakePathAnswer>? Paths;
    public int PathSteps = 3;
    public readonly List<FakePathRequest> PathRequests = [];
    public readonly Dictionary<ulong, FakePath> Open = [];
    public readonly Dictionary<ulong, Queue<FakePathUpdate>> Fifos = [];
    public readonly HashSet<ulong> Retired = [];
    public readonly HashSet<uint> Unstamped = [];
    public ulong Sequence;
}

internal sealed class FakePath
{
    public required ulong Token, Owner;
    public required FakePathRequest Request;
    public ulong Stamp;
    public int Age;
    public uint Stage = 1;       // Queued
    public bool Terminal, Consumed;
}

internal sealed record FakePathUpdate(ulong Token, uint Before, uint After, uint Anchor, bool Terminal, uint Status, bool Ok, uint GameResult, bool Reaches, double Length, string Reason,
    IReadOnlyList<(WorldPosition Position, byte Move)> Points, uint Steps);

internal sealed unsafe class QueriesFake : IKitFake
{
    public const string RayFeature = "queries.voxel_ray";

    public string Service => QueriesAbi.Service;

    private static QueriesAbi.Table* _table;
    private static readonly Dictionary<string, NativeStr> Reasons = new(StringComparer.Ordinal);

    public void Register()
    {
        if (_table == null)
        {
            var t = (QueriesAbi.Table*)NativeMemory.AllocZeroed((nuint)sizeof(QueriesAbi.Table));  // process lifetime, never freed
            t->Header = new ServiceHeader { Size = (uint)sizeof(QueriesAbi.Table), Version = QueriesAbi.Version };
            t->RayVoxels = &RayVoxels;
            t->Entities = &Entities;
            t->PathSubmit = &PathSubmit;
            t->PathCancel = &PathCancel;
            t->PathPoll = &PathPoll;
            t->PathRetire = &PathRetire;
            t->PlacementOriginsBy = &PlacementOriginsBy;
            t->RayVoxelsBy = (nint)(delegate* unmanaged[Cdecl]<ulong, QueriesAbi.RayRequest*, QueriesAbi.RayResult*, int>)&RayVoxelsBy;
            t->RayUsage = &RayUsage;
            t->CollidersBy = &CollidersBy;
            t->EntitiesWithBy = &EntitiesWithBy;
            _table = t;
        }
        KitBackend.Instance.RegisterTable(QueriesAbi.Service, (nint)_table);
        // The query fake uses the world fake's implemented origin/Find operations, so their feature rows are truthful too.
        FakeTables.Features(["world.entities", "world.find", PathFake.Feature, "queries.collider_volume"]);
        ReportRay(false);
    }

    internal static void ReportRay(bool scripted)
    {
        if (scripted) FakeTables.Features([RayFeature]);
        else FakeTables.Offline(RayFeature, "voxel rays need a KilnHarness.Queries.Voxels script; there are no voxels offline");
    }

    public void Start(KilnHarness harness)
    {
        var state = KitFakes.State<QueriesFakeState>(harness);
        lock (state.Lock) ReportRay(state.Voxels != null);
    }
    public void BeforeStep(KilnHarness harness, ulong step)
    {
        var state = KitFakes.State<QueriesFakeState>(harness);
        lock (state.Lock)
            if (state.FirstStep == 0 && harness.EntitiesFake is { Started: true }) state.FirstStep = step;
        PathFake.Step(harness);
    }
    public void End(KilnHarness harness) => ReportRay(false);

    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new CoverageRow("Queries", CoverageKind.RecordingFake, [QueriesAbi.Service, RayFeature, "queries.ground", "queries.line_of_sight", "queries.overlap_origins", "queries.collider_volume"],
            "Kiln.Queries' own code on the kit's kiln.queries. A voxel ray answers what the test scripts (KilnHarness.Queries.Voxels; without a script every ray is " +
            "unavailable): there are no voxels offline, so no test here says what the game's ray would hit. The rules around the ray are the service's: bad numbers " +
            "throw, the budget (KilnHarness.Queries.MaxRaysPerStep, 64) refuses with BudgetExceeded and starts again each step, refusals keep their reasons. " +
            "EntitiesInSphere and EntitiesInBox read the harness's fake world: entity origins, closed shapes, nearest first. " +
            "EntitiesInSphereWith (since mod API 0.2.80) does the same over the fake entities that have the component. " +
            "Body placement uses the ray script and a bounded scan of the fake entity origins (one scan per step). " +
            "RequestPath, FindPath, CancelPath and CanReach run on a fake queue with the service's rules (8 open per mod and 32 in all, counting results not yet delivered; " +
            "one terminal per request; an anchor that goes ends OwnerGone): a request answers after KilnHarness.Queries.PathSteps steps what the test scripts " +
            "(KilnHarness.Queries.Paths; without a script a straight walking route to the target). There is no path grid offline."));

    internal static NativeStr Str(string text)
    {
        lock (Reasons)
        {
            if (Reasons.TryGetValue(text, out var have)) return have;
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var p = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));  // process lifetime, as the service's reason strings
            bytes.CopyTo(new Span<byte>(p, bytes.Length));
            return Reasons[text] = new NativeStr { Ptr = p, Len = (nuint)bytes.Length };
        }
    }

    private static bool Finite(QueriesAbi.Vec3 v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    // the service's number rule (native/services/queries/ray.h): a length above the game's minimum and at most 256 m, as doubles and as floats
    private static bool IsRay(QueriesAbi.Vec3 a, QueriesAbi.Vec3 b)
    {
        if (!Finite(a) || !Finite(b)) return false;
        var length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y) + (b.Z - a.Z) * (b.Z - a.Z));
        if (!(length > 0) || !(length <= 256)) return false;
        float x = (float)b.X - (float)a.X, y = (float)b.Y - (float)a.Y, z = (float)b.Z - (float)a.Z;
        var narrow = MathF.Sqrt(x * x + y * y + z * z);
        return float.IsFinite(narrow) && narrow > 1e-20f && narrow <= 256f;
    }

    private static int Refuse(QueriesAbi.RayResult* out_, string reason)
    {
        out_->Ok = 0;
        out_->Reason = Str(reason);
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RayVoxels(QueriesAbi.RayRequest* req, QueriesAbi.RayResult* out_) => Ray(0, req, out_);

    // ray_voxels_by: the same ray, counted for the asking mod's owner (the fake has no frame budget to charge)
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RayVoxelsBy(ulong owner, QueriesAbi.RayRequest* req, QueriesAbi.RayResult* out_) => Ray(owner, req, out_);

    private static int Ray(ulong owner, QueriesAbi.RayRequest* req, QueriesAbi.RayResult* out_)
    {
        try
        {
            if (req == null || out_ == null || req->Size < (uint)sizeof(QueriesAbi.RayRequest) || out_->Size < (uint)sizeof(QueriesAbi.RayResult)) return FakeTables.InvalidArgument;
            *out_ = new QueriesAbi.RayResult { Size = out_->Size };
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            if (!Finite(req->From) || !Finite(req->To) || req->Realm > 255) return FakeTables.InvalidArgument;
            if (FakeTables.Active(QueriesAbi.Service) is not { } harness || FakeTables.Off(RayFeature)) return FakeTables.Unavailable;
            if (harness.EntitiesFake is not { Started: true }) return Refuse(out_, "WorldNotReady");
            if (!IsRay(req->From, req->To)) return FakeTables.InvalidArgument;
            var state = KitFakes.State<QueriesFakeState>(harness);
            var ray = new FakeVoxelRay(new(req->From.X, req->From.Y, req->From.Z), new(req->To.X, req->To.Y, req->To.Z), (byte)req->Realm);
            Func<FakeVoxelRay, FakeVoxelAnswer>? script;
            lock (state.Lock)
            {
                script = state.Voxels;
                if (script == null) return FakeTables.Unavailable;
                var step = harness.CurrentStep;
                if (state.BucketStep != step)
                {
                    state.Last = state.Bucket;
                    state.Bucket = new FakeRayBucket { Step = step };
                    state.BucketStep = step;
                    state.Calls = 0;
                }
                if (state.Calls >= state.MaxRaysPerStep)
                {
                    state.Bucket.Count(owner, given: false);
                    return Refuse(out_, "BudgetExceeded");
                }
                state.Calls++;
                state.Bucket.Count(owner, given: true);
                state.Rays.Add(ray);
            }
            var answer = script(ray);
            if (answer.Refusal is { } reason) return Refuse(out_, reason);
            out_->Ok = 1;
            if (answer.HitAt is not { } at) return FakeTables.Ok;
            out_->Hit = 1;
            out_->Material = answer.Material;
            out_->Voxel = answer.Voxel;
            out_->Position = new QueriesAbi.Vec3 { X = at.X, Y = at.Y, Z = at.Z };
            out_->Distance = ray.From.DistanceTo(at);
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    // ray_usage: the step before the harness's current one, from the open bucket or the one kept when it rolled; the time part
    // is not modelled (0), the time limit is the service's default
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RayUsage(QueriesAbi.RayUsageResult* out_, QueriesAbi.RayUse* uses, uint capacity)
    {
        try
        {
            if (out_ == null || out_->Size < (uint)sizeof(QueriesAbi.RayUsageResult) || (capacity != 0 && uses == null)) return FakeTables.InvalidArgument;
            *out_ = new QueriesAbi.RayUsageResult { Size = out_->Size, Reason = Str("") };
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            if (FakeTables.Active(QueriesAbi.Service) is not { } harness || harness.EntitiesFake is not { Started: true })
            {
                out_->Reason = Str("WorldNotReady");
                return FakeTables.Ok;
            }
            var state = KitFakes.State<QueriesFakeState>(harness);
            lock (state.Lock)
            {
                var now = harness.CurrentStep;
                if (state.FirstStep == 0) state.FirstStep = now;
                out_->Ok = 1;
                out_->MaxRays = (uint)state.MaxRaysPerStep;
                out_->MaxMicroseconds = 500;
                if (now <= state.FirstStep) return FakeTables.Ok;  // the world's first step: none finished yet (step 0)
                out_->Step = now - 1;
                var b = state.Bucket.Step == now - 1 ? state.Bucket : state.Bucket.Step == now && state.Last.Step == now - 1 ? state.Last : null;
                if (b is null) return FakeTables.Ok;
                out_->Rays = (uint)b.Rays;
                out_->Refused = (uint)b.Refused;
                out_->Owners = (uint)b.Owners.Count;
                out_->Written = Math.Min(out_->Owners, capacity);
                for (var i = 0; i < out_->Written; i++)
                    uses[i] = new QueriesAbi.RayUse { Size = (uint)sizeof(QueriesAbi.RayUse), Owner = b.Owners[i].Owner, Rays = (uint)b.Owners[i].Rays, Refused = (uint)b.Owners[i].Refused };
                return FakeTables.Ok;
            }
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Entities(QueriesAbi.EntityRequest* req, uint* ids, uint capacity, QueriesAbi.EntityResult* out_) =>
        EntitiesCore(req, ids, capacity, out_);

    // As the service: the entities that have the component, then entities' own shape and order.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EntitiesWithBy(ulong owner, NativeStr component, QueriesAbi.EntityRequest* req, uint* ids, uint capacity, QueriesAbi.EntityResult* out_)
    {
        if (component.Ptr == null || component.Len == 0)
        {
            if (out_ != null) out_->Ok = 0;
            return FakeTables.InvalidArgument;
        }
        return EntitiesCore(req, ids, capacity, out_, WorldAbi.Hash(new ReadOnlySpan<byte>(component.Ptr, checked((int)component.Len))));
    }

    private static int EntitiesCore(QueriesAbi.EntityRequest* req, uint* ids, uint capacity, QueriesAbi.EntityResult* out_, uint? component = null)
    {
        try
        {
            if (req == null || out_ == null || req->Size < (uint)sizeof(QueriesAbi.EntityRequest) || out_->Size < (uint)sizeof(QueriesAbi.EntityResult) || (capacity != 0 && ids == null))
                return FakeTables.InvalidArgument;
            *out_ = new QueriesAbi.EntityResult { Size = out_->Size };
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            var box = req->Shape == 1;
            if (req->Shape > 1 || !Finite(req->Center)) return FakeTables.InvalidArgument;
            if (box ? !Finite(req->HalfExtents) || req->HalfExtents.X < 0 || req->HalfExtents.Y < 0 || req->HalfExtents.Z < 0 : !double.IsFinite(req->Radius) || req->Radius < 0)
                return FakeTables.InvalidArgument;
            if (FakeTables.Active(QueriesAbi.Service) is not { } harness) return FakeTables.Unavailable;
            if (harness.EntitiesFake is not { Started: true } world)
            {
                out_->Reason = Str("WorldNotReady");
                return FakeTables.Ok;
            }
            var found = new List<(double D2, uint Id)>();
            IEnumerable<uint> listed = component is { } hash ? world.With(hash) ?? [] : world.Entities;
            foreach (var id in listed)
            {
                if (id == req->Exclude || world.PositionOf(id) is not { } p) continue;
                double dx = p.X - req->Center.X, dy = p.Y - req->Center.Y, dz = p.Z - req->Center.Z;
                var d2 = dx * dx + dy * dy + dz * dz;
                var inside = box
                    ? Math.Abs(dx) <= req->HalfExtents.X && Math.Abs(dy) <= req->HalfExtents.Y && Math.Abs(dz) <= req->HalfExtents.Z
                    : d2 <= req->Radius * req->Radius;
                if (inside) found.Add((d2, id));
            }
            found.Sort((a, b) => a.D2 != b.D2 ? a.D2.CompareTo(b.D2) : a.Id.CompareTo(b.Id));
            out_->Ok = 1;
            out_->Total = (uint)found.Count;
            out_->Written = Math.Min(out_->Total, capacity);
            for (var i = 0; i < out_->Written; i++) ids[i] = found[i].Id;
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CollidersBy(ulong owner, QueriesAbi.EntityRequest* req, uint* ids, uint capacity, QueriesAbi.EntityResult* out_)
    {
        try
        {
            if (req == null || out_ == null || req->Size < (uint)sizeof(QueriesAbi.EntityRequest) || out_->Size < (uint)sizeof(QueriesAbi.EntityResult) || (capacity != 0 && ids == null))
                return FakeTables.InvalidArgument;
            *out_ = new QueriesAbi.EntityResult { Size = out_->Size };
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            var box = req->Shape == 1;
            if (req->Shape > 1 || !Finite(req->Center)) return FakeTables.InvalidArgument;
            if (box ? !Finite(req->HalfExtents) || req->HalfExtents.X < 0 || req->HalfExtents.Y < 0 || req->HalfExtents.Z < 0 ||
                      req->HalfExtents.X > 256 || req->HalfExtents.Y > 256 || req->HalfExtents.Z > 256
                    : !double.IsFinite(req->Radius) || req->Radius < 0 || req->Radius > 256)
                return FakeTables.InvalidArgument;
            if (FakeTables.Active(QueriesAbi.Service) is not { } harness || FakeTables.Off("queries.collider_volume") || FakeTables.Off("world.entities"))
                return FakeTables.Unavailable;
            if (harness.EntitiesFake is not { Started: true } world)
            {
                out_->Reason = Str("WorldNotReady");
                return FakeTables.Ok;
            }
            var rc = EntitiesCore(req, ids, capacity, out_);
            if (rc == FakeTables.Ok && out_->Ok != 0 && KitFakes.State<QueriesFakeState>(harness).ColliderBufferTruncated)
                out_->Reason = Str("ColliderBufferTruncated");
            return rc;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlacementOriginsBy(ulong owner, QueriesAbi.EntityRequest* req, uint* excluded, uint count,
        QueriesAbi.EntityResult* answer)
    {
        try
        {
            if (req == null || answer == null || req->Size < sizeof(QueriesAbi.EntityRequest) || answer->Size < sizeof(QueriesAbi.EntityResult) ||
                req->Shape != 1 || req->Exclude != 0 || count > 9 || (count != 0 && excluded == null))
                return FakeTables.InvalidArgument;
            *answer = new QueriesAbi.EntityResult { Size = answer->Size };
            if (!FakeTables.OnTickThread) return FakeTables.WrongThread;
            if (FakeTables.Active(QueriesAbi.Service) is not { } harness ||
                FakeTables.Off("world.entities") || FakeTables.Off("world.find")) return FakeTables.Unavailable;
            if (harness.EntitiesFake is not { Started: true } world)
            {
                answer->Reason = Str("WorldNotReady");
                return FakeTables.Ok;
            }
            var state = KitFakes.State<QueriesFakeState>(harness);
            var step = harness.CurrentStep;
            if (state.PlacementStep != step)
            {
                state.PlacementStep = step;
                state.PlacementScans = 0;
            }
            if (state.PlacementScans >= 1)
            {
                answer->Reason = Str("BudgetExceeded");
                return FakeTables.Ok;
            }
            state.PlacementScans++;
            // Match the current batch scanner's occupied-record bound. With exclusions the
            // bounded find path instead limits the number of transforms, before exclusions.
            var transforms = world.With(WorldAbi.CurrentTransform) ?? [];
            if (count == 0 ? world.Count > 65536 : transforms.Count > 4096)
            {
                answer->Reason = Str("OriginScanLimit");
                return FakeTables.Ok;
            }
            var exclusions = new ReadOnlySpan<uint>(excluded, (int)count);
            foreach (var id in transforms)
            {
                if (exclusions.Contains(id)) continue;
                if (world.PositionOf(id) is not { } p)
                {
                    answer->Total = 0;
                    answer->Reason = Str("OriginUnreadable");
                    return FakeTables.Ok;
                }
                if (Math.Abs(p.X - req->Center.X) <= req->HalfExtents.X &&
                    Math.Abs(p.Y - req->Center.Y) <= req->HalfExtents.Y &&
                    Math.Abs(p.Z - req->Center.Z) <= req->HalfExtents.Z)
                {
                    answer->Total = 1;
                    if (count != 0) break; // The batch scan validates the rest of the map too.
                }
            }
            answer->Ok = 1;
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PathSubmit(ulong owner, QueriesAbi.PathRequest* request, QueriesAbi.PathAdmission* admission)
    {
        try { return PathFake.Submit(owner, request, admission, Str); }
        catch { return FakeTables.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PathCancel(ulong owner, ulong request)
    {
        try { return PathFake.Cancel(owner, request); }
        catch { return FakeTables.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PathPoll(ulong owner, QueriesAbi.PathUpdate* update, QueriesAbi.PathPoint* points, uint capacity, uint* needed)
    {
        try { return PathFake.Poll(owner, update, points, capacity, needed, Str); }
        catch { return FakeTables.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PathRetire(ulong owner)
    {
        try { return PathFake.Retire(owner); }
        catch { return FakeTables.Internal; }
    }
}

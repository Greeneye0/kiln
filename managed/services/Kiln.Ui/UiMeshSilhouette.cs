// SPDX-License-Identifier: MIT
// OutlineOptions.Silhouette (0.2.0-dev.32.13, GreeneyeDS gap row 2): the through-walls silhouette in the shape of the
// entity's model instead of a box. kiln.render v5 reads, each client step, the model instance of every shown
// through-walls outline (its pose, and the head of its in-memory keen::RenderModel: outline_shape). Here the model's
// positions are decoded once per model from its renderData content blob (kiln.assets' resident read, on a worker),
// reduced to its support points in 98 directions, and every overlay frame those points are placed with the instance's
// pose, projected with the camera and drawn as their hull (ThroughWalls.Draw). Every layout comes from kiln.types by name
// (keen::RenderModel, RenderModelMesh, RenderModelLod, ResourceContentReference, Range32, float3,
// VertexPositionQuantization); the position encoding is docs/re/models.md's "Vertex streams".
// The approach (the instance's model and pose, the quantized positions, the hull of the model's support points drawn on
// the HUD) follows GreeneyeDS' Quick Deposit and Find (MIT, CREDITS.md); Kiln's code is its own.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;

namespace Kiln;

/// <summary>The layout of a model head (kiln.types on the running build): offsets into keen::RenderModel, its mesh and
/// LOD records, and the quantization value of 21-bit positions.</summary>
internal sealed record MeshLayout(
    int ModelSize, int ScaleX, int ScaleY, int ScaleZ, int OffsetX, int OffsetY, int OffsetZ, int Meshes, int Lods,
    int RenderDataHash, int HashSize, int VertexDataStart, int MeshSize, int MeshVertexCount, int MeshVertexOffset, int MeshQuantization,
    long QuantizedX21, int LodSize, int LodMeshOffset, int LodMeshCount)
{
    /// <summary>Resolves the layout through kiln.types, or null and the missing name.</summary>
    internal static MeshLayout? Resolve(out string why)
    {
        why = "";
        if (!GameTypes.Available)
        {
            why = "kiln.types is not here";
            return null;
        }
        string? miss = null;
        int F(string type, string field)
        {
            if (GameTypes.Find(type)?.Field(field) is { } f) return f.Offset;
            miss ??= $"{type}.{field}";
            return 0;
        }
        int Size(string type)
        {
            if (GameTypes.Find(type) is { Size: > 0 } t) return t.Size;
            miss ??= type;
            return 0;
        }
        long x21 = -1;
        if (GameTypes.Find("keen::VertexPositionQuantization") is { } q)
            foreach (var (name, value) in q.EnumValues)
                if (name == "x21y21z21_unorm") x21 = value;
        if (x21 < 0) miss ??= "keen::VertexPositionQuantization.x21y21z21_unorm";
        const string M = "keen::RenderModel", Mesh = "keen::RenderModelMesh", Lod = "keen::RenderModelLod", V = "keen::float3";
        var scale = F(M, "positionScale");
        var offset = F(M, "positionOffset");
        var l = new MeshLayout(
            Size(M),
            scale + F(V, "x"), scale + F(V, "y"), scale + F(V, "z"),
            offset + F(V, "x"), offset + F(V, "y"), offset + F(V, "z"),
            F(M, "meshes"), F(M, "lods"),
            F(M, "renderData") + F("keen::ResourceContentReference", "hash"), Size("keen::ContentHash"),
            F(M, "vertexData") + F("keen::Range32", "start"),
            Size(Mesh), F(Mesh, "vertexCount"), F(Mesh, "vertexDataByteOffset"), F(Mesh, "positionQuantization"), x21,
            Size(Lod), F(Lod, "meshOffset"), F(Lod, "meshCount"));
        if (miss != null)
        {
            why = $"kiln.types has no {miss} on this build";
            return null;
        }
        return l;
    }
}

/// <summary>A model's pose in the world: where its origin is, how it is turned and scaled.</summary>
internal readonly record struct MeshPose(WorldPosition Position, Quaternion Rotation, Vector3 Scale)
{
    internal WorldPosition Place(Vector3 local)
    {
        var p = Vector3.Transform(local * Scale, Rotation);
        return new WorldPosition(Position.X + p.X, Position.Y + p.Y, Position.Z + p.Z);
    }
}

/// <summary>Decoding a model head into support points, the shapes per model, and their projection.</summary>
internal static unsafe class MeshShapes
{
    /// <summary>Vertices read per model at most (all vertex groups of its first LOD together).</summary>
    internal const int MaxVertices = 200_000;
    /// <summary>Models whose shapes are kept (completed, least-recently used entries are evicted).</summary>
    internal const int MaxModels = 256;

    // 21-bit unorm x, y, z in two 32-bit words (docs/re/models.md "Vertex streams"): x = lo >> 11,
    // y = (lo & 0x7FF) << 10 | (hi >> 21) & 0x3FF, z = hi & 0x1FFFFF (bit 63 unused); p = offset + q / (2^21 - 1) * scale.
    private const float Mask21 = (1u << 21) - 1;
    private const uint Bits21 = (1u << 21) - 1;
    // kiln-game-value: kiln.types keen::VertexPositionQuantization.x21y21z21_unorm (two u32 words a position: docs/re/models.md)
    internal const int QuantizedPositionBytes = 2 * sizeof(uint);

    /// <summary>The 98 directions of the support points (the shell of a 5x5x5 grid), as GreeneyeDS' smooth silhouette
    /// samples them.</summary>
    internal static readonly Vector3[] Directions = BuildDirections();

    private static Vector3[] BuildDirections()
    {
        var d = new List<Vector3>();
        for (var x = -2; x <= 2; x++)
            for (var y = -2; y <= 2; y++)
                for (var z = -2; z <= 2; z++)
                    if (Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z))) == 2) d.Add(new Vector3(x, y, z));
        return [.. d];
    }

    private static bool Fits(int at, int bytes, int length) => at >= 0 && bytes > 0 && at <= length - bytes;
    private static bool Valid(MeshLayout l) => l.ModelSize is > 0 and <= 64 * 1024 &&
        l.MeshSize is > 0 and <= 64 * 1024 && l.LodSize is > 0 and <= 64 * 1024 && l.HashSize == 16 &&
        l.QuantizedX21 is >= 0 and <= byte.MaxValue &&
        new[] { l.ScaleX, l.ScaleY, l.ScaleZ, l.OffsetX, l.OffsetY, l.OffsetZ, l.VertexDataStart }
            .All(at => Fits(at, sizeof(float), l.ModelSize)) &&
        Fits(l.RenderDataHash, l.HashSize, l.ModelSize) && Fits(l.Meshes, 8, l.ModelSize) && Fits(l.Lods, 8, l.ModelSize) &&
        Fits(l.MeshVertexCount, 4, l.MeshSize) && Fits(l.MeshVertexOffset, 4, l.MeshSize) &&
        Fits(l.MeshQuantization, 1, l.MeshSize) && Fits(l.LodMeshOffset, 4, l.LodSize) && Fits(l.LodMeshCount, 4, l.LodSize);

    private static float F32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadSingleLittleEndian(d[at..]);
    private static uint U32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);
    private static int I32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadInt32LittleEndian(d[at..]);

    /// <summary>A BlobArray field {i32 offset from the field, u32 count}: the first element's offset in the head and the
    /// count, or false when the elements are not inside the head.</summary>
    private static bool Array(ReadOnlySpan<byte> head, int field, int elem, out int start, out int count)
    {
        start = count = 0;
        if (!Fits(field, sizeof(int) + sizeof(uint), head.Length) || elem <= 0) return false;
        var rel = I32(head, field);
        var n = U32(head, field + sizeof(int));
        if (n == 0) return true;
        var s = (long)field + rel;
        if (rel <= 0 || n > 4096 || s + (long)n * elem > head.Length) return false;
        start = (int)s;
        count = (int)n;
        return true;
    }

    /// <summary>The model's support points (model space) from its head and its renderData blob, or null and why not.</summary>
    /// <param name="head">The model head kiln.render copied (outline_shape), or the model's own bytes.</param>
    /// <param name="l">The layout.</param>
    /// <param name="readBlob">Reads a content blob by its 16-byte ContentHash (null: not readable).</param>
    /// <param name="why">Why there is no shape, in words.</param>
    /// <param name="cancelled">The requesting cache was retired: stop decoding without publishing points.</param>
    internal static Vector3[]? Decode(ReadOnlySpan<byte> head, MeshLayout l, Func<byte[], byte[]?> readBlob, out string why, Func<bool>? cancelled = null)
    {
        why = "";
        if (!Valid(l))
        {
            why = "kiln.types has an invalid model layout";
            return null;
        }
        if (head.Length < l.ModelSize)
        {
            why = "the model head is shorter than keen::RenderModel";
            return null;
        }
        var scale = new Vector3(F32(head, l.ScaleX), F32(head, l.ScaleY), F32(head, l.ScaleZ));
        var offset = new Vector3(F32(head, l.OffsetX), F32(head, l.OffsetY), F32(head, l.OffsetZ));
        for (var k = 0; k < 3; k++)
            if (!float.IsFinite(scale[k]) || scale[k] <= 0 || scale[k] > 1000 || !float.IsFinite(offset[k]))
            {
                why = "the model's position box is not plausible";
                return null;
            }
        if (!Array(head, l.Meshes, l.MeshSize, out var meshes, out var meshCount) || meshCount == 0 ||
            !Array(head, l.Lods, l.LodSize, out var lods, out var lodCount))
        {
            why = "the model's meshes are not inside its head";
            return null;
        }
        // the first LOD's meshes (the most detailed); a model without LODs: its first mesh
        int first = 0, take = 1;
        if (lodCount > 0)
        {
            first = (int)U32(head, lods + l.LodMeshOffset);
            take = (int)U32(head, lods + l.LodMeshCount);
            if (first < 0 || take <= 0 || take > meshCount - first)
            {
                why = "the model's first LOD names meshes it does not have";
                return null;
            }
        }
        var blob = l.RenderDataHash + l.HashSize <= head.Length ? readBlob(head.Slice(l.RenderDataHash, l.HashSize).ToArray()) : null;
        if (blob == null)
        {
            why = "the model's render data cannot be read (not resident)";
            return null;
        }
        var vertexData = (long)U32(head, l.VertexDataStart);
        var best = new float[Directions.Length];
        var pick = new Vector3[Directions.Length];
        System.Array.Fill(best, float.NegativeInfinity);
        var seen = new HashSet<long>();
        var total = 0;
        for (var m = first; m < first + take; m++)
        {
            var rec = meshes + m * l.MeshSize;
            if (head[rec + l.MeshQuantization] != l.QuantizedX21)
            {
                why = "the model has positions that are not 21-bit quantized";
                return null;  // never draw a partial model
            }
            var count = U32(head, rec + l.MeshVertexCount);
            var group = vertexData + U32(head, rec + l.MeshVertexOffset);
            if (count == 0 || !seen.Add(group)) continue;  // meshes of one LOD usually share their vertex group
            if (total + count > MaxVertices || group + count * (long)QuantizedPositionBytes > blob.Length)
            {
                why = "the model's vertex group exceeds the decode or blob bounds";
                return null;
            }
            total += (int)count;
            var span = blob.AsSpan((int)group, (int)count * QuantizedPositionBytes);
            for (var i = 0; i < count; i++)
            {
                if ((i & 1023) == 0 && cancelled?.Invoke() == true)
                {
                    why = "the outline cache was retired";
                    return null;
                }
                var lo = U32(span, i * QuantizedPositionBytes);
                var hi = U32(span, i * QuantizedPositionBytes + sizeof(uint));
                var q = new Vector3(lo >> 11, ((lo << 10) & Bits21) | ((hi >> 21) & 0x3FF), hi & Bits21);
                var p = offset + scale * (q / Mask21);
                for (var k = 0; k < Directions.Length; k++)
                {
                    var dot = Vector3.Dot(p, Directions[k]);
                    if (dot > best[k]) (best[k], pick[k]) = (dot, p);
                }
            }
        }
        if (total == 0)
        {
            why = "the model has no 21-bit quantized positions Kiln reads";
            return null;
        }
        return [.. pick.Distinct()];
    }

    /// <summary>The support points placed with the pose and projected: their hull on screen (clockwise), the count; 0 when
    /// a point is behind the camera or the hull is smaller than a pixel.</summary>
    internal static int Silhouette(in RenderCamera cam, in MeshPose pose, ReadOnlySpan<Vector3> support, float width, float height,
        Span<Vector2> points, Span<Vector2> hull)
    {
        if (support.Length < 3 || points.Length < support.Length || hull.Length < support.Length + 1) return 0;
        for (var i = 0; i < support.Length; i++)
        {
            if (!cam.Project(pose.Place(support[i]), width, height, out var s, out _) || !float.IsFinite(s.X) || !float.IsFinite(s.Y))
                return 0;
            points[i] = s;
        }
        var n = ThroughWalls.Hull(points[..support.Length], hull);
        if (n < 3) return 0;
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (var p in hull[..n])
            (minX, maxX, minY, maxY) = (MathF.Min(minX, p.X), MathF.Max(maxX, p.X), MathF.Min(minY, p.Y), MathF.Max(maxY, p.Y));
        if (maxX < 0 || maxY < 0 || minX > width || minY > height || maxX - minX < 1 || maxY - minY < 1) return 0;
        return n;
    }

    // ---- shapes per model (any thread; decoded on a worker) ----
    private sealed class Entry
    {
        public volatile Vector3[]? Points;
        public volatile string? Failed;
        public long FailedAt, Used;
        public ShapeKey Key;
        public ulong Handle;     // a model the game draws: the outline whose instance names it
        public uint HeadBytes;
        public Func<byte[], byte[]?> Reader = null!;
        public Func<Guid, byte[]?> ModelReader = null!;
    }

    // A model the game draws goes by kiln.render's key of it, one that isn't drawn (ShapeOutlines, 1.0) by its GUID.
    private readonly record struct ShapeKey(ulong Drawn, Guid Model);

    private static readonly ConcurrentDictionary<ShapeKey, Entry> Models = new();
    // One worker and at most eight queued/active decodes. Heads and the <=64 MiB resident blob are read only there;
    // eviction/reset cannot leave an unbounded backlog of detached ThreadPool jobs or hold a mod alive.
    private const int MaxPending = 8;
    private static readonly object CacheGate = new();
    private static readonly Queue<Entry> Pending = new();
    private static bool _working;
    private static int _active;
    private static readonly object LayoutGate = new();
    private static MeshLayout? _layout;
    private static string _layoutWhy = "";
    private static long _layoutTried;

    /// <summary>The layout of this build (resolved again at most every 5 s while kiln.types does not have it).</summary>
    internal static MeshLayout? Layout(out string why)
    {
        if (!Monitor.TryEnter(LayoutGate)) { why = "model layout resolution is pending"; return null; }
        try
        {
            var now = Environment.TickCount64;
            if (_layout == null && (_layoutTried == 0 || now - _layoutTried > 5000))
            {
                _layoutTried = now;
                var resolved = MeshLayout.Resolve(out _layoutWhy);
                if (resolved != null && !Valid(resolved)) _layoutWhy = "kiln.types has an invalid model layout";
                else _layout = resolved;
            }
            why = _layoutWhy;
            return _layout;
        }
        finally { Monitor.Exit(LayoutGate); }
    }

    /// <summary>Reads a content blob that is resident (kiln.assets' blob_read_resident: any thread, never asks the game).</summary>
    internal static Func<byte[], byte[]?> ReadBlob = hash => ResourceStore.ReadBlob(hash);

    /// <summary>Reads a model's own bytes by its GUID as the game would get them (the worker's thread); null: no such model.</summary>
    internal static Func<Guid, byte[]?> ReadModel = ModelBytes;
    private const int MaxHeadBytes = 64 * 1024;  // same ceiling as an instance head in outline_core.h
    private static byte[]? ModelBytes(Guid model)
    {
        if (GameTypes.Find("keen::RenderModel") is not { } type) return null;
        var t = Services.Get<ResourceStore.Table>(ResourceStore.Name, 1);
        if (t == null || t->Header.Size < sizeof(ResourceStore.Table) || t->ResourceRead == null) return null;
        var key = ResourceStore.MakeKey(new ResourceId(model, type.Hash, 0));
        // Never allocate a buffer sized by the resource. An oversized head is unreadable.
        var buffer = GC.AllocateUninitializedArray<byte>(MaxHeadBytes);
        nuint n = 0;
        fixed (byte* p = buffer)
            if (t->ResourceRead(&key, p, MaxHeadBytes, &n) != 0 || n > MaxHeadBytes) return null;
        return buffer[..(int)n];
    }

    /// <summary>The support points of a model that need not be drawn anywhere (1.0), or null and whether to ask again
    /// (<see cref="SilhouetteReason.ShapePending"/>) or that Kiln can't read it.</summary>
    internal static Vector3[]? OfModel(Guid model, out SilhouetteReason why) => Points(new ShapeKey(0, model), 0, 0, out why);

    /// <summary>The shape of a through-walls outline for this frame: its pose and its model's support points, or false and
    /// why there is none (yet).</summary>
    internal static bool TryShape(ulong handle, out MeshPose pose, out Vector3[] support, out SilhouetteReason why)
    {
        pose = default;
        support = [];
        var t = RenderNative.T5;
        if (t == null)
        {
            why = SilhouetteReason.MeshUnavailable;
            return false;
        }
        RenderNative.OutlineShape s = default;
        s.Size = (uint)sizeof(RenderNative.OutlineShape);
        if (t->GetOutlineShape(handle, &s, null, 0) != 0)
        {
            why = SilhouetteReason.OutlineNotShown;
            return false;
        }
        switch (s.State)
        {
            case RenderNative.ShapeOk: break;
            case RenderNative.ShapeOff:
                why = SilhouetteReason.MeshUnavailable;
                return false;
            case RenderNative.ShapeUnreadable:
                why = SilhouetteReason.NoMeshShape;
                return false;
            default:
                why = SilhouetteReason.ShapePending;  // not read yet (the next client step reads it)
                return false;
        }
        if (Points(new ShapeKey(s.ModelKey, Guid.Empty), handle, s.HeadBytes, out why) is not { } pts) return false;
        pose = new MeshPose(new WorldPosition(s.X, s.Y, s.Z), new Quaternion(s.Qx, s.Qy, s.Qz, s.Qw), new Vector3(s.Sx, s.Sy, s.Sz));
        support = pts;
        return true;
    }

    // The points of one model from the cache, else null while the worker reads it or after it could not. A model that
    // failed is tried again after five seconds.
    private static Vector3[]? Points(ShapeKey key, ulong handle, uint headBytes, out SilhouetteReason why)
    {
        why = SilhouetteReason.ShapePending;
        var now = Environment.TickCount64;
        if (!Models.TryGetValue(key, out var entry) ||
            (entry.Failed != null && now - entry.FailedAt >= 5000))
        {
            if (key.Model == Guid.Empty && headBytes is 0 or > 64 * 1024)
            {
                why = SilhouetteReason.NoMeshShape;
                return null;
            }
            if (!Monitor.TryEnter(CacheGate)) return null;
            try
            {
                if (!Models.TryGetValue(key, out entry) ||
                    (entry.Failed != null && now - entry.FailedAt >= 5000))
                {
                    if (Pending.Count + _active >= MaxPending) return null;
                    if (Models.Count >= MaxModels)
                    {
                        var victim = Models.Where(kv => kv.Value.Points != null || kv.Value.Failed != null)
                            .MinBy(kv => Volatile.Read(ref kv.Value.Used));
                        if (victim.Value == null) return null;
                        Models.TryRemove(victim.Key, out _);
                    }
                    entry = new Entry
                    {
                        Key = key, Handle = handle, HeadBytes = headBytes, Reader = ReadBlob, ModelReader = ReadModel, Used = now,
                    };
                    Models[key] = entry;
                    Pending.Enqueue(entry);
                    if (!_working)
                    {
                        _working = true;
                        ThreadPool.UnsafeQueueUserWorkItem(_ => Work(), null);
                    }
                }
            }
            finally { Monitor.Exit(CacheGate); }
        }
        Volatile.Write(ref entry.Used, now);
        var points = entry.Points;
        why = points != null ? SilhouetteReason.None : entry.Failed != null ? SilhouetteReason.NoMeshShape : SilhouetteReason.ShapePending;
        return points;
    }

    private static bool Current(Entry e) => Models.TryGetValue(e.Key, out var current) && ReferenceEquals(e, current);

    private static void Work()
    {
        while (true)
        {
            Entry e;
            lock (CacheGate)
            {
                if (!Pending.TryDequeue(out e!)) { _working = false; return; }
                _active = 1;
            }
            try
            {
                if (!Current(e)) continue;
                Vector3[]? points = null;
                var no = "the model changed before its head could be copied";
                var t = RenderNative.T5;
                if (e.Key.Model != Guid.Empty)
                {
                    if (Layout(out no) is { } l)
                    {
                        if (e.ModelReader(e.Key.Model) is { Length: <= MaxHeadBytes } bytes && Current(e))
                            points = Decode(bytes, l, e.Reader, out no, () => !Current(e));
                        else no = "the game has no such model";
                    }
                }
                else if (t != null && Layout(out no) is { } layout)
                {
                    var head = new byte[e.HeadBytes];
                    RenderNative.OutlineShape again = default;
                    again.Size = (uint)sizeof(RenderNative.OutlineShape);
                    int rc;
                    fixed (byte* p = head) rc = t->GetOutlineShape(e.Handle, &again, p, (uint)head.Length);
                    if (rc == 0 && again.State == RenderNative.ShapeOk && again.ModelKey == e.Key.Drawn && again.HeadBytes == e.HeadBytes && Current(e))
                        points = Decode(head, layout, e.Reader, out no, () => !Current(e));
                }
                if (Current(e))
                {
                    if (points != null) e.Points = points;
                    else { e.FailedAt = Environment.TickCount64; e.Failed = no; }
                }
            }
            catch (Exception ex)
            {
                if (Current(e)) { e.FailedAt = Environment.TickCount64; e.Failed = ex.Message; }
            }
            finally { lock (CacheGate) _active = 0; }
        }
    }

    /// <summary>Retire the cache and queued work without joining the worker or doing disk IO on a game/render thread.
    /// A worker already reading can finish, but its detached entry cannot repopulate the cache.</summary>
    internal static void Clear()
    {
        lock (CacheGate)
        {
            Models.Clear();
            Pending.Clear();
        }
    }

    internal static void ResetForTests()
    {
        Clear();
        lock (LayoutGate)
        {
            _layout = null;
            _layoutWhy = "";
            _layoutTried = 0;
        }
        ReadBlob = hash => ResourceStore.ReadBlob(hash);
        ReadModel = ModelBytes;
    }
}

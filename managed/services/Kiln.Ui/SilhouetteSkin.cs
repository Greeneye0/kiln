// SPDX-License-Identifier: MIT
// Positions, weights, palette and inverse bind matrices follow docs/re/models.md, "Vertex streams" and
// "Skinning stream". These are immutable resource copies. No model pointers leave the engine.
using System.Numerics;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

internal readonly record struct SkinVertex(Vector3 At, uint Joints, uint Weights);

internal readonly record struct SkinLayout(int Map, int Inverse, int Positions, int Skins, int Indices,
    int SkinOffset, int IndexOffset, int IndexCount);

internal sealed record SkinMesh(SkinVertex[] Vertices, int[] Indices, ushort[] Map, Matrix4x4[] Inverse)
{
    internal SkinMesh? Distant { get; init; }

    internal void Skin(ReadOnlySpan<Matrix4x4> joints, Matrix4x4 world, Span<Vector3> output)
    {
        Span<Matrix4x4> palette = stackalloc Matrix4x4[Map.Length];
        for (int i = 0; i < Map.Length; ++i)
            palette[i] = Inverse[i] * joints[Map[i]] * world;
        int at = 0;
        foreach (var v in Vertices)
        {
            Vector3 sum = default;
            uint ids = v.Joints;
            for (uint weights = v.Weights; weights != 0; weights >>= 8, ids >>= 8)
                if ((byte)weights != 0)
                    sum += Vector3.Transform(v.At, palette[(byte)ids]) * (byte)weights;
            output[at++] = sum / 255;
        }
    }

    // Called by the model worker. Fields, array sizes and unknown layouts fail closed for that model.
    internal static SkinMesh? Read(Guid model, int joints)
    {
        var root = GameTypes.Find("keen::RenderModel");
        var hierarchy = GameTypes.Find("keen::ModelHierarchyResource");
        var mesh = GameTypes.Find("keen::RenderModelMesh");
        if (root is null || hierarchy is null || mesh is null || MeshShapes.Layout(out _) is not { } l ||
            GameTypes.Find("keen::Matrix43") is not { Size: 64 } ||
            ResourceStore.Read(new ResourceId(model, root.Hash, 0)) is not { } data || data.Length < l.ModelSize)
            return null;
        static int Field(GameType type, string name) => type.Field(name)?.Offset ?? throw new InvalidDataException(name);
        var skeleton = new Guid(data.AsSpan(Field(root, "hierarchy"), 16));
        if (skeleton == Guid.Empty || ResourceStore.Read(new ResourceId(skeleton, hierarchy.Hash, 0)) is not { } rig ||
            rig.Length < hierarchy.Size || l.HashSize != 16) return null;
        var layout = new SkinLayout(Field(root, "skinningMap"), Field(hierarchy, "skinToJointMatrices"),
            Field(root, "vertexData"), Field(root, "skinningData"), Field(root, "indexData"),
            Field(mesh, "skinVertexOffset"), Field(mesh, "indexOffset"), Field(mesh, "indexCount"));
        var hash = data.AsSpan(l.RenderDataHash, l.HashSize).ToArray();
        return ResourceStore.ReadBlob(hash) is { } blob ? ReadLevels(data, rig, blob, joints, l, layout) : null;
    }

    internal static SkinMesh? ReadLevels(byte[] data, byte[] rig, byte[] blob, int joints, MeshLayout l, SkinLayout layout)
    {
        if (Decode(data, rig, blob, joints, l, layout) is not { } full) return null;
        // The last level can be a card. Fall back to the full mesh when no skinned triangles remain.
        if (ReadInt32LittleEndian(data.AsSpan(l.Lods + 4)) < 2 ||
            Decode(data, rig, blob, joints, l, layout, 4) is not { Indices.Length: > 0 } small) return full;
        return full with { Distant = small };
    }

    internal static SkinMesh? Decode(byte[] data, byte[] rig, byte[] blob, int joints, MeshLayout l, SkinLayout layout, int level = 0)
    {
        static int Int(byte[] bytes, int field) => ReadInt32LittleEndian(bytes.AsSpan(field));
        static float Real(byte[] bytes, int field) => ReadSingleLittleEndian(bytes.AsSpan(field));
        static ReadOnlySpan<byte> ArrayAt(byte[] bytes, int field, int stride)
        {
            int count = Int(bytes, field + 4);
            return count == 0 ? [] : bytes.AsSpan(checked(field + Int(bytes, field)), checked(stride * count));
        }
        static ReadOnlySpan<byte> Range(byte[] blob, byte[] head, int field) =>
            blob.AsSpan(Int(head, field), Int(head, field + sizeof(int)));
        var mapBytes = ArrayAt(data, layout.Map, sizeof(ushort));
        var rigBytes = ArrayAt(rig, layout.Inverse, Marshal.SizeOf<Matrix4x4>());
        if (mapBytes.IsEmpty || mapBytes.Length > 256 * sizeof(ushort) || rigBytes.Length != joints * Marshal.SizeOf<Matrix4x4>()) return null;
        var map = MemoryMarshal.Cast<byte, ushort>(mapBytes).ToArray();
        var matrices = MemoryMarshal.Cast<byte, Matrix4x4>(rigBytes);
        var inverse = new Matrix4x4[map.Length];
        for (int i = 0; i < map.Length; ++i)
        {
            if (map[i] >= matrices.Length) return null;
            var m = matrices[map[i]];
            m.M14 = m.M24 = m.M34 = 0;
            m.M44 = 1;
            inverse[i] = m;
        }
        var lods = ArrayAt(data, l.Lods, l.LodSize);
        if (lods.IsEmpty) return null;
        lods = lods[(Math.Min(level, lods.Length / l.LodSize - 1) * l.LodSize)..];
        int first = ReadInt32LittleEndian(lods[l.LodMeshOffset..]);
        int count = ReadInt32LittleEndian(lods[l.LodMeshCount..]);
        var records = ArrayAt(data, l.Meshes, l.MeshSize);
        if (first < 0 || count <= 0 || count > records.Length / l.MeshSize - first) return null;
        var scale = new Vector3(Real(data, l.ScaleX), Real(data, l.ScaleY), Real(data, l.ScaleZ));
        var offset = new Vector3(Real(data, l.OffsetX), Real(data, l.OffsetY), Real(data, l.OffsetZ));
        var positions = Range(blob, data, layout.Positions);
        var skins = Range(blob, data, layout.Skins);
        var indices = Range(blob, data, layout.Indices);
        var vertices = new List<SkinVertex>();
        var triangles = new List<int>();
        var groups = new Dictionary<(int, int, int), int>();
        checked
        {
            for (int m = first; m < first + count; ++m)
            {
                var rec = records.Slice(l.MeshSize * m, l.MeshSize);
                if (rec[l.MeshQuantization] != l.QuantizedX21) return null;
                int n = ReadInt32LittleEndian(rec[l.MeshVertexCount..]);
                int pos = ReadInt32LittleEndian(rec[l.MeshVertexOffset..]);
                int skin = ReadInt32LittleEndian(rec[layout.SkinOffset..]);
                if (!groups.TryGetValue((pos, skin, n), out int start))
                {
                    start = vertices.Count;
                    groups.Add((pos, skin, n), start);
                    if (n <= 0 || n > MeshShapes.MaxVertices - start) return null;
                    var p = positions.Slice(pos, n * 8);
                    var s = skins.Slice(skin * 8, n * 8);
                    for (int i = 0; i < n; ++i)
                    {
                        uint lo = ReadUInt32LittleEndian(p[(8 * i)..]), hi = ReadUInt32LittleEndian(p[(8 * i + 4)..]);
                        var q = new Vector3(lo >> 11, ((lo & 2047) << 10) | ((hi >> 21) & 1023), hi & 2097151);
                        uint ids = ReadUInt32LittleEndian(s[(8 * i)..]), weights = ReadUInt32LittleEndian(s[(8 * i + 4)..]);
                        int sum = 0;
                        for (int j = 0; j < 32; j += 8)
                        {
                            int w = (int)((weights >> j) & 255);
                            if (w > 0 && ((ids >> j) & 255) >= map.Length) return null;
                            sum += w;
                        }
                        if (sum != 255) return null;
                        vertices.Add(new SkinVertex(offset + scale * (q / 2097151), ids, weights));
                    }
                }
                int begin = ReadInt32LittleEndian(rec[layout.IndexOffset..]), length = ReadInt32LittleEndian(rec[layout.IndexCount..]);
                if (length % 3 != 0) return null;
                foreach (var index in MemoryMarshal.Cast<byte, ushort>(indices.Slice(begin * 2, length * 2)))
                {
                    if (index >= n) return null;
                    triangles.Add(start + index);
                }
            }
        }
        if (level == 0) return new SkinMesh([.. vertices], [.. triangles], map, inverse);
        // Coarser levels often share LOD 0's vertex stream. Skin only their referenced vertices.
        var indicesUsed = new int[vertices.Count];
        var used = new List<SkinVertex>();
        for (int i = 0; i < triangles.Count; ++i)
        {
            int index = triangles[i];
            if (indicesUsed[index] == 0)
            {
                used.Add(vertices[index]);
                indicesUsed[index] = used.Count;
            }
            triangles[i] = indicesUsed[index] - 1;
        }
        return new SkinMesh([.. used], [.. triangles], map, inverse);
    }
}

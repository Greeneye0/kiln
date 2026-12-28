// SPDX-License-Identifier: MIT
// OutlineOptions.Silhouette's model shape (0.2.0-dev.32.13): a model head and its renderData blob decoded into support
// points (21-bit quantized positions, the first LOD's vertex groups), placed with the instance's pose and projected.
// The layout is the one kiln.types gives for keen::RenderModel on clients 26430625..27063612.
using System.Buffers.Binary;
using System.Numerics;
using Xunit;

namespace Kiln.MeshSilhouetteTests;

public sealed class MeshSilhouetteTests
{
    // keen::RenderModel 352 B: positionScale 64, positionOffset 76, meshes 108, lods 116, renderData 272 (hash +0),
    // vertexData 320 (start +0); RenderModelMesh 56 B: vertexCount 20, vertexDataByteOffset 40, positionQuantization 55;
    // RenderModelLod 12 B: meshOffset 0, meshCount 4; x21y21z21_unorm = 1
    internal static readonly MeshLayout L = new(352, 64, 68, 72, 76, 80, 84, 108, 116, 272, 16, 320, 56, 20, 40, 55, 1, 12, 0, 4);

    private static void Encode(Span<byte> at, uint x, uint y, uint z)
    {
        var lo = x << 11 | y >> 10;
        var hi = (y & 0x3FF) << 21 | z;
        BinaryPrimitives.WriteUInt32LittleEndian(at, lo);
        BinaryPrimitives.WriteUInt32LittleEndian(at[4..], hi);
    }

    // A model whose box is [-1, 1] x [0, 2] x [-0.5, 0.5]: the 8 corners and a point inside, in one vertex group shared
    // by the two meshes of LOD 0, plus a third mesh (LOD 1) far away that must not count.
    internal static (byte[] Head, byte[] Blob) Model(byte quantization = 1)
    {
        var head = new byte[352 + 3 * 56 + 2 * 12];
        void F(int at, float v) => BinaryPrimitives.WriteSingleLittleEndian(head.AsSpan(at), v);
        void U(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(at), v);
        F(64, 2); F(68, 2); F(72, 1);       // scale
        F(76, -1); F(80, 0); F(84, -0.5f);  // offset
        U(108, 352 - 108); U(112, 3);       // meshes
        U(116, 352 + 168 - 116); U(120, 2); // lods
        U(272, 4096); U(276, 0xABCD);       // renderData's hash: size, h0
        U(320, 64);                         // vertexData.start
        for (var m = 0; m < 3; m++)
        {
            var rec = 352 + m * 56;
            U(rec + 20, m < 2 ? 9u : 1u);
            U(rec + 40, m < 2 ? 0u : 9 * 8u);
            head[rec + 55] = quantization;
        }
        U(352 + 168, 0); U(352 + 168 + 4, 2);       // LOD 0: meshes 0, 1
        U(352 + 168 + 12, 2); U(352 + 168 + 16, 1); // LOD 1: mesh 2
        var blob = new byte[4096];
        const uint Max = (1u << 21) - 1;
        var n = 0;
        foreach (var x in new[] { 0u, Max })
            foreach (var y in new[] { 0u, Max })
                foreach (var z in new[] { 0u, Max })
                    Encode(blob.AsSpan(64 + 8 * n++), x, y, z);
        Encode(blob.AsSpan(64 + 8 * n++), Max / 2, Max / 2, Max / 2);
        Encode(blob.AsSpan(64 + 8 * n), Max, Max, Max);  // LOD 1's group would sit here; the same corner, harmless
        return (head, blob);
    }

    [Fact]
    public void The_first_lod_decodes_to_the_models_corners()
    {
        var (head, blob) = Model();
        byte[]? asked = null;
        var pts = MeshShapes.Decode(head, L, h => { asked = h; return blob; }, out var why);
        Assert.Equal("", why);
        Assert.NotNull(pts);
        Assert.Equal(16, asked!.Length);
        Assert.Equal(4096u, BinaryPrimitives.ReadUInt32LittleEndian(asked));
        Assert.Equal(8, pts!.Length);  // the inner point is never a support point
        foreach (var p in pts)
        {
            Assert.True(MathF.Abs(MathF.Abs(p.X) - 1) < 1e-5f, $"x {p.X}");
            Assert.True(MathF.Abs(p.Y) < 1e-5f || MathF.Abs(p.Y - 2) < 1e-5f, $"y {p.Y}");
            Assert.True(MathF.Abs(MathF.Abs(p.Z) - 0.5f) < 1e-5f, $"z {p.Z}");
        }
    }

    [Fact]
    public void The_bit_split_is_the_documented_one()
    {
        // y straddles the two words: its low 10 bits are hi's bits 21..30 (bit 63 unused)
        var (head, blob) = Model();
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(352 + 20), 1);  // one vertex in LOD 0's group
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(352 + 56 + 20), 1);
        Encode(blob.AsSpan(64), 1, 0x155555, 7);
        var pts = MeshShapes.Decode(head, L, _ => blob, out _)!;
        var p = Assert.Single(pts);
        const float Max = (1u << 21) - 1;
        Assert.Equal(-1 + 2 * (1 / Max), p.X, 5);
        Assert.Equal(2 * (0x155555 / Max), p.Y, 5);
        Assert.Equal(-0.5f + 7 / Max, p.Z, 5);
    }

    [Fact]
    public void A_model_Kiln_cannot_read_has_no_shape_and_says_why()
    {
        var (head, blob) = Model();
        Assert.Null(MeshShapes.Decode(head, L, _ => null, out var why));
        Assert.Contains("render data", why);
        Assert.Null(MeshShapes.Decode(Model(quantization: 0).Head, L, _ => blob, out why));  // f16 positions: not read
        Assert.Contains("quantized", why);
        Assert.Null(MeshShapes.Decode(head.AsSpan(0, 200), L, _ => blob, out why));
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(112), 100);  // more meshes than the head holds
        Assert.Null(MeshShapes.Decode(head, L, _ => blob, out why));
        Assert.Contains("meshes", why);
    }

    [Fact]
    public void A_partial_or_invalid_model_is_not_a_mesh_shape()
    {
        var (head, blob) = Model();
        head[352 + 56 + 55] = 0;  // one supported mesh must not hide the unsupported mesh beside it
        Assert.Null(MeshShapes.Decode(head, L, _ => blob, out _));
        head[352 + 56 + 55] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(352 + 56 + 40), (uint)blob.Length);
        Assert.Null(MeshShapes.Decode(head, L, _ => blob, out _));
        Assert.Null(MeshShapes.Decode(head, L with { ScaleX = int.MaxValue }, _ => blob, out _));
    }

    [Fact]
    public void The_pose_places_turns_and_scales_the_shape_and_its_hull_surrounds_the_model()
    {
        var (head, blob) = Model();
        var pts = MeshShapes.Decode(head, L, _ => blob, out _)!;
        var cam = new RenderCamera(new WorldPosition(500, 41, 1000), Quaternion.Identity, MathF.PI / 3);  // looking along +Z
        var turned = new MeshPose(new WorldPosition(500, 40, 1010), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2),
            new Vector3(2, 1, 1));
        // a quarter turn about y takes the model's x (scaled to +-2) to -z: depth 1008..1012, width only +-0.5 in x
        var corner = turned.Place(new Vector3(1, 0, 0.5f));
        Assert.Equal(500.5, corner.X, 4);
        Assert.Equal(1008, corner.Z, 4);
        Span<Vector2> points = stackalloc Vector2[98];
        Span<Vector2> hull = stackalloc Vector2[99];
        var n = MeshShapes.Silhouette(cam, turned, pts, 1920, 1080, points, hull);
        Assert.InRange(n, 4, 8);
        Assert.True(cam.Project(new WorldPosition(500, 41, 1010), 1920, 1080, out var mid, out _));
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (var p in hull[..n])
            (minX, maxX, minY, maxY) = (MathF.Min(minX, p.X), MathF.Max(maxX, p.X), MathF.Min(minY, p.Y), MathF.Max(maxY, p.Y));
        Assert.InRange(mid.X, minX, maxX);
        Assert.InRange(mid.Y, minY, maxY);
        var behind = turned with { Position = new WorldPosition(500, 40, 990) };
        Assert.Equal(0, MeshShapes.Silhouette(cam, behind, pts, 1920, 1080, points, hull));
    }

    [Fact]
    public void Support_directions_are_the_98_of_the_grid_shell()
    {
        Assert.Equal(98, MeshShapes.Directions.Length);
        Assert.Equal(98, MeshShapes.Directions.Distinct().Count());
    }
}

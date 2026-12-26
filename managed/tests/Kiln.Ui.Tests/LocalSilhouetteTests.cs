// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

using Kiln;

namespace LocalSilhouetteTestSuite;

public sealed class LocalSilhouetteTests
{
    private static readonly RenderCamera Camera = new(new WorldPosition(0, 0, 0), Quaternion.Identity, MathF.PI / 2);

    [Fact]
    public unsafe void Older_preview_tables_end_before_the_optional_pose_read()
    {
        Assert.Equal(72, sizeof(PreviewNative.EntityTable));
        Assert.Equal(80, sizeof(PreviewNative.PoseTable));
        Assert.Equal(17480, sizeof(PreviewNative.Snapshot));
        var f = new PreviewNative.Snapshot();
        Assert.Equal(68, f.Models - (byte*)&f);
        Assert.Equal(1092, (byte*)f.Matrices - (byte*)&f);
    }

    [Fact]
    public void Without_a_request_no_models_are_read_and_no_pass_or_pose_is_requested()
    {
        Assert.False(LocalSilhouettes.Drawing);
        Assert.Null(Ui.World.LocalSilhouetteTint);
        Assert.False(LocalSilhouettes.Drawing);
    }

    [Fact]
    public void A_hidden_surface_does_not_show_through_the_nearer_mesh_or_make_an_internal_border()
    {
        var mask = new SilhouetteMask();
        var square = new Vector3[] { new(-1, -1, 2), new(1, -1, 2), new(1, 1, 2), new(-1, 1, 2) };
        int[] triangles = [0, 1, 2, 0, 2, 3];
        mask.Begin(Camera, 256, 256);
        mask.Add(square, triangles);
        var tint = Color.FromRgba(0x4080a040);
        var faces = mask.Edges(tint).ToArray();
        Assert.NotEmpty(faces);
        Assert.All(faces, face =>
        {
            Assert.Equal(tint, face.Color);
            Assert.Equal(2f, face.Corner.Z, 3);
            Assert.True(MathF.Max(MathF.Abs(face.Corner.X), MathF.Abs(face.Corner.Y)) >= 0.9f);
        });
        mask.Add([new(-1, -1, 3), new(1, -1, 3), new(1, 1, 3)], [0, 1, 2]);
        Assert.Equal(faces, mask.Edges(tint).ToArray());
        mask.Begin(Camera, 256, 256);
        Assert.Empty(mask.Edges(tint).ToArray());
    }

    [Fact]
    public void Model_map_inverse_bind_and_two_weights_move_with_the_arm()
    {
        var v = new SkinVertex(new Vector3(1, 0, 0), 0x0100u, 0x7f80u);
        var mesh = new SkinMesh([v], [], [2, 0], [Matrix4x4.CreateTranslation(-1, 0, 0), Matrix4x4.Identity]);
        Matrix4x4[] joints = [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.CreateTranslation(1, 0, 0)];
        var output = new Vector3[1];
        mesh.Skin(joints, Matrix4x4.Identity, output);
        Assert.Equal(Vector3.UnitX, output[0]);
        joints[2] = Matrix4x4.CreateTranslation(1, 1, 0);
        mesh.Skin(joints, Matrix4x4.CreateTranslation(0, 0, 2), output);
        Assert.Equal(128f / 255, output[0].Y, 4);
        Assert.Equal(2f, output[0].Z, 4);
    }
}

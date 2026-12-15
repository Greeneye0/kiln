// SPDX-License-Identifier: MIT
// CameraPose.LookAt and the rendered view's projection and picking math, with no game.
using System.Numerics;
using Kiln;
using Xunit;

namespace CameraTests;

public sealed class CameraVisualTests
{
    private static readonly WorldPosition Origin = new(0, 0, 0);

    private static Vector3 Forward(Quaternion q) => Vector3.Transform(Vector3.UnitZ, q);
    private static Vector3 Up(Quaternion q) => Vector3.Transform(Vector3.UnitY, q);

    private static void Near(Vector3 want, Vector3 got, float eps = 1e-5f) =>
        Assert.True(Vector3.Distance(want, got) <= eps, $"want {want}, got {got}");

    // A snapshot of a camera at `at` turned by `q`: 90 degrees, square, near 0.1, far 1000.
    private static CameraVisualSnapshot Shot(Quaternion? q = null, WorldPosition? at = null, float fov = 90, float aspect = 1, float near = 0.1f, float far = 1000) =>
        new(new CameraPose(at ?? Origin, q ?? Quaternion.Identity), fov, aspect, near, far, 77, 5, 1, TimeSpan.Zero);

    private static readonly Vector2 Zero = Vector2.Zero, Hundred = new(100, 100);

    [Fact]
    public void LookAt_turns_plus_Z_onto_the_target()
    {
        // +90 degrees about world Y maps +Z to +X (the chapter's helper check)
        var east = CameraPose.LookAt(Origin, new WorldPosition(10, 0, 0), Vector3.UnitY);
        Near(Vector3.UnitX, Forward(east.Rotation));
        Near(Vector3.UnitY, Up(east.Rotation));
        Assert.Equal(Origin, east.Position);
        var half = MathF.Sqrt(0.5f);
        Assert.True(Math.Abs(Quaternion.Dot(new Quaternion(0, half, 0, half), east.Rotation)) > 0.99999f);

        var ahead = CameraPose.LookAt(Origin, new WorldPosition(0, 0, 5), Vector3.UnitY);
        Assert.True(Math.Abs(Quaternion.Dot(Quaternion.Identity, ahead.Rotation)) > 0.99999f);

        // looking down and to the side: forward is the normalized direction, up stays square to it and on the up side
        var from = new WorldPosition(100, 50, -20);
        var down = CameraPose.LookAt(from, new WorldPosition(103, 46, -20), Vector3.UnitY);
        Near(Vector3.Normalize(new Vector3(3, -4, 0)), Forward(down.Rotation));
        Assert.True(Math.Abs(Vector3.Dot(Up(down.Rotation), Forward(down.Rotation))) < 1e-5f);
        Assert.True(Up(down.Rotation).Y > 0);
        Assert.Equal(1f, down.Rotation.Length(), 5);

        // up that is not square to the view is corrected, not refused; its length does not matter
        var tilted = CameraPose.LookAt(Origin, new WorldPosition(0, 0, 1), new Vector3(0, 3, 3));
        Near(Vector3.UnitY, Up(tilted.Rotation));

        // every quadrant of the basis conversion (the trace is negative behind the camera)
        foreach (var target in new[] { new WorldPosition(0, 0, -1), new WorldPosition(-1, 0, 0), new WorldPosition(0.3, 0.2, -1), new WorldPosition(-1, -0.5, -0.2) })
        {
            var p = CameraPose.LookAt(Origin, target, Vector3.UnitY);
            var t = Vector3.Normalize(new Vector3((float)target.X, (float)target.Y, (float)target.Z));
            Near(t, Forward(p.Rotation));
            Assert.True(Up(p.Rotation).Y > 0);
        }
    }

    [Fact]
    public void LookAt_refuses_what_has_no_single_answer()
    {
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(Origin, new WorldPosition(0, 10, 0), Vector3.UnitY));          // up along the view
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(Origin, new WorldPosition(0, -10, 0), Vector3.UnitY));         // and against it
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(Origin, new WorldPosition(0, 0, 0.00005), Vector3.UnitY));     // under 0.0001 m
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(Origin, new WorldPosition(1, 0, 0), Vector3.Zero));
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(Origin, new WorldPosition(1, 0, 0), new Vector3(float.NaN, 1, 0)));
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(new WorldPosition(double.PositiveInfinity, 0, 0), new WorldPosition(1, 0, 0), Vector3.UnitY));
        Assert.Throws<ArgumentException>(() => CameraPose.LookAt(Origin, new WorldPosition(1, double.NaN, 0), Vector3.UnitY));
        // just inside the limit is fine: |dot| = 0.9998
        var f = new WorldPosition(Math.Sqrt(1 - 0.9998 * 0.9998), 0.9998, 0);
        CameraPose.LookAt(Origin, f, Vector3.UnitY);
    }

    [Fact]
    public void Project_puts_the_view_centre_in_the_middle_and_keeps_depth()
    {
        var p = Shot().Project(new WorldPosition(0, 0, 10), Zero, Hundred);
        Assert.Equal(new CameraProjection(true, true, new Vector2(50, 50), 10, 77), p);
        // 90 degrees, aspect 1: x = z is the right edge, y = z/2 a quarter from the top
        Assert.Equal(new Vector2(100, 50), Shot().Project(new WorldPosition(10, 0, 10), Zero, Hundred).Pixel);
        Assert.Equal(new Vector2(50, 25), Shot().Project(new WorldPosition(0, 5, 10), Zero, Hundred).Pixel);
        // the aspect ratio widens x only; the origin shifts the rectangle
        var wide = Shot(aspect: 2).Project(new WorldPosition(10, 0, 10), new Vector2(10, 20), new Vector2(200, 100));
        Assert.Equal(new Vector2(10 + 200 * 0.75f, 20 + 50), wide.Pixel);
        Assert.True(wide.OnScreen);
        // the camera's own pose: turned to +X and moved
        var east = Shot(q: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), at: new WorldPosition(1000, 50, -3));
        var centre = east.Project(new WorldPosition(1010, 50, -3), Zero, Hundred);
        Assert.True(centre.OnScreen);
        Assert.Equal(10f, centre.DepthMetres, 4);
        Near(new Vector3(50, 50, 0), new Vector3(centre.Pixel!.Value, 0), 1e-3f);
        // a narrower lens: tan(30 deg) at 60 degrees
        var narrow = Shot(fov: 60).Project(new WorldPosition(0, 10 * Math.Tan(Math.PI / 6), 10), Zero, Hundred);
        Assert.Equal(0f, narrow.Pixel!.Value.Y, 3);
    }

    [Fact]
    public void Project_outside_the_depth_has_no_pixel_and_outside_the_rectangle_is_not_on_screen()
    {
        Assert.Equal(new CameraProjection(false, false, null, -5, 77), Shot().Project(new WorldPosition(0, 0, -5), Zero, Hundred));   // behind
        Assert.Equal(new CameraProjection(false, false, null, 0.1f, 77), Shot().Project(new WorldPosition(0, 0, 0.1), Zero, Hundred)); // on the near plane
        Assert.False(Shot().Project(new WorldPosition(0, 0, 1000.5), Zero, Hundred).WithinDepth);                                      // past the far plane
        Assert.True(Shot().Project(new WorldPosition(0, 0, 1000), Zero, Hundred).WithinDepth);                                         // on it
        var right = Shot().Project(new WorldPosition(30, 0, 10), Zero, Hundred);
        Assert.Equal(new CameraProjection(true, false, new Vector2(200, 50), 10, 77), right);   // off-screen pixels stay available
        // a depth past float's range stays finite
        var deep = Shot().Project(new WorldPosition(0, 0, 1e300), Zero, Hundred);
        Assert.False(deep.WithinDepth);
        Assert.Equal(float.MaxValue, deep.DepthMetres);
        Assert.Equal(-float.MaxValue, Shot().Project(new WorldPosition(0, 0, -1e300), Zero, Hundred).DepthMetres);
        // a pixel that does not fit a float: none, and not on screen
        var overflow = Shot(near: 1e-30f).Project(new WorldPosition(1e30, 0, 1e-29), Zero, Hundred);
        Assert.True(overflow.WithinDepth);
        Assert.False(overflow.OnScreen);
        Assert.Null(overflow.Pixel);
    }

    [Fact]
    public void Project_refuses_bad_arguments_and_snapshots_no_frame_can_have()
    {
        var s = Shot();
        var point = new WorldPosition(0, 0, 10);
        Assert.Throws<ArgumentException>(() => s.Project(new WorldPosition(double.NaN, 0, 10), Zero, Hundred));
        Assert.Throws<ArgumentException>(() => s.Project(point, new Vector2(float.PositiveInfinity, 0), Hundred));
        Assert.Throws<ArgumentException>(() => s.Project(point, Zero, new Vector2(0, 100)));
        Assert.Throws<ArgumentException>(() => s.Project(point, Zero, new Vector2(100, 32769)));
        Assert.Throws<ArgumentException>(() => s.Project(point, Zero, new Vector2(float.NaN, 100)));
        s.Project(point, Zero, new Vector2(32768, 32768));
        Assert.Throws<ArgumentException>(() => Shot(fov: 0.5f).Project(point, Zero, Hundred));      // under 0.01 rad
        Assert.Throws<ArgumentException>(() => Shot(fov: 179.9f).Project(point, Zero, Hundred));
        Assert.Throws<ArgumentException>(() => Shot(aspect: 30).Project(point, Zero, Hundred));
        Assert.Throws<ArgumentException>(() => Shot(near: 0).Project(point, Zero, Hundred));
        Assert.Throws<ArgumentException>(() => Shot(near: 5, far: 5).Project(point, Zero, Hundred));
        Assert.Throws<ArgumentException>(() => Shot(q: new Quaternion(0, 0, 0, 2)).Project(point, Zero, Hundred));
        Assert.Throws<ArgumentException>(() => Shot(at: new WorldPosition(double.NaN, 0, 0)).Project(point, Zero, Hundred));
        // a snapshot rotation within the engine's tolerance is normalized, not refused
        Assert.True(Shot(q: new Quaternion(0, 0, 0, 1.004f)).Project(point, Zero, Hundred).OnScreen);
    }

    [Fact]
    public void PickRay_uses_the_eye_and_converts_forward_depth_to_distance_along_the_ray()
    {
        var shot = Shot(at: new WorldPosition(10, 20, -7), near: 2, far: 64);
        var centre = shot.PickRay(new Vector2(50, 50), Zero, Hundred)!;
        Assert.Equal(shot.Pose.Position, centre.Origin);
        Assert.Equal(new WorldPosition(0, 0, 1), centre.Direction);
        Assert.Equal(2, centre.NearMetres);
        Assert.Equal(64, centre.FarMetres);
        Assert.Equal(centre.Origin, centre.At(0));
        Assert.Equal(new WorldPosition(10, 20, -12), centre.At(-5));
        Assert.Equal("metres", Assert.Throws<ArgumentException>(() => centre.At(double.NaN)).ParamName);
        Assert.Equal("metres", Assert.Throws<ArgumentException>(() => centre.At(double.PositiveInfinity)).ParamName);
        Assert.Equal("metres", Assert.Throws<ArgumentException>(() => centre.At(double.NegativeInfinity)).ParamName);
        Assert.Equal("metres", Assert.Throws<ArgumentException>(() => (centre with { Origin = new(0, 0, double.MaxValue) }).At(double.MaxValue)).ParamName);
        Assert.Null(Assert.Throws<ArgumentException>(() => (centre with { Origin = new(double.NaN, 0, 0) }).At(0)).ParamName);
        Assert.Null(Assert.Throws<ArgumentException>(() => (centre with { Direction = new(double.PositiveInfinity, 0, 0) }).At(0)).ParamName);
        Assert.False(shot.Project(centre.At(centre.NearMetres), Zero, Hundred).WithinDepth);
        Assert.True(shot.Project(centre.At(centre.FarMetres), Zero, Hundred).WithinDepth);

        // At (75, 25) the camera-space ray advances (0.5, 0.5, 1) per metre of depth.
        var oblique = shot.PickRay(new Vector2(75, 25), Zero, Hundred)!;
        Assert.Equal(1, oblique.Direction.DistanceTo(Origin), 14);
        Assert.Equal(2 * Math.Sqrt(1.5), oblique.NearMetres, 12);
        Assert.Equal(64 * Math.Sqrt(1.5), oblique.FarMetres, 12);
        Assert.True(oblique.At(oblique.NearMetres).DistanceTo(new(11, 21, -5)) < 1e-12);
        Assert.True(oblique.At(oblique.FarMetres).DistanceTo(new(42, 52, 57)) < 1e-12);
        Assert.False(shot.Project(oblique.At(oblique.NearMetres - 0.001), Zero, Hundred).WithinDepth);
        Assert.True(shot.Project(oblique.At(oblique.NearMetres + 0.001), Zero, Hundred).WithinDepth);
        Assert.True(shot.Project(oblique.At(oblique.FarMetres - 0.001), Zero, Hundred).WithinDepth);
        Assert.False(shot.Project(oblique.At(oblique.FarMetres + 0.001), Zero, Hundred).WithinDepth);
    }

    [Fact]
    public void PickRay_follows_the_overhead_override_and_uses_the_scaled_render_rectangle()
    {
        // Player looking along +Z, but the rendered camera looks down, with north up on screen.
        var eye = new WorldPosition(30, 70, -40);
        var player = Shot(at: eye, aspect: 2);
        var overhead = player with { Pose = CameraPose.LookAt(eye, new(30, 0, -40), Vector3.UnitZ) };
        var target = new WorldPosition(40, 50, -35);
        const float scale = 1.5f;
        var origin = new Vector2(80, 30) * scale;
        var size = new Vector2(640, 480) * scale; // view surface stretched relative to the lens
        var pixel = new Vector2(480, 210) * scale;
        Assert.Equal(pixel, overhead.Project(target, origin, size).Pixel);
        var ray = overhead.PickRay(pixel, origin, size)!;
        Assert.True(ray.At(eye.DistanceTo(target)).DistanceTo(target) < 1e-12);
        Assert.True(player.PickRay(pixel, origin, size)!.Direction.Z > 0.8);
        Assert.Equal(ray, overhead.PickRay(pixel / scale, origin / scale, size / scale));
        Assert.Equal(eye, ray.Origin);
        Assert.Equal(77UL, ray.Frame);
        Assert.Equal(1U, ray.SessionGeneration);
    }

    [Theory]
    [InlineData(900, 1600, 0.5625f, 54)]
    [InlineData(5120, 1440, 3.555556f, 105)]
    public void PickRay_recovers_rotated_world_points_at_large_coordinates(int width, int height, float aspect, float fov)
    {
        // A slightly long quaternion within the snapshot tolerance. X -> Y, Y -> Z, Z -> X.
        var q = new Quaternion(0.502f, 0.502f, 0.502f, 0.502f);
        var eye = new WorldPosition(925_000.0123, -860_000.0456, 999_000.0789);
        var shot = Shot(q, eye, fov, aspect);
        var negated = Shot(new Quaternion(-q.X, -q.Y, -q.Z, -q.W), eye, fov, aspect);
        var origin = new Vector2(-70.5f, 25.25f);
        var size = new Vector2(width, height);
        foreach (var point in new[] {
            new WorldPosition(eye.X + 0.125, eye.Y - 0.015625, eye.Z + 0.03125),
            new WorldPosition(eye.X + 45, eye.Y + 11.125, eye.Z - 21.5) })
        {
            var projected = shot.Project(point, origin, size);
            Assert.True(projected.OnScreen);
            var ray = shot.PickRay(projected.Pixel!.Value, origin, size)!;
            Assert.Equal(eye, ray.Origin);
            Assert.Equal(1, ray.Direction.DistanceTo(Origin), 14);
            Assert.True(ray.At(eye.DistanceTo(point)).DistanceTo(point) < 0.00003);
            var negRay = negated.PickRay(projected.Pixel!.Value, origin, size)!;
            Assert.True(ray.Direction.DistanceTo(negRay.Direction) < 1e-14);
        }

        // Recover known points near all four off-axis corners and verify oblique near/far clipping under rotation.
        foreach (var corner in new[] {
            new Vector2(origin.X + 0.5f, origin.Y + 0.5f),
            new Vector2(origin.X + width - 0.5f, origin.Y + 0.5f),
            new Vector2(origin.X + 0.5f, origin.Y + height - 0.5f),
            new Vector2(origin.X + width - 0.5f, origin.Y + height - 0.5f) })
        {
            var expected = shot.PickRay(corner, origin, size)!;
            var worldPoint = expected.At(120);
            var projected = shot.Project(worldPoint, origin, size);
            Assert.True(projected.WithinDepth && projected.OnScreen);
            Assert.True(Vector2.Distance(corner, projected.Pixel!.Value) < 0.01f);
            var recovered = shot.PickRay(projected.Pixel!.Value, origin, size)!;
            Assert.True(recovered.At(120).DistanceTo(worldPoint) < 0.001);
            Assert.False(shot.Project(expected.At(expected.NearMetres - 0.001), origin, size).WithinDepth);
            Assert.True(shot.Project(expected.At(expected.NearMetres + 0.001), origin, size).WithinDepth);
            Assert.True(shot.Project(expected.At(expected.FarMetres - 0.001), origin, size).WithinDepth);
            Assert.False(shot.Project(expected.At(expected.FarMetres + 0.001), origin, size).WithinDepth);
        }
    }

    [Fact]
    public void A_queued_pick_keeps_its_source_frame_and_world_even_after_the_view_changes()
    {
        var shot = Shot() with { Frame = 513, SessionGeneration = 42 };
        Func<WorldPosition, Vector2, Vector2, CameraProjection> project = shot.Project;
        var pixel = project(new(1, 1, 4), Zero, Hundred).Pixel!.Value;
        var ray = shot.PickRay(pixel, Zero, Hundred)!;
        bool Current(CameraVisualSnapshot latest) =>
            ray.SessionGeneration == latest.SessionGeneration && ray.Frame == latest.Frame;

        Assert.True(Current(shot));
        Assert.False(Current(shot with { Frame = 514 }));
        Assert.False(Current(shot with { SessionGeneration = 43 }));
        // A saved snapshot is still usable offline. Computing a ray never reads a clock or a newer camera.
        Assert.Equal(ray, (shot with { Age = TimeSpan.FromSeconds(1) }).PickRay(pixel, Zero, Hundred));
        var method = typeof(CameraVisualSnapshot).GetMethod(nameof(CameraVisualSnapshot.PickRay))!;
        Assert.True(method.IsDefined(typeof(AnyThreadAttribute), false));
        Assert.False(method.IsDefined(typeof(RequiresCapabilityAttribute), false));
        var at = typeof(CameraPickRay).GetMethod(nameof(CameraPickRay.At))!;
        Assert.True(at.IsDefined(typeof(AnyThreadAttribute), false));
        Assert.False(at.IsDefined(typeof(RequiresCapabilityAttribute), false));
    }

    [Fact]
    public void PickRay_is_half_open_even_when_Project_reports_a_boundary_pixel()
    {
        var shot = Shot();
        var origin = new Vector2(30, 20);
        var size = new Vector2(400, 250);
        var end = origin + size;
        var last = new Vector2(MathF.BitDecrement(end.X), MathF.BitDecrement(end.Y));
        foreach (var x in new[] { origin.X, origin.X + 0.5f, end.X - 0.5f, last.X })
        foreach (var y in new[] { origin.Y, origin.Y + 0.5f, end.Y - 0.5f, last.Y })
        {
            var pixel = new Vector2(x, y);
            var ray = shot.PickRay(pixel, origin, size)!;
            Assert.Equal(pixel, shot.Project(ray.At(20), origin, size).Pixel);
        }

        // The old projection includes the geometric right and bottom edges. Neither is a pickable pixel.
        var edge = 10 * Math.Tan(Math.PI / 4);
        var projected = shot.Project(new(edge, -edge, 10), origin, size);
        Assert.True(projected.OnScreen);
        Assert.Equal(end, projected.Pixel);
        Assert.Null(shot.PickRay(projected.Pixel!.Value, origin, size));
        Assert.Null(shot.PickRay(new(end.X, 100), origin, size));
        Assert.Null(shot.PickRay(new(100, end.Y), origin, size));
        Assert.Null(shot.PickRay(new(MathF.BitDecrement(origin.X), 100), origin, size));
        Assert.Null(shot.PickRay(new(100, MathF.BitDecrement(origin.Y)), origin, size));
        Assert.Null(shot.PickRay(new(200, 10), origin, size));   // upper letterbox bar
        Assert.Null(shot.PickRay(new(200, 280), origin, size));  // lower bar
        Assert.Null(shot.PickRay(new(10, 100), origin, size));   // left pillarbox bar
        Assert.Null(shot.PickRay(new(450, 100), origin, size));  // right pillarbox bar
        Assert.Null(shot.PickRay(new(float.MaxValue, 100), origin, size));
    }

    [Fact]
    public void PickRay_preserves_the_last_inside_pixel_when_a_shifted_view_ends_at_zero()
    {
        var shot = Shot();
        var justInside = new Vector2(MathF.BitDecrement(0));
        Assert.NotNull(shot.PickRay(justInside, -Hundred, Hundred));
        Assert.Null(shot.PickRay(Zero, -Hundred, Hundred));
        // A small positive origin can likewise be lost when subtracting it from a large pixel.
        Assert.NotNull(shot.PickRay(Hundred, new Vector2(1e-16f), Hundred));
        Assert.Null(shot.PickRay(Hundred, Zero, Hundred));
        var large = new Vector2(float.MaxValue);
        Assert.NotNull(shot.PickRay(large, large, Hundred));
        Assert.Equal(shot.PickRay(Zero, Zero, Hundred), shot.PickRay(new(-0.0f, -0.0f), Zero, Hundred));
        Assert.Equal(shot.PickRay(Zero, Zero, Hundred), shot.PickRay(Zero, new(-0.0f, -0.0f), Hundred));
        var tiny = new Vector2(float.Epsilon);
        Assert.NotNull(shot.PickRay(Zero, Zero, tiny));
        Assert.Null(shot.PickRay(tiny, Zero, tiny));
    }

    [Fact]
    public void PickRay_keeps_double_precision_for_extreme_lenses_and_oblique_clips()
    {
        var q = Quaternion.CreateFromYawPitchRoll(1.13f, -0.68f, 0.4f);
        var shot = Shot(q, fov: 179.4f, aspect: 20, near: float.Epsilon, far: float.MaxValue);
        var pixel = new Vector2(0.5f, 32767.5f);
        var size = new Vector2(32768);
        var ray = shot.PickRay(pixel, Zero, size)!;
        Assert.Equal(1, ray.Direction.DistanceTo(Origin), 14);
        Assert.True(ray.NearMetres > float.Epsilon);
        Assert.True(double.IsFinite(ray.FarMetres) && ray.FarMetres > float.MaxValue);
        var projected = shot.Project(ray.At(100), Zero, size);
        Assert.True(Vector2.Distance(pixel, projected.Pixel!.Value) < 0.0001f);
    }

    [Fact]
    public void PickRay_rejects_invalid_pixels_rectangles_and_views_even_when_outside()
    {
        var shot = Shot();
        Assert.Throws<ArgumentException>(() => shot.PickRay(new(float.NaN, 1), Zero, Hundred));
        Assert.Throws<ArgumentException>(() => shot.PickRay(new(1, float.NegativeInfinity), Zero, Hundred));
        Assert.Throws<ArgumentException>(() => shot.PickRay(Zero, new(float.NaN, 0), Hundred));
        Assert.Throws<ArgumentException>(() => shot.PickRay(Zero, new(0, float.PositiveInfinity), Hundred));
        Assert.Throws<ArgumentException>(() => shot.PickRay(Zero, new(float.NegativeInfinity, 0), Hundred));
        foreach (var bad in new[] { 0, -0.0f, -1, 32769, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            Assert.Throws<ArgumentException>(() => shot.PickRay(Zero, Zero, new(bad, 10)));
            Assert.Throws<ArgumentException>(() => shot.PickRay(Zero, Zero, new(10, bad)));
        }
        foreach (var invalid in new[] {
            Shot(fov: 0f), Shot(fov: -60f), Shot(fov: 0.5f), Shot(fov: 179.9f), Shot(fov: 180f), Shot(fov: float.NaN),
            Shot(aspect: 0f), Shot(aspect: -1f), Shot(aspect: 0.04f), Shot(aspect: 21), Shot(aspect: float.NaN),
            Shot(near: -1f), Shot(near: 0), Shot(near: 10, far: 9), Shot(near: 1, far: 1), Shot(near: 1, far: -2),
            Shot(near: float.NaN), Shot(far: float.PositiveInfinity),
            Shot(q: default(Quaternion)), Shot(q: new Quaternion(0, 0, 0, 1.01f)), Shot(q: new Quaternion(float.NaN, 0, 0, 1)),
            Shot(at: new(1, double.PositiveInfinity, 2)), shot with { Pose = null! } })
        {
            Assert.Throws<ArgumentException>(() => invalid.PickRay(Hundred, Zero, Hundred));
            Assert.Throws<ArgumentException>(() => invalid.Project(Origin, Zero, Hundred));
        }
    }
}

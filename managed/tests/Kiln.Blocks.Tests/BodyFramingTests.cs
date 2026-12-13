// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.BlockTests;

public sealed class BodyFramingTests
{
    [Theory]
    [InlineData(-.46f, -.05f, -1.04f, .46f, 2.30f, 1.72f, 1.6f)] // War Horse
    [InlineData(-.45f, 0, -.25f, .45f, 2.05f, .60f, .6f)] // NPC spectator
    public void Free_orbit_uses_the_visual_centre_and_fits_both_rigs_at_instance_scale(
        float x0, float y0, float z0, float x1, float y1, float z1, float scale)
    {
        var bounds = new BodyVisualBounds(new Vector3(x0, y0, z0), new Vector3(x1, y1, z1));
        var target = new EntityId(27);
        var unscaled = BodyFraming.Orbit(target, bounds, 1, viewAngleDegrees: 60, padding: 1, minimumDistance: 0);
        var scaled = BodyFraming.Orbit(target, bounds, scale, viewAngleDegrees: 60, padding: 1, minimumDistance: 0);
        Assert.Equal(target, scaled.Follow);
        Assert.Equal(CameraRotationMode.FreeOrbit, scaled.RotationMode);
        Assert.Equal(CameraCollisionPolicy.None, scaled.Collision);
        Assert.Equal(0, scaled.OffsetWorldY);
        Assert.InRange(Vector3.Distance((bounds.Min + bounds.Max) * (.5f * scale), scaled.OffsetLocal), 0, 1e-6f);
        Assert.InRange(MathF.Abs(unscaled.Distance * scale - scaled.Distance), 0, 1e-6f);
        var radius = Vector3.Distance(bounds.Max, bounds.Min) * .5f * scale;
        Assert.InRange(MathF.Abs(radius / MathF.Sin(MathF.PI / 6) - scaled.Distance), 0, 1e-6f);
    }

    [Fact]
    public void Framing_controls_can_be_overridden_and_invalid_geometry_cannot_make_a_profile()
    {
        var bounds = new BodyVisualBounds(Vector3.Zero, Vector3.One);
        var target = new EntityId(27);
        var tall = BodyFraming.Orbit(target, bounds, 2, viewAngleDegrees: 45, padding: 1.3f, minimumDistance: 17);
        Assert.Equal(17, tall.Distance);
        Assert.Equal(new Vector3(1), tall.OffsetLocal);
        Assert.Throws<ArgumentException>(() => BodyFraming.Orbit(target, bounds with { Min = new Vector3(2) }, 1));
        Assert.Throws<ArgumentException>(() => BodyFraming.Orbit(target, bounds with { Max = Vector3.Zero }, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BodyFraming.Orbit(target, bounds, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => BodyFraming.Orbit(target, bounds with { Max = new Vector3(float.MaxValue) }, 2));
    }

    [Fact]
    public void Game_body_can_declare_visual_bounds_independent_of_navigation_and_collision()
    {
        var body = BlockJson.Parse<BodyBlock>("""{"like":"fisher","visualBounds":{"min":[-1,0,-0.25],"max":[1,2,0.25]}}""");
        var mod = new ModBlocks("visual-bounds-test", 1) { ManifestClients = "mod" };
        var npc = new NpcBlock { Name = "Guide", Body = body, Roster = new RosterBlock() };
        var (handle, _, _) = Compiler.Lower(mod, "guide", npc);
        Assert.Equal(body.VisualBounds, Assert.IsType<NpcHandle>(handle).VisualBounds);
        var reversed = body with { VisualBounds = new BodyVisualBounds(Vector3.One, Vector3.Zero) };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "guide", npc with { Body = reversed }));
        Assert.Equal("body.visualBounds", error.Field);
    }

    [Fact]
    public void Npc_handle_names_the_npc_as_players_read_it()
    {
        var mod = new ModBlocks("npc-display-name-test", 1) { ManifestClients = "mod" };
        var npc = new NpcBlock { Name = "Tobin the Wanderer", Body = new BodyBlock { Like = "fisher" }, Roster = new RosterBlock() };
        var (handle, _, _) = Compiler.Lower(mod, "tobin", npc);
        Assert.Equal("Tobin the Wanderer", Assert.IsType<NpcHandle>(handle).DisplayName);
    }
}

// SPDX-License-Identifier: MIT
// kiln.ZoneLine's table (0.2.0-dev.33.23): the level facing, where a line's stretches are, the rays under them with a fake ground, the
// shared budget, giving up, the hit test on the stretches' heights, and a line's lifetime. The program side: Kiln.Blocks.Tests' ZoneLineAcrossTests.
using System.Numerics;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class ZoneLineTableTests
{
    private static readonly VoxelRayResult Miss = new(true, null, null);
    private static VoxelRayResult Hit(WorldPosition p, double distance) => new(true, null, new VoxelRayHit(p, distance, 1, 1));

    // the first surface below `from` on a ground of height g(x, z), as Queries.GroundBelow answers (a start inside it: a hit at 0)
    private static Func<WorldPosition, double, VoxelRayResult> Ground(Func<double, double, double?> g, List<(WorldPosition, double)>? rays = null) => (at, down) =>
    {
        rays?.Add((at, down));
        if (g(at.X, at.Z) is not { } y) return Miss;
        if (y >= at.Y) return Hit(at, 0);
        return at.Y - y <= down ? Hit(at with { Y = y }, at.Y - y) : Miss;
    };

    // the first surface below `from` in a column of solid spans (bottom, top) at x: a start inside one is a hit at 0, as the game's ray
    // answers a start in an occupied cell (a roof, a ceiling or an overhang over the ground, a floor with a room under it)
    private static Func<WorldPosition, double, VoxelRayResult> Column(Func<double, (double Bottom, double Top)[]> spans,
        List<(WorldPosition, double)>? rays = null) => (at, down) =>
    {
        rays?.Add((at, down));
        var solid = spans(at.X);
        if (solid.Any(s => at.Y >= s.Bottom && at.Y <= s.Top)) return Hit(at, 0);
        var tops = solid.Where(s => s.Top < at.Y && at.Y - s.Top <= down).Select(s => s.Top).ToList();
        return tops.Count == 0 ? Miss : Hit(at with { Y = tops.Max() }, at.Y - tops.Max());
    };

    private static ZoneLineTable.Shape Across(int count = 6, float length = 12, float reach = 4) => new(length, 1, reach, count, true);

    private static void Near(Vector3 want, Vector3 got, float within = 1e-4f) => Assert.True(Vector3.Distance(want, got) < within, $"{want} != {got}");

    [Fact]
    public void Level_keeps_the_heading_and_drops_pitch_and_roll()
    {
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.1f);
        // a pitch, a pitch the other way, and a roll then a pitch (the roll turns about the facing, so the heading stays)
        foreach (var tilt in new[] { Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.7f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.6f),
                     Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f) })
        {
            var level = ZoneLineTable.Level(yaw * tilt);
            Near(Vector3.Transform(Vector3.UnitZ, yaw), Vector3.Transform(Vector3.UnitZ, level));
            Near(Vector3.UnitY, Vector3.Transform(Vector3.UnitY, level));
        }
        // straight down: the heading is where its top points; straight up: where its bottom does
        var down = yaw * Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        Near(Vector3.Transform(Vector3.UnitZ, yaw), Vector3.Transform(Vector3.UnitZ, ZoneLineTable.Level(down)));
        var up = yaw * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2);
        Near(Vector3.Transform(Vector3.UnitZ, yaw), Vector3.Transform(Vector3.UnitZ, ZoneLineTable.Level(up)));
        // nothing (an unset rotation), or not a number: no turn
        Assert.Equal(Quaternion.Identity, ZoneLineTable.Level(default));
        Assert.Equal(Quaternion.Identity, ZoneLineTable.Level(new Quaternion(float.NaN, 0, 0, 1)));
    }

    [Fact]
    public void The_native_reads_and_levels_a_world_transform_in_place_keeping_position_and_scale()
    {
        var t = new byte[56];
        Assert.True(AimCache.WriteTransform(t, new WorldPosition(1234.5, -20.25, 77.75), 0.8f));
        // tilt it, and scale it
        var tilted = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.8f) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.5f);
        BitConverter.GetBytes(tilted.X).CopyTo(t, 24);
        BitConverter.GetBytes(tilted.Y).CopyTo(t, 28);
        BitConverter.GetBytes(tilted.Z).CopyTo(t, 32);
        BitConverter.GetBytes(tilted.W).CopyTo(t, 36);
        BitConverter.GetBytes(2f).CopyTo(t, 40);
        var before = t.ToArray();
        Assert.True(ZoneLineRuntime.LevelInPlace(t));
        Assert.Equal(before[..24], t[..24]);
        Assert.Equal(before[40..], t[40..]);
        Assert.True(ZoneLineRuntime.ReadTransform(t, out var at, out var turn));
        Assert.Equal(new WorldPosition(1234.5, -20.25, 77.75), at);
        Near(Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.8f)), Vector3.Transform(Vector3.UnitZ, turn));
        Assert.False(ZoneLineRuntime.LevelInPlace(new byte[12]));
        Assert.False(ZoneLineRuntime.ReadTransform(new byte[12], out _, out _));
    }

    [Fact]
    public void A_line_runs_along_its_heading_from_its_place_or_across_it_centred_there_and_level()
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.6f);
        var (start, way) = ZoneLineTable.Lay(new WorldPosition(10, 3, 5), turn, Across(length: 8) with { Across = false });
        Assert.Equal(new WorldPosition(10, 3, 5), start);
        Near(Vector3.UnitX, way);
        (start, way) = ZoneLineTable.Lay(new WorldPosition(10, 3, 5), turn, Across(length: 8));
        Near(-Vector3.UnitZ, way);
        Assert.Equal(10, start.X, 4);
        Assert.Equal(3, start.Y, 4);
        Assert.Equal(9, start.Z, 4);
    }

    [Fact]
    public void Each_stretch_finds_the_ground_under_it_once_climbing_a_metre_at_a_time_where_the_ground_rises()
    {
        var table = new ZoneLineTable();
        var rays = new List<(WorldPosition From, double Down)>();
        Assert.True(table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 5, 0));
        Assert.False(table.Ready(1, 100, 0));
        Assert.Equal(12, table.Cast(16, Ground((x, _) => 0.5 * x, rays), 0));
        Assert.True(table.Ready(1, 100, 0));
        // from 0.25 m over the line, at most the reach (and those 0.25 m) down; where that start is inside the hill (0.5, 1.5 and 2.5 m up),
        // a metre higher each time, down to where the last one started, until one starts in the air
        Assert.Equal([-5.0, -3, -1, 1, 3, 5], rays.Take(6).Select(r => r.From.X));
        Assert.All(rays.Take(6), r => Assert.Equal((0.25, 4.25), (r.From.Y, r.Down)));
        Assert.Equal([(1.0, 1.25), (3, 1.25), (5, 1.25), (3, 2.25), (5, 2.25), (5, 3.25)], rays.Skip(6).Select(r => (r.From.X, r.From.Y)));
        Assert.All(rays.Skip(6), r => Assert.Equal(1.0, r.Down, 9));
        for (var i = 0; i < 6; i++)
        {
            Assert.True(table.Offset(1, 100, i, out var up));
            Assert.Equal(0.5f * (2 * i - 5), up.Y, 4);
            Assert.Equal(0f, up.X);
        }
        // nothing more to cast: a stationary line costs nothing after it is put
        Assert.Equal(0, table.Cast(16, Ground((x, _) => 0.5 * x, rays), 0));
        Assert.False(table.Offset(1, 100, 6, out _));
    }

    [Fact]
    public void No_ground_within_reach_or_ground_higher_than_it_leaves_the_stretch_at_the_lines_height()
    {
        var table = new ZoneLineTable();
        table.Ask(1, 100, new WorldPosition(0, 10, 0), Quaternion.Identity, Across(count: 4, length: 8, reach: 2), 5, 0);
        // x -3: 3 m down (past the reach); x -1: nothing (a cliff's edge, deep water); x 1: 1.5 m up; x 3: 2.5 m up (above the reach)
        double? g(double x, double z) => x switch { < -2 => 7, < 0 => null, < 2 => 11.5, _ => 12.5 };
        table.Cast(16, Ground(g), 0);
        Assert.True(table.Ready(1, 100, 0));
        var ups = Enumerable.Range(0, 4).Select(i => { table.Offset(1, 100, i, out var up); return up.Y; }).ToArray();
        Assert.Equal([0f, 0f, 1.5f, 0f], ups);
    }

    [Fact]
    public void Where_the_ground_rises_under_a_roof_or_a_ceiling_a_stretch_stands_on_that_ground()
    {
        var table = new ZoneLineTable();
        table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 3, length: 6), 5, 0);
        // x -2: a step 0.5 m up under a roof 3 to 3.5 m up (air above it); x 0: a step 1 m up under a ceiling 3.5 to 4.5 m up (the reach,
        // 4 m above the line, is inside it); x 2: ground 3.5 m up under nothing
        (double, double)[] spans(double x) => x switch
        {
            < -1 => [(-50, 0.5), (3, 3.5)],
            < 1 => [(-50, 1), (3.5, 4.5)],
            _ => [(-50, 3.5)],
        };
        var rays = new List<(WorldPosition From, double Down)>();
        table.Cast(16, Column(spans, rays), 0);
        Assert.True(table.Ready(1, 100, 0));
        var ups = Enumerable.Range(0, 3).Select(i => { table.Offset(1, 100, i, out var up); return up.Y; }).ToArray();
        Assert.Equal([0.5f, 1f, 3.5f], ups);
        // a ray from the reach above (4 m) would have found the roof at x -2 and started inside the ceiling at x 0
        Assert.DoesNotContain(rays, r => r.From.Y > 3.6 && r.From.X < 1);
        // at x 2: the first ray, and rungs from 1.25, 2.25, 3.25 and 4 m (the reach), the last starting in the air
        Assert.Equal([0.25, 1.25, 2.25, 3.25, 4], rays.Where(r => r.From.X > 1).Select(r => r.From.Y));
    }

    [Fact]
    public void A_long_reach_climbs_in_at_most_eight_rungs_and_ground_above_it_leaves_the_stretch_level()
    {
        var table = new ZoneLineTable();
        table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4, reach: 32), 5, 0);
        // x -1: ground 20 m up; x 1: 40 m up, past the reach
        var rays = new List<(WorldPosition From, double Down)>();
        table.Cast(16, Ground((x, _) => x < 0 ? 20 : 40, rays), 0);
        Assert.True(table.Ready(1, 100, 0));
        Assert.True(table.Offset(1, 100, 0, out var up));
        Assert.Equal(20f, up.Y);
        Assert.True(table.Offset(1, 100, 1, out up));
        Assert.Equal(0f, up.Y);
        Assert.Equal(1 + 5, rays.Count(r => r.From.X < 0));
        Assert.Equal(1 + 8, rays.Count(r => r.From.X > 0));
        Assert.All(rays.Where(r => r.From.Y > 1), r => Assert.Equal(31.75 / 8, r.Down, 9));
        Assert.Equal(32, rays.Max(r => r.From.Y), 9);
        // the shortest reach: one climbing ray, from the reach (0.5 m) down to where the first ray started
        table = new ZoneLineTable();
        rays.Clear();
        table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4, reach: 0.5f), 5, 0);
        table.Cast(16, Ground((x, _) => x < 0 ? 0.4 : 0.6, rays), 0);
        Assert.True(table.Offset(1, 100, 0, out up));
        Assert.Equal(0.4f, up.Y, 5);
        Assert.True(table.Offset(1, 100, 1, out up));
        Assert.Equal(0f, up.Y);
        Assert.Equal([(0.25, 0.75), (0.25, 0.75), (0.5, 0.25), (0.5, 0.25)], rays.Select(r => (r.From.Y, Math.Round(r.Down, 9))));
    }

    [Fact]
    public void Every_line_together_casts_at_most_the_budget_a_step_and_waits_for_the_next_when_the_shared_budget_is_gone()
    {
        var table = new ZoneLineTable();
        table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 16, length: 32), 5, 0);
        table.Ask(2, 101, new WorldPosition(50, 0, 0), Quaternion.Identity, Across(count: 4, length: 8), 5, 0);
        var flat = Ground((_, _) => -1);
        Assert.Equal(16, table.Cast(16, flat, 0));
        Assert.True(table.Ready(1, 100, 0));       // the older line first
        Assert.False(table.Ready(2, 101, 0));
        // the step's shared 64 are spent: nothing counted, nothing lost, again next step
        var spent = 0;
        Assert.Equal(1, table.Cast(16, (at, down) => ++spent > 1 ? new VoxelRayResult(false, "BudgetExceeded", null) : flat(at, down), 1));
        Assert.False(table.Ready(2, 101, 1));
        Assert.Equal(3, table.Cast(16, flat, 2));
        Assert.True(table.Ready(2, 101, 2));
    }

    [Fact]
    public void Unloaded_ground_is_asked_again_each_step_until_the_line_gives_up_and_stays_level()
    {
        var table = new ZoneLineTable();
        table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4), 5, 0);
        var unloaded = new VoxelRayResult(false, "NotLoaded", null);
        Assert.Equal(2, table.Cast(16, (_, _) => unloaded, 0));
        Assert.Equal(0, table.Cast(16, (_, _) => unloaded, 0));    // not again in the same step
        Assert.Equal(2, table.Cast(16, (_, _) => unloaded, 40));
        Assert.False(table.Ready(1, 100, 40));
        Assert.True(table.Ready(1, 100, ZoneLineTable.GiveUpMs));
        Assert.True(table.Offset(1, 100, 0, out var up));
        Assert.Equal(Vector3.Zero, up);
        Assert.Equal(0, table.Cast(16, (_, _) => unloaded, ZoneLineTable.GiveUpMs + 40));
        // a refusal that will not change (the capability off, a ray it cannot cast) ends the stretch at once
        table.Ask(2, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4), 5, 0);
        table.Cast(16, (_, _) => throw new KilnUnavailableException("queries.ground"), 0);
        Assert.True(table.Ready(2, 100, 0));
    }

    [Fact]
    public void One_is_on_the_line_within_half_its_width_of_the_stretch_under_them_or_one_next_to_it()
    {
        double[] heights = [0, 1, 2, 3];
        var shape = new ZoneLineTable.Shape(8, 1, 4, 4, true);
        var start = new WorldPosition(-4, 0, 0);
        bool On(float x, float y, float z) => ZoneLineTable.On(start, Vector3.UnitX, shape, heights, new Vector3(x, y, z));
        Assert.True(On(-3, 0, 0));
        Assert.True(On(-3, 0.9f, 0));
        Assert.False(On(-3, 1.1f, 0));
        Assert.True(On(3, 3, 0.9f));
        Assert.False(On(3, 3, 1.1f));
        Assert.False(On(3, 0, 0));          // the line's own height, under the ground of its high end
        // at a step between stretches, either side's height
        Assert.True(On(0.1f, 1, 0));
        Assert.True(On(-0.1f, 2, 0));
        // the ends are rounded, half its width past them
        Assert.True(On(4.5f, 3, 0));
        Assert.False(On(5.1f, 3, 0));
        Assert.True(On(-4.5f, 0, 0));
        Assert.False(On(-5.1f, 0, 0));
        Assert.False(On(float.NaN, 0, 0));
    }

    [Fact]
    public void A_line_is_its_programs_alone_ends_with_its_zone_and_too_many_are_refused()
    {
        var table = new ZoneLineTable();
        Assert.True(table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 2, 0));
        table.Cast(16, Ground((_, _) => 0.5), 0);
        Assert.True(table.Hit(1, 100, new Vector3(2, 0.5f, 0)));
        // another program's entity under the same instance id (a reused id) knows nothing of it
        Assert.False(table.Hit(1, 101, new Vector3(2, 0.5f, 0)));
        Assert.False(table.Offset(1, 101, 0, out _));
        Assert.True(table.Ready(1, 101, 0));
        table.End(1, 101);
        Assert.Equal(1, table.Count);
        table.End(1, 100);
        Assert.Equal(0, table.Count);
        // a program that ended without saying so: gone once its zone's seconds and the keep have passed
        table.Ask(2, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 2, 0);
        table.Sweep(2000 + ZoneLineTable.KeepMs - 1);
        Assert.Equal(1, table.Count);
        table.Sweep(2000 + ZoneLineTable.KeepMs);
        Assert.Equal(0, table.Count);
        // bad numbers, and one line more than the table holds
        Assert.False(table.Ask(3, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 17), 2, 0));
        Assert.False(table.Ask(3, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(reach: 0f), 2, 0));
        Assert.False(table.Ask(3, 100, new WorldPosition(double.NaN, 0, 0), Quaternion.Identity, Across(), 2, 0));
        Assert.False(table.Ask(3, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 0, 0));
        for (uint i = 0; i < ZoneLineTable.MaxLines; i++) Assert.True(table.Ask(10 + i, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 2, 0));
        Assert.False(table.Ask(9, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 2, 0));
        Assert.True(table.Ask(10, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(), 2, 0));   // the same program again
        table.Clear();
        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void Reaches_below_half_metre_and_above_32_metres_work_safely()
    {
        var table = new ZoneLineTable();
        var rays = new List<(WorldPosition From, double Down)>();
        Assert.True(table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4, reach: 0.2f), 5, 0));
        // x < 0: ground 0.1 m below; x > 0: ground 0.3 m above (inside Above=0.25 m, so no climbing ray is cast)
        table.Cast(16, Ground((x, _) => x < 0 ? -0.1 : 0.3, rays), 0);
        Assert.True(table.Ready(1, 100, 0));
        Assert.All(rays, r => Assert.True(r.Down > 0, $"non-positive ray length {r.Down}"));
        Assert.True(table.Offset(1, 100, 0, out var low));
        Assert.Equal(-0.1f, low.Y, 4);
        Assert.True(table.Offset(1, 100, 1, out var high));
        Assert.Equal(0f, high.Y, 4);

        rays.Clear();
        Assert.True(table.Ask(2, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4, reach: 40f), 5, 0));
        table.Cast(32, Ground((x, _) => x < 0 ? 36 : 45, rays), 0);
        Assert.True(table.Ready(2, 100, 0));
        Assert.All(rays, r => Assert.True(r.Down > 0, $"non-positive ray length {r.Down}"));
        Assert.True(table.Offset(2, 100, 0, out var up));
        Assert.Equal(36f, up.Y, 4);
        Assert.True(table.Offset(2, 100, 1, out var over));
        Assert.Equal(0f, over.Y, 4);
    }

    [Theory]
    [InlineData(300f)]
    [InlineData(5000f)]
    public void A_reach_longer_than_the_games_ray_still_finds_the_ground(float reach)
    {
        var table = new ZoneLineTable();
        var ground = Ground((x, _) => x < 0 ? -200 : 150);
        Assert.True(table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4, reach: reach), 5, 0));
        // as Queries.GroundBelow: a ray over 256 m throws
        table.Cast(32, (at, down) => down <= 256 ? ground(at, down) : throw new ArgumentException($"{down} m"), 0);
        Assert.True(table.Ready(1, 100, 0));
        Assert.True(table.Offset(1, 100, 0, out var low));
        Assert.Equal(-200f, low.Y, 4);
        Assert.True(table.Offset(1, 100, 1, out var high));
        Assert.Equal(150f, high.Y, 4);
    }

    [Fact]
    public void A_line_asked_again_while_its_rays_are_cast_keeps_nothing_of_the_old_ones()
    {
        var table = new ZoneLineTable();
        table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4), 5, 0);
        var asked = false;
        table.Cast(1, (at, down) =>
        {
            // the program asks again from where the tick is casting (outside the table's lock)
            if (!asked) { asked = true; table.Ask(1, 100, new WorldPosition(0, 0, 0), Quaternion.Identity, Across(count: 2, length: 4), 5, 0); }
            return Hit(at with { Y = -1 }, at.Y + 1);
        }, 0);
        Assert.False(table.Ready(1, 100, 0));
        Assert.True(table.Offset(1, 100, 0, out var up));
        Assert.Equal(0f, up.Y);
    }
}

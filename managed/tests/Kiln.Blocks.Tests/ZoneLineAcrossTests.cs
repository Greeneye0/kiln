// SPDX-License-Identifier: MIT
// 0.2.0-dev.33.23 (sailia's More Spells feedback on Wall of Fire): a line zone across its facing, a level facing, and a line on the ground under each
// of its stretches. The programs run on DeliveryChannelZoneTests' machine: game natives stubbed, transforms turned as the game turns them, and
// kiln.ZoneLine answered by its real table, whose rays a fake ground answers between steps as the service tick casts them.
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class DeliveryChannelZoneTests
{
    private static Vm Line(ZoneBlock z, Vector3[] positions, Quaternion? turn = null, Func<float, float, float?>? ground = null, bool refuse = false,
        Vector3? floor = null)
    {
        var mod = new ModBlocks("zone-test", 1);
        var ctx = new BlockContext(mod, "ability zone") { Low = new Lowered(mod) };
        var (_, blob, _, _) = EffectEmitter.DeliveryProgram(ctx, "zone", z, "delivery", null, "onCast", false);
        var vm = new Vm(blob)
        {
            Positions = positions, OriginTurn = turn ?? Quaternion.Identity, Ground = ground ?? ((_, _) => null), RefuseGround = refuse, Floor = floor,
            Low = ctx.Low,
        };
        vm.Run(steps: 400, dt: 0.05);
        return vm;
    }

    private static string Listing(ZoneBlock z)
    {
        var mod = new ModBlocks("zone-test", 1);
        var ctx = new BlockContext(mod, "ability zone") { Low = new Lowered(mod) };
        return EffectEmitter.DeliveryProgram(ctx, "zone", z, "delivery", null, "onCast", false).Listing;
    }

    private static ZoneBlock Wall(bool across = true) => new()
    {
        Shape = AreaShape.Line, Length = 10, Width = 2, Across = across, Seconds = 1, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }],
    };

    // where the caster aims 90 degrees to their right (+X) and 30 degrees up
    private static readonly Quaternion RightAndUp =
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 6);

    private static void Near(Vector3 want, Vector3 got) => Assert.True(Vector3.Distance(want, got) < 1e-3f, $"{want} != {got}");

    // ---- (a) across ------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_across_line_is_centred_on_its_place_and_runs_from_side_to_side()
    {
        Vector3[] stand = [new(4, 0, 0), new(-4, 0, 0), new(0, 0, 0), new(0, 0, 4), new(6, 0, 0), new(-6, 0, 0), new(0, 0, -1.5f), new(5.2f, 0, 0), new(-5.2f, 0, 0)];
        var across = Line(Wall(), stand);
        Assert.Equal([1u, 2u, 3u, 8u, 9u], FirstTick(across));
        // its copies: one at the middle of each 2 m stretch, from one side to the other, none ahead
        Assert.Equal([-4f, -2f, 0f, 2f, 4f], across.Spawns.Select(s => s.At.X));
        Assert.All(across.Spawns, s => Assert.Equal(0f, s.At.Z));
        // along (the default, as before): from where it is put, ahead
        var along = Line(Wall(across: false), stand);
        Assert.Equal([3u, 4u], FirstTick(along));
        Assert.Equal([1f, 3f, 5f, 7f, 9f], along.Spawns.Select(s => s.At.Z));
        Assert.Empty(along.LineOps);
        Assert.Empty(across.LineOps);
    }

    [Fact]
    public void An_across_line_ahead_of_the_caster_is_a_wall_in_front_of_them_and_turns_with_their_heading()
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);   // facing +X
        var vm = Line(Wall() with { Ahead = 3 }, [new(3, 0, 4), new(3, 0, -4), new(7, 0, 0), new(0, 0, 4)], turn);
        Assert.Equal([1u, 2u], FirstTick(vm));
        Assert.All(vm.Spawns, s => Near(new Vector3(3, 0, s.At.Z), s.At));
        Assert.Equal([4f, 2f, 0f, -2f, -4f], vm.Spawns.Select(s => MathF.Round(s.At.Z, 3)));
    }

    // ---- (b) level -------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_level_line_ignores_where_the_caster_aims_up_or_down()
    {
        var wall = Wall(across: false) with { Ahead = 2 };
        Vector3[] stand = [new(6, 0, 0), new(10, 0, 0), new(6, 2.3f, 0)];
        var level = Line(wall with { Facing = ZoneFacing.Level }, stand, RightAndUp);
        // put 2 m ahead along the ground, on along it: the ones standing on the ground under it
        Near(new Vector3(2, 0, 0), level.Moves[0]);
        Assert.Equal([1u, 2u], FirstTick(level));
        Assert.Equal([3f, 5f, 7f, 9f, 11f], level.Spawns.Select(s => MathF.Round(s.At.X, 3)));
        Assert.All(level.Spawns, s => Assert.Equal(0f, MathF.Round(s.At.Y, 4)));
        // upright: its copies' up is the world's
        Assert.All(level.SpawnTurns, t => Near(Vector3.UnitY, Vector3.Transform(Vector3.UnitY, t)));
        Assert.All(level.SpawnTurns, t => Near(Vector3.UnitX, Vector3.Transform(Vector3.UnitZ, t)));
        // as before (facing aim): it rises with the aim, put 1 m up, its copies tilted, and misses the ones under its far end
        var aim = Line(wall, stand, RightAndUp);
        Assert.True(aim.Moves[0].Y > 0.9f);
        Assert.DoesNotContain(2u, FirstTick(aim));
        Assert.All(aim.Spawns.Zip(aim.Spawns.Skip(1)), p => Assert.True(p.Second.At.Y > p.First.At.Y + 0.5f));
        Assert.All(aim.SpawnTurns, t => Assert.True(Vector3.Transform(Vector3.UnitY, t).Y < 0.9f));
    }

    [Fact]
    public void A_level_across_line_ahead_stands_on_the_ground_however_high_the_caster_aims()
    {
        var wall = Wall() with { Ahead = 2 };
        Vector3[] stand = [new(2, 0, 4), new(2, 0, -4), new(2, 0, 0)];
        var level = Line(wall with { Facing = ZoneFacing.Level }, stand, RightAndUp);
        Assert.Equal([1u, 2u, 3u], FirstTick(level));
        Assert.All(level.Spawns, s => Near(new Vector3(2, 0, s.At.Z), s.At));
        var aim = Line(wall, stand, RightAndUp);
        Assert.Empty(aim.Hits);
    }

    [Fact]
    public void A_level_zone_of_any_shape_faces_its_heading_alone()
    {
        var ring = new ZoneBlock { Shape = AreaShape.Ring, Radius = 4, Inner = 2, Ahead = 5, Seconds = 1, Facing = ZoneFacing.Level, Vfx = new VfxRef(Pillar),
            Effects = [new EffectBlock { Heal = 1 }] };
        var vm = Line(ring, [new(5, 0, 3)], RightAndUp);
        Near(new Vector3(5, 0, 0), vm.Moves[0]);
        Assert.Equal([1u], FirstTick(vm));
        // the copies around it lie flat on the ground
        Assert.All(vm.Spawns, s => Assert.Equal(0f, MathF.Round(s.At.Y, 4)));
        // and one that goes with the caster is levelled at each hit
        var aura = Line(new ZoneBlock { Radius = 3, Seconds = 1, FollowsCaster = true, Facing = ZoneFacing.Level, Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Contains(ZoneLineRuntime.OpLevel, aura.LineOps);
    }

    // ---- (c) the ground under each stretch -------------------------------------------------------------------------------

    // a slope rising 1 m in 2 to +X
    private static float? Slope(float x, float z) => 0.5f * x;

    [Fact]
    public void A_line_that_follows_the_ground_puts_each_copy_and_each_stretch_on_the_ground_under_it()
    {
        var wall = new ZoneBlock
        {
            Shape = AreaShape.Line, Length = 12, Width = 2, VfxSpacing = 2, Across = true, FollowsGround = true, Seconds = 1, Vfx = new VfxRef(Pillar),
            Effects = [new EffectBlock { Heal = 1 }],
        };
        // both ends on the slope; one at the line's own height inside the hill at its high end; one 2 m above the slope
        Vector3[] stand = [new(5.5f, 2.75f, 0), new(-5.5f, -2.75f, 0), new(5.5f, 0, 0), new(3, 3.5f, 0), new(0, 0, 0)];
        var vm = Line(wall, stand, ground: Slope);
        Assert.Equal([1u, 2u, 5u], FirstTick(vm));
        Assert.Equal([-5f, -3f, -1f, 1f, 3f, 5f], vm.Spawns.Select(s => MathF.Round(s.At.X, 3)));
        Assert.All(vm.Spawns, s => Assert.Equal(0.5f * s.At.X, s.At.Y, 3));
        // one ray under each stretch; where it started inside the hill, rays a metre higher each, down to where the last started, until
        // one starts in the air (0.5, 1.5 and 2.5 m up: one, two and three more), all in the line's first step
        Assert.Equal(6 + 1 + 2 + 3, vm.Rays.Count);
        Assert.All(vm.Rays.Take(6), r => Assert.Equal(0.25, r.From.Y, 6));
        Assert.Equal([1.25, 1.25, 1.25, 2.25, 2.25, 3.25], vm.Rays.Skip(6).Select(r => Math.Round(r.From.Y, 6)));
        Assert.All(vm.Rays.Skip(6), r => Assert.Equal(1.0, r.Down, 6));
        // the place is levelled, then the ground asked for under it, before any copy is put
        Assert.Equal([ZoneLineRuntime.OpLevel, ZoneLineRuntime.OpGround], vm.LineOps.Take(2));
        Assert.Equal(ZoneLineRuntime.OpEnd, vm.LineOps[^1]);
        Assert.Equal(6, vm.LineOps.Count(op => op == ZoneLineRuntime.OpCopy));
        // it waited a step for its ground, then started; and the ground was asked for once, not at each hit
        Assert.Equal(1, vm.Spawns[0].Step);
        Assert.Equal(1, vm.LineOps.Count(op => op == ZoneLineRuntime.OpGround));
        // without it the same line is level: its high end misses who stands on the slope and hits who is inside the hill
        var flat = Line(wall with { FollowsGround = false }, stand, ground: Slope);
        Assert.Equal([3u, 5u], FirstTick(flat));
        Assert.Empty(flat.Rays);
    }

    [Fact]
    public void A_wall_at_the_aim_on_the_floor_follows_the_slope_from_the_floor()
    {
        // More Spells' Wall of Fire as asked: at the aim, on the floor, across the facing, on the ground
        Vector3 floor = new(10, 2, 5);
        var wall = new ZoneBlock
        {
            At = PlaceAt.Aim, GroundAim = true, AimRange = 40, Shape = AreaShape.Line, Length = 15, Width = 2, VfxSpacing = 2, Across = true,
            FollowsGround = true, Seconds = 2, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }],
        };
        float? Ground(float x, float z) => 2 + 0.4f * (x - 10);
        var vm = Line(wall, [new(17, 4.8f, 5), new(3, -0.8f, 5)], ground: Ground, floor: floor);
        Assert.Equal(8, vm.Spawns.Count);
        Assert.All(vm.Spawns, s => Assert.Equal(Ground(s.At.X, s.At.Z)!.Value, s.At.Y, 3));
        Assert.All(vm.Spawns, s => Assert.Equal(5f, s.At.Z, 3));
        Assert.Equal([1u, 2u], FirstTick(vm));
    }

    [Fact]
    public void A_stretch_with_no_ground_within_reach_stays_at_the_lines_height()
    {
        var wall = new ZoneBlock
        {
            Shape = AreaShape.Line, Length = 12, Width = 2, VfxSpacing = 2, Across = true, FollowsGround = true, MaxGroundOffset = 3, Seconds = 1,
            Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }],
        };
        // past x 2 a cliff's edge (nothing below); before x -2 the ground 5 m down (past the 3 m reach); between, a step 0.5 m up
        float? Edge(float x, float z) => x > 2 ? null : x < -2 ? -5 : 0.5f;
        var vm = Line(wall, [new(5, 0, 0), new(-5, 0, 0), new(0, 0.5f, 0)], ground: Edge);
        Assert.Equal([0f, 0f, 0.5f, 0.5f, 0f, 0f], vm.Spawns.Select(s => MathF.Round(s.At.Y, 3)));
        Assert.Equal([1u, 2u, 3u], FirstTick(vm));
    }

    [Fact]
    public void A_line_whose_ground_is_refused_is_a_level_line()
    {
        var wall = new ZoneBlock
        {
            Shape = AreaShape.Line, Length = 10, Width = 2, Across = true, FollowsGround = true, Seconds = 1, Vfx = new VfxRef(Pillar),
            Effects = [new EffectBlock { Heal = 1 }],
        };
        var vm = Line(wall, [new(4, 0, 0), new(4, 2, 0), new(0, 0, 4)], ground: Slope, refuse: true);
        Assert.Equal([1u], FirstTick(vm));
        Assert.All(vm.Spawns, s => Assert.Equal(0f, s.At.Y));
        Assert.Equal(0, vm.Spawns[0].Step);
        Assert.Empty(vm.Rays);
        // its hits are the program's own level test; its copies ask the native for a line it doesn't have and get no offset
        Assert.DoesNotContain(ZoneLineRuntime.OpHit, vm.LineOps);
        Assert.False(vm.Lines.Waiting);
    }

    // ---- what stays as it was, and what a block may not say ----------------------------------------------------------------

    [Fact]
    public void A_zone_that_says_none_of_it_compiles_to_the_program_it_did_before()
    {
        foreach (var z in new[]
                 {
                     Wall(across: false), Wall(across: false) with { Ahead = 2, At = PlaceAt.Aim }, Wall(across: false) with { Moves = new ZoneMotion() },
                     new ZoneBlock { Radius = 3, Seconds = 1, FollowsCaster = true, Effects = [new EffectBlock { Heal = 1 }] },
                 })
        {
            var listing = Listing(z);
            Assert.DoesNotContain("kiln.ZoneLine", listing);
            Assert.DoesNotContain("unitX", listing);
            Assert.DoesNotContain("zoneLevelOrigin", listing);
        }
    }

    [Theory]
    [InlineData("""{ "type": "zone", "radius": 3, "across": true, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.across")]
    [InlineData("""{ "type": "zone", "shape": "ring", "radius": 3, "inner": 1, "followsGround": true, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.followsGround")]
    [InlineData("""{ "type": "zone", "shape": "line", "length": 6, "followsGround": true, "moves": {}, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.followsGround")]
    [InlineData("""{ "type": "zone", "shape": "line", "length": 6, "followsGround": true, "followsCaster": true, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.followsGround")]
    [InlineData("""{ "type": "zone", "shape": "line", "length": 6, "maxGroundOffset": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.maxGroundOffset")]
    [InlineData("""{ "type": "zone", "shape": "line", "length": 6, "followsGround": true, "maxGroundOffset": 0, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.maxGroundOffset")]
    [InlineData("""{ "type": "zone", "shape": "line", "length": 6, "followsGround": true, "maxGroundOffset": -1, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.maxGroundOffset")]
    public void A_zone_says_what_is_wrong_with_across_facing_or_ground(string delivery, string field)
    {
        var e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "Z", "cast": { "manaCost": 1 }, "delivery": {{delivery}} }"""));
        Assert.Equal(field, e.Field);
    }

    [Theory]
    [InlineData(0.2f)]
    [InlineData(40f)]
    public void MaxGroundOffset_outside_tested_range_warns_and_compiles(float reach)
    {
        var mod = new ModBlocks("zone-warn", 1) { ManifestClients = "kiln" };
        var spell = new SpellBlock
        {
            Name = "Wall",
            Cast = new CastBlock { ManaCost = 1 },
            Delivery = new ZoneBlock
            {
                Shape = AreaShape.Line, Length = 6, FollowsGround = true, MaxGroundOffset = reach, Seconds = 2,
                Effects = [new EffectBlock { Heal = 1 }],
            },
        };
        var (_, low, _) = Compiler.Lower(mod, "wall", spell);
        low.CommitAfter();
        Assert.Contains(mod.Warnings, w => w.Contains("delivery.maxGroundOffset"));
    }

    [Fact]
    public void Across_facing_and_ground_read_from_json_and_an_unknown_facing_is_refused()
    {
        var json = """
            { "name": "Wall", "cast": { "manaCost": 1 }, "delivery": { "type": "zone", "at": "aim", "groundAim": true, "shape": "line", "length": 15,
              "width": 2, "across": true, "facing": "level", "followsGround": true, "maxGroundOffset": 3, "seconds": 15,
              "vfx": "0b2a3c4d-1111-4222-8333-444455556666", "effects": [ { "damage": { "fire": 18 } } ] } }
            """;
        var spell = BlockJson.Parse<SpellBlock>(json);
        var zone = Assert.IsType<ZoneBlock>(spell.Delivery);
        Assert.Equal((true, ZoneFacing.Level, true, (float?)3), (zone.Across, zone.Facing, zone.FollowsGround, zone.MaxGroundOffset));
        Assert.NotNull(Spell(json));
        Assert.ThrowsAny<Exception>(() => BlockJson.Parse<SpellBlock>(json.Replace("\"level\"", "\"tilted\"")));
        // written back, a zone that says none of it says nothing new
        var plain = new ZoneBlock { Shape = AreaShape.Line, Length = 6, Seconds = 1, Effects = [new EffectBlock { Heal = 1 }] };
        var written = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize<IDeliveryBlock>(plain, BlockJson.SharedOptions))!.AsObject();
        Assert.False(written.ContainsKey("across") || written.ContainsKey("facing") || written.ContainsKey("followsGround") || written.ContainsKey("maxGroundOffset"));
    }
}

// SPDX-License-Identifier: MIT
// More Spells' delivery primitives (32.37): a held cast's beam (the game's channel), zones that move, follow or take a line or a ring, and summons
// on a side of their own. What a block lowers to is checked in its JSON; what a generated program does is checked by running its Impact
// instructions on a small machine whose game natives are stubs (positions, a collision stream, a clock). The game's own outcome is the lab's.
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class DeliveryChannelZoneTests
{
    private static JsonObject Spell(string json) => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "lance", BlockJson.Parse<SpellBlock>(json)).Low.Json;

    private const string Beam = """{ "type": "beam", "range": 25, "width": 1.5, "tickEvery": 0.25, "effects": [ { "damage": { "shroud": 12 } } ] }""";

    // ---- K2: a held cast ----------------------------------------------------------------------------------------

    [Fact]
    public void A_held_beam_is_the_games_channel_with_this_spells_beam_and_mana_per_second()
    {
        var low = Spell($$"""{ "name": "Lance", "cast": { "channel": { "manaPerSecond": 15 } }, "delivery": {{Beam}} }""");
        var item = low["items"]![0]!;
        Assert.Equal(Compiler.ChannelStarter, (string?)item["base"]);
        Assert.Equal("item:" + Compiler.ChannelStarter, (string?)item["refs"]!["equipment.visualEntity"]);
        var beam = low["templates"]!.AsArray().Single(t => ((string?)t!["name"])!.EndsWith(".delivery"))!;
        Assert.Equal(Compiler.ChannelBeamBase, (string?)beam["base"]);
        Assert.Equal(25, (float)beam["fields"]!["MoveColliderWithRay.maxLength"]!);
        Assert.Equal(0.75, (float)beam["fields"]!["ColliderResourceComponent.colliders[0].dataArray[0].shape.radius"]!, 3);
        // the game's own VFX, its length the beam's
        Assert.Equal(BitConverter.SingleToUInt32Bits(25), (uint)beam["fields"]!["VfxParametersTemplateComponent.parameters.data[4]"]!);
        Assert.Equal((string?)item["refs"]!["equipment.placedEntity"], (string?)beam["guid"]);
        var seq = low["sequences"]![0]!;
        Assert.Equal(CastAnimation.Channel.Sequence, (string?)seq["base"]);
        var rules = low["sequenceRules"]!;
        Assert.Equal((string?)beam["guid"], (string?)rules["events[SpawnEntityEvent#0].templateReference"]);
        // 15 a second, paid twice: 8 then 7, on the used-up and the eternal payment alike
        Assert.Equal([8, 8, 7, 7], Enumerable.Range(0, 4).Select(k => (int)rules[$"events[PayUsageCost#{k}].impactValues.0xaf236ece"]!));
        var itemRules = low["itemRules"]!;
        Assert.Equal(8, (int)itemRules["impactValues.ManaCost"]!);
        Assert.Equal(2.0, (double)itemRules["impactValues.0x579b2657"]!);
        Assert.Equal((string?)seq["name"], (string?)itemRules["sequences[0].sequence"]);
    }

    // The beam's sphere is the beam's width, not the game's 0.2 m: with the game's Jolt hash (263046471) physics could keep the game beam's shape.
    [Fact]
    public void A_held_beam_has_a_collider_hash_of_its_own_that_follows_its_width()
    {
        const string Hash = "ColliderResourceComponent.colliders[0].joltObjects[0].hash";
        double HashOf(string beam) => (double)Spell($$"""{ "name": "Lance", "cast": { "channel": { "manaPerSecond": 15 } }, "delivery": {{beam}} }""")["templates"]!.AsArray()
            .Single(t => ((string?)t!["name"])!.EndsWith(".delivery"))!["fields"]![Hash]!;
        var hash = HashOf(Beam);
        Assert.NotEqual(263046471d, hash);
        Assert.Equal(hash, HashOf(Beam));
        Assert.NotEqual(hash, HashOf(Beam.Replace("\"width\": 1.5", "\"width\": 3")));
        // the default width (1 m) too: it is not the game's 0.4 m either
        Assert.NotEqual(263046471d, HashOf("""{ "type": "beam", "effects": [ { "heal": 2 } ] }"""));
        // a tweak of its collider is another shape
        Assert.NotEqual(hash, HashOf(Beam.Replace("\"tickEvery\"", "\"tweak\": { \"ColliderResourceComponent.colliders[0].dataArray[0].offset.z\": 1 }, \"tickEvery\"")));
    }

    [Fact]
    public void A_held_beam_at_the_games_length_keeps_its_vfx_and_free_charges_turn_every_payment_off()
    {
        var low = Spell("""{ "name": "Lance", "cast": { "channel": { "manaPerSecond": 10 }, "charges": 0 }, "delivery": { "type": "beam", "effects": [ { "heal": 2 } ] } }""");
        var beam = low["templates"]!.AsArray().Single(t => ((string?)t!["name"])!.EndsWith(".delivery"))!;
        Assert.Null(beam["fields"]!["VfxParametersTemplateComponent.parameters.data[4]"]);
        var seq = low["sequences"]![0]!;
        for (var k = 0; k < Compiler.ChannelPayments; k++) Assert.False((bool)seq["fields"]![$"events[PayUsageCost#{k}].consume"]!);
    }

    [Fact]
    public void The_games_beam_vfx_given_as_the_beams_vfx_still_runs_to_its_range()
    {
        static JsonNode? Length(string vfx, int range)
        {
            var low = Spell($$"""{ "name": "Lance", "cast": { "channel": { "manaPerSecond": 10 } }, "delivery": { "type": "beam", "range": {{range}}, "vfx": {{vfx}}, "effects": [ { "heal": 2 } ] } }""");
            var beam = low["templates"]!.AsArray().Single(t => ((string?)t!["name"])!.EndsWith(".delivery"))!;
            return beam["fields"]!["VfxParametersTemplateComponent.parameters.data[4]"];
        }
        Assert.Equal(BitConverter.SingleToUInt32Bits(25), (uint)Length($"\"{Compiler.ChannelBeamVfx}\"", 25)!);
        Assert.Null(Length($"\"{Compiler.ChannelBeamVfx}\"", 20));
        // another VFX's fifth word is not a length
        Assert.Null(Length("\"0b2a3c4d-1111-4222-8333-444455556666\"", 25));
    }

    [Theory]
    [InlineData("""{ "name": "L", "cast": { "channel": { "manaPerSecond": 4 } }, "delivery": { "type": "cone", "effects": [ { "heal": 1 } ] } }""", "delivery")]
    [InlineData("""{ "name": "L", "cast": { "manaCost": 5, "channel": { "manaPerSecond": 4 } }, "delivery": { "type": "beam", "effects": [ { "heal": 1 } ] } }""", "cast.manaCost")]
    [InlineData("""{ "name": "L", "cast": { "channel": { "manaPerSecond": -2 } }, "delivery": { "type": "beam", "effects": [ { "heal": 1 } ] } }""", "cast.channel.manaPerSecond")]
    [InlineData("""{ "name": "L", "cast": { "channel": {}, "charges": 2 }, "delivery": { "type": "beam", "effects": [ { "heal": 1 } ] } }""", "cast.charges")]
    [InlineData("""{ "name": "L", "cast": { "channel": {}, "animation": "lob" }, "delivery": { "type": "beam", "effects": [ { "heal": 1 } ] } }""", "cast.animation")]
    [InlineData("""{ "name": "L", "cast": { "channel": {} }, "delivery": { "type": "beam", "seconds": 2, "effects": [ { "heal": 1 } ] } }""", "delivery.seconds")]
    [InlineData("""{ "name": "L", "cast": { "animation": "channel" }, "delivery": { "type": "beam", "effects": [ { "heal": 1 } ] } }""", "cast.animation")]
    public void A_held_cast_says_what_it_cannot_do(string json, string field)
    {
        var e = Assert.Throws<BlockError>(() => Spell(json));
        Assert.Equal(field, e.Field);
    }

    [Fact]
    public void Only_a_staff_spell_holds_a_cast()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a", new AbilityBlock
        {
            Name = "A", Cast = new CastBlock { Channel = new ChannelBlock() }, Delivery = new BeamBlock { Effects = [new EffectBlock { Heal = 1 }] },
        }));
        Assert.Equal("cast.channel", e.Field);
        // the channel's motion with another charge is still the channel's: an ability can't play it
        var motion = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a", new AbilityBlock
        {
            Name = "A", Cast = new CastBlock { Animation = CastAnimation.Channel with { ChargeSeconds = 0.5 } }, Delivery = new BeamBlock { Effects = [new EffectBlock { Heal = 1 }] },
        }));
        Assert.Equal("cast.animation", motion.Field);
    }

    [Fact]
    public void A_held_beam_hits_each_enemy_it_touches_once_a_tick_however_many_of_its_colliders()
    {
        var ctx = new BlockContext(new ModBlocks("channel-test", 1), "spell lance");
        var (_, blob, _, _) = EffectEmitter.ChannelBeamProgram(ctx, "lance", new BeamBlock { TickEvery = 0.25, Effects = [new EffectBlock { Heal = 1 }] }, "delivery", null, "onCast", false);
        // 5 twice (two colliders), 6, a friend (9), and something that is no combat target (7)
        var vm = new Vm(blob) { Collisions = [(5, true), (5, true), (6, true), (9, true), (7, false)], Friends = [9] };
        vm.Run(steps: 20, dt: 0.05);   // 1 s: hits at 0, 0.25, 0.5, 0.75 (and 1.0 on its edge)
        var ticks = vm.Hits.GroupBy(h => h.Step).ToList();
        Assert.InRange(ticks.Count, 4, 5);
        Assert.All(ticks, t => Assert.Equal([5u, 6u], t.Select(h => h.Who).Order()));
    }

    // ---- K8 / K9: zones -----------------------------------------------------------------------------------------

    private static Vm Zone(ZoneBlock z, Vector3[] positions, Vector3 caster = default, Vector3? aim = null, double carrierLife = double.PositiveInfinity,
        Vector3? floor = null, IReadOnlyList<EffectRef>? onCast = null)
    {
        var mod = new ModBlocks("zone-test", 1);
        var ctx = new BlockContext(mod, "ability zone") { Low = new Lowered(mod) };
        var (_, blob, _, _) = EffectEmitter.DeliveryProgram(ctx, "zone", z, "delivery", onCast, "onCast", false);
        var vm = new Vm(blob) { Positions = positions, CasterAt = caster, AimAt = aim, Floor = floor, CarrierLife = carrierLife, Low = ctx.Low };
        vm.Run(steps: 400, dt: 0.05);
        return vm;
    }

    // ---- a zone's VFX along its shape, for as long as it lasts (the More Spells author's Wall of Fire) ---------------------

    // a VFX Kiln's catalog doesn't know: no radius of its own
    private const string Pillar = "0b2a3c4d-1111-4222-8333-444455556666";

    private static ZoneBlock GroundZone() => new()
    {
        At = PlaceAt.Aim, GroundAim = true, AimRange = 40, Ahead = 7, Radius = 2, Seconds = 2.5,
        OnStart = [new EffectBlock { Heal = 9 }], Effects = [new EffectBlock { Heal = 1 }], Vfx = new VfxRef(Pillar),
    };

    private static EffectBlock DigAt(float range) => new()
    {
        At = PlaceAt.Aim, AimRange = range, Dig = new DigBlock { Radius = 2 }, OnFail = [],
    };

    [Fact]
    public void GroundAim_shares_one_floor_with_onCast_dig_carrier_burst_and_repeated_hits()
    {
        Vector3 floor = new(10, -4, 5), body = new(0, 2, 3);
        var vm = Zone(GroundZone(), [body, floor, new(0, 0, 7)], aim: body, floor: floor, onCast: [DigAt(40)]);
        Assert.Equal([40f], vm.GroundRanges);
        Assert.Empty(vm.AimRanges);
        Assert.Equal([floor], vm.SignalledPlaces);
        Assert.Equal([floor], vm.Moves);
        Assert.Equal(floor, Assert.Single(vm.Spawns).At);
        Assert.Equal(2.5, (double)Assert.Single(vm.Low!.Json["templates"]!.AsArray())!["fields"]!["LifeTime.lifeTime"]!);
        Assert.Equal([9, 1, 1, 1], vm.Heals.Select(h => h.Amount));
        Assert.All(vm.Hits, h => Assert.Equal(2u, h.Who));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroundAim_without_floor_skips_onCast_and_every_zone_operation(bool report)
    {
        Vector3 body = new(0, 1, 3);
        var vm = Zone(GroundZone() with { OnFail = report ? [] : null }, [body, new(0, 0, 7)], aim: body,
            onCast: [DigAt(40), new EffectBlock { Heal = 4 }]);
        Assert.Equal([40f], vm.GroundRanges);
        Assert.Empty(vm.AimRanges);
        Assert.Empty(vm.Moves);
        Assert.Empty(vm.Spawns);
        Assert.Empty(vm.Heals);
        Assert.Empty(vm.SignalledPlaces);
        Assert.Equal(report ? 2 : 0, vm.Signals); // by + fail
    }

    [Fact]
    public void GroundAim_refusal_signals_the_caster_and_the_zones_own_onFail_program()
    {
        var zone = GroundZone() with { OnFail = [new EffectBlock { Heal = 3 }] };
        var vm = Zone(zone, [], onCast: [DigAt(40)]);
        Assert.Equal([EffectActions.Kind.By, EffectActions.Kind.Fail], vm.EntitySignals.Select(s => s.Action.Kind));
        var fail = vm.EntitySignals[1].Action.FailProgram;
        Assert.NotEqual(Guid.Empty, fail);
        Assert.Equal(fail.ToString(), (string?)vm.Low!.Json["programs"]![0]!["guid"]);
        Assert.All(vm.EntitySignals, s => Assert.Equal(101u, s.Who));
        Assert.Empty(vm.SignalledPlaces);
        Assert.Empty(vm.Moves);
    }

    [Fact]
    public void GroundAim_shares_a_place_teleport_but_a_teleport_to_aim_still_asks_for_combat_aim()
    {
        Vector3 floor = new(8, -3, 1), body = new(0, 2, 3);
        var teleport = new EffectBlock { At = PlaceAt.Aim, AimRange = 40, Teleport = new TeleportBlock { To = TeleportTo.Place } };
        var vm = Zone(GroundZone(), [], aim: body, floor: floor,
            onCast: [teleport, teleport with { Teleport = new TeleportBlock { To = TeleportTo.Aim } }]);
        Assert.Equal([40f], vm.GroundRanges);
        Assert.Equal([40f], vm.AimRanges);
        Assert.Equal([floor, body], vm.SignalledPlaces);
        Assert.Equal([floor], vm.Moves);
    }

    [Fact]
    public void GroundAim_keeps_other_ranges_nested_effects_and_ordinary_zones_independent()
    {
        Vector3 floor = new(8, -3, 1), body = new(0, 2, 3);
        var vm = Zone(GroundZone(), [], aim: body, floor: floor,
            onCast: [DigAt(15), new EffectBlock { Then = [DigAt(40)] }]);
        Assert.Equal([15f, 40f], vm.AimRanges);
        Assert.Equal([body, body], vm.SignalledPlaces);
        Assert.Equal([floor], vm.Moves);
        var ordinary = GroundZone() with { GroundAim = false };
        vm = Zone(ordinary, [], aim: body, floor: floor, onCast: [DigAt(40)]);
        Assert.Equal([40f, 40f], vm.AimRanges);
        Assert.Empty(vm.GroundRanges);
        Assert.Equal([body], vm.Moves);
        Assert.Equal([new Vector3(0, 0, 7)], Zone(ordinary, []).Moves);
    }

    [Fact]
    public void GroundAim_looping_carriers_replay_at_the_fixed_floor()
    {
        Vector3 floor = new(2, 3, 4);
        var vm = Zone(GroundZone() with { Vfx = new VfxRef(Pillar) { Loop = true, Seconds = 1 } }, [], floor: floor, carrierLife: 1);
        Assert.Equal([floor, floor, floor], vm.Spawns.Select(s => s.At));
        Assert.Single(vm.GroundRanges);
        Assert.Equal(1d, (double)Assert.Single(vm.Low!.Json["templates"]!.AsArray())!["fields"]!["LifeTime.lifeTime"]!);
    }

    [Fact]
    public void A_line_zones_vfx_burns_all_along_it_and_lives_as_long_as_the_zone()
    {
        var vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 10, Width = 2, Seconds = 4, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal([1f, 3f, 5f, 7f, 9f], vm.Spawns.Select(x => x.At.Z));
        Assert.All(vm.Spawns, x => Assert.Equal((0, 0f), (x.Step, x.At.X)));
        // one carrier, the zone's time
        var carrier = Assert.Single(vm.Low!.Json["templates"]!.AsArray());
        Assert.Equal(4.0, (double)carrier!["fields"]!["LifeTime.lifeTime"]!);
        // a spacing of its own, and never more than 16
        vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 10, Width = 2, VfxSpacing = 5, Seconds = 1, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal([2.5f, 7.5f], vm.Spawns.Select(x => x.At.Z));
        vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 100, Width = 1, Seconds = 1, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal(EffectEmitter.MaxZoneVfx, vm.Spawns.Count);
    }

    [Fact]
    public void A_ring_zones_vfx_goes_around_it_unless_the_vfx_draws_at_a_radius()
    {
        var vm = Zone(new ZoneBlock { Shape = AreaShape.Ring, Radius = 6, Inner = 2, Seconds = 2, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal(7, vm.Spawns.Count);   // around its middle circle (4 m), its width (4 m) apart
        Assert.All(vm.Spawns, x => Assert.Equal(4f, x.At.Length(), 3));
        // a game VFX with a radius parameter: one, drawn at the ring's radius
        var radiusVfx = Vfx.GameLayouts.First(l => l.Find("radius") is { Type: VfxParameterType.Float } && VfxData.Refusal(l) == null);
        vm = Zone(new ZoneBlock { Shape = AreaShape.Ring, Radius = 6, Inner = 2, Seconds = 2, Vfx = new VfxRef(radiusVfx.Vfx.ToString()), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal(Vector3.Zero, Assert.Single(vm.Spawns).At);
        // with a spacing, copies of that one too; a circle with a spacing has them on its edge
        vm = Zone(new ZoneBlock { Shape = AreaShape.Ring, Radius = 6, Inner = 2, VfxSpacing = 2, Seconds = 2, Vfx = new VfxRef(radiusVfx.Vfx.ToString()), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal(13, vm.Spawns.Count);
        vm = Zone(new ZoneBlock { Radius = 3, VfxSpacing = 3, Seconds = 2, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal(7, vm.Spawns.Count);
        Assert.All(vm.Spawns, x => Assert.Equal(3f, x.At.Length(), 3));
        // a circle: one in the middle, as before
        Assert.Single(Zone(new ZoneBlock { Radius = 3, Seconds = 2, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, []).Spawns);
    }

    [Fact]
    public void A_moving_line_shows_its_copies_where_it_is_at_each_hit()
    {
        var vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 4, Width = 2, Seconds = 2, TickEvery = 1, Moves = new ZoneMotion { Speed = 1 }, Vfx = new VfxRef(Pillar),
            Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.Equal([(0, 1f), (0, 3f), (20, 2f), (20, 4f)], vm.Spawns.Select(x => (x.Step, x.At.Z)));
    }

    [Fact]
    public void A_looping_zone_vfx_plays_again_when_it_ends_and_goes_with_the_zone()
    {
        // a 1 s VFX on a 3 s zone that hits every 0.4 s: played at 0, then at the first hit after each play has ended (1.2 and 2.4 s), two pillars
        // each, timed by the program (not by asking whether a carrier is still there); nothing is destroyed by id
        var vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 4, Width = 2, Seconds = 3, TickEvery = 0.4, Vfx = new VfxRef(Pillar) { Seconds = 1, Loop = true },
            Effects = [new EffectBlock { Heal = 1 }] }, [], carrierLife: 1);
        Assert.Equal([0, 0, 24, 24, 48, 48], vm.Spawns.Select(x => x.Step));
        Assert.Empty(vm.Destroyed);
        var carrier = Assert.Single(vm.Low!.Json["templates"]!.AsArray());
        Assert.Equal(1.0, (double)carrier!["fields"]!["LifeTime.lifeTime"]!);
        // without a loop: once, for the zone's time
        vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 4, Width = 2, Seconds = 3, TickEvery = 0.4, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }, [], carrierLife: 3);
        Assert.Equal(2, vm.Spawns.Count);
    }

    private static Vm Cone(ConeBlock c)
    {
        var mod = new ModBlocks("cone-test", 1);
        var ctx = new BlockContext(mod, "spell cold") { Low = new Lowered(mod) };
        var (_, blob, _, _) = EffectEmitter.DeliveryProgram(ctx, "cold", c, "delivery", null, "onCast", false);
        var vm = new Vm(blob) { Low = ctx.Low };
        vm.Run(steps: 4, dt: 0.05);
        return vm;
    }

    [Fact]
    public void A_cones_vfx_goes_out_along_its_aim_when_it_is_an_area_vfx_or_asked_to()
    {
        // a VFX Kiln knows nothing of (a breath, a spray): at the hand, as before
        Assert.Equal(Vector3.Zero, Assert.Single(Cone(new ConeBlock { Range = 10, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }).Spawns).At);
        // asked: that far along the aim (the More Spells author's cone of cold with a snowstorm)
        Assert.Equal(new Vector3(0, 0, 5), Assert.Single(Cone(new ConeBlock { Range = 10, VfxAhead = 5, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }).Spawns).At);
        // a game VFX with a radius: the cone's middle, drawn at its half-width there
        var radiusVfx = Vfx.GameLayouts.First(l => l.Find("radius") is { Type: VfxParameterType.Float } && VfxData.Refusal(l) == null);
        var vm = Cone(new ConeBlock { Range = 10, Angle = 60, Vfx = new VfxRef(radiusVfx.Vfx.ToString()), Effects = [new EffectBlock { Heal = 1 }] });
        Assert.Equal(new Vector3(0, 0, 5), Assert.Single(vm.Spawns).At);
        var carrier = vm.Low!.Json["templates"]!.AsArray().Single()!;
        var r = radiusVfx.Find("radius")!;
        Assert.Equal(BitConverter.SingleToUInt32Bits(5 * MathF.Tan(MathF.PI / 6)), (uint)carrier["fields"]![$"VfxParametersTemplateComponent.parameters.data[{r.Offset / 4}]"]!);
        Assert.Equal(0f, EffectEmitter.ConeVfxAhead(new ConeBlock { Range = 8, Angle = 360, Effects = [] }, fills: true));
        // a cone shorter than a metre: half its range at most, not an exception
        Assert.Equal(0.3f, EffectEmitter.ConeVfxRadius(new ConeBlock { Range = 0.6f, Angle = 60, Effects = [] }, 0.3f));
        Assert.Equal(0.5f, EffectEmitter.ConeVfxRadius(new ConeBlock { Range = 10, Angle = 10, Effects = [] }, 1));
        var e = Assert.Throws<BlockError>(() => Cone(new ConeBlock { Range = 10, VfxAhead = 12, Vfx = new VfxRef(Pillar), Effects = [new EffectBlock { Heal = 1 }] }));
        Assert.Equal("delivery.vfxAhead", e.Field);
    }

    [Fact]
    public void Only_a_zone_loops_its_vfx()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "lit", new StatusBlock { Name = "Lit", Seconds = 4, Vfx = new VfxRef(Pillar) { Loop = true } }));
        Assert.Equal("vfx.loop", e.Field);
        e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "L", "cast": { "manaCost": 1 }, "delivery": { "type": "cone", "vfx": { "name": "{{Pillar}}", "loop": true }, "effects": [ { "heal": 1 } ] } }"""));
        Assert.Equal("delivery.vfx.loop", e.Field);
        e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "L", "cast": { "manaCost": 1 }, "delivery": { "type": "zone", "shape": "line", "length": 6, "vfxSpacing": 0, "seconds": 2, "vfx": "{{Pillar}}", "effects": [ { "heal": 1 } ] } }"""));
        Assert.Equal("delivery.vfxSpacing", e.Field);
        // a game VFX's own length is only known in the players' games: a loop of one says how long a play is
        e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "L", "cast": { "manaCost": 1 }, "delivery": { "type": "zone", "radius": 3, "seconds": 2, "vfx": { "name": "{{Pillar}}", "loop": true }, "effects": [ { "heal": 1 } ] } }"""));
        Assert.Equal("delivery.vfx.seconds", e.Field);
    }

    private static IEnumerable<uint> FirstTick(Vm vm) => vm.Hits.Where(h => h.Step == vm.Hits[0].Step).Select(h => h.Who).Order();

    [Fact]
    public void A_line_zone_hits_only_what_stands_on_its_line()
    {
        var vm = Zone(new ZoneBlock { Shape = AreaShape.Line, Length = 10, Width = 2, Seconds = 1, Effects = [new EffectBlock { Heal = 1 }] },
            [new(0, 0, 5), new(3, 0, 5), new(0, 0, -3), new(0, 0, 12), new(0.5f, 0, 9)]);
        Assert.Equal([1u, 5u], FirstTick(vm));
    }

    [Fact]
    public void A_ring_zone_leaves_its_inside_out()
    {
        var vm = Zone(new ZoneBlock { Shape = AreaShape.Ring, Radius = 6, Inner = 3, Seconds = 1, Effects = [new EffectBlock { Heal = 1 }] },
            [new(0, 0, 2), new(0, 0, 4), new(5, 0, 0), new(0, 0, 7)]);
        Assert.Equal([2u, 3u], FirstTick(vm));
    }

    [Fact]
    public void A_zone_that_moves_forward_steps_along_its_facing_at_each_hit()
    {
        var vm = Zone(new ZoneBlock { Radius = 2, Seconds = 3, TickEvery = 1, Moves = new ZoneMotion { Speed = 2 }, Effects = [new EffectBlock { Heal = 1 }] },
            [new(0, 0, 4.5f)]);
        // put at its place first, then a step after each hit
        Assert.Equal([0f, 2f, 4f], vm.Moves.Take(3).Select(p => p.Z));
        // the enemy at 4.5 is reached once the zone has come within 2 m of it
        Assert.Contains(vm.Hits, h => h.Who == 1);
        Assert.DoesNotContain(vm.Hits, h => h.Who == 1 && h.Step < 20);
    }

    [Fact]
    public void A_zone_after_the_nearest_enemy_goes_to_it_and_stops_there()
    {
        var vm = Zone(new ZoneBlock { Radius = 1, Seconds = 4, TickEvery = 1, Moves = new ZoneMotion { Speed = 2, Toward = ZoneToward.NearestEnemy }, Effects = [new EffectBlock { Heal = 1 }] },
            [new(0, 0, 9), new(3, 0, 0)]);
        Assert.Equal([Vector3.Zero, new Vector3(2, 0, 0), new Vector3(3, 0, 0), new Vector3(3, 0, 0)], vm.Moves);
    }

    [Fact]
    public void A_zone_toward_the_aim_steps_to_the_casters_aim_point_and_stays_without_one()
    {
        var aimed = Zone(new ZoneBlock { Radius = 1, Seconds = 3, TickEvery = 1, Moves = new ZoneMotion { Speed = 2, Toward = ZoneToward.Aim }, Effects = [new EffectBlock { Heal = 1 }] },
            [], aim: new Vector3(0, 0, -3));
        Assert.Equal([Vector3.Zero, new Vector3(0, 0, -2), new Vector3(0, 0, -3)], aimed.Moves);
        var none = Zone(new ZoneBlock { Radius = 1, Seconds = 3, TickEvery = 1, Moves = new ZoneMotion { Speed = 2, Toward = ZoneToward.Aim }, Effects = [new EffectBlock { Heal = 1 }] }, []);
        Assert.All(none.Moves, p => Assert.Equal(Vector3.Zero, p));
    }

    [Fact]
    public void A_zone_that_follows_the_caster_is_where_the_caster_is_at_each_hit()
    {
        var vm = Zone(new ZoneBlock { Radius = 3, Seconds = 1, FollowsCaster = true, Effects = [new EffectBlock { Heal = 1 }] },
            [new(10, 0, 1), new(0, 0, 1)], caster: new Vector3(10, 0, 0));
        Assert.Equal(new Vector3(10, 0, 0), vm.Moves[0]);
        Assert.Equal([1u], FirstTick(vm));
    }

    [Theory]
    [InlineData("""{ "type": "zone", "groundAim": true, "radius": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.groundAim")]
    [InlineData("""{ "type": "zone", "groundAim": true, "at": "aim", "moves": {}, "radius": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.groundAim")]
    [InlineData("""{ "type": "zone", "groundAim": true, "at": "aim", "followsCaster": true, "radius": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.groundAim")]
    [InlineData("""{ "type": "zone", "groundAim": true, "at": "aim", "aimRange": 201, "radius": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.aimRange")]
    [InlineData("""{ "type": "zone", "shape": "line", "radius": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.length")]
    [InlineData("""{ "type": "zone", "shape": "line", "length": 6, "radius": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.radius")]
    [InlineData("""{ "type": "zone", "shape": "ring", "radius": 3, "inner": 3, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.inner")]
    [InlineData("""{ "type": "zone", "radius": 3, "inner": 1, "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.inner")]
    [InlineData("""{ "type": "zone", "seconds": 2, "effects": [ { "heal": 1 } ] }""", "delivery.radius")]
    [InlineData("""{ "type": "zone", "radius": 3, "seconds": 2, "followsCaster": true, "moves": {}, "effects": [ { "heal": 1 } ] }""", "delivery.moves")]
    [InlineData("""{ "type": "zone", "radius": 3, "seconds": 2, "moves": { "speed": 0 }, "effects": [ { "heal": 1 } ] }""", "delivery.moves.speed")]
    [InlineData("""{ "type": "zone", "radius": 3, "seconds": 2, "followsCaster": true, "at": "aim", "effects": [ { "heal": 1 } ] }""", "delivery.at")]
    [InlineData("""{ "type": "zone", "shape": "ring", "seconds": 2, "inner": 1, "effects": [ { "heal": 1 } ] }""", "delivery.radius")]
    [InlineData("""{ "type": "zone", "radius": 3, "seconds": 2, "moves": { "toward": "aim", "aimRange": 500 }, "effects": [ { "heal": 1 } ] }""", "delivery.moves.aimRange")]
    public void A_zone_says_what_is_wrong_with_its_shape_or_motion(string delivery, string field)
    {
        var e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "Z", "cast": { "manaCost": 1 }, "delivery": {{delivery}} }"""));
        Assert.Equal(field, e.Field);
    }

    [Fact]
    public void A_zone_with_a_radius_compiles_as_before_and_an_unknown_shape_or_a_NaN_is_refused()
    {
        // a circle written as before 32.37 (radius only): the same query, at the same radius
        var (_, _, _, listing) = EffectEmitter.DeliveryProgram(new BlockContext(new ModBlocks("zone-test", 1), "spell z"), "z",
            new ZoneBlock { Radius = 4, Seconds = 2, Effects = [new EffectBlock { Heal = 1 }] }, "delivery", null, "onCast", false);
        Assert.Contains("forEachEntityWithFactionInRange", listing);
        Assert.DoesNotContain("zonePlace", listing);
        Assert.Equal("delivery.shape", Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a", new AbilityBlock
        {
            Name = "A", Delivery = new ZoneBlock { Shape = (AreaShape)7, Radius = 3, Seconds = 2, Effects = [new EffectBlock { Heal = 1 }] },
        })).Field);
        // a moving zone's errors name where it is: here a wand attack's
        Assert.Equal("primary.delivery.moves.aimRange", Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "w", new WandBlock
        {
            Name = "W", Stats = new WeaponStats { Level = 5, Rarity = Rarity.Uncommon },
            Primary = new WandAttack { Cast = new CastBlock { ManaCost = 6 }, Delivery = new ZoneBlock { Radius = 3, Seconds = 2, Moves = new ZoneMotion { Toward = ZoneToward.Aim, AimRange = 500 }, Effects = [new EffectBlock { Heal = 1 }] } },
        })).Field);
        Assert.Equal("delivery.length", Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a", new AbilityBlock
        {
            Name = "A", Delivery = new ZoneBlock { Shape = AreaShape.Line, Length = float.NaN, Seconds = 2, Effects = [new EffectBlock { Heal = 1 }] },
        })).Field);
    }

    // ---- K13: a summon's side -----------------------------------------------------------------------------------

    [Fact]
    public void A_summon_on_a_side_is_spawned_of_that_faction_and_not_the_casters()
    {
        var ctx = new BlockContext(new ModBlocks("summon-test", 1), "ability ally");
        var (_, blob, _, listing) = EffectEmitter.DeliveryProgram(ctx, "ally", new SummonBlock { Template = "5f3b5b6a-0000-4000-8000-000000000001", Side = Faction.PlayerAlly }, "delivery", null, "onCast", false);
        Assert.Contains("spawnEntity(summoned0, no, no, yes, no, summon, summonAt0, _, _, _, _, _, summonSide)", listing);
        var vm = new Vm(blob);
        vm.Run(steps: 2, dt: 0.05);
        Assert.Equal([(byte)11], vm.SpawnFactions);
        var (_, _, _, plain) = EffectEmitter.DeliveryProgram(ctx, "plain", new SummonBlock { Template = "5f3b5b6a-0000-4000-8000-000000000001" }, "delivery", null, "onCast", false);
        Assert.Contains("spawnEntity(summoned0, no, no, yes, yes, summon, summonAt0, _, _, _, _, _, _)", plain);
    }

    [Fact]
    public void A_summon_side_is_one_of_the_games_factions()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a", new AbilityBlock
        {
            Name = "A", Delivery = new SummonBlock { Template = "5f3b5b6a-0000-4000-8000-000000000001", Side = Faction.None },
        }));
        Assert.Equal("delivery.side", e.Field);
        Assert.Equal(Faction.PlayerAlly, System.Text.Json.JsonSerializer.Deserialize<SummonBlock>("""{ "template": "x", "side": "playerAlly" }""", BlockJson.SharedOptions)!.Side);
    }

    // ---- chain targets, zone bursts, a summon's own look (the More Spells author's asks) ------------------------------

    private static Vm Chain(ChainBlock c, Vector3[] positions, uint[] friends)
    {
        var ctx = new BlockContext(new ModBlocks("chain-test", 1), "spell mend");
        var (_, blob, _, _) = EffectEmitter.DeliveryProgram(ctx, "mend", c, "delivery", null, "onCast", false);
        var vm = new Vm(blob) { Positions = positions, Friends = friends };
        vm.Run(steps: 4, dt: 0.05);
        return vm;
    }

    private static ChainBlock Mend(DeliveryTargets targets, int jumps = 0) => new() { Range = 10, Jumps = jumps, Targets = targets, Effects = [new EffectBlock { Heal = 4 }] };

    [Fact]
    public void Ally_or_self_heals_the_ally_in_front_or_else_the_caster()
    {
        Assert.Equal([1u], Chain(Mend(DeliveryTargets.AllyOrSelf), [new(0, 0, 5)], [1]).Hits.Select(h => h.Who));
        Assert.Equal([101u], Chain(Mend(DeliveryTargets.AllyOrSelf), [new(0, 0, 5)], []).Hits.Select(h => h.Who));
        // and jumps on from whoever was first, to allies only
        Assert.Equal([101u, 2u], Chain(Mend(DeliveryTargets.AllyOrSelf, jumps: 1), [new(0, 0, -5), new(2, 0, 0)], [2]).Hits.Select(h => h.Who));
    }

    [Fact]
    public void Self_ally_and_any_reach_whom_they_say()
    {
        Assert.Equal([101u], Chain(Mend(DeliveryTargets.Self), [new(0, 0, 5)], [1]).Hits.Select(h => h.Who));
        Assert.Equal([2u], Chain(Mend(DeliveryTargets.Ally), [new(0, 0, 3), new(0, 0, 6)], [2]).Hits.Select(h => h.Who));
        Assert.Equal([1u], Chain(Mend(DeliveryTargets.Any), [new(0, 0, 3), new(0, 0, 6)], [2]).Hits.Select(h => h.Who));
        Assert.Equal([1u], Chain(Mend(DeliveryTargets.Enemy), [new(0, 0, 3), new(0, 0, 6)], [2]).Hits.Select(h => h.Who));
        var e = Assert.Throws<BlockError>(() => Spell("""{ "name": "M", "cast": { "manaCost": 1 }, "delivery": { "type": "chain", "targets": "ally", "affects": "friends", "effects": [ { "heal": 1 } ] } }"""));
        Assert.Equal("delivery.affects", e.Field);
    }

    [Fact]
    public void A_zones_onStart_is_its_first_hits_burst_and_its_effects_go_on()
    {
        var vm = Zone(new ZoneBlock { Radius = 3, Seconds = 2.5, TickEvery = 1, OnStart = [new EffectBlock { Heal = 9 }], Effects = [new EffectBlock { Heal = 1 }] }, [new(0, 0, 1)]);
        Assert.Equal([(0, 9), (0, 1), (20, 1), (40, 1)], vm.Heals.Select(h => (h.Step, h.Amount)));
    }

    [Fact]
    public void A_styled_summon_spawns_its_own_copy_of_the_template()
    {
        var low = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "imp", BlockJson.Parse<AbilityBlock>("""
            { "name": "Imp", "delivery": { "type": "summon", "template": "Enemy_Vukah_Melee", "side": "playerAlly",
              "style": { "scale": 0.6, "tweak": { "ModelResource.model": "11111111-2222-4333-8444-555555555555" } } } }
            """)).Low.Json;
        var copy = low["templates"]!.AsArray().Single(t => ((string?)t!["name"])!.EndsWith(".summon"))!;
        Assert.Equal("Enemy_Vukah_Melee", (string?)copy["base"]);
        Assert.Equal(0.6, (double)copy["fields"]!["ScaleComponent.uniformScale"]!);
        // a template without a ScaleComponent (the game's player totems) is given one, so the scale has somewhere to go
        Assert.Contains("ScaleComponent", copy["addComponents"]!.AsArray().Select(c => (string?)c));
        Assert.Equal("11111111-2222-4333-8444-555555555555", (string?)low["templateTweak"]!["ModelResource.model"]);
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "imp", new AbilityBlock
        {
            Name = "Imp", Delivery = new SummonBlock { Template = "Enemy_Vukah_Melee", Style = new SummonStyle { Scale = 0 } },
        }));
        Assert.Equal("delivery.style.scale", e.Field);
    }

    [Fact]
    public void A_styled_summon_without_a_scale_adds_no_ScaleComponent()
    {
        var low = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "imp", BlockJson.Parse<AbilityBlock>("""
            { "name": "Imp", "delivery": { "type": "summon", "template": "Enemy_Vukah_Melee",
              "style": { "tweak": { "ModelResource.model": "11111111-2222-4333-8444-555555555555" } } } }
            """)).Low.Json;
        var copy = low["templates"]!.AsArray().Single(t => ((string?)t!["name"])!.EndsWith(".summon"))!;
        Assert.Null(copy["addComponents"]);
        Assert.Null(copy["fields"]!["ScaleComponent.uniformScale"]);
    }

    // ---- a summon's caster and cap (0.2.0-dev.32.37: kiln.Summon, Kiln.Abilities Summons) -------------------------------

    private const string Imp = "5f3b5b6a-0000-4000-8000-000000000001";

    private static (string Listing, Vm Vm) Summoned(SummonBlock s, string block = "ability imps", bool room = true, int steps = 3)
    {
        var ctx = new BlockContext(new ModBlocks("summon-test", 1), block);
        var (_, blob, _, listing) = EffectEmitter.DeliveryProgram(ctx, "imps", s, "delivery", null, "onCast", false);
        var vm = new Vm(blob) { Room = room };
        vm.Run(steps, dt: 1);
        return (listing, vm);
    }

    [Fact]
    public void A_summon_is_handed_to_Kiln_with_its_caster_by_default_and_its_lifetime_is_Kiln_s()
    {
        var (listing, vm) = Summoned(new SummonBlock { Template = Imp, Count = 2, Seconds = 5 });
        var key = RunNatives.Fnv("summon-test:imps");
        Assert.Contains("kiln.Summon(summonOpTrack, caster, summoned0, summonRule1)", listing);
        Assert.Contains("kiln.Summon(summonOpTrack, caster, summoned1, summonRule1)", listing);
        Assert.DoesNotContain("summonOpRoom", listing);  // no cap: nothing to ask first
        Assert.DoesNotContain("destroyEntity", listing); // the lifetime is the table's: the delivery ends at once
        Assert.Equal([(SummonRuntime.OpTrack, 101L, 200L, key), (SummonRuntime.OpTrack, 101L, 201L, key)], vm.SummonCalls);
        Assert.Empty(vm.Destroyed);
        var rule = SummonRuntime.Table.RuleOf(key)!;
        Assert.Equal(("summon-test:imps", 2, null, SummonDespawn.Caster, 5.0, "summon-test"), (rule.Group, rule.Count, rule.Max, rule.DespawnWith, rule.Lifetime, rule.Mod));
    }

    [Fact]
    public void A_summon_that_never_goes_with_its_caster_and_has_no_cap_compiles_as_before()
    {
        var (listing, vm) = Summoned(new SummonBlock { Template = Imp, Count = 2, Seconds = 1, DespawnWith = SummonDespawn.Never });
        Assert.DoesNotContain("kiln.Summon", listing);
        Assert.Empty(vm.SummonCalls);
        Assert.Equal(2, vm.Destroyed.Count);  // the delivery's own wait, then destroyEntity on each
    }

    [Fact]
    public void A_cap_that_refuses_asks_first_and_a_refused_cast_spawns_nothing()
    {
        var block = new SummonBlock { Template = Imp, Count = 1, Max = 2, OnMax = SummonOverflow.Refuse };
        var lines = Summoned(block).Listing.Split('\n', StringSplitOptions.TrimEntries);
        var room = Array.FindIndex(lines, l => l.StartsWith("kiln.Summon(summonOpRoom, caster, _, summonRule1)", StringComparison.Ordinal));
        var spawn = Array.FindIndex(lines, l => l.StartsWith("spawnEntity(", StringComparison.Ordinal));
        Assert.True(room >= 0 && spawn > room, string.Join("\n", lines));

        var (_, refused) = Summoned(block, room: false);
        Assert.Empty(refused.SpawnFactions);                                   // no spawnEntity ran
        Assert.Equal([SummonRuntime.OpRoom], refused.SummonCalls.Select(c => c.Op));

        var (_, allowed) = Summoned(block, room: true);
        Assert.Single(allowed.SpawnFactions);
        Assert.Equal([SummonRuntime.OpRoom, SummonRuntime.OpTrack], allowed.SummonCalls.Select(c => c.Op));
        var rule = SummonRuntime.Table.RuleOf(RunNatives.Fnv("summon-test:imps"))!;
        Assert.Equal((2, SummonOverflow.Refuse), (rule.Max!.Value, rule.OnMax));
    }

    [Fact]
    public void A_refusing_cap_at_the_aim_is_asked_after_the_aim_whose_onFail_ends_the_program()
    {
        // review: asked before the aim, a failed aim's halt left the room reserved (SummonTable.ReservationMs) and a quick recast refused
        var block = new SummonBlock { Template = Imp, Max = 1, OnMax = SummonOverflow.Refuse, At = PlaceAt.Aim, OnFail = [] };
        var ctx = new BlockContext(new ModBlocks("summon-test", 1), "ability aimed");
        var lines = EffectEmitter.DeliveryProgram(ctx, "aimed", block, "delivery", null, "onCast", false).Listing
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var aim = Array.FindIndex(lines, l => l.StartsWith("kiln.AimPoint(", StringComparison.Ordinal));
        var room = Array.FindIndex(lines, l => l.StartsWith("kiln.Summon(summonOpRoom,", StringComparison.Ordinal));
        var spawn = Array.FindIndex(lines, l => l.StartsWith("spawnEntity(", StringComparison.Ordinal));
        Assert.True(aim >= 0 && room > aim && spawn > room, string.Join("\n", lines));
    }

    [Fact]
    public void A_cap_that_replaces_the_oldest_always_summons_and_a_summon_elsewhere_than_the_delivery_has_a_group_of_its_own()
    {
        var (listing, vm) = Summoned(new SummonBlock { Template = Imp, Max = 2 }, room: false);
        Assert.DoesNotContain("summonOpRoom", listing);  // nothing to ask: the table makes the room once the new one is handed over
        Assert.Single(vm.SpawnFactions);
        Assert.Equal([SummonRuntime.OpTrack], vm.SummonCalls.Select(c => c.Op));
        var ctx = new BlockContext(new ModBlocks("summon-test", 1), "ability imps");
        EffectEmitter.DeliveryProgram(ctx, "imps", new SummonBlock { Template = Imp, Max = 3 }, "delivery.onImpact[0]", null, "onCast", false);
        Assert.Equal(3, SummonRuntime.Table.RuleOf(RunNatives.Fnv("summon-test:imps/delivery.onImpact[0]"))!.Max);
    }

    [Fact]
    public void An_allied_summon_gives_no_experience_or_loot_by_default_and_is_tracked_for_it()
    {
        var (listing, _) = Summoned(new SummonBlock { Template = Imp, Side = Faction.PlayerAlly, DespawnWith = SummonDespawn.Never }, "ability allies");
        Assert.Contains("kiln.Summon(summonOpTrack, caster, summoned0, summonRule1)", listing);  // tracked though never linked: for its loot
        Assert.True(SummonRuntime.Table.RuleOf(RunNatives.Fnv("summon-test:allies"))!.NoLoot);
        Assert.Equal((Action<EntityId, SummonRule>)SummonLoot.Apply, SummonRuntime.Table.OnTracked);  // Kiln.Blocks' hook: XP 0, loot off
        // an enemy's summon keeps the game's loot; an author can turn it on or off either way
        var (plain, _) = Summoned(new SummonBlock { Template = Imp, DespawnWith = SummonDespawn.Never }, "ability foes");
        Assert.DoesNotContain("kiln.Summon", plain);
        Summoned(new SummonBlock { Template = Imp, Side = Faction.PlayerAlly, NoLoot = false }, "ability farmable");
        Assert.False(SummonRuntime.Table.RuleOf(RunNatives.Fnv("summon-test:farmable"))!.NoLoot);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<SummonBlock>("""{ "template": "x", "noLoot": true }""", BlockJson.SharedOptions)!.NoLoot);
    }

    [Fact]
    public void A_NoLoot_summon_s_body_loses_its_drops_and_another_body_keeps_them()
    {
        // review lab: with random loot off, an allied Vukah's body still gave its drop-table item; its EntityDropsEvent is canceled
        var table = new SummonTable(new NoWorld());
        Assert.False(SummonLoot.Takes(new EntityId(7001), table));
        SummonLoot.Died(new EntityId(7001));
        Assert.True(SummonLoot.Takes(new EntityId(7001), table));
        Assert.False(SummonLoot.Takes(new EntityId(7001), table));  // once: the id may be another entity's later
        using var phase = new ServerPhaseScope();
        SummonLoot.Died(new EntityId(7002));
        Lifecycle.Phase = ServerPhase.Booting;
        Assert.False(SummonLoot.Takes(new EntityId(7002), table));
        Summoned(new SummonBlock { Template = Imp, Side = Faction.PlayerAlly }, "ability bodies");
        Assert.Equal((Action<EntityId>)SummonLoot.Died, SummonRuntime.Table.OnNoLootDied);  // the table hands dead NoLoot summons over
    }

    private sealed class NoWorld : ISummonWorld
    {
        public long NowMs => 0;
        public bool Exists(EntityId entity) => false;
        public bool Dead(EntityId entity) => false;
        public (Guid Template, long? SpawnTime)? Stamp(EntityId entity) => null;
        public bool Destroy(EntityId entity) => false;
    }

    [Fact]
    public void A_summon_s_lifecycle_options_read_from_json_and_a_cap_below_count_is_an_error()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<SummonBlock>(
            """{ "template": "x", "despawnWith": "never", "max": 2, "onMax": "refuse" }""", BlockJson.SharedOptions)!;
        Assert.Equal((SummonDespawn.Never, 2, SummonOverflow.Refuse), (s.DespawnWith, s.Max!.Value, s.OnMax));
        var plain = System.Text.Json.JsonSerializer.Deserialize<SummonBlock>("""{ "template": "x" }""", BlockJson.SharedOptions)!;
        Assert.Equal((SummonDespawn.Caster, (int?)null, SummonOverflow.ReplaceOldest), (plain.DespawnWith, plain.Max, plain.OnMax));
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "imps", new AbilityBlock
        {
            Name = "Imps", Delivery = new SummonBlock { Template = "Enemy_Vukah_Melee", Count = 3, Max = 2 },
        }));
        Assert.Equal("delivery.max", e.Field);
        var bad = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "imps", new AbilityBlock
        {
            Name = "Imps", Delivery = new SummonBlock { Template = "Enemy_Vukah_Melee", DespawnWith = (SummonDespawn)7 },
        }));
        Assert.Equal("delivery.despawnWith", bad.Field);
    }

    // ---- the machine ------------------------------------------------------------------------------------------------

    // The emitted instructions run as the game's VM would, step by step on a clock; the game natives are stubs. Entities: 1..n stand at
    // Positions[i - 1], 100 is the program's own (at the origin, facing +Z, turned by OriginTurn), 101 the caster (at CasterAt). A Transform is
    // its position (three floats at +0) and its rotation (a quaternion at +0x18, as the game's; all zero: none); applyOffset turns the local
    // offset by it as the game does (a Hamilton quaternion, docs/re/abilities.md).
    private sealed class Vm
    {
        private readonly uint[] _code;
        private readonly byte[][] _values;
        private readonly Stack<long> _stack = new();
        private readonly Dictionary<uint, int> _argc;
        private int _pc;
        private long _now;
        private int _step;
        private bool _done;
        public Vector3[] Positions = [];
        public Vector3 CasterAt;
        public Vector3? AimAt, Floor;
        public int Signals;
        public readonly List<(uint Who, EffectActions.Spec Action)> EntitySignals = [];
        public readonly List<Vector3> SignalledPlaces = [];
        public readonly List<float> GroundRanges = [], AimRanges = [];
        private static readonly uint ZoneGround = RunNatives.Fnv("kiln.ZoneGround");
        public (uint Who, bool Combat)[] Collisions = [];
        public uint[] Friends = [];
        /// <summary>Downed players (since 0.2.0-dev.33.23): no health, and the game's Dead state.</summary>
        public uint[] Downed = [];
        /// <summary>The revives the program signalled: who, and the health share the tag carries.</summary>
        public readonly List<(uint Who, float Share)> Revives = [];
        /// <summary>Each revive's reviver: the caster the program signalled before it in the same step (the revive space with no
        /// share, <see cref="SignalTags.Revive"/>); 0 when it signalled none.</summary>
        public readonly List<(uint Who, uint By)> RevivedBy = [];
        private (int Step, uint Who) _reviver = (-1, 0);
        public readonly List<(int Step, uint Who)> Hits = [];
        public readonly List<(int Step, uint Who, int Amount)> Heals = [];
        public readonly List<Vector3> Moves = [];
        public readonly List<byte> SpawnFactions = [];
        public readonly List<(int Step, uint Id, Vector3 At, bool WithSelf)> Spawns = [];
        public readonly List<uint> Destroyed = [];
        public double CarrierLife = double.PositiveInfinity;
        public Lowered? Low;
        private readonly Dictionary<uint, long> _ends = [];
        /// <summary>kiln.Summon's calls (op, caster, summon, rule), and its answer to op 0.</summary>
        public readonly List<(uint Op, long Caster, long Summon, uint Rule)> SummonCalls = [];
        public bool Room = true;
        /// <summary>Since 0.2.0-dev.33.23: the program's own rotation (where the caster aims, up or down too).</summary>
        public Quaternion OriginTurn = Quaternion.Identity;
        /// <summary>The rotation of each spawn and each SetTransform, in order.</summary>
        public readonly List<Quaternion> SpawnTurns = [], MoveTurns = [];
        /// <summary>kiln.ZoneLine: the real table, the ground under a point (null: none within reach), the ops called, the rays cast. Its
        /// tick casts between steps, as the service tick does.</summary>
        public ZoneLineTable Lines = new();
        public Func<float, float, float?> Ground = (_, _) => null;
        public bool RefuseGround;
        public readonly List<uint> LineOps = [];
        public readonly List<(WorldPosition From, double Down)> Rays = [];
        public const uint Impact = 77;

        public Vm(byte[] blob)
        {
            uint Word(int at) => BitConverter.ToUInt32(blob, at);
            var start = 0x18 + (int)Word(0x18);
            _code = Enumerable.Range(0, (int)Word(0x1c)).Select(i => Word(start + 4 * i)).ToArray();
            var layout = 0x28 + (int)Word(0x28);
            var data = 0x30 + (int)Word(0x30);
            _values = Enumerable.Range(0, (int)Word(0x2c)).Select(i =>
            {
                var entry = layout + 24 * i;
                return blob.AsSpan(data + BitConverter.ToUInt16(blob, entry + 14), BitConverter.ToUInt16(blob, entry + 12)).ToArray();
            }).ToArray();
            var natives = (Dictionary<string, (uint Hash, int Argc)>)typeof(ProgramBuilder)
                .GetField("Natives", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            _argc = natives.Values.ToDictionary(n => n.Hash, n => n.Argc);
            _argc[ZoneGround] = 4;
            _argc[EffectEmitter.AimPointNative] = 4;   // kiln.AimPoint(entity, range, out transform, out position)
            _argc[EffectEmitter.SummonNative] = 4;     // kiln.Summon(op, caster, summon, rule)
            _argc[EffectEmitter.ZoneLineNative] = 5;   // kiln.ZoneLine(op, n, place, v, seconds)
        }

        private Quaternion Turn(long h)
        {
            if (h == 0 || Value(h).Length != 56) return Quaternion.Identity;
            var b = Value(h);
            var q = new Quaternion(BitConverter.ToSingle(b, 24), BitConverter.ToSingle(b, 28), BitConverter.ToSingle(b, 32), BitConverter.ToSingle(b, 36));
            return q == default ? Quaternion.Identity : q;
        }

        private void PutTurn(long h, Quaternion q)
        {
            if (h == 0 || Value(h).Length != 56) return;
            BitConverter.GetBytes(q.X).CopyTo(Value(h), 24);
            BitConverter.GetBytes(q.Y).CopyTo(Value(h), 28);
            BitConverter.GetBytes(q.Z).CopyTo(Value(h), 32);
            BitConverter.GetBytes(q.W).CopyTo(Value(h), 36);
        }

        // the fake ground under a point, as Queries.GroundBelow answers: the first surface below `from`, at most `down` metres down; a start
        // inside the ground is a hit at distance 0
        private VoxelRayResult Below(WorldPosition at, double down)
        {
            Rays.Add((at, down));
            if (Ground((float)at.X, (float)at.Z) is not { } y) return new VoxelRayResult(true, null, null);
            if (y >= at.Y) return new VoxelRayResult(true, null, new VoxelRayHit(at, 0, 1, 1));
            return at.Y - y <= down ? new VoxelRayResult(true, null, new VoxelRayHit(at with { Y = y }, at.Y - y, 1, 1)) : new VoxelRayResult(true, null, null);
        }

        private long NowMs => _now / 1_000_000;

        private byte[] Value(long h) => _values[(int)(h & 0xffff)];
        private long Get(long h) => h == 0 ? 0 : Value(h).Length switch { 1 => Value(h)[0], 8 => BitConverter.ToInt64(Value(h)), _ => BitConverter.ToUInt32(Value(h)) };
        private void Put(long h, long v)
        {
            if (h == 0) return;
            var to = Value(h);
            if (to.Length == 1) to[0] = (byte)v;
            else if (to.Length == 8) BitConverter.GetBytes(v).CopyTo(to, 0);
            else BitConverter.GetBytes((uint)v).CopyTo(to, 0);
        }
        private float Float(long h) => BitConverter.ToSingle(Value(h));
        private void PutFloat(long h, float v) { if (h != 0) BitConverter.GetBytes(v).CopyTo(Value(h), 0); }
        private Vector3 Vec(long h) => h == 0 ? Vector3.Zero : new(BitConverter.ToSingle(Value(h), 0), BitConverter.ToSingle(Value(h), 4), BitConverter.ToSingle(Value(h), 8));
        private void PutVec(long h, Vector3 v)
        {
            if (h == 0) return;
            BitConverter.GetBytes(v.X).CopyTo(Value(h), 0);
            BitConverter.GetBytes(v.Y).CopyTo(Value(h), 4);
            BitConverter.GetBytes(v.Z).CopyTo(Value(h), 8);
        }
        private Vector3 Position(long e) => e == 101 ? CasterAt : e is >= 1 && e <= 99 && e <= Positions.Length ? Positions[e - 1] : Vector3.Zero;

        public void Run(int steps, double dt)
        {
            for (_step = 0; _step < steps && !_done; _step++)
            {
                _now = (long)Math.Round(_step * dt * 1e9);
                for (var guard = 0; ; guard++)
                {
                    if (guard > 100000) throw new InvalidOperationException("no yield in a step");
                    var op = _code[_pc++];
                    switch (op)
                    {
                        case 1: { var b = _stack.Pop(); var a = _stack.Pop(); _stack.Push(a + b); break; }
                        case 7: { var b = _stack.Pop(); var a = _stack.Pop(); _stack.Push(a <= b ? 1 : 0); break; }
                        case 8: _pc = (int)_code[_pc]; break;
                        case 9:
                        case 10:
                        {
                            var at = (int)_code[_pc++];
                            if ((_stack.Pop() != 0) == (op == 9)) _pc = at;
                            break;
                        }
                        case 11: _stack.Push(_code[_pc++]); break;
                        case 12: _stack.Push(0); break;
                        case 17: _stack.Push(_stack.Peek()); break;
                        case 19: _pc++; _stack.Push(Call(_code[_pc++])); break;
                        case 22: _stack.Push(Get(_code[_pc++])); break;
                        case 24: Put(_code[_pc++], _stack.Pop()); break;
                        case 25: _stack.Push(_now); break;
                        case 27: _stack.Pop(); break;
                        case 28: goto next;
                        case 29: break;
                        case 30: _done = true; return;
                        default: throw new InvalidOperationException($"unexpected opcode {op}");
                    }
                }
                next:
                // between steps, the service tick casts the rays lines asked for
                Lines.Cast(ZoneLineRuntime.RaysPerStep, Below, NowMs);
            }
        }

        private long Call(uint hash)
        {
            var a = Enumerable.Range(0, _argc[hash]).Select(_ => _stack.Pop()).ToArray();
            switch (hash)
            {
                case 0x01d09759: Put(a[0], 100); break; // getSelf
                case 0xbf5ad13b: Put(a[0], 101); break; // getRoot: the caster
                case 0xa18f5959: // getTransform
                    PutVec(a[0], Position(Get(a[2])));
                    PutVec(a[1], Position(Get(a[2])));
                    PutTurn(a[0], Get(a[2]) == 100 ? OriginTurn : Quaternion.Identity);
                    break;
                case 0x3e1c0b5d: PutVec(a[0], Position(Get(a[3]))); PutVec(a[1], Position(Get(a[3]))); break; // GetSlotTransform
                case 0x90cf9818: // applyOffset: the local offset turned by the transform's rotation
                {
                    var turn = Turn(a[1]);
                    PutVec(a[0], Vec(a[1]) + Vector3.Transform(Vec(a[2]), turn) + Vec(a[3]));
                    PutTurn(a[0], turn);
                    break;
                }
                case 0x866dfbeb: PutVec(a[3], Vec(a[5]) - Vec(a[4])); break; // fromTransform: the direction
                case 0xd367cdeb: PutVec(a[0], Vec(a[2]) - Vec(a[3])); break; // sub
                case 0x53f7fdba: PutVec(a[0], Vec(a[2]) + Vec(a[3])); break; // add
                case 0xd8e52c57: PutFloat(a[0], Vec(a[1]).Length()); break;
                case 0xa5ff238b: PutVec(a[0], Vec(a[1]) == Vector3.Zero ? Vector3.Zero : Vector3.Normalize(Vec(a[1])) * Float(a[2])); break;
                case 0xc19163a7: PutFloat(a[0], Float(a[2]) * Float(a[3])); break;
                case 0x69190348: return Float(a[1]) < Float(a[2]) ? 1 : 0; // less
                case 0x236b6555: Moves.Add(Vec(a[0])); MoveTurns.Add(Turn(a[0])); break; // SetTransform
                case 0x19143416: // forEachEntityWithFactionInRange: the next one within range of the origin
                {
                    var origin = Vec(a[4]);
                    var range = Float(a[5]);
                    for (var j = (int)Get(a[2]); j < Positions.Length; j++)
                        if (Vector3.Distance(Positions[j], origin) <= range)
                        {
                            Put(a[0], j + 1);
                            Put(a[2], j + 1);
                            return 1;
                        }
                    return 0;
                }
                case 0x45dbf538: case 0xf52a5619: break; // onEvent, filterSameRoot
                case 0xd0a532b0: // forEachCollisionInStream: root, isCombatTarget; the index moves on
                {
                    var i = (int)Get(a[9]);
                    if (i >= Collisions.Length) return 0;
                    Put(a[1], Collisions[i].Who);
                    Put(a[7], Collisions[i].Combat ? 1 : 0);
                    Put(a[9], i + 1);
                    return 1;
                }
                case 0x79b5a97b: return Friends.Contains((uint)Get(a[1])) ? 0 : 1; // isEnemy
                case 0x530b5054: return Get(a[0]) == Get(a[1]) ? 1 : 0; // isSameEntity
                case 0xa385dcb9: Put(a[0], Downed.Contains((uint)Get(a[2])) ? 0 : 1); break; // every candidate has health; a downed one none
                case 0x44396293: return Get(a[0]) == 7 && Downed.Contains((uint)Get(a[1])) ? 1 : 0; // isInState(Dead, who)
                case 0x044e4187: // changeAttributeValue: the heal
                    Hits.Add((_step, (uint)Get(a[3])));
                    Heals.Add((_step, (uint)Get(a[3]), (int)Get(a[5])));
                    break;
                case 0xac31b17d: return Friends.Contains((uint)Get(a[1])) ? 1 : 0; // isFriend
                case 0x61b11b03: // spawnEntity: a new entity, which a carrier's LifeTime ends
                {
                    var id = 200u + (uint)Spawns.Count;
                    Put(a[0], id);
                    Spawns.Add((_step, id, Vec(a[6]), Get(a[2]) != 0));   // a[2]: addDespawnLink
                    SpawnTurns.Add(Turn(a[6]));
                    SpawnFactions.Add((byte)Get(a[12]));
                    if (double.IsFinite(CarrierLife)) _ends[id] = _now + (long)Math.Round(CarrierLife * 1e9);
                    break;
                }
                case 0xcf3810a6: { var e = (uint)Get(a[0]); return !Destroyed.Contains(e) && (!_ends.TryGetValue(e, out var end) || _now < end) ? 1 : 0; } // isValidEntity
                case 0xc691c4da: Destroyed.Add((uint)Get(a[0])); break; // destroyEntity
                case 0x93e40aa9: break; // destroyFactionQuery
                case 0x38b05baf: // kiln.Signal
                    Signals++;
                    if (Value(a[0]).Length == 56) SignalledPlaces.Add(Vec(a[0]));
                    else if (Value(a[0]).Length == 4 && (uint)Get(a[1]) == SignalTags.Revive)
                        _reviver = (_step, (uint)Get(a[0]));
                    else if (Value(a[0]).Length == 4 && AbilityRuntime.ReviveShareOf((uint)Get(a[1])) is { } share)
                    {
                        Revives.Add(((uint)Get(a[0]), share));
                        RevivedBy.Add(((uint)Get(a[0]), _reviver.Step == _step ? _reviver.Who : 0));
                    }
                    else if (Value(a[0]).Length == 4 && EffectActions.SpecOf((uint)Get(a[1])) is { } action)
                        EntitySignals.Add(((uint)Get(a[0]), action));
                    break;
                case var h when h == ZoneGround:
                    GroundRanges.Add(Float(a[1]));
                    if (Floor is not { } floor) return 0;
                    PutVec(a[2], floor);
                    PutVec(a[3], floor);
                    break;
                case var h when h == EffectEmitter.AimPointNative: // the caster's aim point, or nothing written
                    AimRanges.Add(Float(a[1]));
                    if (AimAt is not { } aim) return 0;
                    PutVec(a[2], aim);
                    PutVec(a[3], aim);
                    break;
                case var h when h == EffectEmitter.SummonNative: // kiln.Summon(op, caster, summon, rule): op 0 answers Room
                    SummonCalls.Add(((uint)Get(a[0]), Get(a[1]), Get(a[2]), (uint)Get(a[3])));
                    return Get(a[0]) == SummonRuntime.OpRoom ? (Room ? 1 : 0) : 1;
                case var h when h == EffectEmitter.ZoneLineNative: // kiln.ZoneLine(op, n, place, v, seconds): the table's answers, as the native's
                {
                    var op = (uint)Get(a[0]);
                    LineOps.Add(op);
                    switch (op)
                    {
                        case ZoneLineRuntime.OpLevel:
                            PutTurn(a[2], ZoneLineTable.Level(Turn(a[2])));
                            return 1;
                        case ZoneLineRuntime.OpGround:
                        {
                            if (RefuseGround) return 0;
                            var n = (uint)Get(a[1]);
                            var v = Vec(a[3]);
                            var p = Vec(a[2]);
                            var shape = new ZoneLineTable.Shape(v.X, v.Y, v.Z, (int)(n & 0xff), (n & ZoneLineRuntime.AcrossBit) != 0);
                            return Lines.Ask(Impact, 100, new WorldPosition(p.X, p.Y, p.Z), Turn(a[2]), shape, Float(a[4]), NowMs) ? 1 : 0;
                        }
                        case ZoneLineRuntime.OpReady: return Lines.Ready(Impact, 100, NowMs) ? 1 : 0;
                        case ZoneLineRuntime.OpCopy:
                            if (!Lines.Offset(Impact, 100, (int)Get(a[1]), out var offset)) return 0;
                            PutVec(a[3], offset);
                            return 1;
                        case ZoneLineRuntime.OpHit: return Lines.Hit(Impact, 100, Vec(a[3])) ? 1 : 0;
                        case ZoneLineRuntime.OpEnd: Lines.End(Impact, 100); return 1;
                        default: throw new InvalidOperationException($"kiln.ZoneLine op {op}");
                    }
                }
                default: throw new InvalidOperationException($"unexpected native {hash:x8}");
            }
            return 1;
        }
    }
}

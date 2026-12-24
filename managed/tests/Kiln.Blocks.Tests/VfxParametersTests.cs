// SPDX-License-Identifier: MIT
// K12 (0.2.0-dev.32.37): a VFX's parameters on what carries it. The game VFX catalog Kiln ships (Kiln.Vfx's Data/game-vfx-params.tsv, read from the client's
// VfxResources by tools/kfc/kfc/vfxparams.py) lays out a game VFX's block on a server; Kiln's own VFX have one layout. A projectile's and a prop's template take
// the block in the game's two parameter components.
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class VfxParametersTests
{
    // A game VFX of the catalog: light_intensity (float, 0), #f6fed1f8 (colour, 4), light_radius (float, 8), ... (game data 27234833)
    private static readonly Guid Lantern = Guid.Parse("0043def4-4a46-4df3-9c35-ded487281eb6");

    [Fact]
    public void The_catalog_has_the_games_vfx_and_their_layouts()
    {
        Assert.True(Vfx.GameLayouts.Count > 1000, $"{Vfx.GameLayouts.Count} game VFX in the catalog");
        Assert.Contains("27234833", Vfx.GameLayoutsSource);
        Assert.Contains("27410447", Vfx.GameLayoutsSource);
        Assert.Contains("svn=1321983,1326332;", Vfx.GameLayoutsSource);
        var l = Vfx.Layout(VfxId.Of(Lantern))!;
        Assert.False(l.IsKiln);
        Assert.False(string.IsNullOrWhiteSpace(l.DisplayName));
        Assert.Equal(new VfxParameterInfo("light_intensity", VfxParam.Fnv1a("light_intensity"), VfxParameterType.Float, 0x90b5085d, 0, 4), l.Parameters[0]);
        Assert.Equal(VfxParameterType.Color, l.Parameters[1].Type);
        Assert.Equal("#f6fed1f8", l.Parameters[1].Name);
        Assert.Equal("Parameter f6fed1f8", l.Parameters[1].DisplayName);
        Assert.Equal("Light Radius", l.Find("light_radius")!.DisplayName);
        Assert.Same(l.Parameters[1], l.TintParameter);  // no "color": the first colour
        Assert.Equal(16, l.Defaults.Count);
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.25f), l.Defaults[0]);
        // every game VFX has a name for players, and every parameter fits the block
        Assert.All(Vfx.GameLayouts, x =>
        {
            Assert.False(string.IsNullOrWhiteSpace(x.DisplayName));
            Assert.All(x.Parameters, p => Assert.InRange(p.Offset + p.Size, 1, 64));
        });
    }

    [Fact]
    public void Each_value_reads_back_by_its_name_and_type()
    {
        var p = new VfxParams().Set("radius", 2.5f).Set("count", 7).Set("on", true).Set("color", new Color(1, 2, 3, 4))
            .Set("at", new Vector3(1, 2, 3)).Set("range", new Vector2(4, 5)).Set("tint4", new Vector4(6, 7, 8, 9))
            .Set("turn", new Quaternion(0, 0, 0, 1)).Set("radius", 3f);
        Assert.True(p.TryGet("radius", out float radius));
        Assert.Equal(3f, radius);  // the last one set, as the game takes it
        Assert.True(p.TryGet("count", out int count));
        Assert.Equal(7, count);
        Assert.True(p.TryGet("on", out bool on));
        Assert.True(on);
        Assert.True(p.TryGet("color", out Color color));
        Assert.Equal(new Color(1, 2, 3, 4), color);
        Assert.True(p.TryGet("at", out Vector3 at));
        Assert.Equal(new Vector3(1, 2, 3), at);
        Assert.True(p.TryGet("range", out Vector2 range));
        Assert.Equal(new Vector2(4, 5), range);
        Assert.True(p.TryGet("tint4", out Vector4 tint));
        Assert.Equal(new Vector4(6, 7, 8, 9), tint);
        Assert.True(p.TryGet("turn", out Quaternion turn));
        Assert.Equal(Quaternion.Identity, turn);
        // another type, nothing set, or the name's hash
        Assert.False(p.TryGet("count", out float _));
        Assert.False(p.TryGet("turn", out Vector4 _));
        Assert.False(p.TryGet("nothing", out float none));
        Assert.Equal(0f, none);
        Assert.True(p.Has("radius"));
        Assert.True(p.Has($"#{VfxParam.Fnv1a("radius"):x8}"));
        Assert.False(p.Has("nothing"));
        Assert.True(p.TryGet($"#{VfxParam.Fnv1a("count"):x8}", out int byHash));
        Assert.Equal(7, byHash);
    }

    [Fact]
    public void A_block_is_the_defaults_with_the_values_written_where_the_layout_says()
    {
        var l = Vfx.Layout(VfxId.Of(Lantern))!;
        var w = l.Block(new VfxParams().Set("light_radius", 6f).Set("#f6fed1f8", new Color(0x10, 0x20, 0x30, 0x40)));
        Assert.Equal(BitConverter.SingleToUInt32Bits(6f), w[2]);
        Assert.Equal(0x40302010u, w[1]);
        Assert.Equal(l.Defaults[0], w[0]);
        Assert.Equal(l.Defaults.ToArray(), l.Block());
        // a whole number goes into a bool (0/1) and a float; a bool's 4 bytes are 1
        var flag = l.Parameters.First(p => p.Type == VfxParameterType.Bool);
        Assert.Equal(1u, l.Block(new VfxParams().Set(flag.Name, true))[flag.Offset / 4]);
        Assert.Equal(1u, l.Block(new VfxParams().Set(flag.Name, 1))[flag.Offset / 4]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(2f), l.Block(new VfxParams().Set("light_radius", 2))[2]);
    }

    [Fact]
    public void A_wrong_name_or_type_says_what_the_vfx_takes()
    {
        var l = Vfx.Layout(VfxId.Of(Lantern))!;
        var e = Assert.Throws<ArgumentException>(() => l.Block(new VfxParams().Set("radius", 2f)));
        Assert.Contains("\"radius\"", e.Message);
        Assert.Contains("light_radius (number)", e.Message);
        e = Assert.Throws<ArgumentException>(() => l.Block(new VfxParams().Set("light_radius", new Color(1, 2, 3))));
        Assert.Contains("is a number, not a colour", e.Message);
        var flag = l.Parameters.First(p => p.Type == VfxParameterType.Bool);
        Assert.Throws<ArgumentException>(() => l.Block(new VfxParams().Set(flag.Name, 2)));
    }

    [Fact]
    public void A_mods_vfx_has_kilns_layout_and_its_name()
    {
        var id = VfxId.Named("vfx-params-test", "frost_burst");
        var l = Vfx.Layout(id)!;
        Assert.True(l.IsKiln);
        Assert.Equal("Frost Burst", l.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, l.DisplayNameSource);
        Assert.Equal(VfxParameterBlock.Defaults(), l.Block());
        Assert.Equal(VfxParameterBlock.Of(new Dictionary<string, VfxValue> { ["color"] = "#4080ff", ["size"] = 2f }, (f, w) => new Exception(w)),
            l.Block(new VfxParams().Set("color", new Color(0x40, 0x80, 0xff)).Set("size", 2f)));
        Assert.Equal("color", l.TintParameter!.Name);
        Assert.Equal(["color", "size", "speed", "brightness", "count", "age",  // age since 1.0, a hook's own numbers since 0.2.0-dev.33.28
            "number0", "number1", "number2", "number3", "number4", "number5", "number6", "number7"], l.Parameters.Select(p => p.Name));
        Assert.Equal(VfxParameterBlock.Of(new Dictionary<string, VfxValue> { ["age"] = 2f }, (f, w) => new Exception(w)), l.Block(new VfxParams().Set("age", 2f)));
        Assert.Null(Vfx.Layout(VfxId.Of(Guid.NewGuid())));
    }

    [Fact]
    public void A_clone_gets_the_parameter_components_and_the_block()
    {
        var clone = new GameDataClone { Guid = Guid.NewGuid(), Name = "t.lantern", Base = "VFX_NPC_Place" }
            .WithVfxParameters(VfxId.Of(Lantern), new VfxParams().Set("light_radius", 6f));
        Assert.Equal([Vfx.TemplateParametersComponent, Vfx.EntityParametersComponent], clone.AddComponents);
        Assert.Equal(Lantern.ToString(), (string?)clone.Fields["VfxComponentResource.vfx"]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(6f), (uint)clone.Fields["VfxParametersTemplateComponent.parameters.data[2]"]!);
        Assert.Equal(BitConverter.SingleToUInt32Bits(6f), (uint)clone.Fields["VfxParametersOverwriteComponent.parameters.data[2]"]!);
        Assert.False((bool)clone.Fields["VfxParametersOverwriteComponent.useVfxDefaultParameters"]!);
        Assert.Throws<ArgumentException>(() => new GameDataClone { Guid = Guid.NewGuid(), Name = "t.x", Base = "b" }.WithVfxParameters(VfxId.Of(Guid.NewGuid())));
    }

    private static JsonObject Template(JsonObject low, string suffix) =>
        low["templates"]!.AsArray().Select(x => x!.AsObject()).Single(x => ((string)x["name"]!).EndsWith(suffix, StringComparison.Ordinal));

    private static JsonObject Spell(string vfx) => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "glow", BlockJson.Parse<SpellBlock>(
        $$"""{ "name": "Glow", "cast": { "manaCost": 8 }, "delivery": { "type": "projectile", "vfx": {{vfx}}, "onHit": [ { "damage": { "ice": 9 } } ] } }""")).Low.Json;

    [Fact]
    public void A_projectile_takes_a_game_vfxs_parameters_in_its_template()
    {
        var t = Template(Spell($$"""{ "name": "{{Lantern}}", "parameters": { "light_radius": 6, "#f6fed1f8": "#102030" } }"""), ".projectile");
        Assert.Equal([Vfx.TemplateParametersComponent, Vfx.EntityParametersComponent], t["addComponents"]!.AsArray().Select(x => (string)x!));
        var f = t["fields"]!;
        Assert.Equal(Lantern.ToString(), (string?)f["VfxComponentResource.vfx"]);
        Assert.Equal(BitConverter.SingleToUInt32Bits(6f), (uint)f["VfxParametersTemplateComponent.parameters.data[2]"]!);
        Assert.Equal(0xff302010u, (uint)f["VfxParametersTemplateComponent.parameters.data[1]"]!);
        Assert.Equal(BitConverter.SingleToUInt32Bits(0.25f), (uint)f["VfxParametersOverwriteComponent.parameters.data[0]"]!);
        Assert.False((bool)f["VfxParametersOverwriteComponent.useVfxDefaultParameters"]!);
    }

    [Fact]
    public void A_projectile_without_parameters_is_as_before()
    {
        var t = Template(Spell($$"""{ "name": "{{Lantern}}" }"""), ".projectile");
        Assert.Null(t["addComponents"]);
        Assert.DoesNotContain("VfxParameters", t.ToJsonString());
    }

    [Fact]
    public void A_projectile_refuses_a_parameter_its_game_vfx_lacks()
    {
        var e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "{{Lantern}}", "parameters": { "radius": 6 } }"""));
        Assert.Contains("delivery.vfx.parameters", e.Message);
        Assert.Contains("light_radius", e.Message);
    }

    [Fact]
    public void A_projectile_takes_a_kiln_vfxs_parameters()
    {
        var mod = ItemCompileGoldenTests.NewMod();
        mod.Handles["burst"] = Compiler.Lower(mod, "burst", new VfxBlock { Particles = [new ParticleBlock { Burst = 8, Lifetime = 0.5f }] }).Handle;
        var low = Compiler.Lower(mod, "glow", BlockJson.Parse<SpellBlock>(
            """{ "name": "Glow", "cast": { "manaCost": 8 }, "delivery": { "type": "projectile", "vfx": { "name": "burst", "parameters": { "color": "#4080ff" } }, "onHit": [ { "damage": { "ice": 9 } } ] } }""")).Low.Json;
        var f = Template(low, ".projectile")["fields"]!;
        Assert.Equal(0x40u | 0x80u << 8 | 0xffu << 16 | 0xffu << 24, (uint)f["VfxParametersTemplateComponent.parameters.data[0]"]!);
        Assert.Equal(0x4e4c494bu, (uint)f["VfxParametersOverwriteComponent.parameters.data[15]"]!);
    }

    [Fact]
    public void A_game_vfx_by_name_is_laid_out_once_its_name_is_known()
    {
        var mod = ItemCompileGoldenTests.NewMod();
        var low = Compiler.Lower(mod, "glow", BlockJson.Parse<SpellBlock>(
            """{ "name": "Glow", "cast": { "manaCost": 8 }, "delivery": { "type": "projectile", "vfx": { "name": "game:Some_Lantern", "parameters": { "light_radius": 6 } }, "onHit": [ { "damage": { "ice": 9 } } ] } }"""));
        var t = Template(low.Low.Json, ".projectile");
        Assert.Equal("none", (string?)t["fields"]!["VfxComponentResource.vfx"]);
        Assert.Contains(Vfx.TemplateParametersComponent, t["addComponents"]!.AsArray().Select(x => (string)x!));
        var (late, rules) = Assert.Single(low.Low.VfxLates);
        var own = Enumerable.Range(0, 16).Select(i => (uint)i).ToArray();   // the template's own block: what the values go over
        late.Fill(new VfxResolved(Lantern, own, null));
        Assert.Equal(BitConverter.SingleToUInt32Bits(6f), (uint)rules["VfxParametersTemplateComponent.parameters.data[2]"]!);
        Assert.Equal(3u, (uint)rules["VfxParametersTemplateComponent.parameters.data[3]"]!);
        var bad = Compiler.Lower(mod, "glow2", BlockJson.Parse<SpellBlock>(
            """{ "name": "Glow2", "cast": { "manaCost": 8 }, "delivery": { "type": "projectile", "vfx": { "name": "game:Some_Lantern", "parameters": { "radius": 6 } }, "onHit": [ { "damage": { "ice": 9 } } ] } }"""));
        Assert.Throws<ArgumentException>(() => Assert.Single(bad.Low.VfxLates).Late.Fill(new VfxResolved(Lantern, null, null)));
    }

    [Fact]
    public void A_cast_a_status_and_a_zone_take_a_game_vfxs_parameters_tint_and_size()
    {
        // a cast: the sequence's VFX event carries the block
        var cast = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "glow", BlockJson.Parse<SpellBlock>(
            $$"""{ "name": "Glow", "cast": { "manaCost": 8, "vfx": { "name": "{{Lantern}}", "parameters": { "light_radius": 6 } } }, "delivery": { "type": "projectile", "onHit": [ { "damage": { "ice": 9 } } ] } }""")).Low.Json.ToJsonString();
        Assert.Contains("\"events[VfxNotifierEvent#0].hasVfxParameters\":true", cast);
        Assert.Contains($"\"events[VfxNotifierEvent#0].vfxParameters.parameters.data[2]\":{BitConverter.SingleToUInt32Bits(6f)}", cast);
        // a status: the buff's row, the tint on the VFX's first colour
        var status = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "lit", new StatusBlock { Name = "Lit", Seconds = 4, Vfx = new VfxRef(Lantern.ToString()) { Tint = "#102030" } }).Low.Json.ToJsonString();
        Assert.Contains("\"parameters.data[1]\":" + 0xff302010u, status);
        // a zone: its carrier has the parameter components; a VFX with a radius follows the zone's
        var radiusVfx = Vfx.GameLayouts.First(l => l.Find("radius") is { Type: VfxParameterType.Float } && l.TintParameter != null);
        var zone = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "pool", BlockJson.Parse<SpellBlock>(
            $$"""{ "name": "Pool", "cast": { "manaCost": 8 }, "delivery": { "type": "zone", "radius": 4.5, "seconds": 6, "vfx": { "name": "{{radiusVfx.Vfx}}", "tint": "#ff0000" }, "effects": [ { "damage": { "fire": 2 } } ] } }""")).Low.Json;
        var carrier = zone["templates"]!.AsArray().Select(x => x!.AsObject()).Single(x => ((string)x["name"]!).Contains(".vfx.", StringComparison.Ordinal));
        Assert.Contains(Vfx.TemplateParametersComponent, carrier["addComponents"]!.AsArray().Select(x => (string)x!));
        var r = radiusVfx.Find("radius")!;
        var tint = radiusVfx.TintParameter!;
        Assert.Equal(BitConverter.SingleToUInt32Bits(4.5f), (uint)carrier["fields"]![$"VfxParametersTemplateComponent.parameters.data[{r.Offset / 4}]"]!);
        Assert.Equal(0xff0000ffu, (uint)carrier["fields"]![$"VfxParametersTemplateComponent.parameters.data[{tint.Offset / 4}]"]!);
        // a size on a VFX with no size parameter, a tint on one with no colour: errors that say what it takes
        var noSize = Vfx.GameLayouts.First(l => l.SizeParameter == null);
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "big", new StatusBlock { Name = "Big", Seconds = 4, Vfx = new VfxRef(noSize.Vfx.ToString()) { Size = 2 } }));
        Assert.Contains("no size parameter", e.Message);
    }

    [Fact]
    public void A_zones_game_vfx_by_name_follows_its_radius_only_when_its_block_is_written()
    {
        // nothing set, by name: no parameter components before Kiln knows which VFX it is, and the VFX plays as the game made it
        var plain = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "pool", BlockJson.Parse<SpellBlock>(
            """{ "name": "Pool", "cast": { "manaCost": 8 }, "delivery": { "type": "zone", "radius": 4, "seconds": 6, "vfx": "game:Some_Zone_Look", "effects": [ { "damage": { "fire": 2 } } ] } }""")).Low;
        var carrier = plain.Json["templates"]!.AsArray().Select(x => x!.AsObject()).Single(x => ((string)x["name"]!).Contains(".vfx.", StringComparison.Ordinal));
        Assert.Null(carrier["addComponents"]);
        var (late, rules) = plain.VfxLates.Single(x => x.Late.Vfx.GameName == "Some_Zone_Look");
        var radiusVfx = Vfx.GameLayouts.First(l => l.Find("radius") is { Type: VfxParameterType.Float } && l.TintParameter != null && VfxData.Refusal(l) == null);
        late.Fill(new VfxResolved(radiusVfx.Vfx, radiusVfx.Defaults.ToArray(), null));
        Assert.DoesNotContain("VfxParameters", rules.ToJsonString());
        // with a tint the block is written, and the radius follows the zone's
        var tinted = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "pool", BlockJson.Parse<SpellBlock>(
            """{ "name": "Pool", "cast": { "manaCost": 8 }, "delivery": { "type": "zone", "radius": 4, "seconds": 6, "vfx": { "name": "game:Some_Zone_Look", "tint": "#00ff00" }, "effects": [ { "damage": { "fire": 2 } } ] } }""")).Low;
        (late, rules) = tinted.VfxLates.Single(x => x.Late.Vfx.GameName == "Some_Zone_Look");
        late.Fill(new VfxResolved(radiusVfx.Vfx, radiusVfx.Defaults.ToArray(), null));
        Assert.Equal(BitConverter.SingleToUInt32Bits(4f), (uint)rules[$"VfxParametersTemplateComponent.parameters.data[{radiusVfx.Find("radius")!.Offset / 4}]"]!);
        Assert.Equal(radiusVfx.Vfx.ToString(), (string?)rules["VfxComponentResource.vfx"]);
    }

    // a VFX that takes a model (Prop_Player_Ally_Totem_Projectile_Ice_1's): its references sit beside the block in the game's component, which Kiln's start without
    private static readonly Guid WithModel = Guid.Parse("1b62793f-38aa-4d18-8df5-cabb56f13b51");

    [Fact]
    public void A_vfx_that_takes_a_model_gets_no_block_of_kilns()
    {
        Assert.NotNull(VfxData.Refusal(Vfx.Layout(VfxId.Of(WithModel))!));
        var e = Assert.Throws<BlockError>(() => Spell($$"""{ "name": "{{WithModel}}", "tint": "#ff0000" }"""));
        Assert.Contains("model", e.Message);
        Assert.Throws<ArgumentException>(() => new GameDataClone { Guid = Guid.NewGuid(), Name = "t.m", Base = "VFX_NPC_Place" }.WithVfxParameters(VfxId.Of(WithModel)));
        // a zone's radius alone, by GUID: no block, the VFX as the game made it
        var zone = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "pool", BlockJson.Parse<SpellBlock>(
            $$"""{ "name": "Pool", "cast": { "manaCost": 8 }, "delivery": { "type": "zone", "radius": 4, "seconds": 6, "vfx": "{{WithModel}}", "effects": [ { "damage": { "fire": 2 } } ] } }""")).Low.Json;
        Assert.DoesNotContain("VfxParameters", zone.ToJsonString());
        // by name, known only when content is ready: reported, and the carrier stays without a VFX rather than with a block Kiln can't lay out
        var low = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "flash", BlockJson.Parse<EffectBlock>("""{ "vfx": { "name": "game:Some_Model_Look", "tint": "#ff0000" } }""")).Low;
        var (late, rules) = low.VfxLates.Single();
        Assert.Throws<ArgumentException>(() => late.Fill(new VfxResolved(WithModel, null, null)));
        Assert.False(rules.ContainsKey("VfxComponentResource.vfx"));
    }

    [Fact]
    public void A_vfx_block_of_a_mod_has_kilns_layout()
    {
        var mod = ItemCompileGoldenTests.NewMod();
        var h = Compiler.Lower(mod, "spark_ring", new VfxBlock { Particles = [new ParticleBlock { Burst = 8, Lifetime = 0.5f }] }).Handle;
        var l = Vfx.Layout(VfxId.Of(h.Guid))!;
        Assert.True(l.IsKiln);
        Assert.Equal("Spark Ring", l.DisplayName);
    }

    [Fact]
    public void A_kiln_vfxs_tint_and_size_are_its_color_and_size()
    {
        var mod = ItemCompileGoldenTests.NewMod();
        mod.Handles["burst"] = Compiler.Lower(mod, "burst", new VfxBlock { Particles = [new ParticleBlock { Burst = 8, Lifetime = 0.5f }] }).Handle;
        var low = Compiler.Lower(mod, "lit", new StatusBlock { Name = "Lit", Seconds = 4, Vfx = new VfxRef("burst") { Tint = "#4080ff", Size = 2 } }).Low.Json.ToJsonString();
        Assert.Contains("\"parameters.data[0]\":" + (0x40u | 0x80u << 8 | 0xffu << 16 | 0xffu << 24), low);
        Assert.Contains("\"parameters.data[1]\":" + BitConverter.SingleToUInt32Bits(2f), low);
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad", new StatusBlock { Name = "Bad", Seconds = 4, Vfx = new VfxRef("burst") { Tint = "blue" } }));
        Assert.Contains("vfx.tint", e.Message);
    }

    [Fact]
    public void Tint_and_size_read_from_json_and_write_back()
    {
        var r = BlockJson.Parse<StatusBlock>("""{ "name": "Lit", "seconds": 4, "vfx": { "name": "game:X", "tint": "#ff0000", "size": 1.5 } }""").Vfx!;
        Assert.Equal("#ff0000", r.Tint);
        Assert.Equal(1.5f, r.Size);
        var back = System.Text.Json.JsonSerializer.Serialize(r, new System.Text.Json.JsonSerializerOptions { Converters = { new VfxRefConverter() } });
        Assert.Contains("\"tint\":\"#ff0000\"", back);
        Assert.Contains("\"size\":1.5", back);
    }

    [Fact]
    public void The_catalog_row_format_reads_back()
    {
        var l = VfxLayouts.Parse("0043def4-4a46-4df3-9c35-ded487281eb6\tVFX_Test_Lantern\t" + new string('0', 120) + "3f800000\tcolor:color:0:4,#00000010:#12345678:4:4,size:float:8:4")!;
        Assert.Equal("Test Lantern", l.DisplayName);
        Assert.Equal("VFX_Test_Lantern", l.CarrierTemplate);
        Assert.Equal(VfxParameterType.Unknown, l.Parameters[1].Type);
        Assert.Equal(0x10u, l.Parameters[1].NameHash);
        Assert.Equal(0x3f800000u, l.Defaults[15]);
        Assert.Throws<ArgumentException>(() => l.Block(new VfxParams().Set("#00000010", 1f)));  // a type Kiln can't write
        Assert.Null(VfxLayouts.Parse("not a row"));
    }

    [Fact]
    public void Age_above_one_million_is_accepted_while_negative_or_non_finite_stays_refused()
    {
        var w = VfxParameterBlock.Of(new Dictionary<string, VfxValue> { ["age"] = 2_000_000f }, (f, m) => new ArgumentException($"{f}: {m}"));
        Assert.Equal(BitConverter.SingleToUInt32Bits(2_000_000f), w[5]);
        Assert.Throws<ArgumentException>(() => VfxParameterBlock.Of(new Dictionary<string, VfxValue> { ["age"] = -1f }, (f, m) => new ArgumentException($"{f}: {m}")));
        Assert.Throws<ArgumentException>(() => VfxParameterBlock.Of(new Dictionary<string, VfxValue> { ["age"] = float.NaN }, (f, m) => new ArgumentException($"{f}: {m}")));
    }
}

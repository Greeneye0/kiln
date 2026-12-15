// SPDX-License-Identifier: MIT
// K12 review (0.2.0-dev.32.37): the game VFX catalog lists checked data builds in its header. In a game of another data build, or one Kiln has no
// record of, no game VFX has a layout: a block's parameters, tint and size are left out with a warning (the VFX plays as the game made it), and the C#
// setters refuse; never a block laid out from an old layout. Out of a game (tests, tools) the catalog is used as it is.
using Xunit;

namespace Kiln.BlockTests;

[CollectionDefinition("vfx catalog gate", DisableParallelization = true)]
public sealed class VfxCatalogGateCollection;

[Collection("vfx catalog gate")]
public sealed class VfxCatalogGateTests
{
    private static readonly Guid Lantern = Guid.Parse("0043def4-4a46-4df3-9c35-ded487281eb6");

    private sealed class InGame : IDisposable
    {
        private readonly Func<bool> _hosted = VfxLayouts.Hosted;
        private readonly Func<int?> _running = VfxLayouts.RunningDataBuild;

        public InGame(int? dataBuild)
        {
            VfxLayouts.Hosted = () => true;
            VfxLayouts.RunningDataBuild = () => dataBuild;
        }

        public void Dispose()
        {
            VfxLayouts.Hosted = _hosted;
            VfxLayouts.RunningDataBuild = _running;
        }
    }

    [Fact]
    public void The_catalog_names_its_data_build()
    {
        Assert.Equal([1321983, 1326332], VfxLayouts.DataBuilds);
        Assert.Equal([1321983, 1330000], VfxLayouts.DataBuildsOf("# ... (client 1, svn=1321983,1330000; x)"));
        Assert.Empty(VfxLayouts.DataBuildsOf("# ... game data 27234833"));
        foreach (var header in new[] { "# svn=100x", "# svn=100,200oops", "# svn=100,", "# svn=100.1" })
            Assert.Empty(VfxLayouts.DataBuildsOf(header));
        Assert.Null(VfxLayouts.Unusable);   // out of a game
    }

    [Theory]
    [InlineData(1321983)]
    [InlineData(1326332)]
    public void In_a_game_of_the_catalogs_build_every_layout_is_there(int build)
    {
        using var _ = new InGame(build);
        Assert.Null(VfxLayouts.Unusable);
        Assert.NotNull(Vfx.Layout(VfxId.Of(Lantern)));
        Assert.True(Vfx.GameLayouts.Count > 1000);
    }

    [Theory]
    [InlineData(1330000, "this game is 1330000")]
    [InlineData(null, "no record of this game's data build")]
    public void In_another_game_no_game_vfx_has_a_layout_and_nothing_is_written(int? running, string why)
    {
        using var _ = new InGame(running);
        Assert.Contains(why, VfxLayouts.Unusable);
        Assert.Null(Vfx.Layout(VfxId.Of(Lantern)));
        Assert.Empty(Vfx.GameLayouts);
        Assert.Contains("not used here", Vfx.GameLayoutsSource);
        // Kiln's own VFX keep their one layout
        Assert.NotNull(Vfx.Layout(VfxId.Named("gate-test", "burst")));
        // C#: refused, saying why
        var e = Assert.Throws<ArgumentException>(() => new GameDataClone { Guid = Guid.NewGuid(), Name = "t.x", Base = "VFX_NPC_Place" }.WithVfxParameters(VfxId.Of(Lantern)));
        Assert.Contains(why, e.Message);
        // a block: loads, its game VFX plays as the game made it, and the mod is told
        var mod = ItemCompileGoldenTests.NewMod();
        var low = Compiler.Lower(mod, "glow", BlockJson.Parse<SpellBlock>(
            $$"""{ "name": "Glow", "cast": { "manaCost": 8 }, "delivery": { "type": "projectile", "vfx": { "name": "{{Lantern}}", "parameters": { "light_radius": 6 }, "tint": "#ff0000" }, "onHit": [ { "damage": { "ice": 9 } } ] } }""")).Low.Json;
        var t = low["templates"]!.AsArray().Select(x => x!.AsObject()).Single(x => ((string)x["name"]!).EndsWith(".projectile", StringComparison.Ordinal));
        Assert.Null(t["addComponents"]);
        Assert.DoesNotContain("VfxParameters", t.ToJsonString());
        Assert.Contains(mod.Warnings, w => w.Contains("delivery.vfx", StringComparison.Ordinal) && w.Contains(why, StringComparison.Ordinal));
    }

    // lane C (32.37 review): a held beam's tinted game beam VFX and a styled summon's VFX, in a game of the catalog's build and of another
    private static (System.Text.Json.Nodes.JsonObject Beam, System.Text.Json.Nodes.JsonObject Summon, ModBlocks Mod) HeldBeamAndStyle()
    {
        var mod = ItemCompileGoldenTests.NewMod();
        var vfx = $$"""{ "name": "{{Compiler.ChannelBeamVfx}}", "tint": "#ff2020" }""";
        var spell = Compiler.Lower(mod, "lance", BlockJson.Parse<SpellBlock>(
            $$"""{ "name": "Lance", "cast": { "channel": { "manaPerSecond": 10 } }, "delivery": { "type": "beam", "range": 25, "vfx": {{vfx}}, "effects": [ { "heal": 2 } ] } }""")).Low.Json;
        var summon = Compiler.Lower(mod, "imp", BlockJson.Parse<AbilityBlock>(
            $$"""{ "name": "Imp", "delivery": { "type": "summon", "template": "Enemy_Vukah_Melee", "style": { "scale": 0.6, "vfx": {{vfx}} } } }""")).Low.Json;
        System.Text.Json.Nodes.JsonObject Of(System.Text.Json.Nodes.JsonObject low, string end) =>
            low["templates"]!.AsArray().Select(x => x!.AsObject()).Single(x => ((string)x["name"]!).EndsWith(end, StringComparison.Ordinal));
        return (Of(spell, ".delivery"), Of(summon, ".summon"), mod);
    }

    [Theory]
    [InlineData(1321983)]
    [InlineData(1326332)]
    public void A_tinted_game_beam_runs_to_its_range_and_a_styled_summon_carries_its_vfx_in_a_game_of_the_catalogs_build(int build)
    {
        using var _ = new InGame(build);
        var (beam, summon, _) = HeldBeamAndStyle();
        var length = BitConverter.SingleToUInt32Bits(25);
        Assert.Equal(length, (uint)beam["fields"]![$"{Vfx.TemplateParametersComponent}.parameters.data[{Compiler.ChannelBeamLengthWord}]"]!);
        Assert.Equal(length, (uint)beam["fields"]![$"{Vfx.EntityParametersComponent}.parameters.data[{Compiler.ChannelBeamLengthWord}]"]!);
        Assert.Equal(Compiler.ChannelBeamVfx.ToString(), (string?)beam["fields"]!["VfxComponentResource.vfx"]);
        Assert.Equal(Compiler.ChannelBeamVfx.ToString(), (string?)summon["fields"]!["VfxComponentResource.vfx"]);
        Assert.NotNull(summon["fields"]![$"{Vfx.EntityParametersComponent}.parameters.data[3]"]);   // the tint (colour @12)
    }

    [Fact]
    public void In_another_game_the_beam_still_runs_to_its_range_and_the_summons_vfx_plays_as_the_game_made_it()
    {
        using var _ = new InGame(1330001);
        var (beam, summon, mod) = HeldBeamAndStyle();
        // no block of Kiln's: the game's own beam component takes the length, as a beam with no vfx does
        Assert.Equal(BitConverter.SingleToUInt32Bits(25), (uint)beam["fields"]![$"{Vfx.TemplateParametersComponent}.parameters.data[{Compiler.ChannelBeamLengthWord}]"]!);
        Assert.DoesNotContain(Vfx.EntityParametersComponent, beam.ToJsonString());
        Assert.Equal(Compiler.ChannelBeamVfx.ToString(), (string?)summon["fields"]!["VfxComponentResource.vfx"]);
        Assert.DoesNotContain("VfxParameters", summon.ToJsonString());
        Assert.Contains(mod.Warnings, w => w.Contains("delivery.style.vfx", StringComparison.Ordinal));
        Assert.Contains(mod.Warnings, w => w.Contains("delivery.vfx", StringComparison.Ordinal));
    }
}

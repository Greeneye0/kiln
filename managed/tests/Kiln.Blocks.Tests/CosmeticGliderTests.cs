// SPDX-License-Identifier: MIT
// A cosmetic for the glider slot (1.0), with no game: a wing written as a glider block's is, an item the game's own glider slot
// does not take, what of a worn look does nothing on a glider, and that the mod's piece brings Kiln's slot and takes it along.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("served seam")]
public sealed class CosmeticGliderTests : IDisposable
{
    private const string Mod = "look-test", Starter = "Tool_Glider_T1", Other = "Tool_Glider_T3", Placed = "equipment.placedEntity";
    private const string Ember = "85e60392-52e2-4488-8653-2d539c18c80c";
    private static readonly Guid Wing = BlockIds.Derive(Mod, "template", "owl.wing"), OtherWing = new("11111111-0000-4000-8000-0000000000a3");
    private static readonly AnimatedModel Own = new() { Model = "owl_wing" };

    private readonly (Func<Guid, string, bool> Served, Func<bool> Draws, Func<string, WingRow?> Read) _was = (Compiler.Served, FurnitureMotion.Draws, Compiler.ReadWing);

    public CosmeticGliderTests()
    {
        Compiler.Served = (_, _) => true;
        FurnitureMotion.Draws = () => false;   // no skeleton is compared: GliderWingTests does
        Compiler.ReadWing = item => item == Other ? new WingRow(true, OtherWing, Guid.Empty, Guid.Empty) : null;
        GliderSlots.Reset();
    }

    public void Dispose()
    {
        (Compiler.Served, FurnitureMotion.Draws, Compiler.ReadWing) = _was;
        GliderSlots.Reset();
    }

    private static ModBlocks Blocks(string clients = "mod") => new(Mod, 1) { ManifestClients = clients, ReadyHooked = true };
    private static CosmeticBlock Owl(WornLook look) => new() { Name = "Owl Glider", Slot = CosmeticSlot.Glider, Look = look };
    private static JsonObject Lower(CosmeticBlock b, string clients = "mod") => Compiler.Lower(Blocks(clients), "owl", b).Low.Json;
    private static JsonNode Item(JsonObject j) => Assert.Single(j["items"]!.AsArray())!;

    private static List<string> Ready(ModBlocks mod, CosmeticBlock b)
    {
        using var sink = new CountingSink();
        Compiler.Lower(mod, "owl", b).Low.Commit();
        var problems = new List<string>();
        foreach (var check in mod.ReadyChecks.ToList()) check(problems.Add);
        return problems;
    }

    [Fact]
    public void It_is_a_glider_to_look_at_that_the_real_glider_slot_does_not_take()
    {
        var item = Item(Lower(Owl(new WornLook { Animated = Own })));
        Assert.Equal(Starter, (string?)item["base"]);
        Assert.Equal("Invalid", (string?)item["fields"]!["equipment.slot"]);
        Assert.Equal("Owl Glider", (string?)item["displayName"]);
    }

    [Fact]
    public void A_late_tweak_cannot_turn_the_cosmetic_back_into_equipment()
    {
        var json = BlockJson.Parse<CosmeticBlock>("""
            { "name": "Owl", "slot": "glider", "look": { "like": "Tool_Glider_T3" },
              "tweak": { "equipment.slot": "Glider", "maxStackSize": 1 } }
            """);
        var mod = Blocks();
        var low = Compiler.Lower(mod, "owl", json).Low;
        Assert.Equal("Invalid", (string?)Item(low.Json)["fields"]!["equipment.slot"]);
        Assert.Null(low.Json["tweak"]!["equipment.slot"]);
        Assert.Equal(1, (int?)low.Json["tweak"]!["maxStackSize"]);
        low.RunAfterCommitForTests();
        Assert.Contains("tweak.equipment.slot", Assert.Single(mod.Warnings));
    }

    [Fact]
    public void Its_wing_is_written_as_a_glider_blocks_is()
    {
        var j = Lower(Owl(new WornLook { Animated = Own, Vfx = new VfxRef(Ember) }));
        var glider = Compiler.Lower(Blocks(), "owl", new ItemBlock
        {
            Name = "Owl Glider", Tool = new ToolBlock { Harvests = ToolClass.Glider }, Visual = new VisualBlock { Animated = Own, Vfx = new VfxRef(Ember) },
        }).Low.Json;
        Assert.True(JsonNode.DeepEquals(glider["templates"], j["templates"]), j.ToJsonString());
        Assert.True(JsonNode.DeepEquals(glider["wing"], j["wing"]), j.ToJsonString());
        Assert.Equal(Wing.ToString(), (string?)Item(j)["refs"]![Placed]);
        Assert.Null(j["worn"]);
    }

    [Fact]
    public void Json_and_csharp_say_the_same()
    {
        var json = BlockJson.Parse<CosmeticBlock>("""{ "name": "Owl Glider", "slot": "glider", "look": { "animated": { "model": "owl_wing" } } }""");
        Assert.Equal(ItemCompileGoldenTests.Text(Lower(Owl(new WornLook { Animated = Own }))), ItemCompileGoldenTests.Text(Lower(json)));
    }

    [Fact]
    public void Like_a_game_glider_takes_its_icon_and_its_wing_and_needs_no_mod_on_the_players_games()
    {
        var b = Owl(new WornLook { Like = Other });
        var j = Lower(b, "kiln");
        Assert.Equal(("item:" + Other, "item:" + Other), ((string?)j["itemParts"]!["model"], (string?)j["itemParts"]!["icon"]));
        var mod = Blocks("kiln");
        Assert.Empty(Ready(mod, b));
        Assert.Empty(mod.Warnings);
        var (section, entry, rules) = Assert.Single(mod.ReadyRules, r => r.Section == "itemdata");
        Assert.Equal(("itemdata", "look-test.owl", OtherWing.ToString()), (section, entry, (string?)rules[Placed]));
    }

    [Fact]
    public void A_glider_can_look_like_the_cosmetic_and_the_cosmetic_like_a_glider_of_the_mod()
    {
        var mod = Blocks();
        mod.Handles["owl"] = Compiler.Lower(mod, "owl", Owl(new WornLook { Animated = Own })).Handle;
        var real = Compiler.Lower(mod, "real", new ItemBlock { Name = "Real", Tool = new ToolBlock { Harvests = ToolClass.Glider }, Visual = new VisualBlock { Like = "owl" } });
        Assert.Equal(Wing.ToString(), (string?)Item(real.Low.Json)["refs"]![Placed]);
        mod.Handles["real"] = real.Handle;
        Assert.Equal(Wing.ToString(), (string?)Item(Compiler.Lower(mod, "second", Owl(new WornLook { Like = "real" })).Low.Json)["refs"]![Placed]);
    }

    [Fact]
    public void A_look_that_names_no_wing_is_refused_and_what_is_for_the_body_is_a_warning()
    {
        var e = Assert.Throws<BlockError>(() => Lower(Owl(new WornLook { Model = "item:" + Other })));
        Assert.Contains("animated", e.Message);
        var mod = Blocks();
        Compiler.Lower(mod, "owl", Owl(new WornLook { Animated = Own, Fits = Fit.Hood, Hides = [BodyPart.Hair] }) with { Dyes = true }).Low.RunAfterCommitForTests();
        Assert.Equal(["dyes", "look.fits", "look.hides"], new[] { "dyes", "look.fits", "look.hides" }.Where(f => mod.Warnings.Any(w => w.Contains(f, StringComparison.Ordinal))));
        Assert.Contains("clients", Assert.Throws<BlockError>(() => Lower(Owl(new WornLook { Animated = Own }), "kiln")).Message);
    }

    [Fact]
    public void A_wing_on_the_body_is_told_and_alone_refused()
    {
        var hat = new CosmeticBlock { Name = "Hat", Slot = CosmeticSlot.Head, Look = new WornLook { Animated = Own } };
        Assert.Contains("glider", Assert.Throws<BlockError>(() => Lower(hat)).Message);
        var mod = Blocks();
        Compiler.Lower(mod, "hat", hat with { Look = new WornLook { Animated = Own, Like = "Vanity_TX_Hunter_Boots" } }).Low.RunAfterCommitForTests();
        Assert.Contains("animated", Assert.Single(mod.Warnings));
        // a look by itself may be a wing: a cosmetic glider names it
        Compiler.Lower(Blocks(), "wing", new WornLook { Animated = Own });
    }

    [Fact]
    public void The_piece_brings_kilns_slot_and_fits_it_until_the_mods_blocks_go()
    {
        var mod = Blocks();
        Ready(mod, Owl(new WornLook { Animated = Own }));
        var item = new ItemId(BlockIds.Fnv(BlockIds.Derive(Mod, "item", "owl")));
        Assert.True(GliderSlots.IsGlider(item));
        mod.Reset();
        Assert.False(GliderSlots.IsGlider(item));
    }
}

// SPDX-License-Identifier: MIT
// A look with a model of the mod's own and no VFX (0.2.0-dev.33.28): a consumable (a potion, food), which the game holds in
// no hand, gets a visual template of its own with that model in the right hand, and the VfxComponent of the lit axe it
// starts from taken off, when the look says how it is carried ("carry", equipment.primaryAnimationSet; "None" is a way too).
// Without "carry" it is as in 33.27: a model made to lie on the ground doesn't turn up in a hand after an update. An item
// with a held entity of its own keeps it, a material is never in a hand (it has no equipment slot, and templates are few),
// and a look with no model of the mod's own is as it was.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class HeldModelTests
{
    private const string Mod = "horn-test";
    private const string Own = "6b696c6e-0000-4000-8000-00000000d0d0";
    private const string Ember = "85e60392-52e2-4488-8653-2d539c18c80c";

    private static JsonObject Lower(IBlock b)
    {
        var mod = new ModBlocks(Mod, 1) { ManifestClients = "mod" };
        // the status the food gives: a block of the mod, so the food can name it
        mod.Handles["sweet"] = Compiler.Lower(mod, "sweet", new StatusBlock { Name = "Sweet", Kind = StatusKind.Buff, Seconds = 300 }).Handle;
        return Compiler.Lower(mod, "horn", b).Low.Json;
    }

    private static ItemBlock Item(string json) => BlockJson.Parse<ItemBlock>(json);

    private static JsonObject? Held(JsonObject j) => j["templates"]?.AsArray().FirstOrDefault(t => (string)t!["name"]! == $"{Mod}.horn.held")?.AsObject();

    private static string? Visual(JsonObject j) => (string?)j["items"]![0]!["refs"]?["equipment.visualEntity"];

    private static string Look(string extra = "") => $$"""{ "model": "{{Own}}"{{extra}} }""";

    private static string Carried(string how = "None") => Look($", \"carry\": \"{how}\"");

    [Theory]
    [InlineData("""{ "name": "Horn", "onUse": [ { "heal": 1 } ], "visual": LOOK }""")]   // a potion of its own effects
    [InlineData("""{ "name": "Horn", "heals": 5, "visual": LOOK }""")]                     // a healing potion, another starter
    [InlineData("""{ "name": "Horn", "feeds": "sweet", "visual": LOOK }""")]               // food
    public void A_model_of_the_mods_own_is_in_the_hand_of_an_item_the_game_holds_in_no_hand(string block)
    {
        var j = Lower(Item(block.Replace("LOOK", Carried())));
        var t = Held(j);
        Assert.NotNull(t);
        Assert.Equal(BlockIds.Derive(Mod, "template", "horn.held").ToString(), (string)t["guid"]!);
        Assert.Equal("Visuals_Axe_02_Light", (string)t["base"]!);
        Assert.Equal(["VfxComponent", "VfxComponentResource"], t["removeComponents"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(Own, (string)t["fields"]!["ModelResource.model"]!);
        Assert.Equal((string)t["guid"]!, Visual(j));
        Assert.Equal($"{Mod}.horn.held", (string)j["held"]!["template"]!);
        // it still lies on the ground as itself
        Assert.Equal(Own, (string?)j["items"]![0]!["refs"]!["iconModel"]);
    }

    [Theory]
    [InlineData("""{ "name": "Horn", "onUse": [ { "heal": 1 } ], "visual": LOOK }""")]
    [InlineData("""{ "name": "Horn", "heals": 5, "visual": LOOK }""")]
    [InlineData("""{ "name": "Horn", "feeds": "sweet", "visual": LOOK }""")]
    public void Without_carry_it_stays_out_of_the_hand_as_before(string block)
    {
        var j = Lower(Item(block.Replace("LOOK", Look())));
        Assert.Null(Held(j));
        Assert.Null(Visual(j));
        Assert.Null(j["held"]);
    }

    [Fact]
    public void A_look_of_the_mods_own_blocks_says_carry_for_the_item_that_names_it()
    {
        var mod = new ModBlocks(Mod, 1) { ManifestClients = "mod" };
        mod.Handles["flask"] = Compiler.Lower(mod, "flask", new VisualBlock { Model = Own, Carry = CarryStyle.Wand }).Handle;
        var j = Compiler.Lower(mod, "horn", Item("""{ "name": "Horn", "heals": 5, "visual": "flask" }""")).Low.Json;
        Assert.NotNull(Held(j));
    }

    [Theory]
    [InlineData("""{ "name": "Horn", "tool": { "harvests": "wood" }, "visual": LOOK }""")]
    [InlineData("""{ "name": "Horn", "ammo": { }, "visual": LOOK }""")]
    [InlineData("""{ "name": "Horn", "kind": "watering-can", "visual": LOOK }""")]
    [InlineData("""{ "name": "Horn", "kind": "water-pouch", "visual": LOOK }""")]
    public void An_item_with_a_hand_of_its_own_keeps_it(string block)
    {
        var j = Lower(Item(block.Replace("LOOK", Carried())));
        Assert.Null(Held(j));
        Assert.Null(Visual(j));
    }

    [Fact]
    public void A_material_is_never_in_a_hand_and_takes_no_template()
    {
        var j = Lower(Item("""{ "name": "Horn", "visual": LOOK }""".Replace("LOOK", Carried())));
        Assert.Null(Held(j));
        Assert.Null(Visual(j));
    }

    [Fact]
    public void A_block_that_points_the_hand_at_a_template_itself_gets_none()
    {
        const string Theirs = "22222222-3333-4444-5555-666666666666";
        var j = Lower(Item("""{ "name": "Horn", "heals": 5, "visual": LOOK, "tweak": { "equipment.visualEntity": "THEIRS" } }"""
            .Replace("LOOK", Carried()).Replace("THEIRS", Theirs)));
        Assert.Null(Held(j));
    }

    [Fact]
    public void A_weapon_keeps_its_classes_hand_as_before()
    {
        var j = Lower(new WeaponBlock { Name = "Horn", Class = WeaponClass.Sword, Visual = new VisualBlock { Model = Own } });
        Assert.Null(Held(j));
        Assert.Null(Visual(j));
    }

    [Theory]
    [InlineData("""{ "carry": "None" }""")]
    [InlineData("""{ "carry": "None", "like": "Material_T2_CorruptedBoarTusk" }""")]
    [InlineData("""{ "carry": "None", "model": "item:Material_T1_Charcoal" }""")]
    [InlineData("""{ "carry": "None", "dropped": "Material_T1_Charcoal" }""")]
    [InlineData("""{ "carry": "None", "icon": "item:Material_T1_Charcoal" }""")]
    public void A_look_with_no_model_of_the_mods_own_makes_no_template(string look)
    {
        var j = Lower(Item("""{ "name": "Horn", "onUse": [ { "heal": 1 } ], "visual": LOOK }""".Replace("LOOK", look)));
        Assert.Null(Held(j));
        Assert.Null(Visual(j));
        Assert.Null(j["held"]);
    }

    [Fact]
    public void A_look_with_a_vfx_is_as_it_was()
    {
        var j = Lower(Item("""{ "name": "Horn", "onUse": [ { "heal": 1 } ], "visual": LOOK }""".Replace("LOOK", Look($", \"vfx\": \"{Ember}\""))));
        var t = Held(j)!;
        Assert.Null(t["removeComponents"]);
        Assert.Equal(Ember, (string)t["fields"]!["VfxComponentResource.vfx"]!);
        Assert.Equal((string)t["guid"]!, Visual(j));
    }

    [Fact]
    public void Carry_is_the_word_for_how_it_is_carried()
    {
        var j = Lower(Item("""{ "name": "Horn", "onUse": [ { "heal": 1 } ], "visual": LOOK }""".Replace("LOOK", Look(", \"carry\": \"GreatSword\""))));
        Assert.Equal("GreatSword", (string?)j["items"]![0]!["fields"]!["equipment.primaryAnimationSet"]);
        Assert.NotNull(Held(j));
        // without it the starter's way
        var plain = Lower(Item("""{ "name": "Horn", "onUse": [ { "heal": 1 } ], "visual": LOOK }""".Replace("LOOK", Look())));
        Assert.Null(plain["items"]![0]!["fields"]?["equipment.primaryAnimationSet"]);
    }

    [Fact]
    public void A_way_of_carrying_the_game_has_not_is_refused_with_the_ones_it_has()
    {
        var e = Assert.ThrowsAny<System.Text.Json.JsonException>(() => Item("""{ "name": "Horn", "heals": 5, "visual": { "carry": "Trumpet" } }"""));
        Assert.Contains("Trumpet", e.Message);
        Assert.Contains("GreatSword", e.Message);
    }
}

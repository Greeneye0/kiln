// SPDX-License-Identifier: MIT
// A glider's wing from its look, with no game: the wing's own template and what the item points at, a look like another glider's, what each wrong look is told,
// that a glider without a look compiles as before, and the checks at content ready over made-up rows (the game's own skeletons and graphs are named in
// docs/kiln/modding/models.md).
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("served seam")]
public sealed class GliderWingTests : IDisposable
{
    private const string Mod = "wing-test", Starter = "Tool_Glider_T1", Other = "Tool_Glider_T3", Placed = "equipment.placedEntity";
    private const string ModelField = "ModelResource.model", GraphField = "AnimationGraphResourceComponent2.animationGraph";
    private const string Ember = "85e60392-52e2-4488-8653-2d539c18c80c", Rigid = "6c1f0c5e-6a4b-4f0a-9c57-2d8f6b1a9e11";
    private static readonly Guid Wing = BlockIds.Derive(Mod, "template", "drake.wing");
    private static readonly Guid OtherTemplate = new("11111111-0000-4000-8000-0000000000a3"), OtherModel = new("11111111-0000-4000-8000-0000000000b3"),
        GameGraph = new("11111111-0000-4000-8000-0000000000c1"), Skeleton = new("11111111-0000-4000-8000-0000000000d1"), Strange = new("11111111-0000-4000-8000-0000000000d2");
    private static readonly AnimatedModel Own = new() { Model = "drake_wing" };

    private readonly (Func<Guid, string, bool> Served, Func<bool> Draws, Func<string, WingRow?> Read, Func<string, Guid> Graph, Func<Guid, string, Guid?> Skeleton) _was =
        (Compiler.Served, FurnitureMotion.Draws, Compiler.ReadWing, Compiler.WingGraphOf, Compiler.WingSkeleton);

    // everything is cooked, on a player's game, unless a test says otherwise
    public GliderWingTests()
    {
        Compiler.Served = (_, _) => true;
        FurnitureMotion.Draws = () => true;
        Compiler.ReadWing = _ => throw new InvalidOperationException("no test row");
        Compiler.WingGraphOf = _ => GameGraph;
        Compiler.WingSkeleton = (_, _) => Skeleton;
    }

    public void Dispose() => (Compiler.Served, FurnitureMotion.Draws, Compiler.ReadWing, Compiler.WingGraphOf, Compiler.WingSkeleton) = _was;

    private static ModBlocks Blocks(string clients = "mod") => new(Mod, 1) { ManifestClients = clients, ReadyHooked = true };
    private static ItemBlock Glider(VisualBlock? look) => new() { Name = "Drake", Tool = new ToolBlock { Harvests = ToolClass.Glider }, Visual = look is null ? null : (PartRef<VisualBlock>)look };
    private static JsonObject Lower(ItemBlock b, string clients = "mod") => Compiler.Lower(Blocks(clients), "drake", b).Low.Json;
    private static JsonObject Template(JsonObject j) => Assert.Single(j["templates"]!.AsArray())!.AsObject();
    private static string? PlacedOf(JsonObject j) => (string?)j["items"]![0]!["refs"]![Placed];
    private static string Model(string step) => BlockIds.Derive(Mod, "model", step).ToString();

    // Examine the rules added at content ready, separately from the block's ordinary item and tweak rules.
    private static List<string> Ready(ModBlocks mod, ItemBlock b)
    {
        Compiler.Lower(mod, "drake", b).Low.RunAfterCommitForTests();
        var problems = new List<string>();
        foreach (var check in mod.ReadyChecks.ToList()) check(problems.Add);
        return problems;
    }

    [Fact]
    public void A_glider_without_a_look_compiles_as_before()
    {
        var want = new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject
            {
                ["guid"] = BlockIds.Derive(Mod, "item", "drake").ToString(), ["name"] = "wing-test.drake", ["base"] = Starter, ["displayName"] = "Drake",
                ["description"] = "", ["fields"] = new JsonObject(), ["refs"] = new JsonObject()
            }),
            ["itemRules"] = new JsonObject()
        };
        var made = Lower(Glider(null));
        Assert.True(JsonNode.DeepEquals(want, made), made.ToJsonString());
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(null)));
        Assert.Empty(mod.ReadyChecks);
        Assert.Empty(mod.ReadyRules);
        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void An_own_model_makes_a_copy_of_the_starters_wing_and_the_item_places_it()
    {
        var j = Lower(Glider(new VisualBlock { Animated = Own }));
        var t = Template(j);
        Assert.Equal("wing-test.drake.wing", (string?)t["name"]);
        Assert.Equal(Wing.ToString(), (string?)t["guid"]);
        Assert.Equal("item:" + Starter, (string?)t["base"]);
        // the model, and nothing else: the starter's graph, its trail and its flight stay
        Assert.Equal(Model("drake_wing"), (string?)Assert.Single(t["fields"]!.AsObject()).Value);
        Assert.NotNull(t["fields"]![ModelField]);
        Assert.Null(t["addComponents"]);
        Assert.Null(t["removeComponents"]);
        Assert.Equal(Wing.ToString(), PlacedOf(j));
        // a glider is not held
        Assert.Null(j["items"]![0]!["refs"]!["equipment.visualEntity"]);
        Assert.Null(j["animatedHeld"]);
        Assert.Null(j["held"]);
        Assert.True((bool)j["wing"]!["cooked"]!);
    }

    [Fact]
    public void A_graph_of_its_own_replaces_the_starters()
    {
        var fields = Template(Lower(Glider(new VisualBlock { Animated = Own with { Graph = "drake_glide" } })))["fields"]!;
        Assert.Equal(Model("drake_wing"), (string?)fields[ModelField]);
        Assert.Equal(BlockIds.Derive(Mod, "graph", "drake_glide").ToString(), (string?)fields[GraphField]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Where_a_file_is_not_cooked_the_same_template_keeps_the_starters_wing(bool model, bool graph)
    {
        Compiler.Served = (_, type) => type.Contains("AnimationGraph") ? graph : model;
        var look = new VisualBlock { Animated = Own with { Graph = "drake_glide" } };
        var j = Lower(Glider(look));
        Assert.Empty(Template(j)["fields"]!.AsObject());
        Assert.Equal(Wing.ToString(), (string?)Template(j)["guid"]);
        Assert.Equal(Wing.ToString(), PlacedOf(j));
        Assert.False((bool)j["wing"]!["cooked"]!);
        // and nothing is said about it: a dedicated server is always such a machine
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(look)));
        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void Each_machine_keeps_its_own_model_and_graph()
    {
        var marks = Lower(Glider(new VisualBlock { Animated = Own }))["wing"]!["machineLocal"]!.AsArray();
        Assert.Equal(Compiler.MachineLocalPaths, marks.Select(m => (string)m!["field"]!));
        Assert.All(marks, m => Assert.Equal(Wing.ToString(), (string?)m!["template"]));
    }

    [Fact]
    public void Json_and_csharp_say_the_same()
    {
        var json = BlockJson.Parse<ItemBlock>($$"""
            { "name": "Drake", "tool": { "harvests": "glider" }, "visual": { "animated": { "model": "drake_wing" }, "vfx": { "name": "{{Ember}}", "offset": [0, 0.5, 0] } } }
            """);
        var cs = Glider(new VisualBlock { Animated = Own, Vfx = new VfxRef(Ember) { Offset = new Vector3(0, 0.5f, 0) } });
        Assert.Equal(ItemCompileGoldenTests.Text(Lower(cs)), ItemCompileGoldenTests.Text(Lower(json)));
    }

    [Fact]
    public void Wrong_animated_looks_are_refused_by_field()
    {
        string Field(AnimatedModel a) => Assert.Throws<BlockError>(() => Lower(Glider(new VisualBlock { Animated = a }))).Field;
        Assert.Equal("visual.animated", Field(new AnimatedModel()));
        Assert.Equal("visual.animated.model", Field(new AnimatedModel { Graph = "g" }));
        Assert.Equal("visual.animated.model", Field(new AnimatedModel { Model = "models/wing.glb" }));
        Assert.Equal("visual.animated.leftModel", Field(Own with { LeftModel = "l", LeftGraph = "lg" }));
        Assert.Contains("clients", Assert.Throws<BlockError>(() => Lower(Glider(new VisualBlock { Animated = Own }), "kiln")).Message);
    }

    [Fact]
    public void What_a_hand_holds_still_needs_a_graph()
    {
        var look = new VisualBlock { Animated = Own };
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(Blocks(), "blade", new WeaponBlock { Name = "Blade", Class = WeaponClass.Sword, Visual = look }));
        Assert.Equal("visual.animated.graph", e.Field);
        e = Assert.Throws<BlockError>(() => Compiler.Lower(Blocks(), "pick", new ItemBlock { Name = "Pick", Tool = new ToolBlock { Harvests = ToolClass.Pickaxe }, Visual = look }));
        Assert.Equal("visual.animated.graph", e.Field);
    }

    // ---- Model: the thing on the ground, with a warning ----

    [Fact]
    public void A_plain_model_changes_no_wing_and_the_warning_names_animated()
    {
        var look = new VisualBlock { Model = Rigid };
        var j = Lower(Glider(look));
        Assert.Null(j["templates"]);
        Assert.Null(PlacedOf(j));
        Assert.Null(j["wing"]);
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(look)));
        var text = Assert.Single(mod.Warnings);
        Assert.Contains("visual.model", text);
        Assert.Contains("animated.model", text);
        Assert.Contains("on the ground", text);
        // beside animated it is what lies on the ground, as with a weapon: nothing to say
        mod = Blocks();
        Assert.Empty(Ready(mod, Glider(look with { Animated = Own })));
        Assert.Empty(mod.Warnings);
    }

    // ---- Like ----

    [Fact]
    public void A_look_like_a_mods_glider_points_at_that_wing_without_a_copy()
    {
        var mod = Blocks();
        mod.Handles["first"] = Compiler.Lower(mod, "first", Glider(new VisualBlock { Animated = Own })).Handle;
        var j = Compiler.Lower(mod, "drake", Glider(new VisualBlock { Like = "first" })).Low.Json;
        Assert.Null(j["templates"]);
        Assert.Equal(BlockIds.Derive(Mod, "template", "first.wing").ToString(), PlacedOf(j));
    }

    [Fact]
    public void A_look_like_a_game_glider_points_at_its_wing_when_the_game_is_there()
    {
        Compiler.ReadWing = item => item == Other ? new WingRow(true, OtherTemplate, OtherModel, GameGraph) : null;
        var b = Glider(new VisualBlock { Like = Other });
        Assert.Null(Lower(b)["templates"]);
        var mod = Blocks();
        Assert.Empty(Ready(mod, b));
        Assert.Empty(mod.Warnings);
        var (section, entry, rules) = Assert.Single(mod.ReadyRules);
        Assert.Equal(("itemdata", "wing-test.drake"), (section, entry));
        Assert.Equal(OtherTemplate.ToString(), (string?)Assert.Single(rules).Value);
        Assert.NotNull(rules[Placed]);
        // a glider of the mod's own that looks like a game glider passes that on
        mod.Handles["drake"] = Compiler.Lower(mod, "drake", b).Handle;
        Assert.Equal(Other, (string?)Compiler.Lower(mod, "second", Glider(new VisualBlock { Like = "drake" })).Low.Json["wingLike"]);
    }

    [Fact]
    public void A_look_like_the_starter_changes_no_wing()
    {
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Like = Starter })));
        Assert.Empty(mod.ReadyRules);
        Assert.Empty(mod.Warnings);
    }

    [Fact]
    public void A_look_like_something_that_is_no_glider_keeps_the_wing_and_says_so()
    {
        // a game item: only the running game knows
        Compiler.ReadWing = _ => new WingRow(false, Guid.Empty, Guid.Empty, Guid.Empty);
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Like = "Weapon_T1_1H_Axe_01" })));
        Assert.Empty(mod.ReadyRules);
        Assert.Contains("is no glider", Assert.Single(mod.Warnings));
        // a block of the mod
        mod = Blocks();
        mod.Handles["ore"] = Compiler.Lower(mod, "ore", new ItemBlock { Name = "Ore" }).Handle;
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Like = "ore" })));
        Assert.Empty(mod.ReadyRules);
        Assert.Contains("is no glider", Assert.Single(mod.Warnings));
    }

    [Fact]
    public void An_item_the_game_does_not_have_is_an_error_that_names_the_field()
    {
        Compiler.ReadWing = _ => null;
        var mod = Blocks();
        Assert.Contains("visual.like", Assert.Single(Ready(mod, Glider(new VisualBlock { Like = "Tool_Glider_T9" }))));
        Assert.Empty(mod.ReadyRules);
    }

    [Fact]
    public void With_a_model_of_its_own_like_is_for_the_icon_and_the_ground()
    {
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Like = Other, Animated = Own })));   // ReadWing is not asked: it would be an error here
        Assert.Empty(mod.ReadyRules);
        Assert.Equal("item:" + Starter, (string?)Template(Lower(Glider(new VisualBlock { Like = Other, Animated = Own })))["base"]);
    }

    // ---- Vfx ----

    [Fact]
    public void An_effect_sits_on_a_copy_of_the_wing()
    {
        var j = Lower(Glider(new VisualBlock { Vfx = new VfxRef(Ember) { Offset = new Vector3(0, 0.5f, 0) } }));
        var t = Template(j);
        Assert.Equal("wing-test.drake.wing", (string?)t["name"]);
        Assert.Equal(["VfxComponent", "VfxComponentResource"], t["addComponents"]!.AsArray().Select(x => (string)x!).Distinct());
        var fields = t["fields"]!;
        Assert.Equal(Ember, (string?)fields["VfxComponentResource.vfx"]);
        Assert.Equal("Root", (string?)fields["VfxComponent.slot"]);
        Assert.Equal(1, (int?)fields["VfxComponent.attachmentOffset.orientationOffset.w"]);
        Assert.Null(fields[ModelField]);   // the starter's wing stays
        Assert.Null(j["held"]);
        Assert.Equal(Wing.ToString(), PlacedOf(j));
    }

    [Theory]
    [InlineData("Tool_Glider_T1")]
    [InlineData("Tool_Glider_T2")]
    [InlineData(Other)]
    [InlineData("Tool_Glider_T4_REWARD")]
    public void An_effect_on_a_game_glider_keeps_its_whole_wing_including_tier_and_sound(string source)
    {
        var b = Glider(new VisualBlock { Like = source, Vfx = new VfxRef(Ember) });
        var template = Template(Lower(b));
        Assert.Equal("item:" + source, (string?)template["base"]);
        Assert.Equal(Ember, (string?)template["fields"]!["VfxComponentResource.vfx"]);
        var mod = Blocks();
        Assert.Empty(Ready(mod, b));
        Assert.Empty(mod.ReadyRules);
    }

    [Fact]
    public void An_unrecognized_item_is_checked_before_using_its_model_and_graph()
    {
        Compiler.ReadWing = _ => new WingRow(true, OtherTemplate, OtherModel, GameGraph);
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Like = "Tool_Glider_New", Vfx = new VfxRef(Ember) })));
        var (section, entry, rules) = Assert.Single(mod.ReadyRules);
        Assert.Equal(("templates", "wing-test.drake.wing"), (section, entry));
        Assert.Equal((OtherModel.ToString(), GameGraph.ToString()), ((string?)rules[ModelField], (string?)rules[GraphField]));
    }

    // ---- the block's own tweak ----

    [Fact]
    public void The_blocks_own_tweak_wins_over_its_look()
    {
        Compiler.ReadWing = _ => new WingRow(true, OtherTemplate, OtherModel, GameGraph);
        ItemBlock Tweaked(string look) => BlockJson.Parse<ItemBlock>($$"""
            { "name": "Drake", "tool": { "harvests": "glider" }, "visual": {{look}}, "tweak": { "equipment.placedEntity": "{{Rigid}}" } }
            """);
        // a mod that set the wing by hand is told nothing about its model, and no late rule goes over its own
        var mod = Blocks();
        Assert.Empty(Ready(mod, Tweaked($$"""{ "model": "{{Rigid}}", "like": "{{Other}}" }""")));
        Assert.Empty(mod.Warnings);
        Assert.Empty(mod.ReadyRules);
        mod.Handles["drake"] = Compiler.Lower(mod, "drake", Tweaked("""{ "animated": { "model": "drake_wing" } }""")).Handle;
        // and a glider that looks like it shows the tweak's wing
        Assert.Equal(Rigid, PlacedOf(Compiler.Lower(mod, "second", Glider(new VisualBlock { Like = "drake" })).Low.Json));
    }

    // ---- the skeleton ----

    [Fact]
    public void A_model_on_another_skeleton_is_a_warning_that_names_the_one_to_use()
    {
        Compiler.WingSkeleton = (g, _) => g == GameGraph ? Skeleton : Strange;
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Animated = Own })));   // a warning, never an error: the block stays
        var text = Assert.Single(mod.Warnings);
        Assert.Contains("visual.animated.model", text);
        Assert.Contains("drake_wing", text);
        Assert.Contains(Strange.ToString(), text);
        Assert.Contains(Skeleton.ToString(), text);
        Assert.Contains("keen::ModelHierarchyResource", text);
        // a model without bones
        Compiler.WingSkeleton = (g, _) => g == GameGraph ? Skeleton : Guid.Empty;
        mod = Blocks();
        Ready(mod, Glider(new VisualBlock { Animated = Own }));
        Assert.Contains("has no skeleton", Assert.Single(mod.Warnings));
    }

    [Fact]
    public void A_graph_of_its_own_is_the_one_compared()
    {
        var own = BlockIds.Derive(Mod, "graph", "drake_glide");
        Compiler.WingGraphOf = _ => throw new KeyNotFoundException("the starter's graph is not asked");
        Compiler.WingSkeleton = (g, type) => type.Contains("AnimationGraph") && g != own ? throw new KeyNotFoundException() : Strange;
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Animated = Own with { Graph = "drake_glide" } })));
        Assert.Empty(mod.Warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_server_and_a_skeleton_that_cannot_be_read_say_nothing(bool client)
    {
        FurnitureMotion.Draws = () => client;
        Compiler.WingSkeleton = client ? (_, _) => null : (g, _) => g == GameGraph ? Skeleton : Strange;
        var mod = Blocks();
        Assert.Empty(Ready(mod, Glider(new VisualBlock { Animated = Own })));
        Assert.Empty(mod.Warnings);
    }
}

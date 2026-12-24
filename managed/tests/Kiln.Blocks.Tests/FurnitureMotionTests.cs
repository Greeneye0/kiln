// SPDX-License-Identifier: MIT
// A chest whose lid opens and a door that swings with a model and an animation of the mod's own (VisualBlock.Animated; World/FurnitureMotion.cs): what the block
// lowers to, that the model and the graph go on the placed template together or not at all, and every way a set does not fit, by the words its author reads. Real
// cooked graphs, made-up game data (FurnitureTestKit.cs). Nothing here shows that a player sees the lid open or bumps into the door: that needs the game.
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class FurnitureMotionTests
{
    private const string ModelField = FurnitureMotion.ModelField, GraphField = FurnitureMotion.GraphField;

    // ---- a set that fits ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_chest_shows_its_own_lid_once_content_is_ready()
    {
        using var w = new FurnitureWorld();
        var (json, motion) = w.Define("chest", FurnitureWorld.Chest());
        // until then the template is the whole game chest: its definition names neither of the two
        var fields = json["templates"]![0]!["fields"]!.AsObject();
        Assert.False(fields.ContainsKey(ModelField));
        Assert.False(fields.ContainsKey(GraphField));
        Assert.True(w.Static("chest"));
        Assert.Equal(FurnitureWorld.Id("graph", "chestLid").ToString(), (string)json["furniture"]!["animated"]!["graph"]!);
        Assert.True((bool)json["furniture"]!["animated"]!["machineLocal"]!);

        w.Ready();
        Assert.True(motion!.Working);
        Assert.True(w.Shows("chest", FurnitureWorld.Lid));
        Assert.Empty(w.Blocks.Errors);
        // one entry brought both
        var first = w.Applied.First(d => d["templates"]?[w.Template("chest")] != null)["templates"]![w.Template("chest")]!.AsObject();
        Assert.Equal([ModelField, GraphField], first.Select(f => f.Key));
    }

    [Theory]
    [InlineData("door")]
    [InlineData("gate")]
    public void A_door_swings_both_ways_with_its_own_graph(string kind)
    {
        using var w = new FurnitureWorld();
        var look = kind == "gate" ? FurnitureWorld.Gate : FurnitureWorld.Swing;
        var (json, motion) = w.Define(kind, FurnitureWorld.Door(look), kind == "gate" ? FurnitureWorld.GameDoor with { Leaves = ["FootL", "FootR"] } : null);
        Assert.False((bool)json["furniture"]!["animated"]!["machineLocal"]!);
        w.Ready();
        Assert.Null(motion!.Problem);
        Assert.True(w.Shows(kind, look));
        Assert.Equal(["back", "front"], motion.Cook!.Ways.Keys.Order());
        Assert.Equal((LidBlock.Shut, LidBlock.Open, Compiler.DoorSwingBack), (motion.Cook.Shut, motion.Cook.Ways["front"], motion.Cook.Ways["back"]));
    }

    [Fact]
    public void A_door_that_opens_one_way_needs_only_that_ways_states()
    {
        using var w = new FurnitureWorld();
        w.Edit("doorSwing.graph.json", o => o["furniture"]!["ways"]!.AsObject().Remove("back"));
        var front = new Dictionary<string, Guid> { ["shut"] = LidBlock.Shut, ["front"] = LidBlock.Open, ["back"] = LidBlock.Open };
        w.Define("door", FurnitureWorld.Door(), FurnitureWorld.GameDoor with { States = front });
        w.Define("other", FurnitureWorld.Door());
        w.Ready();
        Assert.True(w.Shows("door", FurnitureWorld.Swing));
        Assert.True(w.Static("other"));
        Assert.Contains("used from its back it plays \"back\", which the graph doorSwing does not have: add it to furniture, or say \"opens\": \"front\" on the door", Assert.Single(w.Blocks.Errors));
    }

    [Fact]
    public void The_game_keeps_the_rules_of_the_door_and_the_chest()
    {
        // the way it opens, who may use it, the slots and the loot are lowered as without a look of its own
        using var w = new FurnitureWorld();
        static string Parts(JsonObject j)
        {
            var o = j.DeepClone().AsObject();
            o["furniture"]!.AsObject().Remove("animated");
            o["furniture"]!.AsObject().Remove("lid");
            return o.ToJsonString();
        }
        var chest = new ContainerBlock { Name = "Chest", Slots = 12, AreaDeposit = false };
        Assert.Equal(Parts(Compiler.Lower(w.Blocks, "chest", chest with { Visual = new VisualBlock() }).Low.Json),
            Parts(Compiler.Lower(w.Blocks, "chest", chest with { Visual = new VisualBlock { Animated = FurnitureWorld.Lid } }).Low.Json));
        var door = new DoorBlock { Name = "Door", Opens = DoorSide.Front, Sides = DoorSide.Back };
        Assert.Equal(Parts(Compiler.Lower(w.Blocks, "door", door with { Visual = new VisualBlock() }).Low.Json),
            Parts(Compiler.Lower(w.Blocks, "door", door with { Visual = new VisualBlock { Animated = FurnitureWorld.Swing } }).Low.Json));
    }

    [Fact]
    public void A_chest_keeps_its_pair_to_itself_and_a_doors_goes_to_the_players_games()
    {
        using var w = new FurnitureWorld();
        var chest = w.Define("chest", FurnitureWorld.Chest()).Motion!;
        var door = w.Define("door", FurnitureWorld.Door()).Motion!;
        var state = new JsonObject { ["templates"] = new JsonObject
        {
            [chest.Guid.ToString()] = new JsonObject { ["@name"] = chest.Template, [ModelField] = "m", [GraphField] = "g", ["LifeTime.lifeTime"] = 5 },
            [door.Guid.ToString()] = new JsonObject { ["@name"] = door.Template, [ModelField] = "m", [GraphField] = "g" },
        } };
        var sent = JsonNode.Parse(ContentSync.WithoutMachineLocal(state.ToJsonString(), ContentSync.MachineLocal(), out _))!["templates"]!;
        Assert.Equal(["@name", "LifeTime.lifeTime"], sent[chest.Guid.ToString()]!.AsObject().Select(f => f.Key));
        Assert.Equal(["@name", ModelField, GraphField], sent[door.Guid.ToString()]!.AsObject().Select(f => f.Key));
    }

    [Theory]
    [InlineData(ModelField)]  // there the chest has a rigid model still
    [InlineData(GraphField)]  // there its lid has a graph of the game's
    public void A_chest_takes_no_half_of_a_pair_from_a_server_with_another_version_of_the_mod(string sent)
    {
        using var w = new FurnitureWorld();
        var chest = w.Define("chest", FurnitureWorld.Chest()).Motion!;
        var (id, marks) = (chest.Guid.ToString(), ContentSync.MachineLocal());
        JsonObject Server() => new() { ["templates"] = new JsonObject { [id] = new JsonObject { ["@name"] = chest.Template, [sent] = Guid.NewGuid().ToString(), ["LifeTime.lifeTime"] = 5 } } };
        var mine = new JsonObject { ["templates"] = new JsonObject { [id] = new JsonObject { ["@name"] = chest.Template, [ModelField] = "m", [GraphField] = "g" } } };
        // taken as it comes, the server's one goes over this game's own and the other stays: half a pair
        var taken = Server();
        Assert.Equal(0, ContentSync.AddResets(taken, mine, marks));
        Assert.Equal(["@name", sent, "LifeTime.lifeTime"], taken["templates"]![id]!.AsObject().Select(f => f.Key));
        var server = Server();
        Assert.Equal(1, ContentSync.RemoveMachineLocal(server, marks));
        Assert.Equal(0, ContentSync.AddResets(server, mine, marks));
        Assert.Equal(["@name", "LifeTime.lifeTime"], server["templates"]![id]!.AsObject().Select(f => f.Key));
    }

    // ---- looks shared between blocks ---------------------------------------------------------------------------------

    [Fact]
    public void A_block_that_looks_like_one_moves_as_it_does()
    {
        using var w = new FurnitureWorld();
        w.Define("chest", FurnitureWorld.Chest());
        var (json, motion) = w.Define("small", new ContainerBlock { Name = "Small", Slots = 4, Visual = new VisualBlock { Like = "chest" } });
        Assert.Equal(w.Template("chest"), (string)json["templates"]![0]!["base"]!);
        Assert.Equal((FurnitureWorld.Id("model", "chestBox"), FurnitureWorld.Id("graph", "chestLid")), (motion!.Model.Guid, motion.Graph.Guid));
        w.Ready();
        Assert.True(w.Shows("small", FurnitureWorld.Lid));
    }

    public static TheoryData<string, string?> Own => new()
    {
        { "clients", "its mod does not say \"clients\": \"mod\"" },
        { "still", "lid.moves is false" },
        { "graph", "lid.graph names another graph" },
        { "states", "lid names other states" },
        { "tweak", $"tweakPlaced sets {GraphField}" },
        { "model", null },
    };

    // The other block got its pair in an update of its mod. This one was there before, stands in players' worlds and says what it always said: it stays a block.
    [Theory]
    [MemberData(nameof(Own))]
    public void A_block_that_looks_like_one_and_says_something_of_its_own_keeps_that(string how, string? why)
    {
        using var w = new FurnitureWorld();
        w.Define("chest", FurnitureWorld.Chest());
        var mine = Guid.NewGuid();
        var like = new ContainerBlock { Name = "Small", Slots = 4, Visual = new VisualBlock { Like = "chest" } };
        if (how == "clients") w.Blocks.ManifestClients = "kiln";
        var (json, motion) = w.Define("small", how switch
        {
            "still" => like with { Lid = new LidBlock { Moves = false } },
            "graph" => like with { Lid = new LidBlock { Graph = mine } },
            "states" => like with { Lid = new LidBlock { OpenState = mine } },
            "tweak" => BlockJson.Parse<ContainerBlock>($$"""{ "name": "Small", "slots": 4, "visual": { "like": "chest" }, "tweakPlaced": { "{{GraphField}}": "{{mine}}" } }"""),
            "model" => like with { Visual = new VisualBlock { Like = "chest", Model = mine.ToString() } },
            _ => like,
        });
        Assert.Null(motion);
        Assert.False(json["furniture"]!.AsObject().ContainsKey("animated"));
        var placed = json["templates"]![0]!;
        Assert.Equal(w.Template("chest"), (string)placed["base"]!);
        Assert.Equal(how == "model" ? mine.ToString() : null, (string?)placed["fields"]![ModelField]);
        Assert.Equal(how == "graph" ? mine.ToString() : null, (string?)placed["fields"]![GraphField]);
        w.Ready();
        Assert.True(w.Static("small"));
        Assert.True(w.Shows("chest", FurnitureWorld.Lid));
        Assert.Empty(w.Blocks.Errors);
        if (why == null) Assert.Empty(w.Blocks.Warnings);
        else Assert.Contains($"visual.like: it does not take the model and the animation of furniture-fixture:chest, as {why}", Assert.Single(w.Blocks.Warnings));
    }

    [Fact]
    public void A_door_made_from_one_that_shows_the_pair_is_not_compared_with_it_again()
    {
        using var w = new FurnitureWorld();
        w.Define("door", FurnitureWorld.Door());
        w.Define("second", new DoorBlock { Name = "Second", Visual = new VisualBlock { Like = "door" } },
            FurnitureWorld.GameDoor with { Model = FurnitureWorld.Id("model", "doorPanel"), Graph = FurnitureWorld.Id("graph", "doorSwing") });
        w.Rest = (graph, slot) => graph == FurnitureWorld.GameGraph ? (FurnitureWorld.GameLeaf(slot), "") : (null, "no such graph of the game's");
        w.Ready();
        Assert.True(w.Shows("second", FurnitureWorld.Swing));
        Assert.DoesNotContain(w.Log, l => l.Contains("could not be read"));
    }

    [Fact]
    public void A_look_of_another_mod_is_that_mods_cook()
    {
        using var w = new FurnitureWorld(mod: "furniture-borrower");
        var other = FurnitureWorld.Other("furniture-lender");
        try
        {
            other.Handles["oak"] = new BlockHandle<VisualBlock>(other.Id, "oak", Guid.NewGuid(), "oak", new VisualBlock { Animated = FurnitureWorld.Lid });
            var motion = w.Define("chest", new ContainerBlock { Name = "Chest", Visual = "furniture-lender:oak" }).Motion!;
            Assert.Equal("furniture-lender", motion.Owner);
            Assert.Equal(BlockIds.Derive("furniture-lender", "graph", "chestLid"), motion.Graph.Guid);
            // that mod has no folder on this machine, so there is nothing to show
            Assert.Equal("the mod furniture-lender is not loaded", motion.Problem);
        }
        finally { other.Reset(); }
    }

    // ---- what the block itself says wrong ----------------------------------------------------------------------------

    private static BlockError Refused<T>(T b) where T : class, IBlock
    {
        using var w = new FurnitureWorld();
        return Assert.Throws<BlockError>(() => Compiler.Lower(w.Blocks, "thing", b));
    }

    [Fact]
    public void A_block_that_contradicts_its_look_is_refused_by_field()
    {
        Assert.Equal("lid.moves", Refused(FurnitureWorld.Chest() with { Lid = new LidBlock { Moves = false } }).Field);
        Assert.Equal("lid.graph", Refused(FurnitureWorld.Chest() with { Lid = new LidBlock { Graph = Guid.NewGuid() } }).Field);
        Assert.Equal("lid.openState", Refused(FurnitureWorld.Chest() with { Lid = new LidBlock { OpenState = Guid.NewGuid() } }).Field);
        Assert.Equal("lid.shutState", Refused(FurnitureWorld.Chest() with { Lid = new LidBlock { ShutState = Guid.NewGuid() } }).Field);
        Assert.Equal("visual.animated.model", Refused(FurnitureWorld.Chest(new AnimatedModel { Graph = "chestLid" })).Field);
        Assert.Equal("visual.animated.graph", Refused(FurnitureWorld.Door(new AnimatedModel { Model = "doorPanel" })).Field);
        Assert.Equal("visual.animated.leftModel", Refused(FurnitureWorld.Door(FurnitureWorld.Swing with { LeftModel = "a", LeftGraph = "b" })).Field);
        foreach (var field in new[] { ModelField, GraphField })
            Assert.Equal("tweakPlaced", Refused(BlockJson.Parse<DoorBlock>($$"""{ "name": "Door", "visual": { "animated": { "model": "doorPanel", "graph": "doorSwing" } }, "tweakPlaced": { "{{field}}": "{{Guid.NewGuid()}}" } }""")).Field);
    }

    [Fact]
    public void The_same_graph_and_states_written_out_are_taken()
    {
        using var w = new FurnitureWorld();
        var lid = new LidBlock { Graph = FurnitureWorld.Id("graph", "chestLid"), OpenState = LidBlock.Open, ShutState = LidBlock.Shut };
        w.Define("chest", FurnitureWorld.Chest() with { Lid = lid });
        w.Ready();
        Assert.True(w.Shows("chest", FurnitureWorld.Lid));
    }

    // ---- files that do not go together -------------------------------------------------------------------------------

    public static TheoryData<string, string> Broken => new()
    {
        { "no graph", "the graph doorSwing is not cooked (run kiln cook)" },
        { "graph without states", "the graph doorSwing has no closed and open states of a door: give its graph step in assets/cook.json \"furniture\"" },
        { "newer cook", "the graph doorSwing was cooked by another version of Kiln (format 2, this Kiln reads 1): run kiln cook" },
        { "half a sidecar", "the graph doorSwing was cooked by another version of Kiln" },
        { "a lid's graph", "the graph doorSwing is a lid's, and this is a door: its graph step says which in furniture.kind" },
        { "no skeleton", "the skeleton of the graph doorSwing is not there" },
        { "no clip", "the clip door-pull of the graph doorSwing is not there" },
        { "another clip", "the clip door-pull is not the one the graph doorSwing was cooked with: run kiln cook" },
        { "no model", "the model doorPanel is not cooked (run kiln cook)" },
        { "rigid model", "the model doorPanel has no skeleton: give its model step in assets/cook.json the \"skeleton\" its graph moves" },
        { "another skeleton", "the model doorPanel and the graph doorSwing have different skeletons: name the same one in both steps of assets/cook.json" },
        { "older model", "the model doorPanel was cooked for another version of its skeleton: run kiln cook" },
        { "no json", "its cooked files could not be read" },
        { "odd guid", "its cooked files could not be read" },
        { "odd joints", "its cooked files could not be read" },
        { "odd skeleton", "its cooked files could not be read" },
    };

    private static void Break(FurnitureWorld w, string how)
    {
        Guid Part(string role) => Guid.Parse((string)w.Sidecar("doorSwing.graph.json")["furniture"]!["resources"]!.AsArray().Single(r => (string)r!["role"]! == role)!["guid"]!);
        switch (how)
        {
            case "no graph": File.Delete(w.Cooked("doorSwing.graph.json")); break;
            case "graph without states": w.Edit("doorSwing.graph.json", o => o.Remove("furniture")); break;
            case "newer cook": w.Edit("doorSwing.graph.json", o => o["furniture"]!["format"] = 2); break;
            case "half a sidecar": w.Edit("doorSwing.graph.json", o => o["furniture"]!.AsObject().Remove("leaf")); break;
            case "a lid's graph": w.Edit("doorSwing.graph.json", o => o["furniture"]!["kind"] = "lid"); break;
            case "no skeleton": w.Unserved.Add(Part("skeleton")); break;
            case "no clip": w.Unserved.Add(Part("clip door-pull")); break;
            case "another clip": File.WriteAllBytes(w.Cooked("clip_door-pull.bin"), [1, 2, 3]); break;
            case "no model": w.Unserved.Add(FurnitureWorld.Id("model", "doorPanel")); break;
            case "rigid model": File.Delete(w.Cooked("doorPanel.model.json")); break;
            case "another skeleton": w.Skinned("doorPanel", "gateRig", 0, 1, 2); break;
            case "older model": w.Skinned("doorPanel", "doorRig", 0, 1, 2, 3); break;
            case "no json": File.WriteAllText(w.Cooked("doorSwing.graph.json"), "{"); break;
            case "odd guid": w.Edit("doorSwing.graph.json", o => o["guid"] = 5); break;
            case "odd joints": w.Edit("doorPanel.model.json", o => o["joints"] = new JsonArray("Hinge")); break;
            case "odd skeleton": w.Edit("doorPanel.model.json", o => o["skeleton"] = new JsonObject()); break;
            default: throw new ArgumentException(how);
        }
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public void Files_that_do_not_go_together_leave_the_games_door(string how, string why)
    {
        using var w = new FurnitureWorld();
        Break(w, how);
        var (json, motion) = w.Define("door", FurnitureWorld.Door());
        w.Define("chest", FurnitureWorld.Chest());
        w.Ready();
        Assert.True(w.Static("door"));
        Assert.False(motion!.Working);
        var said = Assert.Single(w.Blocks.Errors);
        Assert.StartsWith("block door, visual.animated: " + why, said);
        Assert.EndsWith($". Until then it looks and moves as {(string)json["furniture"]!["starter"]!}", said);
        // the mod's other block is not touched by it, and the door is still a block
        Assert.True(w.Shows("chest", FurnitureWorld.Lid));
        Assert.True(w.Blocks.Handles.ContainsKey("door"));
        Assert.DoesNotContain(w.Applied, d => d["templates"]?[w.Template("door")] != null);
    }

    [Fact]
    public void A_cook_that_is_put_right_shows_the_door_at_the_next_load()
    {
        using var w = new FurnitureWorld();
        var kept = w.Sidecar("doorSwing.graph.json").ToJsonString();
        Break(w, "no graph");
        w.Define("door", FurnitureWorld.Door());
        w.Ready();
        Assert.True(w.Static("door"));
        w.Blocks.Reset();
        File.WriteAllText(w.Cooked("doorSwing.graph.json"), kept);
        w.Define("door", FurnitureWorld.Door());
        w.Ready();
        Assert.True(w.Shows("door", FurnitureWorld.Swing));
    }

    // ---- a dedicated server ------------------------------------------------------------------------------------------

    [Fact]
    public void A_server_moves_the_door_without_a_model_of_its_own()
    {
        using var w = new FurnitureWorld(client: false);
        File.Delete(w.Cooked("doorPanel.model.json"));
        var motion = w.Define("door", FurnitureWorld.Door()).Motion!;
        w.Ready();
        Assert.Null(motion.Problem);
        Assert.True(w.Shows("door", FurnitureWorld.Swing));
    }

    [Fact]
    public void A_server_whose_mod_never_cooked_the_model_keeps_the_games_door()
    {
        using var w = new FurnitureWorld(client: false);
        w.Entries(e => e.Remove(e.Single(x => (string?)x!["guid"] == FurnitureWorld.Id("model", "doorPanel").ToString())));
        w.Define("door", FurnitureWorld.Door());
        w.Ready();
        Assert.True(w.Static("door"));
        Assert.Contains("the model doorPanel is not in assets/assets.json (run kiln cook)", Assert.Single(w.Blocks.Errors));
    }

    [Fact]
    public void A_server_has_nothing_to_show_of_a_lid_and_nothing_to_say()
    {
        using var w = new FurnitureWorld(client: false);
        File.Delete(w.Cooked("chestLid.graph.json"));
        w.Define("chest", FurnitureWorld.Chest());
        w.Ready();
        Assert.True(w.Static("chest"));
        Assert.Empty(w.Blocks.Errors);
    }

    // ---- the game's template -----------------------------------------------------------------------------------------

    private static FurnitureRow Without(FurnitureRow r, string part) => r with { Components = r.Components.Where(c => c != part).ToHashSet() };
    private static FurnitureRow State(FurnitureRow r, string at, Guid state) => r with { States = new Dictionary<string, Guid>(r.States) { [at] = state } };

    private static (string Error, FurnitureWorld World) OnTemplate<T>(T block, FurnitureRow row, Action<FurnitureWorld>? first = null) where T : class, IBlock
    {
        var w = new FurnitureWorld();
        first?.Invoke(w);
        w.Define("thing", block, row);
        w.Ready();
        Assert.True(w.Static("thing"));
        Assert.DoesNotContain(w.Applied, d => d["templates"]?[w.Template("thing")] != null);
        return (Assert.Single(w.Blocks.Errors), w);
    }

    [Fact]
    public void A_starter_the_game_does_not_move_is_named_with_what_it_lacks()
    {
        var (chest, a) = OnTemplate(FurnitureWorld.Chest(), Without(Without(FurnitureWorld.GameChest, "ToggleAnimation"), "ClientToggle"));
        a.Dispose();
        Assert.Contains("has no ToggleAnimation, ClientToggle, so the game would not move it: start from a game container whose lid opens (visual.like)", chest);
        var (door, b) = OnTemplate(FurnitureWorld.Door(), Without(FurnitureWorld.GameDoor, "DirectionalInteraction"));
        b.Dispose();
        Assert.Contains("has no DirectionalInteraction, so the game would not move it: start from a game door (visual.like)", door);
        var (server, c) = OnTemplate(FurnitureWorld.Door(), FurnitureWorld.GameDoor with { ServerLogic = false });
        c.Dispose();
        Assert.Contains("has no graph on the server", server);
    }

    [Fact]
    public void A_state_the_graph_lacks_is_refused()
    {
        var other = Guid.NewGuid();
        var (shut, a) = OnTemplate(FurnitureWorld.Door(), State(FurnitureWorld.GameDoor, "shut", other));
        a.Dispose();
        Assert.Contains($"it closes with the state {other}, which the graph doorSwing does not have", shut);
        var (lid, b) = OnTemplate(FurnitureWorld.Chest(), State(FurnitureWorld.GameChest, "lid", other));
        b.Dispose();
        Assert.Contains($"it opens with the state {other}, which the graph chestLid does not have", lid);
    }

    [Fact]
    public void Every_solid_leaf_needs_a_joint_and_every_joint_a_leaf()
    {
        var (missing, a) = OnTemplate(FurnitureWorld.Door(), FurnitureWorld.GameDoor with { Leaves = ["FootL", "FootR"] });
        a.Dispose();
        Assert.Contains("has a solid part on the slot FootL, and furniture.leaf of the graph doorSwing names no joint for it: it would stay in the way while the door looks open. Write \"leaf\": { \"FootL\": <joint>, \"FootR\": <joint> }", missing);
        var (extra, b) = OnTemplate(FurnitureWorld.Door(FurnitureWorld.Gate), FurnitureWorld.GameDoor with { Leaves = ["FootL"] });
        b.Dispose();
        Assert.Contains("is on the slot FootR (furniture.leaf, joint HingeR): it has FootL", extra);
        var (none, c) = OnTemplate(FurnitureWorld.Door(), FurnitureWorld.GameDoor with { Leaves = [] });
        c.Dispose();
        Assert.Contains("start from a game door whose leaf blocks the way", none);
    }

    [Fact]
    public void A_leaf_that_rests_elsewhere_warns_with_where_it_belongs_and_still_applies()
    {
        static string Resting(Func<FurnitureLeaf, FurnitureLeaf> change)
        {
            using var w = new FurnitureWorld();
            w.Rest = (_, slot) => (change(FurnitureWorld.GameLeaf(slot)), "");
            w.Define("door", FurnitureWorld.Door());
            w.Ready();
            Assert.True(w.Shows("door", FurnitureWorld.Swing));
            Assert.Empty(w.Blocks.Errors);
            return Assert.Single(w.Log, l => l.Contains("[Warn]"));
        }
        var away = Resting(l => l with { At = l.At + new Vector3(0.5f, 0, 0) });
        // as the author's own tool shows it: x the other way round than the game's
        Assert.Contains("the joint Hinge is 0.50 m from where the game's door hangs its leaf: at (0.75, 1.516, 0), not (0.25, 1.516, 0).", away);
        Assert.Contains("Put the joint at (0.25, 1.516, 0) in the closed pose with no rotation", away);
        var turned = Resting(l => l with { Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2) });
        Assert.Contains("the joint Hinge is turned 90 degrees against the game's leaf", turned);
        Assert.Contains("turned 90 degrees as the game's (glTF rotation 0, -0.707, 0, 0.707)", turned);
        var sized = Resting(l => l with { Scale = new Vector3(1, 2, 1) });
        Assert.Contains("the joint Hinge has the size 1, 1, 1, and the game's leaf has 1, 2, 1", sized);
    }

    [Fact]
    public void Most_of_the_games_double_doors_hang_their_leaves_turned_and_the_message_says_how()
    {
        using var w = new FurnitureWorld();
        w.Rest = (_, slot) => (FurnitureWorld.GameLeaf(slot) is var l ? l with { At = l.At * new Vector3(-1, 1, 1), Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI) } : null, "");
        w.Define("gate", FurnitureWorld.Door(FurnitureWorld.Gate), FurnitureWorld.GameDoor with { Leaves = ["FootL", "FootR"] });
        w.Ready();
        Assert.True(w.Shows("gate", FurnitureWorld.Gate));
        Assert.Empty(w.Blocks.Errors);
        Assert.Contains(w.Log, l => l.Contains("[Warn]") && l.Contains("the joint HingeL is 3.50 m from where the game's door hangs its leaf: at (1.75, 1.75, 0), not (-1.75, 1.75, 0).")
            && l.Contains("Put the joint at (-1.75, 1.75, 0) in the closed pose, turned 180 degrees as the game's (glTF rotation 0, 1, 0, 0)"));
    }

    [Fact]
    public void A_leaf_a_hand_away_is_the_same_place()
    {
        using var w = new FurnitureWorld();
        w.Rest = (_, slot) => (FurnitureWorld.GameLeaf(slot) is var l ? l with { At = l.At + new Vector3(0.1f, 0.05f, 0), Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.05f) } : null, "");
        w.Define("door", FurnitureWorld.Door());
        w.Ready();
        Assert.True(w.Shows("door", FurnitureWorld.Swing));
        Assert.DoesNotContain(w.Log, l => l.Contains("[Warn]"));
    }

    [Fact]
    public void Where_the_games_leaf_rests_can_not_be_read_the_log_says_so_and_the_door_works()
    {
        using var w = new FurnitureWorld();
        w.Rest = (_, _) => (null, "the views are not open");
        w.Define("door", FurnitureWorld.Door());
        w.Ready();
        Assert.True(w.Shows("door", FurnitureWorld.Swing));
        Assert.Empty(w.Blocks.Errors);
        Assert.Contains(w.Log, l => l.Contains("[Warn]") && l.Contains("could not be read (the views are not open), so nothing checked that the joint Hinge is there"));
    }

    // ---- never half --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(GraphField, "its graph")]
    [InlineData(ModelField, "its model")]
    public void A_field_the_game_does_not_take_takes_the_other_back(string field, string named)
    {
        using var w = new FurnitureWorld();
        w.Refuses.Add(field);
        var motion = w.Define("door", FurnitureWorld.Door()).Motion!;
        w.Ready();
        Assert.True(w.Static("door"));
        Assert.Equal($"the game's data did not take {named}", motion.Problem);
        Assert.Contains(w.Blocks.Errors, e => e.StartsWith($"block door, visual.animated: the game's data did not take {named}", StringComparison.Ordinal));
        // and it stays the game's at the next content application
        w.Refuses.Clear();
        w.Host.Apply();
        Assert.True(w.Static("door"));
    }

    [Fact]
    public void Content_applied_again_keeps_the_pair()
    {
        using var w = new FurnitureWorld();
        w.Define("chest", FurnitureWorld.Chest());
        w.Ready();
        w.Rows[w.Template("chest")] = FurnitureWorld.GameChest;
        w.Host.Apply();
        Assert.True(w.Shows("chest", FurnitureWorld.Lid));
        Assert.Empty(w.Blocks.Errors);
    }

    // ---- the game's rest pose, through the registry views ------------------------------------------------------------

    [Fact]
    public void Where_the_games_leaf_rests_is_read_through_the_registry_views()
    {
        const string Skeletons = "modelHierarchy";
        var views = new RegistryReadsFake();
        var graph = Guid.NewGuid();
        var was = RegistryReads.Override;
        RegistryReads.Override = views;
        try
        {
            views.Named(NpcGameGraph.GraphView, $"guid:{graph}", "game:door_graph")
                 .Value(NpcGameGraph.GraphView, "game:door_graph", "hierarchy", "game:door_rig")
                 .Value(NpcGameGraph.GraphView, "game:door_graph", "slotBoneIndexMapping[2]", 1);
            void Joint(int j, int parent, Vector3 p, Quaternion q)
            {
                var f = $"defaultPoseJoints[{j}].";
                foreach (var (name, value) in new (string, float)[] { ("position.x", p.X), ("position.y", p.Y), ("position.z", p.Z), ("scale.x", 1), ("scale.y", 1), ("scale.z", 1),
                             ("orientation.x", q.X), ("orientation.y", q.Y), ("orientation.z", q.Z), ("orientation.w", q.W) })
                    views.Value(Skeletons, "game:door_rig", f + name, value);
                views.Value(Skeletons, "game:door_rig", $"jointParentIndices[{j}]", parent);
            }
            // a root turned a quarter, and the hinge a metre in front of it: beside it in the model's space
            Joint(0, 0xFFFF, new(0, 1.5f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
            Joint(1, 0, new(0, 0, 1), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2));

            var (leaf, why) = FurnitureMotion.ReadRest(graph, "Chest");
            Assert.Equal("", why);
            Assert.True(Vector3.Distance(new(1, 1.5f, 0), leaf!.At) < 1e-5, leaf.At.ToString());
            Assert.True(MathF.Abs(leaf.Turn.W) > 0.99999f);

            Assert.Contains("no slot Kiln knows", FurnitureMotion.ReadRest(graph, "Elbow").Why);
            views.Entries(NpcGameGraph.GraphView);
            var unknown = Guid.NewGuid();
            Assert.Contains(unknown.ToString(), FurnitureMotion.ReadRest(unknown, "Chest").Why);
            views.Refuse(NpcGameGraph.GraphView, "game:door_graph", "hierarchy", 5, "the views open at content ready");
            var (none, reason) = FurnitureMotion.ReadRest(graph, "Chest");
            Assert.Null(none);
            Assert.Equal("the views open at content ready", reason);
        }
        finally { RegistryReads.Override = was; }
    }

    // ---- everything before it ----------------------------------------------------------------------------------------

    [Fact]
    public void Other_placed_things_refuse_a_look_that_moves_and_those_without_one_are_not_registered()
    {
        Assert.Equal("visual.animated", Refused(new PropBlock { Name = "Bell", Visual = new VisualBlock { Like = "Prop_Decoration_T2_Vase_Clay_01", Animated = FurnitureWorld.Lid } }).Field);
        Assert.Equal("visual.animated", Refused(new BedBlock { Name = "Bed", Visual = new VisualBlock { Animated = FurnitureWorld.Lid } }).Field);
        Assert.Equal("visual.animated", Refused(new SeatBlock { Name = "Seat", Visual = new VisualBlock { Animated = FurnitureWorld.Lid } }).Field);
        using var w = new FurnitureWorld();
        var (json, motion) = w.Define("chest", new ContainerBlock { Name = "Chest" });
        Assert.Null(motion);
        Assert.False(json["furniture"]!.AsObject().ContainsKey("animated"));
        w.Define("door", new DoorBlock { Name = "Door" });
        Assert.Empty(FurnitureMotion.Doors());
        w.Ready();
        Assert.True(w.Static("chest"));
        Assert.True(w.Static("door"));
    }

    [Fact]
    public void A_model_has_a_name_to_show()
    {
        Assert.Equal("chestBox", FurnitureWorld.Lid.DisplayName);
        Assert.Equal("Animated model", new AnimatedModel().DisplayName);
        Assert.Equal("Animated model", new AnimatedModel { Model = " " }.DisplayName);
    }
}

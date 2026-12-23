// SPDX-License-Identifier: MIT
// A layer of an animation graph in blocks/*.json and LayerBlock: "mode", "loop" and a clip or blend of its own per state ("states"), read by the
// reader a mod's data files go through when it loads. The cook takes these words (tools/animcook/anicook/blocks.py), so this reader has to as well.
using Xunit;

namespace Kiln.BlockTests;

public sealed class LayerStatesTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-layer-states-" + Guid.NewGuid().ToString("N"));

    public LayerStatesTests()
    {
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.IsClient = () => true;
        NpcServerSide.ServerRunning = () => false;
        Directory.CreateDirectory(Path.Combine(_root, "blocks"));
        Directory.CreateDirectory(Path.Combine(_root, "models"));
        File.WriteAllBytes(Path.Combine(_root, "models", "a.glb"), []);
    }

    public void Dispose()
    {
        _npc.Dispose();
        Directory.Delete(_root, true);
    }

    /// <summary>A block file with one animation and these layers, loaded as the mod's loader loads it.</summary>
    private ModBlocks Load(string layer)
    {
        File.WriteAllText(Path.Combine(_root, "blocks", "a.json"), $$"""
            { "format": 1, "animations": { "moves": { "clips": "models/a.glb", "idle": "Idle", "walk": "Walk",
              "states": { "glide": "Glide" }, "layers": [ {{layer}} ] } } }
            """);
        var mod = new ModBlocks("layer-states", 7) { ManifestClients = "mod", BootDirectory = _root };
        BlockJson.LoadMod(mod, _root);
        return mod;
    }

    private const string Hind = """
        { "name": "hind", "mode": "override", "bones": ["thigh_L"], "states": {
            "glide": { "blend": { "input": "turn", "circular": false, "smoothing": -1, "clips": {
                "-1": { "blend": { "input": "climb", "clips": { "0": "a", "1": "b" } } }, "1": "c" } }, "loop": true, "speed": 1.2, "sync": true },
            "idle": "Tail", "Walk": { "clip": "w", "loop": false }, "idleCombat": "x", "fall": "x", "stun": "x", "dead": "x", "Stagger": "x" } }
        """;

    [Fact]
    public void A_block_file_with_states_in_a_layer_loads()
    {
        var mod = Load(Hind);
        Assert.Empty(mod.Errors);
        Assert.True(mod.Handles.ContainsKey("moves"));
        var layer = Assert.Single(BlockJson.Parse<AnimationBlock>($$"""{ "clips": "models/a.glb", "idle": "Idle", "layers": [ {{Hind}} ] }""").Layers!);
        Assert.Equal("override", layer.Mode);
        Assert.Equal("Tail", layer.States![AnimState.Idle].Name);
        Assert.Equal(1.2, layer.States[new AnimState("glide")].Speed);
    }

    [Fact]
    public void An_entry_may_give_the_layer_its_own_time_into_a_state()
    {
        var mod = Load("""{ "name": "h", "states": { "glide": { "clip": "g", "blendIn": 1.2, "blendCurve": "SmoothStep" } } }""");
        Assert.Empty(mod.Errors);
        Assert.True(mod.Handles.ContainsKey("moves"));
    }

    [Fact]
    public void A_layer_may_say_its_mode_and_that_it_loops()
    {
        // the cook took both and this reader threw: the mod did not load
        var mod = Load("""{ "name": "hind", "mode": "override", "loop": true, "blend": { "input": "turn", "clips": { "0": "a", "1": "b" } } }""");
        Assert.Empty(mod.Errors);
        Assert.True(mod.Handles.ContainsKey("moves"));
    }

    [Fact]
    public void A_clip_may_carry_the_events_the_cook_reads()
    {
        // docs/kiln/modding/make-a-creature.md has these: the cook writes them into the clip, and this reader threw at the word
        var mod = Load("""{ "name": "h", "clip": "a", "events": [ { "at": 0.4, "noise": 12 } ] }""");
        Assert.Empty(mod.Errors);
        var animation = BlockJson.Parse<AnimationBlock>("""
            { "clips": "models/a.glb", "idle": "Idle", "states": { "bellow": { "clip": "bellow", "events": [ { "at": 0.4, "noise": 12 } ] } },
              "layers": [ { "name": "h", "states": { "bellow": { "clip": "b", "events": [ { "at": 0.1, "foot": "left" } ] } } } ] }
            """);
        Assert.Equal("bellow", animation.States["bellow"].Name);
    }

    /// <summary>What blocks.py (WORDS, ALSO_READ) says of words the schema leaves out: this reader takes a premade's "key", and nothing else.</summary>
    [Theory]
    [InlineData("key", true)]
    [InlineData("comment", false)]
    [InlineData("$schema", false)]
    [InlineData("$comment", false)]
    [InlineData("Run", false)]
    public void A_word_the_schema_does_not_list(string word, bool taken)
    {
        string block = $$"""{ "clips": "models/a.glb", "idle": "Idle", "{{word}}": "x" }""";
        if (taken) Assert.Equal("x", BlockJson.Parse<AnimationBlock>(block).Key);
        else Assert.Contains(word, Assert.Throws<System.Text.Json.JsonException>(() => BlockJson.Parse<AnimationBlock>(block)).Message);
    }

    [Theory]
    [InlineData("""{ "name": "h", "clip": "a", "states": { "glide": "g" } }""", "not both")]
    [InlineData("""{ "name": "h", "blend": { "input": "t", "clips": { "0": "a", "1": "b" } }, "states": { "glide": "g" } }""", "not both")]
    [InlineData("""{ "name": "h", "overlay": "hit", "states": { "glide": "g" } }""", "not both")]
    [InlineData("""{ "name": "h", "states": { "flew": "g" } }""", "\"flew\" is not a state")]
    [InlineData("""{ "name": "h", "states": { "sprint": "g" } }""", "is not a state")]
    [InlineData("""{ "name": "h", "states": {} }""", "layers[0].states")]
    [InlineData("""{ "name": "h", "states": { "glide": { "clip": "g", "blendCurve": "Bounce" } } }""", "layers[0].states[glide].blendCurve")]
    [InlineData("""{ "name": "h", "states": { "glide": { "clip": "g", "then": "glide" } } }""", "layers[0].states[glide].then")]
    [InlineData("""{ "name": "h", "states": { "glide": { "clip": "g", "speed": 0 } } }""", "speed")]
    [InlineData("""{ "name": "h", "loop": true, "states": { "glide": "g" } }""", "layers[0].loop")]
    [InlineData("""{ "name": "h", "fadeIn": 0.1, "states": { "glide": "g" } }""", "layers[0].fadeIn")]
    [InlineData("""{ "name": "h", "events": [], "states": { "glide": "g" } }""", "layers[0].events")]
    [InlineData("""{ "name": "h", "mode": "mix", "clip": "a" }""", "layers[0].mode")]
    [InlineData("""{ "name": "h", "mode": "additive", "clip": "a" }""", "layers[0].reference")]
    [InlineData("""{ "name": "h", "mode": "additive", "states": { "glide": "g" } }""", "layers[0].reference")]
    [InlineData("""{ "name": "h", "weigth": 1, "clip": "a" }""", "weigth")]
    public void What_the_reader_refuses_names_its_place(string layer, string said)
    {
        var mod = Load(layer);
        Assert.Contains(mod.Errors, e => e.Contains(said, StringComparison.Ordinal));
        Assert.False(mod.Handles.ContainsKey("moves"));
    }
}

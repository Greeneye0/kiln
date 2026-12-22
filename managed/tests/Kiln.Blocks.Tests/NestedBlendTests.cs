// SPDX-License-Identifier: MIT
// A blend inside a blend (blocks/animations.json and AnimationBlock in C#): how JSON writes it, and what is refused where.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Blocks.Tests;

public class NestedBlendTests
{
    private const string Run = """
        { "blend": { "input": "turn", "circular": false, "smoothing": -1, "clips": {
            "-1": { "blend": { "input": "moveDirection", "circular": false, "clips": { "5": "canter_left", "9": "gallop_left" } } },
            "0": "canter" } } }
        """;

    [Fact]
    public void A_blend_among_the_clips_reads_and_writes_back_as_written()
    {
        var clip = JsonSerializer.Deserialize<Clip>(Run, BlockJson.SharedOptions)!;
        Assert.Equal("turn", clip.Blend!.Input);
        Assert.Equal(-1, clip.Blend.Smoothing);
        Assert.Equal("canter", Assert.Single(clip.Blend.Clips).Value);
        var (at, inner) = Assert.Single(clip.Blend.Nested);
        Assert.Equal("-1", at);
        Assert.Equal("gallop_left", inner.Clips["9"]);
        var written = JsonSerializer.SerializeToNode(clip, BlockJson.SharedOptions);
        var again = JsonSerializer.Deserialize<Clip>(written!.ToJsonString(), BlockJson.SharedOptions)!;
        Assert.True(JsonNode.DeepEquals(written, JsonSerializer.SerializeToNode(again, BlockJson.SharedOptions)));
        Assert.Equal("gallop_left", (string?)written["blend"]!["clips"]!["-1"]!["blend"]!["clips"]!["9"]);
    }

    [Theory]
    [InlineData("""{ "blend": { "input": "t", "clips": { "0": { "clip": "A" }, "1": "B" } } }""")]
    [InlineData("""{ "blend": { "input": "t", "clips": { "0": { "blend": { "clips": { "0": "A", "1": "B" } } }, "1": "B" } } }""")]
    [InlineData("""{ "blend": { "input": "t", "clips": { "0": 4, "1": "B" } } }""")]
    public void Something_else_among_the_clips_is_refused(string json) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<Clip>(json, BlockJson.SharedOptions));

    [Theory]
    [InlineData("one clip", "blend.clips[-1].blend.clips")]
    [InlineData("no name", "blend.clips[-1].blend.clips[1]")]
    [InlineData("both", "blend.clips[0]")]
    [InlineData("no input", "blend.clips[-1].blend.input")]
    [InlineData("smoothing", "blend.clips[-1].blend.smoothing")]
    [InlineData("low smoothing", "blend.clips[-1].blend.smoothing")]
    [InlineData("NaN", "blend.clips[-1].blend.clips")]
    [InlineData("1e39", "blend.clips[-1].blend.clips")]
    public void A_fault_in_a_blend_inside_a_blend_names_its_place(string fault, string field)
    {
        var clips = new Dictionary<string, string> { ["0"] = "A" };
        if (fault is "NaN" or "1e39") clips[fault] = "B";
        else if (fault != "one clip") clips["1"] = fault == "no name" ? " " : "B";
        var inner = new BlendSpace { Input = fault == "no input" ? "" : "speed", Clips = clips, Smoothing = fault switch { "smoothing" => double.NaN, "low smoothing" => -2, _ => null } };
        var outer = new BlendSpace
        {
            Input = "turn",
            Clips = new Dictionary<string, string> { ["0"] = "C" },
            Nested = new Dictionary<string, BlendSpace> { [fault == "both" ? "0" : "-1"] = inner },
        };
        Assert.Equal($"states[trot].{field}", Refused(outer).Field);
    }

    private static BlockError Refused(BlendSpace blend) => Assert.Throws<BlockError>(() => Lower(blend));

    private static void Lower(BlendSpace blend) => Compiler.Lower(new ModBlocks("blend-test", 1), "horse", new AnimationBlock
    {
        Clips = "horse.gltf", Idle = "Idle",
        States = new Dictionary<AnimState, Clip> { ["trot"] = new() { Blend = blend } },
    });

    [Fact]
    public void A_blend_inside_itself_is_refused_and_one_used_twice_is_not()
    {
        var items = new Dictionary<string, BlendSpace>();
        var around = new BlendSpace { Input = "turn", Clips = new Dictionary<string, string> { ["0"] = "A" }, Nested = items };
        items["1"] = new BlendSpace { Input = "climb", Clips = new Dictionary<string, string> { ["0"] = "B" }, Nested = new Dictionary<string, BlendSpace> { ["1"] = around } };
        var error = Refused(around);
        Assert.Equal("states[trot].blend.clips[1].blend.clips[1].blend", error.Field);
        Assert.Contains("cannot be inside itself", error.Message);

        var speed = new BlendSpace { Input = "speed", Clips = new Dictionary<string, string> { ["0"] = "A", ["1"] = "B" } };
        Lower(new BlendSpace { Input = "turn", Nested = new Dictionary<string, BlendSpace> { ["-1"] = speed, ["1"] = speed } });
    }

    [Fact]
    public void A_fault_far_down_in_JSON_names_the_whole_way()
    {
        var error = Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<Clip>(
            """{ "blend": { "input": "t", "clips": { "-1": { "blend": { "input": "u", "clips": { "5": 4, "9": "B" } } }, "1": "B" } } }""", BlockJson.SharedOptions));
        Assert.Contains("clips[-1]: clips[5]: an animation's name", error.Message);
    }

    // docs/kiln/modding/animations.md: JSON's 64 levels hold eighteen blends, whatever is around them
    [Fact]
    public void Eighteen_deep_loads_from_JSON()
    {
        var deep = "\"B\"";
        for (var i = 0; i < 18; i++) deep = $$"""{ "blend": { "input": "t", "clips": { "0": "A", "1": {{deep}} } } }""";
        var file = $$"""{ "animations": { "horse": { "clips": "horse.gltf", "idle": "Idle", "states": { "trot": {{deep}} } } } }""";
        using var doc = JsonDocument.Parse(file);
        Compiler.Lower(new ModBlocks("blend-test", 1), "horse", doc.RootElement.GetProperty("animations").GetProperty("horse").Deserialize<AnimationBlock>(BlockJson.SharedOptions)!);
    }
}

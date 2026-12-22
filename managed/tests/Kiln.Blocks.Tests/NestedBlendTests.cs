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
    public void A_fault_in_a_blend_inside_a_blend_names_its_place(string fault, string field)
    {
        var clips = new Dictionary<string, string> { ["0"] = "A" };
        if (fault != "one clip") clips["1"] = fault == "no name" ? " " : "B";
        var inner = new BlendSpace { Input = fault == "no input" ? "" : "speed", Clips = clips, Smoothing = fault == "smoothing" ? double.NaN : null };
        var outer = new BlendSpace
        {
            Input = "turn",
            Clips = new Dictionary<string, string> { ["0"] = "C" },
            Nested = new Dictionary<string, BlendSpace> { [fault == "both" ? "0" : "-1"] = inner },
        };
        var animation = new AnimationBlock
        {
            Clips = "horse.gltf", Idle = "Idle",
            States = new Dictionary<AnimState, Clip> { ["trot"] = new() { Blend = outer } },
        };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("blend-test", 1), "horse", animation));
        Assert.Equal($"states[trot].{field}", error.Field);
    }
}

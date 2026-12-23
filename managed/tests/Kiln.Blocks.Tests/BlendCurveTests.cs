// SPDX-License-Identifier: MIT
// "blendCurve" on a creature's state (blocks/animations.json and AnimationBlock in C#): how it is written, and what is refused.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Blocks.Tests;

public class BlendCurveTests
{
    [Fact]
    public void A_curve_reads_and_writes_back_and_a_state_without_one_writes_none()
    {
        var clip = JsonSerializer.Deserialize<Clip>("""{ "clip": "Rear", "blendIn": 0.1, "blendCurve": "SmoothStep" }""", BlockJson.SharedOptions)!;
        Assert.Equal("SmoothStep", clip.BlendCurve);
        Assert.Equal("SmoothStep", (string?)JsonSerializer.SerializeToNode(clip, BlockJson.SharedOptions)!["blendCurve"]);
        var plain = JsonSerializer.SerializeToNode(new Clip("Rear") { BlendIn = 0.1 }, BlockJson.SharedOptions)!;
        Assert.False(plain.AsObject().ContainsKey("blendCurve"));
    }

    [Fact]
    public void Sync_reads_and_writes_back_and_a_state_without_it_writes_none()
    {
        var clip = JsonSerializer.Deserialize<Clip>("""{ "clip": "Trot", "sync": true }""", BlockJson.SharedOptions)!;
        Assert.True(clip.Sync);
        Assert.True((bool?)JsonSerializer.SerializeToNode(clip, BlockJson.SharedOptions)!["sync"]);
        Assert.False(JsonSerializer.SerializeToNode(new Clip("Trot"), BlockJson.SharedOptions)!.AsObject().ContainsKey("sync"));
    }

    [Fact]
    public void A_blend_without_smoothing_writes_none()
    {
        var plain = JsonSerializer.SerializeToNode(Blends.ByDirection("WalkF", "WalkB"), BlockJson.SharedOptions)!;
        Assert.False(plain["blend"]!.AsObject().ContainsKey("smoothing"));
    }

    [Fact]
    public void A_name_the_engine_has_no_curve_for_is_refused_at_its_place()
    {
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("curve-test", 1), "horse", new AnimationBlock
        {
            Clips = "horse.gltf", Idle = "Idle",
            States = new Dictionary<AnimState, Clip> { ["rear"] = new("Rear") { BlendCurve = "smoothstep" } },
        }));
        Assert.Equal("states[rear].blendCurve", error.Field);
        Assert.Contains("SmoothStep", error.Message);
    }
}

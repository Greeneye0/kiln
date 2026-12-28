// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class SubsurfaceTests
{
    private const string Target = "39745562-5d58-4749-bc64-582e5630324a";

    [Fact]
    public void Defaults_stay_absent_and_the_short_forms_round_trip()
    {
        Assert.Empty(Compiler.MaterialDefinition(new MaterialBlock()));
        foreach (var json in new[] { """{"subsurface":true}""", """{"subsurface":false}""", """{"subsurface":{}}""" })
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), Compiler.MaterialDefinition(BlockJson.Parse<MaterialBlock>(json))));
        foreach (var on in new[] { true, false })
            Assert.Equal(on, Compiler.MaterialDefinition(new MaterialBlock { Subsurface = on })["subsurface"]!.GetValue<bool>());
    }

    [Fact]
    public void Code_and_data_keep_the_same_definition_and_game_identity()
    {
        var mod = new ModBlocks("skin", 1);
        var m = new MaterialBlock
        {
            Edits = Target,
            Subsurface = new SubsurfaceBlock { Color = "#aa2244", Radius = 4, Strength = 0.7, Thickness = "t.png", Mask = "m.png" },
        };
        const string json = """
            {"edits":"39745562-5d58-4749-bc64-582e5630324a",
             "subsurface":{"color":"#aa2244","radius":4,"strength":0.7,"thickness":"t.png","mask":"m.png"}}
            """;
        var (handle, low, _) = Compiler.Lower(mod, "face", m);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), low.Json["definition"]));
        Assert.Equal(m, BlockJson.Parse<MaterialBlock>(json));
        Assert.Equal(Guid.Parse(Target), handle.Guid);
        Assert.Equal(Target, low.Json["material"]!.GetValue<string>());
        Assert.Equal(handle.Guid, LeftOutBlocks.StandIn(mod, "face", m, "why")!.Guid);
    }

    [Fact]
    public void The_builder_clamps_and_the_server_also_warns()
    {
        var mod = new ModBlocks("skin", 1);
        var m = BlockJson.Parse<MaterialBlock>("""{"subsurface":{"comment":"test","radius":90,"strength":2,"thickness":"t.png"},"translucent":0.5}""");
        var (_, low, _) = Compiler.Lower(mod, "hand", m);
        low.Commit();
        Assert.Equal(90, low.Json["definition"]!["subsurface"]!["radius"]!.GetValue<double>());
        Assert.Contains(mod.Warnings, w => w.Contains("hand, subsurface.radius: 90", StringComparison.Ordinal) && w.Contains("using 64", StringComparison.Ordinal));
        Assert.Contains(mod.Warnings, w => w.Contains("subsurface.strength: 2", StringComparison.Ordinal) && w.Contains("using 1", StringComparison.Ordinal));
        Assert.Contains(mod.Warnings, w => w.Contains("ignoring translucent", StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_fields_identify_the_problem()
    {
        var m = new MaterialBlock { Edits = Target, Subsurface = true };
        void Error(MaterialBlock b, string field) =>
            Assert.Contains(field, Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("skin", 1), "bad", b)).Message);
        Error(m with { Edits = "head" }, "edits");
        Error(m with { Subsurface = null }, "edits");
        Error(m with { Replaces = Target }, "replaces");
        Error(m with { Was = "face" }, "was");
        Error(m with { Shadows = false }, "shadows");
        Error(m with { Subsurface = new SubsurfaceBlock { Color = "#fff" } }, "subsurface.color");
        Error(m with { Subsurface = new SubsurfaceBlock { Radius = double.NaN } }, "subsurface.radius");
        Error(m with { Subsurface = new SubsurfaceBlock { Thickness = "../x.png" } }, "subsurface.thickness");
        Error(m with { Subsurface = new SubsurfaceBlock { Mask = "x.jpg" } }, "subsurface.mask");
        foreach (var bad in new[] { "1", """{"raduis":4}""", """{"radius":"4"}""", """{"color":null}""" })
            Assert.Throws<JsonException>(() => BlockJson.Parse<MaterialBlock>("{\"subsurface\":" + bad + "}"));
    }
}

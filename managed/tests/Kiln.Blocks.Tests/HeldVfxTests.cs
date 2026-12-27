// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class HeldVfxTests
{
    private const string Glow = "826ea0d6-2181-4fea-8aba-3491cd40c39d";
    private const string Offset = "VfxComponent.attachmentOffset.localOffset";
    private const string Effect = "VfxComponentResource.vfx";
    private const string Name = "held-test.light.held";

    private static ModBlocks Mod() => new("held-test", 1) { ManifestClients = "mod", ReadyHooked = true };
    private static Lowered Weapon(ModBlocks mod, WeaponClass cls, VfxRef? vfx, string? model = null) =>
        Compiler.Lower(mod, "light", new WeaponBlock { Name = "Light", Class = cls, Visual = new VisualBlock { Vfx = vfx, Model = model } }).Low;

    private static JsonObject Template(Lowered low, string name = Name) =>
        low.Json["templates"]!.AsArray().Single(t => (string?)t!["name"] == name)!.AsObject();

    // Resolve over the lit axe's own offset. An absent coordinate inherits the template's value.
    private static Vector3 OnAxe(JsonNode f) => new((float?)f[$"{Offset}.x"] ?? 0, (float?)f[$"{Offset}.y"] ?? 0.8f, (float?)f[$"{Offset}.z"] ?? 0);

    [Theory]
    [InlineData("[0,0,0]", 0, 0, 0)]
    [InlineData("[0.2,0,-0.1]", 0.2f, 0, -0.1f)]
    [InlineData("[0,0.52,0]", 0, 0.52f, 0)]
    public void An_explicit_offset_replaces_all_three_axes_in_json_and_code(string vector, float x, float y, float z)
    {
        var expected = new Vector3(x, y, z);
        var json = BlockJson.Parse<VisualBlock>($$"""{ "vfx": { "name": "{{Glow}}", "offset": {{vector}} } }""").Vfx!;
        var cs = new VfxRef(Glow) { Offset = expected };
        foreach (var vfx in new[] { json, cs, JsonSerializer.Deserialize<VfxRef>(JsonSerializer.Serialize(cs))! })
        {
            var fields = Template(Weapon(Mod(), WeaponClass.Sword, vfx))["fields"]!;
            Assert.Equal(expected, OnAxe(fields));
            foreach (var axis in "xyz") Assert.NotNull(fields[$"{Offset}.{axis}"]);
        }
    }

    [Fact]
    public void Omitted_offset_stays_omitted_even_after_a_round_trip()
    {
        var json = BlockJson.Parse<VisualBlock>($$"""{ "vfx": { "name": "{{Glow}}" } }""").Vfx!;
        foreach (var vfx in new[] { new VfxRef(Glow), json, json with { Slot = VfxSlot.Root } })
        {
            var written = JsonSerializer.Serialize(vfx);
            Assert.DoesNotContain("offset", written);
            var fields = Template(Weapon(Mod(), WeaponClass.Sword, JsonSerializer.Deserialize<VfxRef>(written)))["fields"]!;
            Assert.Equal(new Vector3(0, 0.8f, 0), OnAxe(fields));
            foreach (var axis in "xyz") Assert.Null(fields[$"{Offset}.{axis}"]);
        }
    }

    [Fact]
    public void A_fresh_component_still_only_needs_nonzero_axes()
    {
        var ctx = new BlockContext(Mod(), "projectile");
        var target = VfxData.Lower(ctx, new VfxRef(Glow) { Offset = Vector3.UnitY }, "vfx");
        var fields = VfxData.Component(ctx, target, "projectile", []);
        Assert.Null(fields[$"{Offset}.x"]);
        Assert.Equal(1f, (float)fields[$"{Offset}.y"]!);
        Assert.Null(fields[$"{Offset}.z"]);
    }

    [Theory]
    [InlineData("weapon-sword")]
    [InlineData("weapon-axe")]
    [InlineData("weapon-staff")]
    [InlineData("wand-plain")]
    public void Right_hand_looks_keep_the_original_compiled_result(string key)
    {
        // The full plain item golden plus the original lit-axe template and its references.
        var plain = ItemCompileGoldenTests.Lowered(key);
        var item = plain["items"]![0]!;
        var name = $"{item["name"]}.held";
        var guid = BlockIds.Derive("golden-items", "template", $"{key}.held").ToString();
        (plain["templates"] ??= new JsonArray()).AsArray().Add(new JsonObject
        {
            ["guid"] = guid, ["name"] = name, ["base"] = "Visuals_Axe_02_Light",
            ["fields"] = new JsonObject { ["VfxComponent.slot"] = "HandR", [Effect] = Glow }
        });
        plain["templateRules"] = new JsonObject { ["ModelResource.model"] = $"item:{item["base"]}.iconModel" };
        plain["held"] = new JsonObject { ["template"] = name, ["vfx"] = Glow };
        item["refs"]!["equipment.visualEntity"] = guid;
        var source = ItemCompileGoldenTests.Cases.Single(c => c.Name == key).Json;
        var look = new VisualBlock { Vfx = Glow };
        var mod = ItemCompileGoldenTests.NewMod();
        var actual = key == "wand-plain"
            ? Compiler.Lower(mod, key, BlockJson.Parse<WandBlock>(source) with { Visual = look }).Low
            : Compiler.Lower(mod, key, BlockJson.Parse<WeaponBlock>(source) with { Visual = look }).Low;
        Assert.True(JsonNode.DeepEquals(plain, actual.Json), actual.Json.ToJsonString());
    }
}

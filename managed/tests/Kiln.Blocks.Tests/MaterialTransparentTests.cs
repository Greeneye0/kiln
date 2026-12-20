// SPDX-License-Identifier: MIT
// MaterialKind.Transparent: one contract from C# and from blocks/*.json. Both reach the builder as the same JSON, and the checks here are the builder's in its words, so a
// dedicated server (no builder, no renderer) refuses the same blocks a client does. The builder's side: tools/vfxcook/tests/test_material.py Transparent.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class MaterialTransparentTests
{
    private static readonly MaterialBlock Glass = new() { Kind = MaterialKind.Transparent, Tint = "#80c0ff", Shader = "fx/glass.spv", ShaderConstants = [1.5f, -2f] };

    [Fact]
    public void The_kinds_keep_their_numbers_and_transparent_comes_last()
    {
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Enum.GetValues<MaterialKind>().Select(k => (int)k));
        Assert.Equal(7, (int)MaterialKind.Transparent);
        Assert.Equal(6, (int)MaterialKind.Dithered);
    }

    [Fact]
    public void It_reaches_the_builder_as_its_json()
    {
        var d = Compiler.MaterialDefinition(Glass);
        Assert.Equal("""{"kind":"transparent","tint":"#80c0ff","shader":"fx/glass.spv","shaderConstants":[1.5,-2]}""", d.ToJsonString());
    }

    [Fact]
    public void A_data_file_and_code_give_the_builder_the_same_block()
    {
        var parsed = BlockJson.Parse<MaterialBlock>("""{"kind":"transparent","tint":"#80c0ff","shader":"fx/glass.spv","shaderConstants":[1.5,-2]}""");
        Assert.Equal(MaterialKind.Transparent, parsed.Kind);
        Assert.Equal([1.5f, -2f], parsed.ShaderConstants);
        Assert.True(JsonNode.DeepEquals(Compiler.MaterialDefinition(Glass), Compiler.MaterialDefinition(parsed)));
    }

    [Fact]
    public void It_takes_a_material_id_and_no_more_without_a_builder()
    {
        var mod = new ModBlocks("glassworks", 1);
        var (h, low, _) = Compiler.Lower(mod, "veil", Glass);
        Assert.Equal(BlockIds.Derive("glassworks", "material", "veil"), h.Guid);
        Assert.Equal("transparent", low.Json["definition"]!["kind"]!.GetValue<string>());
        // A renamed block keeps its id, as every material does.
        var (renamed, _, _) = Compiler.Lower(mod, "shroud", Glass with { Was = "veil" });
        Assert.Equal(h.Guid, renamed.Guid);
    }

    [Fact]
    public void A_surface_cannot_share_a_live_material_id_with_another_block()
    {
        foreach (var first in new[] { Glass, new MaterialBlock() })
        {
            var mod = new ModBlocks("glassworks", 1);
            var original = Compiler.Define(mod, "pane", first);
            Assert.Equal(original.Guid, Compiler.Define(mod, "pane", first).Guid);
            var conflict = Assert.Throws<BlockError>(() => Compiler.Define(mod, "veil", Glass with { Was = "pane" }));
            Assert.Equal("was", conflict.Field);
            Assert.Contains("pane", conflict.Problem);
            Assert.False(mod.Handles.ContainsKey("veil"));
        }
        var renamed = new ModBlocks("glassworks", 1);
        Compiler.Define(renamed, "veil", Glass with { Was = "pane" });
        Assert.Throws<BlockError>(() => Compiler.Define(renamed, "pane", new MaterialBlock()));
    }

    [Fact]
    public void Without_a_shader_it_says_so()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("glassworks", 1), "bad", Glass with { Shader = null }));
        Assert.Equal("shader", e.Field);
        Assert.Contains("a transparent material needs one", e.Problem);
    }

    public static TheoryData<MaterialBlock, string, string> Mistakes() => new()
    {
        { Glass with { Shader = "fx/glass.png" }, "shader", "expected the path of a compiled .spv" },
        { Glass with { Albedo = "a.png" }, "albedo", "draws with its own shader" },
        { Glass with { Roughness = 0.5f }, "roughness", "draws with its own shader" },
        { Glass with { DoubleSided = true }, "doubleSided", "draws with its own shader" },
        { Glass with { Emissive = "#ffffff" }, "emissive", "draws with its own shader" },
        { Glass with { Replaces = "39745562-5d58-4749-bc64-582e5630324a" }, "replaces", "can't replace" },
        { Glass with { Tint = "blue" }, "tint", "is not a colour" },
        { Glass with { Tint = "##369" }, "tint", "is not a colour" },
        { Glass with { Was = "" }, "was", "expected the block's old name" },
        { Glass with { ShaderConstants = new float[17] }, "shaderConstants", "17 numbers" },
        { Glass with { ShaderConstants = [float.NaN] }, "shaderConstants[0]", "finite" },
        { Glass with { ShaderConstants = [0, float.PositiveInfinity] }, "shaderConstants[1]", "finite" },
        { Glass with { ShaderConstants = [2e30f] }, "shaderConstants[0]", "finite" },
        { new MaterialBlock { Shader = "fx/glass.spv" }, "shader", "kind \"transparent\"" },
        { new MaterialBlock { Kind = MaterialKind.Metal, ShaderConstants = [1] }, "shaderConstants", "only kind \"transparent\"" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistakes_name_the_field_in_the_builders_words(MaterialBlock block, string field, string want)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("glassworks", 1), "bad", block));
        Assert.Equal(field, e.Field);
        Assert.Contains(want, e.Problem);
    }

    [Fact]
    public void A_shader_the_builder_will_not_read_keeps_the_material_id_without_a_renderer()
    {
        var mod = new ModBlocks("glassworks", 1);
        foreach (var path in new[] { "../glass.spv", "/abs/glass.spv", "C:glass.spv", "fx/glass..blue.spv" })
        {
            var (h, _, _) = Compiler.Lower(mod, "veil", Glass with { Shader = path });
            Assert.Equal(BlockIds.Derive(mod.Id, "material", "veil"), h.Guid);
            Assert.Equal(VfxBlockStatus.NotHere, Assert.IsType<MaterialBlockHandle>(h).Status);
        }
    }

    [Fact]
    public void The_server_counts_grid_and_pbr_separately_including_same_named_blocks_of_other_mods()
    {
        var owner = AffixBlockFace.TheBlocks.ModFor("glass-pool-test", () => 1);
        var other = new ModBlocks("glass-pool-other", 2);
        void Add(string name, MaterialBlock block)
        {
            var id = BlockIds.Derive(owner.Id, "material", name);
            owner.Handles[name] = new MaterialBlockHandle(owner.Id, name, id, block, VfxBlockStatus.NotHere);
        }
        try
        {
            for (var i = 0; i < 127; ++i) Add($"pane{i}", Glass);
            Compiler.Lower(other, "last", Glass);
            Add("pane127", Glass);
            var over = Assert.Throws<BlockError>(() => Compiler.Lower(other, "pane0", Glass));
            Assert.Contains("128", over.Problem);
            Compiler.Lower(owner, "pane0", Glass); // redefinition uses its own slot
            var metal = new MaterialBlock { Kind = MaterialKind.Metal };
            for (var i = 0; i < Compiler.MaterialRoom - 1; ++i) Add($"metal{i}", metal);
            var reskin = metal with { Replaces = "39745562-5d58-4749-bc64-582e5630324a" };
            Add("reskin", reskin);
            Compiler.Lower(other, "last", metal);
            Add("last", metal);
            Assert.Throws<BlockError>(() => Compiler.Lower(other, "last", metal));
            Compiler.Lower(other, "another-reskin", reskin);
            owner.Handles.TryRemove("pane127", out _);
            Compiler.Lower(other, "last-pane", Glass);
        }
        finally
        {
            owner.Handles.Clear();
        }
    }

    [Fact]
    public void Sixteen_constants_and_an_upper_case_extension_are_fine()
    {
        var (h, low, _) = Compiler.Lower(new ModBlocks("glassworks", 1), "ok", Glass with { Shader = "fx/GLASS.SPV", ShaderConstants = new float[16] });
        Assert.Equal(16, low.Json["definition"]!["shaderConstants"]!.AsArray().Count);
        Assert.NotEqual(Guid.Empty, h.Guid);
    }
}

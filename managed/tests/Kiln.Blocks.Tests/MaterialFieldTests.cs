// SPDX-License-Identifier: MIT
// The fields of skin, dyes and hair on a material block: a server without a builder refuses what the builder refuses, in its words.
// The builder's side: tools/vfxcook/tests/test_material.py TintMask and Hair.
using Xunit;

namespace Kiln.BlockTests;

public sealed class MaterialFieldTests
{
    public static TheoryData<MaterialBlock, string, string> Mistakes() => new()
    {
        { new MaterialBlock { TintMask = "a.jpg" }, "tintMask", "is not a PNG in your mod" },
        { new MaterialBlock { TintMask = "../a.png" }, "tintMask", "inside the mod's folder" },
        { new MaterialBlock { Anisotropy = 1.5f }, "anisotropy.strength", "is outside 0..1" },
        { new MaterialBlock { Anisotropy = "a.jpg" }, "anisotropy.map", "is not a PNG in your mod" },
        { new MaterialBlock { Anisotropy = new() { Rotation = float.NaN } }, "anisotropy.rotation", "is not a usable angle" },
        { new MaterialBlock { Height = @"\a.png" }, "height", "inside the mod's folder" },
        { new MaterialBlock { TintMask = "a\0b.png" }, "tintMask", "inside the mod's folder" },
        { new MaterialBlock { Height = "../a.png" }, "height", "inside the mod's folder" },
    };

    [Fact]
    public void Two_dots_in_a_filename_are_not_a_parent_directory()
    {
        Compiler.Lower(new ModBlocks("hair", 1), "strand", new MaterialBlock { Height = "art/a..b.PNG" });
    }

    [Fact]
    public void A_map_written_as_null_is_not_an_omitted_map()
    {
        Assert.Throws<System.Text.Json.JsonException>(() => BlockJson.Parse<MaterialBlock>("""{"anisotropy":{"map":null}}"""));
    }

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistakes_name_the_field_in_the_builders_words(MaterialBlock block, string field, string want)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("hair", 1), "bad", block));
        Assert.Equal(field, e.Field);
        Assert.Contains(want, e.Problem);
    }

    [Fact]
    public void They_stand_beside_light_under_the_skin_and_an_edit_takes_none()
    {
        var skin = new MaterialBlock { TintMask = "m.png", Gradient = true, Anisotropy = 0.5f, Height = "h.png", VertexAlpha = true, FlipBackNormals = false, Subsurface = true };
        var written = Compiler.Lower(new ModBlocks("hair", 1), "skin", skin).Item2.Json["definition"]!.AsObject();
        Assert.Equal(["anisotropy", "flipBackNormals", "gradient", "height", "subsurface", "tintMask", "vertexAlpha"], written.Select(f => f.Key).Order(StringComparer.Ordinal));

        var edit = new MaterialBlock { Edits = "39745562-5d58-4749-bc64-582e5630324a", Subsurface = true };
        foreach (var (field, block) in new (string, MaterialBlock)[]
                 {
                     ("tintMask", edit with { TintMask = "m.png" }), ("gradient", edit with { Gradient = true }), ("anisotropy", edit with { Anisotropy = 0.5f }),
                     ("height", edit with { Height = "h.png" }), ("vertexAlpha", edit with { VertexAlpha = true }), ("flipBackNormals", edit with { FlipBackNormals = false }),
                 })
        {
            var e = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("hair", 1), "bad", block));
            Assert.Equal((field, "edits takes only subsurface and comment"), (e.Field, e.Problem));
        }
    }
}

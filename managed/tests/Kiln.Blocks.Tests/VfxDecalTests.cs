// SPDX-License-Identifier: MIT
// Ground decals in a VfxBlock: what reaches the builder, what a data file may say, the mistakes a side without a builder names by field, and the
// effect's length. The builder's side: tools/vfxcook/tests/test_vfxcook.py (Decals).
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class VfxDecalTests
{
    private static readonly DecalBlock Pool = new() { Texture = "vfx/pool.png" };

    private static VfxBlock Of(params DecalBlock[] decals) => new() { Decals = decals };

    private static void Lower(VfxBlock v) => Compiler.Lower(new ModBlocks("vfx-decal", 1), "pool", v);

    [Fact]
    public void A_decal_reaches_the_builder_as_its_json()
    {
        var d = Compiler.VfxDefinition(Of(Pool with
        {
            Normal = "vfx/pool_n.png", Color = "#802020", Alpha = 0.5f, Size = 1.6f, Length = 2f, Depth = 0.5f, Lifetime = 12f, FadeIn = 0.25f, FadeOut = 4f,
            Rotation = (0f, 360f), Offset = new Vector3(0, 0.5f, 1), Roughness = 0.2f, Metallic = 0.1f, MaxSlope = 90f,
            Surfaces = DecalSurfaces.Terrain | DecalSurfaces.Buildings, FlattenGrass = 0.5f,
        }))["decals"]![0]!.AsObject();
        Assert.Equal("""{"texture":"vfx/pool.png","normal":"vfx/pool_n.png","color":"#802020","alpha":0.5,"size":1.6,"length":2,"depth":0.5,"lifetime":12,"fadeIn":0.25,"fadeOut":4,"rotation":[0,360],"offset":[0,0.5,1],"roughness":0.2,"metallic":0.1,"maxSlope":90,"surfaces":["terrain","buildings"],"flattenGrass":0.5}""",
            d.ToJsonString());
        // nothing a mod left out is written, so the builder's defaults alone apply
        Assert.Equal("""{"texture":"vfx/pool.png"}""", Compiler.VfxDefinition(Of(Pool))["decals"]![0]!.ToJsonString());
        Assert.Equal("""["all"]""", Compiler.VfxDefinition(Of(Pool with { Surfaces = DecalSurfaces.All }))["decals"]![0]!["surfaces"]!.ToJsonString());
    }

    [Theory]
    [InlineData("\"terrain\"", DecalSurfaces.Terrain)]
    [InlineData("[\"roofs\",\"characters\"]", DecalSurfaces.Roofs | DecalSurfaces.Characters)]
    [InlineData("[\"buildingDecorations\",\"scatterDecorations\",\"props\"]", DecalSurfaces.BuildingDecorations | DecalSurfaces.ScatterDecorations | DecalSurfaces.Props)]
    [InlineData("\"all\"", DecalSurfaces.All)]
    public void A_data_file_names_surfaces_as_the_builder_reads_them(string surfaces, DecalSurfaces want)
    {
        var v = JsonSerializer.Deserialize<VfxBlock>($$$"""{"decals":[{"texture":"a.png","surfaces":{{{surfaces}}},"rotation":[0,90],"offset":[1,2,3],"comment":"x"}]}""", BlockJson.SharedOptions)!;
        var d = Assert.Single(v.Decals!);
        Assert.Equal(want, d.Surfaces);
        Assert.Equal(new VfxRange(0, 90), d.Rotation);
        Assert.Equal(new Vector3(1, 2, 3), d.Offset);
    }

    [Fact]
    public void A_data_file_says_how_far_the_grass_goes_down()
    {
        DecalBlock Read(string json) => Assert.Single(JsonSerializer.Deserialize<VfxBlock>($$$"""{"decals":[{{{json}}}]}""", BlockJson.SharedOptions)!.Decals!);
        Assert.Equal(0f, Read("""{"texture":"a.png","flattenGrass":0}""").FlattenGrass);
        Assert.Equal(0.25f, Read("""{"texture":"a.png","flattenGrass":0.25}""").FlattenGrass);
        // left out, the builder's default applies: nothing is made up on this side
        Assert.Null(Read("""{"texture":"a.png"}""").FlattenGrass);
    }

    [Theory]
    [InlineData("\"water\"")]
    [InlineData("\"Terrain\"")]
    [InlineData("\"terrain, props\"")]
    [InlineData("[]")]
    [InlineData("[1]")]
    [InlineData("3")]
    public void A_surface_the_builder_would_refuse_is_refused_on_reading(string surfaces) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<VfxBlock>($$$"""{"decals":[{"texture":"a.png","surfaces":{{{surfaces}}}}]}""", BlockJson.SharedOptions));

    [Fact]
    public void Mistakes_are_refused_by_field()
    {
        (DecalBlock Decal, string Field)[] bad =
        [
            (new DecalBlock(), "decals[0].texture"),
            (Pool with { Texture = "pool.tga" }, "decals[0].texture"),
            (Pool with { Texture = "../pool.png" }, "decals[0].texture"),
            (Pool with { Normal = "/n.png" }, "decals[0].normal"),
            (Pool with { Color = "red" }, "decals[0].color"),
            (Pool with { Alpha = 1.5f }, "decals[0].alpha"),
            (Pool with { Size = 0f }, "decals[0].size"),
            (Pool with { Length = -1f }, "decals[0].length"),
            (Pool with { Depth = float.NaN }, "decals[0].depth"),
            (Pool with { Lifetime = -1f }, "decals[0].lifetime"),
            (Pool with { FadeIn = float.PositiveInfinity }, "decals[0].fadeIn"),
            (Pool with { FadeOut = -0.5f }, "decals[0].fadeOut"),
            (Pool with { Roughness = 2f }, "decals[0].roughness"),
            (Pool with { Metallic = -0.1f }, "decals[0].metallic"),
            (Pool with { MaxSlope = -1f }, "decals[0].maxSlope"),
            (Pool with { MaxSlope = 181f }, "decals[0].maxSlope"),
            (Pool with { FlattenGrass = 1.5f }, "decals[0].flattenGrass"),
            (Pool with { FlattenGrass = -0.1f }, "decals[0].flattenGrass"),
            (Pool with { FlattenGrass = float.NaN }, "decals[0].flattenGrass"),
            (Pool with { Rotation = (0f, float.NaN) }, "decals[0].rotation"),
            (Pool with { Offset = new Vector3(float.NaN, 0, 0) }, "decals[0].offset"),
            (Pool with { Surfaces = (DecalSurfaces)0 }, "decals[0].surfaces"),
            (Pool with { Surfaces = (DecalSurfaces)128 }, "decals[0].surfaces"),
        ];
        foreach (var (decal, field) in bad)
        {
            var e = Assert.Throws<BlockError>(() => Lower(Of(decal)));
            Assert.Contains(field, e.Message);
        }
        Lower(Of(Pool with { MaxSlope = 180f, Alpha = 0f, Lifetime = 0f, Surfaces = DecalSurfaces.All, FlattenGrass = 0f }));
        Lower(Of(Pool with { FlattenGrass = 1f }));
    }

    [Fact]
    public void Tested_decal_ranges_warn_instead_of_refusing()
    {
        Lower(Of(Pool with
        {
            Lifetime = 90000f, FadeIn = 90000f, FadeOut = 90000f, MaxSlope = 2f,
            Size = 2_000_000f, Length = 2_000_000f, Depth = 2_000_000f,
            Rotation = (0f, 2_000_000f), Offset = new Vector3(2_000_000f, 0, 0),
        }));
        Lower(Of(Pool with { MaxSlope = 0f }));
    }

    [Fact]
    public void Decals_alone_are_an_effect_and_each_takes_one_of_its_64_entries()
    {
        Lower(Of(Pool));
        var spark = new ParticleBlock { Burst = 1, Lifetime = 0.5f };
        var full = new VfxBlock { Particles = [.. Enumerable.Repeat(spark, 31)], Decals = [Pool, Pool] };
        Lower(full);
        var e = Assert.Throws<BlockError>(() => Lower(full with { Decals = [Pool, Pool, Pool] }));
        Assert.Contains("one for a decal", e.Message);
        Assert.Contains("nothing to draw", Assert.Throws<BlockError>(() => Lower(new VfxBlock { Decals = [] })).Message);
    }

    [Fact]
    public void The_effects_length_takes_the_decals_in_as_the_builder_does()
    {
        var splash = new ParticleBlock { Burst = 4, Lifetime = 0.5f };
        var particles = VfxTiming.Of(new VfxBlock { Particles = [splash] });
        Assert.Equal((12.0, false), VfxTiming.Of(Of(Pool with { Lifetime = 12f })));
        Assert.True(VfxTiming.Of(Of(Pool)).Loops);
        Assert.True(VfxTiming.Of(Of(Pool with { Lifetime = 12f }, Pool)).Loops);
        Assert.Equal((12.0, false), VfxTiming.Of(new VfxBlock { Particles = [splash], Decals = [Pool with { Lifetime = 12f }] }));
        // a pool without a lifetime lasts as long as its effect, which its particles end
        Assert.Equal(particles, VfxTiming.Of(new VfxBlock { Particles = [splash], Decals = [Pool] }));
        // a light that runs until stopped keeps the effect running; one with a lifetime does not
        Assert.True(VfxTiming.Of(new VfxBlock { Light = new LightBlock(), Decals = [Pool with { Lifetime = 3f }] }).Loops);
        Assert.Equal((5.0, false), VfxTiming.Of(new VfxBlock { Light = new LightBlock { Lifetime = 5f }, Decals = [Pool] }));
    }

    [Fact]
    public void A_defined_block_tells_the_relay_that_it_has_decals_and_how_long_it_runs()
    {
        var id = BlockIds.Derive("vfx-decal", "vfx", "pool");
        Lower(Of(Pool with { Lifetime = 12f }));
        Assert.Equal(12.0, VfxRelay.DecalLength(id)?.At(1));
        // one that runs until stopped, played without a lifetime, ends after its kill time on a client: 10 s or more
        Lower(Of(Pool));
        Assert.Equal(10.0, VfxRelay.DecalLength(id)?.At(0.5f));
        // the part that follows the play's speed ("time": "speed") is told apart: a server plays it at any speed
        Lower(new VfxBlock { Particles = [new ParticleBlock { Rate = 10, Delay = 1, Duration = 7, Lifetime = 2, Time = ParticleTime.Speed }], Decals = [Pool with { Lifetime = 3f }] });
        Assert.Equal((18.0, 10.0, 6.0, 3.0), (VfxRelay.DecalLength(id)!.Value.At(0.5f), VfxRelay.DecalLength(id)!.Value.At(1), VfxRelay.DecalLength(id)!.Value.At(2), VfxRelay.DecalLength(id)!.Value.Fixed));
        Lower(new VfxBlock { Particles = [new ParticleBlock { Burst = 4 }] });  // defined again without them
        Assert.Null(VfxRelay.DecalLength(id));
    }
}

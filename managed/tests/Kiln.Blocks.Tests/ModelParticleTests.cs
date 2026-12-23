// SPDX-License-Identifier: MIT
// Model particles (api-appearance D, since 33.x): ParticleBlock.Model, SpinAxis and Orbit reach the builder in the JSON a data
// file has, a data file reads back to the same block, and the checks here say what the builder says. The builder's side:
// native/services/vfx/tests/test_model_particle.cpp; the module's: native/services/vfx/shaders/test/test_model_particle.py.
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Kiln.BlockTests;

public sealed class ModelParticleTests
{
    private static readonly GameModelRef Lantern = GameModelRef.Prop("Prop_Lantern_01");
    private static readonly GameModelRef Sword = GameModelRef.Item(new ItemId(0xabcd));
    private static readonly ParticleBlock Burst = new() { Burst = 4, Lifetime = 1f };

    private static JsonElement Json(VfxBlock v) => JsonDocument.Parse(Compiler.VfxDefinition(v).ToJsonString()).RootElement;
    private static VfxBlock Read(string json) => JsonSerializer.Deserialize<VfxBlock>(json, BlockJson.SharedOptions)!;
    private static void Lower(VfxBlock v) => Compiler.Lower(new ModBlocks("model-particles", 1), "fx", v);

    private static BlockError Refused(ParticleBlock p, string field)
    {
        var e = Assert.Throws<BlockError>(() => Lower(new VfxBlock { Particles = [p] }));
        Assert.Contains(field, e.Message);
        return e;
    }

    [Fact]
    public void A_model_particle_reaches_the_builder_as_its_json()
    {
        var p = Json(new VfxBlock
        {
            Particles =
            [
                Burst with { Model = Sword, SpinAxis = new Vector3(0, 0, 1), Spin = (90f, 180f),
                             Orbit = new ParticleOrbit(Vector3.UnitY, 1.5f, (180f, 360f), PhaseDegrees: 45) },
                Burst with { Model = Lantern },
            ],
        }).GetProperty("particles");
        Assert.Equal("item:0x0000abcd", p[0].GetProperty("model").GetString());
        Assert.Equal("[0,0,1]", p[0].GetProperty("spinAxis").GetRawText());
        Assert.Equal("""{"axis":[0,1,0],"radius":1.5,"degreesPerSecond":[180,360],"phaseDegrees":45}""", p[0].GetProperty("orbit").GetRawText());
        Assert.Equal("prop:Prop_Lantern_01", p[1].GetProperty("model").GetString());
        Assert.False(p[1].TryGetProperty("spinAxis", out _) || p[1].TryGetProperty("orbit", out _), "unset motion is left out");
    }

    [Fact]
    public void Fallback_texture_is_optional_per_model_and_uses_the_normal_texture_format()
    {
        const string data = """
            {"particles":[{"burst":1,"model":"prop:P","fallbackTexture":"vfx/spark.png"},
                          {"burst":1,"model":"prop:P","fallbackTexture":{"file":"vfx/other.PNG","linear":true}},
                          {"burst":1,"model":"prop:P"}]}
            """;
        var v = Read(data);
        Lower(v);
        var p = Json(v).GetProperty("particles");
        Assert.Equal("vfx/spark.png", p[0].GetProperty("fallbackTexture").GetString());
        Assert.Equal("""{"file":"vfx/other.PNG","linear":true}""", p[1].GetProperty("fallbackTexture").GetRawText());
        Assert.False(p[2].TryGetProperty("fallbackTexture", out _));
        Assert.False(p[0].TryGetProperty("texture", out _));
        Assert.Equal("vfx/spark.png", Json(new VfxBlock
        {
            Particles = [Burst with { Model = Lantern, FallbackTexture = "vfx/spark.png" }],
        }).GetProperty("particles")[0].GetProperty("fallbackTexture").GetString());
        Refused(Burst with { FallbackTexture = "vfx/spark.png" }, "fallbackTexture");
        foreach (var invalid in new[] { "", "../x.png", @"dir\..\x.png", @"\x.png", "C:/x.png", "/x.png", "x.jpg", "a\0b.png" })
            Refused(Burst with { Model = Lantern, FallbackTexture = invalid }, "fallbackTexture");
        Refused(Burst with { Model = Lantern, FallbackTexture = new VfxTexture(null!) }, "fallbackTexture");
        Lower(new VfxBlock { Particles = [Burst with { Model = Lantern, FallbackTexture = "vfx/a..b.png" }] });
        foreach (var badJson in new[] { "123", "{}", """{"file":123}""", """{"file":"a.png","linear":"yes"}""", """{"file":"a.png","linear":null}""", """{"file":"a.png","extra":1}""" })
            Assert.ThrowsAny<JsonException>(() => Read($$"""{"particles":[{"burst":1,"model":"prop:P","fallbackTexture":{{badJson}}}]}"""));
    }

    [Fact]
    public void A_quad_particle_writes_what_it_wrote_before()
    {
        // an existing block's JSON (and so its id and the boot build's comparison) is unchanged by the new fields
        var quad = Json(new VfxBlock { Particles = [Burst] }).GetProperty("particles")[0];
        foreach (var field in new[] { "model", "fallbackTexture", "orbit", "spinAxis" })
            Assert.False(quad.TryGetProperty(field, out _), field);
        Assert.Equal("""{"burst":4,"lifetime":1}""", quad.GetRawText());
    }

    [Fact]
    public void A_data_file_reads_to_the_same_block()
    {
        var data = Read("""
            {"particles": [{"burst": 4, "lifetime": 1, "model": "item:43981", "spinAxis": [0, 0, 1], "spin": [90, 180],
                            "orbit": {"axis": [0, 1, 0], "radius": 1.5, "degreesPerSecond": [180, 360], "phaseDegrees": 45, "comment": "a ring"}},
                           {"burst": 4, "lifetime": 1, "model": "prop:Prop_Lantern_01"}]}
            """);
        var code = new VfxBlock
        {
            Particles =
            [
                Burst with { Model = Sword, SpinAxis = new Vector3(0, 0, 1), Spin = (90f, 180f),
                             Orbit = new ParticleOrbit(new Vector3(0, 1, 0), 1.5f, (180f, 360f), 45) },
                Burst with { Model = Lantern },
            ],
        };
        Assert.Equal(code.Particles![0], data.Particles![0]);
        Assert.Equal(code.Particles[1], data.Particles[1]);
        // and the builder gets one canonical key, whichever form the file used
        Assert.Equal(Compiler.VfxDefinition(code).ToJsonString(), Compiler.VfxDefinition(data).ToJsonString());
        Assert.Equal(0f, Read("""{"particles": [{"burst": 1, "model": "prop:P", "orbit": {"axis": [1, 0, 0], "radius": 2, "degreesPerSecond": 30}}]}""")
            .Particles![0].Orbit!.PhaseDegrees);
    }

    [Theory]
    [InlineData("\"live\"", "never stored")]
    [InlineData("\"none\"", "names no model")]
    [InlineData("\"item:0\"", "model key")]
    [InlineData("\"item:0x123456789\"", "model key")]
    [InlineData("\"prop:\"", "model key")]
    [InlineData("\"prop: padded\"", "model key")]
    [InlineData("\"prop:\\u00a0Lantern\"", "model key")]
    [InlineData("\"prop:Lantern\\u3000\"", "model key")]
    [InlineData("\"prop:a\\u0085b\"", "model key")]
    [InlineData("\"Prop_Lantern_01\"", "model key")]
    [InlineData("42", "model key")]
    [InlineData("{\"item\": 1}", "model key")]
    public void A_data_file_names_a_model_by_a_portable_key(string model, string says)
    {
        var e = Assert.ThrowsAny<JsonException>(() => Read($$"""{"particles": [{"burst": 1, "model": {{model}}}]}"""));
        Assert.Contains(says, e.Message);
    }

    [Theory]
    [InlineData("""{"radius": 1, "degreesPerSecond": 30}""", "axis")]
    [InlineData("""{"axis": [0, 1, 0], "degreesPerSecond": 30}""", "radius")]
    [InlineData("""{"axis": [0, 1, 0], "radius": 1}""", "degreesPerSecond")]
    public void An_orbit_in_a_data_file_needs_its_axis_radius_and_rate(string orbit, string missing)
    {
        // as the native builder says (orbit.<field>: required); before, a missing one read as 0 here
        var e = Assert.ThrowsAny<JsonException>(() => Read($$"""{"particles": [{"burst": 1, "model": "prop:P", "orbit": {{orbit}}}]}"""));
        Assert.Contains(missing, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0f, Read("""{"particles": [{"burst": 1, "model": "prop:P", "orbit": {"axis": [0, 1, 0], "radius": 1, "degreesPerSecond": 30}}]}""")
            .Particles![0].Orbit!.PhaseDegrees);
    }

    [Fact]
    public void A_live_or_empty_reference_is_refused_in_code_and_never_written()
    {
        Refused(Burst with { Model = GameModelRef.None }, "particles[0].model");
        var live = GameModelRef.Live(new EntityRef(new EntityId(1234), 77), session: 9, clientWorld: true, "Held sword");
        var e = Refused(Burst with { Model = live }, "particles[0].model");
        Assert.Contains("never stored", e.Message);
        Assert.ThrowsAny<JsonException>(() => Compiler.VfxDefinition(new VfxBlock { Particles = [Burst with { Model = live }] }));
    }

    [Fact]
    public void Orbit_turns_a_model_only_and_a_camera_facing_quad_has_no_spin_axis()
    {
        Refused(Burst with { SpinAxis = Vector3.UnitX }, "particles[0].spinAxis");
        Refused(Burst with { Orbit = new ParticleOrbit(Vector3.UnitY, 1f, 90f) }, "particles[0].orbit");
        Lower(new VfxBlock { Particles = [Burst with { Model = Lantern, SpinAxis = new Vector3(3, 0, 4), Orbit = new ParticleOrbit(Vector3.UnitZ, 0f, (-90f, 90f), -720f) }] });
    }

    [Fact]
    public void Spin_axis_turns_a_quad_that_does_not_face_the_camera()
    {
        var flat = Burst with { Mesh = ParticleMesh.QuadXz, Spin = 90f, SpinAxis = Vector3.UnitY };
        Lower(new VfxBlock { Particles = [flat] });
        Lower(new VfxBlock { Particles = [Burst with { FaceCamera = false, SpinAxis = Vector3.UnitX }] });
        Assert.Equal("[0,1,0]", Json(new VfxBlock { Particles = [flat] }).GetProperty("particles")[0].GetProperty("spinAxis").GetRawText());
        var e = Refused(Burst with { SpinAxis = Vector3.UnitY }, "particles[0].spinAxis");
        Assert.Contains("faces the camera", e.Message);
        Refused(flat with { FaceCamera = true }, "particles[0].spinAxis");
        Refused(flat with { SpinAxis = Vector3.Zero }, "particles[0].spinAxis");
    }

    [Fact]
    public void A_mods_own_prop_names_a_model_particle()
    {
        // a prop block's template is "<mod>.<name>.prop": what a model particle looks up by name, so a mod's own glTF draws as a particle
        var root = Directory.CreateTempSubdirectory("kiln-shard").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "models"));
            File.WriteAllBytes(Path.Combine(root, "models", "shard.glb"), []);   // lowering only needs the file's place: kiln cook reads it
            var mod = new ModBlocks("model-particles", 1) { ManifestClients = "mod", BootDirectory = root };
            var prop = Compiler.Lower(mod, "shard", new PropBlock { Name = "Crystal Shard", Visual = new VisualBlock { Model = "models/shard.glb" } }).Low.Json;
            var name = prop["templates"]![0]!["name"]!.GetValue<string>();
            Assert.Equal("model-particles.shard.prop", name);
            var p = Json(new VfxBlock { Particles = [Burst with { Model = GameModelRef.Prop(name) }] }).GetProperty("particles")[0];
            Assert.Equal("prop:model-particles.shard.prop", p.GetProperty("model").GetString());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Ground_and_across_lay_a_quad_of_their_own()
    {
        var ground = Burst with { Align = ParticleAlign.Ground, Spin = 90f };
        var across = Burst with { Align = ParticleAlign.Across, AlignAxis = Vector3.UnitZ };
        var json = Json(new VfxBlock { Particles = [ground, across] }).GetProperty("particles");
        Assert.Equal("ground", json[0].GetProperty("align").GetString());
        Assert.Equal("across", json[1].GetProperty("align").GetString());
        Assert.Equal("[0,0,1]", json[1].GetProperty("alignAxis").GetRawText());
        Lower(new VfxBlock { Particles = [ground, across, Burst with { Align = ParticleAlign.Across }] });
        Refused(ground with { Mesh = ParticleMesh.QuadXz }, "particles[0].mesh");
        Refused(ground with { FaceCamera = true }, "particles[0].faceCamera");
        Refused(ground with { SpinAxis = Vector3.UnitY }, "particles[0].spinAxis");
        Refused(ground with { AlignAxis = Vector3.UnitY }, "particles[0].alignAxis");
        Refused(ground with { Stretch = 1f }, "particles[0].stretch");
        Refused(across with { AlignAxis = Vector3.Zero }, "particles[0].alignAxis");
        Refused(Burst with { Model = Lantern, AlignAxis = Vector3.UnitY }, "particles[0].alignAxis");
    }

    [Fact]
    public void Axes_need_a_direction_and_the_orbit_sane_numbers()
    {
        var m = Burst with { Model = Lantern };
        Refused(m with { SpinAxis = Vector3.Zero }, "particles[0].spinAxis");
        Refused(m with { SpinAxis = new Vector3(float.NaN, 1, 0) }, "particles[0].spinAxis");
        Refused(m with { Orbit = new ParticleOrbit(Vector3.Zero, 1f, 90f) }, "particles[0].orbit.axis");
        Refused(m with { Orbit = new ParticleOrbit(Vector3.UnitY, -1f, 90f) }, "particles[0].orbit.radius");
        Refused(m with { Orbit = new ParticleOrbit(Vector3.UnitY, float.PositiveInfinity, 90f) }, "particles[0].orbit.radius");
        Refused(m with { Orbit = new ParticleOrbit(Vector3.UnitY, 1f, (90f, 10f)) }, "particles[0].orbit.degreesPerSecond");
        Refused(m with { Orbit = new ParticleOrbit(Vector3.UnitY, 1f, float.NaN) }, "particles[0].orbit.degreesPerSecond");
        Refused(m with { Orbit = new ParticleOrbit(Vector3.UnitY, 1f, 90f, float.NaN) }, "particles[0].orbit.phaseDegrees");
    }

    [Fact]
    public void A_model_particle_refuses_the_quads_look()
    {
        var m = Burst with { Model = Sword };
        var look = new (string Field, ParticleBlock Particle)[]
        {
            ("texture", m with { Texture = "vfx/spark.png" }), ("sampler", m with { Sampler = Sampler.Clamp }), ("flipbook", m with { Flipbook = new Flipbook { Columns = 2, Rows = 2 } }),
            ("mesh", m with { Mesh = ParticleMesh.Quad }), ("shader", m with { Shader = new ParticleShader("shaders/build/swirl.spv") }), ("blend", m with { Blend = Blend.Additive }),
            ("lit", m with { Lit = true }), ("faceCamera", m with { FaceCamera = true }), ("depthFade", m with { DepthFade = 0.2f }), ("emissive", m with { Emissive = 0.5f }),
            ("align", m with { Align = ParticleAlign.Camera }), ("material", m with { Material = new MaterialRef("glow") }),
        };
        foreach (var (field, particle) in look)
        {
            var e = Refused(particle, $"particles[0].{field}");
            Assert.Contains("own materials", e.Message);
        }
        // stretch needs align: velocity, and C# says that first (the builder says both): refused at its field either way
        Refused(m with { Stretch = 2f }, "particles[0].stretch");
    }

    [Fact]
    public void An_orbit_has_a_display_name()
    {
        Assert.Equal("Orbit 1.5 m at 180 to 360 degrees/s", new ParticleOrbit(Vector3.UnitY, 1.5f, (180f, 360f)).DisplayName);
        Assert.Equal("Orbit 0 m at -90 degrees/s", new ParticleOrbit(Vector3.UnitY, 0f, -90f).DisplayName);
        Assert.False(string.IsNullOrEmpty(new ParticleOrbit(default, default, default).DisplayName));
    }

    [Fact]
    public void A_plays_own_model_is_not_in_the_api()
    {
        // held with no public surface (no qualified per-recipient source of a live model): a data file that names one is refused
        var e = Assert.ThrowsAny<JsonException>(() => Read("""{"particles": [{"burst": 1, "model": "prop:P", "usePlaybackModel": true}]}"""));
        Assert.Contains("usePlaybackModel", e.Message);
        Assert.Null(typeof(ParticleBlock).GetProperty("UsePlaybackModel"));
        Assert.Null(typeof(VfxParams).GetMethod("WithModel"));
    }
}

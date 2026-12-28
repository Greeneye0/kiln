// SPDX-License-Identifier: MIT
// A body's cloth and chains (Npc/NpcPhysics.cs, docs/kiln/modding/npc-blocks.md#model-physics): the typed and the JSON form are one request, byte for byte the cook's
// (tools/modelcook/tests/test_physics_input.py SpecHash holds the same hashes), their checks name the field, a body asks for what its build
// cooked, and a mod hears once that its cloth waits for a game test.
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class ModelPhysicsTests : IDisposable
{
    // The cook's spec hash of the same request (tools/modelcook/cook/physics.py spec_hash): keep both tests' values equal.
    internal const string FullHash = "e5c0cae78d515c24b5e5ec5301716a18b3de6f0278709821363d6c6c2b11b5f1";
    internal const string MinimalHash = "48447f8115000ff8fb08bf190e914f9ebd9e8367f9ddea662c3aa179cea5b2f4";

    private const string Json = """
        { "model": "models/cape.gltf",
          "cloth": [ { "mesh": 0, "primitive": 1, "particleIds": [7, 3, 3, 9], "pin": [1, 0, 0.25], "massKg": 0.3,
                       "colliders": [ { "type": "sphere", "x": 0, "y": 1.5, "z": -0.1, "radius": 0.15, "joint": "spine" },
                                      { "type": "capsule", "a": { "x": 0.1, "y": 1, "z": 0, "radius": 0.1, "joint": "j2" },
                                                           "b": { "x": 0.1, "y": 0.4, "z": 0, "radius": 0.08, "joint": "j2" } } ] } ],
          "chains": [ { "rootJoint": "zöpf_0", "tipJoint": "zöpf_2", "particleRadius": 0.02 } ] }
        """;

    private static BodyBlock Typed() => new()
    {
        Model = "models/cape.gltf",
        Cloth =
        [
            new ModelClothBlock
            {
                Mesh = 0, Primitive = 1, ParticleIds = [7, 3, 3, 9], Pin = [1, 0, 0.25], MassKg = 0.3,
                Colliders = [new ClothSphereBlock(0, 1.5, -0.1, 0.15, "spine"), new ClothCapsuleBlock(new(0.1, 1, 0, 0.1, "j2"), new(0.1, 0.4, 0, 0.08, "j2"))],
            },
        ],
        Chains = [new ModelChainBlock { RootJoint = "zöpf_0", TipJoint = "zöpf_2", ParticleRadius = 0.02 }],
    };

    private static ModBlocks Mod(string id) => new(id, 1);

    private readonly Func<string, bool> _held = NpcPhysics.IsHeld;

    public void Dispose() => NpcPhysics.IsHeld = _held;

    [Fact]
    public void The_typed_and_the_json_form_are_one_request_and_the_cooks()
    {
        var typed = NpcPhysics.SpecBytes(Typed());
        var json = NpcPhysics.SpecBytes(BlockJson.Parse<BodyBlock>(Json));
        Assert.NotNull(typed);
        Assert.Equal(typed, json);
        Assert.Equal(FullHash, NpcPhysics.SpecHash(Typed()));
        Assert.Equal(MinimalHash, NpcPhysics.SpecHash(new BodyBlock { Model = "m.gltf", Cloth = [new ModelClothBlock { Pin = [1] }] }));
        Assert.Null(NpcPhysics.SpecHash(new BodyBlock { Model = "m.gltf" }));
        Assert.Null(NpcPhysics.SpecHash(new BodyBlock { Model = "m.gltf", Cloth = [], Chains = [] }));
        // any change is another request
        Assert.NotEqual(FullHash, NpcPhysics.SpecHash(Typed() with { Chains = [new ModelChainBlock { RootJoint = "zöpf_0", TipJoint = "zöpf_2", ParticleRadius = 0.03 }] }));
    }

    // The same request the cook's test hashes (tools/modelcook/tests/test_chains.py): a chain with spheres is another request,
    // one without is written as before chains had any.
    [Fact]
    public void A_chains_spheres_are_part_of_the_request_and_only_spheres_on_joints()
    {
        var ball = new ClothSphereBlock(0.2, 1.4, 0.1, 0.12, "spine");
        BodyBlock Body(params ClothColliderBlock[] spheres) => new() { Model = "m.gltf", Chains = [new ModelChainBlock { RootJoint = "a", TipJoint = "b", Colliders = spheres }] };
        const string json = """
            { "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b",
              "colliders": [ { "type": "sphere", "x": 0.2, "y": 1.4, "z": 0.1, "radius": 0.12, "joint": "spine" } ] } ] }
            """;
        Assert.Equal(NpcPhysics.SpecBytes(Body(ball)), NpcPhysics.SpecBytes(BlockJson.Parse<BodyBlock>(json)));
        var text = System.Text.Encoding.UTF8.GetString(NpcPhysics.SpecBytes(Body(ball))!);
        Assert.Contains("l8[", text);
        Assert.Contains("l7[", System.Text.Encoding.UTF8.GetString(NpcPhysics.SpecBytes(Body())!));
        Assert.DoesNotContain("l8[", System.Text.Encoding.UTF8.GetString(NpcPhysics.SpecBytes(Body())!));

        var ctx = new BlockContext(Mod("m"), "pendant");
        NpcPhysics.Check(ctx, Body(ball, ball, ball, ball), "body");
        NpcPhysics.Check(ctx, Body(ball, ball, ball, ball, ball), "body");  // the game uses none of five: the cook says so
        foreach (var (bad, field) in new (ClothColliderBlock[], string)[]
        {
            ([new ClothCapsuleBlock(ball, ball with { Y = 1 })], "body.chains[0].colliders[0].type"),
            ([ball with { Joint = null }], "body.chains[0].colliders[0].joint"),
            ([ball with { Radius = 0 }], "body.chains[0].colliders[0].radius"),
        })
            Assert.Equal(field, Assert.Throws<BlockError>(() => NpcPhysics.Check(ctx, Body(bad), "body")).Field);
    }

#pragma warning disable KILNX037  // the four optional fields of 0.2.0-dev.33.34
    // tools/modelcook/tests/test_chains.py hashes the same two requests to the same values
    [Fact]
    public void The_four_fields_a_chain_may_give_are_part_of_the_request_as_the_cook_writes_it()
    {
        static BodyBlock Body(ModelChainBlock chain) => new() { Model = "m.gltf", Chains = [chain] };
        var plain = new ModelChainBlock { RootJoint = "a", TipJoint = "b" };
        var allFour = plain with { GravityScale = 0.2, AngleLimit = 40, Reach = [0.1, 0.25], Inertia = 0.5 };
        var oneAndASphere = plain with { Reach = [0.5], Colliders = [new ClothSphereBlock(0.2, 1.4, 0.1, 0.12, "spine")] };
        Assert.Equal("7f7e0d38227865caa6a39a07dd65e6086d6d0b8fcb07410c9193024c1b247e06", NpcPhysics.SpecHash(Body(allFour)));
        Assert.Equal("ae42f3043bf4574a76b77db09ad8c3a90f49c199d9cfd3f29fa5ecf76a2a82e8", NpcPhysics.SpecHash(Body(oneAndASphere)));
        const string json = """
            { "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "reach": 0.5,
              "colliders": [ { "type": "sphere", "x": 0.2, "y": 1.4, "z": 0.1, "radius": 0.12, "joint": "spine" } ] } ] }
            """;
        Assert.Equal(NpcPhysics.SpecBytes(Body(oneAndASphere)), NpcPhysics.SpecBytes(BlockJson.Parse<BodyBlock>(json)));
        Assert.Equal(NpcPhysics.SpecBytes(Body(allFour)), NpcPhysics.SpecBytes(BlockJson.Parse<BodyBlock>(
            """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "gravityScale": 0.2, "angleLimit": 40, "reach": [0.1, 0.25], "inertia": 0.5 } ] }""")));

        var ctx = new BlockContext(Mod("m"), "pendant");
        NpcPhysics.Check(ctx, Body(allFour), "body");
        NpcPhysics.Check(ctx, Body(plain with { GravityScale = 2.55, AngleLimit = 180, Reach = [0, 0, 0, 0, 0, 0, 0], Inertia = 2 }), "body");
        foreach (var (bad, field) in new (ModelChainBlock, string)[]
        {
            (plain with { GravityScale = 2.6 }, "body.chains[0].gravityScale"),
            (plain with { GravityScale = -0.1 }, "body.chains[0].gravityScale"),
            (plain with { AngleLimit = 181 }, "body.chains[0].angleLimit"),
            (plain with { Inertia = double.NaN }, "body.chains[0].inertia"),
            (plain with { Reach = [] }, "body.chains[0].reach"),
            (plain with { Reach = [1, 1, 1, 1, 1, 1, 1, 1] }, "body.chains[0].reach"),
            (plain with { Reach = [1, -1] }, "body.chains[0].reach[1]"),
        })
            Assert.Equal(field, Assert.Throws<BlockError>(() => NpcPhysics.Check(ctx, Body(bad), "body")).Field);
    }

    // tools/modelcook/tests/test_chains.py hashes the same two requests to the same values
    [Fact]
    public void Wind_is_part_of_the_request_and_none_is_the_request_as_before()
    {
        static BodyBlock Body(ModelChainBlock chain) => new() { Model = "m.gltf", Chains = [chain] };
        var plain = new ModelChainBlock { RootJoint = "a", TipJoint = "b" };
        Assert.Equal("869d53a7e4559ac9dc3cac89456fe220cf80edcd6a418baf36a9f7e7180a5f0e", NpcPhysics.SpecHash(Body(plain with { Wind = 1 })));
        Assert.Equal("4ab8eb3af9fdd2c8b5b2a292fec3eb7b374b76ab52bfb68ae86ce22904e68ac6", NpcPhysics.SpecHash(Body(
            plain with { GravityScale = 0.2, AngleLimit = 40, Reach = [0.1, 0.25], Inertia = 0.5, Wind = 1.5 })));
        Assert.Equal(NpcPhysics.SpecBytes(Body(plain)), NpcPhysics.SpecBytes(Body(plain with { Wind = 0 })));
        Assert.Equal(NpcPhysics.SpecBytes(Body(plain with { Wind = 1 })), NpcPhysics.SpecBytes(BlockJson.Parse<BodyBlock>(
            """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "wind": 1 } ] }""")));

        var ctx = new BlockContext(Mod("m"), "pendant");
        foreach (var fine in new double?[] { null, 0, 0.5, 10 }) NpcPhysics.Check(ctx, Body(plain with { Wind = fine }), "body");
        Assert.Empty(ctx.Warnings);
        NpcPhysics.Check(ctx, Body(plain with { Wind = 1e30 }), "body");  // said, never refused
        Assert.Equal("body.chains[0].wind", Assert.Single(ctx.Warnings).Field);
        foreach (var bad in new[] { -0.1, double.NaN, double.PositiveInfinity, 1e39 })
            Assert.Equal("body.chains[0].wind", Assert.Throws<BlockError>(() => NpcPhysics.Check(ctx, Body(plain with { Wind = bad }), "body")).Field);
    }
#pragma warning restore KILNX037

    [Fact]
    public void The_json_form_round_trips_and_names_each_collider_by_type()
    {
        var text = JsonSerializer.Serialize(Typed(), BlockJson.SharedOptions);
        var node = JsonNode.Parse(text)!;
        Assert.Equal("sphere", (string?)node["cloth"]![0]!["colliders"]![0]!["type"]);
        Assert.Equal("capsule", (string?)node["cloth"]![0]!["colliders"]![1]!["type"]);
        Assert.Null(node["cloth"]![0]!["colliders"]![1]!["a"]!["type"]);
        Assert.Equal(NpcPhysics.SpecBytes(Typed()), NpcPhysics.SpecBytes(BlockJson.Parse<BodyBlock>(text)));
        // an end of a capsule has no "type" (the cook refuses it too), and a collider needs one
        Assert.Throws<JsonException>(() => BlockJson.Parse<BodyBlock>(Json.Replace("\"a\": { \"x\"", "\"a\": { \"type\": \"sphere\", \"x\"")));
        // (System.Text.Json says so with NotSupportedException; the block loader reports it as the block's error, as for every "type")
        Assert.Throws<NotSupportedException>(() => BlockJson.Parse<BodyBlock>(Json.Replace("{ \"type\": \"sphere\", ", "{ ")));
        Assert.Throws<JsonException>(() => BlockJson.Parse<BodyBlock>(Json.Replace("\"massKg\"", "\"mass\"")));
    }

    private static BlockError Refused(BodyBlock body) => Assert.Throws<BlockError>(() => Compiler.Define(Mod("phys-refused"), "cape", body));

    public static TheoryData<string, string, string> Refusals() => new()
    {
        { "cloth[0].pin[1]", "1.5 is outside [0, 1]", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1, 1.5] } ] }""" },
        { "cloth[0].pin", "one value", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0 } ] }""" },
        { "cloth[0].pin", "2 values for 3 particles", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "particleIds": [0, 1, 2], "pin": [1, 0] } ] }""" },
        { "cloth[0].particleIds[1]", "-1 is outside", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "particleIds": [0, -1], "pin": [1, 0] } ] }""" },
        { "cloth[0].mesh", "-2 is outside", """{ "model": "m.gltf", "cloth": [ { "mesh": -2, "primitive": 0, "pin": [1] } ] }""" },
        { "cloth[0].massKg", "0 must be above 0", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "massKg": 0 } ] }""" },
        { "cloth[1]", "already cloth in cloth[0]", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1] }, { "mesh": 0, "primitive": 0, "pin": [1] } ] }""" },
        { "cloth[0].colliders[0].radius", "0 must be above 0", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "colliders": [ { "type": "sphere", "x": 0, "y": 0, "z": 0, "radius": 0 } ] } ] }""" },
        { "cloth[0].colliders[0].b.joint", "both ends of a capsule follow one joint", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "colliders": [ { "type": "capsule", "a": { "x": 0, "y": 0, "z": 0, "radius": 1, "joint": "a" }, "b": { "x": 0, "y": 1, "z": 0, "radius": 1, "joint": "b" } } ] } ] }""" },
        { "cloth[0].colliders[0]", "at one point", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "colliders": [ { "type": "capsule", "a": { "x": 0, "y": 0, "z": 0, "radius": 1 }, "b": { "x": 0, "y": 0, "z": 0, "radius": 1 } } ] } ] }""" },
        { "chains[0].tipJoint", "is the root too", """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "a" } ] }""" },
        { "chains[0].rootJoint", "a joint's name", """{ "model": "m.gltf", "chains": [ { "tipJoint": "a" } ] }""" },
        { "chains[0].particleMassKg", "0 must be above 0", """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "particleMassKg": 0 } ] }""" },
        { "chains[0].particleRadius", "u16 millimetres", """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "particleRadius": 70 } ] }""" },
        { "chains[1]", "already declared in chains[0]", """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b" }, { "rootJoint": "a", "tipJoint": "b", "damping": 0.5 } ] }""" },
        { "cloth", "a game body has its own", """{ "like": "vukah", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1] } ] }""" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Each_refusal_names_its_field(string field, string text, string json)
    {
        var e = Refused(BlockJson.Parse<BodyBlock>(json));
        Assert.Equal(field, e.Field);
        Assert.Contains(text, e.Problem, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> OutOfRangeWarnings() => new()
    {
        { "cloth[0].massKg", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "massKg": 250 } ] }""" },
        { "cloth[0].gravity", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "gravity": 51 } ] }""" },
        { "cloth[0].damping", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "damping": 1 } ] }""" },
        { "cloth[0].stiffness", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "stiffness": 0 } ] }""" },
        { "cloth[0].colliders[0].radius", """{ "model": "m.gltf", "cloth": [ { "mesh": 0, "primitive": 0, "pin": [1], "colliders": [ { "type": "sphere", "x": 0, "y": 0, "z": 0, "radius": 9 } ] } ] }""" },
        { "chains[0].stiffness", """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "stiffness": 0.5 } ] }""" },
        { "chains[0].particleRadius", """{ "model": "m.gltf", "chains": [ { "rootJoint": "a", "tipJoint": "b", "particleRadius": 2 } ] }""" },
        { "scale", """{ "model": "m.gltf", "scale": 2, "chains": [ { "rootJoint": "a", "tipJoint": "b" } ] }""" },
    };

    [Theory]
    [MemberData(nameof(OutOfRangeWarnings))]
    public void Values_outside_known_ranges_warn_and_define(string field, string json)
    {
        NpcPhysics.IsHeld = _ => false;
        var mod = Mod("phys-warn");
        Compiler.Define(mod, "cape", BlockJson.Parse<BodyBlock>(json));
        Assert.Contains(mod.Warnings, w => w.Contains(field, StringComparison.Ordinal));
    }

    [Fact]
    public void The_models_colliders_count_each_once_and_only_the_formats_255_is_refused()
    {
        ClothColliderBlock S(int i) => new ClothSphereBlock(i, 0, 0, 0.1);
        var same = Enumerable.Range(0, 20).Select(S).ToList();
        Compiler.Define(Mod("phys-colliders"), "cape", new BodyBlock
        {
            Model = "m.gltf",
            Cloth = [new ModelClothBlock { Pin = [1], Colliders = same }, new ModelClothBlock { Mesh = 1, Pin = [1], Colliders = same }],
        });
        // above 32 spheres the game uses none of them: the cook warns, the block is the author's
        Compiler.Define(Mod("phys-colliders-33"), "cape", new BodyBlock
        {
            Model = "m.gltf",
            Cloth = [new ModelClothBlock { Pin = [1], Colliders = same }, new ModelClothBlock { Mesh = 1, Pin = [1], Colliders = Enumerable.Range(20, 13).Select(S).ToList() }],
        });
        var e = Refused(new BodyBlock { Model = "m.gltf", Cloth = [new ModelClothBlock { Pin = [1], Colliders = Enumerable.Range(0, 256).Select(S).ToList() }] });
        Assert.Equal("cloth", e.Field);
        Assert.Contains("256 colliders", e.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_scaled_body_on_a_model_with_physics_from_physics_json_warns_not_refuses()
    {
        var ctx = new BlockContext(Mod("phys-scaled"), "creature golem");
        var side = new JsonObject { ["physics"] = new JsonObject { ["spec"] = FullHash, ["cloth"] = 1, ["chains"] = 0 } };
        // the body names no cloth itself: its model's cloth comes from assets/physics.json; scale != 1 warns and loads
        NpcPhysics.CheckCooked(ctx, new BodyBlock { Model = "models/cape.gltf", Scale = 2 }, side, "models/cape", "body");
        Assert.Contains(ctx.Warnings, w => w.Field == "body.scale" && w.Note.Contains("scale 1", StringComparison.Ordinal));
        // scale 1, or a model without physics, warns nothing
        var clean = new BlockContext(Mod("phys-scaled-ok"), "creature golem");
        NpcPhysics.CheckCooked(clean, new BodyBlock { Model = "models/cape.gltf", Scale = 1 }, side, "models/cape", "body");
        NpcPhysics.CheckCooked(clean, new BodyBlock { Model = "models/cape.gltf", Scale = 2 }, new JsonObject { ["guid"] = Guid.Empty.ToString() }, "models/cape", "body");
        Assert.Empty(clean.Warnings);
    }

    [Fact]
    public void Null_colliders_are_no_colliders()
    {
        var none = new BodyBlock { Model = "m.gltf", Cloth = [new ModelClothBlock { Pin = [1], Colliders = null! }] };
        Assert.Equal(NpcPhysics.SpecBytes(new BodyBlock { Model = "m.gltf", Cloth = [new ModelClothBlock { Pin = [1] }] }), NpcPhysics.SpecBytes(none));
        Compiler.Define(Mod("phys-null-colliders"), "cape", none);
    }

    [Fact]
    public void A_body_asks_for_what_its_build_cooked()
    {
        var ctx = new BlockContext(Mod("phys-cooked"), "creature golem");
        var body = Typed();
        NpcPhysics.CheckCooked(ctx, body, new JsonObject { ["physics"] = new JsonObject { ["spec"] = FullHash, ["cloth"] = 1, ["chains"] = 1 } }, "models/cape", "body");
        var missing = Assert.Throws<BlockError>(() => NpcPhysics.CheckCooked(ctx, body, new JsonObject { ["guid"] = Guid.Empty.ToString() }, "models/cape", "body"));
        Assert.Equal("body.cloth", missing.Field);
        Assert.Contains("cooked without cloth or chains", missing.Problem, StringComparison.Ordinal);
        Assert.Contains("never while the game runs", missing.Problem, StringComparison.Ordinal);
        var other = Assert.Throws<BlockError>(() => NpcPhysics.CheckCooked(ctx, body, new JsonObject { ["physics"] = new JsonObject { ["spec"] = MinimalHash } }, "models/cape", "body"));
        Assert.Contains("cooked with other cloth or chains", other.Problem, StringComparison.Ordinal);
        // a body without cloth asks nothing: its model may have cloth from assets/physics.json
        NpcPhysics.CheckCooked(ctx, new BodyBlock { Model = "models/cape.gltf" }, new JsonObject { ["physics"] = new JsonObject { ["spec"] = FullHash } }, "models/cape", "body");
        var chainsOnly = Assert.Throws<BlockError>(() => NpcPhysics.CheckCooked(ctx, new BodyBlock { Model = "m.gltf", Chains = [new ModelChainBlock { RootJoint = "a", TipJoint = "b" }] }, new JsonObject(), "m", "body"));
        Assert.Equal("body.chains", chainsOnly.Field);
    }

    [Fact]
    public void A_held_row_is_said_once_per_mod()
    {
        NpcPhysics.IsHeld = name => name is NpcPhysics.ClothRow or NpcPhysics.ChainsRow;
        var mod = Mod("phys-held");
        Compiler.Define(mod, "cape", Typed() with { Chains = null });
        Compiler.Define(mod, "cloak", Typed() with { Chains = null, Model = "models/cloak.gltf" });
        Assert.Single(mod.Warnings, w => w.StartsWith("modelcook.cloth:", StringComparison.Ordinal));
        Assert.DoesNotContain(mod.Warnings, w => w.StartsWith("modelcook.chains2:", StringComparison.Ordinal));
        Compiler.Define(mod, "pendant", new BodyBlock { Model = "models/pendant.gltf", Chains = [new ModelChainBlock { RootJoint = "a", TipJoint = "b" }] });
        Assert.Single(mod.Warnings, w => w.StartsWith("modelcook.chains2:", StringComparison.Ordinal));
        Assert.Equal(2, mod.Warnings.Count);
        Assert.Contains("\"preview\" in kiln.json", mod.Warnings[0], StringComparison.Ordinal);
        // another mod hears it too
        var other = Mod("phys-held-2");
        Compiler.Define(other, "cape", Typed() with { Chains = null });
        Assert.Single(other.Warnings);
    }

    [Fact]
    public void Nothing_is_said_when_the_row_is_open_or_the_body_has_no_physics()
    {
        NpcPhysics.IsHeld = _ => false;
        var mod = Mod("phys-open");
        Compiler.Define(mod, "cape", Typed());
        Assert.Empty(mod.Warnings);
        NpcPhysics.IsHeld = _ => true;
        var plain = Mod("phys-plain");
        Compiler.Define(plain, "golem", new BodyBlock { Model = "models/golem.gltf" });
        Assert.Empty(plain.Warnings);
    }
}

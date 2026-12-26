// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Numerics;
using Xunit;

namespace Kiln.BlockTests;

public sealed class NpcBodyLoweringTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();
    public void Dispose() => _npc.Dispose();

    private static JsonNode Vector() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "npc-motion-vector.json")))!;

    [Fact]
    public void Managed_bindings_match_the_shared_cook_vector()
    {
        var vector = Vector();
        var mod = vector["mod"]!.GetValue<string>();
        var graph = vector["graph"]!;
        var states = graph["states"]!.AsObject().ToDictionary(x => x.Key, x =>
            (Convert.ToUInt32(x.Value!["id"]!.GetValue<string>()[2..], 16),
             (Guid?)Guid.Parse(x.Value["guid"]!.GetValue<string>()), (string?)x.Value["engine"]));
        var cooked = new NpcCompiler.Graph(graph["name"]!.GetValue<string>(), Guid.Parse((string)graph["guid"]!),
            Guid.Parse((string)graph["skeleton"]!), states, graph["slots"]!.AsObject().ToDictionary(x => x.Key, x => (int)x.Value!), false);
        var rows = NpcBodyRig.Bindings(new BlockContext(new ModBlocks(mod, 1), "npc tobin"),
            BlockJson.Parse<NpcMotionsBlock>(vector["motions"]!.ToJsonString()), mod,
            BlockJson.Parse<AnimationBlock>(vector["animation"]!.ToJsonString()), cooked, (clip, loopDefault) =>
            {
                var key = $"rig.{clip.Name}" + ((clip.Loop ?? loopDefault) ? "" : ".once");
                return (double?)vector["clips"]!["clips"]![key]!["duration"] / (clip.Speed ?? 1);
            });
        Assert.True(JsonNode.DeepEquals(vector["expected"], rows), rows.ToJsonString());
    }

    [Fact]
    public void Authored_lowering_reads_boot_sidecars_and_substitutes_the_Fisher_chassis()
    {
        using var fixture = new CookedBody();
        var file = fixture.Lower();
        Assert.Equal(Bodies.Fisher.Template, (string?)file["template"]);
        Assert.Equal(Bodies.Fisher.Tool, (string?)file["roster"]!["summonItem"]!["base"]);
        Assert.Equal(Bodies.Fisher.Workshop, (string?)file["roster"]!["workshop"]);
        var body = file["body"]!;
        Assert.Equal((string?)fixture.Vector["model"]!["guid"], (string?)body["model"]);
        Assert.Equal((string?)fixture.Vector["graph"]!["guid"], (string?)body["graph"]);
        Assert.Equal((string?)fixture.Vector["model"]!["skeleton"], (string?)body["skeleton"]);
        Assert.True(JsonNode.DeepEquals(fixture.Vector["body"]!["size"], body["size"]));
        Assert.True(JsonNode.DeepEquals(fixture.Vector["expected"], body["bindings"]), body.ToJsonString());
    }

    [Fact]
    public void Named_points_require_the_right_cooked_slot_and_keep_unscaled_offsets()
    {
        using var fixture = new CookedBody();
        fixture.Vector["body"]!["attachmentPoints"] = JsonNode.Parse("""
            [{"name":"badge","slot":"handR","offset":[0.25,0.5,-1]}]
            """);
        fixture.Vector["graph"]!["slotJoints"] = JsonNode.Parse("""{"HandR":"hand"}""");
        fixture.Vector["graph"]!["jointCount"] = 25;
        fixture.Write();

        var handle = Assert.IsType<NpcHandle>(fixture.Define());
        Assert.False(handle.AttachmentPoints.ContainsKey("Badge"));
        var point = handle.AttachmentPoints["badge"];
        Assert.Equal(Slot.HandR, point.Slot);
        Assert.Equal((int)fixture.Vector["graph"]!["slots"]!["HandR"]!, point.JointIndex);
        Assert.Equal(Guid.Parse((string)fixture.Vector["graph"]!["guid"]!), point.Graph);
        Assert.Equal(new Vector3(.25f, .5f, -1), point.OffsetUnscaled);
        Assert.Equal(new Vector3(.5f, 1, -2), point.OffsetMetres(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => point.OffsetMetres(0));

        var jointIndex = point.JointIndex;
        fixture.Vector["graph"]!["slots"]!["HandR"] = 25;
        fixture.Write();
        Assert.Equal("body.attachmentPoints[0].slot", Assert.Throws<BlockError>(() => fixture.Define()).Field);

        fixture.Vector["graph"]!["slots"]!["HandR"] = jointIndex;
        fixture.Vector["graph"]!["slotJoints"]!["HandR"] = "head";
        fixture.Write();
        Assert.Equal("body.attachmentPoints[0].slot", Assert.Throws<BlockError>(() => fixture.Define()).Field);
    }

    [Theory]
    [InlineData("skeleton", "body.model")]
    [InlineData("bounds", "body.size")]
    [InlineData("slots", "body.slots[Head]")]
    [InlineData("state-guid", "motions.bindings[11].state")]
    [InlineData("model", "body.model")]
    [InlineData("graph", "animation")]
    [InlineData("clips", "motions.optionalFallback")]
    [InlineData("source", "body.model")]
    public void Authored_lowering_checks_real_sidecars_and_names_the_bad_field(string change, string field)
    {
        using var fixture = new CookedBody();
        switch (change)
        {
            case "skeleton": fixture.Vector["model"]!["skeleton"] = Guid.NewGuid().ToString(); break;
            case "bounds": fixture.Vector["model"]!["boundingBox"]!["min"]!["y"] = -0.1; break;
            case "slots": fixture.Vector["graph"]!["slots"]!.AsObject().Remove("Head"); break;
            case "state-guid": fixture.Vector["graph"]!["states"]!["motion-interaction-0"]!["guid"] = null; break;
        }
        fixture.Write();
        if (change is "model" or "graph" or "clips" or "source") File.Delete(fixture.PathOf(change));
        Assert.Equal(field, Assert.Throws<BlockError>(() => fixture.Lower()).Field);
    }

    // A dedicated server's cook makes no renderer output: no <stem>.model.json. The model's GUID is the RenderModel row of the body
    // manifest (assets/cooked/npc-bodies.v1.json, skippedOnServer); the bounds are the client's to check.
    private static readonly Guid ServerModel = new("0d0e0a0d-beef-4c0d-8e00-000000000001");

    private static JsonNode Manifest(bool skipped = true) => JsonNode.Parse($$"""
        {"format":1,"sourceHash":"{{new string('c', 64)}}","sources":[],"bodies":{},"entries":[
          {"kind":"blob","file":"assets/cooked/models_rig.blob","producer":"modelcook","sourceHash":"{{new string('c', 64)}}","skippedOnServer":true,"sha256":null},
          {"kind":"resource","guid":"{{Guid.NewGuid()}}","type":"keen::RenderModel","part":0,"mode":"new","file":"assets/cooked/other_rig.bin","producer":"modelcook","sourceHash":"{{new string('c', 64)}}","skippedOnServer":true,"sha256":null},
          {"kind":"resource","guid":"{{ServerModel}}","type":"keen::RenderModel","part":0,"mode":"new","file":"assets/cooked/models_rig.bin","producer":"modelcook","sourceHash":"{{new string('c', 64)}}"{{(skipped ? ",\"skippedOnServer\":true,\"sha256\":null" : ",\"sha256\":\"" + new string('d', 64) + "\"")}}}
        ]}
        """)!;

    [Fact]
    public void A_dedicated_server_takes_the_model_from_the_body_manifest_when_the_cook_made_no_sidecar()
    {
        using var fixture = new CookedBody { Client = false };
        fixture.Vector["model"]!["boundingBox"]!["min"]!["y"] = -5;  // a bad box is the client's to find: the server has none
        fixture.Write();
        File.Delete(fixture.PathOf("model"));
        File.WriteAllText(fixture.PathOf("manifest"), Manifest().ToJsonString());
        var body = fixture.Lower()["body"]!;
        Assert.Equal(ServerModel.ToString(), (string?)body["model"]);
        Assert.Equal((string?)fixture.Vector["graph"]!["guid"], (string?)body["graph"]);
        Assert.Equal((string?)fixture.Vector["graph"]!["skeleton"], (string?)body["skeleton"]);
        Assert.True(JsonNode.DeepEquals(fixture.Vector["expected"], body["bindings"]), body.ToJsonString());
    }

    [Theory]
    [InlineData("box", "body.size")]
    [InlineData("axis", "body.size")]
    [InlineData("clips", "motions.optionalFallback")]
    [InlineData("duration", "motions.optionalFallback")]
    [InlineData("manifest", "body.model")]
    public void Malformed_cooked_sidecars_report_the_affected_block_field(string fault, string field)
    {
        using var fixture = new CookedBody { Client = false };
        switch (fault)
        {
            case "box": fixture.Vector["model"]!["boundingBox"] = 1; break;
            case "axis": fixture.Vector["model"]!["boundingBox"]!["min"]!["y"] = "invalid"; break;
            case "clips": fixture.Vector["clips"]!["clips"] = new JsonArray(); break;
            case "duration": fixture.Vector["clips"]!["clips"]!["rig.Pose"]!["duration"] = "invalid"; break;
        }
        fixture.Write();
        if (fault == "manifest")
        {
            File.Delete(fixture.PathOf("model"));
            File.WriteAllText(fixture.PathOf("manifest"), "[]");
        }
        Assert.Equal(field, Assert.Throws<BlockError>(() => fixture.Lower()).Field);
    }

    [Theory]
    [InlineData("graph", "animation")]
    [InlineData("model", "body.model")]
    [InlineData("clips", "motions.optionalFallback")]
    public void Duplicate_sidecar_fields_are_reported_as_block_errors(string kind, string field)
    {
        using var fixture = new CookedBody();
        var path = fixture.PathOf(kind);
        var json = File.ReadAllText(path);
        File.WriteAllText(path, json.Insert(1, "\"dup\":1,\"dup\":2,"));
        Assert.Equal(field, Assert.Throws<BlockError>(() => fixture.Lower()).Field);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unknown")]
    public void Authored_slots_are_validated_even_without_named_points(string fault)
    {
        var mod = new ModBlocks("rig-test", 1) { ManifestClients = "mod" };
        var slot = fault == "empty" ? Slot.Head : (Slot)255;
        var body = new BodyBlock { Model = "body.glb", Slots = new Dictionary<Slot, string> { [slot] = fault == "empty" ? " " : "head" } };
        Assert.Equal($"slots[{slot}]", Assert.Throws<BlockError>(() => Compiler.Lower(mod, "rig", body)).Field);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("missing")]
    [InlineData("inverted")]
    [InlineData("overflow")]
    [InlineData("floatOverflow")]
    public void Creature_bounds_reject_invalid_axes_before_emitting_template_fields(string fault)
    {
        using var fixture = new CookedBody();
        var box = fixture.Vector["model"]!["boundingBox"]!;
        switch (fault)
        {
            case "short": box["min"] = new JsonArray(0); break;
            case "missing": box["max"]!.AsObject().Remove("z"); break;
            case "inverted": box["min"]!["x"] = 5; break;
            case "overflow": box["max"]!["x"] = double.MaxValue; break;
            case "floatOverflow": box["max"]!["x"] = float.MaxValue; break;
        }
        fixture.Write();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString()) with { Scale = 2 };
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreature(body, AIs.Vukah with { Moves = false }));
        Assert.Equal("body.model", error.Field);
    }

    [Fact]
    public void Array_bounds_keep_their_order_and_scale_once()
    {
        using var fixture = new CookedBody();
        fixture.Vector["model"]!["boundingBox"] = JsonNode.Parse("""{"min":[-1,0,-2],"max":[1,3,2]}""");
        fixture.Write();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString()) with { Scale = 2 };
        var low = fixture.LowerCreature(body, AIs.Vukah with { Moves = false });
        var fields = low.Json["templates"]![0]!["fields"]!;
        Assert.Equal(-4, (double)fields["Enemy01BehaviorState.defaultLocalBoundingBoxMin.z"]!);
        Assert.Equal(6, (double)fields["Enemy01BehaviorState.defaultLocalBoundingBoxMax.y"]!);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Cooked_slots_alias_only_when_their_joint_names_match(bool sameName, bool sameIndex)
    {
        using var fixture = new CookedBody();
        if (sameName) fixture.Vector["body"]!["slots"]!["HandR"] = "head";
        if (sameIndex) fixture.Vector["graph"]!["slots"]!["HandR"] = 1;
        fixture.Write();
        if (sameName == sameIndex) Assert.IsType<NpcHandle>(fixture.Define());
        else Assert.StartsWith("body.slots[", Assert.Throws<BlockError>(() => fixture.Define()).Field, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "missing")]
    [InlineData(false, "missing")]
    [InlineData(true, "negative")]
    [InlineData(false, "negative")]
    [InlineData(true, "overflow")]
    [InlineData(false, "overflow")]
    [InlineData(true, "joint")]
    [InlineData(false, "joint")]
    public void Required_slots_must_match_the_cooked_graph_even_without_renderer_output(bool client, string fault)
    {
        using var fixture = new CookedBody { Client = client };
        var graph = fixture.Vector["graph"]!;
        graph["jointCount"] = 3;
        switch (fault)
        {
            case "missing": graph["slots"]!.AsObject().Remove("HandR"); break;
            case "negative": graph["slots"]!["HandR"] = -1; break;
            case "overflow": graph["slots"]!["HandR"] = 3; break;
            case "joint": graph["slotJoints"] = JsonNode.Parse("""{"HandR":"head"}"""); break;
        }
        fixture.Write();
        if (!client)
        {
            File.Delete(fixture.PathOf("model"));
            File.WriteAllText(fixture.PathOf("manifest"), Manifest().ToJsonString());
        }
        Assert.Equal("body.slots[HandR]", Assert.Throws<BlockError>(() => fixture.Lower()).Field);
    }

    [Theory]
    [InlineData(true, true)]    // a game client always has the sidecar its renderer cooked
    [InlineData(false, false)]  // a server row that is not renderer-skipped: the sidecar is missing, not skipped
    public void Without_the_sidecar_a_client_or_an_unskipped_row_still_says_not_cooked(bool client, bool skipped)
    {
        using var fixture = new CookedBody { Client = client };
        File.Delete(fixture.PathOf("model"));
        File.WriteAllText(fixture.PathOf("manifest"), Manifest(skipped).ToJsonString());
        var e = Assert.Throws<BlockError>(() => fixture.Lower());
        Assert.Equal("body.model", e.Field);
        Assert.Contains("is not cooked", e.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("scale", "body.scale")]
    [InlineData("size", "body.size")]
    [InlineData("widthOverflow", "body.size")]
    [InlineData("floatWidthOverflow", "body.size")]
    [InlineData("floatHeightOverflow", "body.size")]
    [InlineData("floatScaleUnderflow", "body.scale")]
    [InlineData("floatColliderOverflow", "body.colliders[0]")]
    [InlineData("sizeHeight", "body.size")]
    [InlineData("radius", "body.colliders[0]")]
    [InlineData("height", "body.colliders[0]")]
    [InlineData("null", "body.colliders[0]")]
    public void Authored_creature_refuses_invalid_geometry_before_lowering(string input, string field)
    {
        using var fixture = new CookedBody();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        body = input switch
        {
            "scale" => body with { Scale = double.NaN },
            "size" => body with { Size = new BodySize(double.NaN, 2) },
            "widthOverflow" => body with { Size = new BodySize(double.MaxValue, 2) },
            "floatWidthOverflow" => body with { Size = new BodySize(float.MaxValue, 2) },
            "floatHeightOverflow" => body with { Size = new BodySize(0.5, double.MaxValue) },
            "floatScaleUnderflow" => body with { Scale = double.Epsilon },
            "floatColliderOverflow" => body with { Colliders = [Sphere.Of(1e50)] },
            "sizeHeight" => body with { Size = new BodySize(0.5, double.PositiveInfinity) },
            "radius" => body with { Colliders = [Sphere.Of(double.PositiveInfinity)] },
            "null" => body with { Colliders = [null!] },
            _ => body with { Colliders = [Capsule.Of(0.5, double.NaN)] },
        };
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreature(body, AIs.Vukah with { Moves = false }));
        Assert.Equal(field, error.Field);
    }

    [Theory]
    [InlineData("sight")]
    [InlineData("sightAngle")]
    [InlineData("pickEvery")]
    public void Authored_creature_rejects_nonfinite_ai_fields(string field)
    {
        using var fixture = new CookedBody();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        var ai = AIs.Vukah with { Moves = false };
        ai = field switch
        {
            "sight" => ai with { Sight = double.NaN },
            "sightAngle" => ai with { SightAngle = double.NaN },
            _ => ai with { PickEvery = double.NaN },
        };
        Assert.Equal($"ai.{field}", Assert.Throws<BlockError>(() => fixture.LowerCreature(body, ai)).Field);
    }

    [Theory]
    [InlineData("", "2", "ai.tune")]
    [InlineData("value", null, "ai.tune[value]")]
    [InlineData("value", "NaN", "ai.tune[value]")]
    [InlineData("value", "1e999", "ai.tune[value]")]
    public void Authored_creature_rejects_invalid_tuning_before_emitting_json(string key, string? value, string field)
    {
        using var fixture = new CookedBody();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        var ai = AIs.Vukah with { Moves = false, Tune = new Dictionary<string, string> { [key] = value! } };
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreature(body, ai));
        Assert.Equal(field, error.Field);
    }

    [Theory]
    [InlineData("duration")]
    [InlineData("overflow")]
    [InlineData("malformed")]
    public void Attack_duration_must_be_usable_in_the_sequence(string fault)
    {
        using var fixture = new CookedBody();
        var clip = fixture.Vector["clips"]!["clips"]!["rig.Pose.once"]!;
        if (fault == "duration") clip["duration"] = double.MaxValue;
        if (fault == "overflow")
        {
            clip["duration"] = 1e20;
            fixture.Vector["animation"]!["states"]!["motion-jump-0"]!["speed"] = 1e-20;
        }
        if (fault == "malformed") clip["duration"] = "bad";
        fixture.Write();
        var attack = new AttackBlock { Plays = "motion-jump-0", OnHit = [new EffectBlock { Heal = 1 }] };
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        var ai = AIs.Vukah with { Moves = false };
        Assert.Equal("behaviour.attacks[0].length",
            Assert.Throws<BlockError>(() => fixture.LowerCreature(body, ai, out _, attack)).Field);
        fixture.LowerCreature(body, ai, out _, attack with { Length = 1 });
    }

    [Fact]
    public void An_attack_on_a_tolerated_empty_clip_keeps_the_length_fallback()
    {
        // An empty clip name is only a warning (the cook makes no clip of it), so clips.json has no duration for it to give.
        using var fixture = new CookedBody();
        fixture.Vector["animation"]!["states"]!["motion-jump-0"]!["clip"] = "";
        fixture.Write();
        var attack = new AttackBlock { Plays = "motion-jump-0", OnHit = [new EffectBlock { Heal = 1 }] };
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        var low = fixture.LowerCreature(body, AIs.Vukah with { Moves = false }, out _, attack);
        Assert.Contains(low.Tolerated, t => t.Field.Contains("motion-jump-0", StringComparison.Ordinal));
        Assert.Equal(1.2, (double)low.Json["sequences"]![0]!["fields"]!["length"]!, 12);
    }

    [Theory]
    [InlineData("graph", "guid", "animation")]
    [InlineData("graph", "skeleton", "animation")]
    [InlineData("model", "guid", "body.model")]
    [InlineData("model", "skeleton", "body.model")]
    public void Cooked_bodies_need_usable_resource_ids(string sidecar, string key, string field)
    {
        using var fixture = new CookedBody();
        fixture.Vector[sidecar]![key] = Guid.Empty.ToString();
        if (sidecar == "graph" && key == "skeleton")
            fixture.Vector["model"]!["skeleton"] = Guid.Empty.ToString(); // equal, but neither names a skeleton
        fixture.Write();
        Assert.Equal(field, Assert.Throws<BlockError>(() => fixture.Define()).Field);
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("skeleton")]
    public void Malformed_model_ids_identify_the_body_in_the_block_error(string key)
    {
        using var fixture = new CookedBody();
        fixture.Vector["model"]![key] = 42;
        fixture.Write();
        Assert.Equal("body.model", Assert.Throws<BlockError>(() => fixture.Define()).Field);
    }

    [Theory]
    [InlineData("slot")]
    [InlineData("slotJoints")]
    [InlineData("jointCount")]
    [InlineData("id")]
    [InlineData("guid")]
    [InlineData("states")]
    public void Malformed_cooked_graphs_identify_the_animation_in_the_block_error(string badField)
    {
        using var fixture = new CookedBody();
        var graph = fixture.Vector["graph"]!;
        if (badField == "slot") graph["slots"]!["HandR"] = null;
        else if (badField == "jointCount") graph["jointCount"] = 256;
        else if (badField == "id") graph["states"]!["Idle"]!["id"] = "zz1490bed7";
        else graph[badField] = 42;
        fixture.Write();
        var error = Assert.Throws<BlockError>(() => fixture.Define());
        Assert.Equal("animation", error.Field);
        Assert.Contains("tobin.animation.tobin.body", error.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Flight_roles_publish_the_cooked_state_ids_and_lower_each_sequence_to_its_own_field()
    {
        using var fixture = new CookedBody();
        var rows = fixture.AddFlightRoles();
        fixture.Write();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        var low = fixture.LowerCreature(body, AIs.Vukah with { Moves = false }, out var handle);
        Assert.Equal(new CreatureFlightStates(0x1490bed7, 0x9e3b2ab9, 0x0fe4eeae, 0xd4e35897, 0x6e507ec7), handle.FlightStates);
        var fields = low.Json["templates"]![0]!["fields"]!;
        Assert.True((bool)fields["Flying.useFlyAnimationHandling"]!);
        Assert.Equal((string)rows["takeoff"]!["sequence"]!, (string?)fields["Flying.startFlyingSequence"]);
        Assert.Equal((string)rows["hover"]!["sequence"]!, (string?)fields["Flying.hoverSequence"]);
        Assert.Equal((string)rows["forward"]!["sequence"]!, (string?)fields["Flying.flyingSequence"]);
        Assert.Equal((string)rows["touchdown"]!["sequence"]!, (string?)fields["Flying.stopFlyingSequence"]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("sequence")]
    [InlineData("id")]
    [InlineData("guid")]
    public void Flight_roles_refuse_missing_repeated_or_stale_cooked_metadata(string change)
    {
        using var fixture = new CookedBody();
        var rows = fixture.AddFlightRoles();
        if (change == "missing") rows.Remove("forward");
        else if (change == "duplicate")
        {
            fixture.Vector["animation"]!["flightRoles"]!["forward"] = "motion-sit-1";
            foreach (var field in new[] { "state", "id", "guid" })
                rows["forward"]![field] = rows["hover"]![field]!.DeepClone();
        }
        else rows["forward"]![change] = rows["hover"]![change]!.DeepClone();
        fixture.Write();
        var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreature(body, AIs.Vukah with { Moves = false }));
        Assert.Equal("animation.flightRoles.forward", error.Field);
    }

    private const string StockFlyer = "Enemy_Vulture_Hover_Roaming_Coldheights";

    // 0.2.0-dev.33.28: the creature's own template gets components the model it is made from has none of, empty or with values
    [Fact]
    public void A_creature_gives_its_own_template_components_and_values()
    {
        using var fixture = new CookedBody();
        var low = fixture.LowerCreatureJson("""{"addComponents":["GenericFeetIKComponent","ScaleComponent"],"tweak":{"ScaleComponent.uniformScale":1.5}}""");
        var added = Added(low);
        Assert.Contains("GenericFeetIKComponent", added);
        Assert.Single(added, "ScaleComponent");
        Assert.Equal(1.5, (double)low.Json["templateTweak"]!["ScaleComponent.uniformScale"]!);
    }

    [Fact]
    public void A_creature_tweak_lowers_far_culling_and_omit_transform_replication()
    {
        using var fixture = new CookedBody();
        var low = fixture.LowerCreatureJson("""{"tweak":{"farCulling":true,"omitTransformReplication":true}}""");
        var tweak = low.Json["templateTweak"]!;
        Assert.True((bool)tweak["farCulling"]!);
        Assert.True((bool)tweak["omitTransformReplication"]!);
    }

    [Theory]
    [InlineData("""{"addComponents":["GenericFeetIKComponent"]}""", "addComponents")]
    [InlineData("""{"tweak":{"ScaleComponent.uniformScale":2}}""", "tweak")]
    public void A_game_body_has_no_template_of_its_own_to_give_anything(string extra, string field)
    {
        using var fixture = new CookedBody();
        var block = JsonNode.Parse(extra)!.AsObject();
        block["body"] = "vukah";
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("my-mod", 1), "plain", BlockJson.Parse<CreatureBlock>(block.ToJsonString())));
        Assert.Equal(field, error.Field);
    }

    // 0.2.0-dev.33.28: "feet" in an animation. The cook puts the game's foot solver into the graph; the block is read as a mod's OnLoad reads it
    [Fact]
    public void An_animation_with_feet_reads_from_blocks_json()
    {
        var block = BlockJson.Parse<AnimationBlock>("""
            {"clips":"models/horse.glb","idle":"Idle",
             "feet":{"legs":[["thigh_L","lower_leg_L","hind_foot_L","r_toe_L"]],"along":{"r_hoof_L":"r_toe_L"},"off":["jump","fall"],
                     "strength":"hooves","settings":{"raycastSettings":{"startOffset":0.5}}}}
            """);
        var feet = block.Feet!;
        Assert.Equal(["thigh_L", "lower_leg_L", "hind_foot_L", "r_toe_L"], feet.Legs.Single());
        Assert.Equal("r_toe_L", feet.Along!["r_hoof_L"]);
        Assert.Equal(["jump", "fall"], feet.Off!);
        Assert.Equal("hooves", feet.Strength);
        Assert.Equal(0.5, (double)feet.Settings!["raycastSettings"]!["startOffset"]!);
        Assert.Throws<JsonException>(() => BlockJson.Parse<AnimationBlock>("""{"clips":"a.glb","feet":{"legs":[],"toes":4}}"""));
    }

    private const string CookedFeet = """{"solver":"0x38728c71","count":4}""";

    [Fact]
    public void A_creature_whose_graph_has_feet_gets_the_solvers_component_and_its_name()
    {
        using var fixture = new CookedBody();
        fixture.Vector["graph"]!["feet"] = JsonNode.Parse(CookedFeet);
        fixture.Write();
        var low = fixture.LowerCreatureJson("""{"addComponents":["ScaleComponent"]}""");
        var added = Added(low);
        Assert.Single(added, "GenericFeetIKComponent");
        Assert.Single(added, "ScaleComponent");
        var fields = Fields(low);
        Assert.Equal(0x38728c71u, (uint)fields["GenericFeetIKComponent.genericAnimationNodeId.value"]!);
        Assert.Equal(4, (int)fields["GenericFeetIKComponent.numGenericFeetIKCount"]!);
        Assert.True((bool)fields["AnimationGraphComponent2.hasPostProcessGraph"]!);
        Assert.True((bool)fields["ServerAnimationGraphComponent2.hasPostProcessGraph"]!);
    }

    [Fact]
    public void What_the_author_says_of_the_feet_component_stands()
    {
        using var fixture = new CookedBody();
        fixture.Vector["graph"]!["feet"] = JsonNode.Parse(CookedFeet);
        fixture.Write();
        var ai = AIs.Vukah with
        {
            Moves = false,
            Tune = new Dictionary<string, string>
            {
                ["GenericFeetIKComponent.genericAnimationNodeId.value"] = "5", ["AnimationGraphComponent2.hasPostProcessGraph"] = "false",
            },
        };
        var fields = Fields(fixture.LowerCreature(BodyOf(fixture), ai));
        Assert.Equal(5L, (long)fields["GenericFeetIKComponent.genericAnimationNodeId.value"]!);
        Assert.False((bool)fields["AnimationGraphComponent2.hasPostProcessGraph"]!);
        Assert.Equal(4, (int)fields["GenericFeetIKComponent.numGenericFeetIKCount"]!);
    }

    // a mod that wrote the lines itself before the word came, and now has both
    [Fact]
    public void Old_lines_and_the_word_together_give_the_component_once_with_the_authors_values()
    {
        using var fixture = new CookedBody();
        fixture.Vector["graph"]!["feet"] = JsonNode.Parse(CookedFeet);
        fixture.Write();
        var low = fixture.LowerCreatureJson("""
            {"addComponents":["GenericFeetIKComponent"],
             "tweak":{"GenericFeetIKComponent.genericAnimationNodeId.value":947019889,"GenericFeetIKComponent.numGenericFeetIKCount":4}}
            """);
        Assert.Single(Added(low), "GenericFeetIKComponent");
        Assert.Equal(947019889L, (long)low.Json["templateTweak"]!["GenericFeetIKComponent.genericAnimationNodeId.value"]!);
    }

    // cooked by a Kiln that did not know the word yet: the graph has no solver, and nothing else would say why the feet float
    [Fact]
    public void An_animation_with_feet_whose_cooked_graph_has_none_says_to_cook_again()
    {
        using var fixture = new CookedBody();
        fixture.Vector["animation"]!["feet"] = JsonNode.Parse("""{"legs":[["a","b"]]}""");
        fixture.Write();
        var low = fixture.LowerCreatureJson("{}");
        var (field, problem) = Assert.Single(low.Tolerated);
        Assert.Equal("animation.feet", field);
        Assert.Contains("cook", problem);
        Assert.DoesNotContain("GenericFeetIKComponent", Added(low));
        fixture.Vector["graph"]!["feet"] = JsonNode.Parse(CookedFeet);
        fixture.Write();
        Assert.Empty(fixture.LowerCreatureJson("{}").Tolerated);
    }

    [Fact]
    public void A_graph_without_feet_gives_the_creature_nothing_new()
    {
        using var fixture = new CookedBody();
        var low = fixture.LowerCreatureJson("{}");
        Assert.DoesNotContain("GenericFeetIKComponent", Added(low));
        Assert.DoesNotContain(Fields(low), f => f.Key.Contains("FeetIK") || f.Key.Contains("PostProcessGraph"));
    }

    [Theory]
    [InlineData("""{"solver":"feet","count":4}""")]
    [InlineData("""{"solver":"0x38728c71","count":0}""")]
    [InlineData("""{"count":4}""")]
    [InlineData("""true""")]
    public void A_cooked_graph_with_unreadable_feet_says_to_cook_again(string feet)
    {
        using var fixture = new CookedBody();
        fixture.Vector["graph"]!["feet"] = JsonNode.Parse(feet);
        fixture.Write();
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreatureJson("{}"));
        Assert.Contains("feet", error.Message);
    }

    [Fact]
    public void A_game_graph_has_no_feet_to_give()
    {
        using var fixture = new CookedBody();
        var block = BlockJson.Parse<CreatureBlock>("""{"body":"vukah","animation":{"like":"vukah","feet":{"legs":[["a","b"]]}}}""");
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("my-mod", 1), "plain", block));
        Assert.Equal("animation.feet", error.Field);
    }

    private static JsonObject Template(Lowered low) => low.Json["templates"]![0]!.AsObject();

    private static JsonObject Fields(Lowered low) => low.Json["templates"]![0]!["fields"]!.AsObject();

    private static string[] Added(Lowered low) =>
        low.Json["templates"]![0]!["addComponents"] is JsonArray added ? added.Select(x => (string)x!).ToArray() : [];

    private static BodyBlock BodyOf(CookedBody fixture) => BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString());

    private static void Roles(CookedBody fixture, string json) => fixture.Vector["animation"]!["flightRoles"] = JsonNode.Parse(json);

    private static Lowered LowerWithRoles(CookedBody fixture, AIBlock ai, string? roles = null) => LowerWithRoles(fixture, ai, out _, roles);

    private static Lowered LowerWithRoles(CookedBody fixture, AIBlock ai, out CreatureHandle handle, string? roles = null)
    {
        fixture.AddFlightRoles();
        if (roles != null) Roles(fixture, roles);
        fixture.Write();
        return fixture.LowerCreature(BodyOf(fixture), ai, out handle);
    }

    [Fact]
    public void A_ground_base_with_flight_roles_gets_the_flight_component_and_a_usable_acceleration()
    {
        using var fixture = new CookedBody();
        var low = LowerWithRoles(fixture, AIs.Vukah with { Moves = false });
        Assert.Equal(["Flying"], Added(low));
        var fields = Fields(low);
        Assert.Equal(40d, (double)fields["Flying.maxAcceleration"]!);
        Assert.True((bool)fields["Flying.useFlyAnimationHandling"]!);
        Assert.NotNull(fields["Flying.startFlyingSequence"]);
        Assert.True((bool?)Template(low)["startsOnGround"]);
        // left as the added component has them, at zero: no spawn in the air, and no hit takes it out of the air
        foreach (var field in new[] { "flyAfterSpawn", "fallOnHit", "fallOnParryStun", "hitInAirSequence" })
            Assert.False(fields.ContainsKey($"Flying.{field}"), field);
    }

    [Fact]
    public void A_flying_base_is_cooked_as_before()
    {
        using var fixture = new CookedBody();
        var low = LowerWithRoles(fixture, new AIBlock { Template = StockFlyer, Moves = false });
        Assert.Empty(Added(low));
        var fields = Fields(low);
        Assert.False(fields.ContainsKey("Flying.maxAcceleration"));
        Assert.False(fields.ContainsKey("Flying.flyAfterSpawn"));
        Assert.True((bool)fields["Flying.useFlyAnimationHandling"]!);
        Assert.False(Template(low).ContainsKey("startsOnGround"));
    }

    // A new body with Flying chooses once, from the ground under it, whether it is a flyer, and stays one. The template says
    // that a new body starts on the ground; the running game's part makes that so.
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public void A_ground_base_that_does_not_start_flying_says_it_starts_on_the_ground(bool? startsFlying)
    {
        using var fixture = new CookedBody();
        var low = LowerWithRoles(fixture, AIs.Vukah with { Moves = false, Flight = new FlightBlock { StartsFlying = startsFlying } });
        Assert.Equal(["Flying"], Added(low));
        Assert.True((bool?)Template(low)["startsOnGround"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_ground_base_that_starts_flying_does_not_say_so(bool tuned)
    {
        using var fixture = new CookedBody();
        var ai = AIs.Vukah with { Moves = false };
        ai = tuned ? ai with { Tune = new Dictionary<string, string> { ["Flying.flyAfterSpawn"] = "true" } } : ai with { Flight = new FlightBlock { StartsFlying = true } };
        var low = LowerWithRoles(fixture, ai);
        Assert.True((bool)Fields(low)["Flying.flyAfterSpawn"]!);
        Assert.False(Template(low).ContainsKey("startsOnGround"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void A_flying_base_never_says_where_a_new_body_starts(bool? startsFlying)
    {
        using var fixture = new CookedBody();
        var ai = new AIBlock { Template = StockFlyer, Moves = false, Flight = new FlightBlock { StartsFlying = startsFlying } };
        Assert.False(Template(LowerWithRoles(fixture, ai)).ContainsKey("startsOnGround"));
    }

    [Theory]
    [InlineData(true, "Enemy_Vukah_Melee", false)]
    [InlineData(false, StockFlyer, true)]
    [InlineData(null, "Enemy_Vukah_Melee", true)]
    [InlineData(null, StockFlyer, false)]
    public void The_game_is_asked_whether_a_base_flies_and_the_known_list_answers_where_it_cannot(bool? game, string template, bool added)
    {
        using var fixture = new CookedBody();
        var previous = NpcFlightBody.GameHasFlightData;
        NpcFlightBody.GameHasFlightData = _ => game;
        try
        {
            var low = LowerWithRoles(fixture, new AIBlock { Template = template, Moves = false });
            Assert.Equal(added ? ["Flying"] : Array.Empty<string>(), Added(low));
        }
        finally { NpcFlightBody.GameHasFlightData = previous; }
    }

    // A base that another mod made from a flying creature keeps that creature's own flight, as before 0.2.0-dev.33.28, also where
    // the game can't be read yet; one that got the component from Kiln counts as flying too.
    [Theory]
    [InlineData(StockFlyer, "{}", false)]
    [InlineData("Enemy_Vukah_Melee", """{"addComponents":["Flying"]}""", false)]
    [InlineData("Enemy_Vukah_Melee", """{"addComponents":["Hearing"]}""", true)]
    [InlineData(StockFlyer, """{"removeComponents":["Flying"]}""", true)]
    [InlineData("other.nowhere", "{}", true)]
    public void A_base_made_by_a_mod_flies_when_what_it_was_made_from_does(string madeFrom, string definition, bool added)
    {
        using var fixture = new CookedBody();
        var previous = (NpcFlightBody.GameHasFlightData, NpcFlightBody.Definitions);
        NpcFlightBody.GameHasFlightData = _ => null;
        NpcFlightBody.Definitions = () => [Made("other.bird", "other.parent", "{}"), Made("other.parent", madeFrom, definition)];
        try
        {
            var low = LowerWithRoles(fixture, new AIBlock { Template = "other.bird", Moves = false });
            Assert.Equal(added ? ["Flying"] : Array.Empty<string>(), Added(low));
            Assert.Equal(added, Fields(low).ContainsKey("Flying.maxAcceleration"));
            Assert.Equal(added, Template(low).ContainsKey("startsOnGround"));
        }
        finally { (NpcFlightBody.GameHasFlightData, NpcFlightBody.Definitions) = previous; }

        static GameDataDefinition Made(string name, string from, string json) =>
            new(GameDataSection.Templates, Guid.NewGuid(), 1, name, from, "registered", "other", "other", false, null, [], json);
    }

    [Fact]
    public void Looks_of_the_mod_need_only_grounded_and_leave_the_engine_flag_off()
    {
        using var fixture = new CookedBody();
        var low = LowerWithRoles(fixture, AIs.Vukah with { Moves = false }, out var handle, """{"grounded":"Idle","looks":"mod"}""");
        Assert.Equal(["Flying"], Added(low));
        var fields = Fields(low);
        Assert.False((bool)fields["Flying.useFlyAnimationHandling"]!);
        foreach (var field in new[] { "startFlyingSequence", "hoverSequence", "flyingSequence", "stopFlyingSequence" })
            Assert.False(fields.ContainsKey($"Flying.{field}"), field);
        Assert.Equal(new CreatureFlightStates(0x1490bed7, 0, 0, 0, 0), handle.FlightStates);
    }

    [Fact]
    public void Looks_of_the_mod_take_the_flying_bases_own_sequences_off_for_the_roles_left_out()
    {
        using var fixture = new CookedBody();
        var low = LowerWithRoles(fixture, new AIBlock { Template = StockFlyer, Moves = false }, out var handle,
            """{"grounded":"Idle","takeoff":"motion-jump-0","looks":"mod"}""");
        var fields = Fields(low);
        Assert.False((bool)fields["Flying.useFlyAnimationHandling"]!);
        Assert.NotEqual(Guid.Empty.ToString(), (string?)fields["Flying.startFlyingSequence"]);
        // a one-shot of the base's own would hold the body while it plays
        foreach (var field in new[] { "hoverSequence", "flyingSequence", "stopFlyingSequence" })
            Assert.Equal(Guid.Empty.ToString(), (string?)fields[$"Flying.{field}"]);
        Assert.Equal(new CreatureFlightStates(0x1490bed7, 0x9e3b2ab9, 0, 0, 0), handle.FlightStates);
    }

    [Theory]
    [InlineData("takeoff")]
    [InlineData("hover")]
    [InlineData("forward")]
    [InlineData("touchdown")]
    public void Looks_of_the_game_need_every_role(string role)
    {
        using var fixture = new CookedBody();
        fixture.AddFlightRoles();
        fixture.Vector["animation"]!["flightRoles"]!.AsObject().Remove(role);
        fixture.Write();
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreature(BodyOf(fixture), AIs.Vukah with { Moves = false }));
        Assert.Equal($"animation.flightRoles.{role}", error.Field);
    }

    [Fact]
    public void An_unknown_choice_of_looks_is_refused_with_its_path()
    {
        using var fixture = new CookedBody();
        fixture.AddFlightRoles();
        fixture.Vector["animation"]!["flightRoles"]!["looks"] = 7;
        fixture.Write();
        var error = Assert.Throws<BlockError>(() => fixture.LowerCreature(BodyOf(fixture), AIs.Vukah with { Moves = false }));
        Assert.Equal("animation.flightRoles.looks", error.Field);
    }

    [Fact]
    public void The_flight_tuning_of_an_ai_block_reaches_the_body()
    {
        using var fixture = new CookedBody();
        var ai = BlockJson.Parse<AIBlock>("""{"like":"vukah","moves":false,"flight":{"acceleration":12.5,"startsFlying":true,"fallsWhenHit":true}}""");
        var fields = Fields(LowerWithRoles(fixture, ai));
        Assert.Equal(12.5, (double)fields["Flying.maxAcceleration"]!);
        Assert.True((bool)fields["Flying.flyAfterSpawn"]!);
        Assert.True((bool)fields["Flying.fallOnHit"]!);
        Assert.True((bool)fields["Flying.fallOnParryStun"]!);
    }

    [Fact]
    public void A_flying_base_takes_the_tuning_that_is_given_with_or_without_roles()
    {
        using var fixture = new CookedBody();
        var ai = new AIBlock { Template = StockFlyer, Moves = false, Flight = new FlightBlock { StartsFlying = false, FallsWhenHit = false } };
        var low = fixture.LowerCreature(BodyOf(fixture), ai);
        Assert.Empty(Added(low));
        var fields = Fields(low);
        Assert.False((bool)fields["Flying.flyAfterSpawn"]!);
        // the hover vulture falls on a parry stun of its own; false turns both ways off
        Assert.False((bool)fields["Flying.fallOnHit"]!);
        Assert.False((bool)fields["Flying.fallOnParryStun"]!);
        Assert.False(fields.ContainsKey("Flying.maxAcceleration"));
    }

    [Fact]
    public void A_tune_of_the_same_field_wins_over_the_flight_tuning()
    {
        using var fixture = new CookedBody();
        var ai = AIs.Vukah with
        {
            Moves = false, Flight = new FlightBlock { Acceleration = 12, StartsFlying = true },
            Tune = new Dictionary<string, string> { ["Flying.maxAcceleration"] = "7", ["Flying.flyAfterSpawn"] = "false" },
        };
        var fields = Fields(LowerWithRoles(fixture, ai));
        Assert.Equal("7", fields["Flying.maxAcceleration"]!.ToJsonString());  // a whole number of a tune is written as one
        Assert.False((bool)fields["Flying.flyAfterSpawn"]!);
    }

    // What a creature collides with, on foot and in the air, unless a flight brings a body of its own (docs/re/flight-body.md).
    [Fact]
    public void A_tune_sets_the_collider_a_creature_has_on_foot()
    {
        using var fixture = new CookedBody();
        var size = Fields(LowerWithRoles(fixture, AIs.Vukah with { Moves = false }));
        var ai = AIs.Vukah with
        {
            Moves = false,
            Tune = new Dictionary<string, string>
            {
                ["MovementColliderConfig.width"] = "0.5", ["MovementColliderConfig.height"] = "3.25",
                ["MovementColliderConfig.maxStepHeightVoxels"] = "1.25", ["MovementColliderConfig.maxStepHeightProps"] = "0.75",
            },
        };
        var fields = Fields(LowerWithRoles(fixture, ai));
        Assert.Equal(["0.5", "3.25", "1.25", "0.75"], new[] { "width", "height", "maxStepHeightVoxels", "maxStepHeightProps" }
            .Select(field => fields[$"MovementColliderConfig.{field}"]!.ToJsonString()));
        // the size of the body still says how it finds its way
        Assert.Equal(size["PathWalker.height"]!.ToJsonString(), fields["PathWalker.height"]!.ToJsonString());
        Assert.NotEqual("3.25", size["MovementColliderConfig.height"]!.ToJsonString());
        Assert.False(size.ContainsKey("MovementColliderConfig.maxStepHeightVoxels"));
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(1e-46)]
    [InlineData(1e39)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void The_acceleration_must_be_more_than_zero_at_game_precision(double acceleration)
    {
        using var fixture = new CookedBody();
        var ai = AIs.Vukah with { Moves = false, Flight = new FlightBlock { Acceleration = acceleration } };
        var error = Assert.Throws<BlockError>(() => LowerWithRoles(fixture, ai));
        Assert.Equal("ai.flight.acceleration", error.Field);
    }

    [Fact]
    public void Flight_tuning_needs_a_body_that_can_fly_and_is_the_mods_own()
    {
        using var fixture = new CookedBody();
        var ai = AIs.Vukah with { Moves = false, Flight = new FlightBlock { StartsFlying = true } };
        Assert.Equal("ai.flight", Assert.Throws<BlockError>(() => fixture.LowerCreature(BodyOf(fixture), ai)).Field);

        var mod = new ModBlocks("flight-game-body", 1) { ManifestClients = "mod" };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "tobin",
            new CreatureBlock { Name = "Game body", Body = Bodies.Vukah, AI = ai }));
        Assert.Equal("ai.flight", error.Field);
    }

    [Fact]
    public void A_villager_has_no_flight_tuning()
    {
        using var fixture = new CookedBody();
        var mod = new ModBlocks(fixture.Vector["mod"]!.GetValue<string>(), 1) { ManifestClients = "mod", BootDirectory = fixture.Root };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "tobin", new NpcBlock
        {
            Name = "Tobin", Body = BodyOf(fixture),
            Animation = BlockJson.Parse<AnimationBlock>(fixture.Vector["animation"]!.ToJsonString()),
            Motions = BlockJson.Parse<NpcMotionsBlock>(fixture.Vector["motions"]!.ToJsonString()), Roster = new RosterBlock(),
            AI = new AIBlock { Flight = new FlightBlock() },
        }));
        Assert.Equal("ai", error.Field);  // a villager has no ai of its own at all
    }

    [Fact]
    public void Authored_creature_template_lowers_capsule_bottom_offset_and_exact_integer_ai_values()
    {
        using var fixture = new CookedBody();
        var prevTick = NpcServerSide.OnTickThread;
        var prevRunning = NpcServerSide.ServerRunning;
        NpcServerSide.OnTickThread = () => false;
        NpcServerSide.ServerRunning = () => false;
        try
        {
            var body = BlockJson.Parse<BodyBlock>(fixture.Vector["body"]!.ToJsonString()) with
            {
                Colliders =
                [
                    new ColliderBlock { Shape = "capsule", Radius = 0.6, Height = 2.2 },
                    new ColliderBlock { Shape = "sphere", Radius = 0.75, Height = 1.5 },
                ],
            };
            var ai = AIs.Vukah with
            {
                Moves = false,
                Sight = 30,
                NightSight = 0.4,
                Hears = false,
                Threat = 2,
                Tune = new Dictionary<string, string>
                {
                    ["enabledFeatures"] = "12345678901234567",
                    ["customLabel"] = "steed",
                    ["unsignedMask"] = "18446744073709551615",
                },
            };
            var low = fixture.LowerCreature(body, ai);
            var fields = low.Json["templates"]![0]!["fields"]!.AsObject();

            const string c0 = "ColliderResourceComponent.colliders[*].dataArray[CapsuleColliderData#0]";
            Assert.Equal(0.6, fields[$"{c0}.shape.radius"]!.GetValue<double>(), 10);
            Assert.Equal(1.0, fields[$"{c0}.shape.length"]!.GetValue<double>(), 10);
            Assert.Equal(0.6, fields[$"{c0}.offset.y"]!.GetValue<double>(), 10);
            Assert.Equal(0.0, fields[$"{c0}.offset.z"]!.GetValue<double>(), 10);

            const string c1 = "ColliderResourceComponent.colliders[*].dataArray[CapsuleColliderData#1]";
            Assert.Equal(0.75, fields[$"{c1}.shape.radius"]!.GetValue<double>(), 10);
            Assert.Equal(0.0, fields[$"{c1}.shape.length"]!.GetValue<double>(), 10);
            Assert.Equal(0.75, fields[$"{c1}.offset.y"]!.GetValue<double>(), 10);
            Assert.Equal(0.0, fields[$"{c1}.offset.z"]!.GetValue<double>(), 10);

            var maskNode = fields["Enemy01BehaviorState.enabledFeatures"]!.AsValue();
            Assert.True(maskNode.TryGetValue<long>(out var maskValue));
            Assert.Equal(12345678901234567L, maskValue);
            Assert.Equal("12345678901234567", maskNode.ToJsonString());
            Assert.Equal("18446744073709551615", fields["Enemy01BehaviorState.unsignedMask"]!.ToJsonString());

            var threatNode = fields["Enemy01BehaviorState.threatFactor"]!.AsValue();
            Assert.True(threatNode.TryGetValue<long>(out var threatValue));
            Assert.Equal(2L, threatValue);

            Assert.Equal(0.4, fields["Enemy01BehaviorState.combatCommitmentSetup.view.nightRangeFactor"]!.GetValue<double>(), 10);
            Assert.False(fields["Enemy01BehaviorState.noiseListenerSetup.isEnabled"]!.GetValue<bool>());
            Assert.Equal("steed", fields["Enemy01BehaviorState.customLabel"]!.GetValue<string>());
        }
        finally
        {
            NpcServerSide.OnTickThread = prevTick;
            NpcServerSide.ServerRunning = prevRunning;
        }
    }

    private sealed class CookedBody : IDisposable
    {
        private readonly Func<bool> client = NpcServerSide.IsClient;
        internal bool Client { set => NpcServerSide.IsClient = () => value; }
        internal readonly JsonNode Vector = NpcBodyLoweringTests.Vector();
        private readonly string root = Path.Combine(Path.GetTempPath(), "kiln-npc-body-" + Guid.NewGuid().ToString("N"));
        private readonly Func<BlockCapabilities.Row>? previous = BlockCapabilities.NpcBodyForTests;
        internal CookedBody()
        {
            Directory.CreateDirectory(Path.Combine(root, "assets", "cooked"));
            Directory.CreateDirectory(Path.Combine(root, "models"));
            File.WriteAllText(PathOf("source"), "{}");
            Write();
            BlockCapabilities.NpcBodyForTests = () => new(CapabilityState.Available, CapabilityReason.None, null);
        }
        internal string PathOf(string kind) => kind == "source" ? Path.Combine(root, "models", "rig.gltf") :
            Path.Combine(root, "assets", "cooked", kind switch
            {
                "graph" => "tobin.animation.tobin.body.graph.json", "model" => "models_rig.model.json", "manifest" => "npc-bodies.v1.json",
                _ => "clips.json",
            });
        internal void Write()
        {
            foreach (var kind in new[] { "graph", "model", "clips" }) File.WriteAllText(PathOf(kind), Vector[kind]!.ToJsonString());
        }
        internal BlockHandle Define() => Compile().Handle;
        internal string Root => root;

        internal JsonNode Lower() => Compile().Low.Json["npc"]!;

        internal JsonObject AddFlightRoles()
        {
            var graph = Vector["graph"]!;
            var rows = new JsonObject();
            var mapping = JsonNode.Parse("""
                {"grounded":"Idle","takeoff":"motion-jump-0","hover":"motion-sit-1",
                 "forward":"motion-sleep-1","touchdown":"motion-sit-2"}
                """)!.AsObject();
            foreach (var (role, state) in mapping)
            {
                var row = graph["states"]![(string)state!]!.DeepClone().AsObject();
                row.Remove("engine");
                row["state"] = (string)state!;
                if (role != "grounded")
                    row["sequence"] = BlockIds.Derive((string)Vector["mod"]!, "flight-sequence", $"{graph["name"]}.{role}").ToString();
                rows[role] = row;
            }
            graph["flightRoles"] = rows;
            Vector["animation"]!["flightRoles"] = mapping;
            return rows;
        }

        /// <summary>This fixture's creature of its own body, as blocks/*.json writes it, with <paramref name="extra"/>'s keys.</summary>
        internal Lowered LowerCreatureJson(string extra)
        {
            var block = JsonNode.Parse(extra)!.AsObject();
            block["name"] = "Tobin Steed";
            block["body"] = Vector["body"]!.DeepClone();
            block["animation"] = Vector["animation"]!.DeepClone();
            block["ai"] = new JsonObject { ["like"] = "vukah", ["moves"] = false };
            var mod = new ModBlocks(Vector["mod"]!.GetValue<string>(), 1) { ManifestClients = "mod", BootDirectory = root };
            return Compiler.Lower(mod, "tobin", BlockJson.Parse<CreatureBlock>(block.ToJsonString())).Low;
        }

        internal Lowered LowerCreature(BodyBlock body, AIBlock ai) => LowerCreature(body, ai, out _);
        internal Lowered LowerCreature(BodyBlock body, AIBlock ai, out CreatureHandle creature, AttackBlock? attack = null)
        {
            var mod = new ModBlocks(Vector["mod"]!.GetValue<string>(), 1) { ManifestClients = "mod", BootDirectory = root };
            PartRef<BehaviourBlock>? behaviour = null;
            if (attack != null) behaviour = new BehaviourBlock { Attacks = [attack] };
            var (handle, low, _) = Compiler.Lower(mod, "tobin", new CreatureBlock
            {
                Name = "Tobin Steed",
                Body = body,
                Behaviour = behaviour,
                Animation = BlockJson.Parse<AnimationBlock>(Vector["animation"]!.ToJsonString()),
                AI = ai,
            });
            creature = Assert.IsType<CreatureHandle>(handle);
            return low;
        }

        private (BlockHandle Handle, Lowered Low) Compile()
        {
            var mod = new ModBlocks(Vector["mod"]!.GetValue<string>(), 1) { ManifestClients = "mod", BootDirectory = root };
            var (handle, low, _) = Compiler.Lower(mod, "tobin", new NpcBlock
            {
                Name = "Tobin", Body = BlockJson.Parse<BodyBlock>(Vector["body"]!.ToJsonString()),
                Animation = BlockJson.Parse<AnimationBlock>(Vector["animation"]!.ToJsonString()),
                Motions = BlockJson.Parse<NpcMotionsBlock>(Vector["motions"]!.ToJsonString()), Roster = new RosterBlock(),
            });
            return (handle, low);
        }
        public void Dispose()
        {
            NpcServerSide.IsClient = client;
            BlockCapabilities.NpcBodyForTests = previous;
            Directory.Delete(root, true);
        }
    }
}

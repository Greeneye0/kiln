// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class BodyHitShapesTests : IDisposable
{
    private readonly NpcFixtureScope _npc = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-hit-shapes-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _skelGuid = new("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeee0001");
    private readonly Guid _graphGuid = new("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeee0002");
    private readonly Guid _modelGuid = new("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeee0003");

    public BodyHitShapesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "assets", "cooked"));
        Directory.CreateDirectory(Path.Combine(_root, "models"));
        File.WriteAllText(Path.Combine(_root, "models", "creature.glb"), "{}");
    }

    public void Dispose()
    {
        HitShapesRuntime.BackendOverride = null;
        HitShapesRuntime.OpsOverride = null;
        HitShapesRuntime.Reset();
        _npc.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private void WriteCooked(string graphFile, IReadOnlyList<string>? joints, bool includeRest = true)
    {
        var graph = new JsonObject
        {
            ["guid"] = _graphGuid.ToString(),
            ["skeleton"] = _skelGuid.ToString(),
            ["states"] = new JsonObject
            {
                ["Idle"] = new JsonObject { ["id"] = "0x1490bed7", ["guid"] = "2e701760-3fb1-4e08-b14a-4e012cac15d0", ["engine"] = "Idle" },
            },
            ["slots"] = new JsonObject(),
        };
        if (joints != null)
        {
            graph["jointCount"] = joints.Count;
            graph["joints"] = new JsonArray(joints.Select(j => (JsonNode)JsonValue.Create(j)!).ToArray());
            if (includeRest)
            {
                var rest = new JsonArray();
                for (var i = 0; i < joints.Count; i++)
                    rest.Add(new JsonArray(new JsonArray(0.0, i * 0.1, 0.0), new JsonArray(0.0, 0.0, 0.0, 1.0)));
                graph["jointRest"] = rest;
            }
        }
        File.WriteAllText(Path.Combine(_root, "assets", "cooked", graphFile), graph.ToJsonString());

        var model = new JsonObject
        {
            ["guid"] = _modelGuid.ToString(),
            ["skeleton"] = _skelGuid.ToString(),
            ["boundingBox"] = new JsonObject
            {
                ["min"] = new JsonObject { ["x"] = -1.0, ["y"] = 0.0, ["z"] = -1.0 },
                ["max"] = new JsonObject { ["x"] = 1.0, ["y"] = 2.0, ["z"] = 1.0 },
            },
        };
        File.WriteAllText(Path.Combine(_root, "assets", "cooked", "models_creature.model.json"), model.ToJsonString());
    }

    private static CreatureBlock Creature(BodyBlock body) => new()
    {
        Name = "Test Creature",
        Body = body,
        Animation = new AnimationBlock { Clips = "models/creature.glb", Idle = "Idle" },
        AI = AIs.Still,
    };

    private ModBlocks NewMod() => new("hs-test", 1) { ManifestClients = "mod", BootDirectory = _root };

    private (CreatureHandle Handle, Lowered Low) CompileCreature(string name, BodyBlock body)
    {
        var (handle, low, _) = Compiler.Lower(NewMod(), name, Creature(body));
        return (Assert.IsType<CreatureHandle>(handle), low);
    }

    [Fact]
    public void Thirty_shapes_across_24_joints_use_zero_slots_and_strip_parent_combat_colliders()
    {
        var joints = Enumerable.Range(0, 24).Select(i => $"joint_{i:D2}").ToArray();
        WriteCooked("serpent.animation.graph.json", joints);

        // 30 shapes across 24 joints: multiple shapes per joint, boxes + capsules + spheres, 0 AttachmentSlots consumed!
        var shapes = new List<HitShapeBlock>();
        for (var i = 0; i < 24; i++)
        {
            shapes.Add(HitShapeBlock.Box(joints[i], new Vector3(0.4f, 0.3f, 0.35f), new Vector3(0.1f, 0f, 0f),
                name: i == 0 ? "head" : $"seg_{i:D2}", damageFactor: i == 0 ? 2.0f : 1.0f));
        }
        // Add 6 extra shapes sharing joints (two shapes on head, capsule on joint_01, sphere on joint_02, etc.)
        shapes.Add(HitShapeBlock.Box("joint_00", new Vector3(0.25f, 0.2f, 0.25f), new Vector3(0.5f, 0.1f, 0f), name: "head", damageFactor: 2.0f));
        shapes.Add(HitShapeBlock.Capsule("joint_01", 0.3f, 0.75f, new Vector3(0.2f, 0.0f, 0.0f), name: "neck"));
        shapes.Add(HitShapeBlock.Sphere("joint_02", 0.45f, new Vector3(0f, 0.2f, 0f), name: "crest", damageFactor: 1.5f));
        shapes.Add(HitShapeBlock.Box("joint_03", new Vector3(0.5f, 0.4f, 0.5f), name: "shell", damageFactor: 0.25f));
        shapes.Add(HitShapeBlock.Box("joint_04", new Vector3(0.5f, 0.4f, 0.5f), name: "shell", damageFactor: 0.25f));
        shapes.Add(HitShapeBlock.Capsule("joint_05", 0.2f, 0.4f, name: "claw_L", damageFactor: 0.0f, enabled: false));

        var body = new BodyBlock { Model = "models/creature.glb", HitShapes = shapes };
        var (handle, low) = CompileCreature("serpent", body);

        Assert.Equal(30, handle.HitShapes.Count);
        Assert.Empty(handle.AttachmentPoints);
        Assert.All(handle.HitShapes, s => Assert.False(string.IsNullOrWhiteSpace(s.DisplayName)));

        var templates = low.Json["templates"]!.AsArray();
        // Template 0 is the parent creature clone: must strip parent Combat colliders!
        var parentTpl = templates[0]!.AsObject();
        Assert.True((bool)parentTpl["stripCombatColliders"]!);

        // Child collider templates follow:
        // joint_00 has 2 boxes with identical (name="head", factor=2.0, enabled=true, kind=Box) -> merged into 1 child template!
        var headTpl = templates.Select(n => n!.AsObject())
            .Single(t => t["name"]!.GetValue<string>() == "hs-test.serpent.hs.box2.1");
        Assert.Equal(BodyHitShapes.BaseColliderTemplate, (string)headTpl["base"]!);
        Assert.Equal("BoxColliderData", (string)headTpl["growArrays"]!["ColliderResourceComponent.colliders[0].dataArray"]!["type"]!);
        Assert.Equal(3, (int)headTpl["growArrays"]!["ColliderResourceComponent.colliders[0].dataArray"]!["count"]!);
        Assert.Equal(2, (int)headTpl["growArrays"]!["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList"]!);
        Assert.False((bool)headTpl["fields"]!["ColliderResourceComponent.colliders[0].dataArray[0].enabled"]!);
        Assert.Equal(1, (int)headTpl["fields"]!["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[0]"]!);
        Assert.Equal(2, (int)headTpl["fields"]!["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[1]"]!);
        // Child templates always start with ServerToggleState.state == false so Spawn.TryEntity (scale 1.0, parent root)
        // never builds a stale scale-1.0 Jolt shape; kiln_hit_shapes writes initial pose + scale and transitions 0 -> 1.
        Assert.False((bool)headTpl["fields"]!["ServerToggleState.state"]!);
        Assert.False((bool)headTpl["fields"]!["ColliderResourceComponent.colliders[0].dataArray[1].colliderModeSetup.death"]!);
        Assert.False((bool)headTpl["fields"]!["ColliderResourceComponent.colliders[0].dataArray[1].colliderModeSetup.divingDeath"]!);
        Assert.Contains("ServerToggleState", headTpl["addComponents"]!.AsArray().Select(x => x!.GetValue<string>()));

        // No part's place is sent to the players, whatever its kind; the creature's own is, and nothing on a part needs it there
        var parts = templates.Skip(1).Select(n => n!.AsObject()).ToList();
        Assert.Equal(low.Json["hitShapes"]!.AsArray().Count, parts.Count);
        Assert.All(parts, t =>
        {
            Assert.True((bool)t["fields"]!["omitTransformReplication"]!);
            Assert.Equal(["RenderTransform"], t["removeComponents"]!.AsArray().Select(x => (string)x!));
            Assert.Equal(["ServerToggleState"], t["addComponents"]!.AsArray().Select(x => (string)x!));
            Assert.Equal(["CollisionFeedbackMaterialComponent"], t["copyComponents"]!.AsObject().Select(x => x.Key));
        });
        Assert.False(parentTpl["fields"]!.AsObject().ContainsKey("omitTransformReplication"));

        // Verify capsule X-axis alignment: center (0.2, 0, 0), halfLength 0.75 along +X -> bottom sphere at (-0.55, 0, 0), length 1.5
        var summary = low.Json["hitShapes"]!.AsArray();
        var neckIdx = summary.Select((n, idx) => (n!.AsObject(), idx)).Single(x => (string?)x.Item1["name"] == "neck").idx;
        var neckTpl = templates[1 + neckIdx]!.AsObject();
        var neckFields = neckTpl["fields"]!.AsObject();
        Assert.Equal(-0.55f, (float)neckFields["ColliderResourceComponent.colliders[0].dataArray[0].offset.x"]!, 3);
        Assert.Equal(0f, (float)neckFields["ColliderResourceComponent.colliders[0].dataArray[0].offset.y"]!, 3);
        Assert.Equal(1.5f, (float)neckFields["ColliderResourceComponent.colliders[0].dataArray[0].shape.length"]!, 3);
        Assert.Equal(0.3f, (float)neckFields["ColliderResourceComponent.colliders[0].dataArray[0].shape.radius"]!, 3);
        Assert.Equal(0, (int)neckFields["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[0]"]!);

        // Verify sphere group uses SphereColliderData and skips dataArray[0]
        var crestIdx = summary.Select((n, idx) => (n!.AsObject(), idx)).Single(x => (string?)x.Item1["name"] == "crest").idx;
        var crestTpl = templates[1 + crestIdx]!.AsObject();
        Assert.Equal("SphereColliderData", (string)crestTpl["growArrays"]!["ColliderResourceComponent.colliders[0].dataArray"]!["type"]!);
        Assert.Equal(0.45f, (float)crestTpl["fields"]!["ColliderResourceComponent.colliders[0].dataArray[1].shape.radius"]!, 3);
        Assert.Equal(1, (int)crestTpl["fields"]!["ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[0]"]!);

        // Verify disabled-at-spawn claw_L starts with ServerToggleState.state == false
        var clawIdx = summary.Select((n, idx) => (n!.AsObject(), idx)).Single(x => (string?)x.Item1["name"] == "claw_L").idx;
        var clawTpl = templates[1 + clawIdx]!.AsObject();
        Assert.False((bool)clawTpl["fields"]!["ServerToggleState.state"]!);
    }

    private const string Collider = "ColliderResourceComponent.colliders[0]";

    // The child templates of a creature with these shapes: guid, name, the record's structure and the physics hash
    private List<(string Guid, string Name, string Structure, uint Hash)> Parts(params HitShapeBlock[] shapes)
    {
        var (_, low) = CompileCreature("reloaded", new BodyBlock { Model = "models/creature.glb", HitShapes = shapes });
        return low.Json["templates"]!.AsArray().Skip(1).Select(n => n!.AsObject()).Select(t => (
            (string)t["guid"]!, (string)t["name"]!, t["growArrays"]?.ToJsonString() ?? "",
            (uint)t["fields"]![$"{Collider}.joltObjects[0].hash.value"]!)).ToList();
    }

    // The game keeps a built physics shape by its hash for as long as it runs. A reload that changes a shape's numbers
    // alone would get the old shape back under the old hash.
    [Fact]
    public void A_reload_that_changes_a_shape_changes_its_physics_hash()
    {
        WriteCooked("reloaded.animation.graph.json", ["head", "tail"]);
        HitShapeBlock Head(float x = 0.4f, float y = 0f) => HitShapeBlock.Box("head", new Vector3(x, 0.3f, 0.3f), new Vector3(0f, y, 0f), name: "head");
        var first = Assert.Single(Parts(Head()));

        Assert.Equal(first, Assert.Single(Parts(Head())));  // the same shape keeps its hash
        var bigger = Assert.Single(Parts(Head(x: 0.8f)));
        var moved = Assert.Single(Parts(Head(y: 0.5f)));
        var turned = Assert.Single(Parts(Head() with { Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f) }));
        Assert.All([bigger, moved, turned], p => Assert.Equal(first.Guid, p.Guid));  // the template stays
        Assert.Equal(4, new[] { first.Hash, bigger.Hash, moved.Hash, turned.Hash }.Distinct().Count());

        var capsules = new[] { HitShapeBlock.Capsule("tail", 0.2f, 0.5f), HitShapeBlock.Capsule("tail", 0.3f, 0.5f), HitShapeBlock.Capsule("tail", 0.2f, 0.7f) }
            .Select(c => Assert.Single(Parts(c)).Hash).ToList();
        Assert.Equal(3, capsules.Distinct().Count());
        Assert.NotEqual(Assert.Single(Parts(HitShapeBlock.Sphere("tail", 0.2f))).Hash, Assert.Single(Parts(HitShapeBlock.Sphere("tail", 0.3f))).Hash);
        Assert.All(capsules, h => Assert.NotEqual(0u, h));
    }

    // A template's record is built once while the game runs; a reload writes only its fields again. So a template must
    // always have the same number and kind of shapes, however the shapes are reordered, added or taken away.
    [Fact]
    public void A_reload_never_gives_a_built_template_shapes_of_another_kind_or_number()
    {
        WriteCooked("reloaded.animation.graph.json", ["head", "neck", "tail"]);
        var head = HitShapeBlock.Box("head", new Vector3(0.4f, 0.3f, 0.3f), name: "head");
        var horn = HitShapeBlock.Box("head", new Vector3(0.1f, 0.1f, 0.4f), name: "head");
        var neck = HitShapeBlock.Capsule("neck", 0.2f, 0.5f, name: "neck");
        var tail = HitShapeBlock.Sphere("tail", 0.3f, name: "tail");
        HitShapeBlock[][] reloads =
        [
            [head, neck, tail], [tail, head, neck], [neck, tail], [head, horn, neck, tail], [tail, tail with { Name = "tip" }, head], [head, neck, tail],
        ];

        var built = new Dictionary<string, (string Name, string Structure)>();
        foreach (var shapes in reloads)
        {
            var parts = Parts(shapes);
            Assert.Equal(parts.Count, parts.Select(p => p.Guid).Distinct().Count());
            Assert.Equal(parts.Count, parts.Select(p => p.Name).Distinct().Count());
            foreach (var p in parts)
            {
                built.TryAdd(p.Guid, (p.Name, p.Structure));
                Assert.Equal(built[p.Guid], (p.Name, p.Structure));
            }
        }
        // the game's template table has few free places: only a structure not seen before may take one
        Assert.Equal(5, built.Count);  // box, capsule, sphere, two boxes, a second sphere
    }

    [Fact]
    public void A_shape_that_can_never_be_switched_on_and_very_many_parts_are_warned_about()
    {
        var joints = Enumerable.Range(0, 40).Select(i => $"j{i:D2}").ToArray();
        WriteCooked("warned.animation.graph.json", joints);
        List<string> Warnings(params HitShapeBlock[] shapes)
        {
            var mod = NewMod();
            var before = Lowered._sinkOverride;
            Lowered._sinkOverride = new NoGame();
            try { Compiler.Define(mod, "warned", Creature(new BodyBlock { Model = "models/creature.glb", HitShapes = shapes })); }
            finally { Lowered._sinkOverride = before; }
            return [.. mod.Warnings.Where(w => w.Contains("hitShapes", StringComparison.Ordinal))];
        }

        Assert.Contains("hitShapes[0].enabled", Assert.Single(Warnings(HitShapeBlock.Sphere("j00", 0.2f, enabled: false))));
        Assert.Empty(Warnings(HitShapeBlock.Sphere("j00", 0.2f, name: "guard", enabled: false), HitShapeBlock.Sphere("j01", 0.2f)));

        // the parts count, not the shapes: shapes of one joint, name, factor and kind are one part
        Assert.Empty(Warnings([.. joints.Take(32).SelectMany(j => new[] { HitShapeBlock.Sphere(j, 0.2f), HitShapeBlock.Sphere(j, 0.3f) })]));
        Assert.Contains("33 parts", Assert.Single(Warnings([.. joints.Take(33).Select(j => HitShapeBlock.Sphere(j, 0.2f))])));
    }

    private sealed class NoGame : Lowered.ILoweredSink
    {
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, JsonObject def) { }
        public void Item(ulong owner, ItemDefinition d) { }
        public void Recipe(ulong owner, RecipeDefinition d) { }
    }

    [Fact]
    public void Creature_without_hitShapes_is_completely_unchanged()
    {
        WriteCooked("plain.animation.graph.json", ["root", "spine"]);
        var (handle, low) = CompileCreature("plain", new BodyBlock { Model = "models/creature.glb" });

        Assert.Empty(handle.HitShapes);
        var templates = low.Json["templates"]!.AsArray();
        Assert.Single(templates);
        Assert.Null(templates[0]!["stripCombatColliders"]);
        Assert.Null(low.Json["hitShapes"]);
    }

    [Fact]
    public void Json_parsing_and_validation_handle_all_three_primitives_and_reject_invalid_fields()
    {
        var body = BlockJson.Parse<BodyBlock>("""
            {
              "model": "models/creature.glb",
              "hitShapes": [
                { "joint": "shell_top", "shape": "box", "center": [0, 0.5, 0], "halfSize": [0.8, 0.4, 0.9], "orientation": [0, 0, 0, 1], "name": "shell", "damageFactor": 0.25 },
                { "joint": "head", "shape": "capsule", "radius": 0.25, "halfLength": 0.35, "name": "head", "damageFactor": 2.0, "enabled": false },
                { "joint": "claw_R", "shape": "sphere", "radius": 0.2, "damageFactor": 0 }
              ]
            }
            """);
        Assert.Equal(3, body.HitShapes!.Count);
        Assert.Equal(HitShapeKind.Box, body.HitShapes[0].Shape);
        Assert.Equal(0.25f, body.HitShapes[0].DamageFactor);
        Assert.Equal(Quaternion.Identity, body.HitShapes[0].Orientation);
        Assert.Equal(HitShapeKind.Capsule, body.HitShapes[1].Shape);
        Assert.False(body.HitShapes[1].Enabled);
        Assert.Equal(HitShapeKind.Sphere, body.HitShapes[2].Shape);
        Assert.Equal(0f, body.HitShapes[2].DamageFactor);
        Assert.Null(body.HitShapes[2].Name);

        WriteCooked("bad.animation.graph.json", ["root"]);
        Assert.Equal("body.hitShapes[0].joint",
            Assert.Throws<BlockError>(() => CompileCreature("bad", new BodyBlock
            {
                Model = "models/creature.glb",
                HitShapes = [HitShapeBlock.Box("missing_joint", Vector3.One)],
            })).Field);

        Assert.Equal("body.hitShapes[0].damageFactor",
            Assert.Throws<BlockError>(() => CompileCreature("bad", new BodyBlock
            {
                Model = "models/creature.glb",
                HitShapes = [HitShapeBlock.Box("root", Vector3.One, damageFactor: -0.5f)],
            })).Field);

        Assert.Equal("body.hitShapes[0].damageFactor",
            Assert.Throws<BlockError>(() => CompileCreature("bad", new BodyBlock
            {
                Model = "models/creature.glb",
                HitShapes = [HitShapeBlock.Box("root", Vector3.One, damageFactor: float.NaN)],
            })).Field);

        Assert.Equal("body.hitShapes[0].damageFactor",
            Assert.Throws<BlockError>(() => CompileCreature("bad", new BodyBlock
            {
                Model = "models/creature.glb",
                HitShapes = [HitShapeBlock.Box("root", Vector3.One, damageFactor: float.PositiveInfinity)],
            })).Field);

        // JSON null for non-nullable damageFactor or enabled must be rejected cleanly.
        Assert.Throws<JsonException>(() => BlockJson.Parse<BodyBlock>("""
            { "model": "models/creature.glb", "hitShapes": [{ "joint": "root", "shape": "box", "halfSize": [1, 1, 1], "damageFactor": null }] }
            """));
        Assert.Throws<JsonException>(() => BlockJson.Parse<BodyBlock>("""
            { "model": "models/creature.glb", "hitShapes": [{ "joint": "root", "shape": "box", "halfSize": [1, 1, 1], "enabled": null }] }
            """));

        Assert.Equal("body.hitShapes[0].halfSize",
            Assert.Throws<BlockError>(() => CompileCreature("bad", new BodyBlock
            {
                Model = "models/creature.glb",
                HitShapes = [new HitShapeBlock { Joint = "root", Shape = HitShapeKind.Box }],
            })).Field);

        Assert.Equal("body.hitShapes",
            Assert.Throws<BlockError>(() => CompileCreature("bad", new BodyBlock
            {
                Template = Bodies.Vukah.Template,
                HitShapes = [HitShapeBlock.Box("root", Vector3.One)],
            })).Field);
    }

    [Fact]
    public void Runtime_toggle_and_readback_work_for_shared_and_distinct_names()
    {
        var fake = new FakeBackend(new EntityId(777),
        [
            new FakePart(new EntityId(801), 0, "head", "head", 2.0f, true),
            new FakePart(new EntityId(802), 1, "shell_a", "shell", 0.25f, true),
            new FakePart(new EntityId(803), 2, "shell_b", "shell", 0.25f, true),
            new FakePart(new EntityId(804), 3, "claw_L", "claw_L", 0.0f, false),
        ]);
        HitShapesRuntime.BackendOverride = fake;

        var id = new EntityId(777);
        var cref = Creatures.Of(id);

        Assert.True(CreatureHitShapes.IsEnabled(id, "head"));
        Assert.True(cref.IsHitShapeEnabled("shell"));
        Assert.False(cref.IsHitShapeEnabled("claw_L"));
        Assert.Null(cref.IsHitShapeEnabled("nonexistent"));

        // Retract head into shell -> disabled
        Assert.Equal(1, cref.SetHitShapeEnabled("head", false));
        Assert.False(CreatureHitShapes.IsEnabled(id, "head"));

        // Raise guard claw -> enabled
        Assert.Equal(1, CreatureHitShapes.SetEnabled(id, "claw_L", true));
        Assert.True(cref.IsHitShapeEnabled("claw_L"));

        // Disable shared "shell" -> switches both parts off
        Assert.Equal(2, cref.SetHitShapeEnabled("shell", false));
        Assert.False(cref.IsHitShapeEnabled("shell"));

        var live = cref.GetHitShapes();
        Assert.Equal(4, live.Count);
        Assert.All(live, p => Assert.False(string.IsNullOrWhiteSpace(p.DisplayName)));
        Assert.Equal(new EntityId(801), live[0].PartEntity);
        Assert.False(live[0].Enabled);
        Assert.False(live[0].Active);
        Assert.True(live[3].Enabled);
        Assert.True(live[3].Active);
    }

    private sealed class FakePart(EntityId part, int jointIndex, string joint, string? name, float factor, bool enabled)
    {
        public EntityId Part { get; } = part;
        public int JointIndex { get; } = jointIndex;
        public string Joint { get; } = joint;
        public string? Name { get; } = name;
        public float Factor { get; } = factor;
        public bool Enabled { get; set; } = enabled;
    }

    private sealed class FakeBackend(EntityId target, List<FakePart> parts) : IHitShapesBackend
    {
        public int SetEnabled(EntityId creature, string name, bool enabled)
        {
            if (creature != target) return 0;
            var n = 0;
            foreach (var p in parts)
            {
                if (string.Equals(p.Name, name, StringComparison.Ordinal))
                {
                    p.Enabled = enabled;
                    n++;
                }
            }
            return n;
        }

        public IReadOnlyList<LiveHitShape> Get(EntityId creature) =>
            creature != target
                ? []
                : parts.Select(p => new LiveHitShape(p.Part, p.JointIndex, p.Joint, p.Name, p.Factor, p.Enabled, p.Enabled)).ToList();
    }

    [Fact]
    public void Runtime_attach_uses_Transient_and_NoTrack_and_survives_partial_spawn_and_mod_unload_reload()
    {
        var ops = new FakeRuntimeOps();
        HitShapesRuntime.OpsOverride = ops;

        var tplGuid = new Guid("bbbbbbbb-cccc-4ddd-8eee-ffffffff0001");
        var groups = new List<HitShapeGroup>
        {
            new(Guid.NewGuid(), "hs-test.boss.hs.0", 0, "head", "head", 2.0f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
            new(Guid.NewGuid(), "hs-test.boss.hs.1", 1, "guard", "guard", 0.0f, false, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
            new(Guid.NewGuid(), "hs-test.boss.hs.2", 2, "tail", "tail", 1.0f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
        };
        var creature = new NpcCreature
        {
            Mod = "hs-test",
            Name = "boss",
            Variant = "hs-test:boss",
            Template = "hs-test.boss",
            TemplateGuid = tplGuid,
            Owner = Creatures.OwnerKey.Named("test:hs-test"),
            HitShapeGroups = groups,
        };
        NpcRuntime.Register(creature);
        Assert.NotNull(NpcRuntime.Of("hs-test:boss"));

        // 1. Normal attach: spawns all 3 children with SpawnFlags.Transient | SpawnFlags.NoTrack, binds under blocks:hit_shapes owner (not mod owner!)
        var parent1 = new EntityId(1001);
        ops.Alive.Add(parent1);
        HitShapesRuntime.Attach(creature, parent1);
        Assert.True(HitShapesRuntime.IsAttached(parent1));
        Assert.Equal(3, ops.SpawnCalls.Count);
        Assert.All(ops.SpawnCalls, call =>
        {
            Assert.True((call.Options.Flags & SpawnFlags.Transient) != 0);
            Assert.True((call.Options.Flags & SpawnFlags.NoTrack) != 0);
        });
        Assert.NotEqual(creature.Owner.Native, ops.LastBindOwner);
        Assert.Equal(3, ops.BoundCount(parent1));

        // 2. Partial spawn failure (pool full after 1 of 3 shapes): binds the 1 spawned shape so creature stays hittable!
        var parent2 = new EntityId(1002);
        ops.Alive.Add(parent2);
        ops.FailAfterSpawns = 1;
        HitShapesRuntime.Attach(creature, parent2);
        Assert.True(HitShapesRuntime.IsAttached(parent2));
        Assert.Equal(1, ops.BoundCount(parent2));
        Assert.Empty(ops.Destroyed);

        // 3. Full spawn failure (0 parts): leaves unbound and retries once pool frees up.
        var parent3 = new EntityId(1003);
        ops.Alive.Add(parent3);
        ops.FailAfterSpawns = 0;
        HitShapesRuntime.Attach(creature, parent3);
        Assert.False(HitShapesRuntime.IsAttached(parent3));
        ops.FailAfterSpawns = int.MaxValue;
        HitShapesRuntime.Attach(creature, parent3);
        Assert.True(HitShapesRuntime.IsAttached(parent3));
        Assert.Equal(3, ops.BoundCount(parent3));

        // 4. Mod unload: NpcRuntime.Forget removes ByVariant (no poll respawn loop), HitShapesRuntime.Unload keeps
        // living creatures' colliders alive AND re-enables disabled shapes ("guard") so creatures never become unhittable!
        NpcRuntime.Forget("hs-test");
        Assert.Null(NpcRuntime.Of("hs-test:boss"));
        HitShapesRuntime.Unload("hs-test");
        Assert.True(HitShapesRuntime.IsAttached(parent1));
        Assert.Empty(ops.Unbound);
        Assert.Empty(ops.Destroyed);
        Assert.Contains((parent1, "guard", true), ops.ToggleCalls);

        // 5. Mod reload: Register replaces profile and re-attaches living creatures cleanly (unbind + destroy old + bind new).
        var reloadedGroups = new List<HitShapeGroup>
        {
            new(Guid.NewGuid(), "hs-test.boss.hs.0", 0, "head", "head", 3.0f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
        };
        var reloaded = new NpcCreature
        {
            Mod = "hs-test",
            Name = "boss",
            Variant = "hs-test:boss",
            Template = "hs-test.boss",
            TemplateGuid = tplGuid,
            Owner = Creatures.OwnerKey.Named("test:hs-test:v2"),
            HitShapeGroups = reloadedGroups,
        };
        NpcRuntime.Register(reloaded);
        Assert.True(ops.Destroyed.Count >= 3);
        Assert.True(HitShapesRuntime.IsAttached(parent1));
        Assert.Equal(1, ops.BoundCount(parent1));

        // 6. Native prune on recycled parent EntityId (Exists && !IsDead, but native hit_shapes_pre pruned it -> IsBound false):
        //    Prune must evict stale Bound entry and destroy old parts so re-attach succeeds cleanly.
        ops.BoundParts.Remove(parent1.Value);  // simulate native prune when old entity despawned and ID recycled
        ops.Destroyed.Clear();
        HitShapesRuntime.Prune();
        Assert.False(HitShapesRuntime.IsAttached(parent1));
        Assert.Single(ops.Destroyed);
        HitShapesRuntime.Attach(reloaded, parent1);
        Assert.True(HitShapesRuntime.IsAttached(parent1));
        Assert.Equal(1, ops.BoundCount(parent1));

        // 7. Hosted world stop (ClearWorld) clears Bound without wiping persistent profiles for the next world.
        HitShapesRuntime.ClearWorld();
        Assert.False(HitShapesRuntime.IsAttached(parent1));
        Assert.True(HitShapesRuntime.HasProfiles);
        Assert.NotNull(HitShapesRuntime.TryGetProfile("hs-test:boss", tplGuid));
    }

    [Fact]
    public void Partial_spawn_prioritizes_enabled_shapes_failed_reload_keeps_old_shapes_and_two_mods_do_not_collide()
    {
        var ops = new FakeRuntimeOps();
        HitShapesRuntime.OpsOverride = ops;

        // 1. Group 0 is initially disabled, Group 1 is enabled; pool fills after 1 spawn -> MUST spawn/bind the enabled shape!
        var tplA = new Guid("bbbbbbbb-cccc-4ddd-8eee-ffffffff0010");
        var creatureA = new NpcCreature
        {
            Mod = "mod-alpha",
            Name = "boss",
            Variant = "mod-alpha:boss",
            Template = "mod-alpha.boss",
            TemplateGuid = tplA,
            Owner = Creatures.OwnerKey.Named("test:mod-alpha"),
            HitShapeGroups =
            [
                new(Guid.NewGuid(), "mod-alpha.boss.hs.0", 0, "guard", "guard", 0.0f, false, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
                new(Guid.NewGuid(), "mod-alpha.boss.hs.1", 1, "head", "head", 2.0f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
            ],
        };
        NpcRuntime.Register(creatureA);
        var pA = new EntityId(2001);
        ops.Alive.Add(pA);
        ops.FailAfterSpawns = 1;
        HitShapesRuntime.Attach(creatureA, pA);
        Assert.True(HitShapesRuntime.IsAttached(pA));
        Assert.Equal(1, ops.BoundCount(pA));
        Assert.True(ops.LastBindEnabledCount >= 1, "partial spawn must prioritize initially-enabled shapes so creature stays hittable");

        // 2. Two mods with the same block name ("boss") stay isolated across Register and Unload.
        ops.FailAfterSpawns = int.MaxValue;
        var tplB = new Guid("bbbbbbbb-cccc-4ddd-8eee-ffffffff0011");
        var creatureB = new NpcCreature
        {
            Mod = "mod-beta",
            Name = "boss",
            Variant = "mod-beta:boss",
            Template = "mod-beta.boss",
            TemplateGuid = tplB,
            Owner = Creatures.OwnerKey.Named("test:mod-beta"),
            HitShapeGroups =
            [
                new(Guid.NewGuid(), "mod-beta.boss.hs.0", 0, "shell", "shell", 0.5f, false, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
                new(Guid.NewGuid(), "mod-beta.boss.hs.1", 1, "core", "core", 1.5f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
            ],
        };
        NpcRuntime.Register(creatureB);
        var pB = new EntityId(2002);
        ops.Alive.Add(pB);
        HitShapesRuntime.Attach(creatureB, pB);
        Assert.True(HitShapesRuntime.IsAttached(pB));

        // Unloading mod-alpha must NOT touch mod-beta's shapes or profiles.
        ops.ToggleCalls.Clear();
        NpcRuntime.Forget("mod-alpha");
        HitShapesRuntime.Unload("mod-alpha");
        Assert.Contains((pA, "guard", true), ops.ToggleCalls);
        Assert.DoesNotContain(ops.ToggleCalls, t => t.Parent == pB);
        Assert.NotNull(NpcRuntime.Of("mod-beta:boss"));

        // 3. Hot-reload whose new templates cannot spawn (e.g. pool full or un-booted template) MUST keep old shapes bound!
        ops.Destroyed.Clear();
        ops.Unbound.Clear();
        ops.FailAfterSpawns = 0;
        var brokenReload = new NpcCreature
        {
            Mod = "mod-beta",
            Name = "boss",
            Variant = "mod-beta:boss",
            Template = "mod-beta.boss",
            TemplateGuid = tplB,
            Owner = Creatures.OwnerKey.Named("test:mod-beta:v2"),
            HitShapeGroups =
            [
                new(Guid.NewGuid(), "mod-beta.boss.hs.99", 0, "new_part", "new_part", 1.0f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
            ],
        };
        NpcRuntime.Register(brokenReload);
        Assert.True(HitShapesRuntime.IsAttached(pB));
        Assert.Equal(2, ops.BoundCount(pB));
        Assert.Empty(ops.Destroyed);
        Assert.Empty(ops.Unbound);

        // 4. Permanent Bind failure (Unavailable) does not churn spawn/destroy on repeated Attach calls.
        ops.FailAfterSpawns = int.MaxValue;
        ops.BindResult = HitShapesNative.Unavailable;
        var pC = new EntityId(2003);
        ops.Alive.Add(pC);
        ops.SpawnCalls.Clear();
        HitShapesRuntime.Attach(creatureB, pC);
        var spawnsAfterFirstFail = ops.SpawnCalls.Count;
        HitShapesRuntime.Attach(creatureB, pC);
        Assert.Equal(spawnsAfterFirstFail, ops.SpawnCalls.Count);
        ops.BindResult = HitShapesNative.Ok;
    }

    [Fact]
    public void Unloaded_mod_collectible_assembly_is_not_pinned_while_living_creature_keeps_hit_shapes()
    {
        var ops = new FakeRuntimeOps();
        HitShapesRuntime.OpsOverride = ops;
        var parent = new EntityId(3001);
        ops.Alive.Add(parent);

        var weak = RegisterAttachAndUnloadCollectibleMod(parent);
        for (var i = 0; i < 15 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive, "HitShapesRuntime must hold zero references to unloaded mod code/ALC");
        Assert.True(HitShapesRuntime.IsAttached(parent), "living creature must keep its hit shapes after mod assembly collects");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference RegisterAttachAndUnloadCollectibleMod(EntityId parent)
    {
        var dynAsm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new System.Reflection.AssemblyName("CollectibleHitShapeMod_" + Guid.NewGuid().ToString("N")),
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var modBuilder = dynAsm.DefineDynamicModule("Main");
        var typeBuilder = modBuilder.DefineType("ModMarker", System.Reflection.TypeAttributes.Public);
        var markerType = typeBuilder.CreateType()!;
        var markerInstance = Activator.CreateInstance(markerType)!;
        // Closure over a collectible-assembly object stored only in NpcCreature.Brain — must be forgotten on unload!
        Func<NpcBrain> pinnedBrain = () => { _ = markerInstance; throw new NotImplementedException(); };

        var creature = new NpcCreature
        {
            Mod = "collectible-hs-mod",
            Name = "golem",
            Variant = "collectible-hs-mod:golem",
            Template = "collectible-hs-mod.golem",
            TemplateGuid = new Guid("bbbbbbbb-cccc-4ddd-8eee-ffffffff0020"),
            Owner = Creatures.OwnerKey.Named("test:collectible-hs-mod"),
            Brain = pinnedBrain,
            HitShapeGroups =
            [
                new(Guid.NewGuid(), "collectible-hs-mod.golem.hs.0", 0, "head", "head", 2.0f, true, Vector3.Zero, Quaternion.Identity, HitShapeKind.Box, []),
            ],
        };
        NpcRuntime.Register(creature);
        HitShapesRuntime.Attach(creature, parent);
        NpcRuntime.Forget("collectible-hs-mod");
        HitShapesRuntime.Unload("collectible-hs-mod");
        return new WeakReference(dynAsm);
    }

    private sealed class FakeRuntimeOps : IHitShapesRuntimeOps
    {
        private uint _nextEntity = 5000;
        public HashSet<EntityId> Alive { get; } = [];
        public List<(string Template, SpawnOptions Options)> SpawnCalls { get; } = [];
        public List<EntityRef> Destroyed { get; } = [];
        public List<EntityId> Unbound { get; } = [];
        public List<(EntityId Parent, string Name, bool Enabled)> ToggleCalls { get; } = [];
        public Dictionary<uint, int> BoundParts { get; } = [];
        public ulong LastBindOwner { get; private set; }
        public int LastBindEnabledCount { get; private set; }
        public int FailAfterSpawns { get; set; } = int.MaxValue;
        public int BindResult { get; set; } = HitShapesNative.Ok;
        private int _spawnsInBatch;

        public bool OnServerTick => true;
        public bool IsAvailable(out string? reason) { reason = null; return true; }
        public bool Exists(EntityId entity) => Alive.Contains(entity);
        public bool IsDead(EntityId entity) => false;
        public bool IsBound(EntityId parent) => BoundParts.TryGetValue(parent.Value, out var n) && n > 0;
        public bool TryGetPosition(EntityId entity, out WorldPosition pos) { pos = new WorldPosition(1, 2, 3); return true; }
        public byte[]? ReadFaction(EntityId entity) => [2];

        public (bool Ok, EntityRef Entity, string? Reason) TrySpawn(string templateName, WorldPosition pos, SpawnOptions options)
        {
            if (_spawnsInBatch >= FailAfterSpawns)
            {
                _spawnsInBatch = 0;
                return (false, EntityRef.None, "entity pool full");
            }
            _spawnsInBatch++;
            SpawnCalls.Add((templateName, options));
            return (true, new EntityRef(new EntityId(_nextEntity++), 0), null);
        }

        public void DestroyIfAlive(EntityRef entity) => Destroyed.Add(entity);

        public int Bind(ulong owner, EntityId parent, ReadOnlySpan<HitShapesNative.PartDesc> descs)
        {
            _spawnsInBatch = 0;
            LastBindOwner = owner;
            var enabled = 0;
            foreach (var d in descs) if (d.Enabled != 0) enabled++;
            LastBindEnabledCount = enabled;
            if (BindResult != HitShapesNative.Ok) return BindResult;
            BoundParts[parent.Value] = descs.Length;
            return HitShapesNative.Ok;
        }

        public void Unbind(EntityId parent)
        {
            Unbound.Add(parent);
            BoundParts.Remove(parent.Value);
        }

        public int SetEnabled(EntityId parent, string name, bool enabled)
        {
            ToggleCalls.Add((parent, name, enabled));
            return 1;
        }

        public IReadOnlyList<LiveHitShape> Get(EntityId parent, IReadOnlyDictionary<int, string>? jointNames) => [];
        public int BoundCount(EntityId parent) => BoundParts.GetValueOrDefault(parent.Value);
    }
}

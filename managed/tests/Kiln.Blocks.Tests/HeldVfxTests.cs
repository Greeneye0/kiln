// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("served seam")]
public sealed class HeldVfxTests
{
    private const string Glow = "826ea0d6-2181-4fea-8aba-3491cd40c39d";
    private const string Model = "6c1f0c5e-6a4b-4f0a-9c57-2d8f6b1a9e11";
    private const string Offset = "VfxComponent.attachmentOffset.localOffset";
    private const string Effect = "VfxComponentResource.vfx";
    private const string Attachment = "SlotAttachment.attachmentSlot";
    private const string Name = "held-test.light.held";
    private const string Pair = Name + ".pair";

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

    // Commit through the usual ledger, supply just the game's rows, then apply the content-ready rules in order.
    private static Dictionary<string, JsonObject> Resolve(ModBlocks mod, Lowered low, string? expectedItem, HeldRow starter, HeldRow? parent = null)
    {
        using var sink = new CountingSink();
        low.Commit();
        var read = Compiler.HeldVisuals;
        try
        {
            Compiler.HeldVisuals = (item, pair, rigid) =>
            {
                Assert.Equal(expectedItem, item);
                Assert.Equal(parent != null, pair);
                Assert.NotNull(rigid);
                return (starter, parent);
            };
            Assert.Single(mod.ReadyChecks)(Assert.Fail);
        }
        finally { Compiler.HeldVisuals = read; }
        foreach (var (late, _) in low.VfxLates) late.Fill(new VfxResolved(Guid.Parse(Glow), null, null));
        var fields = low.Json["templates"]!.AsArray().ToDictionary(t => (string)t!["name"]!, t => t!["fields"]!.DeepClone().AsObject());
        foreach (var (section, entry, rules) in mod.ReadyRules)
            if (section == "templates") Compiler.Merge(fields[entry], rules);
        return fields;
    }

    [Theory]
    [InlineData("bow", "HandL")]
    [InlineData("greataxe", "HandL")]
    [InlineData("hammer", "HandL")]
    [InlineData("shield", "ArmL")]
    public void A_rigid_model_follows_its_starter_when_content_is_ready(string key, string slot)
    {
        var mod = Mod();
        var cls = WeaponClass.All.Single(c => c.Key == key);
        var low = Weapon(mod, cls, new VfxRef(Glow) { Offset = Vector3.Zero }, Model);
        var grip = JsonNode.Parse("""{"localOffset":{"z":0.25},"orientationOffset":{"y":1,"w":0}}""")!.AsObject();
        var row = new HeldRow(slot, [], new Dictionary<string, (JsonObject?, Guid)> { [slot] = (grip, Guid.Empty) });
        var fields = Resolve(mod, low, cls.Starter, row)[Name];
        Assert.Equal(slot, (string?)fields[Attachment]);
        Assert.Equal(0.25, (double?)fields["SlotAttachment.offset.localOffset.z"]);
        Assert.Equal(0, (int?)fields["SlotAttachment.offset.orientationOffset.w"]);
        Assert.Equal(Model, (string?)fields["ModelResource.model"]);
        Assert.Equal("Root", (string?)fields["VfxComponent.slot"]);
        Assert.Equal(Vector3.Zero, OnAxe(fields));
    }

    [Theory]
    [InlineData("ammo")]
    [InlineData("watering-can")]
    [InlineData("water-pouch")]
    public void Other_items_with_a_held_visual_also_follow_the_starter_without_enabling_animated_models(string key)
    {
        var mod = Mod();
        var kind = ItemKind.All.Single(k => k.Key == key);
        var item = new ItemBlock { Name = "Light", Kind = kind, Visual = new VisualBlock { Vfx = Glow } };
        var low = Compiler.Lower(mod, "light", item).Low;
        var fields = Resolve(mod, low, kind.Starter, new HeldRow("HandL", []))[Name];
        Assert.Equal("HandL", (string?)fields[Attachment]);
        var moving = item with { Visual = new VisualBlock { Animated = new AnimatedModel { Model = "m", Graph = "g" } } };
        Assert.Equal("visual.animated", Assert.Throws<BlockError>(() => Compiler.Lower(Mod(), "light", moving)).Field);
    }

    [Fact]
    public void The_starter_decides_the_hand_even_with_a_different_look_and_explicit_effect_slot()
    {
        var mod = Mod();
        var low = Weapon(mod, WeaponClass.Sword, new VfxRef(Glow) { Slot = VfxSlot.RightHand }, "item:Weapon_T1_1H_Axe_01");
        var fields = Resolve(mod, low, WeaponClass.Sword.Starter, new HeldRow("None", ["HandL"]))[Name];
        Assert.Equal("HandL", (string?)fields[Attachment]);
        Assert.Equal("HandR", (string?)fields["VfxComponent.slot"]);
        Assert.Equal("item:Weapon_T1_1H_Axe_01.iconModel", (string?)fields["ModelResource.model"]);
    }

    [Fact]
    public void An_ordinary_right_hand_adds_no_placement_override_and_a_plain_pair_needs_no_lookup()
    {
        var mod = Mod();
        var low = Weapon(mod, WeaponClass.Sword, Glow);
        var fields = Resolve(mod, low, WeaponClass.Sword.Starter, new HeldRow("HandR", []))[Name];
        Assert.Null(fields[Attachment]);
        Assert.Equal("HandR", (string?)fields["VfxComponent.slot"]);
        var plain = Mod();
        var daggers = Weapon(plain, WeaponClass.Daggers, null, Model);
        daggers.RunAfterCommitForTests();
        Assert.Empty(plain.ReadyChecks);
        Assert.Null(daggers.Json["templates"]);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(VfxSlot.LeftHand, true, false)]
    [InlineData(VfxSlot.RightHand, false, true)]
    [InlineData(VfxSlot.Weapon, true, true)]
    public void The_pair_holds_both_models_and_only_lights_the_selected_blades(VfxSlot? slot, bool left, bool right)
    {
        var mod = Mod();
        var low = Weapon(mod, WeaponClass.Daggers, new VfxRef(Glow) { Slot = slot, Offset = new(0.2f, 0, -0.1f) }, Model);
        var parent = Template(low, Pair);
        // A client can already have the old axe-based .held. A registered clone cannot change its base.
        Assert.DoesNotContain(low.Json["templates"]!.AsArray(), t => (string?)t!["guid"] == BlockIds.Derive("held-test", "template", "light.held").ToString());
        Assert.Equal(BlockIds.Derive("held-test", "template", "light.held.pair").ToString(), (string?)parent["guid"]);
        Assert.Equal(Compiler.AnimatedPairStarter, (string?)parent["base"]);
        Assert.Equal((string?)parent["guid"], (string?)low.Json["items"]![0]!["refs"]!["equipment.visualEntity"]);
        Assert.Null(parent["fields"]![Effect]);
        var resolved = Resolve(mod, low, WeaponClass.Daggers.Starter, new HeldRow(null, ["HandL", "HandR"]), new HeldRow(null, ["HandR", "HandL"]));
        Assert.Equal($"{Pair}.r", (string?)resolved[Pair]["SubEntities.subEntities[0].templateRef"]);
        Assert.Equal($"{Pair}.l", (string?)resolved[Pair]["SubEntities.subEntities[1].templateRef"]);
        foreach (var (suffix, lit) in new[] { ("l", left), ("r", right) })
        {
            var t = Template(low, $"{Pair}.{suffix}");
            Assert.Equal(BlockIds.Derive("held-test", "template", $"light.held.pair.{suffix}").ToString(), (string?)t["guid"]);
            var fields = resolved[$"{Pair}.{suffix}"];
            Assert.Equal(suffix == "l" ? "HandL" : "HandR", (string?)fields[Attachment]);
            Assert.Equal(Model, (string?)fields["ModelResource.model"]);
            Assert.Equal(lit ? Glow : "none", (string?)fields[Effect]);
            if (!lit) continue;
            Assert.Equal("Root", (string?)fields["VfxComponent.slot"]);
            Assert.Equal(new Vector3(0.2f, 0, -0.1f), OnAxe(fields));
        }
    }

    [Fact]
    public void A_game_name_is_resolved_once_for_each_lit_child()
    {
        var mod = Mod();
        var low = Weapon(mod, WeaponClass.Daggers, VfxRef.Game("Visuals_Axe_02_Light"));
        Assert.Equal(2, low.VfxLates.Count);
        var blades = new Dictionary<string, (JsonObject?, Guid)>
        {
            ["HandL"] = (null, Guid.NewGuid()),
            ["HandR"] = (null, Guid.NewGuid())
        };
        var row = new HeldRow(null, ["HandR", "HandL"], blades);
        var resolved = Resolve(mod, low, WeaponClass.Daggers.Starter, row, row);
        foreach (var (slot, (_, model)) in blades)
        {
            var fields = resolved[slot == "HandL" ? $"{Pair}.l" : $"{Pair}.r"];
            Assert.Equal(Glow, (string?)fields[Effect]);
            Assert.Equal(model.ToString(), (string?)fields["ModelResource.model"]);
            Assert.Equal(new Vector3(0, 0.8f, 0), OnAxe(fields));
        }
    }

    [Fact]
    public void A_missing_parent_or_a_missing_blade_cannot_partly_replace_a_pair()
    {
        var pair = new HeldRow(null, ["HandR", "HandL"]);
        foreach (var parent in new HeldRow?[] { null, new(null, ["HandL"]) })
        {
            var problems = new List<string>();
            Assert.Empty(Compiler.HeldRules("weapon light", "visual.vfx", Name, true, pair, parent, problems, new RigidLook(true, false)));
            Assert.Contains("weapon light, visual.vfx", Assert.Single(problems));
        }
    }

    // Base_Orb in the game's catalog has radius, lifetime, scaleMultiplier and color at words 0 through 3.
    private const string Orb = "081baeeb-9e25-4eda-82a9-57307bfda3dd";

    private static void CheckValues(JsonNode template, JsonNode values, int color, int size, int number)
    {
        Assert.Equal([Vfx.TemplateParametersComponent, Vfx.EntityParametersComponent],
            template["addComponents"]!.AsArray().Select(x => (string)x!));
        Assert.False((bool)template["fields"]!["VfxParametersOverwriteComponent.useVfxDefaultParameters"]!);
        foreach (var component in new[] { Vfx.TemplateParametersComponent, Vfx.EntityParametersComponent })
        {
            Assert.Equal(0xff302010u, (uint)values[$"{component}.parameters.data[{color}]"]!);
            Assert.Equal(BitConverter.SingleToUInt32Bits(2f), (uint)values[$"{component}.parameters.data[{size}]"]!);
            Assert.Equal(BitConverter.SingleToUInt32Bits(3f), (uint)values[$"{component}.parameters.data[{number}]"]!);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Each_lit_hand_gets_the_game_or_mod_effects_own_play_values(bool pair, bool moving)
    {
        var mod = Mod();
        mod.Handles["burst"] = Compiler.Lower(mod, "burst", new VfxBlock { Particles = [new ParticleBlock { Burst = 8, Lifetime = 0.5f }] }).Handle;
        foreach (var source in new[] { "burst", Orb, "game:Base_Orb" })
        {
            var own = source == "burst";
            var vfx = new VfxRef(source) { Tint = "#102030", Size = 2, Parameters = new() { [own ? "speed" : "radius"] = 3f } };
            var visual = new VisualBlock { Vfx = vfx, Animated = moving ? new AnimatedModel { Model = "blade", Graph = "turn" } : null };
            var low = Compiler.Lower(mod, "light", new WeaponBlock { Name = "Light", Class = pair ? WeaponClass.Daggers : WeaponClass.Sword, Visual = visual }).Low;
            var root = moving ? "held-test.light.moving" : pair ? Pair : Name;
            if (pair) Assert.Null(Template(low, root)["addComponents"]);
            var hands = pair ? new[] { root + ".r", root + ".l" } : [root];
            Assert.Equal(source == "game:Base_Orb" ? hands.Length : 0, low.VfxLates.Count);
            for (var i = 0; i < hands.Length; i++)
            {
                var t = Template(low, hands[i]);
                if (moving) Assert.Equal(Vfx.TemplateParametersComponent, (string?)Assert.Single(t["removeComponents"]!.AsArray()));
                var values = t["fields"]!;
                if (source == "game:Base_Orb")
                {
                    Assert.Equal("none", (string?)values[Effect]);
                    var (late, rules) = low.VfxLates[i];
                    var start = new uint[16];
                    start[1] = BitConverter.SingleToUInt32Bits(7f + i);
                    late.Fill(new VfxResolved(Guid.Parse(Orb), start, null));
                    Assert.Equal(start[1], (uint)rules["VfxParametersTemplateComponent.parameters.data[1]"]!);
                    values = rules;
                }
                if (own) CheckValues(t, values, 0, 1, 2);
                else
                {
                    Assert.Equal(Orb, (string?)values[Effect]);
                    CheckValues(t, values, 3, 2, 0);
                }
            }
        }
    }

    [Fact]
    public void Two_items_sharing_a_game_effect_keep_their_own_values_and_a_dark_hand_gets_none()
    {
        var mod = Mod();
        Lowered PairWith(string key, string tint) => Compiler.Lower(mod, key, new WeaponBlock
        {
            Name = key, Class = WeaponClass.Daggers,
            Visual = new VisualBlock { Vfx = VfxRef.Game("Base_Orb") with { Slot = VfxSlot.LeftHand, Tint = tint } }
        }).Low;
        var red = PairWith("red", "#ff0000");
        var blue = PairWith("blue", "#0000ff");
        var start = new uint[16];
        var orb = new VfxResolved(Guid.Parse(Orb), start, null);
        var (redLate, redRules) = Assert.Single(red.VfxLates);
        var (blueLate, blueRules) = Assert.Single(blue.VfxLates);
        redLate.Fill(orb);
        blueLate.Fill(orb);
        Assert.Equal(0u, start[3]);
        Assert.Equal(0xff0000ffu, (uint)redRules["VfxParametersOverwriteComponent.parameters.data[3]"]!);
        Assert.Equal(0xffff0000u, (uint)blueRules["VfxParametersOverwriteComponent.parameters.data[3]"]!);
        Assert.Null(Template(red, "held-test.red.held.pair.r")["addComponents"]);
        Assert.NotNull(Template(red, "held-test.red.held.pair.l")["addComponents"]);
    }

    [Fact]
    public void Seconds_fills_a_game_duration_and_zone_only_loops_and_bad_parameters_still_fail()
    {
        var timed = new VfxRef("0d098459-fe55-4e87-aba2-811afb941a8a") { Seconds = 4 };
        var fields = Template(Weapon(Mod(), WeaponClass.Sword, timed))["fields"]!;
        Assert.Equal(BitConverter.SingleToUInt32Bits(4), (uint)fields["VfxParametersTemplateComponent.parameters.data[1]"]!);
        var loop = Assert.Throws<BlockError>(() => Weapon(Mod(), WeaponClass.Sword, timed with { Loop = true }));
        Assert.Contains("visual.vfx.loop", loop.Message);
        Assert.Contains("only a zone's VFX loops", loop.Message);
        var bad = new VfxRef(Orb) { Parameters = new() { ["unknown"] = 3f } };
        var error = Assert.Throws<BlockError>(() => Weapon(Mod(), WeaponClass.Sword, bad));
        Assert.Contains("visual.vfx.parameters", error.Message);
        Assert.Contains("radius", error.Message);
        var late = Assert.Single(Weapon(Mod(), WeaponClass.Sword, bad with { Name = "game:Base_Orb" }).VfxLates);
        Assert.Throws<ArgumentException>(() => late.Late.Fill(new VfxResolved(Guid.Parse(Orb), null, null)));
        Assert.Null(late.Rules[Effect]);
    }

    [Theory]
    [InlineData("visual.vfx")]
    [InlineData("slot.visual.vfx")]
    public void Armor_keeps_its_look_and_warns_once_instead_of_making_a_held_model(string field)
    {
        var mod = Mod();
        var look = new VisualBlock { Model = Model, Tint = "#0088ff", Vfx = Glow };
        var armor = field == "visual.vfx"
            ? new ArmorBlock { Name = "Hat", Slot = ArmorSlot.Head, Visual = look }
            : new ArmorBlock { Name = "Hat", Slot = ArmorSlot.Head with { Visual = look with { Vfx = "missing" } } };
        var low = Compiler.Lower(mod, "hat", armor).Low;
        Assert.Null(low.Json["templates"]);
        Assert.Null(low.Json["items"]![0]!["refs"]!["equipment.visualEntity"]);
        Assert.Equal(Model, (string?)low.Json["itemParts"]!["model"]);
        Assert.NotNull(low.Json["items"]![0]!["fields"]!["itemColorCombinationSetup.color0"]);
        low.RunAfterCommitForTests();
        low.RunAfterCommitForTests();
        var warning = Assert.Single(mod.Warnings);
        Assert.Contains($"armor hat, {field}", warning);
        Assert.Contains("use look.vfx", warning);
    }
}

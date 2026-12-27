// SPDX-License-Identifier: MIT
// Host-only tests: compile the actual never-shipped producer against its real managed API dependencies.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Kiln;
using RegistryProofTest;
using Xunit;

public class ProducerTests
{
    // Coordinator ruling (2026-11-23): evidence only for the config kinds the build has, so the producer counts them; an
    // entry that holds the value but whose kind cannot be read counts as "unknown", never as absent. review3 S1: an entry
    // of the id table the lab's world does not hold (nothing reads it) is "notInWorld", never "no config".
    // dev.32 J1c: the kind is the config's own (its type's kind, kilnctl's CONFIG_KIND_TABLE), so a scaled config is counted as
    // its scaled kind; a kind kilnctl does not know is "unknown"
    [Theory]
    [InlineData("sint32", true, true, "sint32")]
    [InlineData("float", true, true, "float")]
    [InlineData("sint32", false, true, "sint32")]
    [InlineData("scaledSint32", true, true, "scaledSint32")]
    [InlineData("scaledTime", false, false, "scaledTime")]
    [InlineData(null, true, true, "unknown")]
    [InlineData(null, false, true, null)]
    [InlineData(null, false, false, "notInWorld")]
    [InlineData("sint32", false, false, "sint32")]
    [InlineData(null, true, false, "unknown")]
    public void Config_kinds_are_counted_and_unreadable_ones_are_unknown(string? kind, bool holds, bool inWorld, string? expected)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("ConfigKind", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(expected, (string?)method.Invoke(null, new object?[] { kind, holds, inWorld }));
    }

    // dev.32 J1c: a config's kind from its type as kiln.gamedata names it (GetJson's "type", with or without namespaces): the
    // scaled ones (a gem's damage, its debuff duration) are kinds of their own; an enum config (its value has a name) is "enum";
    // a type of no kind kilnctl knows gives none (counted unknown, never guessed from the value)
    [Theory]
    [InlineData("keen::impact::Sint32ImpactConfig", false, "sint32")]
    [InlineData("FloatImpactConfig", false, "float")]
    [InlineData("keen::impact::TimeImpactConfig", false, "time")]
    [InlineData("keen::impact::Uint32ImpactConfig", false, "uint32")]
    [InlineData("keen::impact::ScaledSint32ImpactConfig", false, "scaledSint32")]
    [InlineData("ScaledFloatImpactConfig", false, "scaledFloat")]
    [InlineData("keen::impact::ScaledTimeImpactConfig", false, "scaledTime")]
    [InlineData("keen::impact::ScaledUint32ImpactConfig", false, "scaledUint32")]
    [InlineData("keen::impact::PushBackForceConfig", true, "enum")]
    [InlineData("keen::impact::BuffImpactConfig", false, "buff")]  // debuff-perkhits (32.37): items.debuff
    [InlineData("BuffImpactConfig", false, "buff")]
    [InlineData("keen::impact::Float3ImpactConfig", false, null)]
    [InlineData(null, false, null)]
    public void A_config_kind_is_its_types(string? type, bool named, string? expected) =>
        Assert.Equal(expected, (string?)Call("KindOfConfigType", type, named));

    // dev.32 J1c (lab f0d824be: every item config counted "unknown"): kiln.gamedata gives a config named by its id as its value,
    // whose "type" is the value's (keen::sint32); the config's own type is "configType"
    [Theory]
    [InlineData("""{"path":"impactValues.0x5e34f09b","type":"keen::sint32","value":8,"config":true,"configType":"keen::impact::ScaledSint32ImpactConfig"}""", "keen::impact::ScaledSint32ImpactConfig")]
    [InlineData("""{"path":"impactValues.0xaf236ece","type":"keen::sint32","value":53}""", null)]
    [InlineData("""{"path":"impactValues.0x5e34f09b","absent":true}""", null)]
    public void A_configs_own_type_is_its_config_type(string json, string? expected) =>
        Assert.Equal(expected, (string?)Call("ConfigTypeIn", JsonNode.Parse(json)));

    // review of J1c: a gamedata entry's config kind is its configType's, as kiln.content's items take it (ConfigOf); a core
    // without configType (before 0.2.0-dev.32) gives none, so the entry counts unknown and its row stays unproven: never a guess
    // from the value's storage, which counts a scaled config as a plain one (P115: kilnctl would prove it by the plain kind)
    [Theory]
    [InlineData("""{"type":"keen::sint32","value":8,"config":true,"configType":"keen::impact::ScaledSint32ImpactConfig"}""", ContentValueType.Int, null, "scaledSint32")]
    [InlineData("""{"type":"keen::impact::PushBackForce","value":"Big","config":true,"configType":"keen::impact::PushBackForceConfig"}""", ContentValueType.Int, "Big", "enum")]
    [InlineData("""{"type":"keen::Time","value":0.9,"config":true,"configType":"keen::impact::TimeImpactConfig"}""", ContentValueType.Time, null, "time")]
    [InlineData("""{"type":"keen::sint32","value":8,"config":true}""", ContentValueType.Int, null, null)]
    [InlineData("""{"type":"keen::Time","value":6,"config":true}""", ContentValueType.Time, null, null)]
    [InlineData("""{"type":"keen::impact::PushBackForce","value":"Big","config":true}""", ContentValueType.Int, "Big", null)]
    public void A_gamedata_configs_kind_is_its_config_type_never_its_values_storage(string json, ContentValueType type, string? name, string? expected) =>
        Assert.Equal(expected, (string?)Call("GameDataKindOf", JsonNode.Parse(json), new ContentValue(type, 8, 0.9, Guid.Empty, name)));

    // dev.32 J1c: every kind is sampled: a whole-number kind as a whole round trip and its fractional refusal, the others as one
    // round trip; a mode's kind is the mode without "-refusal"
    [Fact]
    public void Every_config_kind_has_its_sampling_modes()
    {
        var modes = (string[])Call("ConfigModes")!;
        foreach (var m in new[] { "sint32", "sint32-refusal", "float", "time", "enum", "uint32", "uint32-refusal", "scaledSint32",
                                  "scaledSint32-refusal", "scaledFloat", "scaledTime", "scaledUint32", "scaledUint32-refusal" })
            Assert.Contains(m, modes);
        Assert.Contains("buff", modes);  // debuff-perkhits (32.37): one round trip of a buff reference
        Assert.DoesNotContain("buff-refusal", modes);
        Assert.Null(Call("ConfigModeProbe", "buff", JsonValue.Create("game:buff_5f425faf")));  // the row's reference probe instead
        Assert.False((bool)Call("IsWholeKind", "buff")!);
        Assert.DoesNotContain("float-refusal", modes);
        Assert.DoesNotContain("scaledTime-refusal", modes);
        Assert.Equal("scaledSint32", (string?)Call("KindOfMode", "scaledSint32-refusal"));
        Assert.Equal("scaledTime", (string?)Call("KindOfMode", "scaledTime"));
        Assert.True((bool)Call("IsWholeKind", "scaledUint32")!);
        Assert.False((bool)Call("IsWholeKind", "scaledFloat")!);
    }

    // TM2's config-kind design (J1c's table plus R3c's rule, owner 11-27): the unsigned kinds (uint32, scaledUint32) also sample a
    // negative probe, -1 whatever the value, which the binder must refuse for the game's storage (never wrap); a whole kind's
    // refusal probe is half a step up from the value (a value of 0, as the ScaledUint32 skill amount, has no fractional 1.25 x)
    [Fact]
    public void The_unsigned_kinds_sample_a_negative_probe_too()
    {
        var modes = (string[])Call("ConfigModes")!;
        Assert.Contains("uint32-negative", modes);
        Assert.Contains("scaledUint32-negative", modes);
        Assert.DoesNotContain("sint32-negative", modes);
        Assert.DoesNotContain("scaledSint32-negative", modes);
        Assert.Equal("scaledUint32", (string?)Call("KindOfMode", "scaledUint32-negative"));
        Assert.Equal("uint32", (string?)Call("KindOfMode", "uint32-negative"));
        Assert.True((bool)Call("IsRefusalMode", "scaledUint32-negative")!);
        Assert.True((bool)Call("IsRefusalMode", "sint32-refusal")!);
        Assert.False((bool)Call("IsRefusalMode", "uint32")!);
    }

    [Theory]
    [InlineData("uint32", 0.0, 1.0)]
    [InlineData("scaledUint32", 0.0, 1.0)]
    [InlineData("uint32-refusal", 0.0, 0.5)]
    [InlineData("scaledUint32-refusal", 3.0, 3.5)]
    [InlineData("sint32-refusal", 3.0, 3.5)]
    [InlineData("uint32-negative", 0.0, -1.0)]
    [InlineData("scaledUint32-negative", 7.0, -1.0)]
    [InlineData("sint32", 5.0, 6.0)]
    public void Config_modes_probe_a_whole_step_a_fraction_and_a_negative(string mode, double read, double expected) =>
        Assert.Equal(expected, ((JsonNode)Call("ConfigModeProbe", mode, JsonValue.Create(read))!).GetValue<double>());

    // a negative probe is refused for the game's storage (kiln.registry.live's encode: never wrapped), or by the field's schema
    // range before it (nothing negative reaches the binder); each told apart in Kiln words
    [Theory]
    [InlineData("commit outcome=2: skills[game:skill_x].amount: -1 does not fit the game's storage of this field (32-bit: 0..4294967295)", "not_fit")]
    [InlineData("commit outcome=2: items.gem.damage: -1 is outside the field's range", "not_in_range")]
    [InlineData("commit outcome=2: not_exact: skills.amount of game:skill_x is a whole number on this build; 0.5 was not written", "")]
    [InlineData("", "")]
    public void A_negative_refusal_is_told_apart(string why, string code) => Assert.Equal(code, (string?)Call("NegativeRefusalCode", why));

    // TM2 (R3c's skills.amountPerLevel on J1c's ids): a config named by its id, or a member of it ("0x0a0c87e7.scaleFactor");
    // the raw read is the config's value, or that member; the member's kind is its own storage
    [Theory]
    [InlineData("0x0a0c87e7", "0x0a0c87e7")]
    [InlineData("0x0a0c87e7.scaleFactor", "0x0a0c87e7.scaleFactor")]
    [InlineData("0xzz", null)]
    [InlineData("0x0a0c87e7.", null)]
    [InlineData("0x0A0C87E7", null)]
    public void Config_ids_are_hex_ids_with_an_optional_member(string config, string? expected) =>
        Assert.Equal(expected, (string?)Call("ConfigId", config));

    [Theory]
    [InlineData("0x0a0c87e7", "configValues.0x0a0c87e7.value")]
    [InlineData("0x0a0c87e7.scaleFactor", "configValues.0x0a0c87e7.scaleFactor")]
    [InlineData("ManaCost", "configValues.0xaf236ece.value")]
    public void A_named_configs_raw_path_is_its_value_or_its_member(string config, string expected) =>
        Assert.Equal(expected, (string?)Call("ConfigMemberPath", "configValues", config));

    [Theory]
    [InlineData("keen::float32", "float")]
    [InlineData("float32", "float")]
    [InlineData("keen::sint32", "sint32")]
    [InlineData("keen::uint32", "uint32")]
    [InlineData("keen::uint16", null)]
    [InlineData(null, null)]
    public void A_config_member_is_the_kind_of_its_own_storage(string? valueType, string? kind) =>
        Assert.Equal(kind, (string?)Call("MemberKindOf", valueType));

    // review2 S6: refusals that show a mapping disagreeing with the build are an error sample (changed); guard, range and
    // entry-specific refusals are missing evidence.
    [Theory]
    [InlineData("not a field of the schema", true)]
    [InlineData("the game member impactValues is missing on this game build", true)]
    [InlineData("the member raw:x is not a writable member on this game build", true)]
    [InlineData("\"epic\" is not a value of rarity on this game build", true)]
    [InlineData("Unproven: items.comfort is not proven for game build 1 (x); this edit was not applied", false)]
    [InlineData("Unmapped: items.power is not mapped for game build 1 yet (a Kiln update is needed: not a field of the schema)", false)]
    [InlineData("not_exact: items.manaCost of game:x is a whole number on this build; 2.5 was not written", false)]
    [InlineData("the result 70000 over the value below is outside the field's range", false)]
    [InlineData("the config value is not readable", false)]
    [InlineData("", false)]
    public void Structural_refusals_are_disagreements(string reason, bool expected)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("IsDisagreement", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(expected, (bool)method.Invoke(null, new object[] { reason })!);
    }

    // review3 N1/N2: the producer's unsampled reasons become the record's, shown inside kiln.content's parentheses: no
    // nested parentheses, and an all-empty field says so (not "no lab round trip").
    [Theory]
    [InlineData("NoDropTables")]
    [InlineData("NoValue")]
    public void Unsampled_reasons_read_inside_parentheses(string name)
    {
        var text = (string)typeof(RegistryProofTestMod).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Assert.DoesNotContain("(", text);
        Assert.DoesNotContain("no lab round trip", text);
    }

    // review2 N5: an impact config is compared raw; a raw read that fails stays null, never the resource digest
    [Fact]
    public void Impact_configs_are_compared_raw()
    {
        var field = typeof(RegistryProofTestMod).GetField("Compared", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Contains("impactConfig", (HashSet<string>)field.GetValue(null)!);
    }

    // review2 N4: an impactConfig row naming a config Kiln has no id for gets no probe, never StaminaCost's id.
    [Theory]
    [InlineData("ManaCost", "0xaf236ece")]
    [InlineData("StaminaCost", "0x727d7f78")]
    [InlineData("HealthCost", null)]
    [InlineData(null, null)]
    // dev.32 J1c: a row that names its config by id (a gem's 0x5e34f09b) is sampled by that id; an alias or another spelling never
    [InlineData("0x5e34f09b", "0x5e34f09b")]
    [InlineData("0x5E34F09B", null)]
    [InlineData("Scaled_Damage_Cut", null)]
    [InlineData("shown", null)]
    public void Config_ids_refuse_unknown_names(string? config, string? expected)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("ConfigId", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(expected, (string?)method.Invoke(null, new object?[] { config }));
    }

    // dev.32 perks.value: an impactConfig row's config "shown" is the perk's one whole-number or fractional config, whatever
    // its id; none or more than one gives no path (no sample, never a guess).
    [Theory]
    [InlineData("""{"0x0a0c87e7":{"$config":"Sint32ImpactConfig","value":6},"BuffType":{"$config":"BuffImpactConfig","value":"x"}}""", "0x0a0c87e7")]
    [InlineData("""{"Damage":{"$config":"keen::impact::FloatImpactConfig","value":0.1}}""", "Damage")]
    [InlineData("""{"a":{"$config":"FloatImpactConfig","value":0.1},"b":{"$config":"Sint32ImpactConfig","value":2}}""", null)]
    [InlineData("""{"SkillId":{"$config":"SkillIdConfig","value":3}}""", null)]
    [InlineData("""[]""", null)]
    // as GameDataEntry.GetJson gives a path: the member wrapped (lab, f0d824be: every perk read "config kind unreadable" without this)
    [InlineData("""{"path":"impactValues","type":"keen::impact::Configurations","address":1,"value":{"0x0a0c87e7":{"$config":"Sint32ImpactConfig","value":6}}}""", "0x0a0c87e7")]
    public void A_perks_value_is_its_one_numeric_config(string configs, string? expected) =>
        Assert.Equal(expected, (string?)Call("ShownConfig", JsonNode.Parse(configs)));

    // dev.32 perks.value: the kind and raw value come from the config itself ($config, value), never through its name (a name
    // several config ids share can resolve to another config of the entry: lab f0d824be, two perks of "unknown" kind)
    [Theory]
    [InlineData("""{"path":"impactValues","value":{"Amount":{"$config":"Sint32ImpactConfig","value":140},"Amount2":{"$config":"AttributeReferenceConfig","value":"x"}}}""", "Int", "140")]
    [InlineData("""{"path":"impactValues","value":{"Chance":{"$config":"keen::impact::FloatImpactConfig","value":-0.1}}}""", "Float", "-0.1")]
    public void A_perks_value_kind_and_raw_come_from_the_config(string configs, string type, string raw)
    {
        dynamic? r = Call("ShownEntry", JsonNode.Parse(configs));
        Assert.NotNull(r);
        Assert.Equal(type, r!.Item2.ToString());
        Assert.Equal(raw, ((JsonNode)r.Item3).ToJsonString());
    }

    // dev.32: the resource each registry's entry is read from for its byte digest (an arsenal shares the arsenal registry's)
    [Theory]
    [InlineData("creatures", "keen::ecs::TemplateResource", false)]
    [InlineData("perks", "keen::Perk", false)]
    [InlineData("arsenals", "keen::enemy::EnemyArsenalRegistryResource", true)]
    [InlineData("items", "keen::ItemInfo", false)]
    [InlineData("loot", "keen::LootableItemsResource", true)]
    public void Each_registry_names_its_resource(string registry, string type, bool shared)
    {
        var r = Call("ResourceTypeOf", registry)!;
        Assert.Equal((type, shared), ((string, bool))r);
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(2.5)]
    [InlineData(0.0)]
    public void Float_config_probe_is_fractional_and_changes_the_value(double before)
    {
        var probe = typeof(RegistryProofTestMod).GetMethod("Probe", BindingFlags.Static | BindingFlags.NonPublic)!;
        var value = (JsonNode)probe.Invoke(null, new object[] { JsonValue.Create(before)!,
            new JsonObject { ["conv"] = "impactConfig" }, Array.Empty<string>() })!;
        var number = value.GetValue<double>();
        Assert.NotEqual(Math.Floor(number), number);
        Assert.NotEqual(before, number);
    }

    // Reflection exposes a struct with one scalar (GemSlotOverride {isSet}) at the struct's own path, so the raw read of
    // items.socket's "gemSlotOverride.isSet" falls back to "gemSlotOverride" (only for a Boolean, see Raw).
    [Theory]
    [InlineData("gemSlotOverride.isSet", "gemSlotOverride.isSet|gemSlotOverride")]
    [InlineData("armorSetup.isSet", "armorSetup.isSet|armorSetup")]
    [InlineData("impactValues", "impactValues")]
    [InlineData("isSet", "isSet")]
    public void Raw_paths_include_the_flattened_one_flag_struct(string path, string expected)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("RawPaths", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(expected, string.Join("|", (IEnumerable<string>)method.Invoke(null, new object[] { path })!));
    }

    [Theory]
    [InlineData(2, "not_exact: value cannot be represented", true)]
    [InlineData(0, "not_exact: value cannot be represented", false)]
    [InlineData(2, "not_exact:value cannot be represented", false)]
    [InlineData(2, "unproven: no mapping", false)]
    [InlineData(2, "value cannot be represented exactly", false)]
    public void Exact_refusal_needs_both_the_outcome_and_the_stable_token(int outcome, string reason, bool expected)
    {
        var type = typeof(RegistryProofTestMod);
        var reply = type.GetNestedType("Reply", BindingFlags.NonPublic)!;
        var method = type.GetMethod("IsExactRefusal", BindingFlags.NonPublic | BindingFlags.Static)!;
        var memory = Marshal.AllocHGlobal(232);
        try
        {
            Marshal.Copy(new byte[232], 0, memory, 232);
            Marshal.WriteInt32(memory, 4, outcome);
            var bytes = Encoding.UTF8.GetBytes(reason);
            Marshal.Copy(bytes, 0, memory + 40, bytes.Length);
            Assert.Equal(expected, (bool)method.Invoke(null, new[] { Marshal.PtrToStructure(memory, reply) })!);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    // TM3 (dev.32 round 3, G7's creatures rows): a "flag" row (one named bit of a bitmask, creatures.tameable) probes as a bool
    // does, the other way; the regproof found no probe for it ("no probe x92") and left the row unproven
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_flag_row_probes_the_other_way(bool read, bool expected)
    {
        var probe = (JsonNode?)Call("Probe", JsonValue.Create(read), new JsonObject { ["conv"] = "flag" }, Array.Empty<string>());
        Assert.NotNull(probe);
        Assert.Equal(expected, probe!.GetValue<bool>());
    }

    // TM3: creatures.favoriteBait (a ref row) takes another bait template, a game:foodbait_* id of the templates table (the
    // live binder refuses any other template, "is not a bait"); the regproof had no ids for it ("no probe x39")
    [Fact]
    public void A_favorite_bait_probe_is_another_bait_template()
    {
        var templates = new JsonObject();
        for (var i = 0; i < 80; i++) templates[$"g{i}"] = $"game:scatter_loot_{i}";
        templates["b1"] = "game:foodbait_t2_dog";
        templates["b2"] = "game:foodbait_t2_cat";
        var tables = new JsonObject { ["templates"] = templates };  // one parent: a JsonNode joins one tree only
        var ids = (IReadOnlyList<string>)Call("RefIds", tables, "favoriteBait")!;
        Assert.Equal(new[] { "game:foodbait_t2_dog", "game:foodbait_t2_cat" }, ids);
        var probe = (JsonNode?)Call("Probe", JsonValue.Create("game:foodbait_t2_dog"), new JsonObject { ["conv"] = "ref" }, ids);
        Assert.Equal("game:foodbait_t2_cat", probe!.GetValue<string>());
        Assert.Empty((IReadOnlyList<string>)Call("RefIds", tables, "visualTemplate")!);
    }

    // review (debuff-perkhits): items.debuff is probed with a game buff named by its 32-bit id (game:buff_<id>), the only Kiln id
    // kilnctl's buffRef compare can judge; a gamedata clone's or a mod's buff, which has a name of its own, is never the probe
    [Fact]
    public void A_debuff_probe_is_a_game_buff_by_its_id()
    {
        var buffs = new JsonObject { ["a"] = "game:my_clone", ["b"] = "game:buff_5f425faf", ["c"] = "more-spells:scorch", ["d"] = "game:buff_25e2886a" };
        var tables = new JsonObject { ["buffs"] = buffs };
        Assert.Equal(new[] { "game:buff_5f425faf", "game:buff_25e2886a" }, (IReadOnlyList<string>)Call("RefIds", tables, "debuff")!);
    }

    private static object? Call(string name, params object?[] args) =>
        typeof(RegistryProofTestMod).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);

    // Ability event leaves live inside the parent list; their raw paths start at the selected event, not the sequence resource.
    [Fact]
    public void Gamedata_event_places_keep_indices_and_resolve_relative_raw_paths()
    {
        var rows = JsonNode.Parse("""{"costs":{"paths":["subSequences[0].events[keen::actor::PayUsageCost#*]"]}}""")!.AsObject();
        var read = JsonNode.Parse("""[{"mana":100},{"mana":null},{"mana":0}]""");
        var places = ((string Place, int? Element, List<string> Paths, JsonNode? Read)[])Call(
            "GameDataPlaces", "abilities", "costs[].mana", rows, new List<string> { "impactValues" }, read)!;
        Assert.Equal("costs", (string?)Call("GameDataRoot", "costs[].mana"));
        Assert.Equal(new[] { "costs[0].mana", "costs[1].mana", "costs[2].mana" }, places.Select(p => p.Place));
        Assert.Equal(new int?[] { 0, 1, 2 }, places.Select(p => p.Element));
        Assert.Equal("events[keen::actor::PayUsageCost#0].impactValues", places[0].Paths.Single());
        Assert.Equal("events[keen::actor::PayUsageCost#2].impactValues", places[2].Paths.Single());
        Assert.Equal(100, places[0].Read!.GetValue<int>());
        Assert.Null(places[1].Read);
        Assert.Equal(0, places[2].Read!.GetValue<int>());
        Assert.Null(Call("GameDataPlaces", "abilities", "costs[].mana", rows, new List<string> { "impactValues" }, null));
    }

    [Fact]
    public void Gamedata_event_places_read_flat_or_nested_leaves_and_leave_scalar_rows_alone()
    {
        var rows = JsonNode.Parse("""{"impulses":{"paths":["subSequences[0].events[keen::actor::ImpulseEvent#*]"]}}""")!.AsObject();
        var read = JsonNode.Parse("""[{"upright.y":1},{"upright":{"y":2}}]""");
        var places = ((string Place, int? Element, List<string> Paths, JsonNode? Read)[])Call(
            "GameDataPlaces", "abilities", "impulses[].upright.y", rows, new List<string> { "impulse.upright.y" }, read)!;
        Assert.Equal(new[] { 1, 2 }, places.Select(p => p.Read!.GetValue<int>()));
        Assert.Equal("events[keen::actor::ImpulseEvent#1].impulse.upright.y", places[1].Paths.Single());
        var scalar = ((string Place, int? Element, List<string> Paths, JsonNode? Read)[])Call(
            "GameDataPlaces", "abilities", "length", rows, new List<string> { "subSequences[0].length" }, JsonNode.Parse("2"))!;
        Assert.Equal("length", scalar.Single().Place);
        Assert.Null(scalar[0].Element);
        Assert.Equal("length", scalar[0].Paths.Single());
    }

    [Fact]
    public void Gamedata_config_kinds_count_each_present_element_including_zero_and_unknown()
    {
        var seen = new List<int>();
        Func<int, string?> kind = i => { seen.Add(i); return i == 0 ? "sint32" : i == 2 ? "time" : null; };
        var read = JsonNode.Parse("""[{"duration":5},{"duration":null},{"duration":0},{"duration":3},{"duration":4}]""");
        var counts = (Dictionary<string, int>)Call("GameDataKindCounts", read, "buffs[].duration", true, kind)!;
        Assert.Equal(1, counts["sint32"]);
        Assert.Equal(1, counts["time"]);
        Assert.Equal(2, counts["unknown"]);
        Assert.Equal(4, counts.Values.Sum());
        Assert.Equal(new[] { 0, 2, 3, 4 }, seen);
        Assert.Empty((Dictionary<string, int>)Call("GameDataKindCounts", JsonNode.Parse("[]"), "buffs[].duration", true, kind)!);
        Assert.Empty((Dictionary<string, int>)Call("GameDataKindCounts", JsonNode.Parse("""[{"duration":null}]"""), "buffs[].duration", true, kind)!);
    }

    [Fact]
    public void Gamedata_config_counts_fail_closed_and_not_in_world_counts_parent_entries()
    {
        Func<int, string?> none = _ => throw new Exception("No raw kind may be guessed outside the world");
        var outside = (Dictionary<string, int>)Call("GameDataKindCounts", null, "buffs[].duration", false, none)!;
        Assert.Equal(1, outside["notInWorld"]);
        var unreadable = (Dictionary<string, int>)Call("GameDataKindCounts", null, "buffs[].duration", true, none)!;
        Assert.Equal(1, unreadable["unknown"]);
        var cached = (Dictionary<string, int>)Call("GameDataKindCounts", JsonNode.Parse("""[{"duration":2},{"duration":3}]"""), "buffs[].duration", false, none)!;
        Assert.Equal(2, cached["unknown"]);
        Func<int, string?> sint32 = _ => "sint32";
        Assert.Equal(1, ((Dictionary<string, int>)Call("GameDataKindCounts", JsonNode.Parse("4"), "magnitude", true, sint32)!)["sint32"]);
    }

    [Theory]
    [InlineData("releases[].time", "time", 0, "[{\"time\":0.65}]", 0.4875)]
    [InlineData("releases[].time", "time", 1, "[{\"time\":0.6},{\"time\":0.65}]", 0.6375)]
    [InlineData("releases[].time", "time", 1, "[{\"time\":0.65},{\"time\":0.65}]", null)]
    [InlineData("releases[].time", "time", 0, "[{\"time\":0}]", null)]
    [InlineData("hits[].duration", "time", 0, "[{\"duration\":2}]", 1.5)]
    public void Gamedata_time_probes_go_earlier_without_passing_the_previous_event(string field, string conv, int index, string json, double? expected)
    {
        var elements = JsonNode.Parse(json)!.AsArray();
        var leaf = field.Split("[].")[1];
        var probe = (JsonNode?)Call("GameDataProbe", field, new JsonObject { ["conv"] = conv }, elements[index]![leaf], null, "", elements, index);
        Assert.Equal(expected, probe?.GetValue<double>());
    }

    // attr-gear R4 (abilities 0.1.4): a release's chance stays in 0..1 (halved, 0.5 from 0); its counts take one more, consume
    // the other bool, as the generic probes do
    [Theory]
    [InlineData("releases[].chance", "float", "1", "0.5")]
    [InlineData("releases[].chance", "float", "0", "0.5")]
    [InlineData("releases[].chance", "float", "0.2", "0.1")]
    [InlineData("releases[].count.max", "int", "2", "3")]
    [InlineData("releases[].count.min", "int", "0", "1")]
    public void Release_member_probes_stay_in_their_ranges(string field, string conv, string read, string expected)
    {
        var probe = (JsonNode?)Call("GameDataProbe", field, new JsonObject { ["conv"] = conv }, JsonNode.Parse(read), null, "", null, 0);
        Assert.Equal(expected, probe!.ToJsonString());
        var consume = (JsonNode?)Call("GameDataProbe", "releases[].consume", new JsonObject { ["conv"] = "bool" }, JsonNode.Parse("true"), null, "", null, 0);
        Assert.False(consume!.GetValue<bool>());
    }

    // attr-gear R4: a release's skill references probe another skills id, from none too (most releases need no skill, and no
    // release on 27235125 names a forbidden one); the edit is the leaf's own place
    [Fact]
    public void A_release_skill_probe_names_a_node_also_over_none()
    {
        var skills = new JsonObject { ["#1"] = "game:skill_bd804792", ["#2"] = "game:skill_b66eb956" };
        var tables = new JsonObject { ["skills"] = skills };
        var ids = (IReadOnlyList<string>)Call("RefIds", tables, "skill")!;
        Assert.Equal(new[] { "game:skill_bd804792", "game:skill_b66eb956" }, ids);
        Assert.Equal(ids, (IReadOnlyList<string>)Call("RefIds", tables, "forbiddenSkill")!);
        Assert.Equal("game:skill_bd804792", ((JsonNode?)Call("GameDataRefProbe", null, ids))!.GetValue<string>());
        Assert.Equal("game:skill_b66eb956", ((JsonNode?)Call("GameDataRefProbe", JsonValue.Create("game:skill_bd804792"), ids))!.GetValue<string>());
        Assert.Null(Call("GameDataRefProbe", JsonValue.Create("game:skill_bd804792"), new[] { "game:skill_bd804792" }));
        var edits = (JsonArray)Call("GameDataProbeEdits", "abilities", "game:cast", "releases[3].skill", null, JsonValue.Create("game:skill_bd804792"))!;
        Assert.Equal("releases[3].skill", (string?)Assert.Single(edits)!["field"]);
    }

    [Fact]
    public void Gamedata_parent_list_probe_changes_one_time_without_replacing_absent_configs()
    {
        var read = JsonNode.Parse("""[{"time":0,"mana":null},{"time":0.65,"mana":100}]""")!.AsArray();
        var probe = (JsonArray)Call("GameDataProbe", "costs", new JsonObject { ["conv"] = "list" }, read, null, "", null, null)!;
        Assert.Equal(read.Count, probe.Count);
        Assert.Equal(0.4875, probe[1]!["time"]!.GetValue<double>());
        Assert.Equal(0.65, read[1]!["time"]!.GetValue<double>());
        Assert.True(JsonNode.DeepEquals(read[0], probe[0]));
        Assert.Equal(100, probe[1]!["mana"]!.GetValue<int>());
        var edits = (JsonArray)Call("GameDataProbeEdits", "abilities", "game:cast", "costs", read, probe)!;
        var edit = Assert.Single(edits)!.AsObject();
        Assert.Equal("costs[1].time", (string?)edit["field"]);
        Assert.Equal(0.4875, edit["op"]!.GetValue<double>());
        Assert.Equal("game:cast", (string?)edit["select"]);
    }

    [Fact]
    public void Gamedata_scalar_element_probe_preserves_modes_and_the_concrete_edit_place()
    {
        var row = new JsonObject { ["conv"] = "impactConfig" };
        var probe = (JsonNode)Call("GameDataProbe", "costs[].mana", row, JsonNode.Parse("100"), null, "sint32", null, 0)!;
        Assert.Equal(101.0, probe.GetValue<double>());
        var refusal = (JsonNode)Call("GameDataProbe", "costs[].mana", row, JsonNode.Parse("100"), null, "sint32-refusal", null, 0)!;
        Assert.Equal(100.5, refusal.GetValue<double>());
        var edits = (JsonArray)Call("GameDataProbeEdits", "abilities", "game:cast", "costs[0].mana", JsonNode.Parse("100"), probe)!;
        Assert.Equal("costs[0].mana", (string?)edits[0]!["field"]);
    }

    // A drop entry's leaves are flat keys with dots ({"count.min": 1}, kiln.registry.live's struct), nested ones are read too.
    [Fact]
    public void Element_leaves_read_and_write_flat_dotted_keys()
    {
        var el = JsonNode.Parse("""{"chance":0.5,"count.max":3,"count.min":1,"item":"game:x","weight":1}""")!.AsObject();
        Assert.Equal(1, ((JsonNode)Call("Leaf", el, "count.min")!).GetValue<int>());
        Call("SetLeaf", el, "count.min", JsonValue.Create(2));
        Assert.Equal(2, el["count.min"]!.GetValue<int>());
        Assert.Null(el["count"]);
        var nested = JsonNode.Parse("""{"count":{"min":4}}""")!.AsObject();
        Assert.Equal(4, ((JsonNode)Call("Leaf", nested, "count.min")!).GetValue<int>());
    }

    // A bitmask's raw value is a list of the game's names (regmap/README.md), also with one flag or none set: kiln.content's
    // name text is "Common,Rare", "Epic" or "".
    [Theory]
    [InlineData("Common,Rare", """["Common","Rare"]""")]
    [InlineData("Epic", """["Epic"]""")]
    [InlineData("", "[]")]
    public void Flags_raw_values_are_lists(string names, string expected) =>
        Assert.Equal(expected, ((JsonNode)Call("FlagNames", names)!).ToJsonString());

    // A drop entry probe changes a leaf within its range: chance 1.0 + 1 would leave 0..1, a count's + 1 never does.
    [Fact]
    public void Drop_entry_probe_stays_in_range()
    {
        var list = JsonNode.Parse("""[{"chance":1.0,"count.max":3,"count.min":1,"item":"game:x","weight":1}]""")!;
        var probe = (JsonArray)Call("Probe", list, new JsonObject { ["conv"] = "inventoryWalk" }, Array.Empty<string>())!;
        var el = probe[0]!.AsObject();
        Assert.Equal(4, el["count.max"]!.GetValue<long>());
        Assert.Equal(1.0, el["chance"]!.GetValue<double>());
    }

    [Fact]
    public void Drop_list_probe_writes_only_the_first_stacks_maximum_and_preserves_the_expected_list()
    {
        var list = JsonNode.Parse("""[{"chance":1,"count.min":1,"count.max":3,"item":"game:a"},{"item":"game:b","count.max":5}]""")!;
        var probe = (JsonArray)Call("Probe", list, new JsonObject { ["conv"] = "inventoryWalk" }, Array.Empty<string>())!;
        var edits = (JsonArray)Call("SampleEdits", "drops", "game:table", "entries", list, probe)!;
        var edit = Assert.Single(edits)!;
        Assert.Equal("drops", (string?)edit["registry"]);
        Assert.Equal("game:table", (string?)edit["select"]);
        Assert.Equal("entries[0].count.max", (string?)edit["field"]);
        Assert.Equal(4, edit["op"]!.GetValue<long>());
        Assert.Equal(3, list[0]!["count.max"]!.GetValue<int>());
        Assert.Equal(4, probe[0]!["count.max"]!.GetValue<long>());
        Assert.True(JsonNode.DeepEquals(list[1], probe[1]));
    }

    [Theory]
    [InlineData("count.min", "2")]
    [InlineData("count.max", "4")]
    [InlineData("weight", "1.25")]
    [InlineData("chance", "0.75")] // lower retry after a range refusal
    public void Drop_leaf_probe_edits_the_indexed_field(string leaf, string number)
    {
        var list = JsonNode.Parse("""[{"chance":1,"count.min":1,"count.max":3,"weight":1,"item":"game:a"}]""")!;
        var edits = (JsonArray)Call("SampleEdits", "drops", "game:table", $"entries[].{leaf}", list, JsonNode.Parse(number))!;
        var edit = Assert.Single(edits)!;
        Assert.Equal($"entries[0].{leaf}", (string?)edit["field"]);
        Assert.Equal(number, edit["op"]!.ToJsonString());
    }

    [Fact]
    public void Recipe_probe_still_submits_the_changed_list()
    {
        var list = JsonNode.Parse("""[{"count":2,"item":"game:a"}]""")!;
        var edits = (JsonArray)Call("SampleEdits", "recipes", "game:recipe", "outputs[].count", list, JsonNode.Parse("3"))!;
        var edit = Assert.Single(edits)!;
        Assert.Equal("outputs", (string?)edit["field"]);
        Assert.Equal(3, edit["op"]![0]!["count"]!.GetValue<int>());
        Assert.Equal(2, list[0]!["count"]!.GetValue<int>());
    }

    // After a range refusal of a float probe (1.25 x), the producer tries 0.75 x on the same entry; whole-number and other
    // kinds have no second probe.
    [Theory]
    [InlineData("float", 1.0, 0.75)]
    [InlineData("float", 0.25, 0.1875)]
    [InlineData("int", 3.0, null)]
    public void A_float_probe_refused_for_its_range_is_tried_lower(string conv, double before, double? expected)
    {
        var lower = (JsonNode?)Call("LowerProbe", JsonValue.Create(before), new JsonObject { ["conv"] = conv });
        Assert.Equal(expected, lower?.GetValue<double>());
    }

    // review registry-proof: an optional enum's probe from "none" turns the switch on with a rarity whose game enum differs
    // from the enum below it (the raw [switch, enum]), so the round trip writes both members: "common" over an entry whose
    // enum below is already Common wrote the switch alone (the 31.x lab sample). From a rarity it probes "none".
    [Theory]
    [InlineData("\"none\"", "[false,\"Common\"]", "\"uncommon\"")]
    [InlineData("\"none\"", "[false,\"Rare\"]", "\"common\"")]
    [InlineData("\"none\"", "[false,\"common\"]", "\"uncommon\"")]
    [InlineData("\"none\"", null, "\"common\"")]
    [InlineData("\"epic\"", "[true,\"Epic\"]", "\"none\"")]
    public void An_optional_enum_probe_changes_the_enum_below_too(string read, string? raw, string expected)
    {
        var row = JsonNode.Parse("""{"conv":"optionalEnum","values":{"none":"","common":"Common","uncommon":"Uncommon","rare":"Rare","epic":"Epic","legendary":"Legendary"}}""")!.AsObject();
        var probe = (JsonNode?)Call("ProbeOf", JsonNode.Parse(read), raw is null ? null : JsonNode.Parse(raw)!.AsArray(), row, Array.Empty<string>());
        Assert.Equal(expected, probe?.ToJsonString());
    }

    // Every other conversion probes as Probe does: ProbeOf only adds what the raw value tells.
    [Fact]
    public void Other_probes_are_unchanged()
    {
        var row = new JsonObject { ["conv"] = "int" };
        Assert.Equal("4", ((JsonNode)Call("ProbeOf", JsonNode.Parse("3"), JsonNode.Parse("[3]")!.AsArray(), row, Array.Empty<string>())!).ToJsonString());
    }

    // registry-followups 4: the compat rehearsal's producer gave items.levels.min no sample on either build. Its probe (+1 on
    // a whole number) raises an item's lowest level, which narrows the level range, and the registry's save check (31.x,
    // registry/saves.h levelRange) refuses that ("saves: ... this edit was not applied"): every entry, 20 tries, no sample.
    // A probe a save check refuses is tried the other way on the same entry (one lower, staying at 1 or more); any other
    // refusal, a number that cannot go lower, or a fraction gets no second probe.
    [Theory]
    [InlineData("int", 20.0, "registry-proof-test: the live transaction was not committed: items[game:x].levels.min: saves: items[game:x].levels.min narrows the level range (levels.min 20 -> 21): a world load clamps saved copies outside it and the save keeps the clamped level; this edit was not applied", 19L)]
    [InlineData("int", 2.0, "items[game:x].levels.min: saves: narrows the level range (levels.min 2 -> 3); this edit was not applied", 1L)]
    // the lab's reason as the producer gets it: kiln.registry.live's reply cuts its reason to 192 bytes (the 31.x lab run)
    [InlineData("int", 40.0, "commit outcome=2: the live transaction was not committed: items[game:armor_t6_mage_healer_helmet].levels.min: saves: items[game:armor_t6_mage_healer_helmet].levels.min narrows the level range (levels.min 40 -> ", 39L)]
    [InlineData("int", 1.0, "items[game:x].levels.min: saves: narrows the level range (levels.min 1 -> 2); this edit was not applied", null)]
    [InlineData("int", 0.0, "items[game:x].levels.min: saves: narrows the level range (levels.min 0 -> 1); this edit was not applied", null)]
    [InlineData("int", 20.0, "Unproven: items.levels.min is not proven for this game build (x); this edit was not applied", null)]
    [InlineData("int", 20.0, "items[game:x].levels.min: the result 106 is outside the field's range", null)]
    [InlineData("float", 2.5, "items[game:x].block: saves: something; this edit was not applied", null)]
    public void A_probe_a_save_check_refuses_is_tried_the_other_way(string conv, double read, string refusal, long? expected)
    {
        var probe = (JsonNode?)Call("SaveCheckProbe", JsonValue.Create(read), new JsonObject { ["conv"] = conv }, refusal);
        Assert.Equal(expected, probe?.GetValue<long>());
        Assert.Equal(expected != null || refusal.Contains("saves: "), (bool)Call("IsSaveCheck", refusal)!);
    }

    // The roll's scaled stack (0x16db30): n x the world's loot amount, at least 1, at most maxScaled.
    [Theory]
    [InlineData(3, 2.0, 1000, 6)]
    [InlineData(3, 2.0, 4, 4)]
    [InlineData(3, 1.0, 1000, 3)]
    [InlineData(0, 2.0, 10, 1)]
    public void Scaled_stack_is_clamped(int n, double amount, int maxScaled, int expected) =>
        Assert.Equal(expected, (int)Call("ScaledCount", n, amount, maxScaled)!);

    // dev.32 skills: the producer takes the skill nodes from the id table's number keys (the nodes have no GUID), in table order
    [Fact]
    public void Skill_nodes_come_from_the_id_tables_number_keys()
    {
        var table = new JsonObject { ["#1148578013"] = "game:skill_4475e8dd", ["0002f740-86a7-4764-ad8e-06423588a054"] = "game:x", ["#abc"] = "game:bad",
            ["#2398930034"] = "game:skill_8efcc472" };
        var method = typeof(RegistryProofTestMod).GetMethod("SkillNodes", BindingFlags.Static | BindingFlags.NonPublic)!;
        var nodes = (List<(uint Node, string Id)>)method.Invoke(null, new object[] { table })!;
        Assert.Equal(new List<(uint, string)> { (0x4475e8ddu, "game:skill_4475e8dd"), (0x8efcc472u, "game:skill_8efcc472") }, nodes);
    }

    // dev.32 skills: the read-time effect reads a node's cost from kiln.skills' dump of the game's tree (its NodeById view)
    [Fact]
    public void A_nodes_cost_is_read_from_the_game_trees_dump()
    {
        const string dump = """{"world":"server","nodes":[{"index":0,"id":"0x8efcc472","cost":0},{"index":1,"id":"0x4475E8DD","cost":3},{"index":2,"id":"0x00000001","missing":true}]}""";
        var method = typeof(RegistryProofTestMod).GetMethod("TreeCostOf", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(3L, (long?)method.Invoke(null, new object[] { dump, 0x4475e8ddu }));
        Assert.Equal(0L, (long?)method.Invoke(null, new object[] { dump, 0x8efcc472u }));
        Assert.Null((long?)method.Invoke(null, new object[] { dump, 1u }));
        Assert.Null((long?)method.Invoke(null, new object[] { dump, 2u }));
    }

    // dev.32 skills: the round trip takes a node that is not a root and has no levels; the kind reads as the game's enum name, or
    // as its value when the reader gives numbers; unreadable is skipped, never guessed
    [Theory]
    [InlineData("\"Root\"", "0", true)]
    [InlineData("\"PassiveSkill\"", "0", false)]
    [InlineData("\"ActiveSkill\"", "3", true)]
    [InlineData("0", "0", true)]
    [InlineData("3", "0", false)]
    [InlineData("null", "0", true)]
    [InlineData("\"PassiveSkill\"", "null", true)]
    public void A_root_or_a_leveled_node_is_not_the_skills_probe(string type, string maxLevel, bool skipped)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("IsRootOrLeveled", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(skipped, (bool)method.Invoke(null, new object?[] { JsonNode.Parse(type), JsonNode.Parse(maxLevel) })!);
    }

    // dev.32: an ability's regmap path starts at the sequence resource; kiln.gamedata lists the sequence's first part, so the raw
    // read leaves "subSequences[0]." off. A buff's path is its record's, as kiln.gamedata lists it.
    [Theory]
    [InlineData("abilities", "subSequences[0].events[keen::actor::SpawnEntityEvent#0].time", "events[keen::actor::SpawnEntityEvent#0].time")]
    [InlineData("abilities", "subSequences[1].length", "subSequences[1].length")]
    [InlineData("buffs", "defaultLifeTime", "defaultLifeTime")]
    public void Gamedata_raw_paths_start_where_kiln_gamedata_lists_the_entry(string registry, string path, string expected)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("GameDataPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(expected, (string)method.Invoke(null, new object[] { registry, path })!);
    }

    // dev.32: an eventTime probe moves the first event of a kind earlier (0.75 x), never later: a later time could pass another
    // event of that kind, and the raw path [<Type>#0] would then read that one. At 0 there is no earlier time: no probe.
    [Theory]
    [InlineData(0.65, 0.4875)]
    [InlineData(2.0, 1.5)]
    [InlineData(0.0, null)]
    public void Event_time_probes_move_the_first_event_earlier(double read, double? expected)
    {
        var method = typeof(RegistryProofTestMod).GetMethod("EventTimeProbe", BindingFlags.Static | BindingFlags.NonPublic)!;
        var probe = (JsonNode?)method.Invoke(null, new object?[] { JsonValue.Create(read) });
        Assert.Equal(expected, probe is null ? null : probe.GetValue<double>());
        if (probe is not null) Assert.True(probe.GetValue<double>() < read);
    }

    // dev.32 round 2: an impactConfig row of a gamedata registry is sampled per config kind: a Sint32 whole round trip, its
    // fractional refusal, an enum config (impacts.pushBack) by another of its Kiln names
    [Fact]
    public void Config_kind_probes_fit_their_kind()
    {
        var row = JsonNode.Parse("""{"conv": "impactConfig", "config": "0xe5254945", "values": {"none": "None", "small": "Small", "big": "Big"}}""")!.AsObject();
        // reads as the producer gets them: parsed from kiln.registry.live's JSON
        Assert.Equal(4.0, ((JsonNode?)Call("ConfigKindProbe", "sint32", JsonNode.Parse("3"), row))!.GetValue<double>());
        Assert.Equal(3.5, ((JsonNode?)Call("ConfigKindProbe", "sint32-refusal", JsonNode.Parse("3"), row))!.GetValue<double>());
        Assert.Equal("none", ((JsonNode?)Call("ConfigKindProbe", "enum", JsonNode.Parse("\"small\""), row))!.GetValue<string>());
        Assert.Equal("small", ((JsonNode?)Call("ConfigKindProbe", "enum", JsonNode.Parse("\"none\""), row))!.GetValue<string>());
        Assert.Null(Call("ConfigKindProbe", "float", JsonNode.Parse("0.5"), row));
    }
    // dev.32 R2d: a raw map row (buffs.configs) is sampled per key kind: a whole number one more and its fractional refusal, a float
    // a fractional step, a time a quarter second more, a bool the other one, an enum another of the key's own names (the game's);
    // the registry's kind of a key must agree with the raw config's coarse kind
    [Fact]
    public void Raw_map_probes_fit_their_key_kind()
    {
        var values = JsonNode.Parse("""["None", "Small", "Big"]""")!.AsArray();
        Assert.Equal(8.0, ((JsonNode?)Call("MapKindProbe", "sint32", JsonNode.Parse("7"), null))!.GetValue<double>());
        Assert.Equal(7.5, ((JsonNode?)Call("MapKindProbe", "sint32-refusal", JsonNode.Parse("7"), null))!.GetValue<double>());
        Assert.Equal(4294967294.0, ((JsonNode?)Call("MapKindProbe", "uint32", JsonNode.Parse("4294967295"), null))!.GetValue<double>());
        var f = ((JsonNode?)Call("MapKindProbe", "float", JsonNode.Parse("0.75"), null))!.GetValue<double>();
        Assert.True(f != Math.Floor(f) && f != 0.75, $"a float probe is fractional and another value: {f}");
        Assert.Equal(1.15, ((JsonNode?)Call("MapKindProbe", "time", JsonNode.Parse("0.9"), null))!.GetValue<double>(), 6);
        Assert.True(((JsonNode?)Call("MapKindProbe", "bool", JsonNode.Parse("false"), null))!.GetValue<bool>());
        Assert.Equal("None", ((JsonNode?)Call("MapKindProbe", "enum", JsonNode.Parse("\"Small\""), values))!.GetValue<string>());
        Assert.Null(Call("MapKindProbe", "enum", JsonNode.Parse("\"Small\""), null));
        Assert.Null(Call("MapKindProbe", "sint32", JsonNode.Parse("\"x\""), null));
        Assert.True((bool)Call("KindsAgree", "uint32", "whole")!);
        Assert.True((bool)Call("KindsAgree", "enum", "enum")!);
        Assert.False((bool)Call("KindsAgree", "float", "whole")!);
        Assert.False((bool)Call("KindsAgree", "sint32", "float")!);
        Assert.True((bool)Call("KindsAgree", "scaled", null)!);
        Assert.Equal("enum", Call("RawKindOf", new ContentValue(ContentValueType.Int, 1, 1, Guid.Empty, "Small")));
        Assert.Equal("whole", Call("RawKindOf", new ContentValue(ContentValueType.Int, 3, 3, Guid.Empty, null)));
        Assert.Equal("time", Call("RawKindOf", new ContentValue(ContentValueType.Time, 0, 0.9, Guid.Empty, null)));
    }
    [Theory]
    [InlineData("skills", "keen::SkillTreeResource", true)]
    [InlineData("storage", "keen::ecs::TemplateResource", false)]
    public void The_r3c_registries_name_their_resource(string registry, string type, bool shared) =>
        Assert.Equal((type, shared), ((string, bool))Call("ResourceTypeOf", registry)!);

    // kilnctl takes a fractional probe as the float evidence and as the Sint32 refusal: a whole probe (a scaled config's base 0
    // probed 1) is passed over for another entry, never written as evidence that proves nothing
    [Theory]
    [InlineData(1.0, true)]
    [InlineData(1.25, false)]
    [InlineData(-3.0, true)]
    public void A_whole_probe_is_no_fractional_evidence(double probe, bool whole) =>
        Assert.Equal(whole, (bool)Call("IsWhole", JsonValue.Create(probe))!);

    // a registry with boot rows (storage) has its boot and read-only rows sampled in the boot generation (registry/proof.cpp);
    // the live suite takes its live rows only
    [Theory]
    [InlineData("live", true, true)]
    [InlineData("boot", true, false)]
    [InlineData("none", true, false)]
    [InlineData("none", false, true)]
    public void The_live_suite_samples_the_rows_of_its_generation(string backend, bool registryHasBoot, bool sampled) =>
        Assert.Equal(sampled, (bool)Call("LiveSuiteRow", backend, registryHasBoot)!);
    // INT3b (G6b's skills.links, conv nodeLinks: its two paths incomingLinks and outgoingLinks): the producer samples a live
    // nodeLinks row too. A live write takes links away only (an added link waits for the start, RestartRequired), so each probe
    // is the node's list without one of its nodes, the last first; a node with no link has no probe.
    [Fact]
    public void A_links_probe_takes_one_linked_node_away()
    {
        var probes = ((IEnumerable<JsonArray>)Call("LinkProbes", JsonNode.Parse("""["game:a","game:b","game:c"]"""))!).Select(p => p.ToJsonString()).ToList();
        Assert.Equal(new[] { """["game:a","game:b"]""", """["game:a","game:c"]""", """["game:b","game:c"]""" }, probes);
        Assert.Equal(new[] { "[]" }, ((IEnumerable<JsonArray>)Call("LinkProbes", JsonNode.Parse("""["game:a"]"""))!).Select(p => p.ToJsonString()));
        Assert.Empty((IEnumerable<JsonArray>)Call("LinkProbes", JsonNode.Parse("[]"))!);
        Assert.Empty((IEnumerable<JsonArray>)Call("LinkProbes", (JsonNode?)null)!);
    }

    // its raw values: each path's link ids, read element by element ("incomingLinks[k]") until the list ends; the row is sampled
    // with both paths (kilnctl's raw check wants one raw value per path)
    [Theory]
    [InlineData("nodeLinks", 2, "live", true)]
    [InlineData("nodeLinks", 2, "none", false)]
    [InlineData("int", 2, "live", false)]
    [InlineData("nodeLinks", 1, "live", false)]
    public void A_links_row_is_sampled_with_its_two_paths(string conv, int paths, string backend, bool sampled) =>
        Assert.Equal(sampled, (bool)Call("IsLinksRow", conv, paths, backend)!);
    // INT3b (the regproof lab: "no sample of items.toolWear (4213 entries): no entry"): the first pass runs at registries ready,
    // before kiln.items has read the game's items, so kiln.toolwear answers PendingContent for every tool and no tool is a
    // candidate. A pass where any tool is still pending samples items.toolWear again once the items are read (phase 2); one
    // where none is pending (every tool unsupported or under an older rule) gives the reasons, never a retry.
    [Fact]
    public void Tool_wear_is_sampled_again_when_the_tools_were_pending()
    {
        var pending = new List<(bool, bool, int?, string)> { (false, true, null, "PendingContent"), (false, false, null, "UnsupportedTool: x is not a tool") };
        var (later, why) = ((bool, string))Call("ToolWearNoCandidate", pending)!;
        Assert.True(later);
        Assert.Contains("PendingContent x1", why);
        var settled = new List<(bool, bool, int?, string)> { (false, false, null, "UnsupportedTool: x is not a tool"), (true, false, 3, "") };
        (later, why) = ((bool, string))Call("ToolWearNoCandidate", settled)!;
        Assert.False(later);
        Assert.Contains("UnsupportedTool x1", why);
        Assert.Contains("an older rule x1", why);
    }
    // INT3b (the regproof lab's second run: "FAIL System.ArgumentException: A JsonNode cannot be used as a value" in SampleOf's
    // RawOf): a Kiln-valued row's one raw reading (items.toolWear: kiln.toolwear's cost) is already a JSON value; the raw
    // values are that reading as it is, one per sample (null when kiln.toolwear did not answer)
    [Fact]
    public void A_kiln_valued_rows_raw_is_its_one_reading()
    {
        Assert.Equal("[3]", ((JsonArray)Call("KilnRaw", (JsonNode?)JsonValue.Create(3))!).ToJsonString());
        Assert.Equal("[-1]", ((JsonArray)Call("KilnRaw", (JsonNode?)JsonValue.Create(-1))!).ToJsonString());
        Assert.Equal("[null]", ((JsonArray)Call("KilnRaw", (JsonNode?)null)!).ToJsonString());
    }
    // attr-gear: items.attackSpeed is Kiln-valued as items.toolWear (no game member, sampled through kiln.combat); a tooltipRow row's
    // loca id is its "row"; their probes: the factor 1 -> 1.25, a row's seconds 0.6 -> 0.75 in whole ms (the row reads back exactly)
    [Fact]
    public void Attack_speed_and_a_tooltip_row_are_sampled_with_their_own_probes()
    {
        Assert.True((bool)Call("IsKilnValued", "actionSpeed")!);
        Assert.True((bool)Call("IsKilnValued", "toolWear")!);
        Assert.False((bool)Call("IsKilnValued", "float")!);
        Assert.Equal(0xce1adcb5u, (uint)Call("RowLoca", new JsonObject { ["row"] = "0xce1adcb5" })!);
        Assert.Equal(0u, (uint)Call("RowLoca", new JsonObject())!);
        var probe = (JsonNode?)Call("Probe", (JsonNode?)JsonValue.Create(1.0), new JsonObject { ["conv"] = "actionSpeed" }, (IReadOnlyList<string>)new List<string>());
        Assert.Equal(1.25, probe!.GetValue<double>());
        probe = (JsonNode?)Call("Probe", (JsonNode?)JsonValue.Create(0.775), new JsonObject { ["conv"] = "tooltipRow" }, (IReadOnlyList<string>)new List<string>());
        Assert.Equal(0.969, probe!.GetValue<double>());
    }

    // dev.33.37: creatures.visibilityRange is Kiln-valued (no game member, sampled through kiln.world.relevance); its probe moves
    // 0 (game's rule) to 250 m and a custom range up by 50 m
    [Fact]
    public void Visibility_range_is_kiln_valued_and_probes_in_metres()
    {
        Assert.True((bool)Call("IsKilnValued", "visibilityRange")!);
        var probe0 = (JsonNode?)Call("Probe", (JsonNode?)JsonValue.Create(0.0), new JsonObject { ["conv"] = "visibilityRange" }, (IReadOnlyList<string>)new List<string>());
        Assert.Equal(250.0, probe0!.GetValue<double>());
        var probe300 = (JsonNode?)Call("Probe", (JsonNode?)JsonValue.Create(300.0), new JsonObject { ["conv"] = "visibilityRange" }, (IReadOnlyList<string>)new List<string>());
        Assert.Equal(350.0, probe300!.GetValue<double>());
    }

    // 1.0: fishing.catchCountFactor is Kiln-valued (kiln.fishing holds it); its probe moves the factor like any other
    [Fact]
    public void Catch_count_factor_is_kiln_valued_and_probes_as_a_factor()
    {
        Assert.True((bool)Call("IsKilnValued", "fishingCatchCount")!);
        var probe = (JsonNode?)Call("Probe", (JsonNode?)JsonValue.Create(1.0), new JsonObject { ["conv"] = "fishingCatchCount" }, (IReadOnlyList<string>)new List<string>());
        Assert.Equal(1.25, probe!.GetValue<double>());
    }
}

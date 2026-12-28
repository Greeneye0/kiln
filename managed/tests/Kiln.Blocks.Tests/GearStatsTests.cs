// SPDX-License-Identifier: MIT
// Gear numbers (0.2.0-dev.32.37, attr-gear): every equip bonus of the game's equipment program, a weapon's bonuses and one-line fields with their
// tooltip rows, the sprint speed fix, a wand's overcharge (cleared, or rolled by its own attacks with its row), spread and multishot with the damage
// split, and the runtime row merge of a weapon block (Items/GearStats.cs, Items/GearRuntime.cs).
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class GearStatsTests
{
    private static ModBlocks NewMod() => new("gear-test", 1) { ManifestClients = "mod" };

    private static JsonObject Lower<T>(T block, ModBlocks? mod = null) where T : class, IBlock => Compiler.Lower(mod ?? NewMod(), "it", block).Low.Json;

    private static JsonObject Rules(JsonObject low) => (JsonObject)low["itemRules"]!;

    private static JsonObject? RowOf(JsonNode? rows, uint locaId) =>
        rows?.AsArray().OfType<JsonObject>().FirstOrDefault(r => GearRuntime.LocaId(r["locaId"]) == locaId);

    private static readonly WandAttack Bolt = new()
    {
        Cast = new CastBlock { ManaCost = 4 },
        Delivery = new ProjectileBlock { OnHit = [new EffectBlock { Damage = new DamageBlock { Ice = 12 } }] },
    };

    private static string Listing(ModBlocks mod) => string.Join("\n", mod.Programs.Values.Select(p => p.Listing));

    // ---- the table --------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_config_of_the_equipment_program_is_a_bonus_with_a_unique_key_and_a_name()
    {
        Assert.Equal(117, EquipBonus.Values.Count);
        Assert.Equal(117, EquipBonus.Values.Select(b => b.Key).Distinct().Count());
        Assert.Equal(117, EquipBonus.Values.Select(b => b.ConfigId).Distinct().Count());
        Assert.All(EquipBonus.Values, b =>
        {
            Assert.False(string.IsNullOrWhiteSpace(b.DisplayName));
            Assert.NotEmpty(b.Attributes);
            Assert.All(b.Attributes, a => Assert.True(a.IsKnown, $"{b.Key}: {a} is no attribute of GameAttributes"));
            Assert.Contains(b.Format, new[] { "Normal", "Percentage", "Duration", "DurationMilliseconds" });
            Assert.Same(b, EquipBonus.Find(b.Key));
        });
    }

    [Fact]
    public void The_13_bonuses_of_32_36_keep_their_keys_configs_and_rows_except_sprint_speed()
    {
        var before = new (EquipBonus B, string Key, string Config, uint Row)[]
        {
            (EquipBonus.Health, "health", "0x9d74c0c0", 0xf38b388c), (EquipBonus.Stamina, "stamina", "0x6fcbc14e", 0x61cea4c1),
            (EquipBonus.Mana, "mana", "0xcdfaf8a5", 0xda23cb46), (EquipBonus.HealthRegen, "health-regen", "0xc24ecbbb", 0xbb67c94d),
            (EquipBonus.StaminaRegen, "stamina-regen", "0xa22ca171", 0x63049452), (EquipBonus.ManaRegen, "mana-regen", "0x4e133b42", 0x6835c34a),
            (EquipBonus.MeleeDamage, "melee-damage", "0x0f614860", 0xf4f5c558), (EquipBonus.RangedDamage, "ranged-damage", "0xc0d6755c", 0xbfdc0793),
            (EquipBonus.MagicDamage, "magic-damage", "0x4bf0438d", 0x81ec5961), (EquipBonus.CritChance, "crit-chance", "0xd98a69f9", 0x990abdba),
            (EquipBonus.CritDamage, "crit-damage", "0xfbf8f864", 0xdfca9aa8), (EquipBonus.FrostResist, "frost-resist", "0x424ee99c", 0x49f4ff5b),
        };
        foreach (var (b, key, config, row) in before)
            Assert.Equal((key, config, row, 1.0), (b.Key, b.Config, b.Row, b.Scale));
        // the names the Stat premades use for the same attributes, and the parry config is the base the Stat's multiplier scales
        Assert.Equal(GameAttributes.ParryProficiency_Base, EquipBonus.ParryBase.Attributes.Single());
        Assert.Equal(GameAttributes.DamageSusceptibility_Fire, EquipBonus.ResistFire.Attributes.Single());
        Assert.Equal(GameAttributes.WeaponCategoryDamageMod_Single, EquipBonus.OneHandedDamage.Attributes.Single());
        // the game's sprint speed is 0x1492386b (Movement_Sprint, metres per second over a base of 8); 0x0a0c87e7 was the row's number only
        Assert.Equal(("sprint-speed", "0x1492386b", 0xbd98219du, "Percentage", 8.0), (EquipBonus.SprintSpeed.Key, EquipBonus.SprintSpeed.Config,
            EquipBonus.SprintSpeed.Row, EquipBonus.SprintSpeed.Format, EquipBonus.SprintSpeed.Scale));
    }

    [Fact]
    public void A_new_bonus_reads_from_json_by_its_key()
    {
        var stats = BlockJson.Parse<ArmorStats>("""{ "bonus": { "crit-chance-melee": 0.08, "strength": 3, "health": 10 } }""");
        Assert.Equal(0.08, stats.Bonus![EquipBonus.CritChanceMelee]);
        Assert.Equal(3, stats.Bonus[EquipBonus.Strength]);
        Assert.Throws<JsonException>(() => BlockJson.Parse<ArmorStats>("""{ "bonus": { "no-such-bonus": 1 } }"""));
    }

    // ---- armour -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Sprint_speed_writes_the_game_s_sprint_config_in_metres_per_second_and_its_row_as_the_share()
    {
        var rules = Rules(Lower(new ArmorBlock { Name = "Legs", Slot = ArmorSlot.Legs, Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.SprintSpeed] = 0.125 } } }));
        Assert.Equal(1.0, (double)rules["impactValues.0x1492386b"]!, 6);
        Assert.Null(rules["impactValues.0x0a0c87e7"]);
        var row = RowOf(rules["uiValues"], 0xbd98219d)!;
        Assert.Equal(("Percentage", 13), ((string)row["valueFormat"]!, (int)row["value"]!));
        Assert.True((bool)row["isSigned"]!);
    }

    [Fact]
    public void Each_format_gets_the_row_number_the_game_stores()
    {
        var rules = Rules(Lower(new ArmorBlock
        {
            Name = "Helm", Slot = ArmorSlot.Head,
            Stats = new ArmorStats
            {
                Bonus = new Dictionary<EquipBonus, double>
                {
                    [EquipBonus.StaminaRegenDelay] = -350,   // DurationMilliseconds: as written (the game's fishing sword: -350 shows -350)
                    [EquipBonus.ReviveTime] = -0.5,          // Duration: milliseconds
                    [EquipBonus.CritChanceMelee] = 0.08,     // Percentage
                    [EquipBonus.ParryBase] = 0.7,            // Normal, rounded as the game's (0.7 shows 1), unsigned
                    [EquipBonus.PhysicalArmor] = 12,         // Normal: the game's "Physical Armor Points" row (a gem's)
                    [EquipBonus.WoodChopping] = 0.1,         // no row in the game
                },
            },
        }));
        Assert.Equal(-350, (int)RowOf(rules["uiValues"], 0x607815b6)!["value"]!);
        Assert.Equal(-500, (int)RowOf(rules["uiValues"], 0x89cd8e2b)!["value"]!);
        Assert.Equal(8, (int)RowOf(rules["uiValues"], 0x380ba786)!["value"]!);
        var parry = RowOf(rules["uiValues"], 0xcb17623b)!;
        Assert.Equal(1, (int)parry["value"]!);
        Assert.Null(parry["isSigned"]);
        Assert.Equal(12, (double)rules["impactValues.0xe3b0c9ec"]!);
        Assert.Equal(12, (int)RowOf(rules["uiValues"], 0xe7dc1705)!["value"]!);
        Assert.Equal(0.1, (double)rules["impactValues.0xcf6f6645"]!, 6);
        Assert.Equal(6, rules["uiValues"]!.AsArray().Count);   // the level row and the five with rows
    }

    [Fact]
    public void A_whole_bonus_refuses_a_fraction()
    {
        var e = Assert.Throws<BlockError>(() => Lower(new ArmorBlock { Name = "Ring", Slot = ArmorSlot.Ring, Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Strength] = 2.5 } } }));
        Assert.Equal("stats.bonus[strength]", e.Field);
    }

    // ---- weapons ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_weapon_carries_bonuses_and_its_rows_merge_into_the_starter_s()
    {
        var low = Lower(new WeaponBlock
        {
            Name = "Edge", Class = WeaponClass.Greatsword,
            Stats = new WeaponStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.CritChanceMelee] = 0.08, [EquipBonus.Health] = 50 }, ParryPower = 0.9 },
        });
        var rules = Rules(low);
        Assert.Equal(0.08, (double)rules["impactValues.0x7a1297c6"]!, 6);
        Assert.Equal(50, (double)rules["impactValues.0x9d74c0c0"]!);
        Assert.Equal(0.9, (double)rules["impactValues.0x735fbce8"]!, 6);
        Assert.Null(rules["uiValues"]);   // the starter's rows stay
        var merge = low["rowMerge"]!.AsArray();
        Assert.Equal(8, (int)RowOf(merge, 0x380ba786)!["value"]!);
        Assert.Equal(50, (int)RowOf(merge, 0xf38b388c)!["value"]!);
        Assert.Equal(1, (int)RowOf(merge, 0xcb17623b)!["value"]!);
    }

    [Fact]
    public void A_bow_s_draw_fire_and_arrow_speed_write_their_configs_and_rows()
    {
        var low = Lower(new WeaponBlock { Name = "Longbow", Class = WeaponClass.Bow, Stats = new WeaponStats { DrawTime = 0.8, FireTime = 0.4, ArrowSpeed = 90, ExtraArrows = 2 } });
        var rules = Rules(low);
        Assert.Equal(0.8, (double)rules["impactValues.0x579b2657"]!, 6);
        Assert.Equal(0.4, (double)rules["impactValues.0x41a7d373"]!, 6);
        Assert.Equal(90, (double)rules["equipment.placedEntityLocalSpawnVelocity.z"]!);
        // the arrow speed's display config (a Uint32 percentage on a bow) is left alone: the row says it
        Assert.Null(rules["impactValues.0x63d242a0"]);
        var merge = low["rowMerge"]!.AsArray();
        Assert.Equal(800, (int)RowOf(merge, 0x8d660f4a)!["value"]!);
        var arrow = RowOf(merge, 0x036b8596)!;
        Assert.Equal((20, true), ((int)arrow["value"]!, (bool)arrow["isSigned"]!));
        Assert.Equal(2, (int)RowOf(merge, 0xf085b678)!["value"]!);
        Assert.Equal(2, (int)low["extraArrows"]!);
    }

    [Fact]
    public void Attack_speed_is_a_multiplier_its_row_shows_the_class_s_seconds_divided_by_it()
    {
        var low = Lower(new WeaponBlock { Name = "Quick", Class = WeaponClass.Sword, Stats = new WeaponStats { AttackSpeed = 1.5 } });
        Assert.Equal(1.5, (double)low["attackSpeed"]!);
        Assert.Equal(400, (int)RowOf(low["rowMerge"], 0xce1adcb5)!["value"]!);
        var bow = Lower(new WeaponBlock { Name = "Quick Bow", Class = WeaponClass.Bow, Stats = new WeaponStats { AttackSpeed = 1.5 } });
        Assert.Null(bow["rowMerge"]);   // a bow shows no attack speed
        Assert.Equal("stats.attackSpeed", Assert.Throws<BlockError>(() => Lower(new WeaponBlock { Name = "Too", Class = WeaponClass.Sword, Stats = new WeaponStats { AttackSpeed = 11 } })).Field);
    }

    [Fact]
    public void Draw_and_charge_time_are_one_number()
    {
        var e = Assert.Throws<BlockError>(() => Lower(new WeaponBlock { Name = "Both", Class = WeaponClass.Bow, Stats = new WeaponStats { DrawTime = 1, ChargeTime = 1 } }));
        Assert.Equal("stats.chargeTime", e.Field);
        var staff = Rules(Lower(new WeaponBlock { Name = "Slow Staff", Class = WeaponClass.Staff, Stats = new WeaponStats { ChargeTime = 1.5 } }));
        Assert.Equal(1.5, (double)staff["impactValues.0x579b2657"]!);
    }

    [Theory]
    [InlineData("overcharge")]
    [InlineData("drawTime")]
    [InlineData("parryPower")]
    [InlineData("extraArrows")]
    public void A_number_below_zero_is_refused_by_its_field(string field)
    {
        var stats = field switch
        {
            "overcharge" => new WeaponStats { Overcharge = -0.1 },
            "drawTime" => new WeaponStats { DrawTime = -1 },
            "parryPower" => new WeaponStats { ParryPower = -1 },
            _ => new WeaponStats { ExtraArrows = -1 },
        };
        Assert.Equal($"stats.{field}", Assert.Throws<BlockError>(() => Lower(new WeaponBlock { Name = "Bad", Class = WeaponClass.Bow, Stats = stats })).Field);
    }

    [Fact]
    public void A_weapon_without_new_numbers_makes_nothing_new()
    {
        var low = Lower(new WeaponBlock { Name = "Plain", Class = WeaponClass.Sword });
        Assert.Null(low["rowMerge"]);
        Assert.Null(low["attackSpeed"]);
        Assert.Null(Rules(low)["impactValues.0xbc34a504"]);
    }

    // ---- wands ------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_wand_without_overcharge_clears_the_starter_s_and_its_attacks_roll_nothing()
    {
        var mod = NewMod();
        var low = Lower(new WandBlock { Name = "Plain", Primary = Bolt }, mod);
        Assert.Equal("0", Rules(low)["impactValues.0xbc34a504"]!.ToJsonString());
        Assert.Null(RowOf(Rules(low)["uiValues"], 0x385ebd13));
        Assert.DoesNotContain("randomValueNode", Listing(mod));
    }

    [Fact]
    public void A_wand_with_overcharge_shows_it_and_rolls_it_on_every_hit()
    {
        var mod = NewMod();
        var low = Lower(new WandBlock { Name = "Hot", Primary = Bolt, Stats = new WeaponStats { Overcharge = 0.3 } }, mod);
        Assert.Equal(0.3, (double)Rules(low)["impactValues.0xbc34a504"]!, 6);
        Assert.Equal(30, (int)RowOf(Rules(low)["uiValues"], 0x385ebd13)!["value"]!);
        var lines = Listing(mod).Split('\n').ToList();
        var roll = lines.FindIndex(l => l.Contains("randomValueNode("));
        var hit = lines.FindIndex(l => l.Contains("applyDamage(") && l.Contains("overchargeHit"));
        Assert.True(roll >= 0 && hit > roll, Listing(mod));
        // the overcharge variable is bound to the used item's config, as the game's wand projectiles bind AttackVariation
        Assert.Contains(mod.Programs.Values, p => p.Blob.AsSpan().IndexOf(BitConverter.GetBytes(EffectEmitter.CfgOvercharge)) >= 0);
    }

    [Fact]
    public void Spread_fires_two_shots_of_half_damage_and_shows_multishot()
    {
        var mod = NewMod();
        var low = Lower(new WandBlock { Name = "Fan", Primary = Bolt with { Moves = WandMoves.Spread } }, mod);
        Assert.Equal("Attack_Player_Wand_IceChain_spread_slow", (string)low["sequences"]![0]!["base"]!);
        var rules = low["sequenceRules"]!["primary"]!.AsObject();
        foreach (var i in new[] { 0, 1, 2 }) Assert.NotNull(rules[$"events[SpawnEntityEvent#{i}].templateReference"]);
        Assert.Null(rules["events[SpawnEntityEvent#0].maxSpawnCount"]);
        Assert.Equal(1, (int)RowOf(Rules(low)["uiValues"], 0xf085b678)!["value"]!);
        Assert.Contains(Listing(mod).Split('\n'), l => l.Contains("applyDamage(") && l.Contains("hitShare"));
        Assert.Contains(mod.Programs.Values, p => p.Blob.AsSpan().IndexOf(BitConverter.GetBytes(0.5f)) >= 0);
    }

    [Fact]
    public void Multishot_spawns_more_per_shot_fans_them_and_splits_the_damage()
    {
        var mod = NewMod();
        var low = Lower(new WandBlock { Name = "Triple", Primary = Bolt with { Multishot = 3 } }, mod);
        var rules = low["sequenceRules"]!["primary"]!.AsObject();
        Assert.Equal(3, (int)rules["events[SpawnEntityEvent#0].minSpawnCount"]!);
        Assert.Equal(3, (int)rules["events[SpawnEntityEvent#0].maxSpawnCount"]!);
        Assert.Equal(-10, (double)rules["events[SpawnEntityEvent#0].randomOrientationOffset.minY"]!);
        // the skill-gated shot (Arcane Proliferation) keeps its own count
        Assert.Null(rules["events[SpawnEntityEvent#1].maxSpawnCount"]);
        Assert.Equal(2, (int)RowOf(Rules(low)["uiValues"], 0xf085b678)!["value"]!);
        Assert.Contains(mod.Programs.Values, p => p.Blob.AsSpan().IndexOf(BitConverter.GetBytes(1f / 3)) >= 0);
        Assert.Equal("primary.multishot", Assert.Throws<BlockError>(() => Lower(new WandBlock { Name = "None", Primary = Bolt with { Multishot = 0 } })).Field);
    }

    [Fact]
    public void Spread_and_multishot_read_from_json()
    {
        var w = BlockJson.Parse<WandBlock>("""
            { "name": "J", "primary": { "cast": { "manaCost": 2 }, "moves": "spread", "multishot": 2,
              "delivery": { "type": "projectile", "onHit": [ { "damage": { "ice": 4 } } ] } }, "stats": { "overcharge": 0.2 } }
            """);
        Assert.Same(WandMoves.Spread, w.Primary.Moves);
        Assert.Equal(2, w.Primary.Multishot);
        Assert.Equal(0.2, w.Stats!.Inline!.Overcharge);
    }

    // ---- the row merge ----------------------------------------------------------------------------------------------

    private static JsonArray GameRows() => JsonNode.Parse("""
        [ { "locaId": 3407307323, "valueFormat": "Normal", "value": 1, "scaleData": { "scaleFactor": 0.0, "function": "None", "sourceEntityType": "Self",
            "scalingInputValue": "00000000-0000-0000-0000-000000000000" }, "isSigned": false, "isScaled": false },
          { "locaId": { "value": 3457866933 }, "valueFormat": "Duration", "value": 774, "scaleData": { "scaleFactor": 1.5, "function": "Linear" }, "isSigned": false, "isScaled": true } ]
        """)!.AsArray();

    [Fact]
    public void A_row_the_item_has_takes_the_block_s_value_in_place_and_a_new_one_goes_after()
    {
        var mine = new JsonArray(Compiler.Row(0xce1adcb5, "Duration", 0.5, false), Compiler.Row(0x380ba786, "Percentage", 0.08, true));
        var merged = GearRuntime.Merge(GameRows(), mine);
        Assert.Equal(3, merged.Count);
        Assert.Equal(3407307323L, (long)merged[0]!["locaId"]!);
        Assert.Equal("None", (string)merged[0]!["scaleData.function"]!);
        Assert.Null(merged[0]!["scaleData.scaleFactor"]);   // zero: left out, the list is zeroed
        Assert.Equal((3457866933L, 500), ((long)merged[1]!["locaId"]!, (int)merged[1]!["value"]!));
        Assert.Equal(1.5, (double)merged[1]!["scaleData.scaleFactor"]!);
        Assert.True((bool)merged[1]!["isScaled"]!);
        Assert.Equal("0x380ba786", (string)merged[2]!["locaId"]!);
    }

    [Fact]
    public void Merging_again_over_its_own_list_makes_the_same_list()
    {
        var mine = new JsonArray(Compiler.Row(0xce1adcb5, "Duration", 0.5, false), Compiler.Row(0x380ba786, "Percentage", 0.08, true));
        var once = GearRuntime.Merge(GameRows(), mine);
        var twice = GearRuntime.Merge(once.DeepClone().AsArray(), mine);
        Assert.Equal(once.ToJsonString(), twice.ToJsonString());
    }

    [Fact]
    public void Ready_puts_the_merged_rows_in_the_document_and_sets_the_item_speed_where_a_world_runs()
    {
        var was = (BlockRuntime.Host, GearRuntime.ServerHere, GearRuntime.SetItemSpeed, GearRuntime.SubscribeRelease);
        var set = new List<(uint, double?)>();
        try
        {
            BlockRuntime.Host = new RowsHost();
            GearRuntime.SubscribeRelease = _ => null;
            GearRuntime.SetItemSpeed = (_, item, rate) => set.Add((item, rate));
            var mod = NewMod();
            GearRuntime.AddRowMerge(mod, "gear-test.it", new JsonArray(Compiler.Row(0xce1adcb5, "Duration", 0.4, false)));
            GearRuntime.AddItemSpeed(mod, "gear-test.it", 1.5);
            GearRuntime.AddExtraArrows(mod, "gear-test.it", 2);
            GearRuntime.ServerHere = () => false;
            var doc = new JsonObject();
            GearRuntime.Ready(mod, doc, p => Assert.Fail(p));
            Assert.Equal(400, (int)doc["itemdata"]!["gear-test.it"]!["uiValues"]![1]!["value"]!);
            Assert.Empty(set);   // a game that only joined sets no rate: the server's come through the relay
            Assert.Equal(2, GearRuntime.ExtraArrowsOf(0x1234));
            GearRuntime.ServerHere = () => true;
            GearRuntime.Ready(mod, new JsonObject(), p => Assert.Fail(p));
            GearRuntime.Ready(mod, new JsonObject(), p => Assert.Fail(p));
            Assert.Equal(new[] { (0x1234u, (double?)1.5) }, set);   // once per item
            GearRuntime.Forget(mod);
            Assert.Equal((0x1234u, (double?)null), set[^1]);
            Assert.Equal(0, GearRuntime.ExtraArrowsOf(0x1234));
        }
        finally
        {
            (BlockRuntime.Host, GearRuntime.ServerHere, GearRuntime.SetItemSpeed, GearRuntime.SubscribeRelease) = was;
        }
    }

    [Fact]
    public void A_mod_that_unloads_takes_only_its_own_bows_extra_arrows()
    {
        var was = (BlockRuntime.Host, GearRuntime.SubscribeRelease);
        try
        {
            BlockRuntime.Host = new RowsHost();
            GearRuntime.SubscribeRelease = _ => null;
            var mine = NewMod();
            var other = NewMod();
            GearRuntime.AddExtraArrows(mine, "gear-test.it", 2);
            GearRuntime.AddExtraArrows(other, "gear-test.other", 3);
            GearRuntime.Ready(mine, new JsonObject(), p => Assert.Fail(p));
            GearRuntime.Ready(other, new JsonObject(), p => Assert.Fail(p));
            Assert.Equal((2, 3), (GearRuntime.ExtraArrowsOf(0x1234), GearRuntime.ExtraArrowsOf(0x5678)));
            GearRuntime.Forget(mine);
            Assert.Equal((0, 3), (GearRuntime.ExtraArrowsOf(0x1234), GearRuntime.ExtraArrowsOf(0x5678)));
            GearRuntime.Forget(other);
            Assert.Equal(0, GearRuntime.ExtraArrowsOf(0x5678));
        }
        finally
        {
            (BlockRuntime.Host, GearRuntime.SubscribeRelease) = was;
        }
    }

    [Fact]
    public void A_bow_block_s_extra_arrows_go_to_its_shots_through_the_release_hook_while_one_has_some()
    {
        var was = (BlockRuntime.Host, GearRuntime.ServerHere, GearRuntime.SubscribeRelease);
        var subscribed = new List<ReleaseHandler>();
        var disposed = 0;
        try
        {
            BlockRuntime.Host = new RowsHost();
            GearRuntime.ServerHere = () => true;
            GearRuntime.SubscribeRelease = h => { subscribed.Add(h); return new Off(() => disposed++); };
            var mod = NewMod();
            GearRuntime.AddExtraArrows(mod, "gear-test.it", 2);
            GearRuntime.Ready(mod, new JsonObject(), p => Assert.Fail(p));
            GearRuntime.Ready(mod, new JsonObject(), p => Assert.Fail(p));
            Assert.Single(subscribed);   // once, while some bow has extra arrows
            GearRuntime.Forget(mod);
            Assert.Equal(1, disposed);   // and off with the last of them
            GearRuntime.ServerHere = () => false;   // a game that only joined: the server shoots them
            GearRuntime.AddExtraArrows(mod, "gear-test.it", 2);
            GearRuntime.Ready(mod, new JsonObject(), p => Assert.Fail(p));
            Assert.Single(subscribed);
            GearRuntime.Forget(mod);
        }
        finally
        {
            (BlockRuntime.Host, GearRuntime.ServerHere, GearRuntime.SubscribeRelease) = was;
        }
    }

    private sealed class Off(Action off) : IDisposable { public void Dispose() => off(); }

    // the handler itself over a release as kiln.combat hands it over: the bow's own arrow gets the extras, free and fanned out; a Multi
    // Shot skill's arrow, a template's projectile and another weapon's shot keep their counts
    [Fact]
    public unsafe void The_release_handler_adds_a_bow_s_extra_arrows_to_its_own_arrow_only()
    {
        var was = (BlockRuntime.Host, GearRuntime.SubscribeRelease);
        try
        {
            BlockRuntime.Host = new RowsHost();
            GearRuntime.SubscribeRelease = _ => null;
            var mod = NewMod();
            GearRuntime.AddExtraArrows(mod, "gear-test.it", 2);
            GearRuntime.Ready(mod, new JsonObject(), p => Assert.Fail(p));
            const uint Own = ReleaseNative.FlagOwnProjectile | ReleaseNative.FlagProjectile | ReleaseNative.FlagEventConsumes;
            (int Count, float Spread, bool Consume) Fire(uint weapon, uint flags, uint skill = 0)
            {
                var ev = new ReleaseNative.Event { Weapon = weapon, Flags = flags, RequiredSkill = skill, GameCount = 1, Count = 1, Spread = 10f };
                var e = new ReleaseEvent(&ev);
                GearRuntime.OnRelease(ref e);
                return (ev.Count, ev.Spread, ev.Consume != 0);
            }
            Assert.Equal((3, GearRuntime.ExtraArrowSpread, false), Fire(0x1234, Own));          // the bow's own arrow: +2, free
            Assert.Equal((1, 10f, false), Fire(0x1234, Own, skill: 0xbd804792));                // a Multi Shot skill's arrow
            Assert.Equal((1, 10f, false), Fire(0x1234, ReleaseNative.FlagProjectile));         // a template's projectile
            Assert.Equal((1, 10f, false), Fire(0x9999, Own));                                   // another weapon
            GearRuntime.Forget(mod);
            Assert.Equal((1, 10f, false), Fire(0x1234, Own));                                   // the mod gone: the game's count
        }
        finally
        {
            (BlockRuntime.Host, GearRuntime.SubscribeRelease) = was;
        }
    }

    // ---- the items registry --------------------------------------------------------------------------------------------

    private sealed class RawCells : Kiln.Registry.IRegistryCells
    {
        public readonly List<(string Key, object? Value)> Keys = new();
        public readonly List<Kiln.Registry.RegistryRawValue> Have = new();
        public bool TryGet(int field, int index, out object? value) { value = null; return false; }
        public void Set(int field, int index, object? value) { }
        public int Count(int listField) => 0;
        public void ListOp(int listField, Kiln.Registry.RegistryListOp op, IReadOnlyList<object?> values) { }
        public IReadOnlyList<Kiln.Registry.RegistryRawValue> MapCells(int mapField) => Have;
        public void SetKey(int mapField, string key, object? value) => Keys.Add((key, value));
    }

    [Fact]
    public void A_bonus_on_a_registry_item_sets_its_config_in_the_game_s_units_and_adds_it_where_missing()
    {
        var cells = new RawCells();
        var item = new Kiln.Registry.ItemEntry(new Kiln.Registry.RegistryId("game:weapon_t5_2h_greataxe_02"), cells);
        item.Bonus(EquipBonus.CritChanceMelee, 0.08);
        item.Bonus(EquipBonus.SprintSpeed, 0.1);
        Assert.Equal(("0x7a1297c6", (object?)0.08), cells.Keys[0]);
        Assert.Equal("0x1492386b", cells.Keys[1].Key);
        Assert.Equal(0.8, (double)cells.Keys[1].Value!, 6);
        Assert.Throws<ArgumentException>(() => item.Bonus(EquipBonus.Strength, 1.5));
        Assert.Null(item.Bonus(EquipBonus.Health));
    }

    private sealed class RowsHost : IReadyHost
    {
        public void OnReady(Func<bool> run, Func<bool> again) { }
        public void After(int steps, Action run) { }
        public bool ModLoaded(string mod) => true;
        public IReadOnlyList<GameDataDefinition> GameDataDefinitions() => [];
        public IReadOnlyList<ContentDefinition> ContentDefinitions() => [];
        public IReadOnlyList<ContentDefinition> Placeholders() => [];
        public Guid? ResolveLate(LateRef r) => null;
        public void RegisterProgram(ulong owner, Guid guid, byte[] blob) { }
        public void ProgramsChanged() { }
        public IReadOnlyList<string> ApplyRules(ulong owner, string json, string source) => [];
        public void CheckBalancing() { }
        public JsonArray? ItemRows(string item) => item == "gear-test.it" ? GameRows() : null;
        public uint? ItemId(string item) => item switch { "gear-test.it" => 0x1234u, "gear-test.other" => 0x5678u, _ => null };
    }
}

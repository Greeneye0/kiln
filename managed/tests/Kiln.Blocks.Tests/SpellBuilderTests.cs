// SPDX-License-Identifier: MIT
// The spell builder (spells-registry-builder, 32.37): a spell like a game spell (its cast, delivery and look kept, or a Kiln delivery launched from its
// cast), perks, rarity and bonuses on a spell, and its eternal twin (an item of its own from a game eternal, casting what the spell casts). The plain
// spells' output is pinned by SpellCompileGoldenTests (unchanged by these parts).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class SpellBuilderTests
{
    private const string Beam = "Ammo_T5_Spell_Fog_Beam_Channel_lvl30", BeamEternal = "Ammo_T7_Spell_Fog_Beam_Channel_lvl45_Eternal";

    private static (BlockHandle Handle, JsonObject Json) Lower(string name, SpellBlock spell)
    {
        var (handle, low, _) = Compiler.Lower(ItemCompileGoldenTests.NewMod(), name, spell);
        return (handle, low.Json);
    }
    private static (BlockHandle Handle, JsonObject Json) LowerJson(string name, string json) => Lower(name, BlockJson.Parse<SpellBlock>(json));
    private static JsonArray Items(JsonObject json) => json["items"]!.AsArray();
    private static JsonObject Item(JsonObject json, int i) => Items(json)[i]!.AsObject();
    private static string? Text(JsonNode? n) => n?.GetValue<string>();

    private static readonly ProjectileBlock Bolt = new() { OnHit = [new EffectBlock { Damage = Damage.Ice(20) }] };

    [Fact]
    public void A_spell_like_a_game_spell_keeps_its_cast_delivery_look_and_rows()
    {
        var (_, json) = Lower("lance", new SpellBlock
        {
            Name = "Shroud Lance", Like = Beam, Level = 30, Cast = new CastBlock { ManaCost = 8 }, Delivery = GameDelivery.Keep,
            Damage = new DamageBlock { Shroud = 40 },
        });
        var item = Item(json, 0);
        Assert.Equal(Beam, Text(item["base"]));
        var refs = item["refs"]!.AsObject();
        Assert.False(refs.ContainsKey("equipment.placedEntity"), "the game spell's own beam stays");
        Assert.False(refs.ContainsKey("equipment.visualEntity"), "and its look in the hand");
        var fields = item["fields"]!.AsObject();
        Assert.False(fields.ContainsKey("equipment.placedEntityLocalSpawnVelocity.z"));
        Assert.Equal(1, fields["damageSetup.distribution.magicalFogDamage"]!.GetValue<double>());
        var rules = json["itemRules"]!.AsObject();
        Assert.Equal(8, rules["impactValues.ManaCost"]!.GetValue<int>());
        Assert.False(rules.ContainsKey("sequences[0].sequence"), "no animation: the game spell's cast");
        Assert.False(rules.ContainsKey("impactValues.0x579b2657"), "no charge time: the game spell's");
        Assert.False(rules.ContainsKey("uiValues"), "its rows stay, each following its config");
        Assert.Null(json["programs"]);
    }

    [Fact]
    public void A_spell_like_a_game_spell_launches_a_kiln_delivery_from_its_cast()
    {
        // not like a channel spell: one of those with a Kiln projectile is a held stream (channel-projectile), and a beam channel refuses one
        const string pillar = "Ammo_T2_Spell_Fire_Pillar_lvl12";
        var (_, json) = Lower("bolt", new SpellBlock { Name = "Bolt", Like = pillar, Cast = new CastBlock { ManaCost = 5, ChargeSeconds = 0.5 }, Delivery = Bolt });
        var item = Item(json, 0);
        Assert.Equal(pillar, Text(item["base"]));
        var refs = item["refs"]!.AsObject();
        Assert.True(Guid.TryParse(Text(refs["equipment.placedEntity"]), out _), "the generated projectile template");
        Assert.False(refs.ContainsKey("equipment.visualEntity"));
        var rules = json["itemRules"]!.AsObject();
        Assert.Equal(0.5, rules["impactValues.0x579b2657"]!.GetValue<double>());
        Assert.False(rules.ContainsKey("sequences[0].sequence"));
    }

    // The game takes a zero as "none" and launches at the staff's 20 m/s: a zone's entity flew off along the aim.
    [Theory]
    [InlineData("""{ "type": "zone", "at": "aim", "radius": 3, "seconds": 9, "effects": [ { "heal": 1 } ] }""", "", Compiler.PlacedLaunchSpeed)]
    [InlineData("""{ "type": "self", "effects": [ { "heal": 30 } ] }""", "", Compiler.PlacedLaunchSpeed)]
    [InlineData("""{ "type": "projectile", "speed": 42, "onHit": [ { "damage": { "ice": 20 } } ] }""", "", 42)]
    [InlineData("""{ "type": "beam", "effects": [ { "heal": 2 } ] }""", """ "channel": { "manaPerSecond": 10 } """, 0)]  // follows the staff itself
    public void A_placed_spell_does_not_fly_off_at_the_staffs_speed(string delivery, string cast, double speed)
    {
        const string field = "equipment.placedEntityLocalSpawnVelocity.z";
        var eternal = cast == "" ? """, "eternal": { "rarity": "rare" }""" : "";
        if (cast == "") cast = "\"manaCost\": 5";
        var (_, json) = LowerJson("spell", $$"""{ "name": "S", "cast": { {{cast}} }, "delivery": {{delivery}}{{eternal}} }""");
        var speeds = Items(json).Select(i => i!["fields"]?[field]).Where(v => v != null).Select(v => Convert.ToDouble(v!.ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(eternal == "" ? 1 : 2, speeds.Count);
        Assert.All(speeds, v => Assert.Equal(speed, v, 6));
    }

    // An arrow's zero is "none" too: the game then takes the bow's speed.
    [Theory]
    [InlineData("""{ "type": "zone", "at": "aim", "radius": 3, "seconds": 9, "effects": [ { "heal": 1 } ] }""", Compiler.PlacedLaunchSpeed)]
    [InlineData("""{ "type": "projectile", "speed": 60, "onHit": [ { "damage": { "fire": 4 } } ] }""", 60)]
    public void A_placed_arrow_does_not_fly_off_at_the_bows_speed(string delivery, double speed)
    {
        var (_, low, _) = Compiler.Lower(ItemCompileGoldenTests.NewMod(), "arrow", BlockJson.Parse<ItemBlock>($$"""{ "name": "A", "ammo": { "delivery": {{delivery}} } }"""));
        var value = Items(low.Json).Select(i => i!["fields"]?["equipment.placedEntityLocalSpawnVelocity.z"]).Single(v => v != null);
        Assert.Equal(speed, Convert.ToDouble(value!.ToString(), System.Globalization.CultureInfo.InvariantCulture), 6);
    }

    [Fact]
    public void Game_delivery_needs_like_and_a_kiln_delivery_says_its_own_damage()
    {
        Assert.Equal("delivery", Assert.Throws<BlockError>(() => Lower("x", new SpellBlock { Name = "X", Cast = new CastBlock(), Delivery = GameDelivery.Keep })).Field);
        Assert.Equal("damage", Assert.Throws<BlockError>(() => Lower("x", new SpellBlock { Name = "X", Like = Beam, Cast = new CastBlock(), Delivery = Bolt, Damage = Damage.Ice(5) })).Field);
        // a game spell's own cast is not retimed: releaseAt asks for an animation Kiln knows
        Assert.Equal("cast.animation", Assert.Throws<BlockError>(() => Lower("x", new SpellBlock { Name = "X", Like = Beam, Cast = new CastBlock { ReleaseAt = 0.2 }, Delivery = GameDelivery.Keep })).Field);
        // only a spell takes the game's own delivery
        Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a", new AbilityBlock { Name = "A", Delivery = GameDelivery.Keep }));
    }

    [Fact]
    public void A_spell_charge_time_is_its_config_and_row()
    {
        var (_, json) = Lower("quick", new SpellBlock { Name = "Quick", Cast = new CastBlock { ManaCost = 4, ChargeSeconds = 0.4 }, Delivery = Bolt });
        var rules = json["itemRules"]!.AsObject();
        Assert.Equal(0.4, rules["impactValues.0x579b2657"]!.GetValue<double>());
        Assert.Contains(rules["uiValues"]!.AsArray(), r => Text(r!["locaId"]) == "0x5c76837c" && r["value"]!.GetValue<int>() == 400);
        Assert.Equal("cast.chargeSeconds", Assert.Throws<BlockError>(() => Lower("q", new SpellBlock { Name = "Q", Cast = new CastBlock { ChargeSeconds = -1 }, Delivery = Bolt })).Field);
    }

    [Fact]
    public void Perks_rarity_and_bonus_on_a_spell()
    {
        var guidPerk = "2434a4d7-14da-405c-a3e6-791851936acc";
        var (_, json) = Lower("rich", new SpellBlock
        {
            Name = "Rich", Cast = new CastBlock { ManaCost = 9 }, Delivery = Bolt, Rarity = Rarity.Uncommon, Perks = [guidPerk, "Perk_Increase_Crit_Chance_Magic_5"],
            Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Health] = 25 },
        });
        var fields = Item(json, 0)["fields"]!.AsObject();
        Assert.Equal("Uncommon", Text(fields["rarity"]));
        var rules = json["itemRules"]!.AsObject();
        Assert.Equal(25 * EquipBonus.Health.Scale, rules[$"impactValues.{EquipBonus.Health.Config}"]!.GetValue<double>());
        Assert.Contains(rules["uiValues"]!.AsArray(), r => Text(r!["locaId"]) == $"0x{EquipBonus.Health.Row:x8}");
        Assert.Equal("Perk_Increase_Crit_Chance_Magic_5", Text(json["itemDataRules"]!["perkReferences[1]"]));
        // a game spell item names no equipment impact, so its configs reach no attribute: a bonus names the staff's (the equipment program)
        Assert.Equal("item:Weapon_T1_2H_Staff_01", Text(Item(json, 0)["refs"]!["equipment.impactEntity"]));
        var (_, plain) = Lower("plain", new SpellBlock { Name = "Plain", Cast = new CastBlock { ManaCost = 9 }, Delivery = Bolt });
        Assert.False(Item(plain, 0)["refs"]!.AsObject().ContainsKey("equipment.impactEntity"), "no bonus: the starter's (none)");
        // uncommon has two enhancements: a missing second slot is refused (it would come out a rank lower)
        Assert.Equal("rarity", Assert.Throws<BlockError>(() => Lower("poor", new SpellBlock { Name = "Poor", Cast = new CastBlock(), Delivery = Bolt, Rarity = Rarity.Uncommon, Perks = [guidPerk] })).Field);
        // and so is a rarity above common with no perks named (a game spell has no enhancement slots); common without perks is the game's own
        Assert.Equal("rarity", Assert.Throws<BlockError>(() => Lower("bare", new SpellBlock { Name = "Bare", Cast = new CastBlock(), Delivery = Bolt, Rarity = Rarity.Rare })).Field);
        Lower("common", new SpellBlock { Name = "Common", Cast = new CastBlock(), Delivery = Bolt, Rarity = Rarity.Common });
    }

    [Fact]
    public void The_eternal_twin_is_an_item_of_its_own_casting_what_the_spell_casts()
    {
        var (handle, json) = Lower("ember", new SpellBlock
        {
            Name = "Ember", Level = 10, Cast = new CastBlock { ManaCost = 12, Animation = CastAnimation.Lob }, Delivery = Bolt,
            Recipe = new RecipeBlock { Station = Stations.Hand, Makes = 10, Needs = new Dictionary<ItemRef, int> { ["Material_T1_Twigs"] = 1 } },
            Eternal = new EternalSpell { Level = 45, ManaCost = 20, Rarity = Rarity.Common, Perks = ["2434a4d7-14da-405c-a3e6-791851936acc"] },
        });
        Assert.Equal(2, Items(json).Count);
        var plain = Item(json, 0);
        var eternal = Item(json, 1);
        Assert.Equal(EternalSpell.DefaultStarter, Text(eternal["base"]));
        Assert.Equal("Eternal Ember", Text(eternal["displayName"]));
        Assert.EndsWith(".ember-eternal", Text(eternal["name"]));
        var f = eternal["fields"]!.AsObject();
        Assert.Equal(1, f["maxStackSize"]!.GetValue<int>());
        Assert.Equal(45, f["itemLevelRange.minLevel"]!.GetValue<int>());
        Assert.Equal(45, f["itemLevelRange.maxLevel"]!.GetValue<int>());
        Assert.Equal("Common", Text(f["rarity"]));
        // the same projectile and hand look as the spell; its power at its own level for the same hit
        Assert.Equal(Text(plain["refs"]!["equipment.placedEntity"]), Text(eternal["refs"]!["equipment.placedEntity"]));
        Assert.Equal(Text(plain["refs"]!["equipment.visualEntity"]), Text(eternal["refs"]!["equipment.visualEntity"]));
        Assert.NotEqual(plain["fields"]!["damageSetup.dmgMod"]!.GetValue<double>(), f["damageSetup.dmgMod"]!.GetValue<double>());
        var er = json["eternalItemRules"]!.AsObject();
        Assert.Equal(20, er["impactValues.ManaCost"]!.GetValue<int>());
        Assert.Equal(CastAnimation.Lob.Sequence, Text(er["sequences[0].sequence"]));
        Assert.Equal(12, json["itemRules"]!["impactValues.ManaCost"]!.GetValue<int>());
        // the game's rule for its eternals: 20 of the spell
        var recipes = json["recipes"]!.AsArray();
        Assert.Equal(2, recipes.Count);
        var twin = recipes[1]!.AsObject();
        Assert.Equal(EternalSpell.RecipeCount, twin["inputs"]![0]!["count"]!.GetValue<int>());
        Assert.EndsWith(".ember", Text(twin["inputs"]![0]!["item"]));
        var spell = Assert.IsType<SpellHandle>(handle);
        Assert.NotNull(spell.Eternal);
        Assert.Equal("Ember", spell.DisplayName);
        Assert.Equal("Eternal Ember", spell.Eternal!.DisplayName);
        Assert.False(eternal["refs"]!.AsObject().ContainsKey("equipment.impactEntity"), "no bonus on either: no equipment impact");
        Assert.Equal("golden-items:ember-eternal", spell.Eternal!.RegistryId);
        Assert.Equal(spell.Eternal.GameName, Text(eternal["name"]));
        Assert.NotEqual(spell.Id, spell.Eternal.Id);
    }

    [Fact]
    public void The_eternal_of_a_spell_that_keeps_a_game_delivery_starts_from_the_games_eternal_of_that_kind()
    {
        var keep = new SpellBlock { Name = "Lance", Like = Beam, Cast = new CastBlock { ManaCost = 8 }, Delivery = GameDelivery.Keep, Eternal = new EternalSpell() };
        Assert.Equal("eternal.like", Assert.Throws<BlockError>(() => Lower("lance", keep)).Field);
        var (_, json) = Lower("lance", keep with { Eternal = new EternalSpell { Like = BeamEternal } });
        var eternal = Item(json, 1);
        Assert.Equal(BeamEternal, Text(eternal["base"]));
        Assert.Empty(eternal["refs"]!.AsObject());
        Assert.False(json["eternalItemRules"]!.AsObject().ContainsKey("sequences[0].sequence"), "the eternal beam's own cast");
        Assert.Equal(8, json["eternalItemRules"]!["impactValues.ManaCost"]!.GetValue<int>());
    }

    [Fact]
    public void The_json_form_takes_like_game_delivery_and_eternal()
    {
        var (handle, json) = LowerJson("lance", $$"""
            { "name": "Shroud Lance", "like": "{{Beam}}", "cast": { "manaCost": 8 }, "delivery": { "type": "game" }, "damage": { "shroud": 30 },
              "rarity": "common", "perks": [ "Perk_Mana_Cost_Mod_5" ],
              "eternal": { "like": "{{BeamEternal}}", "rarity": "rare", "perks": [ "Perk_Mana_Cost_Mod_5", "Perk_Increase_Crit_Chance_Magic_5", "Perk_DamageMod_Fog_All_Magical_10" ], "manaCost": 12 } }
            """);
        var spell = Assert.IsType<SpellHandle>(handle);
        Assert.IsType<GameDelivery>(spell.Block.Delivery);
        Assert.Equal(Rarity.Rare, spell.Block.Eternal!.Rarity);
        Assert.Equal(2, Items(json).Count);
        Assert.Equal("Perk_Mana_Cost_Mod_5", Text(json["itemDataRules"]!["perkReferences[0]"]));
        Assert.Equal("Perk_Increase_Crit_Chance_Magic_5", Text(json["eternalItemDataRules"]!["perkReferences[1]"]));
    }

    [Fact]
    public void An_eternal_twin_with_a_bonus_names_the_equipment_impact()
    {
        var (_, json) = Lower("ward", new SpellBlock
        {
            Name = "Ward", Cast = new CastBlock { ManaCost = 5 }, Delivery = Bolt,
            Eternal = new EternalSpell { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Health] = 40 } },
        });
        Assert.False(Item(json, 0)["refs"]!.AsObject().ContainsKey("equipment.impactEntity"), "the plain spell has no bonus");
        Assert.Equal("item:Weapon_T1_2H_Staff_01", Text(Item(json, 1)["refs"]!["equipment.impactEntity"]));
        Assert.Equal(40 * EquipBonus.Health.Scale, json["eternalItemRules"]![$"impactValues.{EquipBonus.Health.Config}"]!.GetValue<double>());
    }

    [Fact]
    public void The_twin_name_belongs_to_the_spell_both_ways()
    {
        // the twin is the item <name>-eternal: a block of that name and the twin would be one item (one GUID)
        var mod = ItemCompileGoldenTests.NewMod();
        var spell = new SpellBlock { Name = "Ember", Cast = new CastBlock { ManaCost = 3 }, Delivery = Bolt, Eternal = new EternalSpell() };
        var (other, _, _) = Compiler.Lower(mod, "ember-eternal", new SpellBlock { Name = "Other", Cast = new CastBlock { ManaCost = 3 }, Delivery = Bolt });
        mod.Handles["ember-eternal"] = other;
        Assert.Equal("eternal", Assert.Throws<BlockError>(() => Compiler.Lower(mod, "ember", spell)).Field);

        var mod2 = ItemCompileGoldenTests.NewMod();
        var (ember, _, _) = Compiler.Lower(mod2, "ember", spell);
        mod2.Handles["ember"] = ember;
        Assert.Equal("name", Assert.Throws<BlockError>(() => Compiler.Lower(mod2, "ember-eternal", new SpellBlock { Name = "Other", Cast = new CastBlock { ManaCost = 3 }, Delivery = Bolt })).Field);
        // the spell itself again (a reload) is no clash
        Compiler.Lower(mod2, "ember", spell);
    }

    [Fact]
    public void Spells_define_is_blocks_define_with_the_spells_handle()
    {
        // the C# form: the handle names both items; Blocks.Define with a SpellBlock gives the same handle type
        var (handle, _) = Lower("plain", new SpellBlock { Name = "Plain", Cast = new CastBlock { ManaCost = 3 }, Delivery = Bolt });
        Assert.Null(Assert.IsType<SpellHandle>(handle).Eternal);
    }
    [Fact]
    public void A_held_cast_is_refused_with_like_a_game_delivery_its_own_charge_time_and_a_twin_saying_why_and_what_instead()
    {
        // the staff holds a cast only for a channelled item, the game's channel spell's: a held spell starts from it (lanes B and C, 32.37)
        var held = new SpellBlock
        {
            Name = "Held", Cast = new CastBlock { Channel = new ChannelBlock { ManaPerSecond = 10 } },
            Delivery = new BeamBlock { Effects = [new EffectBlock { Heal = 2 }] },
        };
        Lower("held", held);   // the held beam alone lowers
        foreach (var (spell, field) in new (SpellBlock, string)[]
        {
            (held with { Like = Beam }, "like"),
            (held with { Like = Beam, Delivery = GameDelivery.Keep }, "like"),
            (held with { Cast = held.Cast with { ChargeSeconds = 0.5 } }, "cast.chargeSeconds"),
            (held with { Eternal = new EternalSpell { Like = BeamEternal } }, "eternal"),
        })
        {
            var e = Assert.Throws<BlockError>(() => Lower("held-x", spell));
            Assert.Equal(field, e.Field);
            Assert.Contains("held cast", e.Message);
            Assert.True(e.Message.Contains("leave", StringComparison.Ordinal) || e.Message.Contains("drop", StringComparison.Ordinal), e.Message);
        }
        // a game delivery without like is refused before the held cast is (the builder's own rule): the field still says where
        Assert.Equal("delivery", Assert.Throws<BlockError>(() => Lower("held-y", held with { Delivery = GameDelivery.Keep })).Field);
    }
}

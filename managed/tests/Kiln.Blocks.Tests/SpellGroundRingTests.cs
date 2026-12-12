// SPDX-License-Identifier: MIT
// cast.aim ground (ground-reticle, 0.2.0-dev.32.37): the spell item shows the game's ground ring as its Pillar of Flames does (the crosshair kind, the
// ring by reference, its reach, the ring's size config), sized and reached from what the spell puts at the aim, on its eternal twin too; refused where it
// means nothing. What the game draws and the point it sends are a real client's (dev32/out/ground-reticle/NOTES.md).
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("raw gates")]
public sealed class SpellGroundRingTests
{
    private const string Radius = "impactValues.0x5258131e";

    private static JsonObject Lower(string name, SpellBlock spell)
    {
        var (_, low, _) = Compiler.Lower(ItemCompileGoldenTests.NewMod(), name, spell);
        return low.Json;
    }
    private static JsonObject LowerJson(string name, string json) => Lower(name, BlockJson.Parse<SpellBlock>(json));
    private static JsonObject Item(JsonObject json, int i = 0) => json["items"]!.AsArray()[i]!.AsObject();
    private static JsonObject Fields(JsonObject json, int i = 0) => Item(json, i)["fields"]!.AsObject();
    private static JsonObject Refs(JsonObject json, int i = 0) => Item(json, i)["refs"]!.AsObject();

    private static readonly ZoneBlock Moonbeam = new()
    {
        At = PlaceAt.Aim, AimRange = 40, Radius = 2.5f, Seconds = 10, TickEvery = 1, Effects = [new EffectBlock { Heal = 1 }],
    };

    [Fact]
    public void A_zone_at_the_aim_shows_the_ring_of_its_size_as_far_as_its_aim()
    {
        var json = LowerJson("moonbeam", """
            { "name": "Moonbeam", "level": 16, "cast": { "manaCost": 95, "animation": "lob", "aim": "ground" },
              "delivery": { "type": "zone", "at": "aim", "aimRange": 40, "radius": 2.5, "seconds": 10, "tickEvery": 1, "effects": [ { "heal": 1 } ] } }
            """);
        var f = Fields(json);
        Assert.Equal("Staff_Area", f["equipment.crosshairType"]!.GetValue<string>());
        Assert.Equal("True", f["equipment.restrictDistance"]!.GetValue<string>());   // the JSON view writes a bool as its text
        Assert.Equal("True", f["equipment.cursorConfig.attachAngleConfig.forceUprightNormal"]!.GetValue<string>());
        Assert.Equal(40, f["equipment.maxDistance"]!.GetValue<double>());
        Assert.Equal("item:Ammo_T2_Spell_Fire_Pillar_lvl12", Refs(json)["equipment.cursorVfx"]!.GetValue<string>());
        Assert.Equal(2.5, json["itemRules"]![Radius]!.GetValue<double>());
        Assert.Equal(40, json["groundRing"]!["range"]!.GetValue<float>());
        // the cast is still Kiln's lob, and the zone still asks for the aim (now the ring's point)
        Assert.Equal(CastAnimation.Lob.Sequence, json["itemRules"]!["sequences[0].sequence"]!.GetValue<string>());
    }

    [Fact]
    public void GroundAim_json_keeps_the_ring_and_the_eternal_twin_uses_the_same_ground_program()
    {
        var spell = BlockJson.Parse<SpellBlock>("""
            { "name": "Storm", "level": 20, "cast": { "manaCost": 20, "animation": "lob", "aim": "ground" },
              "onCast": [ { "at": "aim", "aimRange": 40, "dig": { "radius": 2 } } ],
              "delivery": { "type": "zone", "at": "aim", "groundAim": true, "aimRange": 40,
                "radius": 3, "seconds": 10, "effects": [ { "heal": 1 } ] } }
            """) with { Eternal = new EternalSpell { Level = 45, Delivery = new Dictionary<string, EternalValue> { ["radius"] = EternalValue.Times(2) } } };
        var mod = ItemCompileGoldenTests.NewMod();
        var json = Compiler.Lower(mod, "storm", spell).Low.Json;
        Assert.Equal(3, json["itemRules"]![Radius]!.GetValue<double>());
        Assert.Equal(6, json["eternalItemRules"]![Radius]!.GetValue<double>());
        Assert.Equal(40, Fields(json, 1)["equipment.maxDistance"]!.GetValue<double>());
        var programs = mod.Programs.Values.Where(p => p.Listing.Contains("kiln.ZoneGround(", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, programs.Length);
        Assert.All(programs, p => Assert.DoesNotContain("kiln.AimPoint(", p.Listing));
    }

    [Fact]
    public void A_spell_aimed_along_the_view_shows_no_ring()
    {
        var json = Lower("beam", new SpellBlock { Name = "Beam", Cast = new CastBlock { ManaCost = 5 }, Delivery = Moonbeam });
        var f = Fields(json);
        Assert.False(f.ContainsKey("equipment.crosshairType"));
        Assert.False(f.ContainsKey("equipment.maxDistance"));
        Assert.False(Refs(json).ContainsKey("equipment.cursorVfx"));
        Assert.False(json["itemRules"]!.AsObject().ContainsKey(Radius));
        Assert.Null(json["groundRing"]);
        var view = Lower("view", new SpellBlock { Name = "View", Cast = new CastBlock { Aim = CastAim.View }, Delivery = Moonbeam });
        Assert.False(Fields(view).ContainsKey("equipment.crosshairType"));
    }

    [Fact]
    public void The_cast_says_the_ring_of_a_spell_whose_code_finds_the_spot()
    {
        // Blink: a self delivery whose own code picks the spot; the ring is the cast's
        var json = Lower("blink", new SpellBlock
        {
            Name = "Blink", Cast = new CastBlock { ManaCost = 50, Aim = CastAim.Ground, AimRadius = 1, AimRange = 25 },
            Delivery = new SelfBlock { Effects = [new EffectBlock { Heal = 1 }] },
        });
        Assert.Equal(25, Fields(json)["equipment.maxDistance"]!.GetValue<double>());
        Assert.Equal(1, json["itemRules"]![Radius]!.GetValue<double>());
        // nothing at the aim and no numbers: the ring reaches Kiln's default aim range, at the ring's own size
        var bare = Lower("bare", new SpellBlock { Name = "Bare", Cast = new CastBlock { Aim = CastAim.Ground }, Delivery = new SelfBlock { Effects = [new EffectBlock { Heal = 1 }] } });
        Assert.Equal(Players.DefaultAimRange, Fields(bare)["equipment.maxDistance"]!.GetValue<double>());
        Assert.False(bare["itemRules"]!.AsObject().ContainsKey(Radius));
    }

    [Fact]
    public void Effects_at_the_aim_give_the_ring_their_reach_and_size()
    {
        // Shape Earth: a dig at the aim within 20 m
        var json = Lower("shape", new SpellBlock
        {
            Name = "Shape Earth", Cast = new CastBlock { ManaCost = 10, Aim = CastAim.Ground },
            Delivery = new SelfBlock { Effects = [new EffectBlock { At = PlaceAt.Aim, AimRange = 20, Dig = new DigBlock { Radius = 0.5f } }] },
        });
        Assert.Equal(20, Fields(json)["equipment.maxDistance"]!.GetValue<double>());
        Assert.Equal(0.5, json["itemRules"]![Radius]!.GetValue<double>());
        // Earthquake: an onCast dig at 40 m and a zone of 15 m at 40 m: the zone's size, the longest reach
        var quake = Lower("quake", new SpellBlock
        {
            Name = "Earthquake", Cast = new CastBlock { ManaCost = 300, Aim = CastAim.Ground },
            OnCast = [new EffectBlock { At = PlaceAt.Aim, AimRange = 40, Dig = new DigBlock { Radius = 2 } }],
            Delivery = Moonbeam with { Radius = 15, AimRange = 35 },
        });
        Assert.Equal(40, Fields(quake)["equipment.maxDistance"]!.GetValue<double>());
        Assert.Equal(15, quake["itemRules"]![Radius]!.GetValue<double>());
        // a teleport to the aim gives its reach (no place to size)
        var hop = Lower("hop", new SpellBlock
        {
            Name = "Hop", Cast = new CastBlock { Aim = CastAim.Ground },
            Delivery = new SelfBlock { Effects = [new EffectBlock { On = EffectOn.Caster, AimRange = 35, Teleport = new TeleportBlock { To = TeleportTo.Aim } }] },
        });
        Assert.Equal(35, Fields(hop)["equipment.maxDistance"]!.GetValue<double>());
        Assert.False(hop["itemRules"]!.AsObject().ContainsKey(Radius));
    }

    [Fact]
    public void The_eternal_twin_shows_the_ring_of_its_own_delivery()
    {
        var json = Lower("storm", new SpellBlock
        {
            Name = "Storm", Level = 20, Cast = new CastBlock { ManaCost = 20, Animation = CastAnimation.Lob, Aim = CastAim.Ground }, Delivery = Moonbeam,
            Eternal = new EternalSpell { Level = 45, Delivery = new Dictionary<string, EternalValue> { ["radius"] = EternalValue.Times(2) } },
        });
        Assert.Equal(2.5, json["itemRules"]![Radius]!.GetValue<double>());
        Assert.Equal(5, json["eternalItemRules"]![Radius]!.GetValue<double>());
        Assert.Equal("Staff_Area", Fields(json, 1)["equipment.crosshairType"]!.GetValue<string>());
        Assert.Equal(40, Fields(json, 1)["equipment.maxDistance"]!.GetValue<double>());
        Assert.Equal("item:Ammo_T2_Spell_Fire_Pillar_lvl12", Refs(json, 1)["equipment.cursorVfx"]!.GetValue<string>());
    }

    [Fact]
    public void A_spell_like_a_game_spell_keeps_its_reach_unless_told()
    {
        var json = Lower("pillar", new SpellBlock
        {
            Name = "Pillar", Like = "Ammo_T2_Spell_Fire_Pillar_lvl12", Cast = new CastBlock { Aim = CastAim.Ground },
            Delivery = new SelfBlock { Effects = [new EffectBlock { Heal = 1 }] },
        });
        Assert.False(Fields(json).ContainsKey("equipment.maxDistance"));
        Assert.Equal("Staff_Area", Fields(json)["equipment.crosshairType"]!.GetValue<string>());
        var told = Lower("pillar2", new SpellBlock
        {
            Name = "Pillar", Like = "Ammo_T2_Spell_Fire_Pillar_lvl12", Cast = new CastBlock { Aim = CastAim.Ground, AimRange = 12 },
            Delivery = GameDelivery.Keep,
        });
        Assert.Equal(12, Fields(told)["equipment.maxDistance"]!.GetValue<double>());
    }

    [Fact]
    public void The_ring_is_refused_where_it_means_nothing()
    {
        BlockError Err(CastBlock c, IDeliveryBlock? d = null) =>
            Assert.Throws<BlockError>(() => Lower("x", new SpellBlock { Name = "X", Cast = c, Delivery = d ?? Moonbeam }));
        Assert.Equal("cast.aimRadius", Err(new CastBlock { AimRadius = 2 }).Field);
        Assert.Equal("cast.aimRange", Err(new CastBlock { Aim = CastAim.View, AimRange = 2 }).Field);
        Assert.Equal("cast.aimRadius", Err(new CastBlock { Aim = CastAim.Ground, AimRadius = 0 }).Field);
        Assert.Equal("cast.aimRadius", Err(new CastBlock { Aim = CastAim.Ground, AimRadius = 51 }).Field);
        Assert.Equal("cast.aimRange", Err(new CastBlock { Aim = CastAim.Ground, AimRange = 201 }).Field);
        Assert.Equal("cast.aim", Err(new CastBlock { Aim = (CastAim)7 }).Field);
        Assert.Equal("cast.aim", Err(new CastBlock { Aim = CastAim.Ground, Channel = new ChannelBlock { ManaPerSecond = 10 } },
            new BeamBlock { Effects = [new EffectBlock { Heal = 1 }] }).Field);
        // an ability is no staff spell
        Assert.Equal("cast.aim", Assert.Throws<BlockError>(() => Compiler.Lower(ItemCompileGoldenTests.NewMod(), "a",
            new AbilityBlock { Name = "A", Cast = new CastBlock { Aim = CastAim.Ground }, Delivery = new SelfBlock { Effects = [new EffectBlock { Heal = 1 }] } })).Field);
    }
}

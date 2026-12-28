// SPDX-License-Identifier: MIT
// A cloak as a block (1.0), with no game: CosmeticSlot.Cloak and ArmorSlot.Cloak. An item the game's own slots do not take, its
// look as a part in Kiln's place, what it gives as one program on the wearer, its perks, and that all of it goes with the mod.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

#pragma warning disable KILNX037 // the body places a cloak is drawn in

[Collection("item icons")]
public sealed class CloakBlockTests : IDisposable
{
    private const string ModId = "cloak-test", Cape = "66dd6173-641d-4d29-83ec-f65a7c719830", Lined = "66dd6173-641d-4d29-83ec-f65a7c719831";
    private static readonly EntityId Ann = new(7), Ben = new(8);
    private static readonly ItemInstanceRef Copy = new(new EntityRef(new EntityId(70), 1), default);

    private readonly Lowered.ILoweredSink? _priorSink = Lowered._sinkOverride;
    private readonly Action<IReadOnlyList<PlacedPartDef>> _priorPublish = BodyPlaceCatalog.Publish;
    private readonly List<ModBlocks> _mods = [];
    private readonly Worn _game = new();

    private sealed class Worn : CloakRuntime.IGame
    {
        public readonly List<(EntityId, ItemInstanceRef, uint)> Wearers = [];
        public readonly List<(int, string)> Perks = [];
        public int Reads;

        public readonly Dictionary<EntityId, EntityRef> Live = [];
        public readonly List<string> Calls = [];
        public ulong Session = 1;
        public bool CanEnd { get; set; } = true;
        public bool RefuseEnd, NoStamp;
        private uint _next = 100;

        IEnumerable<(EntityRef Wearer, ItemInstanceRef Ref, uint Item)> CloakRuntime.IGame.Worn()
        {
            Reads++;
            return Wearers.Select(w => (new EntityRef(w.Item1, Session), w.Item2, w.Item3));
        }

        public IEnumerable<(int Slot, string Perk)> Unlocked(ItemInstanceRef item) => Perks;
        public EntityRef Current(EntityId id) => Live.GetValueOrDefault(id);
        public bool Reassigned(EntityRef actor) => actor.Serial != Session && Wearers.Any(w => w.Item1 == actor.Id);
        public EntityId Start(CloakRuntime.Wanted what)
        {
            var id = new EntityId(++_next);
            Calls.Add($"start {what.Wearer.Value} {id.Value}");
            Live.Add(id, new(id, NoStamp ? 0ul : 9ul));
            return id;
        }

        public void End(EntityId id)
        {
            Calls.Add($"end {id.Value}");
            if (RefuseEnd) throw new InvalidOperationException("temporarily unavailable");
            Assert.True(Live.Remove(id));
        }
    }

    public CloakBlockTests()
    {
        Lowered._sinkOverride = new Sink();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _ => { };
        CloakSlots.Reset();
        CloakRuntime.Game = _game;
    }

    public void Dispose()
    {
        foreach (var mod in _mods) mod.Reset();
        CloakRuntime.ResetWorld();
        CloakRuntime.Game = CloakRuntime.Real;
        CloakSlots.Reset();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _priorPublish;
        Lowered._sinkOverride = _priorSink;
    }

    private sealed class Sink : Lowered.ILoweredSink
    {
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, JsonObject def) { }
        public void Item(ulong owner, ItemDefinition d) { }
        public void Recipe(ulong owner, RecipeDefinition d) { }
    }

    private ModBlocks Mod(string id = ModId, string clients = "mod")
    {
        var mod = new ModBlocks(id, 3) { ManifestClients = clients, ReadyHooked = true };
        _mods.Add(mod);
        return mod;
    }

    private static CosmeticBlock Look(WornLook? look = null) =>
        new() { Name = "Wool Cloak", Slot = CosmeticSlot.Cloak, Look = look ?? new WornLook { Model = Cape } };

    private static ArmorBlock Armor(ArmorStats? stats = null) =>
        new() { Name = "Warm Cloak", Slot = ArmorSlot.Cloak, Look = new WornLook { Model = Cape }, Stats = stats ?? new ArmorStats() };

    private JsonObject Lower<T>(T block, ModBlocks? mod = null) where T : class, IBlock => Compiler.Lower(mod ?? Mod(), "cloak", block).Low.Json;
    private static JsonNode Item(JsonObject j) => Assert.Single(j["items"]!.AsArray())!;
    private static uint IdOf(BlockHandle h) => BlockIds.Fnv(h.Guid);

    private List<CloakRuntime.Wanted> Wanted()
    {
        var list = new List<CloakRuntime.Wanted>();
        CloakRuntime.Collect(list);
        return list;
    }

    // ---- the item ----

    [Fact]
    public void Both_kinds_are_items_that_none_of_the_games_own_slots_takes()
    {
        Assert.Equal("Invalid", (string?)Item(Lower(Look()))["fields"]!["equipment.slot"]);
        Assert.Equal("Invalid", (string?)Item(Lower(Armor()))["fields"]!["equipment.slot"]);
    }

    [Fact]
    public void Json_and_csharp_say_the_same()
    {
        Assert.Equal(ItemCompileGoldenTests.Text(Lower(Look())), ItemCompileGoldenTests.Text(Lower(BlockJson.Parse<CosmeticBlock>(
            $$"""{ "name": "Wool Cloak", "slot": "cloak", "look": { "model": "{{Cape}}" } }"""))));
        Assert.Equal(ItemCompileGoldenTests.Text(Lower(Armor(new ArmorStats { Level = 5, Physical = 12 }))), ItemCompileGoldenTests.Text(Lower(BlockJson.Parse<ArmorBlock>(
            $$"""{ "name": "Warm Cloak", "slot": "cloak", "look": { "model": "{{Cape}}" }, "stats": { "level": 5, "physical": 12 } }"""))));
    }

    [Fact]
    public void A_late_tweak_cannot_make_it_a_ring_or_a_chest_piece()
    {
        var json = $$"""
            { "name": "Cloak", "slot": "cloak", "look": { "model": "{{Cape}}" }, "tweak": { "equipment.slot": "Armour_Ring", "maxStackSize": 1 } }
            """;
        foreach (var tweaked in new Func<ModBlocks, Lowered>[]
        {
            m => Compiler.Lower(m, "cloak", BlockJson.Parse<CosmeticBlock>(json)).Low,
            m => Compiler.Lower(m, "cloak", BlockJson.Parse<ArmorBlock>(json)).Low,
        })
        {
            var mod = Mod();
            var low = tweaked(mod);
            Assert.Null(low.Json["tweak"]!["equipment.slot"]);
            Assert.Equal(1, (int?)low.Json["tweak"]!["maxStackSize"]);
            low.RunAfterCommitForTests();
            Assert.Contains("tweak.equipment.slot", Assert.Single(mod.Warnings));
        }
    }

    // ---- the look ----

    [Fact]
    public void Its_look_is_a_part_in_kilns_place_with_its_fits_and_what_it_hides()
    {
        var mod = Mod();
        var cloak = Compiler.Define(mod, "cloak", Look(new WornLook { Model = Cape, Female = Lined, Hides = [BodyPart.Collar], Fits = Fit.Hood }));
        var part = Assert.Single(BodyPlaceCatalog.PartsOf(CloakSlots.Place));
        Assert.Equal((IdOf(cloak), "cloak", "Wool Cloak"), (part.Item, part.Block, part.Name));
        Assert.Equal([(0u, new Guid(Cape)), ((uint)Fit.Female, new Guid(Lined))], part.Def.Models.Select(m => (m.Fits, m.Model)));
        Assert.Equal((CloakSlots.Number, 1u << (int)BodyPart.Collar, (uint)Fit.Hood), (part.Def.Place, part.Def.Hides, part.Def.AddsFits));
        Assert.True(CloakSlots.IsCloak(new ItemId(part.Item)));
        Assert.NotNull(BodyPlaces.Find(CloakSlots.Place));
    }

    [Fact]
    public void The_starters_colours_do_not_tint_a_model_of_the_mods_own()
    {
        string? IsSet(JsonObject j) => Item(j)["fields"]!["itemColorCombinationSetup.isSet"]?.ToString().ToLowerInvariant();
        Assert.Equal("false", IsSet(Lower(Look())));
        Assert.Null(IsSet(Lower(Look(new WornLook { Like = "Vanity_TX_PactSun_Chest" }))));
        Assert.Equal("true", IsSet(Lower(Armor() with { Visual = new VisualBlock { Tint = "#204080" } })));
    }

    [Fact]
    public void Armor_takes_its_look_from_look_its_set_or_what_its_visual_is_like_and_needs_one()
    {
        var set = new ArmorSet { Cloak = new WornLook { Model = Cape } };
        string? Model(ArmorBlock a) => (string?)Lower(a)["worn"]!["model"];
        Assert.Equal(Cape, Model(new ArmorBlock { Name = "C", Slot = ArmorSlot.Cloak, Set = set }));
        var like = Lower(new ArmorBlock { Name = "C", Slot = ArmorSlot.Cloak, Visual = new VisualBlock { Like = "Vanity_TX_PactSun_Chest" } });
        Assert.Equal("Vanity_TX_PactSun_Chest", (string?)like["worn"]!["like"]);
        var e = Assert.Throws<BlockError>(() => Lower(new ArmorBlock { Name = "C", Slot = ArmorSlot.Cloak }));
        Assert.Equal("look", e.Field);
        Assert.Throws<BlockError>(() => Lower(new ArmorBlock { Name = "C", Slot = ArmorSlot.Cloak, Set = ArmorSet.Warrior }));
    }

    [Fact]
    public void A_shared_sets_named_cloak_uses_the_authors_look_unless_the_wearer_has_its_own()
    {
        var provider = AffixBlockFace.TheBlocks.ModFor("cloak-author", () => 2);
        var author = Mod(provider.Id);
        try
        {
            provider.Handles["cape"] = Compiler.Lower(author, "cape", new WornLook { Model = Cape }).Handle;
            provider.Handles["shared"] = Compiler.Lower(author, "shared", new ArmorSet { Cloak = "cape" }).Handle;
            var piece = BlockJson.Parse<ArmorBlock>("""{"name":"C","slot":"cloak","set":"cloak-author:shared"}""");
            var consumer = Mod();
            Assert.Equal(Cape, (string?)Lower(piece, consumer)["worn"]!["model"]);
            consumer.Handles["cape"] = Compiler.Lower(consumer, "cape", new WornLook { Model = Lined }).Handle;
            Assert.Equal(Lined, (string?)Lower(piece, consumer)["worn"]!["model"]);
        }
        finally { provider.Reset(); }
    }

    [Fact]
    public void A_model_of_its_own_asks_for_the_mod_on_players_games_and_a_games_look_does_not()
    {
        Assert.Contains("clients", Assert.Throws<BlockError>(() => Lower(Look(), Mod(clients: "kiln"))).Message);
        Lower(Look(new WornLook { Like = "Vanity_TX_PactSun_Chest" }), Mod(clients: "kiln"));
    }

    // ---- what it gives ----

    [Fact]
    public void Every_bonus_of_a_cloak_changes_an_attribute_by_what_its_item_config_would()
    {
        foreach (var bonus in EquipBonus.Values)
        {
            Assert.NotEmpty(bonus.Attributes);
            foreach (var attribute in bonus.Attributes)
                Assert.True(bonus.Whole == Stat.Of(attribute).Whole, $"{bonus.Key}: {attribute}");
        }
    }

    [Fact]
    public void Armour_bonuses_and_a_mods_attribute_add_up_by_attribute()
    {
        var own = new Stat("cloak-test-warmth", new Guid("66dd6173-641d-4d29-83ec-f65a7c719839"));
        var gives = Compiler.CloakStats(new ArmorStats
        {
            Physical = 10, Magical = 4, Resist = new ArmorResist { Cut = 3, Shroud = 2 },
            Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.PhysicalArmor] = 5, [EquipBonus.Health] = 60, [EquipBonus.SprintSpeed] = 0.125, [EquipBonus.Mana] = 0 },
        }, new Dictionary<Stat, double> { [own] = 0.2 });
        double Of(AttributeId a) => gives.GetValueOrDefault(Stat.Of(a));
        Assert.Equal((15, 4, 3, 2), (Of(GameAttributes.ArmorPoints_Physical_Adder), Of(GameAttributes.ArmorPoints_Magical_Adder),
            Of(GameAttributes.ArmorPoints_Cut_Adder), Of(GameAttributes.ArmorPoints_Fog_Adder)));
        Assert.Equal((60, 1.0), (Of(GameAttributes.Health_Max_Adder), Of(GameAttributes.Movement_Sprint)));
        Assert.Equal(0.2, gives[own]);
        Assert.Equal(7, gives.Count);   // a 0 is nothing to add
    }

    [Fact]
    public void Stats_and_hits_are_one_program_on_the_wearer_and_not_the_games_equipment_program()
    {
        var mod = Mod();
        var warm = Compiler.Define(mod, "warm", Armor(new ArmorStats { Physical = 10 }));
        var plain = Compiler.Define(mod, "plain", Look());
        _game.Wearers.AddRange([(Ann, Copy, IdOf(warm)), (Ben, default, IdOf(plain)), (new(9), default, 12345)]);
        var runs = Assert.Single(Wanted());
        Assert.Equal((Ann, IdOf(warm)), (runs.Wearer, runs.Key.Item));
        Assert.True(CloakRuntime.IsArmor(IdOf(warm)));
        Assert.False(CloakRuntime.IsArmor(IdOf(plain)));
        Assert.Contains(runs.Program, mod.Programs.Keys);
        Assert.False(BlockRuntime.WeaponsNow().ContainsKey(IdOf(warm)));   // a weapon's program would also run while it is held
    }

    [Fact]
    public void Nobody_with_a_cloak_with_stats_nobody_pays()
    {
        Compiler.Define(Mod(), "plain", Look());
        Assert.False(CloakRuntime.Any);
        Assert.Empty(Wanted());
        Assert.Equal(0, _game.Reads);
    }

    // ---- perks ----

    private static PerkBlock Perk => new() { Name = "Snug", Modifies = { [Stat.MaxHealth] = 5 } };

    [Fact]
    public void Without_perks_it_has_no_enhancement_slots_and_never_the_starters_perks()
    {
        Assert.Equal(["none", "none", "none", "none", "none"], Perks(Lower(Armor(new ArmorStats { Rarity = Rarity.Epic }))));
        var mod = Mod();
        mod.Handles["snug"] = Compiler.Lower(mod, "snug", Perk).Handle;
        var one = Lower(Armor() with { Perks = ["snug"] }, mod);
        Assert.Equal([null, "none", "none", "none", "none"], Perks(one));
        Assert.Equal($"{ModId}.snug", (string?)one["itemDataRules"]!["perkReferences[0]"]);
        Assert.Throws<BlockError>(() => Lower(Armor(new ArmorStats { Rarity = Rarity.Rare }) with { Perks = ["snug"] }, mod));

        static string?[] Perks(JsonObject j) => j["itemParts"]!["perks"]!.AsArray().Select(n => (string?)n).ToArray();
    }

    [Fact]
    public void An_unlocked_perk_of_a_mod_acts_and_the_same_one_twice_acts_twice()
    {
        var mod = Mod();
        Compiler.Define(mod, "snug", Perk);
        var cloak = Compiler.Define(mod, "cloak", Armor() with { Perks = ["snug"] });
        _game.Wearers.Add((Ann, Copy, IdOf(cloak)));
        Assert.Empty(Wanted());          // locked, and the cloak itself gives nothing
        _game.Perks.AddRange([(0, $"{ModId}.snug"), (1, $"{ModId}.snug"), (2, "Perk_Of_The_Game")]);
        var runs = Wanted();
        Assert.Equal(2, runs.Count);
        Assert.Equal(runs[0].Program, runs[1].Program);
        Assert.NotEqual(runs[0].Key, runs[1].Key);
    }

    [Fact]
    public void A_perk_of_the_game_is_told_to_do_nothing_on_a_cloak()
    {
        var mod = Mod();
        Compiler.Lower(mod, "cloak", Armor() with { Perks = ["perk_damage_ice"] }).Low.RunAfterCommitForTests();
        Assert.Contains("perks[0]", Assert.Single(mod.Warnings));
    }

    [Fact]
    public void A_reloaded_cloak_replaces_the_running_bonus_even_between_two_equipment_passes()
    {
        var mod = Mod();
        var original = Compiler.Define(mod, "coat", Armor(new ArmorStats { Physical = 10 }));
        _game.Wearers.Add((Ann, Copy, IdOf(original)));
        var old = Assert.Single(Wanted());
        CloakRuntime.Pump();
        mod.Reset();
        var newer = Compiler.Define(Mod(), "coat", Armor(new ArmorStats { Physical = 20 }));
        Assert.Equal(IdOf(original), IdOf(newer));
        Assert.NotEqual(old.Key, Assert.Single(Wanted()).Key);
        CloakRuntime.Pump();
        CloakRuntime.Pump();
        Assert.Equal(["start 7 101", "end 101", "start 7 102"], _game.Calls);
    }

    [Fact]
    public void A_failed_removal_is_retried_before_replacement_and_after_the_last_mod_goes()
    {
        var mod = Mod();
        var coat = IdOf(Compiler.Define(mod, "first", Armor(new ArmorStats { Physical = 10 })));
        var cape = IdOf(Compiler.Define(mod, "second", Armor(new ArmorStats { Magical = 3 })));
        _game.Wearers.AddRange([(Ann, Copy, coat), (Ben, default, cape)]);
        CloakRuntime.Pump();
        _game.Wearers[0] = (Ann, default, cape);
        _game.RefuseEnd = true;
        CloakRuntime.Pump();
        Assert.Equal(["start 7 101", "start 8 102", "end 101"], _game.Calls);
        _game.RefuseEnd = false;
        CloakRuntime.Pump();
        Assert.Equal(["end 101", "start 7 103"], _game.Calls.Skip(3));
        mod.Reset();
        Assert.False(CloakRuntime.IsArmor(cape));
        _game.RefuseEnd = true;
        CloakRuntime.Pump();
        Assert.Equal(2, _game.Live.Count);
        _game.RefuseEnd = false;
        CloakRuntime.Pump();
        Assert.Empty(_game.Live);
    }

    [Fact]
    public void A_reused_player_or_helper_id_is_never_the_target_of_shutdown()
    {
        var coat = IdOf(Compiler.Define(Mod(), "coat", Armor(new ArmorStats { Physical = 10 })));
        _game.Wearers.Add((Ann, Copy, coat));
        CloakRuntime.Pump();
        _game.Session++;
        CloakRuntime.Pump();
        Assert.Single(_game.Calls);
        _game.Live[new(101)] = new(new(101), 10);
        CloakRuntime.Pump();
        Assert.Equal(["start 7 101", "start 7 102"], _game.Calls);
        _game.Wearers.Clear();
        CloakRuntime.Pump();
        Assert.Equal("end 102", _game.Calls.Last());
        Assert.Equal(new EntityId(101), Assert.Single(_game.Live).Key);
    }

    [Fact]
    public void A_program_needs_a_way_to_end_and_a_stamp_and_cannot_cross_worlds()
    {
        var coat = IdOf(Compiler.Define(Mod(), "coat", Armor(new ArmorStats { Physical = 10 })));
        _game.Wearers.Add((Ann, Copy, coat));
        _game.CanEnd = false;
        CloakRuntime.Pump();
        Assert.Empty(_game.Calls);
        _game.CanEnd = true;
        _game.NoStamp = true;
        CloakRuntime.Pump();
        Assert.Empty(_game.Live);
        _game.NoStamp = false;
        CloakRuntime.Pump();
        CloakRuntime.ResetWorld();
        _game.Live.Clear();
        CloakRuntime.Pump();
        Assert.Equal(["start 7 101", "end 101", "start 7 102", "start 7 103"], _game.Calls);
    }

    // ---- the mod goes ----

    [Fact]
    public void The_mod_takes_its_cloaks_their_parts_and_their_programs_along_and_leaves_another_mods()
    {
        var (mine, other) = (Mod(), Mod("other-cloaks"));
        var a = Compiler.Define(mine, "a", Armor(new ArmorStats { Physical = 1 }));
        var b = Compiler.Define(other, "b", Armor(new ArmorStats { Physical = 1 }));
        _game.Wearers.AddRange([(Ann, default, IdOf(a)), (Ben, default, IdOf(b))]);
        Assert.Equal(2, Wanted().Count);
        mine.Reset();
        Assert.Equal(Ben, Assert.Single(Wanted()).Wearer);
        Assert.False(CloakSlots.IsCloak(new ItemId(IdOf(a))));
        Assert.True(CloakSlots.IsCloak(new ItemId(IdOf(b))));
        Assert.Equal("b", Assert.Single(BodyPlaceCatalog.PartsOf(CloakSlots.Place)).Block);
        other.Reset();
        Assert.False(CloakRuntime.Any);
        Assert.Null(BodyPlaces.Find(CloakSlots.Place));
    }
}

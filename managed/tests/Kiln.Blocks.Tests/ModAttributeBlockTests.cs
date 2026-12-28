// SPDX-License-Identifier: MIT
// Mods' own attributes in blocks (since 0.2.0-dev.32.37): Stat.Of and EquipBonus.Of name the attribute by its slot's GUID, so
// the game's own applyAttributeValue / revertApplyAttributeValue pair grants it (kiln.combat.modattr answers those calls for
// mod ids); JSON names it by key; a gear block's mod attribute bonus is the item's data (kiln.combat's item table under the mod's
// owner, lane modattr-equip), no program and no equipment config, as the items registry's item.Bonus on any item is; its tooltip
// line reads "+15% Spell Echo".
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("modattr")]
public sealed class ModAttributeBlockTests : IDisposable
{
    private const string Mod = "attr-blocks-test";
    private readonly ModAttribute _echo, _rage;

    public ModAttributeBlockTests()
    {
        ModAttributeRegistry.ResetForTests();
        _echo = Attributes.Define("spell-echo", new() { DisplayName = "Spell Echo", Format = AttributeFormat.Percent, Max = 1 });
        _rage = Attributes.Define("rage", new() { Format = AttributeFormat.Points });
    }

    public void Dispose() => ModAttributeRegistry.ResetForTests();

    private static string Listing(ModBlocks mod) => string.Join("\n", mod.Programs.Values.Select(p => p.Listing));

    // the GUID's 16 bytes in a program's variables (as the game stores an AttributeReference)
    private static bool Holds(ModBlocks mod, Guid g) =>
        mod.Programs.Values.Any(p => p.Blob.AsSpan().IndexOf(g.ToByteArray()) >= 0);

    [Fact]
    public void Stat_Of_names_the_slot_a_modifier_changes()
    {
        var s = Stat.Of(_echo);
        Assert.Equal("kiln:spell-echo", s.Key);
        Assert.Equal(_echo.Guid, s.Attribute);  // the attribute itself: a modifier of it goes to the Adder
        Assert.False(s.Whole);
        Assert.False(s.Subtract);
        Assert.Equal(s, Stat.Of(_echo, ModAttributeSlot.Adder));
        var b = Stat.Of(_rage, ModAttributeSlot.Base);
        Assert.Equal("kiln:rage:base", b.Key);
        Assert.Equal(_rage.GuidOf(ModAttributeSlot.Base), b.Attribute);
        Assert.True(b.Whole);
        Assert.False(Stat.Of(_rage, ModAttributeSlot.Multiplier).Whole);  // a multiplier is a share
        Assert.Throws<ArgumentNullException>(() => Stat.Of((ModAttribute)null!));
        // attr-core's Stat names and units: the attribute's own name and format
        Assert.Equal("Spell Echo", s.DisplayName);
        Assert.Equal("+15%", s.DisplayChange(0.15));
        Assert.Equal("Rage (Base)", b.DisplayName);
        Assert.Equal("+3", b.DisplayChange(3));
        Assert.Equal("+10%", Stat.Of(_rage, ModAttributeSlot.Multiplier).DisplayChange(0.1));
    }

    [Fact]
    public void JSON_names_a_mod_attribute_by_its_key()
    {
        var perk = JsonSerializer.Deserialize<PerkBlock>("""{ "name": "Echoing", "modifies": { "kiln:spell-echo": 0.15, "kiln:rage:base": 3 } }""", BlockJson.SharedOptions)!;
        Assert.Equal(0.15, perk.Modifies[Stat.Of(_echo)]);
        Assert.Equal(3, perk.Modifies[Stat.Of(_rage, ModAttributeSlot.Base)]);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PerkBlock>("""{ "name": "X", "modifies": { "kiln:Not A Name": 1 } }""", BlockJson.SharedOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PerkBlock>("""{ "name": "X", "modifies": { "kiln:rage:wrong": 1 } }""", BlockJson.SharedOptions));
        var armor = JsonSerializer.Deserialize<ArmorBlock>("""{ "name": "Ring", "slot": "ring", "stats": { "bonus": { "mana": 25, "kiln:spell-echo": 0.1 } } }""", BlockJson.SharedOptions)!;
        Assert.Equal(0.1, armor.Stats!.Inline!.Bonus![EquipBonus.Of(_echo)]);
    }

    [Fact]
    public void A_data_file_names_an_attribute_its_mod_s_code_defines_later()
    {
        // data files are read before mod code runs: the key alone gives the ids the later Define has
        ModAttributeKeys.Check();
        var perk = JsonSerializer.Deserialize<PerkBlock>("""{ "name": "Warding", "modifies": { "kiln:ward": 2, "kiln:ward:multiplier": 0.1 } }""", BlockJson.SharedOptions)!;
        var armor = JsonSerializer.Deserialize<ArmorBlock>("""{ "name": "Ring", "slot": "ring", "stats": { "bonus": { "kiln:ward": 1, "kiln:typo-ward": 1 } } }""", BlockJson.SharedOptions)!;
        var ward = Attributes.Define("ward", new() { DisplayName = "Ward" });
        var stats = perk.Modifies.Keys.ToList();
        Assert.Contains(stats, x => x.Key == "kiln:ward" && x.Attribute == Stat.Of(ward).Attribute);
        Assert.Contains(stats, x => x.Key == "kiln:ward:multiplier" && x.Attribute == ward.GuidOf(ModAttributeSlot.Multiplier));
        var bonus = armor.Stats!.Inline!.Bonus!.Keys.Single(b => b.Key == "kiln:ward");
        Assert.Equal(Stat.Of(ward).Attribute, bonus.Attribute);
        // the tooltip line names it once it is defined
        Assert.Equal("+1 Ward", new ModAttributeBonus(bonus.Attribute, 1).Text);
        // once the mods are in, a key no mod defines is reported (it grants nothing)
        Assert.Equal(new[] { "kiln:typo-ward" }, ModAttributeKeys.Check());
    }

    [Fact]
    public void Unknown_keys_are_reported_after_twenty_seconds_not_a_count_of_steps()
    {
        ModAttributeKeys.Check();
        const string json = """{ "name": "Late", "modifies": { "kiln:typo-late": 1 } }""";
        JsonSerializer.Deserialize<PerkBlock>(json, BlockJson.SharedOptions);
        for (var i = 0; i < 1000; i++) ModAttributeKeys.Step(1.0 / 60);  // under 17 s at 60 steps a second
        Assert.Equal(new[] { "kiln:typo-late" }, ModAttributeKeys.Check());
        JsonSerializer.Deserialize<PerkBlock>(json, BlockJson.SharedOptions);
        for (var i = 0; i < 1300; i++) ModAttributeKeys.Step(1.0 / 60);  // over 21 s: checked and done with
        Assert.Empty(ModAttributeKeys.Check());
    }

    [Fact]
    public void EquipBonus_Of_carries_the_attribute_and_no_config()
    {
        var b = EquipBonus.Of(_echo);
        Assert.Equal("kiln:spell-echo", b.Key);
        Assert.Equal("", b.Config);
        Assert.Equal(_echo.Guid, b.Attribute);
        Assert.Equal(Guid.Empty, EquipBonus.Health.Attribute);
        Assert.Equal("Percentage", b.Format);
        Assert.Equal("Normal", EquipBonus.Of(_rage).Format);
    }

    [Fact]
    public void A_perk_grants_it_with_the_game_s_own_modifier_pair()
    {
        var mod = new ModBlocks(Mod, 1) { ManifestClients = "mod" };
        Compiler.Lower(mod, "echoing", new PerkBlock { Name = "Echoing", Modifies = { [Stat.Of(_echo)] = 0.15 } });
        var listing = Listing(mod);
        Assert.Contains("applyAttributeValue(", listing);
        Assert.True(Holds(mod, _echo.Guid), listing);
    }

    // the bonus the block's commit gives kiln.combat's item table (GearRuntime.AddModBonuses): (owner, item, attribute, value)
    private static List<(ulong Owner, uint Item, uint Attribute, double Value)> Committed(ModBlocks mod, string key, IBlock block, out JsonObject json)
    {
        var set = new List<(ulong, uint, uint, double)>();
        var was = (GearRuntime.SetModBonus, GearRuntime.ClearModBonuses);
        try
        {
            GearRuntime.SetModBonus = (o, i, a, v) => set.Add((o, i, a, v));
            var low = Compiler.Lower(mod, key, block).Low;
            low.RunAfterCommitForTests();
            json = low.Json;
        }
        finally { (GearRuntime.SetModBonus, GearRuntime.ClearModBonuses) = was; }
        return set;
    }

    [Fact]
    public void Armour_with_a_mod_attribute_bonus_carries_it_as_data_and_keeps_its_game_bonuses()
    {
        var mod = new ModBlocks(Mod, 77) { ManifestClients = "mod" };
        var set = Committed(mod, "ring", new ArmorBlock
        {
            Name = "Echo Ring",
            Slot = ArmorSlot.Ring,
            Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Mana] = 25, [EquipBonus.Of(_echo)] = 0.15 } },
        }, out var j);
        var text = j.ToJsonString();
        Assert.Contains("impactValues.0xcdfaf8a5", text);       // the game's mana bonus is still its config
        Assert.DoesNotContain("\"impactValues.\"", text);         // the mod's has none
        Assert.Null(j["onHitProgram"]);                          // and no program: it is the item's data
        Assert.DoesNotContain("applyAttributeValue(", Listing(mod));
        Assert.Equal(0.15, (double)j["modBonuses"]![$"0x{_echo.Id.Value:x8}"]!);
        var (owner, item, attribute, value) = Assert.Single(set);
        Assert.Equal(77ul, owner);                               // the mod's owner: its unload takes it back
        Assert.Equal(_echo.Id.Value, attribute);
        Assert.Equal(0.15, value);
        Assert.NotEqual(0u, item);
        Assert.Contains(item, mod.ModBonusItems);
    }

    // a weapon's bonus (WeaponStats.Bonus, the shared Bonuses()) routes a mod attribute the same way: the item's data, no empty config,
    // its game bonuses still configs with their rows
    [Fact]
    public void A_weapon_with_a_mod_attribute_bonus_carries_it_as_data_and_keeps_its_game_bonuses()
    {
        var mod = new ModBlocks(Mod, 78) { ManifestClients = "mod" };
        var set = Committed(mod, "echo-sword", new WeaponBlock
        {
            Name = "Echo Sword", Class = WeaponClass.Sword,
            Stats = new WeaponStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.CritChanceMelee] = 0.08, [EquipBonus.Of(_echo)] = 0.1, [EquipBonus.Of(_rage, ModAttributeSlot.Base)] = 2 } },
        }, out var j);
        var text = j.ToJsonString();
        Assert.Contains("impactValues.0x7a1297c6", text);
        Assert.DoesNotContain("\"impactValues.\"", text);
        Assert.Null(j["onHitProgram"]);
        Assert.Equal(2, set.Count);
        Assert.Contains(set, x => x.Attribute == _echo.Id.Value && x.Value == 0.1);
        Assert.Contains(set, x => x.Attribute == _rage.IdOf(ModAttributeSlot.Base).Value && x.Value == 2);   // a slot's bonus by the slot's id
        Assert.DoesNotContain(_echo.Guid.ToString(), j["rowMerge"]?.ToJsonString() ?? "");   // no tooltip row: the line is Kiln's
    }

    [Fact]
    public void A_spell_with_a_mod_attribute_bonus_carries_it_as_data_and_names_no_equipment_impact()
    {
        // spells-registry-builder + modattr-equip: a spell's mod attribute bonus is the item's data, applied while the spell is in its slot
        // (the game's own activation, itemInstance.itemId, as for arrows); the equipment impact is only for the game's configs
        var mod = new ModBlocks(Mod, 84) { ManifestClients = "mod" };
        var set = Committed(mod, "echo-spell", new SpellBlock
        {
            Name = "Echo Spell", Cast = new CastBlock { ManaCost = 5 },
            Delivery = new ProjectileBlock { Speed = 40, OnHit = [new EffectBlock { Damage = Damage.Fire(10) }] },
            Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(_rage)] = 3 },
        }, out var j);
        Assert.DoesNotContain("revertApplyAttributeValue(", Listing(mod));   // no worn program grants it
        var one = Assert.Single(set);
        Assert.Equal((_rage.Id.Value, 3.0), (one.Attribute, one.Value));
        Assert.False(j["items"]![0]!["refs"]!.AsObject().ContainsKey("equipment.impactEntity"), "no game config: no equipment impact");
    }

    [Fact]
    public void A_wand_with_a_mod_attribute_bonus_carries_it_as_data()
    {
        var mod = new ModBlocks(Mod, 79) { ManifestClients = "mod" };
        var set = Committed(mod, "echo-wand", new WandBlock
        {
            Name = "Echo Wand",
            Stats = new WeaponStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(_rage)] = 3 } },
            Primary = new WandAttack { Cast = new CastBlock { ManaCost = 5 }, Delivery = new ProjectileBlock { Speed = 40, OnHit = [new EffectBlock { Damage = Damage.Fire(10) }] } },
        }, out var j);
        Assert.DoesNotContain("\"impactValues.\"", j.ToJsonString());
        Assert.Null(j["onHitProgram"]);                          // no OnHit of its own: no program follows the wielder
        Assert.DoesNotContain("revertApplyAttributeValue(", Listing(mod));
        var one = Assert.Single(set);
        Assert.Equal((_rage.Id.Value, 3.0), (one.Attribute, one.Value));
    }

    // review of lane modattr-equip: a weapon with an OnHit and a mod attribute bonus keeps its wielder program for the OnHit only (no
    // grant of the attribute in it: the bonus is the item's data); armour with OnHitTaken the same
    [Fact]
    public void A_gear_block_with_an_on_hit_and_a_bonus_keeps_its_program_for_the_hit_only()
    {
        var mod = new ModBlocks(Mod, 82) { ManifestClients = "mod" };
        var set = Committed(mod, "echo-hit-sword", new WeaponBlock
        {
            Name = "Echo Hit Sword", Class = WeaponClass.Sword,
            Stats = new WeaponStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(_echo)] = 0.2 } },
            OnHit = [new EffectBlock { Damage = Damage.Fire(5) }],
        }, out var j);
        Assert.NotNull(j["onHitProgram"]);                       // the OnHit's program
        var listing = Listing(mod);
        Assert.DoesNotContain("applyAttributeValue(", listing);   // nothing of the attribute in it
        Assert.False(Holds(mod, _echo.Guid), listing);
        Assert.Equal((_echo.Id.Value, 0.2), (Assert.Single(set).Attribute, Assert.Single(set).Value));
        var armorMod = new ModBlocks(Mod, 83) { ManifestClients = "mod" };
        var armorSet = Committed(armorMod, "echo-thorn-chest", new ArmorBlock
        {
            Name = "Echo Thorn Chest", Slot = ArmorSlot.Chest,
            Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(_rage, ModAttributeSlot.Base)] = 2 } },
            OnHitTaken = [new EffectBlock { Damage = Damage.Fire(1) }],
        }, out var aj);
        Assert.NotNull(aj["onHitProgram"]);
        Assert.False(Holds(armorMod, _rage.GuidOf(ModAttributeSlot.Base)), Listing(armorMod));
        Assert.Equal(_rage.IdOf(ModAttributeSlot.Base).Value, Assert.Single(armorSet).Attribute);
    }

    [Fact]
    public void A_mod_s_unload_takes_its_own_bonuses_back()
    {
        var mod = new ModBlocks(Mod, 80) { ManifestClients = "mod" };
        var other = new ModBlocks("other-mod", 81) { ManifestClients = "mod" };
        var cleared = new List<ulong>();
        var was = (GearRuntime.SetModBonus, GearRuntime.ClearModBonuses);
        try
        {
            GearRuntime.SetModBonus = (_, _, _, _) => { };
            GearRuntime.ClearModBonuses = cleared.Add;
            GearRuntime.AddModBonuses(mod, 0x1234, [(_echo.Id.Value, 0.1)]);
            GearRuntime.Forget(mod);
            GearRuntime.Forget(other);   // a mod that gave none clears nothing
            Assert.Equal(new[] { 80ul }, cleared);
            Assert.Empty(mod.ModBonusItems);
        }
        finally { (GearRuntime.SetModBonus, GearRuntime.ClearModBonuses) = was; }
    }

    // the items registry gives a mod attribute to any item, the game's own included: the item's configs key of the attribute's id
    // (Kiln's value), set or added (adds stack), never an empty config
    [Fact]
    public void The_items_registry_gives_a_mod_attribute_to_any_item()
    {
        var cells = new KeyCells();
        var item = new Kiln.Registry.ItemEntry(new Kiln.Registry.RegistryId("game:weapon_t1_1h_sword_01"), cells);
        item.Bonus(EquipBonus.Of(_echo), 0.1);
        item.AddBonus(EquipBonus.Of(_echo), 0.05);
        item.Bonus(EquipBonus.Of(_rage, ModAttributeSlot.Base), 2);
        item.AddBonus(EquipBonus.Of(_rage, ModAttributeSlot.Adder), 1);   // the Adder is the value's own key
        item.Bonus(EquipBonus.Health, 30);                                 // a game config: its hex key, as before
        // review of lane modattr-equip: a mod attribute's bonus is written by the attribute's key, as a data pack names it (the native
        // side then knows it is a mod attribute's and refuses one whose id a game config shares); its id's place reads it back
        Assert.Equal(new[]
        {
            $"set kiln:spell-echo (0x{_echo.Id.Value:x8}) = 0.1", $"add kiln:spell-echo (0x{_echo.Id.Value:x8}) + 0.05",
            $"set kiln:rage:base (0x{_rage.IdOf(ModAttributeSlot.Base).Value:x8}) = 2", $"add kiln:rage (0x{_rage.Id.Value:x8}) + 1",
            "set 0x9d74c0c0 = 30",
        }, cells.Edits);
        Assert.Equal(_echo.Id.Value, EquipBonusRegistry.KeyOf(EquipBonus.Of(_echo)));
        Assert.Equal(0x9d74c0c0u, EquipBonusRegistry.KeyOf(EquipBonus.Health));
        Assert.Throws<ArgumentException>(() => item.Bonus(EquipBonus.Of(_rage), 1.5));   // a whole attribute: no fraction
        Assert.Throws<ArgumentException>(() => item.AddBonus(EquipBonus.Of(_echo), double.NaN));
    }

    private sealed class KeyCells : Kiln.Registry.IRegistryCells
    {
        public readonly List<string> Edits = new();
        public bool TryGet(int field, int index, out object? value) { value = null; return false; }
        public void Set(int field, int index, object? value) => throw new InvalidOperationException("no write expected");
        public int Count(int listField) => 0;
        public void ListOp(int listField, Kiln.Registry.RegistryListOp op, IReadOnlyList<object?> values) { }
        public IReadOnlyList<Kiln.Registry.RegistryRawValue> MapCells(int mapField) => [];
        public void SetKey(int mapField, string key, object? value) =>
            Edits.Add($"set {key} = {Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)}");
        public void AddKey(int mapField, string key, double amount) =>
            Edits.Add($"add {key} + {amount.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        public void SetModKey(int mapField, string key, string modKey, double value, bool add) =>
            Edits.Add($"{(add ? "add" : "set")} {modKey} ({key}) {(add ? "+" : "=")} {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
    }

    [Fact]
    public void A_whole_attribute_refuses_a_fraction()
    {
        var mod = new ModBlocks(Mod, 1) { ManifestClients = "mod" };
        Assert.Throws<BlockError>(() => Compiler.Lower(mod, "ring", new ArmorBlock
        {
            Name = "Rage Ring",
            Slot = ArmorSlot.Ring,
            Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(_rage)] = 1.5 } },
        }));
    }

    [Fact]
    public void The_tooltip_line_reads_as_the_attribute_shows()
    {
        Assert.Equal("+15% Spell Echo", new ModAttributeBonus(_echo.Id, 0.15).Text);
        Assert.Equal("-5% Spell Echo", new ModAttributeBonus(_echo.Id, -0.05).Text);
        Assert.Equal("+3 Rage", new ModAttributeBonus(_rage.Id, 3).Text);
        Assert.Equal("+20% Rage (base)", new ModAttributeBonus(_rage.IdOf(ModAttributeSlot.Multiplier), 0.2).Text);
        Assert.Equal("Spell Echo", new ModAttributeBonus(_echo.Id, 0.15).DisplayName);
        Assert.Equal(ModAttributeSlot.Base, new ModAttributeBonus(_rage.IdOf(ModAttributeSlot.Base), 1).Slot);
        Assert.Same(_echo, new ModAttributeBonus(_echo.Id, 0.15).ModAttribute);
    }
}

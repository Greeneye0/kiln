// Made by tools/docs-site/snippets.py from docs/kiln/services/attributes.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_attributes_1
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 52 "docs/kiln/services/attributes.md"
AttributeId crit = GameAttributes.CritChance_Adder_Melee;     // every attribute by its debug name
uint id = GameAttributes.Ids.CritChance_Adder_Melee;           // 0xaca624c1, a constant (switch cases)
string guid = GameAttributes.Guids.CritChance_Adder_Melee;     // its GUID (a stand-in for the 142 without one)
AttributeId cost = AttributeId.Parse("ManaCostMod");           // a debug name, "0x8d19048a" or a GUID
AttributeId heal = new Guid("a45270b3-b791-4dd7-906c-d75ca03f3689");  // hashed as the game hashes it

Log.Info($"{crit.DisplayName}: {crit.Info!.Format}, group {crit.Info.Group}");   // "Melee Critical Strike Chance: Percent, group CritChance"
foreach (var a in GameAttributes.All.Where(x => x.OnClient)) Log.Info(a.ToString());
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 90 "docs/kiln/services/attributes.md"
var swift = Blocks.Define("swift", new StatusBlock
{
    Name = "Swift", Seconds = 30,
    Modifies =
    {
        [Stat.Of(GameAttributes.Movement_SwimRun)] = 1.0,      // +1 m/s swimming (no premade, no GUID in the game's data)
        [Stat.ManaCost] = -0.2,                                // spells 20% cheaper
        [Stat.DamageVsHollow] = 0.15,                          // 15% more damage against the Hollow
        [Stat.Of(GameAttributes.Stamina_RechargeTimeout)] = -200,  // stamina regenerates 0.2 s sooner (whole ms)
    },
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_3
{
    using static DocSnippets.docs_services_attributes_3.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
        public static EntityId creature => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 152 "docs/kiln/services/attributes.md"
// the server world's thread (a dedicated server or a host)
var crit = player.Attribute(GameAttributes.CritChance);          // AttributeValue?: the effective value, after formulas
Log.Info($"{crit}");                                              // "Critical Strike Chance: 12%"
var poise = AttributeValues.Read(creature, GameAttributes.Stamina)?.Value;   // creatures too
var many = AttributeValues.ReadMany(player.Entity, [GameAttributes.Strength, GameAttributes.Strength_Flame_Base]);
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_4
{
    using static DocSnippets.docs_services_attributes_4.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 175 "docs/kiln/services/attributes.md"
var sheet = player.Attributes();                       // PlayerAttributeSheet?: every row, any side
Log.Info($"{sheet!.CritChanceMelee}");                 // "Melee Critical Strike Chance: 6%"
double armour = sheet.PhysicalArmor.Value;             // the number, in game units
foreach (var row in sheet.RowsOf(AttributeTab.Damage)) Log.Info($"{row.Label} {row.DisplayValue}");
var raw = sheet.Field("healthReg");                    // any field of the component, as the game stores it
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_5
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 266 "docs/kiln/services/attributes.md"
// Kiln.Combat (namespace Kiln), when your mod loads
var echo = Attributes.Define("spell-echo", new()
{
    DisplayName = "Spell Echo",
    Description = "Chance for a spell's hit to land twice.",
    Format = AttributeFormat.Percent,       // 0.15 shows "15%"
    Max = 1,
});

// grant it: a perk, a status, a talent, an affix... (Kiln.Blocks)
var ring = Blocks.Define("echo-ring", new ArmorBlock
{
    Name = "Echo Ring", Slot = ArmorSlot.Ring,
    Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(echo)] = 0.15 } },
});
var focus = Blocks.Define("echo-focus", new StatusBlock { Name = "Focus", Seconds = 20, Modifies = { [Stat.Of(echo)] = 0.1 } });

// make it do something (server, on the game's job thread: cheap, no allocation)
if (Capabilities.Is("combat.damage_calc"))
    Combat.OnDamageCalculated((ref DamageCalculation h) =>
    {
        if (Random.Shared.NextDouble() < echo.Get(h.Attacker)) h.Amount *= 2;
    });
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_6
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 390 "docs/kiln/services/attributes.md"
var ward = Attributes.Define("ward", new()
{
    Format = AttributeFormat.Points, Min = 0,
    Formula = (in AttributeFormulaInput i) => i.Value + 2 * i.Get(GameAttributes.Constitution),
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_7
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 417 "docs/kiln/services/attributes.md"
var haste = Attributes.Define("haste", new() { Format = AttributeFormat.Share, Min = -0.5, Max = 2 });
Events.On<ModAttributeChangedEvent>(e =>
{
    if (e.Attribute != haste || !e.Entity.IsPlayer) return;
    ActionSpeed.Set(e.Entity, ActionKind.Staff, 1 + e.Value);
    ActionSpeed.Set(e.Entity, ActionKind.Wand, 1 + e.Value);
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_attributes_8
{
    using static DocSnippets.docs_services_attributes_8.Stubs;
    internal static class Stubs
    {
        public static ModAttribute echo => default!;
        public static Kiln.Registry.RegistryStage registry => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 467 "docs/kiln/services/attributes.md"
// the game's own items
registry.Alter(stage =>
{
    stage.Items["game:weapon_t1_1h_sword_01"].Bonus(EquipBonus.Of(echo), 0.1);        // sets it
    foreach (var chest in stage.Items.Select("game:armor_t2_*_chest"))
        chest.AddBonus(EquipBonus.Of(echo, ModAttributeSlot.Base), 1);                  // adds: another mod's add stacks
});

// a gear block of your own (weapons, wands, armour); JSON "bonus": { "mymod:spell-echo": 0.15 }
var ring = Blocks.Define("echo-ring", new ArmorBlock { Name = "Echo Ring", Slot = ArmorSlot.Ring,
    Stats = new ArmorStats { Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.Of(echo)] = 0.15 } } });
#line default
        }
    }
}

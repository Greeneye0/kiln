// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/items.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_items_1
{
    using static DocSnippets.docs_modding_registries_items_1.Stubs;
    internal static class Stubs
    {
        public static Kiln.Registry.RegistryStage registry => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 236 "docs/kiln/modding/registries/items.md"
var echo = Attributes.Define("spell-echo", new() { DisplayName = "Spell Echo", Format = AttributeFormat.Percent });
registry.Alter(stage =>
{
    stage.Items["game:weapon_t1_1h_sword_01"].Bonus(EquipBonus.Of(echo), 0.1);   // the game's sword: +10% Spell Echo in hand
    stage.Items["game:armor_t2_warrior_tank_chest"].AddBonus(EquipBonus.Of(echo), 0.05);  // adds to what other mods gave the chest
});
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_items_2
{
#line 300 "docs/kiln/modding/registries/items.md"
[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
public sealed class Stacks : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;                      // kiln.registry: the host's registry transport
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            stage.Items["game:material_t1_wood_logs"].MaxStack = 500;
            foreach (var weapon in stage.Items.Select("game:weapon_t1_*"))
                if (weapon.HasDamage) weapon.Power = weapon.Power * 2;
        });
        if (context.EntryPoint == RegistryEntryPoint.GameStart && Capabilities.Is("registry.items.add"))   // adding has its own row
            registry.Add(stage => stage.Items.AddLike(new("my-mod:stout_logs"), new("game:material_t1_wood_logs"), item => item.MaxStack = 100));
    }
}
#line default
}

namespace DocSnippets.docs_modding_registries_items_3
{
    using static DocSnippets.docs_modding_registries_items_3.Stubs;
    internal static class Stubs
    {
        public static Kiln.Registry.RegistryStage stage => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 322 "docs/kiln/modding/registries/items.md"
stage.Items["game:weapon_t5_1h_wand_01_ice"].Overcharge = 0.4;
stage.Items["game:weapon_t2_2h_bow_02"].DrawTime = 0.6;              // seconds; ChargeTime is the same value for staffs and spells
stage.Items["game:weapon_t1_2h_greatsword_01"].AttackSpeed = 1.25;   // 25 % faster swings (kiln.combat's action speed)
stage.Items["game:weapon_t1_2h_greatsword_01"].Configs.Set(0x7a1297c6, 0.08);  // any equipment bonus, added where it is missing
#line default
        }
    }
}

namespace DocSnippets.docs_modding_registries_items_4
{
    using static DocSnippets.docs_modding_registries_items_4.Stubs;
    internal static class Stubs
    {
        public static Kiln.Registry.RegistryStage stage => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 332 "docs/kiln/modding/registries/items.md"
if (Capabilities.Is("registry.items.add"))                                   // in Add, at GameStart
    stage.Items.AddLike(new("my-mod:frost_lance"), new("game:ammo_t1_spell_ice_bolt_lvl5"),
        new RegistryTexts { Name = new("Frost Lance") { ["de"] = "Frostlanze" }, Description = "A lance of ice." }, item => item.ManaCost = 20);
stage.Items.SetTexts("other-mod:*", new RegistryTexts { Name = new() { ["fr"] = "Lance de givre" } });   // in Alter or Final
#line default
        }
    }
}

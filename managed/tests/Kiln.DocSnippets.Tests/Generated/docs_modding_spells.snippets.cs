// Made by tools/docs-site/snippets.py from docs/kiln/modding/spells.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_spells_1
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 53 "docs/kiln/modding/spells.md"
var ember = Spells.Define("ember", new SpellBlock
{
    Name = "Ember", Level = 10,
    Cast = new CastBlock { ManaCost = 12, Animation = CastAnimation.Lob, ChargeSeconds = 1.5 },
    Delivery = new ProjectileBlock
    {
        Look = ProjectileLook.Fireball, Gravity = 0.5f,
        OnImpact = [new EffectBlock { Area = new AreaBlock { Radius = 3, Effects = [new EffectBlock { Damage = Damage.Fire(30) }] } }],
    },
    Perks = ["Perk_Mana_Cost_Mod_5"],
    Bonus = new Dictionary<EquipBonus, double> { [EquipBonus.MagicDamage] = 0.05 },
    Recipe = new RecipeBlock { Makes = 20, Needs = { ["Material_T1_Twigs"] = 2 } },
    Eternal = new EternalSpell { Level = 45, ManaCost = 20 },  // the starter eternal's five perks, legendary
});
// ember.Id: the spell's item id; ember.Eternal.Id: its twin's (ember.Eternal.RegistryId is "<mod>:ember-eternal")
#line default
        }
    }
}

namespace DocSnippets.docs_modding_spells_2
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 198 "docs/kiln/modding/spells.md"
Spells.Define("storm", new SpellBlock
{
    Name = "Storm", Level = 20,
    Cast = new CastBlock { ManaCost = 20, Animation = CastAnimation.Lob },
    Delivery = new ZoneBlock
    {
        Radius = 3, Seconds = 4, At = PlaceAt.Aim,
        OnStart = [new EffectBlock { Damage = Damage.Lightning(40) }],
        Effects = [new EffectBlock { Damage = Damage.Lightning(5) }],
    },
    Eternal = new EternalSpell
    {
        Level = 45,
        Damage = EternalDamage.Times(1.5),
        Cast = new EternalCast { ManaCost = EternalValue.Times(0.75), ChargeSeconds = 1.5 },
        Delivery = new Dictionary<string, EternalValue> { ["radius"] = EternalValue.Times(1.5), ["seconds"] = 6 },
        OnCast = [new EffectBlock { On = EffectOn.Caster, Restores = new RestoreBlock { Mana = 10 } }],
        OnHit = [new EffectBlock { Damage = Damage.Lightning(10) }],
    },
});
#line default
        }
    }
}

// Made by tools/docs-site/snippets.py from docs/kiln/services/combat.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_combat_2
{
    using static DocSnippets.docs_services_combat_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static EntityId creature => default!;
        public static WorldPosition tailPosition => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 138 "docs/kiln/services/combat.md"
if (!Capabilities.Is("kiln.combat")) return;
var bite = await Combat.DamageOfKind(player, 40, DamageType.Blunt, creature, new DamageOptions { Blockable = true });
if (bite.Blocked) { /* the shield took it: health unchanged */ }

// the tail comes down from behind: say where from
_ = await Combat.DamageOfKind(player, 40, DamageType.Blunt, creature,
    new DamageOptions { Blockable = true, BlockFrom = tailPosition });
#line default
        }
    }
}

namespace DocSnippets.docs_services_combat_10
{
    using static DocSnippets.docs_services_combat_10.Stubs;
    internal static class Stubs
    {
        public static HashSet<EntityId> barded => default!;
    }
    public sealed partial class Snippet : Mod
    {
#line 469 "docs/kiln/services/combat.md"
[Subscribe]
private void OnHurt(EntityHurtEvent e)
{
    if (e.TargetMaterial is { IsArmour: true } armour) Log.Info($"clang: {armour.DisplayName}");
    if (!barded.Contains(e.Target)) return;
    e.TargetMaterial = HitMaterial.PlateArmour;   // the sound and sparks every player gets
    e.Amount = e.Amount * 3 / 4;                  // what the armour does to the number is the mod's own
}
#line default
    }
}

namespace DocSnippets.docs_services_combat_12
{
    using static DocSnippets.docs_services_combat_12.Stubs;
    internal static class Stubs
    {
        public static EntityId rider => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 613 "docs/kiln/services/combat.md"
Events.On<EntityHurtEvent>(e =>
{
    if (e.Target != rider) return;
    e.Cancel();                  // every time, or the repeat lands
    if (e.IsRepeat) return;
    Log.Info($"one bite of {e.Amount} on the rider");   // once for the blow
});
#line default
        }
    }
}

namespace DocSnippets.docs_services_combat_21
{
    using static DocSnippets.docs_services_combat_21.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 1099 "docs/kiln/services/combat.md"
var greatsword = new WeaponCategory("GreatSword");
ComboHandover.Set(player, 0.75);                                  // 25% earlier Primary & Heavy combo hand-overs
ComboHandover.SetCategory(player, greatsword, 0.85, ComboHandoverTrigger.Primary);
double effective = ComboHandover.GetEffective(player, greatsword, ComboHandoverTrigger.Primary);
ComboHandover.Clear(player);                                      // restores this mod's values for that player
#line default
        }
    }
}

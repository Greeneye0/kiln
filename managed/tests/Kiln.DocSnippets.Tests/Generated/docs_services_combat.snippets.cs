// Made by tools/docs-site/snippets.py from docs/kiln/services/combat.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_combat_8
{
    using static DocSnippets.docs_services_combat_8.Stubs;
    internal static class Stubs
    {
        public static HashSet<EntityId> barded => default!;
    }
    public sealed partial class Snippet : Mod
    {
#line 411 "docs/kiln/services/combat.md"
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

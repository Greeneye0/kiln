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
#line 381 "docs/kiln/services/combat.md"
Events.On<EntityDamagedEvent>(e =>
{
    if (e.Attacks.HasFlag(AttackCategories.Magic) && e.OwnerPlayer == caster) spellDamage += e.Amount;
});
#line default
    }
}

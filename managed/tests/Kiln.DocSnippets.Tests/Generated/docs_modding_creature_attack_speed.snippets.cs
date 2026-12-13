// Made by tools/docs-site/snippets.py from docs/kiln/modding/creature-attack-speed.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_creature_attack_speed_1
{
    using Kiln;
#line 10 "docs/kiln/modding/creature-attack-speed.md"


public sealed class ChillMod : Mod
{
    // the one creature this mod has slowed (Kiln follows its body, so a new creature with the same id is not slowed)
    private EntityRef _chilled = EntityRef.None;

    [Subscribe]
    private void OnDamaged(EntityDamagedEvent e)
    {
        if (e.OwnerPlayer.IsNone || e.RootTarget.IsNone || e.RootTarget.IsPlayer) return;
        if (!Capabilities.Is("combat.creature_speed")) return;   // a joined client, or no server world: Reason says why
        var creature = new EntityRef(e.RootTarget, 0);
        if (!_chilled.IsNone && _chilled.Id != creature.Id) CreatureAttackSpeed.Clear(_chilled);
        CreatureAttackSpeed.Set(creature, 0.6);       // this mod's value; other mods' values multiply with it
        _chilled = creature;
    }

    public override void OnUnload()
    {
        // Kiln drops a mod's values when it unloads; clearing your own is still tidy (and what a "chill ends" does)
        if (!_chilled.IsNone) CreatureAttackSpeed.Clear(_chilled);
        _chilled = EntityRef.None;
    }
}
#line default
}

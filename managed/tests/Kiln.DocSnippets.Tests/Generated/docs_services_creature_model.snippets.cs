// Made by tools/docs-site/snippets.py from docs/kiln/services/creature-model.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_creature_model_1
{
    using Kiln;
#line 33 "docs/kiln/services/creature-model.md"


public sealed class BardingMod : Mod
{
    // one of this mod's cooked models; GameModelRef.Prop("<template name>") or Item(id) work as well
    private static readonly GameModelRef Barding = GameModelRef.Model(new Guid("c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e11"));

    // on the server or host: choose it (GameModelRef.None puts the creature's own look back)
    public bool Dress(EntityId horse)
    {
        if (!Capabilities.Is(CreatureModels.Capability)) return false;   // an unverified build: CreatureModels.Available is false
        var creature = Creatures.Of(horse);
        creature.Model = Barding;
        return true;
    }

    // on every game that draws: the armour is on now, so start its shine
    [Subscribe]
    private void OnModelChanged(CreatureModelChangedEvent e)
    {
        if (e.Now == Barding) Context.Log.Info($"barding drawn on {e.Entity}");
    }

    // for a creature you follow that came into view wearing it: ask until it is there
    public bool Wears(EntityId horse) =>
        Capabilities.Is(CreatureModels.Capability) && CreatureModels.TryGet(horse, out var look) &&
        look.State == CreatureModelState.Chosen && look.Model == Barding;
}
#line default
}

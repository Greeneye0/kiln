// Made by tools/docs-site/snippets.py from docs/kiln/services/prop-model.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_prop_model_1
{
    using Kiln;
#line 24 "docs/kiln/services/prop-model.md"


public sealed class LampMod : Mod
{
    // one of this mod's cooked models; GameModelRef.Prop("<template name>") or Item(id) work as well
    private static readonly GameModelRef Lit = GameModelRef.Model(new Guid("5b0f6a34-9d51-4e0e-8a53-2f0c6f3d7711"));

    // on the server or host: every player sees it, also those who come later
    public void Light(EntityId lamp, bool on)
    {
        if (!Capabilities.Is(PropModels.Capability)) return;
        PropModels.Set(lamp, on ? Lit : GameModelRef.None);
    }

    // on every game that draws: the other model is there now
    [Subscribe]
    private void OnModelChanged(PropModelChangedEvent e)
    {
        if (e.Now == Lit) Context.Log.Info($"{e.Entity} is lit");
    }
}
#line default
}

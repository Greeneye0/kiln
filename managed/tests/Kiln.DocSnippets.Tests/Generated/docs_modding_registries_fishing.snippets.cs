// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/fishing.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_fishing_1
{
    using Kiln.Registry;
#line 97 "docs/kiln/modding/registries/fishing.md"


[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
public sealed class EasierFishing : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;      // kiln.registry: the host's registry transport
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            foreach (var entry in stage.Fishing.Select())
            {
                if (entry.IsFish)                             // the 16 fish; boots and treasure stay as they are
                {
                    entry.CatchCountFactor = 3;               // three fish per catch
                    entry.Wait.Min = entry.Wait.Min / 2;      // a bite comes sooner
                    entry.Wait.Max = entry.Wait.Max / 2;
                    entry.BiteAttempts.Max = 2;
                }
                if (entry.Kind == FishingEntryKind.Spot)
                    entry.SpotRadius = 8;
            }
        });
    }
}
#line default
}

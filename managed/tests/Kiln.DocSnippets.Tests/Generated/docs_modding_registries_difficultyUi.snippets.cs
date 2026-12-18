// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/difficultyUi.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_difficultyUi_1
{
#line 91 "docs/kiln/modding/registries/difficultyUi.md"
[RegistryEntryPoints(RegistryEntryPoint.GameStart)]
public sealed class FinerSliders : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var menu = stage.DifficultyUi;
            menu.EnemyDamage.Replace([0.1, 0.25, 0.5, 1, 2, 4, 8]);
            menu.DayTime.Append(90);  // minutes
        });
    }
}
#line default
}

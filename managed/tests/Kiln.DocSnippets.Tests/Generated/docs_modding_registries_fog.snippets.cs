// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/fog.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_fog_1
{
#line 132 "docs/kiln/modding/registries/fog.md"
[RegistryEntryPoints(RegistryEntryPoint.GameStart)]
public sealed class ClearerAir : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var fog = stage.Fog;
            fog.CameraFade.Slope *= 0.5;
            fog.CameraFade.Offset *= 0.5;
            fog.Decorative.Density *= 0.5;
            fog.Weather.Rain = 0;
            fog.Barrier.Deadly = 0.8;
        });
    }
}
#line default
}

// Made by tools/docs-site/snippets.py from docs/kiln/modding/registries/movement.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_registries_movement_1
{
#line 82 "docs/kiln/modding/registries/movement.md"
[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
public sealed class Climber : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            var player = stage.Movement["game:1_player"];
            player.StepHeight.Voxels = 1.5;                         // now: also at WorldLoad
            player.FallDamage.Start = player.FallDamage.Start * 2;  // the value below this mod: 8 becomes 16
            player.FallDamage.Lethal = player.FallDamage.Lethal * 2;
            if (context.EntryPoint == RegistryEntryPoint.GameStart)
                player.Slope.Sliding = 60;                          // restart: GameStart only
        });
    }
}
#line default
}

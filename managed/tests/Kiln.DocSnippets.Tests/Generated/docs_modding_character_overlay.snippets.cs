// Made by tools/docs-site/snippets.py from docs/kiln/modding/character-overlay.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_character_overlay_1
{
    using static DocSnippets.docs_modding_character_overlay_1.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 15 "docs/kiln/modding/character-overlay.md"
if (Visuals.OverlayAvailable)
{
    Visuals.SetOverlay(player, new OverlayLayer
    {
        Key = "blood", Texture = "overlays/blood.png", Strength = 0.6f, FadeTime = 2, Cover = 0.85f, Roughness = 0.25f,
    });
    // later: wash it off over four seconds
    Visuals.ClearOverlay(player, "blood", fadeTime: 4);
}
#line default
        }
    }
}

namespace DocSnippets.docs_modding_character_overlay_2
{
    using static DocSnippets.docs_modding_character_overlay_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static int stage => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 33 "docs/kiln/modding/character-overlay.md"
if (!Visuals.OverlayAvailable) return;
float[] stages = [0f, 0.25f, 0.6f, 1f];  // clean, scratched, bloodied, drenched
if (stage == 0)
    Visuals.ClearOverlay(player, "blood", fadeTime: 4);
else
    Visuals.SetOverlay(player, new OverlayLayer
    {
        Key = "blood", Texture = "overlays/blood.png", Strength = stages[stage], FadeTime = 1.5f,
    });
#line default
        }
    }
}

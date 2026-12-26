// Made by tools/docs-site/snippets.py from docs/kiln/modding/vfx.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_vfx_2
{
    using static DocSnippets.docs_modding_vfx_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 70 "docs/kiln/modding/vfx.md"
var lantern = Blocks.Define("hip_lantern", new VfxBlock
{
    Particles = [
        new ParticleBlock { Burst = 1, Speed = 0, Lifetime = 30, Space = ParticleSpace.Local,
                            Model = GameModelRef.Prop("Prop_Lantern_01") },
        new ParticleBlock { Rate = 4, Duration = 30, Speed = 0.3f, Lifetime = 0.5f, Size = 0.04f, Color = "#ffbf70" }
    ]
});
var handle = Vfx.PlayOn(lantern, player, Slot.Pelvis, lifetime: TimeSpan.FromSeconds(30));
#line default
        }
    }
}

// Made by tools/docs-site/snippets.py from docs/kiln/modding/model-presentation.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_model_presentation_1
{
    using Kiln;
    using System.Numerics;
#line 50 "docs/kiln/modding/model-presentation.md"



public sealed class LanternRing : Mod
{
    private VfxBlockHandle? ring;

    public override void OnLoad()
    {
        ring = Blocks.Define("lantern_ring", new VfxBlock
        {
            Particles =
            [
                new ParticleBlock
                {
                    Burst = 3, Lifetime = 4f, Speed = 0f,
                    Model = GameModelRef.Prop("Prop_Lantern_01"),
                    FallbackTexture = "vfx/lantern.png",
                    Spin = 90f, SpinAxis = Vector3.UnitY,                                  // degrees per second, about the effect's up
                    Orbit = new ParticleOrbit(Vector3.UnitY, 1.5f, (60f, 120f)),          // 1.5 m out, each at its own speed
                    Alpha = Curve.Linear(1f, 0f),
                },
            ],
        });
    }

    [Command("lanterns", Description = "three lanterns circle you for four seconds")]
    private void Lanterns(CommandContext c)
    {
        var at = World.Position(c.Source.Player) ?? throw new CommandException("your position is not known");
        var played = Vfx.PlayAt(ring!, at);
        c.Reply(played.IsNone ? "no VFX here (a dedicated server with no Kiln client nearby)" : $"playing {played}");
    }

}
#line default
}

namespace DocSnippets.docs_modding_model_presentation_2
{
    public sealed partial class Snippet : Mod
    {
#line 188 "docs/kiln/modding/model-presentation.md"
static void SetSelfView(EntityId player, bool enabled)
{
    if (enabled) Visuals.SetInvisibleOutline(player, new Color(146, 201, 255, 64));
    else Visuals.ClearInvisibleOutline(player);
}
#line default
    }
}

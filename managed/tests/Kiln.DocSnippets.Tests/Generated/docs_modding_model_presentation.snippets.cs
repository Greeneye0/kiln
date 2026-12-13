// Made by tools/docs-site/snippets.py from docs/kiln/modding/model-presentation.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_model_presentation_1
{
    using Kiln;
    using System;
    using System.Numerics;
#line 51 "docs/kiln/modding/model-presentation.md"




public sealed class LanternRing : Mod
{
    private VfxBlockHandle? ring;
    private UiCharacterPreview? portrait;
    private IDisposable? ghost;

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

    [Command("portrait", Description = "preview an entity (only your own character works in dev.33)")]
    private void Portrait(CommandContext c, int entity)
    {
        if (entity <= 0) throw new CommandException("give an entity id");
        portrait?.Dispose();
        portrait = Ui.CreateCharacterPreview(new EntityId((uint)entity), 256, 384);
        // Another entity's preview is Unavailable while ui.character_preview.entity is off, and Detail says why.
        c.Reply($"{portrait.DisplayName}: {portrait.State} {portrait.Detail}");
    }

    [Command("ghost", Description = "a faint silhouette of your own pose (off in dev.33)")]
    private void Ghost(CommandContext c)
    {
        if (!Capabilities.Is(Ui.World.LocalSilhouetteCapability))
            throw new CommandException($"the silhouette is off: {Capabilities.Why(Ui.World.LocalSilhouetteCapability)}");
        ghost?.Dispose();
        ghost = Ui.World.LocalSilhouette(new Color(140, 200, 255, 70));
    }

    public override void OnUnload()
    {
        portrait?.Dispose();
        ghost?.Dispose();
    }
}
#line default
}

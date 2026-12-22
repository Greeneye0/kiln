// SPDX-License-Identifier: MIT
// Character overlays: a mod's image over everything a character wears and holds (docs/kiln/modding/character-overlay.md).
using System.Globalization;
using Kiln;

namespace OverlaySample;

/// <summary>
/// A hit leaves a little blood on a player, more for a harder one. <c>/overlay blood|mud|ash [strength] [seconds]</c> sets
/// a layer on you, <c>/overlay clean [seconds]</c> washes this mod's layers off, and <c>/overlay</c> lists what is on you,
/// every mod's. The server sets the layers; Kiln sends them to every Kiln player, who draws them from their own copy of
/// this mod's images.
/// </summary>
public sealed class OverlaySampleMod : Mod
{
    public override void OnLoad() =>
        Commands.Register("overlay", Run, usage: "[blood|mud|ash|clean] [strength or seconds] [seconds]",
                          description: "cover yourself in blood, mud or ash, or wash it off");

    // Each layer has its own key, so blood, mud and ash lie on top of each other instead of replacing one another.
    private static OverlayLayer Layer(string key, float strength, float fadeTime) => key switch
    {
        // Spread: the image's alpha says what shows first. Cover below 1 lets the armour show through; low roughness is wet.
        "blood" => new OverlayLayer { Key = key, Texture = "overlays/blood.png", TileSize = 0.9f, Cover = 0.85f, Roughness = 0.25f, Priority = 2 },
        "mud" => new OverlayLayer { Key = key, Texture = "overlays/mud.png", TileSize = 1.2f, Roughness = 0.9f, Priority = 1 },
        // No image: a plain colour that fades in evenly.
        "ash" => new OverlayLayer { Key = key, Color = new Color(90, 88, 84), Opacity = 0.7f, Roughness = 1f },
        _ => throw new CommandException("try blood, mud, ash or clean"),
    } with { Strength = strength, FadeTime = fadeTime };

    private static void Run(CommandContext c)
    {
        if (!c.Source.IsPlayer) throw new CommandException("only a player can do that");
        if (!Visuals.OverlayAvailable) throw new CommandException("character overlays are unavailable here");
        var player = c.Source.Player;
        var what = c.ArgOrDefault(0)?.ToLowerInvariant();
        if (what is null)
        {
            var layers = Visuals.OverlaysOf(player);   // bottom to top
            c.Reply(layers.Count == 0 ? "nothing is on you" : string.Join(", ",
                layers.Select(l => string.Create(CultureInfo.InvariantCulture, $"{l.Owner} {l.Key} {l.CurrentStrength:0.00}"))));
        }
        else if (what == "clean")
        {
            var seconds = c.Count > 1 ? Math.Clamp((float)c.Double(1), 0f, 600f) : 2f;
            c.Reply(Visuals.ClearOverlays(player, seconds) ? "washing off" : "nothing of mine on you");
        }
        else
        {
            var strength = c.Count > 1 ? Math.Clamp((float)c.Double(1), 0f, 1f) : 1f;
            var seconds = c.Count > 2 ? Math.Clamp((float)c.Double(2), 0f, 600f) : 1f;
            Visuals.SetOverlay(player, Layer(what, strength, seconds));
            c.Reply(string.Create(CultureInfo.InvariantCulture, $"{what} {strength:0.00}"));
        }
    }

    [Subscribe]
    private void OnDamaged(EntityDamagedEvent e)
    {
        if (!e.IsPlayer || e.IsWeakSpot || e.HealthAfter >= e.HealthBefore || !Visuals.OverlayAvailable) return;
        var had = Visuals.OverlayOf(e.Target, "blood")?.Layer.Strength ?? 0f;
        var more = (e.HealthBefore - e.HealthAfter) / (float)Math.Max(1, e.HealthMax);
        Visuals.SetOverlay(e.Target, Layer("blood", Math.Min(1f, had + more), 0.5f));
    }
}

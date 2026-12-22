// Made by tools/docs-site/snippets.py from docs/kiln/modding/held-weapon-glow.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_held_weapon_glow_1
{
    using Kiln;
#line 15 "docs/kiln/modding/held-weapon-glow.md"


public sealed class ElementalEnchants : Mod
{
    public override void OnLoad()
    {
        Commands.Register("enchant", ctx =>
        {
            if (!ctx.Source.IsPlayer) return;
            var player = ctx.Source.Player;
            if (!Visuals.HeldGlowAvailable)
            {
                ctx.Reply("Held-weapon glows are unavailable on this runtime.");
                return;
            }

            var arg = ctx.ArgOrDefault(0, "fire")!.ToLowerInvariant();
            if (arg == "clear")
            {
                Visuals.ClearHeldGlow(player);
                ctx.Reply("Weapon glow cleared.");
                return;
            }

            var glow = arg switch
            {
                "fire"      => WeaponGlow.Pulsing(new Color(255, 110, 20), intensity: 2.2f, pulseSpeed: 0.9f, minFactor: 0.45f),
                "ice"       => WeaponGlow.Steady(new Color(80, 190, 255), intensity: 1.8f),
                "lightning" => WeaponGlow.Pulsing(new Color(170, 80, 255), intensity: 3.0f, pulseSpeed: 2.4f, minFactor: 0.35f),
                "poison"    => WeaponGlow.Pulsing(new Color(60, 230, 80), intensity: 1.6f, pulseSpeed: 0.6f, minFactor: 0.5f),
                "shroud"    => WeaponGlow.Pulsing(new Color(255, 70, 200), intensity: 2.5f, pulseSpeed: 0.75f, minFactor: 0.4f),
                _           => WeaponGlow.Steady(new Color(255, 220, 120), intensity: 1.5f),
            };

            // Automatically clears when the player switches away from or unequips this weapon (ClearOnUnequip = true).
            Visuals.SetHeldGlow(player, glow);
            ctx.Reply($"Applied {arg} glow.");
        }, usage: "[fire|ice|lightning|poison|shroud|clear]", description: "Apply an elemental glow to your held weapon");
    }
}
#line default
}

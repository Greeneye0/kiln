# Held-weapon mesh glow

Since 0.2.0-dev.33.10, `Kiln.Visuals` lets server mods add a lasting, arbitrarily tinted, per-entity emissive glow directly on a character's held weapon mesh (`Visuals.SetHeldGlow` and `Visuals.ClearHeldGlow`).

- **On the weapon's own mesh**: Kiln patches the client's `Model_GBuffer_*GpuCulling2*` fragment shaders to render an exposure-compensated core + Fresnel rim emissive glow directly from the weapon's own geometry, preserving surface detail while feeding real HDR bloom.
- **Per-entity, not per-item-type**: Only the specified player's or NPC's held weapon glows; every other copy of the same weapon in the world stays unchanged.
- **Covers every held weapon**: Works on swords, greatswords, axes, greataxes, hammers, clubs, staves, wands, bows, tools, and both blades of dual-wield daggers (`HandR` and `HandL`), without glowing shields (`ArmL`) or armour.
- **Server-authoritative & replicated**: Replicated automatically to all ready Kiln clients over `kiln:visuals_glow` v1 (`required: false`), including late joiners and players entering streaming range. Vanilla clients connect and play cleanly with no errors (they simply do not see the glow).
- **Auto-clear on unequip**: With `WeaponGlow.ClearOnUnequip` set to `true` (the default), the server automatically clears the glow as soon as the entity unequips or switches away from that weapon instance.
- **No policy**: Kiln imposes no element palette, tier limit, or cap on simultaneous glowing players or colours; your mod owns the enchantment rules.

## Example: elemental weapon enchantments

```csharp
using Kiln;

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
```

## API summary

| Member | Thread / Side | Purpose |
|---|---|---|
| `Visuals.HeldGlowCapability` (`"visuals.held_glow"`) | Any | Capability name for held-weapon glows |
| `Visuals.HeldGlowAvailable` | Any | `true` on servers (including dedicated servers) and on Kiln clients with active G-buffer glow hooks |
| `Visuals.SetHeldGlow(EntityId, WeaponGlow)` | Server, Tick | Sets/updates this mod's glow on `entity`'s held weapon and replicates to Kiln clients |
| `Visuals.ClearHeldGlow(EntityId)` | Server, Tick | Clears this mod's glow on `entity` (falling back to any lower-priority mod glow) |
| `Visuals.EffectiveHeldGlow(EntityId)` | Any | Current winning `WeaponGlow` (including local preview on the local player), or `null` |
| `Visuals.SetLocalHeldGlowPreview(WeaponGlow)` | Client, Any | Client-only preview on the local player; wins locally and is never sent to the server |
| `Visuals.ClearLocalHeldGlowPreview()` | Client, Any | Clears this mod's local preview glow |
| `Visuals.HeldGlowChanged` | Server, Tick | Raised whenever an entity's winning server-authoritative glow changes |

## Precedence, persistence, and client toggles

- **Priority**: Multiple mods may set a held-weapon glow on the same entity; higher `WeaponGlow.Priority` wins (ties break deterministically by native owner id). Client local preview (`Visuals.SetLocalHeldGlowPreview`) always wins locally on that client.
- **Lifecycle**: Glows are automatically cleaned up on unequip/weapon swap (when `ClearOnUnequip` is `true`), player departure, entity despawn, server world reset, client disconnect, and mod unload. Nothing is written to game saves or ECS components.
- **Client switch**: Players can disable the client G-buffer shader patch with `"ui": { "meshGlowPatch": false }` in `kiln.json` or `KILN_MESH_GLOW_PATCH=0`. Like the fog shader patch, driver refusal or a shader-compile crash falls back automatically to the game's unmodified shader.

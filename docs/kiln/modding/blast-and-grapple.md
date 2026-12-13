# Blast and grapple decisions

Reference: [services/blast-and-grapple.md](../services/blast-and-grapple.md).

## Can guarding block my explosion?

`ExplosionSpec.Blockable` chooses it for one blast. Leave it unset for each path's own behaviour: Kiln's exact blast can
be blocked (a guarding target loses stamina, not health), the game's own explosion cannot.

```csharp
using Kiln;

public sealed class Volcano : Mod
{
    // from your own code on the tick thread (an event handler, a command)
    public async Task Erupt(WorldPosition at, EntityId caster)
    {
        if (!Abilities.Available) return;
        var r = await Explosions.Explode(at, new ExplosionSpec
        {
            Radius = 4f, ExactRadius = true, Owner = caster,
            Damage = new DamageSetup { Explosion = 120, Fire = 60 },
            Blockable = false,  // a shield does not stop lava
        });
        if (r.Refusal == TerrainRefusal.Unsupported)
            Log.Warn($"volcano: {r.Reason}");  // nothing happened: this game cannot take the choice; try without it
    }
}
```

| | unset | `false` | `true` |
|---|---|---|---|
| `ExactRadius = true` | blockable | unblockable | blockable |
| the game's explosion (default) | unblockable | unblockable | blockable |

- Nothing else changes: radius, template, friends, owner, damage and crater are the same with or without it.
- Check ahead with `Capabilities.Get(Explosions.GuardExactCapability)` or `Explosions.GuardCarrierCapability`. They are
  pending until a server world is up and unavailable on a joined client.
- Where a path cannot take the choice, Explode returns `TerrainRefusal.Unsupported` before anything happens. It never
  falls back to another path or radius.
- Nothing to clean up: the choice belongs to that one blast.

### Testing it

```csharp
using var kiln = new KilnHarness();
var r = kiln.Run(() => Explosions.Explode(at, new ExplosionSpec { Radius = 3f, Blockable = true })).Result;
var blast = Assert.Single(kiln.Explosions.Blasts);
Assert.True(blast.BlockedBy(guarding: true));
kiln.Explosions.GuardCarrier = false;  // as a game build without the carrier's input: an explicit choice is refused
```

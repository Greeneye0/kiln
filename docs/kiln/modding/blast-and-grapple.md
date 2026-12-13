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
var blast = kiln.Explosions.Blasts[0];  // the one blast started
Assert.True(blast.BlockedBy(guarding: true));
kiln.Explosions.GuardCarrier = false;  // as a game build without the carrier's input: an explicit choice is refused
```

## Which actors can my Grounding Hook pull?

`GrappleTargets.Subscribe` gives your mod a say in the game's own check: may this player's hook take this pull target?
Answer `Accept`, `Reject` or `Original` (the game's answer stands). Everything after the check stays the game's: range,
line of sight, and how the prompt and the pull work.

```csharp
using Kiln;

public sealed class HookRules : Mod
{
    private IDisposable? _rule;

    public override void OnLoad()
    {
        if (!GrappleTargets.Available) return;  // this game build's check is not linked: the game decides alone
        // "1": bump it whenever the answer for the same candidate could change (a new rule, a changed config)
        _rule = GrappleTargets.Subscribe("ground-only", "1", GrappleFacts.Grounded, c =>
            c.Grounded == true ? GrappleDecision.Accept   // anything that is not a flying enemy, skill or not
            : GrappleDecision.Reject);                    // never a flying enemy
    }

    public override void OnUnload() => _rule?.Dispose();  // optional: unloading ends it anyway
}
```

A rule that only watches keeps the game's answer:

```csharp
GrappleTargets.Subscribe("count", "1", GrappleFacts.None, c => GrappleDecision.Original);
```

- **Both sides need your mod.** The server asks your rule for a player only when that player's client runs the same mod
  with the same `id`, `revision` and facts; a joined client predicts with it only when the server does. Anywhere else the
  game's answer stays, so a player without your mod is never out of step with the server. A host's own player is always
  asked.
- **Keep the callback tiny.** It runs on the game's worker threads, maybe several at once: read only the candidate (no
  world reads, no waiting). An exception keeps the game's answer and is logged once.
- **Several mods:** each is asked in load order; the last `Accept` or `Reject` wins.
- **Facts:** `Grounded` (false for a flying enemy) is supplied; `Hostile`, `Wild` and `Tamed` are not on any supported
  build (`gameplay.grapple_faction_tame` is unavailable), so a rule that requires `FactionAndTame` is never asked.

Check where it stands, for a status line or a log:

```csharp
var r = GrappleTargets.Readiness("ground-only");
Log.Info(r.Ready ? "hook rule active" : $"hook rule waiting: {r.Reason}");
```

### Testing it

```csharp
using var kiln = new KilnHarness();                    // a host with its own player 1
using var rule = kiln.Run(() => GrappleTargets.Subscribe("ground-only", "1", GrappleFacts.Grounded,
    c => c.Grounded == true ? GrappleDecision.Accept : GrappleDecision.Reject));
Assert.True(kiln.Grapple.Eligible(new EntityId(1), wolf, original: false));
kiln.Grapple.ConnectClient(new EntityId(2), sameMods: false);   // a player without the mod
Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(new EntityId(2), wolf));
```

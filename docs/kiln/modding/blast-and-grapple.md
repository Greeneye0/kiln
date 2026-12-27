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
Answer `Accept` or `Reject` to change that check. Return `Original` to leave the previous answer in place.
The game still handles range, line of sight, the prompt and the pull.

```csharp
using Kiln;

public sealed class HookRules : Mod
{
    private IDisposable? _rule;

    public override void OnLoad()
    {
        if (!GrappleTargets.Available) return;  // this game build's check is not linked: the game decides alone
        // "1": bump it whenever the answer for the same candidate could change (a new rule, a changed config)
        _rule = GrappleTargets.Subscribe("flight-rule", "1", GrappleFacts.FlyingEnemy, c =>
            c.FlyingEnemy == false ? GrappleDecision.Accept   // anything that is not a flying enemy, skill or not
            : GrappleDecision.Reject);                    // never a flying enemy
    }

    public override void OnUnload() => _rule?.Dispose();  // optional: unloading ends it anyway
}
```

Here is a no-op rule you can use to check registration. Keep its handle for as long as you want to observe candidates.

```csharp
if (!GrappleTargets.Available) return;
using var watch = GrappleTargets.Subscribe("count", "1", GrappleFacts.None, _ => GrappleDecision.Original);
```

- **Both sides need your mod.** The server asks your rule for a player only when that player's client runs the same mod
  with the same `id`, `revision` and facts; a joined client predicts with it after the server acknowledges a match.
  A player without your mod keeps the game’s answer for this rule. A host’s own player is always asked.
- **Keep the callback tiny.** It runs on the game's worker threads, maybe several at once: read only the candidate (no
  world reads, no waiting). An exception keeps the game's answer and is logged once.
- **Several mods** run in the server’s order on both sides. The last explicit `Accept` or `Reject` wins.
- **FlyingEnemy** tells you whether the selector found both enemy and flying behavior. It cannot tell you
  whether the actor touches the ground or is tame, wild or hostile to this player.

Check where it stands, for a status line or a log:

```csharp
var r = GrappleTargets.Readiness("flight-rule");
Log.Info(r.Ready ? "hook rule active" : $"hook rule waiting: {r.Reason}");
```

### Testing it

```csharp
using var kiln = new KilnHarness();                    // a host with its own player 1
using var rule = kiln.Run(() => GrappleTargets.Subscribe("flight-rule", "1", GrappleFacts.FlyingEnemy,
    c => c.FlyingEnemy == false ? GrappleDecision.Accept : GrappleDecision.Reject));
Assert.True(kiln.Grapple.Eligible(new EntityId(1), wolf, original: false));
kiln.Grapple.ConnectClient(new EntityId(2), sameMods: false);   // a player without the mod
Assert.Equal(GrappleDecision.Original, kiln.Grapple.Offer(new EntityId(2), wolf));
```

## Pull a player up to a flying creature

Since mod API 0.2.80 (0.2.0-dev.33.37), use `GrappleAnchors` in Kiln.Gameplay on the server tick thread.
Give this method the creature's captured identity and a seat on that creature.
The point is the rider's own place: the seat's slot, as it moves now, and the seat's offset.

```csharp
public static class FlyingSeat
{
    public static GrappleAnchor Open(EntityRef creature, RideSeat seat) =>
        GrappleAnchors.Attach(creature, change =>
        {
            if (change.Kind == GrappleChangeKind.Arrived)
                _ = RideSeats.Board(seat, change.Player);
        }, new GrappleAnchorOptions
        {
            Slot = seat.Slot,
            Offset = seat.Offset.Position,
            Lifetime = TimeSpan.FromSeconds(8)
        });
}
```

Keep the handle if you want to close the point early with `Dispose()`. Anyone who
reaches it in those eight seconds gets a boarding attempt. On a dedicated server the hook took up to six
of them to a creature at 24 m/s. The seat's own rules
still apply. Check the return value from `Board` and follow the ride with
`RideSeats.Inspect` if you need to know who actually sat down.

To draw a rope of your own on every screen, set `GameRope = false` and read who is on a line there:

```csharp
public static class Ropes
{
    public static void Draw(Action<EntityId, WorldPosition> rope)   // in every frame, on a player's game
    {
        foreach (var line in GrappleLines.All) rope(line.Player, line.Point);
    }
}
```

For a free point, call `GrappleAnchors.Add(position, changed)` and call
`Move(position)` on the handle. No entity or collider is created.
See [moving points](../services/blast-and-grapple.md#moving-points) for timing,
mixed versions and what still needs a game test.

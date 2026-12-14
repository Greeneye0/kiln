# Creature attack speed in a mod

Since Kiln 0.2.0-dev.33.3, use `CreatureAttackSpeed.Set(creature, multiplier)` to adjust a creature's arsenal attacks.
A multiplier of 2.0 means twice as fast, 0.5 half as fast and 1.0 the game's timing. See the
[service contract](../services/creature-attack-speed.md) for availability and refusal conditions.

## A chill that slows the creature you hit

```csharp
using Kiln;

public sealed class ChillMod : Mod
{
    // the one creature this mod has slowed (Kiln follows its body, so a new creature with the same id is not slowed)
    private EntityRef _chilled = EntityRef.None;

    [Subscribe]
    private void OnDamaged(EntityDamagedEvent e)
    {
        if (e.OwnerPlayer.IsNone || e.RootTarget.IsNone || e.RootTarget.IsPlayer) return;
        if (!Capabilities.Is("combat.creature_speed")) return;   // a joined client, or no server world: Reason says why
        var creature = new EntityRef(e.RootTarget, 0);
        if (!_chilled.IsNone && _chilled.Id != creature.Id) CreatureAttackSpeed.Clear(_chilled);
        CreatureAttackSpeed.Set(creature, 0.6);       // this mod's value; other mods' values multiply with it
        _chilled = creature;
    }

    public override void OnUnload()
    {
        // Kiln drops a mod's values when it unloads; clearing your own is still tidy (and what a "chill ends" does)
        if (!_chilled.IsNone) CreatureAttackSpeed.Clear(_chilled);
        _chilled = EntityRef.None;
    }
}
```

- `Set` and `Clear` run on the server or the host, on the tick thread (event handlers and `Context.Tick` are). On a
  joined client `Set` throws and `Clear` does nothing. Cleanup after server stop is also safe.
- Ask `Capabilities.Is("combat.creature_speed")` before `Set` (the analyzers' KILN121 asks for it): it is off until a
  server world runs, on a joined client, and on a game build Kiln cannot read; `CreatureAttackSpeed.Reason` says why.
- A wrong value throws (`0`, a negative, `NaN`, infinity) and a player is refused: players' attacks are
  `ActionSpeed`'s.
- `Set` again replaces your value; `Clear` removes only yours. `Get(creature)` gives the effective value of every mod
  together.

## When the value ends

Kiln drops the value when the body leaves the lifetime ledger, your mod unloads or the server world changes.
A new body reusing the ID starts at 1.0. Death animations always run at game timing. A corpse may remain in
the world after death, so call `Clear` if the effect should expire at a specific event.

## Checking it

- `CreatureAttackSpeed.Available` is false until a server world runs, and on a joined client. `CreatureAttackSpeed.Reason`
  says why; `kiln.log` has a `creature attack speed:` line at start.
- A host can present a matching live attack when `CreatureAttackSpeed.PresentationAvailable` is true.
  Joined clients keep game timing, and on a dedicated server every player is a joined client. Their visible swing can
  differ from when the server decides the hit.
- Attack timing can affect motion blended into the swing. Kiln's extra contact sampling covers players only,
  so very fast creature swings can miss contact between samples.
- In unit tests, `KilnHarness.CreatureAttackSpeed` places creature bodies Kiln can follow and reads back the rate Kiln
  applied (`Rate`): [unit-tests.md](unit-tests.md).

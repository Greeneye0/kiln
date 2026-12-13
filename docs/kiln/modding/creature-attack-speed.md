# Creature attack speed in a mod

Since Kiln 0.2.0-dev.33 a mod can make a creature attack faster or slower without changing how it moves:
`CreatureAttackSpeed.Set(creature, multiplier)`. 2.0 is twice as fast, 0.5 half as fast, 1.0 the game's timing. The
contract, the capability rows and the refusals: [../services/creature-attack-speed.md](../services/creature-attack-speed.md).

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
  joined client `Set` throws (the host or the server decides, and Kiln plays the result there) and `Clear` does nothing.
- Ask `Capabilities.Is("combat.creature_speed")` before `Set` (the analyzers' KILN121 asks for it): it is off until a
  server world runs, on a joined client, and on a game build Kiln cannot read; `CreatureAttackSpeed.Reason` says why.
- A wrong value throws (`0`, a negative, `NaN`, infinity) and a player is refused: players' attacks are
  `ActionSpeed`'s.
- `Set` again replaces your value; `Clear` removes only yours. `Get(creature)` gives the effective value of every mod
  together.

## When the value ends

You do not need to track creatures for cleanup: a value ends when the creature dies or despawns (its id may come back
for another creature, which starts at 1.0), when your mod unloads, and when the world stops or another world starts.
To end it sooner (a timed effect), `Clear` it yourself.

## Checking it

- `CreatureAttackSpeed.Available` is false until a server world runs, and on a joined client. `CreatureAttackSpeed.Reason`
  says why; `kiln.log` has a `creature attack speed:` line at start.
- A joined player with this Kiln sees the swing at the same speed (`CreatureAttackSpeed.PresentationAvailable` on their
  side). A player without Kiln, or with an older one, sees the game's swing while the hit lands on the server's time.
- In unit tests, `KilnHarness.CreatureAttackSpeed` places creature bodies Kiln can follow and reads back the rate Kiln
  applied (`Rate`): [unit-tests.md](unit-tests.md).

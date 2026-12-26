# Ranged and caster villagers: distance, attack choice, items and costs

Since 0.2.0-dev.33.3. Four building blocks let a mod make a villager who fights from range; what he shoots, when he
casts and where his arrows come from stay the mod's. Everything here runs on the server, or on the host of a hosted
world; joined players (vanilla or Kiln) see the game's own replication.

| Block | Page |
|---|---|
| `VillagerFightOptions.Range`: the game's Ranger or Mage behaviour and the distance he keeps | [villager-combat.md](../services/villager-combat.md#ranged-and-caster-villagers) |
| `VillagerAttacks.Choose`: what he does for each attack (a game sequence, a registered ability, his own move) | [villager-combat.md](../services/villager-combat.md#choosing-each-attack) |
| `SequenceOptions.UsedItem` / `Ammunition`: a bow shot with his own bow and arrows | [abilities.md](../services/abilities.md#sequences-with-a-used-item-since-020-dev333) |
| `SequenceCostEvent`: pay a sequence's cost from a source you choose, or refuse it | [abilities.md](../services/abilities.md#costs-for-villagers-and-creatures-since-020-dev333) |

## An archer

He keeps 10 m, his attacks may start from 6 to 14 m, and each one is a bow shot with his own bow and arrows; with no
arrows left he uses his own moves.

```csharp
public sealed class Archers : Mod
{
    private static readonly Guid BowShot = new("ca6fdde3-8890-42d5-bf3f-1e216a87ceec");  // Attack_Player_Ranged_Bow_Shoot
    private readonly HashSet<EntityId> _archers = [];
    private IDisposable? _choosing;

    public override void OnLoad()
    {
        _choosing = VillagerAttacks.Choose(ask =>
        {
            var v = ask.Fight.Villager.Entity;
            if (!_archers.Contains(v) || Items.Read(v) is not { } bag) return null;     // not one of mine: his own moves
            var bow = bag.Slots.FirstOrDefault(s => !s.IsEmpty && s.DisplayName.Contains("Bow"));
            var arrows = bag.Slots.FirstOrDefault(s => !s.IsEmpty && s.DisplayName.Contains("Arrow"));
            if (bow is null || arrows is null) return null;                             // nothing to shoot with
            var shot = Abilities.TryPlaySequence(v, BowShot, SequenceOptions.Default with
            {
                UsedItem = SequenceItem.From(bow),
                Ammunition = SequenceItem.From(arrows),
            });
            return shot == SequencePlayResult.Started
                ? VillagerAttackChoice.Handled(TimeSpan.FromSeconds(1))
                : null;
        });
    }

    public void Recruit(Villager v, Player player)
    {
        _archers.Add(v.Entity);
        VillagerCombat.Fight(v, new VillagerFightOrder.Escort(player.Entity), new VillagerFightOptions
        {
            Range = VillagerFightRange.Ranger(preferred: 10, variation: 2) with { AttackFrom = 6, AttackTo = 14 },
        });
    }

    public override void OnUnload() => _choosing?.Dispose();
}
```

His bow and arrows are real items in his own inventory: give them with `Items.Give(v.Entity, ...)`. Which items count
as his bow and his arrows is your mod's rule; the matching by name above is only for the example. To show the bow in
his hand, set a visual override ([villager-combat.md](../services/villager-combat.md#styles)).

## A caster

```csharp
VillagerCombat.Fight(mage, new VillagerFightOrder.Escort(player.Entity), new VillagerFightOptions
{
    // the game's own caster values (null when this build has no such template: a Mage band of your own then)
    Range = (VillagerFightRange.FromTemplate("Enemy_Skeleton_Mage01") ?? VillagerFightRange.Mage()) with { AttackFrom = 0, AttackTo = 12 },
});
VillagerAttacks.Choose(ask => ask.Fight.Villager.Entity == mage.Entity ? VillagerAttackChoice.Ability("mymod:frost-bolt") : null);
```

A registered ability costs a villager what its `Cost` says, from his attributes; he has no mana, so pay it yourself in
`AbilityCastEvent` and set `Cost = AbilityCost.None`, or give the ability no cost.

## Costs from another source

```csharp
Events.On<SequenceCostEvent>(e =>
{
    if (!_archers.Contains(e.Actor) || !e.Consumes) return;
    if (!CampChestHasArrow(e.Actor)) { e.Cancel(); return; }   // your rule: the shot is skipped, nothing changed
    e.WhenStarted(() => TakeFromCampChest(e.Actor));            // paid only once the shot has started
});
```

## What makes a shot work

Since 1.0, a combat body has the game's ranged weapon component set to turn towards its selected combat target.
Give the villager a target in range. His sequence chooses when to fire. For a staff, supply the staff and its spell
the same way as the bow and arrow above. For a wand, supply the wand. For example, the game's Firebolt cast uses
`fede836f-b5de-40f3-9535-798fbd75417f` and FireChain uses `1dea5664-4f42-4522-9fb9-255d4ced074b`.
A registered ability that does not play such a sequence does not acquire its pose automatically.

Kiln adds the bow, staff and wand poses to the villager graph on each machine at startup.
You can drop a private graph that only supplied those poses. The game still spawns and replicates the projectile
and takes the ammunition. A missing or incompatible item can still prevent the shot.
`Started` reports that Kiln gave the game the trigger. It cannot confirm a hit.
The poses, projectile flight and impact still need a viewing test with a second player.
See [playing across versions](../services/villager-moves.md#playing-across-versions).

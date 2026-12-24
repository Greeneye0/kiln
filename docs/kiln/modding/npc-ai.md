# Creature AI and behaviour: who it fights, how it moves, what it does

An `AIBlock` says how a creature notices, chases, wanders and runs, and who it treats as an enemy. A `BehaviourBlock`'s rules say what it does on
top of the game's combat. Both are parts of a [`CreatureBlock`](npc-blocks.md). Everything here is server side: vanilla players watch the result
(`clients: none` on a game body), and nothing runs on the game's job threads that a mod wrote.

```csharp
Blocks.Define("warden", new CreatureBlock
{
    Body = Bodies.Vukah,
    AI = AIs.Vukah with
    {
        Sight = 30, NightSight = 0.5,
        Flee = new FleeBlock { Below = 0.25, Min = 12, Max = 24, Seconds = 6 },
        Relations = new Dictionary<Faction, Relation> { [Faction.Player] = Relation.Neutral, [Faction.Scavenger] = Relation.Hostile },   // its own view
        SenseFilter = (npc, other) => !Friends.Contains(other),   // one creature or player at a time; Friends is your own set
    },
    Behaviour = Behaviours.VukahMelee with
    {
        Rules =
        [
            // below half health, every 10 s, 30 % of the time: call two helpers and heal a little
            new RuleBlock { Every = 10, Chance = 0.3, When = [Is.HealthBelow(0.5), Is.SummonsBelow(2)], Do = [Act.Summon("Enemy_Vukah_Melee", 2), Act.Heal(0.1)] },
            // in a fight, now and then: throw ice at its target
            new RuleBlock { Every = 1, Cooldown = 4, When = [Is.InCombat, Is.HasTarget], Do = [Act.Cast(new ProjectileBlock { Speed = 25, Range = 30, OnHit = [frost] })] },
        ],
    },
});
```

## AIBlock
Starts from a game creature's tuning (`AIs.Vukah`, `AIs.Scavenger`, `AIs.Heavy`, `AIs.Still`): hundreds of the game's fields have no neutral value.
Every creature of the block gets its own copy of the values (kiln.creatures' private copies), so the game's other creatures stay as they are.

| Field | What it does | Game field |
|---|---|---|
| `Sight`, `SightAngle`, `Aggro` | See [npc-blocks.md](npc-blocks.md#ai) | `combatCommitmentSetup.view.*`, `gain.inRange.range` |
| `Leash` | How far from its home it chases a target, in metres; 0 is no limit. See [The leash](#the-leash) | `EnemySettings.maxTargetDistanceToHomeZone` |
| `NightSight` | Share of `Sight` at night (the Vukah's 0.6) | `combatCommitmentSetup.view.nightRangeFactor` |
| `Hears`, `Hearing` | Reacts to noise at all; share of the game's noise ranges | `noiseListenerSetup.isEnabled`, `listenRangeFactor` |
| `Threat` | How much it draws enemies' attention, 1 as the game has it | `threatFactor` |
| `Roam { Min, Max, FromHome }` | Wanders while idle; turns the game's Roaming on | `roamingSetup.*` |
| `Flee { Below, Min, Max, Seconds, Cooldown }` | Runs from a fight below a share of its health, as far and as long as said. See [Running away](#running-away) | `fleeSetup.*`, the game's Flee state |
| `ReturnsHome = false` | Never walks home after a fight | features ReturnHome, FleeHome off |
| `CallsForHelp`, `HelpRadius` | Calls the friends around it into its fights | feature CallForHelp, `callForHelpSetup.radius` |
| `Enable`, `Disable` | Any of the game's feature switches (`EnemyFeatures.Prowl \| EnemyFeatures.Circling`) | `enabledFeatures` |
| `Faction` | Its side | `Faction` |
| `Relations` | Its own view of other factions (below) | kiln.npcai |
| `SenseFilter`, `SenseEvery` | Its view of single creatures and players (below) | kiln.npcai |
| `PickTarget`, `PickEvery` | Your code picks its target | kiln.creatures |
| `Tune` | Any other field by path; wins over the fields above | `Enemy01BehaviorState.*` |

### The leash
`Leash` is how far from its home a creature chases a target. Home is where it spawned, or where `CreatureRef.Home` says. While its target is
farther out than that, the creature leaves it alone: it doesn't follow it and doesn't attack it, also not from range. It moves about near its
home, between half the leash and the whole leash away from it, goes after the target again when that comes back within the leash, and walks home
once it has lost the target. Creatures with the game's FleeHome feature run home instead.

A player with a bow who stands outside the leash can therefore hit it without an answer. Where that matters, give it a longer leash, or `0`.

- `0` is no limit. Without a `Leash` the creature keeps what its spawner gave it, which is no limit for most of the game's creatures.
- `AIs.Heavy` has a leash of 40 m.
- Where its walk home ends is another setting: `Tune = { ["homeZoneSetup.radius"] = "10" }` (10 m for nearly all of the game's creatures).
  Before 1.0, `Leash` set that one, and the chase had no limit.
- The creature needs a place for the value. Kiln gives it one when it spawns the creature, and so do the game's spawners. When one has none,
  kiln.log says `leash: ...` with the reason, and the creature is otherwise as the block says.

**What is known to work.** Kiln took only these ranges until now, and no problem inside them is known. A larger number is used as you write it, with a warning at
load that names the block and the field. Nobody has tried it, so look at the creature in the game.

| Field | Known to work |
|---|---|
| `NightSight` | 0 to 4 |
| `Hearing` | 0 to 10 |
| `Threat` | 0 to 100 |
| `HelpRadius` | 0 to 200 m |
| `Roam.Min`, `Roam.Max`, `Flee.Min`, `Flee.Max` | 0 to 500 m |
| `Roam.FromHome` | 0 to 1,000 m |
| `SenseEvery` | 0.05 to 60 seconds. Above 86,400 (a day) is an error: Kiln keeps an answer a day at most |

### Running away
`Flee.Below` makes a creature run once its health is at or below that share; a rule can make it run too, with `Act.Flee()`. What it does when it
has stopped running depends on the mod API its mod is made for: the manifest's `kilnBuild.api`, or else its `apiVersion`
([manifest.md](manifest.md)).

- **A mod made for mod API 1.0 or later.** The creature goes on as it would have: it fights again if it still has a target, and otherwise walks
  home. In the game a creature that stops running cowers where it is until something hits it (the state `WaitAfterFlee`), and only a rule ends
  that, so Kiln adds the rule the game gives its own birds. It is called `<block>.afterFlee`; if a rule of yours already has that name, yours keeps
  it and Kiln's takes a number (`<block>.afterFlee#2`).
- **A mod made before 1.0** (a `kilnBuild.api` before 1.0, or no `kilnBuild.api` and an `apiVersion` of 0.x, or a manifest with neither).
  Kiln adds no rule, and the block loads as it did before 1.0: the same arsenal, with the same room in its 32 rules. After running away the
  creature waits as the game has it. kiln.log says so once for the block, as info; the mod's report does not. To end the wait, write the rule
  below yourself, or build the mod for mod API 1.0.
- **A rule of your own on the wait.** Any rule of the block's with `Is.InState(EnemyState.WaitAfterFlee)` in its `When` (not negated, alone or
  among other states) leaves the wait to you: Kiln adds none, whatever your rule does there. So does the game's own `StateConstrain` on that
  state written out (`Is.Game`, or `"type"` in a data file), in any form the game reads: names in any case, a list, a mask. This is the rule Kiln
  adds, and a mod made before 1.0 can write it the same way:

  ```csharp
  new RuleBlock
  {
      On = RuleMode.OnEnterState,
      When = [Is.InState(EnemyState.WaitAfterFlee)],
      Do = [Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))],
  }
  ```

  In JSON: `{ "on": "onEnterState", "when": [ { "state": ["WaitAfterFlee"] } ], "do": [ { "type": "TriggerStateConditionAction", "condition": "IsFinished" } ] }`.
  A rule of yours that does something else there (heals, waits a little) keeps the creature in the wait until it is hit or your rule ends it.
- **The 32 rules.** The game keeps 32 rules for a creature, and Kiln's count, with the rules of the game's arsenal a `behaviour.template` starts
  from. `Flee.Below` takes one, `PickTarget` one, and the rule that ends the wait one more where there is room for it. Where the 32 are full
  without it, Kiln leaves it out: the creature waits as the game has it, and kiln.log and the mod's report say so. A block with more than 32 is
  refused at the field that is too much, with the numbers. A villager (`NpcBlock`) counts Kiln's rule too, whatever its mod is made for, and is
  refused where it does not fit ([AI and behaviour for a villager](npc-blocks.md#ai-and-behaviour-for-a-villager)).
- **When it is counted.** That arsenal is counted where the block's arsenal is written: on a dedicated server when the block is defined, and for
  a block a game client defines in its menu when the world it hosts starts. Until then the block's `Blocks.Lowered` shows Kiln's rule with
  `"ifRoom": true`, and from then on as it was written: the rule without the mark, or no rule. Where that arsenal cannot be counted, Kiln leaves
  its rule out and says so. So it does where another mod has added rules to that arsenal (`Arsenals.Extend`) and they would fill the 32: the
  running game counts them with the game's, and Kiln cannot tell them apart.
- **Another owner's rules.** Another owner can add to the block's own arsenal too: another mod with `Arsenals.Extend` of its
  `CreatureHandle.Arsenal`, or a data pack that `extends` it. Those rules count in its 32, and Kiln cannot count them, so for a block of a mod made
  for 1.0 its rule steps back wherever there are any, whether they come before the block's or after: the block's arsenal is then written without
  it, and kiln.log and the mod's report say so. It does not come back when they go; the block's next load decides again. Every owner but the one
  that wrote the block's arsenal is another; a data pack's `extends` always is, also one of the block's own mod. The mod's code writes it for a
  block it defines in code, and for a block of its data files that its code looks up (`Blocks.Find`) before the data files are read: the code's
  own `Arsenals.Extend` of it is then no other owner's, and replaces the block's arsenal as an `Extend` by the same owner does, with nothing
  logged. A block of a data file compiled with the data files is written by an owner Kiln keeps for the mod (`blocks:<mod>`), so there the mod's
  code is another owner too. Blocks of mods made before 1.0 have no rule of Kiln's, so nothing steps back: other owners' rules go in as before 1.0.
- **What Kiln did, read back.** A block that runs away has `arsenal.afterFlee` in its `Blocks.Lowered`, and a block that doesn't has none:

  | `arsenal.afterFlee` | Kiln's rule |
  |---|---|
  | `"in"` | is in the arsenal written |
  | `"ifRoom"` | is not counted yet (a block a game client defines in its menu, until the world it hosts starts) |
  | `"ownRule"` | is not added: a rule of the block's own names `WaitAfterFlee` |
  | `"notBuiltFor1.0"` | is not added: the mod is made for a mod API before 1.0 |
  | `"full"` | is left out: the 32 are full without it |
  | `"uncounted"` | is left out: the arsenal the behaviour starts from could not be counted |
  | `"extended"` | is left out: another mod adds rules to the arsenal the behaviour starts from |
  | `"others"` | is left out: another owner adds to the block's own arsenal |

- **Known limit: an arsenal that starts from the block's.** Another owner can build an arsenal from the block's own: `ArsenalSpec.From` set to
  its `CreatureHandle.Arsenal`, or a data pack's `"from"`. For a block of a mod made for 1.0 that arsenal starts with Kiln's rule among the
  block's, so it has one rule fewer for its own additions: one that came to exactly 32 without Kiln's rule is refused. One rule fewer makes it fit: in the
  block (Kiln's rule still has room) or in the other arsenal's additions. A block of a mod made before 1.0 has no rule of Kiln's, so such an
  arsenal has the room it had before 1.0.

### Who fights whom
The game decides it in five small functions over the factions (`keen::FactionType`): "would a fight b" (enemy targeting's candidate check and the
sensors ask it) and "is b on a's side". Equal factions and the players' side (Player, AutomatedPlayer, PlayerAlly) are friends; most others fight; a
few species leave each other alone (Vukahs and wild beasts). kiln.npcai answers in their place, from three layers, most specific first:

1. **`AIBlock.SenseFilter`**: one creature about one other creature or player. `(npc, other) => bool` runs on the tick thread every `SenseEvery`
   seconds (0.5) for up to 256 candidates within 1.25 × max(sight, 8 metres); false makes it ignore that one (neutral) until asked again. The game's targeting reads the
   answer. Calls are posted through the owning mod's scheduler; no managed delegate runs in a native faction hook. An exception disables that creature's filter and clears its answers. In JSON a name: `"senseFilter": "tokens"` with `Blocks.SenseFilter("tokens", (npc, other) => ...)` in `OnLoad`.
   Read it back (since 1.0): `Blocks.FindSenseFilter("tokens")` finds the filter as the calling mod's data files find that name (its own
   `"<mod>:tokens"` first, else the name as kept; another mod's by `"<its mod>:tokens"`, and by `"tokens"` too when that mod registered it
   from its own thread, a timer or an await, as before 1.0) and says whose it is, never the code (a
   `NamedCodeInfo`: `Name` as kept, `Mod`, `Mine`, `DisplayName`); `Blocks.SenseFilters` lists every one by that name. Null (and not
   listed) for none, once its mod unloaded, and for a late call. Any thread.
   **`Factions.RelatePair(who, other, relation, seconds)`** (since 0.2.0-dev.33.2) sets the same kind of answer from code, for any creature with a
   faction, not only a block's: one way (`other`'s view stays its own), for `seconds` (0 to 86400; 0: until given back), from the next step.
   Timed or not, a pair also goes when either entity dies, despawns or unloads, when the world stops, and when the mod unloads. `Relation.Game`
   gives one pair back, `Factions.ResetPairs(who)` all of the mod's pairs for `who` (its view of others; others' views of it stay). Server side
   and a world a client hosts; on a joined client it throws `NotSupportedException`. A villager who fights for a mod (`VillagerCombat`) and
   should leave a peaceful animal alone (`Faction` throws `NotSupportedException` for a target that is no creature):
   ```csharp
   if (VillagerCombat.Get(villager) is { Target: var t } && !t.IsNone && Creatures.Of(t).Faction is Faction.Wildlife or Faction.FarmAnimal)
       Factions.RelatePair(villager.Entity, t, Relation.Neutral, 30);   // a "hunt" order just does not call it
   ```
   The pair does not clear his current target on the spot. The game drops a target that is no longer an enemy at its
   own pace. In a lab (12-14, dedicated server), a Holding villager left a paired Fae Deer after 6 to 8 s and did not
   go back to it in the 20 s watched, but then picked a Hophare nearby. A Holding villager there also picked a Hophare
   with no player around, so do the check every few steps, not once.
   To drop it at once, add `VillagerCombat.ClearTarget(villager)` (since 0.2.0-dev.33.2; `Creatures.Of(e).ForgetTarget(t)` for
   any creature): it clears his threat memory of that target and his current pick in the next step, and does not stop a re-pick
   when he sees it again, which is the pair's job. Both in one place, and an event for the check:
   ```csharp
   Events.On<VillagerTargetChangedEvent>(e =>     // since 0.2.0-dev.33.2: one event per change of a fighter's target
   {
       if (e.Target.IsNone || e.Target.IsPlayer || Creatures.Of(e.Target).Faction is not (Faction.Wildlife or Faction.FarmAnimal)) return;
       Factions.RelatePair(e.Villager.Entity, e.Target, Relation.Neutral, 30);   // keep him off it
       VillagerCombat.ClearTarget(e.Villager);                                // and drop it now
   });
   ```
   ([Dropping a target](../services/villager-combat.md#dropping-a-target)).
2. **`AIBlock.Relations`**: one creature about a faction. `{ [Faction.Vukah] = Relation.Hostile }` makes a Vukah-bodied creature hunt Vukahs.
3. **`Factions.Relate(a, b, relation, mutual: true)`**: the world's table, for every creature of faction a. `Factions.Reset()` gives back what
   your mod set; it all goes when the mod unloads. Two mods on one pair: the last set wins.

`Relation.Hostile` fights, `Friendly` is on its side (it helps, it does not fight), `Neutral` ignores, `Game` is the game's answer. A creature's
relations and filter are **its own view**: a Scavenger still fights a creature that is neutral to Scavengers, unless the world's table or the
Scavenger's own block says otherwise. `Factions.Between(a, b)` answers what the game's checks say now; `Factions.Fights(a, b)` and `Friends` by faction;
`Factions.Status` counts what Kiln answered.

`Factions.Between` throws when there is no answer: `KeyNotFoundException` when a or b has no faction (a prop, a pot, a crate, an
entity that is gone: only creatures and players have one), `NotSupportedException` when kiln.npcai is off (a
`KilnUnavailableException`), `InvalidOperationException` off the tick thread. A hit or sense handler that sees any entity should
call `Factions.TryBetween(a, b)` instead (since 0.2.0-dev.31.35, mod API 0.2.32): the same answer, or null for the first two.

The five faction hooks go in at the next Pre with the first effective relation and come out at the next Pre after the last is cleared or expires.
kiln.hooks keeps every link slot for the process, so after 64 such in-and-out rounds the hooks stay in through quiet spells and simply answer nothing.
Rows and pairs apply to pointer forms, which carry the creatures' Faction component addresses; value forms see only the world table.
World lifecycle support must be available, and all five checks must resolve and install; a missing pattern or failed installation leaves the game's answers in place, with a log line. A failed
installation is not retried each tick. Revoked links stay allocated until process exit (kiln.hooks never frees one), so concurrent calls can finish safely.
Per-creature overrides also require an entity-destruction observer. When it is unavailable those overrides are refused. The observer invalidates
lifetime tokens before storage is reused (a refused destroy conservatively drops overrides too). World stops clear entity state and the world table; register persistent host-world relations from `ServerStartedEvent`. Native workers
read retained immutable snapshots and atomic table cells. A creature's row and pair changes reach the hooks at the next Pre. A friendly fighter is a creature block with `Faction = Faction.PlayerAlly`. An `NpcBlock` villager takes `ai` and
`behaviour` too, with or without a combat body ([npc-blocks.md](npc-blocks.md#ai-and-behaviour-for-a-villager)).

### How far foes see someone
Since 0.2.0-dev.33.28. `FoeSight.Set(seen, factor, seconds)` changes from how much of their sight foes notice one player or creature, as
long as they haven't noticed it yet. A quiet rider, seen from 60 % of the distance:

```csharp
void RideQuietly(EntityId player, EntityId horse)
{
    if (!FoeSight.Available) return;                  // a client that joined somebody's world
    FoeSight.Set(player, 0.6);                        // a foe that would see them from 30 m sees them from 18
    FoeSight.Set(horse, 0.6);                         // foes look at the mount too, so set both
}

void Gallop(EntityId player, EntityId horse)
{
    FoeSight.Reset(player);
    FoeSight.Reset(horse);
}

void Smoke(EntityId player)
{
    if (FoeSight.Available) FoeSight.Set(player, 0, 8);   // not seen at all for 8 seconds, then as before
}

string Describe(EntityId player)
{
    var now = FoeSight.Of(player);                    // Factor 1 when nobody set anything
    return now.Seconds is { } left ? $"seen from {now.Factor:P0} for {left:0} s more" : $"seen from {now.Factor:P0}";
}
```

- **On top of the game's own rules.** The game works out a distance for each foe and each one near it: the foe's sight, times its factors for
  night and for standing in water, times the world's enemy perception setting (not for bosses), half for a sneaking player. Kiln multiplies
  that number. `Of` gives the mods' part of it, not the distance itself, which differs from foe to foe.
- **A foe that is alarmed about them already is left alone**: it keeps after them as the game has it. One that has only begun to notice them isn't
  alarmed yet, so the factor counts for it.
- **Sight only.** Foes still hear them, still notice who hits them, and still come when another foe calls for help. To keep a creature off
  someone whatever it noticed, use `Factions.RelatePair` above.
- **Factors:** 0 is never, for a foe that isn't alarmed yet; it doesn't shake off one that hunts them already. 1 gives your setting back (as
  `Reset` does), above 1 is from farther away. The game only looks among what is within the foe's own sight range or 64 metres, whichever is
  more, so a factor above 1 doesn't reach beyond that.
- **Two mods on one entity multiply**, as the game's own factors do: 0.5 from one and 0.8 from another make 0.4. `Of(...).Mine` is your mod's part.
  Setting it again replaces only your own.
- **How long:** for `seconds` (0 or more; above 86400 s warns once per mod), or until given back at 0. It also goes when the entity leaves the world, when the world stops and
  when the mod unloads. Someone who comes back is a new entity: set it again.
- **Where:** a server, or a world a client hosts. On a client that joined somebody's world `Available` is false, `Set` throws
  `NotSupportedException`, `Reset` does nothing and `Of` answers factor 1.

It counts from the next step. Capability: `npcai.sight`. How it works: [npc-internals.md](../../re/npc-internals.md) 3.8.

## BehaviourBlock rules
`RuleBlock { On, Every, Cooldown, Chance, When, Do }` sits in the game's own rule list (arsenal data): the game's rule walker decides when, a rule
can mix the game's kinds and Kiln's, and an unknown kind is ignored safely. Three kinds of condition and action, cheapest first:

**The game's own kinds** (data, no hook):

| C# | JSON | Game type |
|---|---|---|
| `Is.HealthBelow(f)`, `Is.HealthAbove(f)` | `{ "healthBelow": 0.5 }` | `EnemyHealthPercentageConstrain` |
| `Is.TargetWithin(m)`, `TargetBeyond`, `TargetBetween` | `{ "targetWithin": 4 }` | `DistanceConstrain` |
| `Is.InCombat`, `Is.InState(EnemyState...)` | `{ "inCombat": true }`, `{ "state": ["Combat"] }` | `StateConstrain` |
| `Is.HasTarget` | `{ "hasTarget": true }` | `HasCombatTargetConstrain` |
| `Is.TargetIsPlayer(bool)` | `{ "targetIsPlayer": true }` | `IsPlayerTargetConstrain` |
| `Is.TargetHealthBelow(f)` | `{ "targetHealthBelow": 0.3 }` | `CurrentTargetHealthPercentageConstrain` |
| `Is.HitWithin(s)` | `{ "hitWithin": 2 }` | `LastHitReceivedConstrain` |
| `Is.Chance(p)` (and the rule's `Chance`) | `{ "chance": 0.3 }` | `RandomChanceConstrain` |
| `Is.TargetAtHome` | `{ "targetAtHome": true }` | `IsTargetInHomeZoneConstraint` |
| `Act.Flee()` | `{ "flee": true }` | `TriggerStateConditionAction` WantsToFlee |
| `Act.BackOff(min, max)` | `{ "backOff": [3, 6] }` | `RunAwayAction` |
| `Act.Play(sequence)` | `{ "play": "<guid>" }` | `PlayActionSequenceAction` |
| `Act.Immune(bool)` | `{ "immune": true }` | `SetImmuneAction` |
| `Act.Pause(min, max)` | `{ "pause": [1, 2] }` | `PauseAction` |
| `Act.EnableFeature(f)`, `DisableFeature` | `{ "enableFeature": "Prowl" }` | `EnableFeatureAction` |
| `Act.SetPhase`, `Act.Attack`, `Is.InPhase`, `Is.Night` ... | see [npc-blocks.md](npc-blocks.md#behaviour) | |
| anything else | `Is.Game("Type", ...)`, `{ "type": "...", ... }` | the game's 50 kinds |

**Kiln's conditions that read the world**: code on the tick thread every half second, published to the table the game's job threads read:
`Is.EnemiesNear(count, metres)` (`{ "enemiesNear": [2, 10] }`, by the game's own check with Kiln's relations in it), `Is.AlliesNear(count, metres)`,
`Is.SummonsBelow(n)` (`{ "summonsBelow": 2 }`).

**Kiln's actions that change the world**: queued when the rule fires, run on the tick thread in the next step:
- `Act.Summon(creature, count, radius, seconds, side)`: a creature block (`"imp"`, `"mod:imp"`), a variant or a game creature, around it, on its side
  and after its target; `seconds` > 0 removes them after that. `{ "summon": { "creature": "imp", "count": 2, "radius": 3, "seconds": 30 } }`.
- `Act.Cast(delivery)`: a delivery (a projectile ...) from where it stands at its target, without an animation; compiled with the creature.
  `{ "cast": { "type": "projectile", "speed": 25, "range": 30, "onHit": [ ... ] } }`. For a cast with an animation, give it an attack with that
  `Delivery` and `Act.Attack`.
- `Act.Heal(fraction)`: `{ "heal": 0.1 }`. A fraction of zero does nothing.
- `Act.Apply(status, on)`: `{ "apply": "chilled", "on": "self" }`; `Act.Effect(effect, on)` for any effect.
- `Act.Custom(npc => ...)`: anything, with the whole API.

Queued actions are limited to 4 per creature and 64 globally per tick; excess work is dropped. Summons reserve capacity before awaiting a spawn:
at most 16 living or pending summons per summoner, 128 per mod, and 256 globally; at most 16 starts per tick. Summons may call helpers through three
generations. Summoning also requires the native lifetime observer; without it the action logs a refusal and skips the spawn. Failed spawns, deaths and unloads release capacity. These limits apply even without an `Is.SummonsBelow` condition. Summon radius is
0..200 metres and lifetime is 0..86400 seconds (finite). Use rule intervals and cooldowns for predictable pacing.

The shared kiln.creatures action queue captures entity and target lifetime tokens when a rule fires. Destruction invalidates the tokens before
an ID or address can be reused; the drain drops stale actions with a debug log. Managed callbacks drain one action at a time, so an earlier action
cannot redirect later work onto a replacement. World stops and unload discard pending work. If the lifetime observer is unavailable on a build,
the queue keeps its previous ID-based behaviour and warns once.

## How a brain moves its body (since 0.2.0-dev.28)
A creature with a `Brain` ([npc-blocks.md](npc-blocks.md)) is driven through a lease of the creature control broker
([services/creature-control.md](../services/creature-control.md)): when the creature appears, Kiln.Blocks asks for a
base lease (`PetFollow`) under its own owner, for the mod that defined the creature. The broker holds the game's AI
off (its perception with it), waits until the creature's current action has ended, and removes its `SteeringAgent`:
the game's steering program wrote the creature's movement input after every other writer, so before 0.2.0-dev.28
`MoveTo` changed nothing and brain creatures stood still. `MoveTo`, `Stop` and `Face` write only while the lease can
drive: in the step or two before it is granted, and while a higher lease holds the body (a rider), nothing is
written. When the brain stops (the creature is gone, the brain threw) or its mod unloads, the lease is released and
the broker gives the body back: its `SteeringAgent` (with its transient fields zeroed) and the game's AI. With
`creature_control` off, or when the broker refuses the lease or the lease fails before it drives (the body never got
ready, its action did not end within 5 s), the old behaviour stays: the AI is switched off, a warning is logged once
(and an info line for each failed lease), and the body does not walk. Because a brain creature's body is leased,
the broker's two removals apply to it: a body the broker cannot give back as it was is removed from the world, and
when the broker itself has to stop, every body it holds, brain creatures included, is removed at the next step.

## Mistakes, refused by name
`block creature warden, ai.flee.below: 2 is outside 0..1`; `ai.senseFilter: no sense filter "tokens": register it with Blocks.SenseFilter(...)`;
`behaviour.rules[0].do[0].summon: count 99 is outside 1..16`; `behaviour.rules[1].do[0].cast.onImpact[0]: this place has no target of its own ...`;
`behaviour.rules[0].when[0].chance: 7 is outside 0..1`. Each JSON condition or action names one kind; extra keys, null payloads, fractional counts, unknown states/features and reversed min/max pairs
are refused with the block and field. JSON property order does not matter. `kiln lint` checks the AI and rule shapes against the schema.

## Costs
Faction hooks retain a snapshot for each pointer check and read atomic table cells. With no effective relations the five hooks are taken out (after 64 rounds of that they stay in and answer nothing).
The destruction observer remains while lifetime tokens are tracked. `FoeSight` hooks one place of its own at the first setting: one small lookup for each foe and each candidate near it, without a lock or an allocation. With nothing set it answers at once. A SenseFilter is tick-thread work: keep it short and avoid blocking.
Summons, casts, heals and status effects also run on the tick thread. The older timings in [npc-internals.md](../../re/npc-internals.md) 3.6 predate
snapshot lifetime protection and are not measurements of the current implementation.

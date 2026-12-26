# Villager combat: orders and the two brains (since 0.2.0-dev.31.33, mod API 0.2.30)

Kiln provides the framework for villager companions that fight: a mod orders one of the game's survivors (Gunther
Galeforth, Hannah Reed, a crafter's assistant) to escort a player, hold a post or watch a base, and Kiln switches him
between his two brains. Asked for by Marshall (Living Legends: Sidekicks and Vanguards, RyrinsRealm/living-legends#1).

This page is the orders (`VillagerCombat`) and the brain switch. Which villagers can fight in a start, what their body is,
and how Kiln keeps a fighting villager alive (he goes down at 1 health instead of dying) are on
[villager-bodies.md](villager-bodies.md); the evidence and the plan are [docs/re/villager-combat.md](../../re/villager-combat.md).

| Layer | Where |
|---|---|
| API | Kiln.Creatures: `VillagerCombat`, `VillagerFightOrder`, `VillagerFightOptions`, the snapshot, result and events (`VillagerCombat.cs`, `VillagerCombatEvents.cs`) |
| Rules | Kiln.Creatures: `VillagerFights` over `IVillagerCombatGame` (`VillagerFights.cs`); the real game `GameVillagerCombat.cs` |
| Worker skip | kiln.routines: a hold with `KILN_ROUTINES_HOLD_SKIP_WORKER` (`kiln_routines.h`), Kiln.Creatures' `VillagerHolds.ForFight` |
| Enemy brain gate | kiln.creatures: `villager_brain`, `villager_brains_status` (`kiln_creatures.h`, "villager brains"; `native/services/creatures/brains.cpp`) |
| Moves | `VillagerMoves` (Kiln.Creatures, internal; lane vc-anim): VillagerCombat's internal style hooks (StyleWhyNot, StyleArsenal) are its `WhyNot` and `Arsenal` ([villager-moves.md](villager-moves.md#the-internal-contract-for-villagercombat)) |
| His own arsenal | Since 1.0, `VillagerArsenals` (Kiln.Creatures, internal, `VillagerArsenals.cs`): an NPC block's own attacks and rules on his order's arsenal ([Styles](#styles)); the NPC side is Kiln.Blocks' `VillagerMinds` |
| Tests | `managed/tests/Kiln.Blocks.Tests/VillagerFightTests.cs` (and `VillagerCombatStyleTests` there; since 0.2.0-dev.33.2 `ClearTarget` and `VillagerTargetChangedEvent` there, `managed/tests/Kiln.Contract.Tests/CreatureForgetTargetTests.cs` for `ForgetTarget` and `native/services/creatures/tests/prefer_test.cpp` for `target_forget`); `native/services/routines/tests/routines_test.cpp` (skip-worker holds); `native/services/creatures/tests/brains_test.cpp`; since 0.2.0-dev.32.3 the gate over kiln.world's real wraps on an `enemy01` fixture (`native/services/world/tests/wraps_test.cpp`, `brain_gate_on_enemy01`) and the row from the first tick (`managed/tests/Kiln.Contract.Tests/ServiceStartTests.cs`); since 1.0 a villager's own arsenal (`managed/tests/Kiln.Blocks.Tests/VillagerArsenalTests.cs`) |

## What a mod writes

```csharp
// a Sidekick joins the player (instead of Villager.Follow)
var r = VillagerCombat.Fight(gunther, new VillagerFightOrder.Escort(player.Entity));
if (!r.Ok) Context.Log.Info($"Gunther stays home: {r.Refusal} ({r.Reason})");

// a Vanguard: a civilian at his base until a hostile comes within 25 m, then he fights; calm again after 10 s
VillagerCombat.Fight(hannah, new VillagerFightOrder.Watch(basePost));

// a Vanguard who fights from the start, at a gate
VillagerCombat.Fight(oscar, new VillagerFightOrder.Hold(gate, Radius: 15, Leash: 30),
    new VillagerFightOptions { Style = VillagerFightStyle.DualDaggers, Level = 30 });

// they go home
VillagerCombat.Stand(gunther);
```

| Member | |
|---|---|
| `VillagerCombat.Available` | capability `villagers.combat` (below) |
| `CanFight(v)` | his template got a combat body in this start |
| `Get(v)` | his fight now (`VillagerCombatSnapshot`: mode, order, target, health, level, style, owner); null without an order |
| `Fighting` | every villager with an order: fighting, downed, or watching a post as a civilian |
| `Fight(v, order, options?)` | he fights: a new order with new options (a second Fight of the same mod replaces both) |
| `Order(v, order)` | a new order while he has one, his options as they are |
| `Stand(v)` | back to civilian: his routine resumes where he stands, his body's own values come back, a downed villager gets up |
| `ClearTarget(v)` | he forgets the target he has now (since 0.2.0-dev.33.2): his threat memory of it and his pick go in the coming step; [Dropping a target](#dropping-a-target) |

Tick thread, server side (a dedicated server, or a game that hosts its world).

### Orders

| Order | He | Ends |
|---|---|---|
| `Escort(Player, Distance = 4, CatchUp = 40)` | follows the player (the game's own guard order on the player, kept by Kiln), fights who hurts the player and what the player hits; beyond `CatchUp` m (0: never) he is teleported next to the player with Kiln's teleport (since 0.2.0-dev.31.34 not while the player glides, falls or flies, Kiln's character flight included: once they have landed) | the player leaves the world: he stands down (`PlayerLeft`) |
| `Hold(Post, Radius = 15, Leash = 30)` | holds the post: the post is his enemy brain's home zone. Away from it with no target, he walks there with the game's own walk home and stays there ([Walking to the post](#walking-to-the-post)); his worker stays skipped, so the game never takes him home to his bed. He takes on hostiles within `Radius` m, on his way there too, and walks back to the post once the fight ends. He goes no farther than `Leash` m from the post after an enemy ([The leash](#the-leash)) | `Stand`, another order |
| `Watch(Post, AlertRadius = 25, CalmAfter = 10 s)` | lives his own life (a civilian) until a hostile comes within `AlertRadius` m of the post; then he fights as a `Hold` of it without a leash (`Alarm`), and once no hostile was near for `CalmAfter` he is a civilian again (`Calm`) and keeps watching | `Stand`, another order |
| `Attack(Target)` | goes for the target (the game's threat, held as his target and held again every 4 s) | the target is gone or dead: he stands down (`TargetGone`) |

A Watch is the mod's order, not Kiln's: Kiln never makes a villager fight by itself. Its check runs once a second
(the creatures hostile to the players' side within `AlertRadius` of the post); a player talking with him holds the alarm
until the talk is over.

#### Walking to the post

Since 0.2.0-dev.33, a `Hold`, and a `Watch` while alarmed, walks him to the post when he stands away from it with no
target. Before, he did not: the game's enemy brain walks home only when a fight ends (its `ReturnHome` state follows
`Combat` or `Investigate`, never `Idle`), so with no hostile near a villager held at a far post stayed where he stood. A
walk back after a fight also stopped `Leash` m short of the post, because the post's radius was `Leash`.

- **The walk is the game's.** Kiln starts his enemy brain's `ReturnHome` toward the post (kiln.creatures'
  `villager_return_to_post`, [below](#native)). The game's path walker takes him there on the navigation grid, which the
  game keeps near players. The walk ends within 1.5 m of the end of the path (the post's radius). No teleport.
- **At the post** means within 2 m across and 3 m up or down. Away from it with no target, Kiln starts the walk again 3 s
  later. A walk still under way to the same post is left alone. A walk that brought him less than 1 m nearer doubles the
  wait, up to 24 s: a post the grid cannot reach (in the air, behind walls) costs a path query per wait. The game's walk
  gives up at the path walker's first `Stuck` or `TargetNotReachable` answer once 0.5 s have passed since the walk
  started, as its own walk home does (no Stuck retries: villager bodies lack the game's `UseTaunt` feature). Before 0.2.0-dev.33.2 Kiln started the walk with a start
  time of 0, so the walker's first such answer ended it at once and he could stand still, his brain going `Idle` ->
  `ReturnHome` -> `Idle` on each try (a report with a target 16-20 m away). Where there is no grid yet (no player near),
  the walk may instead wait for the grid's query in `ReturnHome` (not seen in a game). At the post he stands in his
  brain's `Idle`.
- **kiln.log says when a walk gets him nowhere** (since 0.2.0-dev.33.2): `villagers.combat: villager <id>: the walk to
  his post (x, y, z) got him 0.3 m nearer in 3 s, 17.8 m from it (path walker TargetNotReachable, last path result
  NoPathFound); next walk in 6 s`, the path walker's state and the grid's last answer by the game's own names. The 1st,
  2nd, 4th, 8th... such walk of one order in a row, so a post he never reaches costs a few lines. A new run (the order
  sent again, or a target that came and went) starts its lines at most once a minute per villager.
- **Fights first.** With a target he fights where the fight takes him; a hostile that comes near while he walks there
  turns the walk into a fight (the game's `ReturnHome` to `Combat`). When the fight ends, the game's own `ReturnHome`
  walks him back.
- **Another order ends the walk.** A new order, `Stand`, a calm `Watch` or a downing ends a walk to the post at once
  (his brain back in `Idle`), so an `Escort` does not first finish the walk to the old post.

#### The leash

Since 1.0, a `Hold`'s `Leash` is how far from the post a guard goes after an enemy: 30 m unless the order says otherwise.
Before 1.0 the number was checked and then limited nothing, so he followed any fight as far as it went.

- **Senses and hits from behind.** The game spots an unspotted hostile only inside a 90° forward view cone (`Radius` keeps an
  alarmed target in range once seen; it does not spot behind him). A hit from outside that cone sends him to investigate the
  attacker's position (`Investigate` on, with `Awareness`, `investigateSetup.useSuspiciousSequence` and
  `awarenessSetup.checkFriendHitDistance` off so neither noises nor nearby friend hits pull him off post), turning him around
  to engage. Hits from beyond his `Leash` do not start an investigation outside it. An `Escort` keeps `GuardOptions.Focus`
  (`Awareness` and `Investigate` off while following a player).
- **An enemy that leaves the leash is let go.** Once it stands farther than `Leash` m from the post, he attacks it no more.
  Within about a quarter of a second Kiln makes him forget it and ignore it. He walks back to the post and takes on others.
  The distance is the game's own: from the post to where the enemy stands, in a straight line, up and down included.
- **He does not answer from a distance either.** While its target is outside, the game lets no attack of his start, from
  where he stands too, also with a bow or a spell. **So an enemy that shoots at him from beyond the leash can hit him
  without an answer.** There are two ways out: a longer `Leash`, or `Leash: double.PositiveInfinity`, which is no limit (what
  every Hold did before 1.0).
- **Each hit can turn him toward it for a moment.** The game makes an attacker his target even when he ignores it. Kiln calls
  him back at its next look, up to a quarter of a second later, so under steady fire he may step toward the shooter again and
  again. He does not leave the leash for it.
- **It is his again when it comes back:** at once within 80 % of the leash, or after it has stayed inside the leash for
  10 seconds. An enemy that walks to and fro across the edge therefore does not turn him round each time.
- **On his way to a far post** the leash counts from the post as well: he passes by enemies that stand beyond it.
- `Leash` is at least `Radius` and has no upper limit. `Watch`, `Escort` and `Attack` have none of their own. A villager whose
  NPC block sets [`ai.leash`](../modding/npc-blocks.md#with-combat) has that one besides: in every `Hold` (the shorter of the two
  counts), in a `Watch`'s fight from its post, and in an `Escort` from the player.
- **What a mod set for the two stays.** He ignores the enemy through a mark of Kiln's on top of `Factions.RelatePair`, for this
  guard and this enemy alone. The mod's own value is kept under it, can be set or cleared meanwhile, and counts again
  afterwards. The mark goes with the order (another order, `Stand`, a downing, the mod's unload), with either of the two,
  and with the world. The same `Hold` sent again goes on as it was.
- A target that a mod's `CreatureRef.PreferTarget` holds on him stays his target; beyond the leash he does not attack it.
- **Where a part is missing** (a game build Kiln does not know yet), the order still stands and kiln.log says what is missing,
  once: without the game's own field Kiln still calls him back; without the mark he does not chase the enemy, but looks at no
  one else while it is his target.

Not yet seen in a running game.

### Options

`VillagerFightOptions` (values of his fight only; none is saved, and `Stand` gives his body its own values back):

| Option | Default | |
|---|---|---|
| `Style` | `SwordAndShield` | the moves he fights with ([Styles](#styles)) |
| `Level` | null | tested 1 to 60 (higher positive values warn once); null: the escorted player's level for an `Escort`, else 1. His health follows his level (the game's enemy scaling) |
| `HealthFactor` | 1 | tested 0.1 to 10 (other positive finite values warn once), on his maximum health at his level (his private copy of `EnemyScaling.enemyLevelScaling.healthScaleFactor`, [below](#health)) |
| `DamageFactor` | 1 | tested 0 to 10 (higher finite values warn once), on the damage he deals |
| `Targetable` | true | enemies may hit him while he fights; false: no hit lands on him and no enemy targets him |
| `Downed` | `VillagerDownedPolicy.Default` | what a lethal hit does ([villager-bodies.md](villager-bodies.md#downed)): down 20 s at 1 health, then up at a quarter of his health, a civilian walking home |
| `Range` | null | since 0.2.0-dev.33.3: the game's Ranger or Mage behaviour and the distance he keeps ([Ranged and caster villagers](#ranged-and-caster-villagers)); null: his brain's own (melee) |

An impossible distance, radius, factor, level, style or policy (zero/negative where positive is required, non-finite, `Leash < Radius`) throws (`ArgumentOutOfRangeException`, `ArgumentException`); values outside the tested ranges warn once and proceed ([limits](../modding/limits.md#known-to-work-and-above-it)). A refusal of the game's state is a `VillagerCombatResult` with `Ok` false.

### Styles

A fighter plays the player's own attack sequences: one arsenal per style, Kiln's own ([villager-moves.md](villager-moves.md#the-move-sets)),
set on him with every order (his body's own arsenal, a creature's attacks, does nothing on a villager's body, so Kiln never
falls back to it). In this build:

| `VillagerFightStyle` | |
|---|---|
| `Unarmed` | 2 punches |
| `SwordAndShield` (the default) | the 3 slashes (the heavy blow is left out: its hit needs the player's weapon tag) |
| `DualDaggers` | all 4 moves |
| `Greatsword`, `Hammer` | refused: every hit needs the player's weapon tag, which a villager's body does not carry yet |

`Fight` and `Order` ask first: a style whose moves cannot play here (one refused above, or a start whose villager graph did
not get the player's combat moves: `anim.villager_states`) is `NotCombatReady` with the reason, and nothing changes (a
fighter keeps his fight). Since 0.2.0-dev.33.33 the graph judged is the one that villager uses (`Villager.AnimationGraph`: a data
rule can point its template at another), and the reason names the state it does not enter. Where Kiln cannot tell which graph
that is, or cannot read it, the order is taken and kiln.log says once what to look at. The villager graph holds every style whenever a body was made, so this build does not check a
style against the `Styles` of the villager's own block.

Since 1.0, a villager whose `NpcBlock` has `combat` and a `behaviour` with attacks or rules
([npc-blocks.md](../modding/npc-blocks.md#ai-and-behaviour-for-a-villager)) gets an arsenal of his own on top of the style's
(`VillagerArsenals`). His order's arsenal is then a Kiln arsenal that starts from the style's moves (or their reach variant)
and adds his attacks and rules after them: one per base arsenal, written under his NPC's own owner the first time an order
of his needs it. Every other villager with that style keeps the shared arsenal. If the writer refuses his additions, the
server logs it once and he fights with the style's moves alone; the order stands. When his NPC's mind finds him or lets go
of him, his order's arsenal is set again at once (`VillagerFights.Rearm`), and his own arsenal is removed only after that.

`VillagerCombat` styles supply attack moves only and do not spawn a weapon mesh of their own. To draw a held weapon or
shield in a fighting (or civilian) villager's hand, set a visual override via [`Kiln.Visuals`](visuals.md#villagers-and-npcs)
with `VisualOverrideFlags.ApplyWhenEmpty` (for example
`Visuals.Set(villager.Entity, VisualOverride.Show(VisualSlot.MainHand, weaponItem, flags: VisualOverrideFlags.ApplyWhenEmpty))`).
Held visual entities replicate to both vanilla and Kiln clients and follow the villager's hand bones during swings.

### Ranged and caster villagers

Since 0.2.0-dev.33.3 (ask S). The game's archers and casters run the same enemy brain as its melee enemies; what makes them
keep their distance is data: the brain's class (Melee, Ranger, Mage) and a preferred-distance band (docs/re/villager-ranged.md).
`VillagerFightOptions.Range` sets both on his private brain copy, so he moves like the game's rangers and casters: he
keeps the band, and with no attack ready he does not close in.

```csharp
VillagerCombat.Fight(archer, new VillagerFightOrder.Escort(player.Entity), new VillagerFightOptions
{
    Range = VillagerFightRange.Ranger(preferred: 10, variation: 2) with { AttackFrom = 6, AttackTo = 14 },
});
VillagerCombat.Fight(mage, new VillagerFightOrder.Escort(player.Entity), new VillagerFightOptions
{
    Range = VillagerFightRange.FromTemplate("Enemy_Skeleton_Mage01") ?? VillagerFightRange.Mage(),   // the game's own caster values
});
```

| `VillagerFightRange` | |
|---|---|
| `Class` | `VillagerFightClass.Melee`, `Ranger` (the default) or `Mage`: the brain's `enemyClass` |
| `Preferred`, `Variation` | metres, zero or more (the game's own longest band is 22 ± 13; no Kiln limit): the band he keeps while not engaged (Ranger: 10 ± 2, Mage: 12 ± 3) |
| `Engaged`, `EngagedVariation` | metres, zero or more: the band once engaged |
| `AttackFrom`, `AttackTo` | null: his style's moves start only within their reach. Set: a Kiln copy of his style's arsenal whose moves may start from `AttackFrom` to `AttackTo` m (one arsenal per band, kept to a quarter metre, for the rest of the process). What plays then is [Choosing each attack](#choosing-each-attack)'s to decide: a melee move swung from 10 m hits nothing |
| `DisplayName` | never empty ("Ranger 10 ± 2 m") |

`Ranger(preferred, variation)` and `Mage(preferred, variation)` derive the engaged band (0.8 and two thirds of the
preferred distance); `FromTemplate(name)` copies a game enemy's class and bands (server, tick thread, `kiln.gamedata`).
A value the game cannot hold (negative, not finite, beyond a float, `AttackFrom` above `AttackTo`) throws `ArgumentOutOfRangeException` before anything changes; Kiln sets no other limit. `Stand` and a new order without a
range give his brain its own values back.

Since 1.0, Kiln adds bow, staff and wand poses to the villager graph. A ranged sequence can fire at his selected
combat target using the items you give him ([ranged villagers](../modding/ranged-villagers.md)).
Since 0.2.0-dev.33.33 a mod can add a state of its own for
villagers ([animations.md](../modding/animations.md#for-villagers-too)).

### Choosing each attack

Since 0.2.0-dev.33.3 (ask S). `VillagerAttacks.Choose(chooser)` adds a callback Kiln asks each time a fighting villager's
brain wants to start an attack; it answers with a `VillagerAttackChoice`:

| Choice | What happens |
|---|---|
| `Default` (or null) | the brain's own attack, one of his style's moves |
| `Sequence(guid)` | a game sequence, started as `Abilities.TryPlaySequence(villager, guid, SequenceOptions.Default)`: the sequence guard, and a `SequenceCostEvent` first ([abilities.md](abilities.md#costs-for-villagers-and-creatures-since-020-dev333)), where a mod gives him the bow and arrows a shot needs or pays its cost |
| `Ability(id)` | a registered ability, cast as `Abilities.Cast(villager, id)` (its checks and `AbilityCastEvent`) |
| `Handled(hold)` | the chooser started the attack itself (`Abilities.TryPlaySequence` with his own items, its own damage) or none; the brain starts none for `hold` (any length: the mod's own; it ends early when his fight ends or the chooser is disposed or its mod unloads) |

```csharp
var bowShot = new Guid("ca6fdde3-8890-42d5-bf3f-1e216a87ceec");
var choosing = VillagerAttacks.Choose(ask =>
{
    if (!archers.Contains(ask.Fight.Villager.Entity)) return null;           // not mine: his own moves
    var shot = Abilities.TryPlaySequence(ask.Fight.Villager.Entity, bowShot, SequenceOptions.Default with
    {
        UsedItem = bows[ask.Fight.Villager.Entity], Ammunition = arrows[ask.Fight.Villager.Entity],
    });
    return shot == SequencePlayResult.Started
        ? VillagerAttackChoice.Handled(TimeSpan.FromSeconds(1))
        : VillagerAttackChoice.Default;                                      // out of arrows: his own moves
});
```

- **When:** the brain decides when (his target, range, cooldowns, `Range`); Kiln asks when it wants to start one. While a
  chosen sequence or ability runs, the brain starts none of its own (at most `VillagerAttackChoice.MaxHold`, 10 s); then
  the next attack asks again. A choice that cannot start (the guard, a cost refused, an ability on cooldown, kiln.abilities
  not here) skips that attack: nothing half-started, the brain asks again half a second later.
- **Order:** the choosers of the mod that gave him his order first, then every other in the order they were added; the
  first answer other than `Default` wins and the rest are not asked. A chooser that throws counts as `Default` (logged once).
- **One order per ask:** an ask belongs to the order he had when it was made. A chooser, or a `SequenceCostEvent` or
  `AbilityCastEvent` handler of its choice, that changes his order (`Fight` or `Order`, even with the same order object,
  or `Stand`) ends that ask: the rest are not asked, a choice that did not start is dropped with no wait, and his brain's
  next attack asks again under the order he has then. A sequence or ability that did start runs on, held as usual.
- **Cost:** one call per attack; nothing at all while no chooser is registered. Kiln looks at which arsenals fighting
  villagers use twice a second, so the first attack of a new fight can be the brain's own.
- **Where:** the server, or the host of a hosted world, on the tick thread between steps; never a joined client. Dispose
  the result to take the chooser off; it also goes when the mod unloads.
- **Refused:** where the attack hooks are missing on a build, villagers keep their own attacks (logged once per arsenal). Any
  number of arsenals can wait for a chooser.

### Health

`HealthFactor` scales his maximum health at his level. Static evidence (capstone, server 27235125 `0x131a10` and client
27234833 `0x3743e0`): the game's `enemy_scaling` reads `EnemyScaling.enemyLevelScaling.healthScaleFactor` (`+0x1c`; times
the player-count factor when `playerCountScaling.scaleHealth`) and passes it to MaxHealth, which multiplies the level's
health by it last; `enemy_scaling` writes `Health_Max_Base` and scales `Health` proportionally when `prevLastLevel != 0`.
It reads `EnemyScaling` through his template slot (the program's template list), so Kiln's private copy is his alone, and
skips when neither `DynamicEnemyScaling.lastTargets` nor `lastLevel` changed. When an `EnemyScaling` copy change, reset
or refresh changes what he reads, `kiln.creatures` clears `DynamicEnemyScaling.nextUpdateTime` and sets `lastLevel` to a
non-zero sentinel (so injured villagers keep proportional health), so changing `HealthFactor` at the same level, returning
it to `1`, or calling `Stand` followed by `Fight` rescales on the next step. An order that leaves the factor and the level
as they were (`Order`, or `Fight` with the same options) re-scales nothing: a re-run at the same base would set his health
to its share of the base and undo a `Combat.RaiseMaxHealth` raise. A `Level` write clears `nextUpdateTime` only (the game
re-scales a changed level by itself).

### Dropping a target

Since 0.2.0-dev.33.2. `VillagerCombat.ClearTarget(v)` makes him forget the target he has now (`Get(v).Target`), and
`Creatures.Of(v.Entity).ForgetTarget(target)` does the same for any creature and any one target. Both ask the game for its
own reset, which runs in the coming step under the calling mod: every threat slot (the game's `DynamicAggro` memory) that
names the target is cleared, and his current pick is dropped when it is that target, so he chooses again from what else he
senses.

It is **one forget, not a ban**: it does not stop him from choosing the same animal again when he sees it again. To keep him
off it, set the pair as well. This is the whole recipe for a villager who keeps re-picking a fleeing deer:

```csharp
// drop it now, and keep him off it for 30 s (the pair); the call order does not matter
if (VillagerCombat.Get(gunther) is { Target: var deer } && !deer.IsNone)
{
    Factions.RelatePair(gunther.Entity, deer, Relation.Neutral, seconds: 30);   // he skips it when he looks for an enemy
    VillagerCombat.ClearTarget(gunther);                                      // and forgets it at once
}
```

- A target his mod's own `Attack` order holds (a held target, [Orders](#orders)) stays his pick: the hold wins, and the
  threat slots still go. Stand him down or order him again to let it go.
- The target may be gone already: its slots are cleared all the same.
- `ClearTarget` is not an order: any villager with a combat body takes it, whichever mod's order holds him, and an order
  does not change. With no target it answers `Ok` and does nothing.
- Nothing changes on the call itself; read `Get(v).Target` after the next step. A handler of `VillagerTargetChangedEvent`
  ([Events](#events)) hears the change.
- Server side. A joined client has no server world: `ClearTarget` answers `Unavailable` there, `ForgetTarget` throws
  `NotSupportedException`. Not seen in a real game yet ([below](#not-seen-in-a-real-game-yet)).

### Refusals

| `VillagerCombatRefusal` | When |
|---|---|
| `Unavailable` | `villagers.combat` is off (the reason says which part), or kiln.routines, kiln.creatures or kiln.combat refused a part of the switch: he stays (or is again) a civilian; `ClearTarget` also when the game's target write is not there (no server world, a build without its layout) |
| `NotCombatReady` | his template has no combat body in this start, or he is no villager, or his style's moves cannot play here ([Styles](#styles)); `ClearTarget` only the first two |
| `Busy` | a player is talking with him (the game's dialogue): try again after the talk. Only `Fight` and `Order` answer it: `Stand` never does |
| `PlayerOffline` | the escorted player is not in the world |
| `Downed` | he is down and gets up on his own (his policy's time). A villager who stays down (`StayDown`) takes an order and gets up at his recover health |
| `OrderedByAnotherMod` | another mod's order holds him: that mod stands him down first (or unloads) |
| `Other` | the reason says: his attack target is gone, he has no order to change; for `ClearTarget` since 0.2.0-dev.33.2: he is gone, or the call is not from mod code |

### Events

Posted on the tick thread after the change:

- `VillagerCombatChangedEvent`: `Villager`, `From`, `To` (`VillagerCombatMode`: `Civilian`, `Fighting`, `Downed`), `Order`
  (null once he has none), `Reason` (`VillagerCombatChange`: `Order`, `Stand`, `Alarm`, `Calm`, `Downed`, `Recovered`,
  `PlayerLeft`, `TargetGone`, `ModUnloaded`, `Gone`, `Refused`), `Owner`, and since 0.2.0-dev.31.35 (mod API 0.2.32)
  `Refusal` and `RefusalReason`.
  - **`Refused`** (Living Legends #39): Kiln took the order, then the game refused a part of the brain switch: on a later
    step (a sleeper's or seated villager's switch waits for him to get up; a `Recover` switches him back after a downing),
    or for a new `Fight`/`Order` that replaced an order he had. He is a civilian again (`To` is `Civilian`). A `Watch`
    stays his and he keeps watching (`Order` is the watch); any other order is gone (`Order` null). `Refusal` (the
    `VillagerCombatRefusal`, `Unavailable` today) and `RefusalReason` (words for a log line) say why; for every other
    change they are `None` and null. A first order the game refuses at once posts no change: the `Fight` result says it.
- `VillagerDowningEvent`: a lethal hit downed him. `Attacker`, his `Policy`, and `Then`, which a handler may set for him
  alone (`GoHome`, `Recover`, `StayDown`); the policy's time and recover health stay. It is posted once he is down, so a
  handler may call `Stand` (or `Fight`/`Order` when he stays down) for him; since 0.2.0-dev.33.4 the `Downed` change that
  would follow is then left out, as the call posts its own change, and a `Then` the handler set is not carried out for a
  villager who is no longer down.
- `VillagerRecoveredEvent`: he is up again (`Outcome`: `GoHome` a civilian, `Recover` fighting on, `StayDown` when his
  mod stood him up or ordered him again; `Health`). It is posted once his mode, brains and order are set (since
  0.2.0-dev.32.36), so a handler may call `Stand`, `Fight` or `Order` for him; when that call ends his order, changes
  his mode or gives him a new order (a `Stand` after `Recover`, a `Fight` after `GoHome`, a `Fight` after `Recover`), the
  change that would follow (`Recovered`, `Refused`, or the `Order` / `Stand` change of the call that got him up) is left
  out, as the call posts its own, so the last change a mod hears says where he is. Since 0.2.0-dev.33.4 that holds for
  every case above: before it a `Fight` or `Stand` that got him up from `StayDown`, or a new order after `Recover`, was
  followed by a stale change.
- When a handler's call posts its own change, that change starts from the mode he has in the handler: `Downed` in a
  `VillagerDowningEvent` handler (the change into `Downed` is not posted), `Fighting` or `Civilian` in a
  `VillagerRecoveredEvent` handler, as the recovery set it (the change out of `Downed` is not posted). A mod that follows
  the changes' `From` and `To` takes the event itself as that step. Without such a call the order is as before: the
  event, then its change.

- `VillagerTargetChangedEvent` (since 0.2.0-dev.33.2): his combat target changed. `Villager`, `Previous` and `Target`
  (`EntityId.None` for none: `Acquired` when he had none before, `Lost` when he has none now) and `Owner`. Kiln looks at his
  target about four times a second for every villager a mod ordered (a `Watch` still a civilian, or a downed villager
  too) and posts one event per change it sees, whoever made it: the game's own pick, an `Attack`, a `ClearTarget`. Two
  changes inside one look are one event from the first to the last. A villager no mod ordered is not looked at (kiln.creatures'
  `CreatureTargetEvent` is the event of every creature with enemy AI). Nothing is read while no handler exists; the first look
  after one is added takes the target he has and posts nothing. Handlers run on the tick thread with the other villager events
  and go with their mod at unload. With `Factions.RelatePair` this makes a veto that needs no polling:
  `Factions.RelatePair(e.Villager.Entity, e.Target, Relation.Neutral, 30)` and `VillagerCombat.ClearTarget(e.Villager)` for a
  `Target` the mod does not want him to fight.

Hits and kills by and on him are kiln.combat's damage and death events, with him as the attacker or the victim.

## The two brains

A villager with a combat body carries the game's villager worker (`npc_active_behavior`: routines, sleep, talk, the way
home) and the enemy brain of his body (`enemy01`). Both write his `Actor`, `ActorInput`, path walker and locomotion, so
Kiln lets exactly one move him on a step:

| His mode | Villager worker | Enemy brain | Villager guard |
|---|---|---|---|
| Civilian (no order, or a calm Watch) | runs | off (from his first step) | `Civilian`: no hit lands, no one targets him |
| Fighting | skipped altogether | on, with the `Combat` feature, his order applied | `Fighting` (targetable or not) |
| Downed | skipped (he lies where he fell, playing `SM_Main/Die_FullBody` then looping `SM_Die_Idle_Fullbody/Death_Loop` when the graph his template names enters them: Kiln's merged villager graph, or since 0.2.0-dev.33.33 another one a data rule put there; otherwise he stays on his feet) | off (active path walker stopped) | `Downed` |

- **The enemy brain gate (kiln.creatures).** A villager's enemy brain is off unless an order turned it on, from his first
  enemy01 update: kiln.creatures puts a Before stage on the game's `enemy01` program in the server world (kiln.world's
  program wraps) that writes `DynamicEnemy01BehaviorState.enabled` of each villager in the slice before the program reads
  it (the per-entity function skips the rest at 0). Slices of the game's enemies are never touched. In the first world of
  a process kiln.world knows the world's programs from its first Pre on, so the stage is asked for there and applied in a
  later Pre; until then each Pre writes the switch of every villager with a body (kiln.world's index, looked up at each
  Pre). If kiln.world refuses the stage, Pre goes on writing it and looks every 25 steps (`villagers.combat` is off then; a
  villager who appears between two looks has the game's switch for those steps).
  Nothing of this runs in a start without villager combat bodies (`villagers.combat.body`). A mod's own AI switch layer
  (`CreatureRef.AiEnabled = false`) on a villager keeps his brain off too.
- **The worker skip (kiln.routines).** While he fights, his one kiln.routines hold carries `KILN_ROUTINES_HOLD_SKIP_WORKER`:
  the game's villager worker does not run for him at all (no command, no interrupt pass, no state machine, no way home,
  no unstuck step: the teleports home and to his bed of a walk that makes no headway, npcs.md "The game's unstuck step").
  His villager state, his `NpcCommon` and his saved home stay as they were. It reuses the holds of 0.2.0-dev.31.33
  (`Villager.HoldAt`, a Follow's hold): a Follow's or a HoldAt's hold that outlives the fight goes on without the flag.
- **The switch's order.** Into a fight: his worker is skipped first, then his enemy brain goes on. Both start with the next
  step: kiln.routines takes a hold from its next Pre, and kiln.creatures counts an "on" from its next Pre too (an order comes
  from a mod, after every native Pre of its step, so an "on" at once would give him both brains for the rest of that step).
  Out of it: his enemy brain goes off at once, then his worker runs again from the next Pre (a step with neither brain is
  safe). If the game refuses a part, he is a civilian again, the switch first. A villager in bed, seated, at work or eating gets the game's GoTo
  first (it takes a villager out of any state but Start) and the switch follows once he is up (at most 3 s).
- **Never the game's Reset.** Neither the switch nor an order writes his home (`ActiveNpcStateSaved.spawnPosition`) or
  sends the game's Reset; the enemy brain never writes his home (its write list). An escort's catch-up is Kiln's teleport,
  a post is his enemy brain's own home zone. So his bed stays his ([npcs.md](npcs.md#villagers-follow-stay-home-and-bed-since-020-dev3132)).
- **Kiln's own commands.** A `Fight` ends a `Follow`, `Stay` or `HoldAt` of his. While he fights, the game's commands
  (Kiln's `GoTo`, `Teleport`) are not taken: his worker does not run. A `Follow` or `Stay` started while he fights is not
  refused: its GoTo is not taken, but its catch-up (Kiln's teleport) still moves him, so stand him down first.
  Since 0.2.0-dev.32.2, a `HoldAt` whose walks repeatedly end without progress raises
  [`VillagerHoldUnreachableEvent`](npcs.md#a-spot-he-cannot-reach-since-020-dev322): the hold stays, and its owner chooses
  whether to release him, change the spot or ignore it. Its read-only payload is `Villager`, `Spot`, `At`, `Owner`,
  `Attempts` (three stalled walks) and `Reason` (`NoGround`, `InsideGround`, `NoPath`, from one ground ray after the
  stalls). It is separate from `VillagerHoldMovedEvent`, which reports the game's teleports off a held spot. Stand him
  down before expecting a `HoldAt` to walk him: the enemy brain, not the held villager's worker, moves a fighter.
- **Back home.** After `Stand` (or a downing's `GoHome`) his routine resumes where he stands. Beyond his leash (bed radius
  + 1 m from home, 51 m for the game's villagers) the game takes him home with its own teleport; nearer, his routine walks
  him there.

Every layer a fight puts on his enemy brain (level, damage, the Combat feature, his private copy's guard distances, home
zone, its radius and aggro range, the held target) belongs to Kiln's own owner `kiln.villagers:combat`: a mod's own
`CreatureRef` layers on him are its own, and `Stand` drops only Kiln's.

## Owners, worlds and saves

- **One mod owns a villager** while its order lasts: another mod's `Fight`, `Order` and `Stand` are refused
  (`OrderedByAnotherMod`). Who of the players may give an order is the mod's rule.
- **A mod's unload** stands its fighters down (`ModUnloaded`).
- **A world's stop** ends every fight (no event: its villagers are gone); the next world starts with none.
- **Saves.** Nothing of a fight is saved. After a load every villager is a civilian; the mod orders him again (from its
  world data, when he is in the world). His home and bed are as they were.
- **Multiplayer.** The server (a dedicated server, or the host) decides; a joined player's game sees the villager as the
  server moves him. Every client needs the same bodies, which the villager combat block's `"clients": "mod"` asks for.

## Capability `villagers.combat`

Since 0.2.0-dev.32.3 the row is always there: Kiln.Creatures reports it at Kiln's first service tick, whatever mods use it,
then every 25 steps and at each order (Living Legends #52: before, it came with Kiln.Creatures' first use only, so a world
whose mods had only asked the row, or never ordered a fight, had no `villagers.combat` row in `capabilities.json` at all).
It is available, or unavailable with the reason of the first missing part:

| Part | Off when |
|---|---|
| the villager death guard | kiln.combat's `combat.villager_guard` is off, or no villager combat bodies in this start ([villager-bodies.md](villager-bodies.md#capabilities)) |
| the worker skip | kiln.routines older than 0.2.0-dev.31.33 (no `hold_flags`), or `routines.decisions` off |
| the brain gate | kiln.creatures older than 0.2.0-dev.31.33, or kiln.world refused its stage on enemy01, or the stage cannot reach a villager's switch (`faulted`; Pre still writes the switch) |

The brain gate's reason is the gate's own words after `the villager brain gate is off:`. When kiln.world has no slot view of
`enemy01` (its stage cannot reach `DynamicEnemy01BehaviorState`), the gate fails at once and the reason is kiln.world's, for
example `enemy01's Before stage: no slot view: the engine's iterator counts differ from kiln.world's view of the program's
descriptor: Pre writes only`. Until 0.2.0-dev.32.3 kiln.world had no slot view of `enemy01` at all: the game's `enemy01`
declares `other_write_unser` (`DynamicEnemyMarker, Velocity`) on both builds (server 26430253, client 26430625), a list
kiln.world's layout did not model, so the gate was off on every dedicated server and hosted world (Living Legends #52).
kiln.world models it since ([docs/re/world.md](../../re/world.md), "other_write_unser, all_read and all_write"). Static
checks of both builds establish the slot layout, and host tests show the gate reaching the switch on an `enemy01` fixture;
this fix has not been verified in a real game.

While it is off, `Fight` and `Order` answer `Unavailable` and every villager with a body keeps his enemy brain off.

## Native

- **kiln.routines** (since 0.2.0-dev.31.33): `hold(owner, npc_id, KILN_ROUTINES_HOLD_SKIP_WORKER)`; holding a held
  villager again sets the hold's flags; `hold_flags()` (any thread) says which flags this kiln.routines takes. Counter
  `skipped workers` in its `counters` log line.
- **kiln.creatures** (since 0.2.0-dev.31.33): `villager_brain(owner, entity, on)` (tick; a layer of `owner`, released with
  it; an on counts from the next Pre and ensures `DynamicPathWalker.isWalkingActive` is 1 for `enemy01`, an off at once and zeroes `DynamicPathWalker.targetPosition` / `lookAtTarget` so `path_walking` stops cleanly; `UNAVAILABLE` for an entity without `DynamicActiveNpcState` and `DynamicEnemy01BehaviorState`, or a start without
  bodies), `villager_brains_status(&status)` (any thread; `KilnVillagerBrainsStatus`, 216 bytes: `state` `OFF`, `WAITING`,
  `PENDING`, `ACTIVE`, `FAILED`, the villagers found, the brains on, the slices seen and the switches written), and `anim_state_set(owner, entity, state_id, flags)` / `anim_state_get` / `anim_state_status` (`After` stage on `locomotion_animation` overriding `ServerAnimationGraphInput.animationStateId` and one-shot `retriggerCount` for downed villager poses).
- **kiln.creatures** (since 0.2.0-dev.33): `villager_return_to_post(owner, entity, post)` (tick; [Walking to the
  post](#walking-to-the-post)). On the brain's next update, in the villager brain gate's `Before` stage on `enemy01`
  (or in Pre while that stage is not active), from `Idle` or `WaitAtHome`, or from a `ReturnHome` toward another point, it
  writes what `ReturnHome`'s enter writes that the walk reads: `homeZonePosition` and `movementTarget` the post,
  `movementTargetIsValid` 1 and `returnHomeStartTime` the world's ECS time at that step's Pre (no start delay; the
  update's 0.5 s give-up on a `Stuck` or `TargetNotReachable` walker counts from it, `0x13b94b`-`0x13b970`; the enter
  sets now plus a start delay, `0x13bb3e`-`0x13bb94`; before 0.2.0-dev.33.2 Kiln wrote 0, which ended the walk at the
  walker's first such answer). Then it writes the state `ReturnHome` and
  leaves the path walker as the game's state change does: its state `Unknown` (the walk's first move request waits for
  `path_walking`'s grid query instead of reading a stale `TargetReached` and ending at once) and its walk request reset
  (no target, `lookAtMovementTarget` 1, `queryPriority` 1, and 0 for `keepDistance`, `pathQueryCheck`, `maxIterations`,
  `checkFreePathToTarget`, `queryScoreType`, `queryOptions` and the leash), so the walk never asks the grid with what the
  villager's own requests left there. In `Combat` the request is used up and never interrupts the fight; in `Invalid`,
  `Start` or another state it waits. A null post drops the request and ends a `ReturnHome` to his home zone at once
  (`Idle`, `movementTargetIsValid` 0 and a zero path walker target, as `ReturnHome`'s exit leaves it). Evidence (server
  41bef0566 / client 598f0973, the same code on both): `enemy01`'s transition table (filled by `0x12edc0` / its client
  twin) enters `ReturnHome` only from `Combat` (TargetLost, IsFinished) and `Investigate` (IsFinished), and leaves it for
  `Combat` on TargetSelected and `Idle` on IsFinished; `ReturnHome`'s update (`0x13b874` / `0x37e244`) moves to
  `movementTarget` and copies the template's `homeZoneSetup.radius` into `DynamicPathWalker.maxArriveTargetDistance`;
  the move request (`0x118890` / `0x35b2f0`) reads the walker's state before `path_walking` runs. The game's state change
  (`0x12ce80`) runs the old state's exit, sets the walker's state `Unknown` (`0x16b230` / `0x3c2720`) and resets its walk
  request (`0x16b1c0` / `0x3c26b0`), then runs the new state's enter. This write skips `Idle`'s exit (empty), the parts of
  the state change and of `ReturnHome`'s enter that the walk does not read (the state's change time, `targetCounter` and
  `executedStates`; the walk's start point and time, the investigate timer, a random start delay and a taunt), and the
  arsenal's rules on a state's exit or entry (Kiln's style arsenals have none). The contract, for a later building block
  on it, is in `kiln_creatures.h`: the caller owns his home zone (it stays the post), the arrival distance and his worker,
  and the call skips the game's own gates (the `ReturnHome` and `Move` features, a guard order).
- **kiln.creatures** (since 0.2.0-dev.33.2): `target_forget(owner, entity, target)` (tick; appended after `villager_return_to_post`, check
  `header.size`). It calls kiln.world's `kiln.internal.world.aitarget` `forget` for one creature and one target with one claim under
  `owner`, so the write is the binder's (after the game's programs of the coming step: every `DynamicAggro` slot naming the target
  reset, the selection dropped unless a preference's switch timer holds it) and is recorded under `frame[e:<creature>].ai.target`.
  The claim stays until the binder reported the forget; the next Pre gives it back (`forget_release` writes nothing), and the
  owner's removal and a new server world end the ones still waiting. Answers `WRONG_THREAD`, `INVALID_ARGUMENT` (an id 0),
  `REVOKED`, `NOT_FOUND` (no such creature; the target may be gone), `UNAVAILABLE` (the binder is missing or not ready, with its
  reason in kiln.log as `ForgetTarget unavailable: ...`) and `BUFFER_TOO_SMALL` (the binder's queue is full).
- kiln.log (since 0.2.0-dev.32.3): every line starts `villagers.combat:`, so `grep "villagers.combat:" kiln.log` says why
  villagers do not fight. Each line comes once when its state or reason changes, never again while it stays:
  - `villagers.combat: on (<side>): ...` or `villagers.combat: off (<side>; <reason> at the <check>): <why>`: the row
    above, with the world side (`dedicated server`, `self-hosted world`, `client without a server world`) and the first
    check that refuses;
  - `villagers.combat: <check>: refuses: <why>` for each of the four checks that refuses (`death guard (kiln.combat)`,
    `worker skip (kiln.routines)`, `brain gate (kiln.creatures)`, `brain gate state (kiln.creatures)`), and
    `villagers.combat: <check>: ok` when one passes again. A warning when the start has bodies, else Info;
  - `villagers.combat: brain gate <off|waiting|pending|active|failed> (<server world of a dedicated server|of a self-hosted
    client>): <why>` from kiln.creatures at each change of the gate's state or reason, and `villagers.combat: brain gate
    not armed (...)` once when a world starts without villager combat bodies (with kiln.content's
    `villagers.combat.body` row). kiln.combat's own `villager guard: ...` lines say why the death guard is off;
  - since 0.2.0-dev.33, a warning `villagers.combat: no walk to a post on this build (...): the game's layout has no
    <fields>` once per process when the game's layout lacks a field the [walk to a post](#walking-to-the-post) writes:
    fights go on, but a `Hold` or an alarmed `Watch` stays where he stands.

## Not seen in a real game yet

Everything here was checked on the host (the managed rules over a fake game; kiln.routines' hooks over a stubbed villager
worker; kiln.creatures' gate over a fake kiln.world, and since 0.2.0-dev.32.3 over kiln.world's real wraps and layout on an
`enemy01` fixture with the game's lists). Not seen: a fight with a player near (both brains then run in the
game), the enemy brain walking him, an escort's catch-up, a Watch's alarm, the moves, a hosted world, a client joined to a
server. Since 0.2.0-dev.33, not seen either: the walk to a far post ([Walking to the post](#walking-to-the-post)), whose
`ReturnHome` entry and its end on another order are host tests over a fake brain, from static reading of the game's
code; whether `path_walking` queries the grid for the reset walker on the first steps, and how the walk looks, needs a
game. Since 0.2.0-dev.33.2, not seen either: [Dropping a target](#dropping-a-target) in a real game. The call into the
binder is a host test over a fake binder (`native/services/creatures/tests/prefer_test.cpp`) and the wrapper's a managed test
over a fake table; the forget itself is kiln.world's binder (its host tests, `native/services/world/tests/gate_ai_target_test.cpp`),
which no lab has run for a villager's own threat memory yet. Whether a fleeing animal is picked again after the pair is set is
the game's. Since 1.0, not seen either: a villager's own arsenal ([Styles](#styles)) built on a style arsenal or a reach
variant in the game, the game's selection of his own attacks, and his rules and phases running on his enemy brain. These
are host tests over the writer, the fight rules and the NPC compiler.

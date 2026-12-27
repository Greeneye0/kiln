# Ranged and caster villagers: the enemy brain's class and distance band, and the bow shot on a villager

Evidence for ask S (0.2.0-dev.33.3): `VillagerFightRange` (Kiln.Creatures `VillagerRangedStyle.cs`, `VillagerRangedGame.cs`),
`VillagerAttacks.Choose` (`VillagerAttackChoice.cs`, `VillagerAttackChoices.cs`), `SequenceOptions.UsedItem/Ammunition`
(Kiln.Abilities `SequenceUsedItems.cs`, kiln.abilities `sequence_play_used`) and `SequenceCostEvent`
(`SequenceUsageCost.cs`). Builds: server 27235125, client 27234833. Tags: **[static]** read from the binaries, **[data]**
the game's data (kfc decode, the template survey), **[hyp]** not proven in a game yet.

## 1. One brain, three classes

A fighting villager runs the `enemy01` brain (`Enemy01BehaviorState`, 2512 B) of his private template copy
(villager-combat.md "The two brains"). Every melee, ranged and caster enemy of the game runs the same brain; what differs
is data.

- `Enemy01BehaviorState.enemyClass` (+0x990, `keen::enemy01::EnemyClass`: Melee 0, Ranger 1, Mage 2) [data]. Of 538
  enemy-AI templates 341 are Melee, 106 Ranger, 91 Mage.
- Readers of the class [static] (server RVA, client twin):
  - `0x119b09` (`0x35c565`): Ranger and Mage take another positioning choice while not engaged (ebx 4, edx 6, ecx 5)
    instead of the closest-of-6 scan.
  - `0x12d666` (`0x370036`): when the current-attack lookup (`0x1244b0`) finds nothing, only Melee (`r9b == 0`) runs the
    close-in check (dyn+0xb4 against the current distance dyn+0xc0): a ranger or caster with no attack ready keeps his
    distance instead of closing in.
  - `0x11d982`, `0x14217f`: copy the class into the attack-selection contexts.

## 2. The distance band

Server `0x129c12`-`0x129c66` (client `0x36c5e2`), template at `[ctx+0x50]` (`combatSetup`, `keen::enemy01::CombatSetup`,
392 B at +0) [static]:

| State | Band |
|---|---|
| in water | `preferedDistanceInWater` ± `preferedDistanceInWaterVariation` (+0x10, +0x14) |
| engaged (dyn+0xc5) | `preferedDistanceEngaged` ± `preferedDistanceEngagedVariation` (+0x8, +0xc) |
| else | `preferedDistance` ± `preferedDistanceVariation` (+0x0, +0x4) |

The tail call `0x12acc0` (client body `0x36d696`) stores the band in dyn+0xb4 (min) and dyn+0xb8 (max); a current distance
inside it is kept (dyn+0xb0), else a distance in the band is drawn (`0x166ca0`).

What the game's enemies use [data]:

| Template | preferred ± variation | engaged | class |
|---|---|---|---|
| Scavenger crossbow rangers | 10 ± 10 | 10 | Ranger |
| `Enemy_Fogger_Ranger_Armored_*` | 22 ± 13 | 20 | Ranger |
| `Enemy_LizardpeopleDrak02_Ranger` | 9 ± 2 | 6 | Ranger |
| `Enemy_Skeleton_Mage01`, the Drak04 mage | 12 ± 3 | 8 | Mage |
| `Enemy_Vukah_Shaman_Healing` | 8 ± 1 | 8 | Mage |
| `Base_Companion` (a villager's default) | 6 ± 2 | 1.75 | Melee |

**So:** `VillagerFightRange` writes `enemyClass` and the band's four values on the villager's private brain copy through
kiln.creatures' AI values (`Ai.Set`, owner `kiln.villagers:combat`); the game's own Ranger and Mage behaviour does the
rest. `VillagerFightRange.FromTemplate` copies a game enemy's own values.

## 3. Attacks from range

Every arsenal attack (`AttackDesscription`) carries `minRange`/`maxRange` and selection and execution constraints
(`DistanceConstrain`, `ClearPathConstrain`) [data]; the Vukah shaman's attacks have `maxRange` 1.9 and 3 with a
`DistanceConstrain` 0 to 8. Kiln's villager arsenals (villager-moves.md) give every move MinRange 0 and MaxRange = the
style's reach, so a villager who keeps 10 m never starts one. `VillagerFightRange.AttackFrom/AttackTo` swap his style's
arsenal for a Kiln-owned copy whose moves may start in that band (`kiln:villager-moves/<style>@<from>-<to>`, at most 64
bands in a process).

## 4. Before 1.0 the villager graph had no bow or staff states

The playeranim villager graph merge transplants only `SM_Melee_Attack_FullBody` with idle combat, block, hit, stun and
die (`native/services/playeranim/villager.cpp:43,54`, `tools/animcook/anicook/villagergraph.py:69,73`). A player bow or
staff sequence played on a villager runs its events but has no state to pose in [hyp: how it looks is a client check].
Not changed by ask S.

## 5. The player bow shot on a villager

`Attack_Player_Ranged_Bow_Shoot` (`ca6fdde3-8890-42d5-bf3f-1e216a87ceec`), kfc decode of its `ActorSequenceResource`
[data]: LoopEvent/KeepAlive InRangeCombat(+Preparing) at 0.2 s, KeepAlive InRangeCombatShooting at 0.4 s, LoopEvent
Shooting at 0.6 s; `SpawnEntityEvent`s with an empty template at 0.4, 0.433 and 0.483 s with `consume` on and at 0.4 and
0.55 s with it off; `PayUsageCost` at 0.483 s (`consume` off, no impact values); ApplyBuffEvents; ShowAmmunition.

The spawn event's consume path [static] (server, client twin):
- `0x4335f` (`0x22775f`): `cmp byte [r14+0xe0], dil; je`: the whole consume block is skipped when `consume` is off.
- The item: the trigger context's `usedAmmunition.itemId` (`[r14+0xac]`) when it is not 0, else `usedItem.itemId`
  (`[r14+0x98]`); the item registry lookup `0x94ccd0`; then `cmp dword [rax+0x430], 0` at `0x433ae` (`0x2277ae`) **with
  no check of the lookup's result**. With no used item that reads through a null: the crash `SequenceGuard` keeps closed
  (it refuses such a sequence when no item is given).
- `0x43488` removes one item (`InventoryRemoveItems`, `0x1b3fc0`); on an error it rolls back (`0x1bb540`) and skips the
  spawn (`jmp 0x45a54`): an ammunition slot emptied since the call is the game's own clean failure.
- `keen::actor::ActionSequenceTriggerContext` (368 B): `costItem` +0x1c, `usedItem` +0x30, `usedAmmunition` +0x44, each an
  `ItemInstanceInfo` (20 B: slotId u64, itemId u32, pide, stateMask); `entityTags` +236. The game's own bow use fills
  usedItem = costItem = the bow and usedAmmunition = the arrows.

**Option (b), built:** `sequence_play_used` checks the used item's and the ammunition's slots against the actor's own
inventories at the call (kiln.items' `read`, any entity with an InventorySetup: a villager's 8-slot inventory), triggers
the sequence as `sequence_play` does, then writes `usedItem`, `usedAmmunition` and (with `KILN_SEQUENCE_USE_COST_ITEM`)
`costItem` with guarded writes; a fault after the trigger takes the trigger back. Managed, `SequenceGuard`'s refusal stays
for a consuming sequence with no item, and the items are checked against the game's data first (the used item's
`ammunitionType`, the ammunition's `category` and type; fail closed).

**Option (a), not built:** a sequence clone cannot drop list elements (gamedata.md), so an "animation only" copy still has
the spawn events; `consume` off leaves an empty-template spawn with no item whose outcome is unproven; clones need Kiln
clients; and a per-run "skip these events" switch is a hook inside the sequence event dispatcher on both exes that only a
lab run can prove. A follow-up.

**The spawn tags, settled statically (0.2.0-dev.33.17, kiln#339; server 27410843) [static] [data]:** the spawn events carry
`requiredEntityTag` (`5f69ab04-2623-4a34-9765-cc521a918944` and `b6e99650-1a6f-4566-8584-5e97e303b15f` on the consuming
ones, `deef773c-c9cd-4db7-96bb-37d7d62a221e` on one that does not consume). They are checked against the trigger
context's `entityTags`, not against tags the entity carries: the game's ranged trigger (`0xd9960`) puts there the
weapon's equipment tag and the combinedEntityTags of the entry it picks, **the ammunition's first** (`0x210f10`), and the
three tags are the arrows' own (their `sequences[0]`, Primary → `ca6fdde3`: 19 physical, 14 special and 11 magic arrow
items). The bow's own tag (`8494414e-…`) gates only sounds and overlays. Since 0.2.0-dev.33.17 `sequence_play_used`
writes the same tags from the items' data (docs/re/abilities.md "The entity tags of an item's trigger"), so a villager's
shot with a bow and bone arrows gets `8494414e-…` and `5f69ab04-…`. **Open [rt]:** an arrow actually spawned and hitting
from a villager's shot; a lab or real-client run shows it.

## 6. Usage costs on an actor that is not a player

- `PayUsageCost` pays the trigger context's `costItem`'s costs from the actor's attributes; with no cost item the payer
  returns at once (`0x40d00`) [static]: a sequence Kiln plays on a villager costs nothing unless
  `SequenceOptions.UsedItemPaysCost` makes the used item the cost item (and an actor without the attribute pays nothing).
- A consuming spawn takes one of the ammunition (else the used item) from the slot given (§5).
- `SequenceCostEvent` is where a mod pays from a source it chooses or refuses; registered abilities have `AbilityCastEvent`
  (its `Cost` checked against the caster's attributes: a villager without mana is refused unless a handler pays and sets
  the cost to none).

## 7. Choosing each attack

kiln.creatures' attack pick (`attack_pick_arsenal`, `rules.cpp` `on_select`): a creature on a pick-enabled arsenal with
no attack override gets "no attack available" from the game's selection and is posted once (`W_PICK`, `pick_asked`, set
again when an owner drops its override); an override of all attacks lets the game choose, of none keeps it from starting
one. `VillagerAttackChoices` turns the pick on, under the owner `kiln:villager-attacks`, only for the villager arsenals
fighting villagers use (the native table holds 32 across every mod), answers each post once, and drops its override when
the chosen attack is over, which arms the pick for the next one. The listener runs in `ai_pre`, between steps, where
`sequence_play` and `Abilities.Cast` may run.

## 8. Targeting and poses in 1.0

Server 27410843, spawn direction at RVA 0x40520, client 27410447 at 0x224970 [static].
The bow shot, Firebolt and FireChain use mode 3, RangedCrosshairOrTowardsCombatTarget.
With RangedWeapon (context +0xb8), shallPlayerTurnTowardsTarget (+0xc4) and a selected target
(+0xd0), the game takes its TowardsCombatTarget branch (server 0x416d0). The combat body borrows
the player's empty RangedWeapon and sets that flag. No spawn detour, changes to other modes, cursor,
new save data or player controller. The item checks protecting the lookup at 0x42586 still apply.

In the player graph these sequences use both full-body states and overlays. The cooker follows the
grounded Ranged_FullBody transition and both root layer machines, sharing the mining pose cache.
It appends the ranged state to Main so existing combat and mod state indices survive.
On client 27410447, 0x934885 and 0x9348a4 check local then global transitions. 0x945250
evaluates the condition (0x9197c0), returning -1 at 0x94527a for no match. 0x9348a9 then
takes 0x934b38 and reloads the current node at [rsi+8]. The other path skips the write at
0x93795f on a negative result. An input missing from a 33.x graph does not index a new node.
These are file and code checks. Projectile visibility, hit, pose timing and interruption still need a client run.

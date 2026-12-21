<!-- SPDX-License-Identifier: MIT -->
# The game's own taming (wildlife, bait, petting, the farm transformation)

Server build `f0d824be…` (Steam 26430253), client `5d9ef2f1…` (Steam 26430625): the builds of dossier chapter 19e,
which this page continues (19e sections 1, 2 and 4.6). Static reading with capstone over the PE image (the exe is only
read), the game data through `tools/kfc` over the server's own data, and a player-free lab probe
(`mods/tests/native-taming-test`). Evidence: `/mnt/Dongus/kiln-wave/dev32/out/tame/re/` (disassembly, decodes,
signature checks) and `/mnt/Dongus/kiln-wave/dev32/out/tame/lab/` (kiln.log of each run).

Tags: **[static]** read from the code, **[data]** decoded from the game's resources, **[lab]** seen in a running
server, **[open]** not settled (what a signed-in player must still show: lab steps for the LABBOT bot below).

## 1. In one paragraph

A tameable wild animal has a favourite **bait**: a placed entity (`FoodBait_*` template) that its bait item
(`Food_*_Bait`, category AnimalFood) places with the building cursor. The animal senses a bait of exactly that template
within its sensor range, walks to it and eats it. **Eating alone tames nothing**: a step counts only when the player
**pets** the animal while it eats (the interaction the game offers then): the animal's synced pet sequence fires a
`TameWildlifeEvent`, the bait is consumed and the animal's progress goes up by one. At its required number of steps the
farm transformer makes it a farm animal (faction FarmAnimal, `IsTame` added). A startle (a hit, a loud noise) costs
progress by the world setting `tamingStartleRepercussion`. Progress belongs to the animal, not to a player: the game
keeps no record of who tamed it.

## 2. Who can be tamed, and by what [data]

A template is tameable when its `Wildlife.enabledFeatures` has `Tameable` (bit 3); the farm transformer also asks for
`Animal`. **`Wildlife` lives in the template only** [lab]: a spawned wild dog has no per-entity `Wildlife` (nor `Animal`)
component, and its taming setup is read through the template by reflection path (kiln.creatures' `Ai.Get`, section 6).
Its `Wildlife.tamingSetup` (`keen::wildlife::TamingSetup`, 72 bytes at `Wildlife+0x1c0` of the template data) names the
bait and the steps:

| Field | Offset in TamingSetup | Meaning |
|---|---|---|
| `isWildlifeBehaviorActiveWhileTamed` | +0x00 | the wildlife program keeps running after the tame |
| `favoriteFood` | +0x04 (16-byte TemplateReference) | the bait entity's template (`FoodBait_*`) |
| `necessaryTamingSteps` | +0x14 (u8) | the steps to the farm transformation |
| `foodBaitSensorRange` | +0x18 (f32, m) | how far it senses a bait |
| `foodBaitAngleCheckMinDistance` | +0x1c (f32, m) | nearer than this a bait is sensed in any direction, from here on only within `viewConeHalfAngle` (80° for the dog) of the animal's forward. The dog's value: 2.5 in 26430253, 4.0 in 27054986, 27235125 and 27410843 |
| `foodBaitEatMaxDuration` | +0x20 (Time, ns) | how long it eats one bait |
| `alertDurationHigh`, `alertDurationMediumFoodEat` | +0x28, +0x30 | alert times (startle) |
| `foodBaitEatAdaptFleeRadiusDistance`, `tamingApproachFinishedFleeRadius`, `foodBaitEatSnoutPivotDistance` | +0x38, +0x3c, +0x40 | placement while eating |

The animal's pet interaction is `Wildlife.tamingPetInteractionSequence` (+0x2c0) with its verb `+0x2d0`.

The tameable animals of this build and their baits (wild templates; the `PLACEMENT_HELPER_*` and `Base_*` templates are
copies or bases):

| Animals (wild templates) | Bait template | Bait item | Steps | Sensor |
|---|---|---|---|---|
| `Animal_Wildlife_Dog_0[1-5]_*_AG2` | `FoodBait_T2_Dog` `21eb90be…` | `Food_T2_Dog_Bait` (0xb59dfc2c) | 2 to 4 by variant | 8.5 m |
| `Animal_Wildlife_Cat_0[1-3]_*_AG2` | `FoodBait_T2_Cat` `49369904…` | `Food_T2_Cat_Bait` (0x2ee26768) | 2 to 4 | 8.5 m |
| `Animal_Wildlife_T1_Goat_AG2`, `…_T5_Goat_Coldheights_Variation_Mountaingoat` | `FoodBait_T1_Goat` `0ea25887…` | `Food_T1_Goat_Bait` (0x5c236b2c) | 1, 3 | 10 m |
| `Animal_Wildlife_T2_Bunny_AG2`, `…_Bunny_Coldheights_Variation` | `FoodBait_T1_Bunny` `153e3869…` | `Food_T1_Bunny_Bait` (0x37821c6d) | 1 | 8 m |
| `Animal_Wildlife_T2_Catdeer_AG2` | `FoodBait_T2_Catdeer` `18c5f6de…` | `Food_T2_Catdeer_Bait` (0xc8f10f17) | 2 | 6 m |
| `Animal_Wildlife_T3_Bird_Turkey_AG2`, `…_T4_Bird_Desert_AG2` | `FoodBait_T3_Turkey` `d66b6a08…` | `Food_T3_Turkey_Bait` (0xa4a95e84) | 2 | 7 m |
| `Animal_Wildlife_T5_Yak_AG2` | `FoodBait_T5_Yak` `a24ac87c…` | `Food_T5_Yak_Bait` (0x860c9dc0) | 3 | 9 m |
| `Animal_Wildlife_T6_Capybara_AG2` | `FoodBait_T6_Capybara` `bef8e34e…` | `Food_T6_Capybara_Bait` (0x50f09d3f) | 2 | 10 m |
| `Enemy_Animal_Wildlife_T4_Transformer_Sanddigger` | `FoodBait_T4_Sanddigger` `44bde8af…` | `Food_T4_SandDigger_Bait` (0x80703fa6) | 3 | 8.5 m |

The list is from the dossier's offline census (`dev28-rescue/out/pets/evidence/template-census.json`), checked against
the current data for the dog (`Animal_Wildlife_Dog_05_white_AG2`: Tameable, `FoodBait_T2_Dog`, 2 steps, 8.5 m, 16 s:
`out/tame/re/tpl-dog05.json`). Fish (`*_tame` fish templates) carry `IsTame` from the start and no bait.

**The bait item** (`Food_T2_Dog_Bait`, `out/tame/re/item-dog-bait.json`): category `AnimalFood`, stack 50, an
equipment entry whose primary action places `equipment.placedEntity` = the bait template within 8 m
(`checkRequiredMaterialsOnPrimaryAction`: the placement takes one item). **The bait entity** (`FoodBait_T2_Dog`,
`out/tame/re/food-dog.json`): `FoodBait` (a 1-byte marker), `PickupItem` and `DestroyOnLoot` (a player can pick it up
again), `DoNotSave` (a bait is never saved), a collider, gravity.

## 3. The state machine [static]

Programs (all on the server; the client has its own copies at the RVAs in 19e):

| Program | RVA | Role |
|---|---|---|
| `wildlife` | `0x21f880` | per entity: `0x21e8b0` (behavior, a jump table over `DynamicWildlife.state` at `0x21f17d`), then `0x21df70` (movement) |
| `wildlife_farm_animal_transformer` | `0x21fe70` | `Tameable` and `necessaryTamingSteps <= tamingProgress` and no IsTame: faction 12 (FarmAnimal), queue `IsTame` (`0x1399e0ba`), DismantleOverride |
| `interaction_taming` | `0xa8320` | no IsTame, state 15, a bait, the actor not dead: the offer shows the template's pet sequence and verb (`InteractionOfferRuntime.overrideSequence +0xc`, `overrideVerbLocaId +0x14`) |
| `interaction_animal_tame_default` | `0xa45f0` | with IsTame: the farm animal's own default interaction |
| `wildlife_enemy_transformer` | `0x21fa80` | the hit / no-hit switch to enemy behavior (transformer animals), not taming |

`keen::ecs::DynamicWildlife` (176 bytes, the server's own; not replicated): `state` +0 (`wildlife::State`: Dead 12,
FoodBaitPursue 14, FoodBaitEat 15), `lastState` +1, the eat timer `+0x60`, the startle time `+0x70`, the time of the last
counted step or finished bait `+0x78`, `foodBaitEntityId` +0x88, `hasSensedFoodBait` +0x8c, `hasFullyAtenFoodBait`
+0x8d, `tamingProgress` +0x8e.

- **Sensing** (`0x220253`…): nothing while `tamingProgress >= necessaryTamingSteps` (`0x220269`); a bait in range,
  sensed and not already pursued (last state not 14/15) starts the pursuit (state 14).
- **Eating, no petting** (`0x2218a0`…): while the bait exists and the eat timer has not run out, the animal eats
  (state 15). When the timer runs out: `+0x78` = now, the bait entity is destroyed (`0x5fbe20`), `hasSensedFoodBait` 0,
  `hasFullyAtenFoodBait` 1, the bait id and the timer 0, state 0 (`0x21e540(…, 0)`). **No progress.** A bait that
  disappeared first (picked up, destroyed): `hasFullyAtenFoodBait` 0, state 9 (`0x221974`).
- **The step** (`0x21c4f5`…`0x21c5b7`): the actor's sequence events of this step are collected (`0x34520`); each one
  of type `keen::actor::TameWildlifeEvent` (reflection hash `0x537b675c`) while state is 15 and a bait is set: the bait is
  destroyed, `hasSensedFoodBait` 0, `hasFullyAtenFoodBait` 1, the bait id and the timer 0, then
  `tamingProgress = min(tamingProgress + 1, necessaryTamingSteps)` (`0x21c58e`…`0x21c5a7`: the increment happens even when
  the bait was already gone), `+0x78` = now.
- **The startle** (`0x21d19e`…`0x21d1f1`): the world's `tamingStartleRepercussion` (getter `0x945ee0`:
  `GameSettings+0x75` through the BalancingRegistry) decides: KeepProgress 0 nothing, LoseSomeProgress 1 one step back
  (never below 0), LoseAllProgress 2 back to 0; `+0x70` = now. Kiln.Settings already sets this world setting
  (`tamingStartleRepercussion`, default LoseSomeProgress, `docs/re/settings.md`).

**Where the TameWildlifeEvent comes from** [data]: the player's interaction sequence `Interaction_Pet_Wildlife_Taming`
(`2e70d813…`, the dog's `tamingPetInteractionSequence`) has a `PetAnimalEvent` and, at 0.3 s, a `SyncedSequenceEvent`
that makes the animal play `Enemy_Wildlife_Pet_Taming` (`09ad9f39…`), whose only events are a state change and the
**`TameWildlifeEvent` at 3.75 s** (`out/tame/re/seq-dog-pet.json`, `seq-dog-synced.json`). So one step = one petting
that lasts 3.75 s while the animal eats the right bait; a petting while it does not eat counts nothing.

## 4. Who tamed it, saves, bases, replication

- **No owner** [static]: neither DynamicWildlife nor the farm transformer nor AnimalSaved (56 bytes: spawn position,
  food and reproduction times, needs) names a player. The step reads only the animal's own sequence events. Who petted
  is read where the player's interaction starts the synced sequence: **derived and lab-proven in section 9** (the
  accepted offer's guest and the player's interaction host; `taming.native_observe` is on).
- **Saves**: `DynamicWildlife` is the server program's working state; whether a half-tamed animal keeps its progress over
  a save is **[open]** (a lab with a restart; nothing in the static reading writes it to `AnimalSaved`). A bait is
  `DoNotSave`. A tamed animal keeps `IsTame` and faction 12 by its template's saved components **[open: a restart]**.
- **Bases**: `RegisterAnimalInBase` (`0x4ecc0`, 19e) registers live tamed animals with `PlayerBasesSystemServer` by
  position; there is no player in it.
- **Replication**: `NetworkWildlife` (24 bytes: alert +0, alert time +8, `tamingProgress` +0x10, `isEatingFoodBait`
  +0x11) is written by the wildlife program (`write_opt`); what a client draws from it is **[open]** (a client).

## 5. What Kiln hooks, reads and offers (dev.32)

Nothing in the game's taming is hooked. Kiln (Kiln.Taming's `NativeTaming`) reads the Wildlife template's taming setup by
its reflection paths (`Wildlife.enabledFeatures`, `Wildlife.tamingSetup.*`, `Wildlife.tamingPetInteractionSequence`,
through kiln.creatures, once per template), the per-entity `DynamicWildlife` by its bytes (its size is checked against
this build's reflection; `hasFullyAtenFoodBait` only when a meal's bait went, through a shape of its own, so a build
without it keeps the rest: section 11), and `IsTame`. It plays the animal's own pet sequence for a server-side step
(`Abilities.PlaySequence`, not aborting what runs), places the animal's favourite bait (section 11, held off), and
leaves every native offer alone. Signatures: 19e's four programs
resolve exactly once at the same RVAs on both current exes (`out/tame/re/sigcheck-{server,client}-taming.log`): nothing
moved since dev.28.

## 6. Lab [lab]

`mods/tests/native-taming-test` on dedicated lab servers, no game client: four runs with no player and one with a LABBOT
bot player (`tools/labbot`, dev32/labbot 8e1d701d) standing 4 m from the animals, on 2026-11-27, server build
`f0d824be…`, Kiln at dev32/tame. Logs: `out/tame/lab/kiln-native-1127-{0737,0742,0752,0756}.log` and
`kiln-bot-1127-0855.log` (the whole kiln.log), `lines-*.txt` (the probe's lines). The wildlife states by name (reflection,
`wildlife::State`): 1 Start, 2 Spawning, 3 Idle, 4 Alert, 5 Flee, 6 Roaming, 7 RunAway, 8 Hit, 12 Dead, 14
FoodBaitPursue, 15 FoodBaitEat.

| Run | Result | What it showed |
|---|---|---|
| 0737 | 0 PASS, 2 FAIL | the probe read `Wildlife` as an entity component and threw: there is none |
| 0742 | 5 PASS, 4 FAIL | the components a spawned wild dog has, and the template's setup by reflection path |
| 0752 | 6 PASS, 4 FAIL | `NativeTaming.Read` (now over the template) right in a game; no simulation with no player near |
| 0756 | 8 PASS, 4 FAIL | the farm transformation and Kiln's native events with no player near |
| bot 0855 | 17 PASS, 4 FAIL | with a bot near, the dog is simulated; Kiln's own steps end to end with the bot as the tamer (section 6.1) |
| bot2 1027 | 17 PASS, 4 FAIL | the same on the reviewed LABBOT (dev32/review-labbot ee3b67e4); the dog went RunAway (7) and Roaming (6) near the bot and still sensed no spawned bait |

What the lab settles:

- **Components of a spawned `Animal_Wildlife_Dog_05_white_AG2`** (0742): `DynamicWildlife` 176 bytes, `NetworkWildlife`
  24, `InteractionOfferRuntime` 56, `AnimalSaved` 56; **no `Wildlife`, no `Animal`, no `IsTame`**. Wildlife is template
  data only, which is why the dossier's offsets are template offsets.
- **The template's taming setup by reflection path** (kiln.creatures `Ai.Get`, read from the shared template):
  `Wildlife.enabledFeatures` = `Roaming|Flee|Tameable|RunAway`, `tamingSetup.favoriteFood` =
  `21eb90be-0ff2-477d-a804-dee22e9a2623` (FoodBait_T2_Dog), `necessaryTamingSteps` = 2, `foodBaitSensorRange` = 8.5,
  `foodBaitEatMaxDuration` = 16 (seconds), `isWildlifeBehaviorActiveWhileTamed` = false,
  `tamingPetInteractionSequence` = `2e70d813…` (Interaction_Pet_Wildlife_Taming). Every value matches the static reading
  (section 2). The verb's field is not `tamingPetInteractionVerb` (refused): its reflected name is still **[open]**.
- **`NativeTaming.Read` in a game** (0752, 0756): Tameable, 2 steps, the bait template, 8.5 m, 16 s, phase Wild, state
  1. The first runs failed on the same mistake the dossier's layout invited (`World.ReadBytes(dog, "Wildlife")` is null);
  Kiln.Taming reads the template since this lab.
- **No player near: the wildlife program does not move the animal** (0752, 0756). Over 6 s the dog's position and every
  byte of its `DynamicWildlife` stayed the same (`state 1` Start, `lastState 1`, the rest 0: the dossier's probe dumped
  the same bytes in dev.28). **With the bot 4 m away it runs** (bot 0855): Spawning then Idle, its position and
  `DynamicWildlife` changed within 6 s. Its own bait 2.5 m away was never sensed (state never 14 or 15), its `InteractionOfferRuntime` stayed
  zero, and the pet sequence played on it did not run (`SequenceOf` 0). So the bait, the eating, the petting, the
  step and the startle (section 3) **cannot be shown without a player**: the four FAIL lines of the first four runs are
  exactly these. **With the bot near they still fail** (bot 0855): the Idle dog never sensed its own bait 2.5 m away in
  8 s (`hasSensedFoodBait` 0, no state 14), so no eating, step or tame followed. The bait was spawned by Kiln from its
  template; see the next point. **[open]**: the natural flow needs a bait the game itself places (section 7).
- **The farm transformation runs with no player near** (0756): a fresh dog's `tamingProgress` written to 2 (a raw write
  of the server's working state, lab only) made it a farm animal within 40 steps: `IsTame` present, faction FarmAnimal,
  `NativeTaming.Read` phase Tamed 2/2.
- **Kiln's watch** reported `taming 0 -> 2 of 2 (Step)` and `tamed after 2 step(s)` for it (`NativeTamingProgressEvent`,
  `NativeTamedEvent`). The watch sees only the progress, so it reports a raw write as a step.
- **`NativeTaming.PetStep`** refuses a tamed dog (`Tamed`) and a wild dog that does not eat (`NotEating`); that it counts a
  step on an eating dog is **[open]** with the eating itself.
- **A spawned bait** (`FoodBait_T2_Cat`, `FoodBait_T2_Dog`) has `PickupItem` and `DoNotSave`, but
  `World.Has(bait, "FoodBait")` is false, and the simulated dog did not sense it (above). The likely reading: the bait
  item's placement makes what the sensor looks for, a template spawn does not. So `NativeTaming.PlaceBait` (a template
  spawn) and the counted half of `NativeTaming.PetStep` ship **experimental (KILNX002)**; which part of the placement
  the sensor needs is **[open]**.
  **Corrected by section 11 (v1-bait, static, server 27410843):** `World.Has` reads the per-entity component map, and
  `FoodBait` is a template component, so it is false for a thrown bait as well; the sensor asks for the template's
  `FoodBait`, the favourite's template, range, view and line of sight, not how the bait was made. In this run the bait
  was spawned 2.5 m in front at the dog's own height (no ground under it looked for), the dog had just spawned (Idle),
  and line of sight was never checked: the run does not show that a template spawn cannot be sensed. **It can** [lab]: a
  dog on 27410843 chose a bait spawned this very way and began to eat it (section 11, "Seen in a lab").
- **IsTame is readable per entity** (0756, bot 0855: `World.Has(dog, "IsTame")` true after the transformation), unlike
  `FoodBait` on a spawned bait.
- **Rows**: `taming.native` (sigdb) Available, `kiln.taming` and `taming.steps` Available, `taming.native_observe`
  Unavailable (policy, as designed). The startle setting reads `LoseSomeProgress` (the default).

### 6.1 Kiln's own steps with a bot as the tamer (bot 0855)

The probe's step G ran Kiln.Taming end to end with the bot as the player:
- Begin on a game wolf (`Enemy_Wildbeast_Wolf_earlygame`, made Wildlife so it does not attack the bot);
- a weaken step (health at most 100 %, no cost);
- `Taming.Choices` (the bot's slot of 3 raw lean meat);
- a feed of 2 from that slot through `kiln.item_costs`: 3 to 1, receipt committed, native ticket 1.

The tame committed and bound a Kiln.Pets record of `native-taming-test:wolf-pet` to the bot's character (Ready; its
summon was off: the pets review is fixing summon), and the wild wolf was removed. An escrow attempt fed one meat
(1 to 0), and its cancel refunded it (1, refund receipt committed). Events: StepChanged 1/2 and 2/2, Tamed, then
StepChanged 1/2 and Canceled with 1 refund.

## 7. Steps that need a signed-in player (for the LABBOT bot)

Each is a step a bot player can drive on a dedicated lab server; none needs a game client.

0. **Done in round 2** (section 9.4): the steps below ran with a bot (1 to 3), except 4 and 5. Before: (bot 0855) the
   wildlife program runs with a player near. **Next** then: a bait the game places. The bot
   cannot use an item yet (LABBOT has no "use item"), so either LABBOT gains the bait item's primary action, or Kiln
   finds which part of the item's placement the bait sensor needs (the bait has no `FoodBait` per entity when spawned).
   Then `mods/tests/native-taming-test`'s steps A to E (its own bait sensed and eaten, eaten to the end without a step,
   the pet sequence while it eats as a step, the farm transformation at 2 steps, a startle).

1. **Bait placement**: equip `Food_T2_Dog_Bait`, place it within 8 m of a wild dog; expect one item fewer and a
   `FoodBait_T2_Dog` entity at the cursor, the dog's state 14 then 15.
2. **The pet offer**: while the dog eats, the interaction offered to the bot is the pet sequence (`overrideSequence` =
   FNV of `2e70d813…`) with the taming verb; before and after eating the game's default.
3. **Petting**: accept it; expect `tamingProgress` + 1 at about 3.75 s after the acceptance and the bait consumed;
   record which entity started the synced sequence (the attribution site, to turn `taming.native_observe` on).
4. **Two bots**: two players pet the same eating animal: one step or two.
5. **Finalisation on reconnect**: tame to one step short, leave, rejoin; whether the progress stays (and over a server
   restart); then finish and check `IsTame`, faction 12, base registration in a base, and what a rejoining player sees.

## 8. The taming fields of the creatures registry (dev.32 review)

The tameable data is on the creatures registry (schema 0.1.1), mapped onto the template's `Wildlife` (the only copy: section
6, no spawned animal has a `Wildlife` component, so every reader reads the template):

| Field | Mapping | Read | Writer |
|---|---|---|---|
| `creatures.tameable` | the `Tameable` bit of `Wildlife.enabledFeatures` (conv `flag`, new: one named bit of a bitmask) | now: the farm transformer checks it at every update (section 3) | none: read only (Kiln has no writer of one bit yet) |
| `creatures.tamingSteps` | `Wildlife.tamingSetup.necessaryTamingSteps` (u8; the schema range is 1 to 255) | now: the wildlife program (sensing stops at it, the step is capped at it) and the farm transformer (tames at it), every update | live, kiln.gamedata's templates section, as `sight.range` |
| `creatures.favoriteBait` | `Wildlife.tamingSetup.favoriteFood` (a template reference: a `templates` id, `game:foodbait_t2_dog`) | now: the bait sensor at every update | none: read only |

`regmap_check.py --exe` on the server exe (read as data): all 171 rows resolve and type-check. **Lab-proven on f0d824be**
(kilnctl regproof 2026-11-27 11:50Z, review lab dev32-review-tame-proof; `out/review-tame/proof-lab/`): rows ok 155/171, the
three new ones ok, the 16 unproven the earlier ones with their reasons. The evidence: the producer's live round trip of
`tamingSteps` on `game:enemy_wildlife_bunny_sm` (3, written 4, read back 4, raw 3 -> 4, reverted, the resource bytes as
before); kiln.content's read-only samples of `tameable` (true over the raw `Roaming|Flee|Tameable|RunAway`) and
`favoriteBait` (`game:foodbait_t3_turkey`) on a desert bird. The client record is mirrored from it (same layouts). What a
write of `tamingSteps` does to an animal already partly tamed is the static reading above (a progress that reaches the new
number tames it at its next update), not a lab result.

## 9. The natural flow, derived (dev.32 round 2, TAME-2)

Ghidra 12.1.2 decompiles of the server exe (`f0d824be…`, a read-only copy of dev30's project; `out/tame-2/decomp/`), the
game's reflection (`tools/kfc types`), and the lab with a LABBOT bot player (9.4). The functions are located in sigdb
(`server.d/taming.json`, feature `taming.native_flow`, each pattern unique on this exe: `out/tame-2/re/sigcheck-server-taming.log`).

### 9.1 The wildlife state machine is event-driven [static]

`0x21e540` (`taming/StateTransition`) is `Transition(ctx, event)`: the new state is a table entry
`table[state * 14 + event]` (`0x14c6530`, 21 states x 14 events, `.bss`, filled once by the initializer `0x21d200`,
`taming/TransitionTable`, which `fsm_table.py` runs in a small emulator over the exe's bytes: `out/tame-2/re/fsm-table.txt`).
A 0 entry is no change. On a change the old state's handler runs with phase 2 (exit), `lastState` and the state change
time (`DynamicWildlife +0x30`) are written, and the new state's handler runs with phase 0 (enter); every update runs the
current state's handler with phase 1 (`0x223030`, a switch over the state). The transitions taming uses:

| From | Event | To | Who sends it |
|---|---|---|---|
| Idle 3, Roaming 6, Alert 4 | 8 | FoodBaitPursue 14 | Idle's (`0x222610`) and Roaming's update when a bait is set and sensed; Alert's update with alert level 1, a sensed bait and the bait not behind the danger (`0x220120`: the flee sensor's ignore time then runs 6 s) |
| Pursue 14 | 0 | FoodBaitEat 15 | the path move (`0x21dd20`): the path walker reached the bait (`PathWalkerState` TargetReached 8) |
| Pursue 14 | 5 | Roaming 6 | the path move: `TargetNotReachable` 9 or `Stuck` 10 |
| Pursue 14 | 9 | Idle 3 | the bait is gone (`0x2219e0` enter) |
| Eat 15 | 0 | Roaming 6 | eaten to the end (below) |
| Eat 15 | 9 | Roaming 6 | the bait went away while it ate |
| any but Alert | 1 | Alert 4 | the flee sensor's alert level is not 0 (`0x220640`, every update): a player near |

### 9.2 Sensing, pursuing, eating, the step [static]

- **Sensing** (`0x21e160`, `taming/BaitSensor`, from `0x220640` at the top of every update, any state): only for a
  Tameable template and 10 s after the last step or finished bait (`0x21d750`: `foodBaitNeedinessTimeStamp` +0x78). With
  no bait set it queries (every 32 frames) the AABB of `foodBaitSensorRange` for an entity of the favourite food's
  template and sets `foodBaitEntityId` (+0x88) and `foodBaitReactionTimeStamp` (+0x80); `hasSensedFoodBait` (+0x8c)
  turns on after a short reaction delay. A bait that is gone clears both.
- **Pursuing** (`0x2219e0`, `taming/PursueBait`): it waits out the reaction delay plus 0.75 s looking at the bait, then
  walks to it with the path walker (`DynamicPathWalker`: `maxArriveTargetDistance` and `overrideMinArriveDistance` =
  `foodBaitEatSnoutPivotDistance`, `maxTargetNodeDistance` 0: the bait must lie on a path node). Arrived: Eat; not
  reachable or stuck: Roaming, and Roaming's update pursues again while the bait is still sensed. **This is the loop the
  labbot-2 lab p2 saw** (14 and 6 alternating with the bot next to the bait): the path to the bait failed.
- **Eating** (`0x221770`, `taming/EatBait`): on enter it clears `hasFullyAtenFoodBait`, plays the eat timer's animation
  and sets `NetworkWildlife.isEatingFoodBait`; each update adds the step's time to `foodBaitEatTimer` (+0x60) and, unless
  the actor has state flag 0x39 (a synced sequence plays: a petting holds the eating), ends at `foodBaitEatMaxDuration`:
  +0x78 = now, the bait destroyed, `hasSensedFoodBait` 0 and `hasFullyAtenFoodBait` 1, Roaming. No progress. On exit,
  after a bait eaten to the end, the flee sensor ignores calm players for 6 s.
- **The step** (`0x21c370`, `taming/StepEvents`, every update): for each event of the animal's running sequence of this
  step, a `TameWildlifeEvent` (`0x537b675c`) while it eats a set bait destroys the bait, clears the bait fields and adds
  one to `tamingProgress` (capped at `necessaryTamingSteps`), +0x78 = now. Nothing in it names a player.

### 9.3 Who made the step: the attribution site [static]

The animal's `Enemy_Wildlife_Pet_Taming` is started by the player's own pet interaction: `Interaction_Pet_Wildlife_Taming`
has a `keen::actor::SyncedSequenceEvent` at 0.3 s. The actor event handler `0x79c70` (`taming/SyncedSequenceEmit`) turns
it into the ECS event `keen::ecs::SyncedSequenceEvent` (`0x6f3175c4`, 32 bytes: `timeStamp`, `entityId` = the actor's
`currentAction.triggerContext.interactionHostId` (+0x78, a `GameObjectId` whose type +0x80 is Entity 0), and
`triggeringEntityId` = **the player whose sequence it is**, `sequence`); the animal plays the sequence it names. So while a
step happens the game's own state names the petting player twice:
- the player's `Actor.currentAction.triggerContext.interactionHostId` (+0x78) is the animal while the pet interaction
  plays (and `interactionOfferId` +0x88 its offer);
- the animal's `InteractionOfferRuntime.lastAcceptData` (+0x18: `guestId`, `usedItem`, `offerId`) is the player whose
  acceptance of its offer (`interaction_attempt`, `docs/re/gameplay.md` 4) started it, with `lastAcceptTime` (+0).

Kiln.Taming reads both while an animal eats (`taming.native_observe`) and gives a counted step to the petter it saw within
10 s before it. Layouts: sigdb constants `taming/Actor.*`, `taming/InteractionOfferRuntime.*`, `taming/ActorInput.*`.

### 9.4 The natural flow in the lab, with a bot player [lab]

Labs `dev32-tame-2` (UDP 32250, labPort 32251), server `f0d824be…`, 2026-11-27, one LABBOT bot player ("Tamer Ash",
never a game client) and the lab driver `mods/tests/taming-flow-test` (`out/tame-2/scripts/flow.py`; every run's
scenario, kiln.log and capability rows: `out/tame-2/lab/flow*/`). The lab world's start is the Cinder Vault: its voxels
are loaded only some 20 m around the bot, and 4 m east of the start is a 7 m drop.

| Run | What happened | What it settled |
|---|---|---|
| flow2 | a dog spawned 4 m east fell to the lower floor (y 898); the bait lay above, on the bot's floor; the path walker answered `TargetNotReachable` | **labbot-2's p2 loop explained**: its dog was on the lower floor too, so the bait was not reachable (9.2) |
| flow3 | the dog 4 m from the bot ran away (RunAway 7) when the bait landed, and roamed beyond 8.5 m | a player close to a wild dog alerts it; the bait must be within the sensor range of a calm dog |
| flow4 | bait first, then a calm dog 2 m beyond it: **sensed, pursued (14), reached (path TargetReached) and eaten (15)**; its offer's `overrideSequence` became the pet interaction (`62700695`) and `NetworkWildlife.isEatingFoodBait` 1; the bot teleported 1.3 m from the eating dog: Alert, RunAway, the bait left | **the natural bait, pursue and eat run with the game's own thrown bait**; a player who appears next to an eating dog startles it |
| flow5 | the same; from 6 m the bot accepted the dog's offer (`Gameplay.Inject.Interact`: `interaction_attempt` took it, `offerId` 1 to 2, `lastAcceptData.guestId` = the bot) and played the player's pet interaction, whose host stayed 0 (Kiln's `PlaySequence` starts it with no host); 6 s later `NativeTaming.PetStep(dog, bot)`: **3.75 s later progress 0 to 1, the bait destroyed, `hasFullyAtenFoodBait` 1** (`NativeTamingProgressEvent` Step, by the bot); a teleport 5.5 m from the dog then: **progress 1 to 0 (Startle)** | `PetStep` counts a step; the startle costs progress (`tamingStartleRepercussion` LoseSomeProgress, the default) |
| flow6 | the bot's pet interaction with the dog as its host on the running sequence (`Actor +0x78`, lab-only raw store in `tf pethost`): **the game's own chain made the step** (the player's `SyncedSequenceEvent` 0.3 s in, the dog's `Enemy_Wildlife_Pet_Taming`, its `TameWildlifeEvent`): progress 0 to 1 4.1 s after the petting, the bait consumed, the step **named for the bot** by Kiln from the game's state alone (no `PetStep`); a second bait, `PetStep(dog, bot)`: 2 of 2, **the farm transformation (IsTame) within the step, `NativeTamedEvent` TamedBy the bot** | the natural step and its attribution; the tame; 10 PASS, 1 FAIL (the check read kiln.log before the event line was there) |
| flow7 | step 1 as flow6: 8 PASS (the step named for the bot); the second bait was thrown with the dog near: it ran away and lost its step (1 to 0) | a startle again |
| flow8 | step 1 as flow6: 8 PASS (the natural step, named for the bot); the dog then roamed 15 m away, out of the bait's 8.5 m | a roaming dog leaves the bait's range: a second step needs the dog near |

**What the labs settle:** the whole natural flow runs on a dedicated server with a bot player: the game's own bait (the
item's use: one taken, a `FoodBait_T2_Dog` with `UsedItem` spawned), sensing, pursuing, eating, the pet offer while it
eats, the step from a player's pet interaction through the game's `SyncedSequenceEvent` (and from `NativeTaming.PetStep`),
the bait consumed with the step, the startle costing progress, and the farm transformation at the required steps
(flow6). Kiln names the petting player for every counted step it watched (`NativeTamingProgressEvent.By`,
`NativeTamedEvent.TamedBy`), from the game's own state for a petting (the accepted offer's guest and the player's
interaction host both named the bot) and from the named player for `PetStep(creature, by)`. So `taming.native_observe`
is on where `taming.native_flow` resolves.

**Still open:** how a client starts the pet interaction (its input and the interaction host it sets; the bot cannot send
it, so the lab set the host on the running sequence); what a client draws (the offer, the pet animation,
`NetworkWildlife`); a half-tamed animal over a save and a restart.

### 9.5 Two players, the host's lifetime, the hook, the refund slot (review of TAME-2) [lab]

Labs `dev32-review-tame-2` (UDP 32340, labPort 32341), server `f0d824be…`, 2026-11-27, two LABBOT bot players ("Tamer
Ash" A and "Tamer Birch" B, never a game client), `mods/tests/taming-flow-test` with the review's operations
(`out/review-tame-2/scripts/review.py`; runs r1 to r5 in `out/review-tame-2/lab/`, every check line in `scenario.txt`).
**r5, on the review's final head: 22 PASS, 0 FAIL**: the refund slot (5), dog 1 with two players and the hook's Remove
(step 1 A's petting, step 2 B's accepted offer and a server step, both named, the tame `TamedBy` B, `StepsBy` [A, B], the
farm animal removed, the tame posted once), dog 2 with the hook's Keep (a `PetStep` for a made-up player refused, nothing
played; A's petting, then `PetStep(dog, A)`: the tame named A, the farm animal kept, `IsTame`).

- **The interaction host lives only while the action plays.** A's `Actor` while its pet interaction plays:
  `currentAction` sequence `62700695` (the dog's pet offer), `interactionHostId` the dog, `startTime` 41.67 s. 1, 3, 6, 9
  and 12 s after the step: the whole trigger context is zero (sequence, host, offer, start, playback state) (r2, r3). So
  a host the watch reads is a petting that plays now, never an earlier one; no edge is needed there.
- **One clock.** `InteractionOfferRuntime.lastAcceptTime`, `DynamicWildlife.lastStateChangeTime` (+0x30) and the
  action's `startTime` are the same world time (r3: eating from 41.43 s, the accept 41.72 s, the action 41.67 s).
- **Two players** (r2): A's petting made step 1 (named A); for step 2 B accepted the dog's offer from about 11 m (the
  game's `interaction_attempt` took it: `lastAcceptData.guestId` B) and the server made the step with nobody named
  (`PetStep(creature)`): Kiln named B, the tame `TamedBy` B, `StepsBy` [A, B]. A dog 6 m from the second bot kept
  running away (r1), so B stood 10 m or more off.
- **A second bait for the same dog** was the lab's weak point: the bot's throw lands 1 to 7.5 m out whatever the aim, and
  a roaming dog is often beyond its 8.5 m sensor or startled by a bait near it (r1, r3, r4: the second step of one dog,
  and a second dog's whole tame, did not happen; r2's did). r5 puts the roaming dog back 2 m beyond the new bait, as the
  first dog is spawned (`tf place`: Kiln.World's teleport, lab positioning only); the sensing, pursuit, eating and step
  stay the game's, and both dogs' second baits were eaten at once.
- **`NativeTaming.Hook`** on `game:animal_wildlife_dog_*` (r2): `Progress` and `BaitEaten` after each step's events, `Tamed`
  with `StepsBy` [A, B]; its answer `Remove` took the farm animal away (`Spawn.Exists` false), and the tame was posted once.
- **A made-up player** (r1, r2): `PetStep(dog, a player not in game)` is refused `OwnerOffline` and nothing plays (the
  dog went on eating, no step).
- **The refund slot** (r1 to r4; `ItemCosts.Take` then `ItemCosts.Refund` from the bot's own inventory): a stack refund
  whose cost slot holds another item now (the whole stack taken, scraps put there) is given where the game puts it,
  committed 8 of 8 in another slot, the scraps untouched; one whose cost slot is full (a stack split) goes on into an
  empty slot, committed 3 of 3. The game's `addItems` treats the preferred slot as a preference only.

## 10. Farm-animal produce: the refill loop (0.2.0-dev.32.37)

Server build `41bef056…` (Steam 27235125, the current server record), checked against `f0d824be…` (26430253, lab2's exe):
the same code, only addresses and register choices differ. Static reading with capstone over the PE image (the exe is
only read); program lists from the committed catalog `sigdb/programs/server/<sha>.json`; game data through `tools/kfc`
over the server's own data. Evidence: `/mnt/Dongus/kiln-wave/dev32/out/small-apis-1210/animals/re/`
(`lootrefill-update-41bef0.asm`, `lootrefill-timer-41bef0.asm`, `refill-table.txt`, `tpl/*.json`).

**Who produces [data].** 31 templates carry `keen::ecs::InteractionLootRefill` (48 bytes: `waitTime` Time +0,
`verbLoca` +8, `defaultSequence` +0x18, `items` BlobArray<LootRefill> +0x28; `LootRefill` 24 bytes:
`lootableItemRef` ItemReference +0, `refillCount` u32 +0x10, `maxCount` u32 +0x14). It is a **template component**
(the program's `tpl` list): no entity has a copy of it, every entity reads its template's (or a private copy through
its template slot, kiln.creatures' `Ai.Set`). The producers on this build:

| Templates (wild and their farm `PLACEMENT_HELPER_*` twins) | Cycle | Produce (per cycle, max held) |
|---|---|---|
| `Animal_Wildlife_T1_Goat_AG2` | 600 s | Milk +1, 8 |
| `Animal_Wildlife_T2_Catdeer_AG2` | 600 s | Uncooked Fae Deer Milk +1, 8 |
| `Animal_Wildlife_T3_Bird_Turkey_AG2` | 600 s | Eggs +1, 8 |
| `Animal_Wildlife_T4_Bird_Desert_AG2` | 600 s | Feather +1, 8 |
| `Animal_Wildlife_T5_Goat_Coldheights_Variation_Mountaingoat` | 600 s | Frizzy Goat Milk +1, 8 |
| `Animal_Wildlife_T5_Yak_AG2` | 600 s | Raw Wool +1, 8 |
| `Animal_Wildlife_T6_Capybara_AG2` | 600 s | Capybara Bristles +1, 10 |
| `Enemy_Animal_Wildlife_T4_Transformer_Sanddigger` | 600 s | Scales +1, 10 |
| player-planted fruit (`Scatter_Loot_*_PlayerPlanted_Refill`): date palm, banana, coconut, coffee, hazelnut | 120 to 180 s | Date +4/12; Banana +1/6 and Plantain +1/6; Coconut +1/12; Coffee Beans +1/8; Hazelnut +1/6 |
| `Prop_Chest_Cheat_Refill_*` (5 test chests) | 1 s | six building blocks +1000/1000 |

The wild templates hold the component too (the farm transformation keeps the template and adds `IsTame`, section 3), but
a wild animal's refill stands still: the wildlife program keeps it Unhappy ("Who is Unhappy" below; lab: a wild goat 7 m
and 317 m from a player). Only a farm animal's interaction lets a player take the produce.

**The program [static].** `interaction_loot_refill` (descriptor `0x137a120`, update `0xa8140`; flags `0x200`: the server
world and a client's prediction, never host-only): `tpl` InteractionLootRefill, `read` InventorySetup, `read_opt` Actor,
`write` DynamicInteractionLootRefill and InteractionOfferRuntime, `sys_read` BalancingRegistry and the item registry,
`other_write` Inventory, InventoryEmptyState, ItemState, OwnerRelationship, SlotSelection. No IsTame or faction in its
lists. Per entity, in this order:

1. **The timer** (`0xaadc0`). `keen::ecs::DynamicInteractionLootRefill` (8 bytes: `refillTimer` Time +0, the server's
   working state) is a **countdown in nanoseconds**:
   - `refillTimer == 0`: the timer is set to the template's `waitTime` (`0xaae19`…`0xaae4f`, through the write tracker
     `0x672cb0`) and nothing is refilled this step. A fresh entity starts its first cycle so; a `waitTime` of 0 keeps
     the timer at 0 for good: **a zero cycle never refills**.
   - else, when the entity has an `Actor` whose effective state has `Dead` (7) or `Unhappy` (22) (`0x3b970` with the
     mask of bits 7 and 22, `keen::actor::StateFlag`), the timer **stands still** and nothing is refilled.
   - else the timer goes down by the step's time (`[world+0x58]`, `0x664990`; saturating at the Time infinities) and is
     written back (tracked); the refill runs when it is **0 or less** (`setle`).
2. **The refill** (`0xa8410`…`0xa8833`), only when the timer said so: for each `items` element, the item's 32-bit id is
   FNV-1a-32 of its 16 GUID bytes; the producer's inventory count of it is read (`0x94b9c0`); with `maxCount` != 0 and
   `count >= maxCount` the item is skipped, else `add = min(refillCount, maxCount - count)` (`maxCount` 0: `refillCount`,
   no limit) goes into one inventory transaction (`0x1b5190`). When every add succeeded the transaction commits
   (`0x1b2a90`) and **the timer is set to the template's `waitTime` again**, read from the template slot at that moment
   (`0xa8853`…`0xa8889`); when one add failed (no room) the transaction rolls back (`0x1bb540`) and the timer stays at 0
   or less, so the program tries again at every step until there is room. A producer at its maximum of everything
   starts the next cycle without adding.
3. **The offer** (`0xa889a`…`0xa8b74`): when the producer holds any of its items, `InteractionOfferRuntime`'s
   `overrideVerbLocaId` (+0x14) and `overrideSequence` (+0xc) (the same members `interaction_taming` sets, section 3)
   become the FNV of the template's `verbLoca` and `defaultSequence`: the verb and sequence of collecting.

**What follows for Kiln [static].**

- `refillTimer` is the time left; a write of it is read by the program at its next step and carried on (the program
  writes it back tracked at every step it counts). Kiln never writes 0 (the program would start a whole new cycle).
- The cycle is read from the template at every cycle start: a template edit (kiln.gamedata's layer) reaches every
  producer of the template from its next cycle; a private copy (kiln.creatures `Ai.Set("InteractionLootRefill.waitTime")`)
  reaches one producer. The `items` BlobArray of a private copy keeps pointing at the template's data
  (docs/kiln/services/creatures.md, "Arrays in the component"), so the produce itself is per template only.
- A speed factor cannot change the step's time; a mod divides the remaining time once when a cycle starts (the timer
  jumped up): one write per producer per cycle (Kiln has no factor of its own since the owner's 12-11 rule, the API not
  features: docs/kiln/services/taming.md "A speed of your own").
- Save and replication: see "Saves" below. Clients take no part: the produce lands in the producer's inventory on the
  server and players see it through the game's own inventory replication when they interact (vanilla clients included).

**Who is Unhappy [static].** Two programs write the `Unhappy` bit (22) of `Actor.currentState`; a byte search of the whole
image for the bit's mask on `Actor+0xbf8` finds only these two (server `41bef056`):

- `animal_behavior` (update `0x4d310`, worker `0x4d0a0`, per animal `0x4b200`) for a tamed animal: at `0x4b9fc`…`0x4ba1f`
  it sets Unhappy when `AnimalSaved.needs` (+0x30; Shelter 0, Sleep 1, Food 2: docs/re/creatures.md 20) is not 0 and
  clears it when it is: **Unhappy = an unmet need**, rewritten at every update the program makes. A farm goat with no
  sheltered bed has the Shelter need, so it is Unhappy as soon as the program runs for it. The program pauses for an
  animal with no player within 150 m (`NpcCommon.closestPlayerDistance`, creatures.md 20), and the bit then keeps the
  value it had.
- `wildlife` (update `0x223460`, behaviour `0x222490`) for every entity it runs (a tamed one only when the template's
  `isWildlifeBehaviorActiveWhileTamed` is set: false for every producing template): at `0x2224df`…`0x22251b`, when the actor
  is `IsReadyForGameplay` (bit 50, test `0x3c5d0`), it **sets Unhappy unconditionally**; nothing clears it. So the refill
  of a wild producer stands still while the wildlife program runs it: wild animals do not fill their store before the
  farm transformation (which keeps the entity, adds `IsTame` and hands the animal to `animal_behavior`).

So a mod gets produce from a tamed animal by meeting its needs (a sheltered bed, sleep, food); Kiln's `Animals`
(Kiln.Creatures) reads them and repairs an animal the game left hungry or bedless. `AnimalProduce` reports the pause
(`ProduceState.Paused`: the program's own test, `Dead` or `Unhappy` on an entity with an `Actor`).

**Saves [cap] [lab].** The save does not keep the timer. kiln.world reads each component type's save and replication
bits from the running world (`registry+0x230` and `+0x190`, docs/re/world.md "The path"): `DynamicInteractionLootRefill`
has neither (lab, every run: `World.WriteInfo` save-tracked False, replicated False, its only game writer
`interaction_loot_refill`), so no write of it, the program's own tracked ones included, is ever marked for the save, and
a loaded producer comes back without a time left (0): the program then gives it a whole cycle at its first step
(`refillTimer == 0`, above). Kiln's raw writes (`SetTimeLeft`) are server working state only. The
two-phase probe (phase 1 sets distinctive times left, a SIGINT stop saves, phase 2 compares) could not show it end to
end: the game saved none of the producers a lab can make. Farm goats, date palms and a refill chest, spawned with
kiln.spawn or placed with `Build.PlaceProp` (the building helper's components) next to a spawned `Home_Base_FlameAltar`,
did not come back after the restart, while the spawned altars did (runs 7 to 13; runs 11 and 13 in a world copied from
lab2's save, which held no producer of its own to use instead). What the game saves is decided past the template's DoNotSave bit (docs/re/spawn.md "Persistence", docs/re/world.md:
"which entities the save tracks"); a player's own placement in a real base is the case left **[open]**, for a session
with a player that builds.

- **Lab** (0.2.0-dev.32.37 review, server `41bef056…`, probe `mods/tests/animal-produce-test` with a LABBOT bot; logs
  `/mnt/Dongus/kiln-wave/dev32/out/small-apis-1210/animals/`: lab-run5 (the lane's run, 14 of 18), lab-run7 and 9 phase 1 (32 PASS,
  0 FAIL), lab-run12 and 13 (33 PASS, 0 FAIL with the save-bit check)). Goats far from every player are deterministic: the bot stands 317 m away, beyond the 150 m within
  which `animal_behavior` runs, so they never turn Unhappy. Intervals are measured with the game's own simulation time (an
  untouched goat's countdown): on a loaded PC the server simulated 9.5 s while the 60 Hz clock said 20 s.
  - A spawned `PLACEMENT_HELPER_T1_Animal_Farm_Goat` has `DynamicInteractionLootRefill` (8 bytes), `IsTame`,
    `DynamicWildlife`, an `Actor`, an `Inventory` and no per-entity `InteractionLootRefill`. Its timer starts at 600 s and
    counts down by the simulation's time (599.683 -> 595.683 s in 4 s simulated).
  - `SetTimeLeft(2 s)` ends in a refill of 1 Milk and a new 600 s cycle; three `SetTimeLeft(0.5 s)` in a row give three
    refills (1 -> 4), each followed by a whole 600 s cycle.
  - Speed 2 (runs 12/13: Kiln's then factor; since the review the mod's own recipe on Read + SetTimeLeft, the same
    write): after a refill the next cycle reads 300 s.
  - An own cycle of 4 s at speed 2 (kiln.creatures' private copy and the speed write) refills every 2.00 s of
    simulation, 7 times in 13 s, each next cycle read at 2 s; another goat keeps 600 s; `ResetCycle` reads 600 s again.
  - A template edit through kiln.gamedata (6 s, +2 up to 16) reads back; a goat with no own cycle then refills +2 every
    6.0 s by itself (three refills); `ResetTemplate` restores 600 s and +1.
  - A player-planted date palm (`Scatter_Loot_Desert_Above_Datepalm_01_e_fruits_harvest_PlayerPlanted_Refill`: no
    `Actor`, an `Inventory` of 8 slots, Date +4 up to 12 every 120 s) with its template at 3 s, +2 up to 40 and a world-wide
    factor 3 for `ProducerKinds.Other` refills +2 every 1.00 to 1.03 s, each next cycle read at 1 s. A **maximum of 0 is
    no limit**: with `maxCount` 0 it went on adding (12 -> 16).
  - A farm goat 3 m from the bot is `Unhappy` within a few steps (no bed, shelter or food): `Paused`, its timer stays at
    the 1 s Kiln wrote and no Milk comes. A wild goat (`Animal_Wildlife_T1_Goat_AG2`) is `Unhappy` both 7 m and 317 m from
    the bot: its timer stands at 600 s.

## 11. Placing a bait the game senses (v1-bait, server 27410843) [static]

Server `8fbc801b…` (Steam 27410843). Static reading with capstone over the PE image (the exe is only read), the
program lists of `sigdb/programs/server/8fbc801b….json` and `tools/kfc` over the server's own data. Evidence:
`dev33/out/v1-bait/re/` (`bait-sensor-27410843.asm`, `bait-query-16a180.asm`, `aabb-query-67e5{00,30}.asm`,
`sensor-caller-224200.asm`, `behavior-update-2225f0.asm`).

- **When the sensor runs.** `0x221d90` (`taming/BaitSensor`) has one caller, `0x224270` (the flee and alert sensors'
  update), which the wildlife behaviour `0x2224e0` calls every update while the actor is ready for gameplay (actor flag
  50), **in every state**: the open question of `labbot.md` ("which wildlife states reach that call") is answered for
  this build. It looks only for a Tameable template (`Wildlife` `+0x80` bit 3); only when `0x221340` allows (no stamp at
  `+0x78`, or 10 s after it); only with no bait set (a set bait whose entity is gone is cleared first, `0x649020`); and
  only on its frame of the 32 (`0x6a19b0(world, 4)`). The query's answer goes to `foodBaitEntityId` (`+0x88`) with the
  time at `+0x80`; `hasSensedFoodBait` (`+0x8c`) turns on 0.5 s later.
- **What it looks for** (`0x16a180`). An AABB of the sensor range around the animal through `0x67e500` → `0x67e530`,
  filtered by component hash `0xfb877d0f` (data `0xbf726c`): FNV-1a of `keen::ecs::FoodBait`, not a collision mask.
  `0x67e530` looks the hash up in the registry's template components (`+0x30`) first and its entity components (`+0x88`)
  second (`0x651c70` both) and tests each entity's archetype bits: **a template's `FoodBait` counts.** Then, nearest
  first: the entity (`0x652240`); its template (`0x65f8b0`, the `TemplateInfo` GUID) must be the favourite food; the
  squared distance within the range; from `foodBaitAngleCheckMinDistance` on (4.0 m for the dog in this build's data,
  2.5 m in 26430253's) the angle to the animal's forward; the line of sight through the collider raycast `0x9419a0`.
  The first that passes is chosen.
- **So the sensor does not ask how a bait was made.** The item use's bait and a template spawn are the same template
  (`FoodBait_T2_Dog`: AttachToSurface, CheckPlayerInRange, ClientCollider, ClientInteractionOffer, Collider,
  ColliderResourceComponent, CurrentTransform, DestroyOnLoot, DismantleOverride, DoNotSave, **FoodBait**, Friction,
  Gravity, InertialFrame, InteractionOfferRuntime, LastTransform, ModelComponent, ModelRenderHint, ModelResource,
  MovementCollider, MovementColliderConfig, OnCreate, RenderTransform, RuntimePickupItem, SlopeConfig, SpawnTime,
  UiOffsets, Velocity, VfxComponent, VfxComponentResource, VfxParametersTemplateComponent). The item path adds
  `UsedItem` (hash `0x0b02361d`), which no taming program reads; no program lists `FoodBait` at all (the query names it
  itself). Both ways of making an entity put it in the entity grid the query reads (`spawn.md`).
- **Kiln's component reads miss it.** `World.Has`, `World.Find` and `GetComponent` read the entity components (`+0x88`,
  sigdb `world/registry.components`), never the template's (`+0x30`, `world/registry.templates`): their "no FoodBait" is
  the wrong map (section 6, corrected).
- **Ordinary pickup remains available** [static, and lab: trial 5 below]. The template supplies `RuntimePickupItem`,
  `DestroyOnLoot` and the interaction offer. Kiln adds no special pickup restriction or inventory charge. Mods decide cost.
  - **It takes two requests.** `interaction_attempt` (`0xa6840`) answers an `AcceptOfferedInteractionEvent` only with
    `InteractionAcceptedEvent` or `DeclinedInteraction` and notes guest and offer in `lastAcceptData`. No item moves.
    `loot_pickup_item` (`0x1ac590`) acts only on a `LootInteractionEvent`: its host must be the bait (`0x1ac7a4`) and,
    without `bypassInteraction`, its guest and offer those of the last accept (`0x1ac7b2` to `0x1ac7c8`). For a player the
    pickup sequence sends it, without the bypass (`actor_game_events`, `0x7b1f0` to `0x7b2a4`).
  - **Walking over a bait never collects it.** `loot_pickup_in_range` excludes entities with `InteractionOfferRuntime`, and
    every bait has one. A bot put 0.8 m from one got nothing in 40 s [lab].

The held `NativeTaming.PlaceBait` reads the animal's current favourite and sensor range, including per-animal
overrides. Section 2 lists 8.5 m for this dog and 10 m for the goat. The player item's 8 m placement setting does
not limit the creature sensor. An explicit spot ignores the distance argument. The default probe starts 1.5 m
above the height ahead and places the bait 0.05 m above the ground. Both paths use the full 3D range.

**The ground it finds is the voxel floor, not the top of a prop.** The probe is `Queries.GroundBelow`, which sees terrain
and building voxels only (`queries.md`). Statues, braziers and daises are entities with colliders. In the start vault
21 recorded bodies rested within 0.0001 m of the ray's floor. Five stood on props, 0.326 to 1.357 m above it. So the game
does not smooth a building floor. Where a body rests higher than the ray says, it stands on a prop. A bait aimed at such a
spot starts inside the prop. What happens then:

- **Up to about 0.55 m the game puts it on top** [static, and seen once for a thrown bait]. A bait has no `Actor`, so
  `0x6be9e0` moves it. After the step's sweep it casts a ray through the collider system (voxels and props) from 0.5 m
  above the feet (`0x6bf15e`) to 10 m below (`0x6bf112`). For a hit at or above the feet the height above ground becomes 0
  (`0x6bf39b` to `0x6bf3ce`), and at height 0 the position is set to the hit (`0x6bf7d8`, `0x6bf83f` to `0x6bf855`). A
  thrown bait rested on a dais at exactly its top, 0.356 m above the voxel floor.
- **Inside a taller prop it ended on top too** [lab]. Three baits from the template, put 0.05 m above the voxel floor inside
  props 0.755, 1.357 and 4.2 m high, came to rest at exactly those heights. The two lower ones were there at the first look,
  the third 0.17 s later. Why the ray from inside reaches the top is not traced. On a high prop the bait is out of an
  animal's reach, and the call may then return null after 15 seconds and remove it.

No Kiln query returns the height a body would rest at on a prop. `CheckBodyPlacement` reports that a collider is in the way
but not its height. A mod that needs an exact spot next to props can pass the position itself.

The spawn is transient and untracked. Kiln captures the server session and both entity generations before
publishing the spawn event. The task observes `foodBaitEntityId` for 15 seconds of simulation and returns the
id only for this animal and this live bait. The timeout ends pending observation. It never takes a selected
bait back, touches a replacement or undoes a pickup. A pending failure checks other live animals for a claim
before removal. The game's ordinary thrown bait and step handling are unchanged.

**Seen in a lab** (27410843, December 20, dedicated server with a bot player, `dev33/out/v1-bait/REVIEW-12.md`). Nine fresh
wild dogs (`Animal_Wildlife_Dog_05_white_AG2`), each 2 m from its favourite bait on a flat floor, and each chose it:

- **How a bait was made makes no difference.** A thrown bait and three of `PlaceBait`'s (in front, at an exact spot, after a
  wrong bait) were pursued and eaten to the end. The dev.32 template spawn and a grounded one were pursued and the meal began, then
  they were cleaned up. Every choice fits the one update of 32 that `0x6a19b0` gives that dog (update + entity id divisible by 32),
  and all seven dogs that were left alone began to eat exactly 141 updates after it. A cat's bait was ignored for 5 s.
- **A whole meal leaves the eat timer at 0, a petting step does not.** The step zeroes it in the update in which it destroys
  the bait (`0x22017a`). `EatBait` goes on adding time first (`0x2254dd`) and returns while the pet sequence plays
  (`0x2254e9`), so the timer read 0.233 s (14 updates) when the dog left Eat, and kept that value. The next choice of a bait
  zeroes it (`0x221f9a`). The step came 225 updates (3.75 s) after `PetStep`.
- **A dog that runs from a player keeps its chosen bait** and comes back for it, again and again, while the player stays near.

**Trial 5** (27410843, December 20, 4:56 to 5:05 PM Eastern, dedicated server, a bot player who is no admin, Kiln at
`90b0af3b7d`; `dev33/out/v1-bait/TRIAL-5.md` and `REVIEW-13.md`). All twelve phases and the restart passed:

- **A player picks a placed bait up through the game's own pickup.** A fresh dog chose `PlaceBait`'s bait (update 14139)
  and `PlaceBait` answered it. The bot went 0.8 m beside it (the dog ran), labbot's accept was taken by the game (update
  14183, offer 1, guest the bot), then `tf loot` sent the loot request without the bypass. At update 14197 the game's
  item receipt (`ItemsReceivedEvent`) named this bait, the bot, `Food_T2_Dog_Bait`, count 1, a world pickup, no mod grant
  and the placing mod as the spawn's origin. The bait went, the bot had one item more, the dog no progress and no meal.
- **The rest again, with the corrected checks.** Three placed baits (in front, at an exact spot, after a cat's bait the dog
  ignored for 5 s) were eaten to the end, each past 15.5 of its 16 s. A petting step on a placed bait counted for the bot
  (timer 0.233 s after it). A pending bait 4.5 m behind a dog went with the placing mod's reload. An exact spot 9.5 m away
  was refused at once (`OutOfRange`) and spawned nothing. A chosen bait whose dog was then removed lived through two world
  writes (to revision 11), and after a restart of the same world (revision 13 loaded, a new process) none was there.
- **A bait the player throws carries `DoNotSave` too** (the scans of `player`), so the game never saves a bait; a placed
  one is the same, whichever of Kiln's transient flag and the template's own component put it there.
- **Kiln's watch reported a bait taken away mid-meal as eaten** (fixed since). In `old` the lab mod destroyed a plain
  spawned bait 0.18 s into the meal, and `NativeBaitEatenEvent` said `eaten (no step)` before the dog was removed. The
  watch checked only that the bait entity was gone, so a pickup during a meal read the same, for thrown baits as well.
  It now also asks the game's own mark of a finished meal, `hasFullyAtenFoodBait` (sections 3 and 9.2), and says
  nothing while it is clear, unless the progress rose as the bait went (the step took it). The scans show the mark set
  after a whole meal (`player`: Roaming, `ate` true) and after a step (`placestep`: at update 15693 still state 15
  with no bait, progress 1, `ate` true; at 15706 Roaming, `ate` still true). No scan saw a dog after a bait was taken
  away mid-meal (`old` and `template` removed the dog right after), so that the mark stays clear then is section 3's
  static reading, not yet tested on a live server. A build whose kiln.types cannot read the mark keeps
  `taming.native`; there the watch counts any bait gone, as before, and kiln.log says so once.

**Switched on (December 20).** `taming.native_bait` is on wherever a server world runs, a dedicated server or a world a
game hosts, still experimental (KILNX002); the lab switch (`kiln/control/taming-bait.lab`) is gone. **Still open:** not
tried live are a hosted world (the game in the client exe, 27410447), animals other than this dog, animals the world spawned itself, spots to the side or with something in between,
two players, many baits at once, and a real client (what it draws, its own pickup key).

For persistence, witness a live untracked bait across two successful world writes. Keep the world id, revision,
process start and bait location from `save.json`. Restart the same server world, verify a later process start and
at least that revision, load the previous spot and check for residue with `--phases residue --witness <save.json>`.
A reload alone, an unloaded area, a failed scan or a fresh world cannot prove cleanup. This passed on December 20 (trials
4 and 5).

## 12. Which animal an id is: the watch's serial (1.0) [static]

The watch kept what it saw of an animal by its entity id alone (since dev.32). The game reuses an id once its entity is
gone, so an animal that took a gone animal's id between two looks, or while nobody listened, was read against the gone
one: a false or late step, bait or tame, a hook's `Remove` of the new animal, and the old one's `TamedBy`/`LastStepBy`.
Since 1.0 each watched animal keeps its serial: kiln.world's incarnation of the id with the world session, the identity
`PlaceBait` checks (`GameNativeTamingWorld.Identity`, `world.entity_incarnation` and `world.ecs_read`). Another serial
under the id is another animal, seen fresh. No serial (unreadable, or generation 0) checks nothing: the watch goes by the
id, as before.

**Does a serial survive a save and load? No, by construction** (offline; [entity-lifetime.md](entity-lifetime.md),
`native/services/world/lifetime_ledger.h`, `ecs_lookup.cpp` 106-115):
- An incarnation is minted at every emplace into the server storage's entity map, from one counter per ledger (one per
  process): never 0, never repeated. Loading a save makes its entities through the grid deserializer and the state
  applier's create-or-update, which is the emplace, so every loaded animal gets a new serial. A world stop forgets that
  storage's serials, and a new process starts a new ledger.
- kiln.world's entity reads report that incarnation as the ref's generation once the ledger runs (0: the id has none;
  a busy ledger answers unreadable, never another entity).
- `EntityRef`'s spawn stamp (`identity.entities`) does not survive either: entities loaded from the save carry no
  SpawnTime (`SpawnStampSource`).
- So nothing the watch keeps can be carried over a load by the serial, and nothing is lost by it: the watch starts anew
  with each world session (`NativeBaitRuntime.Epoch`, `Lifecycle.ServerSession`: a dedicated server's one, or each world a
  game hosts), and `TamedBy` was never saved (the game keeps no tamer, section 4).

**Rebirths and streaming.** The ledger also mints a new serial when the state applier updates a record in place under an
id that is still there (a "rebirth"). For the same animal that would read as a new animal: no event, `TamedBy` empty. All
166 server-stop lines of kiln.world's ledger in the dev.33 lab logs under `dev33/out` (20 lab folders, dedicated servers;
list in `dev33/out/v1-taming-identity/logs/ledger-rebirths-dev33-labs.txt`) count **0 rebirths**. Their births equal
their retirements, but that says nothing about streaming: a world stop retires every entity, and a retirement followed by
a birth under the same id counts as one of each, not as a rebirth.

The dedicated server does unload far areas within a session: `world/SceneCellUnload` unloads a 256 m cell once every
corner is over 258 m from every player, and the keep-area lab saw 729 entities near the spawn fall to 22 a second after a
lease ended with the bot 778 m away ([world.md](world.md), keeping a far area). An entity that comes back enters the
entity map again through the emplace, the map's only insertion (streamed grids: the world update's grid deserializer and
create-or-update, [collider-registration.md](collider-registration.md)), so it has a new serial: a returning animal reads
as a new animal. While anyone listens that is as before 1.0 (a look
that finds the id gone forgets it). Only through a time nobody listens did the id alone carry `TamedBy` over, and only if
the animal came back under the same id. Open for the end-phase lab: whether a streamed animal keeps its id, and whether
the server ever updates a live animal in place.

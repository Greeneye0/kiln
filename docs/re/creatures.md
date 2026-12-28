# Creatures and NPCs: definition, AI, attacks, looks, spawning (server svn 1285601, client 26404966)

Sources:
- **Game data:** read offline from the client's `enshrouded.kfc` with `tools/kfc` (our MIT reader; game build
  `1285601|release_1.0`; reflection from the client exe 26404966, 12,658 types).
- **Code:** the dedicated server exe svn 1285601 (sha256 `c5c9fe50…`, RVAs below; capstone, the program-descriptor
  table, EMF's patterns re-found).
- **Runtime:** the lab `creatures` (a copied save, no player), with probe mods (now `mods/tests/creatures-test`).
  - The offline numbers can be reproduced with `tools/kfc/kfc.py decode <guid> <type>` and a loop over
    `list --type keen::ecs::TemplateResource`.
- **Background:** EMF 0.3.3 docs (MIT: `engine_parts/ai.md`, `re_companions.md`, `re_companion_orders.md`,
  `re_templates.md`, `components.txt`; builds 1269579/1273043). Nothing from kfc-parser.
- **Impact VM, sequences, buffs and player abilities:** `docs/re/abilities.md` (VM format, natives, config binding order
  §1, live semantics §7, server/client split §6), cited as **[abil]**.

Tags:
- **[data]** = an offline decode of the game's resources.
- **[dis]** = read in the server code at the address given.
- **[rt]** = seen in the running lab (quoted).
- **[emf]** = EMF's finding on an older build, not re-checked here.
- **[hyp]** = hypothesis.

Everything not tagged **[hyp]** is proven by one of the first three.

## Short answers

| Question | Answer | Tag |
|---|---|---|
| What is a creature? | An `ecs::TemplateResource`: a name and a flat list of ~110 component values (no inheritance at run time). Variants such as `_BossHealthBar`, `_hookPtE` and `_SummonStone` are whole template copies. 538 templates carry the enemy AI, 92 wildlife, 57 animal, 58 villager/NPC (12,269 templates in all). | data |
| Where do stats come from? | Attribute components (`Health`, `Level`, `DamageSusceptibility`, `DamageMod`, `Movement`, …) whose formulas live in `AttributeContainerResource`. `enemy_scaling` turns `Level` (+ player count) into max health: level 1 → 119, 10 → 417, 12 → 511 for the Vukah, live on the server without a player. | data, rt |
| AI? | Program `enemy01`: a state machine (30 states × 33 conditions, table in `.data`). Its tuning is the template's `Enemy01BehaviorState` (2,520 B: aggro, combat, roaming, flee, guard, patrol, sleep, …). **Which attack and when** comes from data, the creature's **arsenal** (201 arsenals, 619 attacks, 399 behaviour rules in one resource). Villagers: `npc_active_behavior`. Server-only. | data, dis, rt |
| Attacks? | An arsenal attack names an `ActorSequenceResource`. Its `actor::SpawnImpact` events spawn an ImpactProgram with config values (damage 17.5, hit reaction, push-back, damage types), the same machinery as player abilities. | data, abil |
| Bosses, phases, shields, adds? | Arsenal behaviours: `IsInPhaseConstrain` (293 uses), `SetPhaseAction` (124), `EnemyHealthPercentageConstrain`, `SetImmuneAction`, `SendToggleEventAction`, `SpawnedEntitiesAliveConstraint`. Phase GUIDs live in `EnemyPhases`/`DynamicEnemyPhases`. Weak spots are child entities with their own `DamageSusceptibility` that pass hits to the parent. | data |
| Looks? | Client-only template data: `ModelResource` → RenderModel (skinned, names its skeleton), `AnimationGraphResourceComponent2` (same skeleton), VFX. The server has **no** model component. Scale is a per-entity `ScaleComponent` plus the transform scale (both sides). Monsters have no tint component; humanoid NPCs have `CharacterSetup` colour presets. | data, rt, emf |
| Can a mod change things live? | Yes, on the server:<br>• template data is shared, read-only resource memory; a write through `VirtualProtect` reaches every entity of the template at once;<br>• the per-entity template slot can point **one** entity at a private copy, and `enemy01` reads the copy for that entity only;<br>• dynamic components (faction, level, scale, resistances, loot labels, speed) are per entity and writable. | rt |
| Why don't enemies act in the lab? | Ordinary spawned AI waits for gameplay readiness/streaming. The old forced-ready lab did not walk, but dev.28 loaded nonplayer path queries succeeded (§13). Direct ActorInput control has a separate blocker: steering_locomotion overwrites movement while SteeringAgent remains (§15). | dis, rt, static, lab |
| New creatures? | `createEntity` locks the template **resource** by GUID, then looks up a `TemplateInfo`; both are needed, on the server and on the client. A clone therefore needs a new resource (kiln.assets can serve new resources of any type) plus a TemplateInfo; clients need the same definition. | dis |
| Vanilla clients? | They see server-side changes (stats, level, faction, AI, attacks, loot, spawns) through the normal replicated components (NetworkHealth, NetworkLevel, NetworkEnemy, NetworkActor, transforms). New templates, model changes and anything client-only need Kiln on the client. | rt for the server half, hyp for the client half |

## 1. The creature definition (data)

### 1.1 Templates
`keen::ecs::TemplateResource` (24 B, type hash 0x39768775; 12,269 resources) **[data]**:
- `+0x0` `name: string`;
- `+0x8` `family: TemplateFamily`;
- `+0x9` `predictEntity`, `+0xa` `farCulling`, `+0xb` `omitTransformReplication`;
- `+0xc` `proxyModelId`;
- `+0x10` `components: BlobArray<BlobVariant<ecs::Component>>`.

A template is a flat component list. `tools/kfc decode <guid> keen::ecs::TemplateResource` gives it as JSON.
`Base_*` templates exist (87 with enemy AI) but are complete templates themselves; nothing inherits at run time.

| Family (by component) | Templates | Examples |
|---|---|---|
| `Enemy01BehaviorState` (enemy AI; all 538 also have `EnemyArsenalReference`, `NetworkEnemy`, `Faction`, `Level`, `Health`) | 538 (341 Melee, 106 Ranger, 91 Mage by `enemyClass`) | `Enemy_Vukah_Melee`, `Enemy_Fogger_*`, `Enemy_Boss_*`, `Player_Companion_*` (summons are enemy-AI actors with faction PlayerAlly) |
| `Wildlife` | 92 | `Animal_Wildlife_*`, fish |
| `Animal` (farm/tame) | 57 | `Animal_Baby_*`, pets |
| `ActiveNpcState` (villagers, workshop NPCs) | 58 | `NPC_Workshop_Blacksmith01`, `Townsfolk_*` |
| `Boss` | 54 | `Enemy_Boss_Fog_Dragon`, `Enemy_Boss_Vorgoth_Phase1_Humanoid`, `*_BossHealthBar` variants |
| `EnemyPhases` | 114 | bosses and elites |
| `RandomSpawner` (spawn points) | 606 | `Spawnpoints_Enemy_Scattering_Wildbeast_Wolf_Above_1-3_Enemies` |
| `TriggerSpawner` / `TriggerBoxMultiSpawner` / `RayCastSpawner` / `WhiteboxRandomSpawner` | 33 / 14 / 20 / 7 | boss arenas, waves |
| `Enemy_Weakspot_*` (by name) | 66 | `Enemy_Weakspot_Vukah_Melee_Head` |

- Factions of the 538: Fogger 180, Scavenger 88, Skeleton 70, WildBeast 63, Ancients 37, PlayerAlly 36, Vukah 24, Drak 12,
  others small. `keen::FactionType` has 16 values: Environment 0, HitAll, Fogger, Vukah, Scavenger, Wildlife, WildBeast,
  Player 7, AutomatedPlayer, HitOthers, Skeleton, PlayerAlly 11, FarmAnimal, Cyclops, Drak, Ancients 15.
- 206 distinct models, 106 animation graphs and 190 arsenals serve the 538 enemy templates. Variants share the model
  and graph (one Fogger model serves 51 templates; the Vukah graph serves 7).
- The full survey: a local `templates.jsonl` (component list per template) and
  `templates_full.jsonl` (full decodes of creature/NPC/spawner templates).

### 1.2 Example: `Enemy_Vukah_Melee` (`d5d05217-52dc-467a-9192-26b4f661d8d9`), 111 components [data]
| Area | Component → value |
|---|---|
| identity | `Faction` Vukah, `EntityTagContainer` (1 tag), `DoNotSave` |
| AI | `Enemy01BehaviorState` (combat/aggro/… setups, below), `EnemyArsenalReference` → arsenal `e30312e7-9749-4329-8bfd-469a295747b5`, `Aggro {applyEnemyValue, sightCheckSlot Head}`, `FleeSensor`, `FriendSensor` (32 m), `MovementSensor`, `PathWalker` + `PathFinder`, `SteeringAgent`, `EnemyMarkerCheck` (50 m) |
| stats | `Level [1, 105]`, `Health` (0s: derived), `Stamina [30,…]`, `Strength/Dexterity/Intelligence [100]`, `DamageMod [0, 0.75, 1, 0]`, `DamageSusceptibility` (19 floats: …Pierce 0.8, Explosion 1.2, …), `Movement` (18 speeds: walk 2.4, run 5, …), `EnemyScaling {updateInterval 5 s, playerCount healthScaling 0.48, damageScaling 0.05, levelScaling health ×1.2}`, `CombatFlags`, `ExecutionTarget`, `PacifiedState {canBePacified}` |
| loot | `RandomLoot {defaultLabels fa76a666-…}`, `RandomLootSlotCount {1..4}`, `RandomLootContainer`, `ExperienceSource {xpMod 1.0}` |
| look (client) | `ModelResource` → RenderModel `7d9ae3f5-…` (`char_enemy_vukah`, 3 PBR materials, 5 LODs, skeleton `aa1770ef-…`, 86/97 joints), `AnimationGraphResourceComponent2` → `6d44ec65-…` (same skeleton), `ScaleComponent 1.0`, `Fade`, `HitReactionBehavior` (per-reaction sequences), `UiOffsets` (health bar 2.3 m) |
| children | `SubEntities` (2 entries: a VFX link on HandL and the head weak spot) + `HookShotAnchorSubEntity` |

### 1.3 Template vs per-entity data, server vs client
The engine splits components:
- **template** components: one shared copy per template;
- **dynamic** components: per entity, in archetype chunks;
- flags `server_only` / `client_only` / `is_dynamic` / `do_not_save` / `savegame_relevant` (EMF `components.txt`, from the
  game's registration).

**On the dedicated server, for a spawned Vukah [rt]** (`World.ComponentSize` > 0 = dynamic, `GetTemplateComponent` ≠ 0 = template):
```
per-entity (dynamic) components: Faction=1, Level=16, NetworkLevel=2, Health=40, NetworkHealth=8, ScaleComponent=4,
  DynamicEnemy01BehaviorState=1256, NetworkEnemy=8, DynamicAggro=2848, DynamicEnemyScaling=40, DamageSusceptibility=84,
  DamageMod=24, Movement=80, CombatFlags=12, PacifiedState=16, SelectedTargets=2184, RandomLoot=36, RandomLootSlotCount=2,
  DynamicSubEntities=64, DynamicEnemyAiming=40, DynamicHitReactionBehavior=356, Actor=3832, CurrentTransform=56,
  ExperienceSource=8, Strength=20, Stamina=40, DynamicPathWalker=456, DoNotSave=1, ClientNoBuildZone=8, UiOffsets=80,
  DynamicLocomotion=456, ExecutionTarget=16, DynamicFleeSensor=64, FriendSensor=36
template-only components: EnemyArsenalReference, Enemy01BehaviorState, Aggro, EnemyScaling, SubEntities, EnemyAiming,
  HitReactionBehavior, EntityTagContainer, AnimationGraphResourceComponent2, ColliderResourceComponent, PathWalker, Fade,
  Locomotion, MovementColliderConfig, FleeSensor
absent: ModelResource, ModelDynamic, OverrideLevel, EnemySettings, EnemySensor
```

What this means:
- **ModelResource is in the template resource but not in the server world** (EMF flags it `client_only`): the server
  knows nothing about a creature's model.
- Faction, level, scale, resistances, damage mod, speeds, loot labels and XP factor are **per entity** and can be changed
  for one creature without touching its template.

EMF flags for the relevant components:

| Flag | Components |
|---|---|
| `server_only` | EnemyArsenalReference, EnemyScaling, EnemyPhases, EnemyAiming, Locomotion, RandomLoot, CombatFlags, SelectedTargets, SubEntities, OverrideLevel, EnemySettings, Equipment, ExperienceSource, BossHealthBar, RandomSpawner |
| `client_only` | ModelResource, ModelDynamic, VisualEquipment, VfxComponentResource, RenderEquipment, HighlightColor |
| both sides, dynamic | Faction, ScaleComponent, CurrentTransform, NetworkEnemy, NetworkLevel, NetworkHealth, PacifiedState, CharacterSetup, Inventory |

### 1.4 Template data at run time
- **Same data on the server as in the client's .kfc [rt].** `GetTemplateComponent(world, 0x52487b01, entity)` (server
  `0x64fae0`) returned data whose fields equal the offline decode:
  ```
  template values: combatSetup.preferedDistance 5 (kfc 5), aggroSetup.viewRange 18 (18), viewConeHalfAngle 88 (88), aggroRange 10 (10),
  alarmedAggroThreshold 500 (500), guardSetup.startDistance 10 (10), targetDistance 3 (3), canGuardPlayer 1 (1), homeZone.radius 10 (10),
  enabledFeatures 0x613953f, enemyClass 0 (0 Melee), threatFactor 1 (1), cooldownGroups[0].cooldown 4s (4)
  EnemyArsenalReference (template) = e30312e7-9749-4329-8bfd-469a295747b5 (kfc e30312e7-9749-4329-8bfd-469a295747b5)
  EnemyScaling (template): updateInterval 5s playerCount healthScaling 0.48 (0.48) levelScaling.health 1.2 (1.2)
  ```
  So the reflection layouts of the client exe fit the server's memory (`Enemy01BehaviorState` is 2,520 B; EMF's 2,504 B
  on 1273043 is outdated).
- **Read-only resource memory, shared [rt]:**
  ```
  template memory: protect 0x2, type 0x20000, region 0x61F63000 + 407.9 MB, allocation 0x5CD50000
  Vukah B = 2543: Enemy01BehaviorState template at 0x61F633B8 (same as A: True)
  template write (aggroSetup.viewRange 18 -> 42.5 through VirtualProtect): A sees 42.5, B sees 42.5
  a Vukah spawned after the write (2544) sees 42.5
  restored viewRange 18; template memory protect after the write: 0x2
  ```
  This is the same kind of allocation as the item/recipe data kiln.content writes (docs/re/content.md §3).
- **Per-entity template slot [dis] [rt].** `GetTemplateComponent` `0x64fae0` → `0x64fa00`:
  - type index t from the map of all components (`registry+0x30`, `0x64dc40`; it says nothing about a template part:
    [world.md](world.md#template-values-020-dev3333-server-27410843-client-27410447));
  - entity record from the entity map (`storage+0x148`, `0x650c50`);
  - pointer = `*(record+0x20 chunk + archetype(record+0x18)[0x584 + 2t] + record+0x30 index × 8)`.
  That 8-byte slot is per entity. Pointing it at a private copy changes the template data for that entity only:
  ```
  A 2542: template ptr 0x61F633B8; slot 0xB66BE4D0 holds 0x61F633B8 (match True)
  A now reads template 0x7D267060 (copy 0x7D267060) viewRange 99; B reads 0x61F633B8 viewRange 18
  10 s after the override: A template 0x7D267060 (copy True) ... enemy01 behaviour update for A saw the copy 250x, the original 0x
  after 6 spawns, 2 destroys and a teleport: A template 0x7D267060 (copy True), slot now 0xB66CE4E0 ...
  ```
  The game moved A to another chunk (the teleport's archetype change) and carried the pointer along. The program reads it
  from its iterator: the behaviour context's `+0x50` was the copy. In each step, `+0x48` held A's dynamic state, so the
  test matched A by that pointer.
- Nothing of this is saved: templates are reloaded from the game files at every start (EMF; the save keeps template
  GUID + transform + a few components, docs/re/spawn.md).
- **A copy must keep the template's arrays [dis] [refl].** `BlobArray` and `BlobString` fields are `{s32 offset from
  the field to its data, u32 count}`, like every offset in a TemplateResource (7.8). A byte copy elsewhere reads its
  arrays from wherever that offset lands next to the copy. Of the components a creature copies, `ActiveNpcState`
  (`socializingSetup.sequences.greetings/talking/reactions` at `+0x1b0/+0x1b8/+0x1c0`), `FleeSensor` (`tags` `+0`) and
  `SubEntities` (`+0`) have them; `Enemy01BehaviorState` has none. The villager's NpcSocializing handler (`0x1fcd80`,
  dispatch `0x1ef600` state 11) reads them through the slot: `rbx = [ctx+0x450] + 0x1b0` (`0x1fd228`), `movsxd rax,
  [rbx]`, count `[rbx+4]`, data `rbx + rax`, a random entry × 16, then the 16-byte ActorSequenceReference
  (`0x1fd310`). Since 0.2.0-dev.31.32 kiln.creatures re-points those fields at the template's data in every copy
  (refl.cpp `copy_component`, walking the reflection through structs, bases, typedefs and fixed arrays), and places
  such a copy within 1 GB of the template data so the s32 reaches (the heap can be far more than 2 GB away under the exes'
  high-entropy ASLR). A type with a reflection kind it cannot walk, or arrays out of reach, gets no copy
  (`KILN_ERR_UNAVAILABLE`). Linux test: `native/services/creatures/tests/copy_relative_test.cpp`.

### 1.5 Stats and scaling
- **Attributes [data].** `AttributeContainerResource` `8f1fd455-…` defines 40+ attribute structures with debug names and
  formulas (`AttributeStructure.calculation: BlobArray<AttributeCommand>`). Examples:
  - `Health {Health, Health_Min, Health_Max_Base, Health_Max_Adder, …}`
  - `Level {Level, Level_Max}`
  - `DamageSusceptibility` (19 slots: Physical, Cut, Pierce, Blunt, Wood, Stone, Metal, Poison, Explosion, SkillShot,
    Magical, …)
  - `Movement` (18: Walk, Run, Sprint, Combat, Patrol, Flee, PushbackMod, RotationMod, …)
  - `DamageMod`, `Armor`, `CritChance`, `DamageModAgainst_Faction_*`, `Threat_Pool*`, `AllyAggroMultiplier`.

  A creature's attribute component holds the slot values (`dataStorage`); writes go through attrAdd/attrRecalc
  (docs/re/combat.md).
- **Level → health [rt].** Program `enemy_scaling` (#37, `0x12fa80`; reads EnemyScaling, Level, DynamicAggro; writes
  DynamicEnemyScaling, Health, Stamina, DamageMod; sys-read BalancingRegistry, ServerPlayers) runs on the server with no
  player:
  ```
  wrote A: Faction 3 -> 11, Level 1 -> 10, DynamicEnemyScaling.nextUpdateTime -> 0; health now 119/119
  A 8 s after the writes: ... Level 10/105 NetworkLevel 10 | ... lastLevel 10 ... | faction 11 | ... health 417/417
  D (OverrideLevel 10 via kiln.spawn) ... 6 s later: ... Level 10/105 NetworkLevel 10 ... health 417/417
  2561 (Level dataStorage 12 at spawn): ... Level 12/105 NetworkLevel 12 ... health 511/511
  ```
  The same 119 → 417 as EMF's in-game companion test. The health formula (`htkStartPve/htkEndPve`, `BalancingTable`)
  is decoded in §19. Player-count scaling is `EnemyScaling.playerCountScaling` (health +48 %, damage +5 % per player for the
  Vukah).
- Per-attack damage is not a creature stat: it is the attack's SpawnImpact config (17.5 for the Vukah swing, §3.2),
  scaled by the creature's `DamageMod`/level in `applyDamage` (docs/re/combat.md, abilities-research).

## 2. Behaviour (AI)

### 2.1 Programs and functions (server 1285601)
The program table was parsed from the 0x188-byte descriptors that `RegisterAllPrograms` registers (706 of 757 getters
matched by the scan) **[dis]**. The function addresses come from EMF's patterns (1269579), each unique on 1285601 **[dis]**.

| What | RVA | Notes |
|---|---|---|
| `enemy01` (#226) update | `0x12db50` | iterator 0x648; per-entity `0x12ce30` → behaviour update `0x135470` (ctx `+0x48` DynamicEnemy01BehaviorState*, `+0x50` the template Enemy01BehaviorState*). Access: tpl Enemy01BehaviorState, EnemyArsenalReference, PathWalker; sys-read g38_enemy::EnemyArsenalRegistry, g38_enemy::EnemyRegistry, AttributeRegistry, Daytime, PathGridSystem, VoxelGrid, … |
| HandleCondition | `0x12c4b0` | `next = table[state*0x21 + cond]` with the table at `0x14C5B70` (`lea rbx,[rip+0x13996a6]` at `0x12c4c3`); feature gates `[dyn+0x4bc]`/`[dyn+0x4c0]`/`[tpl+0x99c]` (EnemyFeature bits, e.g. 0x400 ReturnHome, 0x800 FleeHome) |
| SetState | `0x12af10` | `dl` = new state (seen: 4 Spawning, 2 Idle, 15 Roaming) |
| StateDispatch | `0x13a7f0` | per-state enter/execute/exit |
| `enemy_combat_targets` (#109) | `0x13e580` | aggro slots → `SelectedTargets[0]` (EMF ai.md §5; descriptor and pattern agree) |
| `enemy_sensor` #432 `0xf4040`, `friend_sensor` #431, `flee_sensor` #433, `danger_sensor` #434 | | perception |
| `enemy_threat_events` #221 `0x1310b0`, `call_factions_for_help` #85, `threat_timestep` #151 | | threat/help |
| `enemy_launch_projectiles` #223 `0x12edf0`, `enemy_attack_attachment` #81 | | ranged |
| `network_enemy` #228 `0x1316a0` | | DynamicEnemy01BehaviorState → `NetworkEnemy {state, awarenessState, awareness}` |
| `actor_spawn_entity` #259 `0x454f0` | | runs SpawnImpact/SpawnEntity events of sequences **[abil]** |
| `actor_is_ready_for_gameplay` #29 `0x7d1a0` | | sets/clears Actor `+0xBF8` bit 50 (`shr rcx,0x32; and cl,1`, `xor [rax+0xbf8]`); PlayerInput `+0x5b8` for players; streaming checks `0x176670`/`0x1765d0` for others |
| villager `npc_active_behavior` #234 | `0x1f86b0` | worker `0x1f7850`, SetState `0x1f6da0`, FinishState `0x1f7750`, RunStateMachine `0x1fe460`, StateDispatch `0x1ef600`, DecideTask `0x1fb8c0`, SetDecision `0x1f65b0`, NpcCommandEvent handler `0x1f3320` (12-byte pattern, unique but short) |
| `wildlife` #232 `0x21f880`, `animal_behavior` #237 `0x4c500`, `guard_interactions` #405 `0xc2970`, `path_walking` #245, `pathfinding` #246 | | |
| `random_spawner` #654 `0x103bb0`, `trigger_spawner` #652, `spawn_sub_entities` #532, `conditional_despawn` #658, `limited_entity_spawn` #538, `unique_npc_init` #288, `boss_display` #464 | | spawning (§5) |

### 2.2 The enemy state machine
- `enemy01::State` (30): Invalid 0, Start, Idle 2, Dead 3, Spawning 4, Investigate, Combat 6, ReturnHome, FleeHome,
  WaitAtHome, ReactToNoise 10, Patrol, TurnAfterPatrol, WaitAfterPatrol, ControlledByAttack 14, Roaming 15, Flee 16,
  WaitAfterFlee, Falling, Hit 19, Guard 20, Interact, Landing, BlockProjectile, MoveToMarker 24, Sleep, Circling, AvoidWater,
  Revive, Stunned 29.
- `StateCondition` (33): Death 0, TargetSelected, TargetLost, IsFinished 3, TargetUnreachable, TargetOutsideLeash,
  NoiseHeard, ProjectileHeard, HasReachedNo/Low/HighAwarenessState 8-10, IsReadyToPatrol, IsReadyToInteract, …,
  WantsToFlee 17, HasBeenHit, …, NeedsToGuard 23, …, IsExhausted 30, IsHelpingEnemy, NeedsToInvestigate 32.
- The transition table lives in `.data` and is filled at first use **[rt]**:
  ```
  Idle(2)   = 3,6,0,0,0,0,10,0,0,0,0,11,21,0,14,15,26,16,0,5,5,18,19,20,22,0,24,25,27,0,29,5,5
  Combat(6) = 3,0,7,7,0,8,0,23,0,0,0,0,0,0,14,0,0,16,0,0,0,18,19,0,22,0,0,0,27,0,29,0,0
  Spawning(4) = 3,0,0,2,0,…
  ```
  E.g. Idle + TargetSelected → Combat; Combat + TargetLost/IsFinished → ReturnHome; Combat + TargetOutsideLeash →
  FleeHome; any + IsExhausted → Stunned. The table is global for all enemy types: per-creature behaviour comes from the
  template's feature mask and setups, not from the table.
- **Feature switches:** `Enemy01BehaviorState.enabledFeatures` (template, `+0x99c`) and `DynamicEnemy01BehaviorState`
  `enabledFeatures`/`disabledFeatures` (`+0x4bc`/`+0x4c0`, per entity) gate states.
  - `EnemyFeature` (27 values): UseTaunt, UseThreatSystem, UseBlocking, Move, Prowl, Rotate, RotateWhileStanding,
    Patrol, Roaming, ShowSpawnSequence, ReturnHome, FleeHome, Combat, Interact, TriggerAlarm, CallForHelp, Run, IdleTurn,
    BlockProjectiles, SearchForCover, MoveToMarker, Sleep, RunAround, Circling, StunnedState, Awareness, Investigate.
  - Arsenal actions `Enable/DisableFeatureAction` toggle them at run time.
  - The Vukah's mask: UseTaunt, UseThreatSystem, UseBlocking, Move, Prowl, Rotate, Roaming, ReturnHome, Combat,
    CallForHelp, Run, IdleTurn, MoveToMarker, Awareness, Investigate.
- **Tuning (template `Enemy01BehaviorState`, 2,520 B; reflection offsets) [data].**

  | Setup | Offset | Holds |
  |---|---|---|
  | `combatSetup` | `+0x0` | prefered distances, max target distances, `cooldownGroups[8] {id, cooldown}`, walk/run distances, attack durations, counter-attack |
  | `homeZoneSetup` | `+0x188` | radius |
  | `aggroSetup` | `+0x18c` | viewRange 18, nightViewRangeFactor, viewConeHalfAngle 88, aggroFromAttack 200, aggroInRange, aggroLossOutOfSight, alarmedAggroThreshold 500, aggroRange 10, pools, preferCloserTargets, … |
  | other setups | | combatCommitment, targetSelection (232 B), callForHelp, roaming (radii 10-18 m), flee (12-20 m, 10 s), blocking, dodging, parry, guard (`+0x598`), patrol, taunt, sleep (day/night chance), turn, circling, awareness, investigate, notifier, stunned, recoverHealth |
  | scalars | | `enemyClass` `+0x998`, `threatFactor` `+0x9a0`, `pushBackScale` `+0x9b4`, `disabledHitReactions` `+0x9b8` |
- Per entity: `DynamicEnemy01BehaviorState` (1,256 B): `state +0`, `homeZonePosition +0x10`, `movementTarget +0x20`,
  `combatData +0x40`, `awarenessData +0x238`, `guardEntityId +0x454`, `enabled +0x498`, feature overrides
  `+0x4bc/+0x4c0`, …; `DynamicAggro` (2,848 B, 6 target slots); `SelectedTargets` (2,184 B).

### 2.3 Why spawned enemies stand still on the dedicated server [rt]
```
10 s without probe entities: enemy01 update calls 0, enemy01 per-entity 0, behavior update 0, ... npc worker 1500
10 s with 3 probe Vukahs: enemy01 update calls 250, enemy01 per-entity 750, behavior update 750 ... SetState 3, enemy_scaling 250
  conditions: 3:3 8:3 | SetState dl: 4:3
A after 10 s: state 4 enabled 1 ... NetworkEnemy state 4 ... actor bits 0x100000000
```
- The AI program runs every step for spawned enemies even with no player in the world.
- The copied world itself had **0 enemies** (`world has 0 NetworkEnemy entities, 8 NpcCommon entities`): natural
  enemies are only spawned near players.
- A spawned enemy enters `Spawning` (4) and stays there, because bit 50 (IsReadyForGameplay) of `Actor+0xBF8` is never set.
- With bit 50 forced every step (probe 2), the forced Vukah left Spawning by itself:
  ```
  t=2s A(forced) 2574: ... state 15 ... actor 0x4000100000000 ...      t=2s B 2575: ... state 4 ... actor 0x100000000
  A behavior updates 735, HandleCondition 874: 3:4 8:689 15:181; SetState (all enemies) 10: 2:4 4:2 15:4
  ```
  It alternated Roaming(15) ↔ Idle(2) on its own (IsReadyForRoaming 181×), but `movementTarget valid 0` and it did not
  move in that dormant-AI lab. Corrected 2026-11 (dev.28 RE): this is **not** a universal absence of terrain/path
  data without players. Explicit loading and a mod-owned query later returned paths with a nonplayer owner and no
  Player entity or client; see §13. The original readiness/dormancy observation remains valid. [lab]
- Corrected again (dev.28, 19d-creature-control): a Kiln.Blocks brain's body stood still for a reason of its own, not for
  a missing path grid. The game's steering program (`steering_locomotion`) copies the `SteeringAgent` velocity into
  `ActorInput.desiredWorldMoveInput` after every other writer, so a brain's input write was overwritten each step (riding
  runs A1-A4: 0.00 m). With the `SteeringAgent` removed by kiln.creature_control the same write walks the body (A5:
  11.24 m in 40 steps; creature-control-test: 12.53 m in 40 steps). In a player-free lab a forced-ready body also needs
  the two terrain checks of `actor_is_ready_for_gameplay` to answer "loaded" (the lab detour noclip-test and
  creature-control-test use): with only bit 50 forced it never grounds and does not move at all. [lab]
- Villagers are paused the same way: `state 1 ... closestPlayerDistance 1.8446743E+19` (the worker pauses at ≥ 150 m,
  EMF).
- Consequences:
  - ordinary AI movement/combat and presentation still need a joined-player acceptance check; this does not
    prevent player-free, explicitly loaded geometry/path queries (§13);
  - Kiln can still test decision logic, stats, loot rolls and spawns player-free;
  - forcing readiness is a lab tool only, never for production.

### 2.4 The arsenal: data-driven attack and behaviour selection [data] [rt]
- **Resource [data].** `keen::enemy::EnemyArsenalRegistryResource` `cd861d95-a79c-4c11-8b48-8fae34a4156c` (216,904 B;
  `DevEnemyArsenalRegistryResource`, same GUID, 220,360 B):
  - `arsenals: BlobArray<EnemyArsenalResource {guid, attacks: BlobArray<AttackDesscriptionResource 156 B>, behaviors: BlobArray<BehaviorDesscriptionResource 88 B>}>`;
  - 201 arsenals, 619 attacks, 399 behaviours, 385 distinct attack sequences.
- **Runtime [rt].** `g38_enemy::EnemyArsenalRegistry` (singleton, FNV `0x23fe551f`) `+0x78` → the resource data in
  read-only memory:
  ```
  +0x78 -> 0x717AB6E0 (protect 0x2, region 159.6 MB) first u32 8 next u32 201 | u32s 8 c9 bc353fa3 43c4a6ad ...
  ```
  That is `BlobArray {offset 8, count 201}`, then arsenal 0 `bc353fa3-a6ad-43c4-…`, exactly the offline decode. Editing
  attack numbers in place needs the same VirtualProtect write path as templates and items.
- **Attack** = `AttackDesscriptionResource`:
  - `guid`, `description` (`AttackDesscription` 96 B): `actionSequence` (an `actor::ActorSequenceResource`),
    `attackStyle`, `selectionChance`, `flags`, `threat`, `minRange`/`maxRange`/`maxVerticalRange`, `cooldownGroupID`,
    `speed`, `acceleration`, `executionAttackSequence`, `combatTargetChangeMode`, …;
  - `selectionConstrain` / `executionConstrain` / `abortConstraints` (BlobArray<BlobVariant<AbilityConstrain>>);
  - `commands`; `data` (TeleportAttackData 19 / DashAttackData 17 / JumpAttackData 14).

  Example from arsenal 0: attack `6f6144ed…` → sequence `a837f190…`, threat 9, constraints ClearPath + Distance 0-8 m.
  Cooldowns come from the template's `combatSetup.cooldownGroups` (Vukah group `b666434a…`: 4 s).
- **Behaviour rule** = `BehaviorDesscriptionResource`:
  - `mode` (OnUpdate 281, OnEnterState 53, OnEndAttack 29, OnEnter 19, OnExitState 9, OnExit 8);
  - `settings {checkIntervalMin/Max, cooldownMin/Max, chance}`;
  - `executionConstrain`, `abortConstraints`, `actions: BlobArray<BlobVariant<Action>>`.
  - Example: in Combat within 2 m, 60 % chance, within 90° of the target and hit in the last 1 s →
    `SetCombatStateAction Block 1-1.5 s`.
- **Constraints used:**
  - Distance 489, IsInPhase 293, AngleToTarget 252, ClearPath 163, State 153, ActorStates 140, IsVariableSet 92,
    CombatState 80, StateDuration 57, IsPlayerTarget 45, IsAttackSelected 43, IsGroupMember 39, TargetActorStates 33,
    EnemyHealthPercentage 27, IsGuardingPlayer 26, RandomChance 17, …;
  - SpawnedEntitiesAlive 10, Cooldown 8, HasBeenHitInCurrentPhase 7, FindBestFriend 7, IsLastPhase 3, NeedsToFlee 3.
- **Actions used:**
  - SetPhase 124, SendToggleEvent 85, DisableFeature 67, SetCombatState 54, EnableFeature 42, SetMovementSpeed 38,
    StartFlying 31, PlayActionSequence 30, ClearVariable 21, SetWalkAnimation 21, SelectAttack 21, GuardGroupLeader 20,
    SetIdleAnimation 19, SelectFriend 15, TriggerStateCondition 14, MoveToTarget 14;
  - SetImmune 6, RecoverHealth 1, RunAway, SetFleeRadius, ….
- So "act" for a creature splits into three parts:
  - the global FSM (code + table);
  - per-template tuning (`Enemy01BehaviorState`);
  - per-arsenal rules and attacks (resource data).

  The last two are plain data.

### 2.5 Perception, aggro, targets (EMF ai.md §5, current addresses above) [emf] [dis]
- `enemy_combat_targets` gathers candidates and processes HitEvent / EnemyAttackStarted / EnemyIsHelping.
- It decays `AggroTarget.aggro` and updates the 6 `DynamicAggro` slots (Unknown/Aborted/Noticed/Alarmed).
- The winner goes to `SelectedTargets.targets[0]`; target switches are rate-limited (2-2.5 s).
- Ranges and gains come from `aggroSetup`; targeting rules from `targetSelectionSetup` and the singleton resource
  `keen::ecs::TargetSelectionSettings` (1 resource).
- Faction friend/enemy rules are hard-coded leaf functions (EMF: `isEnemyFaction`, "player side" = Player /
  AutomatedPlayer / PlayerAlly).
- Engine-supported commands (proven in game by EMF's companion mod, events from a mod program):
  - `AddThreatTargetEvent {attacker, target, threat, pool}` = "attack that";
  - `StartGuardingEvent` / `StopGuardingEvent` = follow / stay;
  - `RestoreEnemyHealthEvent`, `SetEnemyVariableEvent` (not tested);
  - `RegisterControlledCombatTargetEvent` = a short controller hold, not a combat target (2.7; not yet seen live).
  - Villagers: `NpcCommandEvent {type Reset|GoToPosition, npcId, targetTransform}`.

### 2.6 Villagers, animals, companions
- **Villagers** (`npc_active_behavior`): the enter/update/exit FSM EMF documented (17 states, decision weights,
  target search). Template `ActiveNpcState` (456 B): `decisionSetup` weights, idle/roam/sleep/search setups, sequences.
- **Companions** = enemy-AI actors guarding the player:
  - `guardSetup.canGuardPlayer` is set on 79 templates **[data]**;
  - 43 enemy-AI templates have faction Player/PlayerAlly (necromancy skeletons, wisps, totems, `Enemy_Companion_*`)
    **[data]**;
  - EMF made a spawned Vukah a working companion by writing `Faction = 11` and sending `StartGuardingEvent` **[emf]**.
    The Faction write works here too: `faction 3 -> 11` read back, also set at spawn time **[rt]**.
- **Animals** (`animal_behavior`, `wildlife`) use other components (`Animal`, `Wildlife`, `NpcCommon`), not enemy01.

### 2.7 Controlled targets: `ControlCombatTarget` (13 builds, 2026-12-21) [dis] [data]
Static only (disassembly of the 13 builds with a verified sigdb record, 7 client and 6 server, the sigdb program
catalogs, the client 27410447's templates); not yet seen live. Addresses below are server 27410843.
- **Reader.** `control_combat_target` (#225; CHUNKED, interval 1; read `Actor`, write `ControlCombatTarget`, other_read
  `CurrentTransform`, other_write `DynamicEnemy01BehaviorState`, events in `RegisterControlledCombatTargetEvent`; the
  same descriptor on every catalog, the update identical instruction for instruction on all 13 builds). For each entity
  with `Actor` + `ControlCombatTarget` (update `0xa5920`):
  1. every event of the step whose `attackerId` (+8) is this entity sets `targetId` (+0) = the event's `targetId` (+0xC)
     and `attackSequenceId` (+8, a 24-byte `SequenceRuntimeId`) = the entity's running action (`ActorRunningSequence`
     `0x3a330`: `Actor.sequenceRuntimeId` +0xc08 when bit 0 of `Actor+0x1b1` is set, else all zeros), with MarkWritten.
     The last matching event of the step wins;
  2. while `targetId != 0`: when the running action still equals the stored one, the target's
     `DynamicEnemy01BehaviorState.controlledByAttacks` (+0x434) is raised (nothing when the target has none or does not
     exist); else `targetId` and `attackSequenceId` are cleared (MarkWritten).
- **The target's side.** `enemy01_pre_update` (#224) zeroes `controlledByAttacks`, `control_combat_target` (#225) raises
  it, `enemy01` (#226) enters `ControlledByAttack` (14) while it is above 0 and leaves on the step it reads 0. So the
  target is held exactly while the controller keeps running the action it ran when the event landed; an idle controller
  (zero id) holds until it starts any action. What state 14 does to the target's animation or movement was not traced.
- **Not cleared by** the target's death (the corpse still exists) or despawn (the id stays until the controller's
  action changes), the AI picking another target (its next attack is a new action, which clears it), guard orders,
  `AiEnabled`, faction or companion status (no other program names the component).
- **Sender.** The only sender on every catalog is `player_control_action_sequence` (a kind byte in the action data
  chooses `VisceralAttackExecutedEvent` = 1 or `RegisterControlledCombatTargetEvent` = 2): the player is the
  controller of the entity its action works on. [hyp] a grab or finisher-style attack; which sequences carry kind 2 was
  not decoded.
- **Carriers [data].** 547 of 12,454 templates: 539 of the 552 enemy-AI templates (companions and ally totems
  included), the three player templates and five critter-egg spawners; 541 are `DoNotSave`. Animals, wildlife,
  villagers and 13 enemy-AI templates have none; the event does nothing there.
- **Layout.** `ControlCombatTarget` (hash `0x28766a21`) is 32 bytes on every types record: `targetId` (EntityId) +0,
  `attackSequenceId` +8. `targetId == 0` is none, so an event with target 0 releases.
- **Host only.** The program has no client flag; no client-world program names the type, so it has no replication bit
  and joined clients never get the field (docs/re/network.md, "Where usage comes from").
- **Kiln.** `KILN_CREATURE_CMD_CONTROL` emits the event with the creature as `attackerId`. `control_target` (since 1.0,
  `program.cpp`) reads `targetId` by reflection (component by name, `resolve_path("targetId")`, as `Inspect` reads
  `SelectedTargets`) on an entity with `Actor` and the component (what the program iterates), answers a command Kiln
  queued or sent while the field names another target (the record goes at the second command run after its send, or when
  its event could not be sent), and filters a target that no longer exists to 0. The game cannot let go inside that
  window: events of step N are delivered before step N+1's programs (gameplay.md 1), and the pass that takes the target
  stores the running action it then compares, so the field holds the target after step N+1 and can clear at N+2 at the
  earliest, when the record is gone **[inferred]**. Only a command the game does not take (on a player, its own attack's
  event of the same step coming last) reads pending one step longer.
  Live checks still open: the hold and `ControlledByAttack` on an idle and a fighting controller, the clear on the
  controller's next action, a despawned target, a creature without the component, and the type's replicated and
  saved bits (`World.WriteInfo("ControlCombatTarget")`).

## 3. Abilities and mechanics

### 3.1 Shared machinery (owned by abilities-research)
- The chain: arsenal attack → `ActorSequenceResource` (sub-sequences of timed events: `SetAnimationEvent`,
  `Enable/DisableAbilityEvent`, `VfxNotifierEvent`, `SfxNotifierEvent`, `TriggerNoiseEvent`, `CameraShakeEvent`,
  `actor::SpawnImpact`, `SpawnEntityEvent`) **[data]**.
- `actor_spawn_entity` (#259) runs SpawnImpact on the server. It spawns an impact entity with `ecs::Impact {program}`, a
  collider and `SequenceEventImpactConfig` **[abil]**. `impact_initialize` (`0x197250`) binds the event's `impactValues`
  by configId, the same path for players and enemies **[abil]** (docs/re/abilities.md §1). A changed value applies to the
next attack instance. In its lab, impact programs of spawned projectile templates resolve and run with no player, but
their collision streams see no events and deal no damage: the same no-player limit as AI movement (§2.3).

### 3.2 Example: the Vukah swing [data]
- Sequence `a837f190-…` has 3 SpawnImpacts.
- First one at 0.97 s, 0.1 s long, HandL, box collider, `copyCombatAttributes`/`copyFaction`, impact program
  `0c3a7176-9336-47a3-ae98-d9433ac5ffbb`.
- `damageDistribution {cut 0.2, blunt 0.2, fog 0.1}`.
- `impactValues.simple`: `FloatImpactConfig` configId `0xa1946b32` = **17.5**, `HitReactionTypeConfig Light`,
  `PushBackForceConfig Big`, `BoolImpactConfig true`, `MaterialIdImpactConfig`, `AttackCategoryMaskConfig [Melee]`.

### 3.3 Other mechanics
- **Projectiles [data]:** `EnemyAiming {hitChance 0.4, minDistanceToMissTarget 36}` (268 templates);
  `enemy_launch_projectiles`; projectile templates (`EnemyProjectile`, `BaseEnemyProjectile`, `Projectile_Enemy_*`).
- **Bosses and phases [data]:**
  - `EnemyPhases {phases: ObjectReference<EnemyPhase>[12]}` (114 templates), `DynamicEnemyPhases {lastPhase,
    currentPhase, currentPhaseStartTime}`;
  - behaviours `SetPhaseAction` / `IsInPhaseConstrain` / `EnemyHealthPercentageConstrain` / `IsLastPhaseConstraint`
    (phase changes at health %);
  - `LinkToggleStateToEnemyPhase` children (phase VFX, arena parts);
  - `Boss` (54), `BossHealthBar {displayName LocaTag, maxPlayerDistance}` (28), `BossMusicTag` (51).
  - Vorgoth is two templates (`Enemy_Boss_Vorgoth_Phase1_Humanoid` → `_Phase2_Monstrosity`) plus organ "respawner"
    TriggerSpawners per wave (§5).
- **Shields, immunity, enrage:**
  - `SetImmuneAction` (6) and `CombatFlags.immune` (per entity; kiln.combat notes applyHitToEntity does not read
    `immune`, so the impact side must);
  - `SetMovementSpeedAction`, `EnableFeatureAction`;
  - `RecoverHealthAction` + `RecoverHealthSetup`;
  - "enrage" is a phase whose actions change speed and attacks.
- **Summons and adds:**
  - `SendToggleEventAction` (85) toggles child spawners (`TriggerBoxMultiSpawner` "SpawnInBox" templates of the lizard
    bosses, 14);
  - `SpawnedEntitiesAliveConstraint` (10); `limited_entity_spawn` (MaxSkeletonSpellCount, MaxTotemCount);
  - SpawnEntity events in sequences; `IncreaseParentEnemySpawnCount`.
- **Weak spots [data]:**
  - 66 `Enemy_Weakspot_*` templates spawned as `SubEntities` children;
  - each has its own collider, `CombatFlags {propagateHits true, handleHits false}`, `CopyParentDamageSusceptibility`
    and its own `DamageSusceptibility` (the Vukah head: SkillShot ×2.0).
  - Hits travel to the parent through the ImpactHierarchy (docs/re/combat.md: the conclusion rewrites the target per
    hierarchy parent).
- **Debuffs on players:** buffs applied by impact programs (`applyBuff` native, BuffType; abilities-research).

## 4. Appearance

| Part | Where | Side | Change takes |
|---|---|---|---|
| Mesh | template `ModelResource.model` → `keen::RenderModel` (10,470 resources) | client only (absent on the server **[rt]**) | client-side template edit, or another template |
| Skeleton | `RenderModel.hierarchy` → `ModelHierarchyResource` (257) | client | must match the animation graph |
| Animations | `AnimationGraphResourceComponent2.animationGraph` → `AnimationGraphResource2_0` (279; same `hierarchy`, `slotBoneIndexMapping[36]`), sequences reference graph states | template, both sides (no flags in EMF) | graph + sequences move with the skeleton |
| Materials / colours | `RenderModel.materials[]` → `RenderMaterialResource` (3,458; PBR parameters with up to 3 albedo tint layers: `PbrMaterialLayer.albedoTint`) | client | asset-layer resource override of the material (or a texture retexture) |
| Humanoid colours | `CharacterSetup {gender, presetId, hair, beard, hair/beard/skin/eyebrow/eye ColorPresetId}` (villagers; dynamic, saved, both sides) and `RenderEquipment.colors[24] ItemRenderColors` (client) | both / client | data only (preset ids) |
| Scale | `ScaleComponent.uniformScale` (dynamic, both sides; 68 enemy templates carry it, 20 with a value ≠ 1, e.g. `Enemy_Wildbeast_Bat_Frost_Hover` 1.5, `Enemy_Plant_Spitter_Fog_Stare` 0.4) and `CurrentTransform.scale` | both | per entity at spawn **[rt]**: `2559: ... scale <2, 2, 2> ... ScaleComponent 2` |
| Gear / attachments | `SubEntities[]` children (templates attached to slots: `slot HandL`, `attach`, `copyFaction`, `despawnOnDeath`), `SlotAttachment`; NPC gear from `Inventory` + `RenderEquipment`/`EquipmentCheck` | server spawns the children; their models are client data | per-template child list |
| VFX / sound | `VfxComponentResource` (client only), sequence `VfxNotifierEvent`/`SfxNotifierEvent`, `HitReactionBehavior` sequences | client | client data |
| Highlight | `HighlightColor {colorIndex}` (client only, palette) | client | client |

- **There is no tint component on monsters [data].** The only `tint` fields are in materials, item tinting,
  `EntitySpawnData.tintColor` (spawn-definition data, probably props) and `RenderInstanceData.tintColor` (renderer).
- **"Swap to another existing look" is a template swap in practice [data].** Model, skeleton, animation graph,
  colliders, sub-entities, hit-reaction sequences and the arsenal's attack sequences all assume the same skeleton. The
  Vukah graph `6d44ec65` serves exactly the 7 templates that use its model. Giving a Vukah a wolf's look means using the
  wolf's model **and** graph **and** attack sequences, i.e. the wolf template with the Vukah's numbers. A different look
  on the same skeleton (a variant mesh or material) is the cheap case.
- **`ModelDynamic` (client-only per-entity model override; used by pickups) [rt].** Passing it as a spawn component
  created the entity, but the server world has no such component on it:
  ```
  SpawnWrapper G (ModelDynamic newModel = Fogger model): id 2560
    2560: exists True ... ModelDynamic none
  ```
  Whether the server forwards client-only spawn components to clients is **[hyp]**. The string `Spawn Component %s is
  neither in server nor client components` hints that spawn components may be either. Client checklist.

## 5. Spawning, despawning, persistence
- **Natural spawns [data] [dis]:** scene chunks (`SceneEntityChunkResource`, 1,609: template refs + spawn data) place
  spawner entities. `random_spawner` (#654, `0x103bb0`, "with PlayerInRange") spawns through `QueueSpawn`
  (docs/re/gameplay.md §6; Kiln's `NaturalSpawnEvent` is cancelable there).
- `RandomSpawner` (168 B, template, server only) [data]:
  - `spawnEntries[] {entityTemplates[], spawnGroupId, spawnConditions IsDay|IsNight, weight}`, `spawnGroups[]`;
  - min/max range, timeouts, amount, delay, `maxTotalSpawnCount`, `maxEntitiesAlive`;
  - `spawnMode` (Random 385 / Grouped 221), `spawnTarget`, `spawnAsUnitGroup`, `despawnEntities`;
  - `conditionalDespawnMinRange`, `defaultDespawnMinRange` (wolf spawner: 50 / 180 m);
  - `useUp/DownScaling`, `minSpawnerAmount` (the world setting "Few/Many/Extreme" through
    `BalancingTable.randomSpawnerBalancing`), `useShuffleBag`;
  - `enemySignalSettings` (features on signal);
  - most referenced: `Enemy_Fog_Bug_Critter_hook` (26 spawners), `Enemy_Fogger_Soldier01` (11).
- **Other spawners:** `TriggerSpawner {entityTemplate, logicSetup, spawnTimeout, allowSpawningInsidePlayerBase}`,
  `TriggerBoxMultiSpawner`, `RayCastSpawner`, `WhiteboxRandomSpawner`, `FakePlayerSpawner` (AutomatedPlayer).
- **Level at spawn:** `OverrideLevel {newLevel}` (server only; kiln.spawn's `Level` option) and `EnemySettings`
  (spawner-side: idle animation, feature masks, marker tag, spawn sequence, leash length).
- **Spawn components override template defaults and may add components [rt].** Faction 11 at spawn: `2558: ... faction
  11`; Level 12 at spawn: health 511. kiln.spawn already adds DoNotSave the same way (docs/re/spawn.md).
- **Despawn:** `ConditionalDespawn`, spawner `despawnEntities`, `despawn_link`, LifeTime. EMF/world.md: enemies teleported
  far from players are despawned. Probe Vukahs 60 m from the base lived for minutes with no player (not culled).
- **Persistence:** 839 of 1,007 creature-like templates carry DoNotSave (docs/re/spawn.md). Villagers have `ForceSave`
  and are unique per template (`unique_npc_init`/`unique_npc_spawns`, EMF).

## 6. Loot
- Per creature (both per entity, server only):
  - `RandomLoot {disableRandomLoot, defaultLabels → DefaultLootLabelCollection, forwardSpecialItemLabels}`;
  - `RandomLootSlotCount {slotsMin, slotsMax}` (Vukah 1..4).
- `DefaultLootLabelCollectionResource` (99 `DefaultLootSettingsResource` entries: level/rarity modifiers, shufflebag
  weights, loot tags with weights; id = LootContainerId) **[data]**. The roll uses `LootableItemsResource` (kiln.content
  `loot`) and the world's loot factor.
- Fixed drops: `LootContainer_Enemy_*` templates with `DefaultInventoryResource` tables (kiln.content `drops`).
- kiln.combat's `EntityDropsEvent` sees the container (docs/re/combat.md).
- Not exercised in the lab: a killed creature gets no death sequence and no loot without a player.
  ```
  kill A: hit 2542: 417 -> 0 (killing blow) after 0 step(s)
  A dead: state 4 ... actor bits 0x100000080 ... health 0/417 dead
  ```

## 7. Friendly NPCs, vendors, dialogue
Server Steam 26430253 (`f0d824be…`, RVAs) and client 26430625
(`5d9ef2f1…`, [RVAs]), svn 1287369; data from the client's KFC (1287369). Quests, the journal and the knowledge system
behind every unlock are in `docs/re/quests.md` (cited as **Q§n**).

### 7.1 Roster and identity **[refl] [data] [dis]**
- `NpcCollection` (one resource `377f61dc-…`): 35 `NpcResource` (136 B): `id: NpcId` +0, `name` +4 (LocaTagId),
  `isCraftingAssistant` +8, `npcRoamingRange` +0xc, `unlockRequirement: KnowledgeQueryData` +0x10, `workshopId` +0x1c,
  `workshopLabel` +0x20, `itemId` +0x24 / `itemRef` +0x28 (the **summon tool**, §7.6), `characterPresetReference` +0x38,
  `characterPresetId` +0x48, `uiRendering` +0x4c (model, animation, graph for the NPC directory portrait), `debugName`
  +0x80. 18 crafters/assistants/traders (`NPC_Workshop_*`), 10 villagers (`Townsfolk_*`), 6 `test_*`, 1 deprecated.
- **`NpcId` = FNV-1a-32 of the NPC's template GUID**: Alchemist `7456862b-…` → `0xf1d74b27`, Blacksmith → `0x47a2094a`,
  Robert Gibson → `0xabed4b43` (= their `NpcResource.id` and `ActiveNpcState.npcId`) **[data]**; `unique_npc_init`
  and `unique_npc_spawns` compute exactly this hash of the entity's template GUID **[dis]**.
- `NpcRegistry` (server singleton, from the collection) answers id → resource and the unlock state;
  `npc_unlock_state_server` (#285, `0x1fa330`, once per step) recomputes the unlock states from knowledge
  (`0xa2ef90`) and writes them into the registry when they change (`0x96c6a0`); the client has the same program (#286)
  **[dis]**. Unlocking an NPC = setting its `unlockRequirement` knowledge (the Alchemist's `6da00be7` comes from a
  `SceneKnowledgeTrigger` at his rescue spot, chunk 330) **[data]**. The journal's NPC directory is the client's
  `fill_ui_npc_directory` (#690 [`0x45d160`]: CharacterPresetRegistry, G38Knowledge, NpcRegistry, ItemRegistry). What it shows, drawn by the
  Survivors UI (from [`0xc46200`]): the row's title is the **summon tool's item name** (row [`0xc046c0`], `ItemInfo.name` +0x48 of `itemId`), the page's title
  the resource's `name` ([`0xc46efe`]), the page's text the **tool's item description** (`ItemInfo.description` +0x68, [`0xc46f1f`]). None of it depends on holding the tool. So
  the game's 35 tools carry their NPC's name and a line about them: `NPC_Townsfolk_Male_Villager_08_fisher_Trader` is "Captain Melville Fontane", "Captain Melville Fontane is a fisher and entrepreneur who offers fishing gear.", lore "Villager" **[dis] [data]**.
- Templates (58 with `ActiveNpcState`, 71 with `NpcDialog`): `ActiveNpcState` (456 B: `npcId`, `npcType`, sit/sleep/
  inspect sequences, decision weights), `ActiveNpcStateSaved` (saved: spawn position, roaming range override,
  happiness), `NpcState` (greeting sequences, turn setup, idle, `hapinessMask`, `minDistanceToPlayer`), `NpcCommon`
  (runtime: `bedId` +0x48, targets), `NpcActionSequences`, `CharacterSetup` + `NewCharacterSetup`, `Crafting {workshop,
  workshopId}`, `CraftingInteraction` (32 B: `workshop` +0x0c, `workshopId` +0x1c; copied by server `crafting_data` to
  `ClientCraftingInteraction.workshopId` +0x0c and read by `npc_recipe_comfort_requirements`), `Inventory` + `RenderEquipment`,
  `LocaTagComponent`, `MapMarker` (18), `Shelter`/`Comfort`, `InteractionOfferRuntime` (`defaultVerbId`), `Faction Player`, `ForceSave`.
- `NpcResource.workshopLabel` (+0x20, `LocaTagId`) is read by three client UI paths (verified on client `27410447`):
  crafting target label (`0xd62ca5`, via `FindNpcByNpcId`, falling back to `WorkshopResource.name` +0x18 for non-NPC stations),
  Summoning Staff tooltip (`0xc12749`, via `FindNpcByItemId`), and Survivors list subtitle (`0xc5659e`, appending Assistant when
  `isCraftingAssistant` +0x08 is set). **[dis client 27410447]**

### 7.2 Dialogue data **[refl] [data]**
`ecs::NpcDialog` (template-only, 120 B): `isFlame` +0 (the Flame altar's dialogue), `dialog:
ObjectReference<NpcDialogDefinition>` +4 (editor side), **`dialogResource: NpcDialogResource` +0x14 (inline; what the
game reads)**, `interactionVerbLoca` +0x68.
- `NpcDialogResource` (84 B): `headline` +0 (the NPC's name), `crafting` +4, `itemUpgrade` +8, `itemRecycling` +0xc,
  `sendBackToFlame` +0x10 (menu entries, LocaTagIds), `defaultSequence` +0x14, `missingRequirementSequence` +0x24,
  `initLines` +0x34 (68-byte lines), `transitionLines` +0x3c (64 B), `farewellLines` +0x44 (64 B), `dialogOptions`
  +0x4c (68 B).
- A line (`NpcDialogOptionResourceBase`, 64 B): `optionId: DialogOptionId` +0 (a HashKey32), `overrideSequence` +4,
  `sequence` +8 (the NPC's animation for it), `knowledgeUnlockOperations: BlobArray<KnowledgeUnlockOperation>` +0x18,
  `knowledgeRequirement: KnowledgeQueryData` +0x20, `bodyTexts: BlobArray<LocaTagId>` +0x2c (pages / variants),
  `voiceovers` +0x34, `uiHintType` +0x3c (None, Hint, Attention, MainQuest: the marker over the NPC's head),
  `dialogStartAction`/`dialogEndAction` +0x3d/+0x3e (None, PlayOutro); options add `optionText` +0x40, init lines
  `isWakeup` +0x40.
- Example, the Alchemist (`NPC_Workshop_Alchemist01`): 58 init lines (greetings, most with a requirement: "My friend,
  if I had a sheltered bed…"), 1 transition line (3 bodies), 15 farewells, 33 options (MainQuest/Attention/Hint
  markers); 29 options unlock knowledge (all Bool = 1), 32 have an Extern (named query) requirement such as
  `NPC_ALCHEMIST_Hint02_AlchemistStaffSpells_conversation_topic`. The option "Shelter" sets `88b160c1`, the visibility
  knowledge of the quest "Alchemist Needs Shelter" (Q§1.1): **quests start from dialogue options**.
- **Line ids are knowledge**: every init line and option id of the Alchemist is a world+player knowledge object
  (91 of 91; farewell/transition lines are not): the converter's "dialog knowledge" ("has this line been heard"),
  queried by `DialogKnowledgeQueryAction` and by the client to place the "new" markers **[data]**.

### 7.3 Dialogue at run time **[dis]**
1. **Client builds the menu.** `ui_dialog` (#684 [`0x460b40`]; template NpcDialog, DynamicNpcDialog, G38Knowledge;
   events-out SelectDialogOptionEvent) keeps a per-NPC record (0x14b80 B) for NPCs in range and evaluates every line's
   `knowledgeRequirement` and its "heard" knowledge with the client's evaluator [`0xf0a960`] against the client's
   replicated knowledge. The menu itself is immediate-mode UI: "doVerticalTopicListDialogMenu" / "[GameUi] NPC Dialog
   Menu opened" [`0xb8ffc0`], "doNpcUIWindow" / "[GameUi] NPC Layer" [`0xc48d70`], "doNpcInteractionWindow"
   [`0xc49958`]; HUD screen 26 NpcDialog (27 NpcCrafting) (game-ui.md §2). **Texts, options and their filtering are
   all client data.**
2. **The choice goes to the server as player input** (ClientPlayerInput is written by `player_ui` #662 [`0x2b8430`]):
   `PlayerInput+0x1a4 SelectDialogOptionAction {dialogOptionId: LocaTagId, targetNpc: EntityId, versionData}` and
   `+0x1b0 StopDialogOptionAction` (same layout).
3. **Server, `select_dialog_option_input`** (#291, `0x1fab80`): for each player whose action version differs from the
   consumed copy (`ServerConsumedPlayerInput+0x6c`, stop `+0x68`) emits `ServerSelectDialogOptionEvent` (`0x62409977`,
   24 B: `npcEntity` +8, `playerEntity` +0xc, `selectedOptionId` +0x10, `type` +0x14 Start 0 / Stop 1). Nothing is
   checked.
4. **Server, `npc_behavior`** (#294, `0x1f97e0`, events-in that event; handler `0x1f2c10`): stores the line in
   `DynamicNpcState` (`lastSelectedDialogId` +0, `lastInteractingEntityId` +4), turns to the player and plays a
   sequence: id **1** → `missingRequirementSequence`; a line with `overrideSequence` → its own; else `defaultSequence`.
   Remote players see the NPC animate through the replicated actor sequence (§8).
5. **Server, `unlock_knowledge_from_dialog_option_input`** (#292, `0x1fb380`; template-read NpcDialog of the target
   NPC, sys-write KnowledgeTriggerQueue; consumed copy `+0x70` "consumedSelectDialogOptionActionForKnowledge"): ids 0
   and 1 are skipped; `FindDialogLine` `0x1f0ef0(rng, &NpcDialogResource, &id)` looks the id up in `initLines`, then
   `transitionLines` (matching the line id **or any of its body text ids**), then `dialogOptions`, then `farewellLines`
   (id 0 = a random farewell); the line's `knowledgeUnlockOperations` plus `{id, Bool, 1}` ("heard") are pushed for that
   player (up to 9; full queue → "Failed to trigger knowledge from dialog line."). **The option's
   `knowledgeRequirement` is not evaluated and neither distance nor the NPC's state is checked.**
6. **Voiceover and body text** are client-side: `play_dialog_voiceover` (#698 [`0x460360`]) writes the local
   `NpcDialogClientSync {selectedOptionId, selectedOptionVoiceoverId}`; `stop_dialog_voiceover` (#699).
7. Special ids: 0 = farewell (random line on the server), 1 = "missing requirement" (the client sends it for an option
   whose requirement fails: the NPC plays its refusal) **[dis]** for the server half, **[hyp]** that the client sends
   them so. That the client sends the chosen **init line's id when the dialogue opens** (so the greeting plays for
   everyone) is **[hyp]** (strong: init lines are searched first and their ids are knowledge).

What the server trusts: any `{line id, NPC}` pair from any client runs that NPC's line knowledge, and
`TriggerKnowledgeAction` (`PlayerInput+0x18c`, `handle_knowledge_trigger_input` #452 `0x1bc140`) pushes any non-zero
knowledge operation the client sends for itself (Q§2.5). A modified client can therefore start, advance or unlock
anything a dialogue line or knowledge object can; a Kiln server can veto both inputs (detour or a program ahead of
them).

### 7.4 What a new dialogue needs
| Change | Server | Client |
|---|---|---|
| Other texts for existing lines | nothing | loca overrides (kiln.content's loca hooks answer any tag id) |
| A new option / init line on an existing NPC | the line in the server's `NpcDialogResource` (template data) so its knowledge runs; its id a knowledge object if "heard" should persist | the same line in the client's template data (the menu is built from it) + loca for `optionText`/`bodyTexts`; vanilla clients never show it |
| A new NPC with its own dialogue | template clone with its `NpcDialog` (§7.6) | the clone on every client (`clients: "kiln"`) |
| A Kiln-driven conversation (branching, C# conditions, rewards) | Kiln reacts to `ServerSelectDialogOptionEvent` / the input; effects through Kiln services | Kiln.Ui window (§7.5) |
Template data is shared read-only memory edited in place (§1.4, gamedata.md §1): a longer `dialogOptions` array means
a rebuilt `NpcDialog` blob pointed to by the template's component span, or a cloned template (gamedata.md §5) **[hyp]**
for the in-place repointing (not tried).

### 7.5 Hook points for a custom (Kiln.Ui) dialogue
- **Server, no hook needed:** a kiln.world program with `events_in = ServerSelectDialogOptionEvent` sees every
  start/stop with NPC, player and line id; `unlock_knowledge_from_dialog_option_input` can be bypassed for Kiln NPCs by
  giving them lines without knowledge operations. The interaction offer (`interaction_query_new` #403 `0xa77d0` reads
  other entities' NpcDialog template data and their InteractionKnowledgeLock / KnowledgeQuery components) is what
  makes an NPC talkable **[dis]** (program table; the function itself was not read).
- **Client:** Kiln's ui service already reports the HUD screen (26 NpcDialog) and runs on the UI thread; the target
  NPC of the open dialogue is in the dialogue UI state (not mapped: the per-NPC records of `ui_dialog` and the menu
  builder [`0xb8ffc0`] are the candidates) **[hyp]**. Simplest working design: a Kiln NPC whose template dialogue has
  one init line (its greeting) and no options; on HUD 26 for that NPC (or on the server's Start event mirrored to the
  client over kiln.net) Kiln opens its own window and closes the game's (toggleHudScreen to 1, game-ui.md §2).
- **Vanilla clients:** no custom window; fallbacks are chat lines (kiln.chat) and the NPC's vanilla lines.

### 7.6 Recruitable NPCs: rescue, summon, beds, uniqueness **[dis] [data]**
- **Rescue = knowledge**: the NPC's `unlockRequirement` (SimpleBool) is set by a scene trigger or a dialogue line; the
  NpcRegistry follows (§7.1). The lab's world has 7 NPCs unlocked (Q§9) **[rt]**.
- **Summon tool**: `NpcResource.itemId` is a `BuildTools` item with flag `IsNpc` (35 of 35 resolve: "NPC_Crafter_Alchemist01"
  `0xf72a4c04`, permission CanEditBase, held visual `Visuals_Tool_NPC_Summon`). Its item sequences: `Building_Npc_Place`
  (Primary; spawns the VFX `VFX_NPC_Place` and a null-template SpawnEntityEvent at the cursor) and `Building_Npc_Assign`
  (Primary, requires `HasNpcTarget`; contains an `actor::AssignNpc {npcId 0}` event) **[data]**. The NPC for a held
  tool is looked up in the NpcRegistry by item (`0x92ff80`, called from the server cursor and `player_assign_npc`)
  **[dis]**. The actor preparation reads the held item's spawn template for a null-template event. The builder
  creates it or queues Reset for a live survivor. See [Summoning Staff decisions](npc-roster.md#summoning-staff-decisions-on-the-server)
  for the paired build addresses and the separate bed path **[dis]**.
- **Beds**: `player_assign_npc` (#319, `0xc4170`) walks the actor's running sequence events, and for `AssignNpc`
  (`0xc8407ec1`) with a selected bed: clears the bed's previous NPC, sets `NpcCommon.bedId` (+0x48) = the bed and
  `NpcBed.associatedNpc` = the NpcId. `npc_bed_init` #293, `npc_bed` #295, `base_register_npc_bed_server` #308 keep the
  base's bed list (PlayerBasesSystemServer); `ClientNpcBed` mirrors it (`npc_active_target_to_client` #297).
- **Uniqueness**: `unique_npc_init` (#288, `0x1fade0`) and `unique_npc_spawns` (#289, `0x1fb0f0`; every entity with
  ActiveNpcStateSaved) keep **one entity per NpcId** in the PlayerBases registry (`0x209840` get, `0x20a560` set): a
  second entity of the same template is destroyed (`0x5fbe20`); an NPC that the NpcRegistry knows but reports locked is
  destroyed too, an NPC the registry does not know only gets the uniqueness check.
- **Happiness**: `NpcState.hapinessMask`, `npc::HappinessRequirement` (Sheltered, Bed, Food), `npc::PlacedNpcInfo
  {baseIndex, entityId, happiness}`, `npc_shelter` #64; runtime queries of type Npc (IsSpawned, CraftingPropPlaced,
  IsSheltered, SufficientComfortLevel) feed quests ("Build A Sheltered Bed For Balthazar") (Q§2.2).
- **A new recruitable NPC needs**, on the server and on every client (`clients: "kiln"`): a template clone of a
  villager/crafter with a new GUID (its NpcId follows; `ActiveNpcState.npcId` set to it **[hyp]**; see 7.8),
  an `NpcCollection` entry (name, unlock knowledge, workshop, summon item, preset, portrait), a summon tool item (clone
  of an NPC item, kiln.content), new knowledge objects for the unlock and the dialogue lines (Q§2.5: the static maps),
  loca, and for vendors a workshop + crafting menu entry (content.md §7, game-ui.md §5). The collection and the
  knowledge resource are read when the world starts: boot-time resource overrides (kiln.assets) or registry inserts
  **[hyp]** (neither tried).

### 7.8 What the build relies on (no client run)
Evidence as in `docs/re/quests.md` section 11; usage `docs/kiln/services/npcs.md`.

**A longer `dialogOptions` array: repoint inside a copy.** No clone needed and no write to game memory: every offset in a
`TemplateResource` is self-relative, so an override is the game's bytes plus the new arrays behind them, with the BlobArray fields of the
copied `NpcDialogResource` pointing there. Moved lines keep their inner arrays by rebasing `+0x18`, `+0x2c`, `+0x34`. The world's
template-info init gets the override from the resource service only when it is put before the world's first frame (here: at resource
init). **[dis]** `createEntity` (server build 27410843, `0x627920`) asks the service for the list of component types alone; the values
come from the table: the template slot gets the table's pointer (`0x6285f5`), the dynamic components are copied from it (`0x6286c1`).
So an override put later does not reach creatures in that world, not even at their spawn, while bytes changed in the block the table points to do.
- **[rt]** the engine's per-entity template slot reads it: `PASS entity 1159's template slot reads the overridden template: headline 3825829699 = 0xe4098743`
  (Balthazar, loaded from the save); kiln.gamedata reads the appended option too. Offline, his 33 options and 58 init lines stay intact and no other
  component moves.
- What the client does with lines, `ui_dialog` [`0x460b40`] **[dis]**:
  - The per-NPC record's lists hold 32 lines inline (`+0x28`, `+0x14d2`, `+0x297c`, `+0x3e38`) and have a grow callback, so more lines are allowed.
  - A line with more than 32 texts or 32 voice-overs **stops the game** (`0x20 < n`, then a fatal path). `voiceovers` runs parallel to `bodyTexts`.
  - A line with no text is skipped.
  - An option is listed when its requirement holds, and that query has no zero-id guard: id 0 gives error `0x12` and hides it. All of the game's options
    have a requirement. Kiln gives unconditional options `SimpleCount Equals 0` on a world counter nothing sets.
  - Init lines with no operations, no requirement and no `isWakeup` are the plain greetings. Other init lines compete by `uiHintType`; only the highest
    priority stays while unheard.
  - An evaluation error on any line, other than the unknown-id `0x1f` that the wrapper swallows, keeps the whole NPC's menu from being rebuilt in that pass.

**The summon path.** `Building_Npc_Place`'s null-template SpawnEntityEvent spawns the tool's `equipment.placedEntity`:
- **[data]** for all 28 roster tools, FNV-1a(`placedEntity`) = the NPC's id, and all have `placementConsume`. That the null template resolves through this field is
  **[hyp]**: the field is what prop items place (build.md), and the code path between them was not followed.
- **[dis]** actor spawn-event branch near `0x447c0..0x448b0`: FNV(template GUID) is looked up in the NpcRegistry (`0x93eeb0`) and the PlayerBases NPC map
  (corrected 2026-11, dev.28 RE [static]: the previously named `0x425b0` is interior code; chained unwind roots the
  function at `0x42390`, not a qualified raw-call API)
  (`0x209840`). **Both found: no spawn**; it emits `NpcCommandEvent` (`0x4b001be5`, 72 B) with type Reset, that id and the spawn transform: the existing NPC moves
  to the cursor. Otherwise it creates the entity (`0x5fb340`).

**NpcCommandEvent** (`npc_active_behavior`'s handler `0x1f3320`) **[dis]**:
- Each NPC finds events whose `npcId` (+0xc) equals its own value.
- **Reset (0)**: SetState Start, a flag and the orientation stored in a component not identified here (`+0x49`, `+0x4c`), `ActiveNpcStateSaved.spawnPosition` = the position (**[rt]** below), teleport through `0x1ed350`.
- **GoToPosition (1)**: SetState Roam (7), decision `+2` WantsToRoam, `NpcCommon.currentTargetPosition` (+0x64) = the position.
- **While the NPC's state is Start (1), every type but Reset is ignored**: the handler returns. **[rt]** consistent: with no player NPCs stay in Start, and a `GoTo` changed no state in the lab. The walk itself has not been seen.

**`ActiveNpcState.npcId` for a clone.** Set to FNV(clone GUID). `unique_npc_init` / `unique_npc_spawns` compute the id from the template GUID themselves, so uniqueness and
the unlock rule never read the field **[dis]**. The command handler compares with a per-entity value, and with the field patched a Reset reaches the clone **[rt]**: `PASS Teleport
(the game's Reset): moved to (3896.0, 834.0, 1492.0) (0.0 m from the target)`, `ActiveNpcStateSaved.spawnPosition (3896.0, 834.0, 1492.0)`. Whether that per-entity value is exactly this field, so
that an unpatched clone would answer its base's commands, was not tried.

**Rebuilt `NpcCollection`, not a registry insert.** The registry keeps a handle and builds its maps (id, and item at `+0xb0`, `0x92ff80`) at load, so a roster rebuilt before that needs nothing else
**[rt]**: `PASS the roster has the clone`, `PASS NpcRegistry follows: unlocked`. An insert would have to update those maps too.
- **Limit [dis]:** `0xa2ef90` keeps the unlock states in one u64 (`1 << (i & 0x3f)`, stride 0x88), so **64 roster NPCs at most**; the 65th would alias the first. The build refuses more.
- **The rules on a clone [rt]** (`unique_npc_spawns`, entity gone about 1.3 s after the spawn):
  ```
  PASS the game destroyed the locked roster NPC 2556 (uniqueness / unlock rule)
  PASS NpcRegistry follows: unlocked
  PASS the unlocked clone lives: 2558
  PASS one per world: the second clone 2570 was destroyed, 2558 stays
  PASS a clone that is not in the roster lives without any unlock: 2572
  PASS its uniqueness holds too
  PASS a second giver 2584 was destroyed by the game (one entity per NpcId)
  ```
  The same holds for game NPCs: a locked villager placed by a mod is destroyed, so placing one needs its unlock (a lab saw the same with Hugo Vanderhall). Saved
  clones return after a restart (`native: NPC quest-native-test:lab_clone is in the world: 1167`). Without the mod they are gone and the server starts normally (`Initialized 12,269 template infos`,
  no entity of the template).

**Not run in that earlier lab:** dialogue selection on a new line (needs a client), the NPC directory [`0x45d160`] with a new entry (a hash map at `G38UiPlayData+0x463e90` whose capacity was not read), the summon tool, beds, and the GoTo walker. Dev.28 later exercised native summon-tool input and tracked bed assignment (§14); their native UI and walking remain unchecked. A player is not a universal path-query prerequisite (§13).

### 7.7 Vanilla client vs Kiln client
- Vanilla clients work with: server-side knowledge grants for vanilla ids (their journal, NPC directory, dialogue
  filters and markers follow the replicated knowledge), NPCs spawned from vanilla templates, Kiln reacting to their
  dialogue choices, chat text.
- Kiln (+ the mod's data) on the client is needed for: new or changed lines and texts, new NPC templates, new journal
  entries, new marker names, a Kiln.Ui dialogue window.
- Server-authoritative: every knowledge change and its consequences (rewards, NPC unlocks, uniqueness, beds,
  sequences); the client is authoritative only for what it displays and which line it says it picked.

## 8. Networking: what a vanilla client gets
- **Server-authoritative and replicated through existing components:**
  - health (`NetworkHealth`, docs/re/combat.md), level (`NetworkLevel` followed the write: `NetworkLevel 10`), AI state
    (`NetworkEnemy` followed: `NetworkEnemy state 4`);
  - position/rotation/scale (transform), action sequences (`NetworkActor.sequenceRuntimeId`, replicated by id; the client
    plays its own copy of the sequence), faction (dynamic on both sides).

  Server-only data never leaves the server: `Enemy01BehaviorState`, arsenal, `EnemyScaling`, `RandomLoot`, `SubEntities`,
  `EnemyPhases`. So changing it needs nothing on the client, and its effects (moves, hits, drops) arrive as normal state.
  **[rt]** for the server side; vanilla client rendering: client checklist.
- **Template identity:** the client's `createEntity` has the same lock-by-GUID code (client string reference
  `0x987f1e` = server `0x623e8e`) **[dis]**. Reflection has `ecs::EntityTemplateMessage {templateGuid, templateData:
  BlobArray<u64>}` and `ecs::TemplateMessage {templates[] {guid, name, family, componentsMask}}` **[data]**. So clients
  most likely create replicated entities by template GUID from their own resources **[hyp]**. A template unknown to the
  client fails there ("Could not lock template resource"). New templates therefore need the definition on every client
  (Kiln + synced definitions), like new items.
- **Client-only template data** (model, VFX, visual equipment, highlight): a vanilla client always uses its own copy, so
  look changes need Kiln on the client. Data edits on the client: template memory is shared by the server and client
  worlds of one process (EMF, confirmed in game), so a hosted game needs one edit.
- **Scale:** dynamic on both sides; whether `ScaleComponent`/transform scale replicates to a vanilla client and is drawn
  is **[hyp]** (client checklist).

## 9. Lab runs

The probes:
1. Component map, template data vs kfc, template write, AI program counters, transition table, dynamic writes,
   spawn-component variants, kill.
2. Forced IsReadyForGameplay.
3. The g38_enemy singletons.
4. Per-entity template override.

All entities were spawned 60 m from the base and destroyed; template bytes were restored; the server ran on.

## 10. Open questions
- Replication path for entity creation and which components replicate by default (EntityTemplateMessage,
  TimelineReplicationTemplate). Does `ScaleComponent` reach clients? Can the server send a client-only component
  (ModelDynamic, HighlightColor) per entity?
- Arsenal lookup inside enemy01: by GUID through `EnemyArsenalRegistry` maps (`+0x10/+0x30/+0x48` look like hash maps),
  cached per entity or per update? This decides whether a per-entity `EnemyArsenalReference` slot override (like §1.4)
  switches attacks live.
- `BlobVariant` / `TemplateResource` component lookup without an entity (to patch a template before any entity exists),
  and whether the template data pointers point into the TemplateResource blob (same region as items: likely).
- How `register template info` (`0x6671d0`) and the template-info init (`0x667c10`) pick up a TemplateResource that
  kiln.assets serves as **new** at boot (would make clones nearly free), and TemplateInfo array growth after init.
- Health formula (attribute commands, `htkStart/End`, `BalancingTable`) for exact level → stat curves.
- Actor `+0xBF8` bits 23, 24 and 32 (set while spawning), and which checks `0x176670`/`0x1765d0` perform.
- Villager recruiting (`player_assign_npc`, NpcResource `itemId`) and vendor stock: confirmed on client `27410447` / server
  `27410843` that server `WorkshopRegistry::Find` (`0x942750`) has zero callers (server crafting only reads `Crafting`,
  `CraftingInteraction`, and `RecipeRegistry`), while client UI reads `WorkshopResource` (`isNpc` +0x00, `ignoreInJournalUi` +0x01,
  `name` +0x18, `item` +0x1c, `itemRef` +0x20) and `NpcResource.workshopLabel` (+0x20) alongside the crafting menu config
  (docs/re/content.md §7).
- Animation compatibility rules between sequences and graphs (state id hashes), for mixing attacks across creatures:
  abilities-research and models.

## 11. Findings while building kiln.creatures

Everything below is captured by `sigdb/symbols/server.d/creatures.json` (it resolves unchanged on the server 1285601,
the old server 1273043 and the client exe 26404966) and checked by `mods/tests/creatures-test` (76 PASS).

- **SetState has one caller [dis].** `0x12af10` is called only from HandleCondition (`0x12c70a`); HandleCondition
  itself has 44 callers (state handlers in `0x118000..0x137000`). So a mid hook on both entries sees every state change
  with its condition. The behaviour context (`rcx` of both) is the struct the per-entity function `0x12ce30` builds at
  `[rbp-0x41]`: `+0x00` the engine ProgramContext (CurrentEntityId works on it: the hook gets the entity id), `+0x08`
  the write records, `+0x28` the template slots, `+0x48` DynamicEnemy01BehaviorState*, `+0x50` the template
  Enemy01BehaviorState*, `+0x58` the arsenal record, `+0x60` the program time. **[rt]** `Spawning->Idle (IsFinished),
  Idle->Roaming (IsReadyForRoaming), Roaming->Idle (IsFinished)` for a Vukah held ready.
- **The arsenal is resolved by GUID in every update [dis] [rt].** The per-entity function calls
  `ArsenalFind(EnemyArsenalRegistry, &EnemyArsenalReference.arsenal)` (`0x992d50`, a GUID hash map at singleton
  `+0x10` bits / `+0x18` cap / `+0x30` keys / `+0x5c` count) right before the behaviour update and passes the result in
  the context. A private `EnemyArsenalReference` copy therefore swaps one creature's arsenal live: `enemy01 looks up
  A's new arsenal 50x in 2 s (and B's own 50x)`.
- **Template slot layout [dis] [cap].** `GetTemplateComponent` `0x64fae0`: type index from the map of all components
  (`registry+0x30`, `0x64dc40`), then `0x64fa00`: entity map `storage+0x148` (`0x650c50`, cap `+0x10`, values `+0x40`),
  record `+0x18` archetype (one bitset at `+0` for both parts of a component, column offsets `+0x584 + 2·type`, 0 without
  a template part: [world.md](world.md#template-values-020-dev3333-server-27410843-client-27410447)), `+0x20` chunk,
  `+0x30` index; slot = `chunk + column + index·8`. Chunk moves (teleport adds/removes the `Teleport` component) carry
  the slot value: the copy was read `125x` across them, while the DynamicEnemy01BehaviorState pointer changed twice.
- **Readiness bit [cap].** `actor_is_ready_for_gameplay` `0x7d1a0`: `mov rcx,[rbx+0xbf8]; shr rcx,0x32; and cl,1`
  (bit 50); the game calls MarkWritten on Actor before it toggles the bit, so the state replicates.
- **Command events and their readers [dis].** The descriptor's events lists (`+0x160` in, `+0x170` out) name:
  `AddThreatTargetEvent` → `enemy_threat_events` (#221, SYSTEM), `StartGuardingEvent` / `StopGuardingEvent` /
  `SetEnemyVariableEvent` → `enemy01` (#226; players send StartGuarding through `player_control_action_sequence`),
  `RestoreEnemyHealthEvent` → `enemy01_pre_update` (#224), `RegisterControlledCombatTargetEvent` →
  `control_combat_target` (#225), `NpcCommandEvent` → `npc_active_behavior` (#234; `npcId` is an `NpcId`, not an
  entity). Layouts (reflection): AddThreatTarget `{Time, attacker, target, f32 threat, HashKey32 pool}` 24 B,
  Start/StopGuarding `{Time, guarding, guarded}` 16 B, RestoreEnemyHealth `{Time, enemy, Time duration}` 24 B.
  **[rt]** (readiness forced, no player) `StartGuardingEvent` → `guardEntityId` = the guarded entity within 2 s,
  `StopGuardingEvent` clears it; `AddThreatTargetEvent` → state Combat and `SelectedTargets[0]` = the target (a
  PlayerAlly Vukah; it targeted back). A target without a faction is another matter: a tamed wolf sent at an invisible
  training dummy with the threat and the held pick ran about and never hit it (kiln#500); EMF had written Combat for a
  creature at rest, which `kiln.creatures` `rouse` now does (services/creatures.md). **[rt]** With `rouse` alone the
  wolf went into Combat and out to ReturnHome at every step (kiln#501): `DynamicAggro` held no entry for the door and
  `SelectedTargets[0]` was the door on one step and 0 on the next, so the game drops a pick its threat memory doesn't
  back, and AddThreatTargetEvent makes no entry for a target without a faction. An entry written by a separate test mod
  (the door, Alarmed, aggro 100) held Combat for 720 of 721 steps, and the wolf walked 6 m and swung every 2.8 s, as on
  EMF 0.6.21. ReturnHome followed by Idle 1.4 to 5.4 s later was reported with the door still standing.
  The new `kiln.creatures` `aggro_hold` path and its cleanup have not yet been seen in a real game.
- **Order timing and threat ownership [dis], server 27410843.** EMF queues ATTACK in Post N. The creature program
  emits it in step N+1, then EMF can write its first HOLD in Post N+1. Delivery comes later, at the start of N+2
  (`SimStep` calls `DeliverEvents` at `0x6ccd2c`, before `StepPrograms` at `0x6cceea`). The sole `AddThreatTargetEvent`
  reader, `enemy_threat_events` (`0x133090`), resolves only `targetId` (`0x133165–0x133186`). It can add to that
  target's `Threat` attribute (`0x133299–0x13329e`) and zero its `ThreatBonus` (`0x1332f3`). Neither the first event
  nor a three-second resend writes the attacker's `DynamicAggro` slot, even if the door is already there. The
  slot gain at `0x1402d6–0x1402e4` merges separate combat candidates. Both attack-start and help reject a missing
  Faction (`0x141f55` via `0x13eae3` and `0x140a43`, with zero returned at `0x948e09`). A rise in `aggro` or a changed
  pool `lastGain` therefore remains grounds to leave the entry to the game.
- **Attributes [data] [rt].** DamageSusceptibility's Physical/Cut/Pierce/Blunt calcs are only clamps of their own value
  (0..100): direct slot writes stay. DamageMod = `Base · Multiplier + Adder`; enemy_scaling's update keeps a written
  Multiplier (`DamageFactor 1.5 holds after an enemy_scaling update`). Level's calc clamps to Level_Max. Health at
  level 20: `1031/1031`.
- **Spawn components [rt].** Through kiln.spawn's components: `Faction 11, ScaleComponent 2 and Level 12 ...: faction
  PlayerAlly, scale 2, level 12, health 511`.
- **MarkWritten write records [rt].** In a raw program the write record's `[5]` (the tracker MarkWritten takes) is NULL
  for components the engine does not track for that entity; a non-raw write needs one MarkWritten per component. A raw
  program's update runs once per archetype group (several per step): `2 iterated` per call for Vukahs.
- **Catalog [data] [rt].** Shipped survey vs the engine's template infos: 538 enemy-AI + 58 villager templates with
  `DynamicEnemy01BehaviorState` / `DynamicActiveNpcState` in their dynamic bitset, all in the 689-entry catalog
  (+82 wildlife, 11 animals). A 269-entry display-name list: 251 are catalog creatures, the other 18 are attachments and
  attack entities (`Enemy_*_Weapon_*`, `Attack_*`, `VFX_SubEntity_*`, one pickup).

Answered from §10: arsenal lookup (by GUID, every update), TemplateResource lookup without an entity (kiln.content
gamedata, `docs/kiln/services/content.md`), template clones (kiln.content `templates.add`, gamedata worker).

## 12. Guard and follow (server Steam 26430253 / svn 1287369)

A real client saw `Idle -> Guard (NeedsToGuard)`, `Guard -> Idle (IsFinished)` 0.5 s later, again and again, and
no following. Why, and what the game's own followers need. RVAs below are equal on svn 1285601 and 1287369 (the
functions did not move); decompiles from the Ghidra project of 1285601, checked against the current exe with capstone.

- **The Guard state (20) is a path follow [dis].** StateDispatch `0x13a7f0` case 20 → `0x1371e0(ctx, phase)`:
  - enter: `currentGuardTargetDistance (+0x468) = guardSetup.targetDistance (tpl +0x59c) × random` (2.5-3.6 m for the
    Vukah);
  - execute: if `guardEntityId (+0x454)` resolves (`0x38730`: the target's CurrentTransform), `movementTarget (+0x20)`
    = the target's position, `movementTargetIsValid (+0x1c)` = 1, `DynamicPathWalker.moveTypes |=
    movementSetup.extendedMoveTypes (+0x594)`, `keepLastResults (+0xf0)` = 1 (group members get offsets around the
    leader, `useMovementTarget`/`useTargetOffsetsWhileTargetIsMoving`/`predictTargetPosition` +0x5a7..+0x5a9);
    then the move request `0x1169e0(ctx, distance, 1)`;
  - the move request writes the path walker (`targetPosition +0xb0`, Guard only: `maxTargetNodeDistance +0x100` =
    the guard distance, `maxArriveTargetDistance +0xdc` = `guardSetup.maxArriveDistance +0x5a0`; run/walk by distance
    unless `disableRunning +0x5aa`) and returns from the walker's state: TargetReached (8) → 0, Idle/WaitingForQuery
    (0, 1)/Unknown → 4, Stuck (10) → 2, TargetNotReachable (9) → 3, else 1 (walking);
  - **the give-up rule**: Guard raises IsFinished (→ Idle) when the request returns 0 (arrived), or after **0.5 s**
    (`cmp rbx, 0x1dcd6500` at `0x137652`) when it returns 2 or 3 (Stuck / TargetNotReachable).
- **NeedsToGuard [dis].** `0x118e10`, every 0.5-2 s (`nextCheckGuardTime +0x480`): if the guarded position is at least
  `guardSetup.startDistance` (`tpl +0x598`, 10 m for the Vukah) away → HandleCondition(23). HandleCondition maps a
  ReturnHome (7) to Idle while `guardEntityId != 0` (a guard does not walk home).
- **Who sets guardEntityId [dis].** StartGuardingEvent `{Time, guarding +8, guarded +0xc}` (enemy01; the player's
  "guard me" interaction of tamed creatures sends the same event from `player_control_action_sequence`, `0xca653`,
  after `guard_interactions` (#405) offered it: the only reader of `guardSetup.canGuardPlayer +0x5a6` is `0xc2b49`
  there). Companions spawned by players (`Player_Companion_*`, `guardSetup.guardParent` +0x5a4) set it to their ECS
  parent in the Spawning state (`0x13a420`, `0x13a78e`). StopGuardingEvent (`0x119050`) clears it when both ids match;
  an arsenal action (`0x11eed0`, `0x11efa2`) can also clear it.
- **So following is the game's path walker [rt].** Lab, no player (a probe mod): a forced-ready Vukah A
  guarding Vukah B 12-25 m away:
  ```
  g0 A (3865.8,833.0,1433.8) st 20 mvValid 1 mv (3877.8,833.0,1433.8) ... guard 2543 gdist 2.5 |
     pw state 9 res 2 tgt (3877.8,833.0,1433.8) ... arrive 2.0 node 2.5 moves 0x1d
  state 2542: Guard -> Idle (IsFinished)                  (0.5 s later; then NeedsToGuard again)
  ```
  The walker answered TargetNotReachable / `lastPathfindingResult` NoPathFound in that lab. Corrected 2026-11
  (dev.28 RE): it does **not** prove “no path grid without a player”; explicitly loaded, mod-owned queries succeeded
  with no Player entity (§13). Ordinary AI dormancy/streaming remains a separate observation. A real client showed
  the same failure pattern after a teleport to a spot with no ground (`raw target: no ground found`, then emergency
  teleport), where the walker likewise had no reachable target. [lab] [seen]
  A spawned player-template entity (`1_Player`) does not stream terrain: Vukahs next to it stay in Spawning.
- **What Kiln adds (Kiln.Creatures `Guarding.cs`, lab-verified in `creatures-test`):** the order is kept (resent
  when guardEntityId is dropped), the guard's home zone follows the target (roaming and leash centre on it), a
  catch-up teleport (kiln.world, `FindGround`) 2.5 m from the target when the guard is more than 30 m away or stood
  still for 4 s while the target is out of guard range (the walker gave up), and defend/assist through
  AddThreatTargetEvent on kiln.combat's damage events:
  ```
  catch-up #1 (stood still 4.1 s, 18.0 m away (state Idle)): moved 2607 to (3881.3, 833.5, 1463.8) ... 6 steps
  catch-up #2 (44.5 m away (catch-up distance 30)): moved 2607 to (3923.3, 833.5, 1463.8) ... 7 steps
  guard 2607 (defends 2608): threat on 2609        (probe: A Investigate -> Combat (TargetSelected), target 0 -> C)
  ```
- **Near a player [rt, real client].** The same Vukah order with a vanilla client joined: `Guard ... 10.4 m ->
  5.7 m -> 3.3 m, path walker Walking (PathFound)`, then over 30 m with a JumpDown after the player until the walker
  answered NoPathFound / MaxIterationsReached. So the game's Guard follow works where a path grid exists; that client's
  loop came from the player's position (no reachable ground). An ally Vukah also keeps leaving the player through
  `NeedsToInvestigate` (its template has Awareness + Investigate; the game's own necromancy companions have no
  Awareness): with Investigate off it stayed 2-3 m from the player. Kiln's `GuardOptions.Focus` turns both off.


## 13. Mod-owned path queries (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Source: dev.28 dossier, chapter 02, queries REPORT/VERIFY. All five contracts and
layouts below independently confirmed; Reset count-clearing and map-growth qualifications are incorporated.
See [build.md](build.md) for voxel-ray/domain checks: a clear voxel ray is not body-clearance or connectivity proof.

### Calls (Windows x64) [static] [lab]

| Function | S / C RVA | Contract |
|---|---|---|
| PathQueryDefaults | `0x61e720` / `0x982890` | `void* f(void* q)`; 0x110 B, owner +0 preserved; returns q |
| CreatePathQuery | `0x5fb550` / `0x95fa00` | `u32* f(CmdBuf*, u32* outId, const void* q)`; returns outId, zero id on reservation failure; no fourth arg |
| GetPathQueryResult | `0x6533c0` / `0x9b7530` | `bool f(ProgramContext*, void* out /*0x28 B*/, u32 id, bool acceptDirty)` |
| DestroyPathQuery | `0x5fbe60` / `0x960310` | `bool f(CmdBuf*, u32 ownerForLog, u32 id)`; true = queued, not destroyed yet |
| ResetPathQueryResults | `0x5fbfc0` / `0x960470` | same bool signature; makes Inactive, **not** cancel/recompute |

Zero an aligned 0x110-byte query; call Defaults **once before** filling coordinates. Its internal base initializer
S `0x5f4f50` / C `0x959400` is a layout guard, not a required extra call. Create queues kind 5 / 0x128 B, id `+0xc`,
query `+0x10`; atomically increments `*(u32*)(*(cb+0x38)+4)`. The flush requires the owner still exists, but no
creature PathFinder component. Destroy queues kind 8 / 0x10 B; Reset kind 7 / 0x10 B. Owner on destroy/reset is
**diagnostic only**, so cleanup can use it after the entity disappears. [static] [lab]

| Query offset | Meaning |
|---|---|
| `+0` u32 | owner entity |
| `+0x10/+0x1c` float3 | absolute start/target metres |
| `+0x36` u8 | target type: Default 0, PreferClosestTargetNode 1, UseClosestTargetNodeAsFallback 2 [refl] |
| `+0x48` u32 | max iterations; zero means 500 [static] |
| `+0x54` u16; `+0x56/+0x57` u8 | move mask; jump-up/down heights |
| `+0x6c..+0xbb` | 20 internal cost floats; preserve defaults, not the reflected 17-category PathNodeCostFactors |
| `+0xca` u8 | default 1; time-slicing name [inferred], complete toggle semantics untested |
| `+0xf0/+0xf4`; `+0xf8/+0xfc` u32 | start radii (defaults 2/2), target radii (4/2), half-metres |
| `+0x100/+0x104`; `+0x108/+0x10c` u32 | min horizontal/vertical space; extra target-space requirements (defaults zero) |

Offsets from game callers/defaults/normalizer [static], walking subset [lab]. Preserve unexposed defaults; the engine
normalizes half-metre units, so do not do it twice. Request mask is `1 << PathMoveType`, while each point stores a
**value**: Move 0, Fly 1, JumpUp 2, JumpDown 3, JumpHorizontal 4, OpenDoor 5, Swim 6, Dive 7, MoveOnWaterGround 8,
FlyThroughWater 9. Only Move was exercised. [refl] [lab]

### Context, result and lifetime [static] [refl] [lab]

Use a real scheduler ProgramContext: `*(ctx+0)=job`, job `+8` command buffer, `+0x28` PathGridSystem, realm byte
`+0xbb`. The realm getter S `0x661300` / C `0x9c5350` and its ray-options caller guard that last field; it is not
an arbitrary request realm. System: id map `+0x138`, **bucket capacity** u64 `+0x148`, records pointer `+0x178`,
occupied count u32 `+0x18c`. Record stride 0x1a0: state `+0x120`, points/count `+0x128/+0x130`, auxiliary/count
`+0x150/+0x158`, update counter `+0x178`, result byte `+0x191`.

Get returns true for state 3, or state 4 **with points** and acceptDirty. Output: points/count `+0/+8`,
auxiliary/count `+0x10/+0x18`, counter u32 `+0x20`, result byte `+0x24` (server 27054986: record stride 0x178, counter
u16 `+0x20`, result byte `+0x22`; per build in [queries.md](queries.md#the-path-result-record-per-build)). Point stride 16: float XYZ `+0/+4/+8`,
move byte `+0xc`. Arrays are **borrowed**: copy inside this callback before destroy/reset or a later update.
Auxiliary element format, dirty-result branch and non-Move traversal are not lab-proved. False Get leaves the
output unchanged, not a measured zero-count result.

PathQueryState: Requested 0, PrepareAdditionalSpaceSearch 1, AdditionalSpaceSearch 2, Processed 3, Dirty 4,
Inactive 5. PathfindingResult: None 0, PathFound 1, NoPathFound 2, NoFreePath 3, NoOccupiedPath 4, NoStartNodeFound 5,
NoTargetNodeFound 6, MaxIterationsReached 7, OpenListOutOfMemory 8, NodesOutOfMemory 9. **True Get is not PathFound.**
Reset flush clears stored point count and sets state 5 without erasing; unreadable polling for 241 steps was observed,
but clearing count is static evidence, not the zero-initialized false-result log.

The map constructor S `0x628680` requests 1024 entries; allocator `0x6173b0` creates 2048 buckets / load limit 1024.
Insertion `0x675b90` attempts 4× bucket growth through `0x6b64a0`: **neither is a hard query cap or residency radius**.
Core grid `system+0x130`, unit bytes `+0xd1..+0xd6`, dimensions `+0x110/+0x114`, origin float3 `+0x120`; lab snapshot
16,8 / 2,1,2,2 / 2048,512 / (-1024,-1024,-1024). Search driver S `0x60f430` can yield across steps; busy polling
cannot advance it. Constructors/search-driver addresses are analysis anchors, not direct public calls. [static] [lab]

[lab] Explicit loading, nonplayer `Base_LootPickup_Generic_Gravity` owner, PlayerInput=null, no Player entity or
network client: 3 m route **12 points / 4 steps**, fallback 12 / 6, final map count 0. This corrects the universal
no-player grid claim, not ordinary AI dormancy. A 213 m request returned readable None/empty in one step;
200 m is conservative proposed service policy, not a measured exact engine cutoff. Idle/pressure eviction is unmeasured.
No cheaper general region/flood-fill reachability call was established; a clear ray or shared cell residency does not
prove connectivity. Returned paths were queried, not followed by an external mod-owned walker.

[seen] Hosted session 2 exercised all five client addresses: short path 12 points / 3 steps, fallback 12 / 5.
Destroy was queued for each id; final **shared** map count 7 proves neither a leak nor complete per-id removal.
Reset timeout was expected; the later unconditional deadline was a probe false failure **before** reload. Module
state prevented a second-world test, and the server-world pointer was reused across generations. Hosted wall writes
were base-refused, not failed collision tests. No follower, per-id hosted cleanup or reload-safe query service was proved.

The game consumers remain S `path_walking=0x1ff610`, `pathfinding=0x203ab0` [static]. PathWalker is 92 B
(usePathFinding `+0x20`, radius/height `+0x38/+0x3c`, tolerances `+0x40/+0x44`); DynamicPathFinder 0x110 B
(target `+8`, queryId `+0x38`, moves `+0xe8`), DynamicPathWalker 0x1c8 B (state `+0`, pathIndex `+0x10`, move
`+0x14`, last result `+0x24`, target `+0xb0`, disablePathfinding `+0xf1`, moves `+0x1a4`). [refl]
Returned points do not move an entity and no external-array ownership field was established. CreatureCommands.MoveTo
sets Home; NpcControl.MoveTo writes normalized per-tick XZ input, not a route. Existing custom-brain perception is
faction/distance only, not voxel LOS. [code checked] Full enum/layout catalogs and signature captures stay in chapter 02.

## 14. Survivor recruitment and beds (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Source: dev.28 dossier chapter 18, survivors VERIFY (11 confirmed, 3 corrected).
These are native mechanisms and bounded lab evidence, not a shipped survivor service or native-UI acceptance.

### Unlock and tool delivery [static] [refl] [lab]

Unlock knowledge, roster confirmation and inventory tool delivery are separate operations. `npc_unlock_state_server`
S `0x1fa330` / hosted C `0x45fb10` evaluates world knowledge; presentation twin C `0x45fa90`. Granting rescue Bool
`0x1c68d6ae` unlocked Blacksmith assistant NpcId `0x672da6c9`, and it survived uniqueness/unlock programs. Its summon
ItemId was `0x171d1f69`. No new physical rescue scene or two-player personal-progression result is claimed.

`inventory_actions` S `0x1a5af0` / C `0x4047f0` consumes CreateItemAction (12 B): version `+0`, ItemId `+4`,
type byte `+8` (Npc 0, ClaimQuestItem 1). In PlayerInput these are **`+0x208/+0x20c/+0x210`**; consumed version is
ServerConsumedPlayerInput `+0x34`. Injecting the actual Npc action on a spawned player-template entity granted a second
tool in the lab; it was not a real player's UI interaction. The internal six-argument claim helper S `0x1b12d0`
requires an inventory transaction and incompletely typed descriptors: do not fabricate a raw call.

`u32 NpcFromTool(NpcRegistry*, u32 itemId)` S `0x92ff80` / C `0xe88db0`; `u32 FindNpc(PlayerBasesSystemServer*,
const u32* npcId)` S `0x209840` / C `0x470fe0`; both return 0 on miss. The latter signature is captured from the
assignment caller because the neighboring body is identical. Use live registries at a safe world phase, not stale
pointers. NpcId is stable FNV(template GUID), **not entity id**. Reset uses NpcCommandEvent (72 B): Time `+0`,
command `+8` (Reset 0 / GoTo 1), NpcId `+0xc`, WorldTransform `+0x10`; never raw-call the interior `0x425b0` (§7.8).

### Bed relationship and maintenance [static] [refl] [lab]

| Program | S / C RVA | Contract |
|---|---|---|
| player_assign_npc | `0xc4170` / `0x2d81d0` | `void(ProgramContext*)`; held tool → NpcId → unique entity; selected bed; tracked writes to both endpoints |
| npc_bed_init | `0x1f9610` / `0x45ed70` | real INIT context; restore runtime relationship from saved stable NpcId |
| npc_bed | `0x1f92a0` / `0x45ea00` | real program context; range/consistency maintenance |

NpcBed is 4 B, associatedNpc (NpcId) `+0`. NpcCommon is 0x698 B, bedId (EntityId) `+0x48`, target position `+0x64`.
Native reassignment clears the target bed's displaced NPC, writes both new endpoints, and leaves the NPC's old bed
for maintenance. In range, maintenance fills common.bedId when zero or frees this bed when it names another.
**Correction:** NpcId lookup miss keeps a stale associatedNpc (init S `0x1f96e8`, maintenance `0x1f9373`); init clears
it at `0x1f972f` only when a returned entity id fails ECS record lookup. Do not equate lookup miss with cleanup.

Bed radius is template ActiveNpcState.searchTargetSetup `+0xb8`, bedRadius absolute `+0xbc`. With nonzero saved
home, maintenance compares squared bed-to-home distance to radius²; out-of-range queues common.bedId=0 and clears
the bed. Out-of-range behavior is [static], not lab-tested. ActiveNpcStateSaved is 48 B: spawnPosition float3 `+0`,
overrideRoamingRange `+0xc`, happiness `+0xe`, roamingRange `+0x10`, teleportPositionAfterFinishing `+0x18`.
Double-bed StoreAssociatedNpcIds is 12 B: initialized `+0`, two stable NpcIds `+4/+8`; not itself an NpcBed. [refl]

[lab] A tracked **two-sided writer**, not direct invocation of player_assign_npc, survived assign/reassign/unassign.
Restart changed NPC/bed entity ids 2023/2024 → 1026/1027 and rebuilt common.bedId. Removing the altar did not break
the link; destroying the bed cleared it. No sleeping/walking, station animation or native assignment UI was observed.
Stations are AI-discovered targets, not an established persistent player-assigned job link.

Runtime metadata [lab]: NpcBed and StoreAssociatedNpcIds saved, not directly replicated; NpcCommon neither;
ClientNpcBed replicated, not saved. Relationship entity ids are runtime-only; resolve stable NpcId again after load.
Base count/size contracts and TriggerShape replication are in [build.md](build.md).

### Home, leash and bed: why a follower lost his bed (0.2.0-dev.31.32; server 26430253) [dis] [refl] [data]

Living Legends (Marshall) saw a villager under `Villager.Follow` lose his bed far from home: the bed "unoccupied", the
house icon over him, no crafting, and walking him back did not help. Three pieces of the game, read with capstone on
`f0d824be…` (the read-only copy in `sfi/out/binaries/server-26430253`), explain it and fix the design of Follow and Stay:

- **Reset writes the home [dis].** NpcCommandEvent handler `0x1f3320`, type 0: SetState(Start) `0x1f6da0`, a flag and
  the orientation in the component at ctx `+0x330` (`+0x49`, `+0x4c`), then the tracked write of the target's position
  (32.32 fixed → float) into **ActiveNpcStateSaved.spawnPosition** (ctx `+0x1e0`, floats `+0/+4/+8`, store at
  `0x1f3664`), then the move: a Teleport component op (`0x5f9f60`, hash `0x23384d40`) when ctx `+0x1a0` is set, else
  `0x1ed350` directly. Type 1 (GoToPosition) writes only state Roam, decision WantsToRoam and
  `NpcCommon.currentTargetPosition`; in state Start every type but 0 returns (`0x1f33f6`). Kiln's Follow caught up
  with type 0 and `Stay()` sent type 0 where the villager stood: both moved the home.
- **The bed upkeep drops a bed out of range, for good [dis].** `npc_bed` update `0x1f92a0`, per bed with an
  `associatedNpc`: FindNpc `0x209840` → the NPC entity; its template ActiveNpcState (`r14`) and ActiveNpcStateSaved
  (`rax`); when the home is not (0,0,0) (`0x1f93f5`..`0x1f940c`), the squared bed-to-home distance (bed position 32.32
  minus home × 2^32, constants `0xbd862c` = 4294967296.0 and `0xbd81dc` = 2^-32) is compared with `bedRadius²`
  (template `+0xbc`, `0x1f93da`). Beyond it (`0x1f948a`): an other-entity write of 4 bytes of zero (`0xbe8a38`) at
  NpcCommon `+0x48` (bedId) of the NPC, and the bed's own `associatedNpc = 0` (`0x1f959c`). Both ends are gone, so
  nothing restores the relation when the home comes back: only a new assignment (the summon tool, `Survivors.AssignBed`).
  A home of (0,0,0) skips the check.
- **The leash teleports a villager home [dis].** FSM `0x1fe460`, phase 1 (update), state not Start: the squared
  distance from CurrentTransform (ctx `+0x168`) to the home is compared with `(max(targetRadius +0xb8, bedRadius +0xbc)
  + 1.0)²` (the 1.0 at `0xbd6b90`, added at `0x1fe76a`); beyond it `0x1f7470(ctx, &home)` moves the villager to
  its home (the same Teleport op or `0x1ed350`) and SetState(Roam). The FSM runs only when the worker `0x1f7850` finds
  him ready (a player within 150 m: `NpcCommon.closestPlayerDistance +0x58` below the 150.0 at `0xbdba60`) and `resumeUpdateTimeOffset (+0x30)` is not
  positive. 51 m for the game's villagers (targetRadius 8, bedRadius 50). So a follower whose home stays put is pulled
  home as soon as he is 51 m out: the old Follow's moving home was what let him follow at all.
- **The engine's teleport leaves the home alone [refl].** The `teleport` program (sigdb programs, update `0x916a0`)
  declares writes to CurrentTransform, LastTransform, Teleport, TeleportCount (optional LerpTransform, MovementCollider,
  ServerSubmerge, Velocity) and reads NpcCommon optionally; ActiveNpcStateSaved is in no list but `npc_active_behavior`'s.
  `Kiln.Teleport` (kiln.world) adds that component; a villager hop was seen in a lab (world.md).
- **The radii are template data read through the per-entity slot [dis] [refl].** ActiveNpcState 456 B,
  `searchTargetSetup` (keen::active_npc::SearchTargetSetup, 8 B) at `+0xb8`: targetRadius `+0`, bedRadius `+4`. Readers
  of template `+0xb8/+0xbc` after `mov reg, [ctx+0x450]` in `0x1e0000..0x210000`: the leash (above), the target search
  `0x1f1d6b` (targetRadius), FindBed `0x1fc2b5` (bedRadius into `0x1f0a70`: a range query of up to 32 results centred
  on the **home**, NpcCommon `queryId +0x38`); plus `npc_bed`'s other-entity template read. The worker's ctx `+0x450`
  comes from the program iterator (ActiveNpcState is in `npc_active_behavior`'s `tpl` list), so a private copy through
  the entity's template slot (§1.4, kiln.creatures' copies) changes it for that villager alone.

**Fix (0.2.0-dev.31.32, managed/services/Kiln.Creatures/VillagerFollows.cs).** Follow catches up with the engine's
teleport (`Teleport.ToEntity`, ground search), never Reset; `Stay()` holds the spot with GoTo (Kiln walks him back from
beyond 4 m, teleports him back from beyond 40 m), never Reset. While either runs and only when the villager has to go
farther than his leash, Kiln widens it for him alone: its own owner's layer on his private ActiveNpcState copy sets
`searchTargetSetup.bedRadius` to his distance from home + 64 m, in steps of 256 m. Ending (StopFollowing, GoTo,
Teleport, a new Follow or Stay, his or the target's despawn, the mod's unload) drops the layer; the game's leash then
takes a villager out of range home. Nothing of it is saved (template data, §1.4): a save while following keeps the home
and the bed, and after a reload the leash is the game's again.

Side effects of the widened radius, while a follow or stay needs it: npc_bed compares the bed with a larger radius
(harmless: the home did not move), FindBed's query around the home is as wide (it finds his own bed; at night the game
still sends a follower to bed, Follow sends him back: the "Follow vs. routines" item), and kiln.survivors'
`BedOutOfHomeRange` check reads the same copy. The copy keeps the template's socializing sequences (self-relative
arrays, §1.4: before the review fix of this lane it read them from the bytes next to the copy, in NpcSocializing).

Kiln's layer never outlives its world: kiln.creatures keeps a copy until its villager is gone, and re-points it on an
entity of the next world with the same id and template (a hosted world loaded again in the same game). A narrow that
kiln.creatures refuses (a mod unloading off the tick thread as a hosted world closes) is done again at the next pump;
the layers of an older world go with a release of Kiln's own owner (`kiln.villagers:leash`) at the next world's first
pump, before its follows widen anything.

**[lab] Dedicated server 26430253, no player** (the published 0.2.0-dev.31.31 server pack with this branch's
Kiln.Creatures, `mods/tests/villager-home-test`, two starts): **23 PASS, then 6 PASS, 0 FAIL**:
- the cause: a Reset 120 m away moved the home, and `npc_bed` dropped the bed on both ends within 0.5 s:
  `event: survivor 0x672da6c9 (NPC_Workshop_Blacksmith_Assistant_01): bed 2035 -> 0 (game) home (3806.0, 835.0, 1624.0)`;
  a Reset back home did not bring it back (150 steps later still none); `AssignBed` did;
- the fix: Follow caught up 120 m away (the engine's teleport, `(3807.5, 835.0, 1624.0)`), the home stayed within
  0.05 m, the bed stayed his on both ends for 150 steps, `searchTargetSetup.bedRadius` read 256 from his private copy;
  Stay there kept home and bed; StopFollowing read the shared 50 again; no game-origin bed change;
- a save while following far away (`saved revision 2`), a graceful stop and a start: the home the one before the
  follow, the same bed (by position, new entity ids), the shared template, no follow.

**[lab] With a bot player** (`kiln.labbot`, dev.32 beta 2's server pack f4c1761f with this lane's commits
cherry-picked, `mods/tests/villager-follow-bot-test`; second run **20 PASS, 0 FAIL**, the first run's one FAIL was the
test measuring through a bot hanging 39 m above the ground):
- with the player near, the villager left Start (Idle): the routine runs;
- **the leash at run time**: put 120 m from home with the player there, he was home 0.48 s later, state Roam;
- Follow 120 m and 400 m out: caught up, stayed within 1.5 m of the player (across the ground) for 900 steps each,
  never back home, home and bed kept, bedRadius 512 in his private copy;
- StopFollowing 400 m out: the game took him home within 0.1 s; home and bed as they were, the shared template again.
The bot died at the 400 m spot in both runs while it stood still there (the game's own world), so the stay phase ran
with a dead player near.

**Not seen yet:** a game client (solo, a hosted world's host and guest), FindBed's wider query at night, how often a
villager's routine walks him off a held spot over a long stay.

### The roster's 64-bit cache (chapter 17.3) [static] [refl] [data] [lab]

Caps VERIFY confirmed the common evaluator/setter/query contracts. Vanilla NpcCollection has 35 entries, stride 0x88:
NpcId `+0`, unlockRequirement `+0x10`, workshop `+0x1c`, ItemId `+0x24`. It is knowledge, not a saved raw unlock mask,
that drives recomputation independently on server/client.

| Contract | S / C RVA |
|---|---|
| `ResultU64* Eval(out /*16 B*/, knowledgeContext, u16* seenVersion, const SpanNpc* {ptr,u64 count})` | `0xa2ef90` / `0xf0c510` |
| `void SetUnlocks(NpcRegistry*, u64 mask, u16 version)` | `0x96c6a0` / `0xec4800` |
| `ResultBool* IsUnlocked(out, NpcRegistry*, u32 npcId)` | `0x94bf00` / `0xea4cb0` |
| `const NpcResource* Find(NpcRegistry*, u32 npcId)` | `0x93eeb0` / `0xe97c70` |

Result status byte `+0`, payload `+8`; registry collection `+0x20`, id map `+0x38`, knowledge version `+0x90`,
result wrapper `+0x98`, mask `+0xa0`. Eval returns status 6 when unchanged, 0 on success. Query returns 1 for invalid
cache, `0x1f` for unknown id, 0 on success. Producer `bts rbx,rsi` S `0xa2f0f0` / C `0xf0c670` and consumer
`shr rax,cl` both wrap at **64**. Thus simply removing the roster guard aliases index 64 to 0; u32 NPC ids do not
solve it. This is a **derived cache** bound, not proof that save/wire fields need widening. No >64 outcome was tested.

[lab] 5,425 evaluator calls, setter and read-only query forwarding confirmed 16-byte out/return ABI on the existing
35-entry roster, not client or expanded-roster behavior. Use the world's scheduler registry/context; no arbitrary
thread API is proved. Client has two relocated-identical unlock programs: `@quests/NpcUnlock.calls` is ambiguous
there. Common Eval/IsUnlocked/SetUnlocks signatures are unique on S/C and old server `d7baa768…`; use those rather
than treating one copied caller as unique. Full widening design and consumer audit remain in dossier chapter 17.3.

## 15. Direct control, pet survival and native taming (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Dossier chapters 19a/19d/19e, riding/pets REPORT deltas and VERIFY. Pets VERIFY:
15 confirmed/two corrected (offer override fields and non-diagnostic constant pet ID). Later safety restart proof is
bounded below. All scheduler/EnemyContext pointers are invocation-local, not tick-call APIs.

### Direct input has a steering owner [static] [refl] [lab]

`void steering_locomotion(ProgramContext*)` S `0x112f00` / C `0x3538a0` writes ActorInput movement `+0x198` from
SteeringAgent.velocity `+0x1c`, including idle zero. AI-off alone does not remove that writer. Tick/program/tracked
input writes and steering-velocity writes produced no movement in the early probes; with SteeringAgent removed,
AI-off sabertooth moved 12.4 m/40 steps, turned toward movement; vultures/dragon climbed in 3D. Tested sabertooth
Sneak/Walk/Run/Sprint speeds .5/2.3/7/10 m/s are **body-specific**, not engine constants.

ActorInput 456 B: movement float3 `+0x198`, look `+0x1b8`, speed byte `+0x1c4`. SteeringAgent 80 B: queryId u32 `+0`,
active `+4`, desiredVelocity float3 `+8`, velocity float3 `+0x1c`, maxSpeed `+0x28`. DynamicLocomotion 456 B:
inputVelocity `+0`, rootMotionMode `+0x58`, state `+0x59`. Locomotion velocity program S `0x1e0db0` / C `0x4414f0`
normalizes full XYZ input for Flying 3/BuildingFlying 11; walking uses horizontal movement. Read/modify through declared
access and queued structural changes, not NativeOfferWorld.Change (that native whitelist accepts only three offer types).

[lab] Riding run 7 restored saved SteeringAgent bytes and AI roamed 10.7 m; a zero queryId was recreated within 20 steps.
The dossier's **restoration safety rule** resets queryId `+0`, desiredVelocity `+8` and velocity `+0x1c` before adding
saved configuration back, avoiding expired query handles/stale movement; absence-at-baseline stays absent. The full
broker/lease contract is a **design**, not an engine API installed by this wave. Do not run direct path/input control
and the existing EngineGuard keeper concurrently. AI-off also does **not abort an active action sequence**; quiescence
or actor retirement is distinct from disabling the next AI decision. Riding/carry/flight details are in [mounts.md](mounts.md).

### Guard, death and revival are different mechanisms [static] [refl] [lab]

Enemy StateDispatch S `0x13a7f0` / C `0x37b100` is `void(EnemyContext*,u8 state,u8 phase)`; enter/execute/exit 0/1/2.
Guard handler S `0x1371e0` / C `0x377af0` is `void(ctx*,u8 phase)`. Context pointers dynamic/template/arsenal
`+0x48/+0x50/+0x58`; tracked records `+8`, template table `+0x28`. DynamicEnemy01BehaviorState 0x4e8 B has guard
entity `+0x454`, distance `+0x468`, next check Time `+0x480`; template 0x9d8 B GuardSetup `+0x598`, DeathSetup `+0x854`,
revive sequence `+0x858`. Start/StopGuardingEvent 16 B has time `+0`, guarding/guarded ids `+8/+0xc`.

Guard target/faction do not confer persistent ownership. OwnerRelationship **exists**, 4 B session owner EntityId
`+0`, not CharacterKey. [lab] Guard bound a synthetic player-template target and keeper catch-up teleported the wolf;
no path following or terrain-safe placement was shown. Existing keeper already retains order, focus, defend/assist
and catch-up; it is not a missing native primitive.

Enemy states Dead 3/Guard 20/Revive 28; **enemy01** StateCondition.Revive 29. Revive case enters the configured sequence
and waits for Actor flags; no owner, cost/channel or health restoration was established there. A healed Skeleton Hound
remained AI Dead after 30 steps despite HP 20, zero Revive transitions. Player Revive 32 B (six float storage values `+8`)
and NetworkReviveData 12 B (state/duration/left `+0/+4/+8`) are not a general pet revive API.

Health>0 clears raw Actor Dead but may still emit **pending EntityDiedEvent**; after-the-mark healing is too late
for a no-death guarantee. See [combat.md](combat.md), pre-death MID S `0x8971a` / C `0x277a1a`, next entity
S `0x89b30` / C `0x277e30`. Oxygen update S `0x59210` / C `0x23c340` writes Health directly, without ApplyHit;
fall infliction also bypasses ApplyHit. Hurt-only clamps miss direct Health 0, drowning and destruction. Injected
50 m/100% fall was canceled/clamped to HP 1; not an actual falling trajectory or universal hazard proof.

Later native safety prototype [lab]: active Vukah swing, pre-death skip retained raw dead/pending clear beyond 8 steps,
outgoing/root and queued post-retirement hits denied, then existing Spawn.Destroy removed actor in same safe Pre;
no later death event/victim loss. ApplyHit S `0x190fb0` / C `0x3efd10` has native propagate-byte early-return seam;
DestroyEntity S `0x63e8a0` / C `0x9a2a10` takes Storage*, entity, mode 1 (real destroy), skipReplication 0 through existing service;
only its low-byte result is used here. It returns a bool in AL (0/1, upper RAX unspecified) on both exes; see
[network.md](network.md) [static]. **AI-off alone was not this protection.**
Dossier's Downed retires combat body/keeps a virtual recovery
anchor; Revive creates a new protected generation. Those lifecycle choices are not claims of a native corpse-revive
mechanic or completed service. Full root-provenance/retirement design stays in chapter 19d.

[lab] Original CharacterData restart tests proved Template/FeedSteps/boot counter, **not logical-ID retention**:
initializer supplied the same constant GUID. Later safety first/restart runs each 23 checks passed with a random ID
and separately persisted Guid.Empty-default witness. This closes synthetic-record identity only; authenticated
character relog/crash durability and cross-store cost atomicity remain unproved.

### Wildlife taming [static] [refl], threshold injection [lab]

| Program `void(ProgramContext*)` | S / C RVA | Role |
|---|---|---|
| wildlife | `0x21f880` / `0x488400` | separate wildlife FSM; can stop when IsTame and activeWhileTamed=false |
| wildlife_farm_animal_transformer | `0x21fe70` / `0x4889f0` | Tameable bit 3 + progress>=required → FarmAnimal 12 and queued IsTame |
| wildlife_enemy_transformer | `0x21fa80` / `0x488600` | hit/no-hit behavior switch, including enemy enabled `+0x498` |
| interaction_taming | `0xa8320` / `0x2aaeb0` | no IsTame, state FoodBaitEat 15, bait!=0, Actor not Dead → offer overrides |

Wildlife 736 B: feature mask `+0x80`, TamingSetup 72 B `+0x1c0`, sequence/verb GUIDs `+0x2c0/+0x2d0`.
TamingSetup: activeWhileTamed `+0`, favoriteFood reference `+4`, required steps byte `+0x14`, sensor range `+0x18`,
eat/alert Times `+0x20/+0x28/+0x30`, approach/flee tuning `+0x38/+0x3c/+0x40`.
DynamicWildlife 176 B: state/last `+0/+1`, eat timer `+0x60`, bait EntityId `+0x88`, sensed/fully-eaten flags
`+0x8c/+0x8d`, progress byte `+0x8e`. NetworkWildlife 24 B: alert `+0`, Time `+8`, progress/eating `+0x10/+0x11`.
IsTame/FoodBait are 1-byte markers; wildlife Dead 12/Pursue 14/Eat 15 are **not enemy state numbers**.

Corrected by VERIFY: taming program hashes template sequence/verb into InteractionOfferRuntime **overrideSequence
`+0xc` / overrideVerbLocaId `+0x14`**, not defaults `+8/+0x10`. It writes no food debit/progress/player ownership.
AnimalSaved 56 B stores needs/times/home, no CharacterKey. Native farm registration S `0x4ecc0` is an inspection
lead, not a qualified call. [lab] Injected dog progress 2 led to IsTame/faction 12, while network progress remained 0:
no natural feeding or client progress proof. Existing dog offer was not replaceable through Offers.TryAdd.

A separate weakened Heavy Wolf fixture consumed three exact-slot custom tokens and saved a synthetic pet record
(12 checks); full-health refusal consumed nothing. Token was not verified native bait; tool wear, natural tamer
attribution, real-player authority and crash-safe cost+ownership commit remain unproved. Byte counters are
representation widths, not validated 255-step gameplay. Full custom taming/protocol designs stay in chapter 19e.

## 16. The creatures, arsenals and perks registries (dev.32; server 26430253 / client 26430625, svn 1287369)

The evidence regmap/common/creatures.json, arsenals.json and perks.json cite. Offline survey: `tools/kfc` over the server's
.kfc and exe (the lab base install, read as data), every TemplateResource, the EnemyArsenalRegistryResource, every Perk and the
AttributeContainerResource **[data]**; code addresses as in §1-§11, items.md and abilities.md.

### Entries [data]
- **Creatures** are the templates that hold one of `Enemy01BehaviorState`, `Wildlife`, `Animal`, `ActiveNpcState`: 689 of
  12,269, the same set as kiln.creatures' catalog (§11). That component is also the program that runs the creature (§2), so
  it is the read-only `creatures.kind` (enemy, wildlife, animal, villager; the first held in that order, as the catalog
  orders them: 538 enemies, 82 wildlife, 11 animals, 58 villagers; the 40 templates with both `Wildlife` and `Animal`, the
  tameable animals, are wildlife). A creature's Kiln id is its template's (`key: "templates"`, matched by GUID): pets and taming name a
  creature by the template it spawns from. Ids of this build: 689, 2 with a clash suffix (both inherited from templates).
- **Arsenals:** `EnemyArsenalRegistryResource.arsenals` holds 201 arsenals (619 attacks, 13 arsenals empty), each with a
  `guid`. 188 are named by the creature templates whose `EnemyArsenalReference.arsenal` names them (`nameFrom`, as drop
  tables); 13 that no template names are `game:arsenal_<guid8>`. An attack's values (`AttackDesscription`): selectionChance
  0..1, threat 0..10, minRange 0..15 m, maxRange 0..200 m, maxVerticalRange 0..15 m.
- **Perks:** 365 `keen::Perk` resources, ids as items.perks has named them since dev.31 (debug name, `perk_<guid8>`).
  350 hold exactly one whole-number or fractional config (222 `Sint32ImpactConfig`, valueFormat Normal; 128
  `FloatImpactConfig`, Percentage), with a locaTag, and exactly one `uiValues` row whose locaId is FNV-1a of that locaTag: the
  value the perk's tooltip shows. Its config id differs per perk (12 ids), so `perks.value` is impactConfig `"config":
  "shown"` (the one numeric config), not one config id. Values range -0.1 (cost reductions) to 140. The other 15 hold none:
  7 armour perks (`perkArmorSetup.isSet`, 0.03 of one kind) and 8 damage perks (`damageModifier.isSet`, 0.1 of one kind),
  all without a program.

### Attribute slots [data]
`AttributeContainerResource` names each attribute structure's slots (`debugNames`), in `dataStorage` order:
- `Level`: Level, Level_Max (UInt32; the Level calculation clamps to Level_Max, §11).
- `DamageMod`: DamageMod (= Base x Multiplier + Adder), Base, Multiplier, Adder.
- `Movement`: Movement, Mod, Sneak 2, Walk 3, Run 4, Sprint 5, Combat 6, Custom 7, Patrol 8, Flee 9, PushbackMod, RotationMod,
  SwimRun, SwimSprint, DiveRun, DiveSprint, Swim_Mod, SwimDive_Sprint_Mod.
- `DamageSusceptibility`: the root, Physical 1 (Cut 2, Pierce 3, Blunt 4 below it), Wood 5, Stone 6, Metal 7, Poison 8,
  Explosion 9, SkillShot 10, Magical 11 (= MagicalBase 12 x MagicalMultiplier 14 + MagicalAdder 13), Fire 15, Fog 16, Ice 17,
  Lightning 18 (Kiln.Creatures' DamageKind). The registry maps the slots a mod sets; Magical and the root are computed.

### When the game reads each field
| Fields | Component | Read | Tag |
|---|---|---|---|
| level, levelMax, faction, scale, xp, damage.multiplier, resist.*, speed.*, loot.* | dynamic (Level, Faction, ScaleComponent, ExperienceSource, DamageMod, DamageSusceptibility, Movement, RandomLoot, RandomLootSlotCount) | copied from the template into each creature as it spawns (§1.3: per-entity sizes of all nine on a spawned Vukah; gamedata.md: a projectile spawned after a LifeTime change had the new value); the hit, the kill and enemy_scaling read the creature's own copy. A template edit reaches creatures that spawn after it; nothing reads the template's copy later. A spawner's own level (`OverrideLevel`, §5) wins over `level` | rt |
| health.levelFactor, health.perPlayer, damage.perPlayer | EnemyScaling (template-only) | enemy_scaling reads it through the template slot at each creature's update interval (§1.5: level 1 -> 10 gave 119 -> 417 health within one interval) | rt |
| sight.range, sight.engageRange, sight.coneAngle, sight.nightFactor, sight.waterFactor, sight.knownTargetFactor, sight.engageRangeMoving (0.2.0-dev.32 G11) | Enemy01BehaviorState (template-only): combatCommitmentSetup.view (range, coneHalfAngle, nightRangeFactor, waterRangeFactor, knownTargetsRangeFactor) and gain.inRange (range, rangeWhileMoving) | read through the template slot at every update, also by creatures already in the world (§1.4: a viewRange write seen by A, B and a later spawn); the sight check of enemy_combat_targets reads these members, not aggroSetup's (docs/kiln/services/creatures.md, Sight and aggro: no read of aggroSetup.aggroRange or viewConeHalfAngle) | rt (range), dis |
| arsenal (read-only) | EnemyArsenalReference (template-only) | ArsenalFind by this GUID at every update (§11) | dis, rt |
| arsenals.attacks[].* | the arsenal registry's resource | ArsenalFind's record is the arsenal's element of the resource data in memory (§2.4: registry +0x78 is the resource data), passed to the attack choice at each update: nothing copied | dis, rt |
| perks.value | the perk's config | equipment_impacts (0x147330) starts a perk's impact program when its item is equipped and the perk unlocked; impact_initialize (0x197250) copies the config values into that instance as it starts (abilities.md §1, §4). Each start reads the current value; an effect already running keeps the value it started with until it starts again | dis, rt |
| perks.armor.* | perkArmorSetup | apply_armor, every update, for each unlocked perk of each equipped piece (items.md "Armour", 0x915010 [0xe6dfe0]): isSet and the nine values | dis |
| perks.damage.* | damageModifier (+0x5c: the distribution's cut +0x5c, pierce +0x60, blunt +0x64, fire +0x68, ice +0x6c, fog +0x70, lightning +0x74, healing +0x78, poison +0x7c, wood/stone/metal/explosion u32 +0x80..+0x8c; isSet +0x90) | **traced (0.2.0-dev.32 G11)**: the server's only reader (a scan of .text for a +0x90 byte test followed by +0x5c float reads: one site) is the hit's damage writer `0x192250` (impact_initialize's used items, abilities.md §2: Damage = (power(weapon) + power(ammo)) × the summed distributions). For the used weapon it walks the item entity's PerkContainerNew.unlockedPerks over ItemInfo.perkIds (+0x658), finds each Perk through the PerkRegistry (`0x93f8e0`, the resident resource) and, when isSet, adds its cut, pierce, blunt, fire, ice, fog, lightning and poison shares to the weapon's (`0x192367`..`0x1923e3`), at each impact start; the ammunition's part takes no perks. It never reads a perk's healing or the four whole-number kinds. Client: the same writer's twin `0x3f10c7`, and a perk tooltip `0xc4d8b5` that sums all nine float shares (healing included) of its own copy. So enabled and the eight kinds are `now`; healing, wood, stone, metal, explosion stay unproven (an edit would change no hit) | dis |

**Perk damage on game build 1326332 (server 27410843, client 27410447; static reads of each exe) [dis].**

- **Server: healing, wood, stone, metal and explosion are never read.** The perk lookup `0x951200` has four callers; following the
  perk from each gives exactly `+0x5c..+0x74`, `+0x7c` and isSet `+0x90` of the damage block (`0x1955b7`..`0x19562e`, the hit's damage
  writer), the control. The perk loader `0x97e7a0` reads no damage member.
- **Client: only healing is used.** Its hit writer (`0x3f64c7`) adds the same eight, so no hit takes the other five. A shared helper
  (`0xeafe50`) copies all thirteen into its caller's frame. Healing is then shown: it is part of the tooltip's number (`0xc5c0e0`)
  and has its own entry in the list of kinds (`0xdbc8d0`). The comparison row (`0xb3f380`) leaves it out.
- **Client: the copies of wood, stone, metal and explosion (`0xeaff0b`..`0xeaff20`) are dead.** Every caller of the helper was followed
  with the address of its copy through each call it makes: nine shares are read back, these four never. They are listed in
  `regmap/notread.json` for this client. The four older clients 27054636, 27063612, 27093864 and 27234833 have the same code in all
  five functions, and 26430625 the same reads; their records keep the older words, as the full search for other readers was done on
  this exe only.

A Kiln client gets the server's template, arsenal and perk layers through the content sync (kiln.gamedata's export carries
every changed gamedata slot, registry layers included). Faction, level and scale reach any client through the replicated
components (§1.3); whether a vanilla client's own spawn of a replicated creature reads its own template's ScaleComponent is
not verified.

## 17. The spawns registry: natural spawners (0.2.0-dev.32, the Gate's lane G11; server f0d824be, build 26430253) **[dis] [refl] [data]**
- **Who reads a spawner's values.** `random_spawner` (server program #654, update `0x103bb0`, interval 1, `with PlayerInRange`: only
  near players) declares `tpl: [RandomSpawner]` (sigdb/programs/server/f0d824be….json): the template's own bytes through the entity's
  template slot ([world.md](world.md), "Template data"), never a copy. It also reads (optional) `EnemySettings`, `OverrideLevel`,
  `RandomSpawnerSettings`, `KnowledgeTrigger`, writes `DynamicRandomSpawner` (the per-spawner state), `RandomSpawnerCommands`,
  `ServerToggleState`, reads the systems `BalancingRegistry`, `ecs::GameSettings` (randomSpawnerAmount), `Daytime`,
  `LootGenerationSystem`, and spawns through QueueSpawn (`0x106282`, [gameplay.md](gameplay.md) 6). So every `RandomSpawner` member
  is read from the template at each spawner update: an edit reaches spawners already in the world at their next update.
- **What a scene node overrides.** `RandomSpawnerSettings` (4 B: allowUpScaling, allowDownScaling, minSpawnerAmount, changedSettings
  mask) is the scene's per-node override: only the scaling switches and the spawner amount. Amounts, ranges, timeouts and entries
  are the template's.
- **`RandomSpawner` (168 B)** [refl]: `spawnEntries` BlobArray<RuntimeSpawnerEntry {entityTemplates BlobArray<TemplateReference>,
  spawnGroupId, spawnConditions IsDay|IsNight, weight, isHighPriorityEntry}>, `spawnGroups` BlobArray<SpawnGroup {spawnGroupId,
  min/maxSpawnAmount u8, weight, isHighPriorityGroup}>, `minSpawnRange` +0x10 / `maxSpawnRange` +0x14 (f32), `initialSpawnTimeout`
  +0x18, `minSpawnTimeout` +0x20, `maxSpawnTimeout` +0x28 (Time), `minSpawnAmount` +0x30 / `maxSpawnAmount` +0x31 (u8), the spawn
  delays +0x38/+0x40, `maxTotalSpawnCount` +0x48 / `maxEntitiesAlive` +0x49 (u8), `spawnMode` (Random, Grouped), `allowRespawn`
  +0x5d, `defaultDespawnMinRange` +0x84 (f32), the scaling flags, `useShuffleBag`. 606 templates hold one (§5).
- **`maxEntitiesAlive` 0 is no limit** [dis] [data] (review of G11): before a spawn the update tests the byte and skips the
  alive cap when it is 0 (`0x14010466b` `cmpb $0,0x49(%rcx)`, `je 0x140104702`); otherwise it counts the spawner's live
  entities over its 8 tracked slots and spawns only below the cap (`0x1401046f8`). 583 of the 606 spawners hold 0 (every
  wolf den), 23 hold 1 to 5 (nests, Vorgoth organs, dungeon bone piles). The amount's random pick returns min when max is
  not above it (`0x140163b60`), so min above max spawns min.
- **Not run in a lab.** A playerless lab never runs `random_spawner` ([gameplay.md](gameplay.md) 6: natural spawn events seen 0), so the
  registry's rows are proven by their mapping (write, read back, revert); a spawn following an edit needs a lab with a player.

## 18. A villager's update: commands, interrupts and the way home (0.2.0-dev.31.33; server 26430253)

S `f0d824be…`. Static reading (capstone) for Living Legends' asks (Kiln's holds, Follow over routines, a villager's
ranges); nothing was run. Client 26430625 has the same functions (sigdb `routines.decisions` for the hooked ones);
their client RVAs were not mapped here. Context offsets as chapter 16g §2.2 (`+0x1b0` DynamicActiveNpcState, `+0x300`
NpcCommon, `+0x1e0` ActiveNpcStateSaved, `+0x168` the entity's transform, `+0x450` the ActiveNpcState template).

**The worker** `0x1f7850`: ProcessCommands (`0x1f3320`) first, every update, before the player-distance gate (NpcCommon
`+0x58` against a constant); then, only when a player is near, `0x1f55f0`, the interrupt pass `0x1efca0`, the FSM wrapper
`0x1fe460` with phase 1, and `0x1f4dd0`.

**ProcessCommands** `0x1f3320` takes the first NpcCommandEvent of the job's input with its NpcId. In state Start (1) it
takes only a Reset. A Reset: SetState(Start), the saved home (`ActiveNpcStateSaved.spawnPosition`, ctx `+0x1e0`) = the
command's position, a teleport there (`0x1ed350`, or the deferred event `0x23384d40` when ctx `+0x1a0` is set). A GoTo:
SetState(Roam 7), decision WantsToRoam (1), NpcCommon `+0x64` = the target. So a GoTo takes a villager out of **any**
state but Start, Sleep (8) and FindBed (2) included: the game's own way to wake one, through the old state's exit
handler (Kiln's Follow sends one at its first look at a sleeper).

**The interrupt pass** `0x1efca0`, in order: Start answers false; InsideWater (16) stays; the water test `0x3b250` sets
InsideWater; `0x1f01e0` (a player talking to it: NpcCommon flags bit 2 and a time window) sets WaitingCloseToPlayer
(13); 13 and AvoidWater (15) stay; `0x1eceb0` (water ahead; not while GoToTarget with WantsSleep) sets AvoidWater; in the
villager's sleep window with a bed (`0x1ecf40` and NpcCommon.bedId) the build-cursor test is skipped, else
`0x1ead40` sets AvoidBuildingCursor (14); then SleepCheck (`0x1f0490`: yes puts it to bed); then `0x1f0060`: a
neighbour's call to socialize, taken in Idle or Roam only (decision Socialize 4, `0x1f7100`, SetState(GoToTarget 6)).
SleepCheck is the only one of these the routines hooks answer (the keep-awake prefix): a held villager still steps out
of water, out of a building cursor, waits for a talking player and follows a neighbour's call, and Kiln's hold sends it
back afterwards.

**The way home** (the FSM wrapper `0x1fe460`, phase 1, every state but Start): when the entity is farther from its saved
home than max(template `+0xb8` `searchTargetSetup.targetRadius`, `+0xbc` `bedRadius`) + 1 m (51 m for the vanilla
villagers), `0x1f7470` **teleports it home** (`0x1ed350` with the home position, or the deferred event) and SetState(Roam)
follows (`0x1fe7c3`). The radii are read through the entity's template slot each update, so a layer on the villager's
private ActiveNpcState copy moves this limit at once for that villager alone: a mod's `Villager.SetRanges`, and Kiln's
own wider bed radius while a Follow or a Stay (0.2.0-dev.31.32, which keep the old home) or a `HoldAt` at a far spot
(0.2.0-dev.31.33) needs it. Before 0.2.0-dev.31.32 a Follow's catch-up was a Reset, which moved the home along instead.

**The unstuck step: why a held villager ends up home (0.2.0-dev.32, Living Legends #44) [dis] [refl] [data].** Static
reading with capstone of the same server exe (and the client 26430625 for the match); no run. Alchemist01's template
(`NPC_Workshop_Alchemist01`, `7456862b…`, decoded with `tools/kfc`) has `searchTargetSetup` targetRadius 8, bedRadius 50:
the game's 51 m leash, so a spot 38 m from home is inside it, and Kiln's `HoldAt` widens it anyway (38 + 4 m is within 20 m
of 51 m: Kiln's own layer reads 256 m). The leash was not what took him home. What did is the worker's last call,
`0x1f4dd0` (after the FSM), which runs the walker step `0x1eb050` for every state but Start:

- **The watch.** While the path walker has a walk (its status byte not 0), each update stores a timed sample of his
  position in `NpcCommon.history` (`+0xd8`, 60 `NPCMovement` of 24 B, index `historyIndex +0x678`). With at least 0.75 s of
  samples (`0x2cb41780` ns) his average speed is compared with 0.2 x his movement speed attribute (hash `0xb5c249d3`);
  slower, `NpcCommon.stuckTime` (`+0x20`) grows by the step's time. In InsideWater it grows anyway.
- **The steps.** Past 0.25 s (`0xee6b280` ns at `0x1eb678`) the step `NpcCommon.unstuckTries` (`+0x68f`) acts and the
  samples and timer restart (`0x1ea9b0`): 0 -> 1 nothing; 1 -> 2 a teleport where he stands (`CurrentTransform`); 2 -> 3
  **a teleport to the context's copy of his home** (worker ctx `+0x14`, the float3 the Start state refreshes from
  `ActiveNpcStateSaved.spawnPosition` after it writes it, `0x1fe3c5`); 3 -> 4 **a teleport to his bed** (`NpcCommon.bedId`
  `+0x48`'s transform; none: on to 4); 4 a teleport to a position of a component the worker ctx points to at `+0xb0`
  (`+0x5d8`, when its byte `+0x65a` has bit 2; not identified), then back to 0 (without that position: one step more,
  then back to 0, or in InsideWater a call of `0x5fbe20` on his entity, not identified).
  Every teleport is the engine's (`0x1ed610`: a Teleport component op, hash `0x23384d40`, with the ground search), so his
  `TeleportCount` counts it. `unstuckTries` goes back to 0 only when a walk reaches its target (walker status 8): the
  steps carry over from one walk to the next.
- **So:** a walk that cannot reach its point (a cellar, a spot behind a wall or on another floor) makes no headway, and
  within a few seconds he is teleported home, then to his bed. `HoldAt` sends the GoTo again every 4 s while he stands off
  the spot, so every new walk of an unreachable spot continues the steps; his kiln.routines hold (Idle at decisions) does
  not touch any of it. The same hits a follower (Follow's catch-up then brings him back) and a villager the game itself
  sends somewhere.
- **Client 26430625:** the same code at `0x44d7a0` (the 0.25 s compare at `0x44ddc8`, `unstuckTries` `+0x68f`, four calls
  of its teleport `0x44fd60`), so a solo or hosted world does the same.
- **Fix (0.2.0-dev.32, managed/services/Kiln.Creatures/VillagerHolds.cs):** at each look at a hold (once a second) Kiln
  reads `TeleportCount.counter`; a change that moved him at least 4 m and off his spot posts `VillagerHoldMovedEvent`
  (`Home` when he is within 4 m of his home) and, unless a handler says no, Kiln's own engine teleport takes him back to
  the spot (at most once every 10 s); where it lands counts as the spot, so no new walk feeds the steps. Without a
  readable counter, a jump of more than 12 m between two looks counts. Since fix-hold-walk (0.2.0-dev.32) the second of
  the step's teleports since he last stood on his spot counts too when each moved him less than 4 m: for a spot near
  his home, step 2's "home" is where he stands already, so before that he stood at home for the whole hold, no event.
  **Not the unstuck step: a spot with no path node near it [lab].** The INT3g lab's held villager idle at home 7 m from
  his spot (0.2.0-dev.32) was its set-up: in a new world (3806, 835, 1504) is about 46 m above a steep slope (ground
  ~789 there), so the summoned villager fell to the ground and the spot (his home + 5, 0, +5) hung 46 m up in the air.
  fix-hold-walk's lab replayed it: every GoTo Kiln sent (1 + one every 4 s) took him into Roam for about a second and
  the walk ended where he stood (the nearest node), `TeleportCount` never changed (no unstuck step: a walk that arrives
  resets it), so no event in that build. On the ground beside him the same villager walked 8.1 m to a spot the game's
  path search reaches, in 4 s, and stayed (out/fix-hold-walk/lab/run1). Since 0.2.0-dev.32.2, Kiln observes the failed
  walks too: three consecutive attempts, each observed for at least 4 s, ending Idle or DecideTask still off the spot
  and less than 1 m from their starts, post `VillagerHoldUnreachableEvent` once for that spot. One ground ray after
  the stalls supplies a reason (`NoGround`, `InsideGround`, or `NoPath` as the fallback; no separate path query or
  helper spawn). The hold stays and the mod decides what to do; reaching the spot or changing it arms the event again
  (npcs.md "A spot he cannot reach").

**FinishTask's teleport (the same reading).** `ActiveNpcStateSaved.teleportPositionAfterFinishing` (`+0x18`, a
`WorldPosition`) is written by the Sleep state alone (`0x1fe02d`: where he stood when he got into bed, before the teleport
into it, `0x1f7580`) and read by the FinishTask state (17, handler `0x1fc3e0`): when its sequence is over and the field is
set, a teleport there (`0x1f7470`) and the field cleared; previous state Sitting then goes on in Roam, else FinishState.
The game's transition table (runtime-initialized in `0x1f86b0`, at `0x14c6420`, two bytes per state: success, failure)
sends Sleep, Sitting and Interacting to FinishTask, FinishTask to DecideTask. A GoTo that takes a villager out of bed
(Kiln's wake of a sleeper) goes through Sleep's exit, which re-rolls his sleep and wake hours and leaves the field set, so
the next sit, inspect or sleep he finishes teleports him back to that bedside. Not changed by Kiln (no hold sits or
sleeps); a mod that wakes villagers should know it.

**Why a follower woken in his bed stood on it (0.2.0-dev.32.3, Living Legends #48) [dis].** Sleep's handler (state 8,
`0x1fdc40`, from the dispatch table at `0x1efb1c`): enter and update set bit `0x800` of a word at `+0xbf8` of the record at
ctx `+0x210`; update checks the sleep window (`0x1ecf40`) and, outside it, sets NpcCommon's forced-window bit and calls
FinishState(0) (`0x1fde3e`); inside it, with a bed (NpcCommon.bedId `+0x48`), it keeps where he stands in
`teleportPositionAfterFinishing` when that is zero (`0x1fe02d`) and teleports him onto the bed's sleep slot (`0x1f7580`:
the bed entity's transform composed with a slot offset, the Teleport component op or `0x1ed350`). Exit (phase 2,
`0x1fdcc8`) only rolls new sleep and wake hours (template `+0xa8/+0xac`, `+0xb0/+0xb4` into NpcCommon `+0x50/+0x54`).
The game's transition table (emulated from `0x1f8807`): Sleep goes to FinishTask on success and failure, FinishTask to
DecideTask, Roam to Idle, WaitingCloseToPlayer to Roam on success. So a GoTo (SetState(Roam) inside ProcessCommands)
leaves him where Sleep put him, on the bed, with the bedside still in the field; FinishTask is the game's only way off the
slot (its update `0x1fc3e0`: the sequence through `0x1ead80` on the ctx `+0x210` record, then the teleport `0x1f7470` to the
field and the field cleared, then FinishState(0)). Since 0.2.0-dev.32.3 a Follow's hold (KILN_ROUTINES_HOLD_GET_UP) calls
the game's FinishState for a held villager in Sleep at the interrupt pass's SleepCheck (reached in Sleep: the pass returns
early only in Start, InsideWater, WaitingCloseToPlayer, AvoidWater or on a water, talk or cursor change), and the Follow
sends nothing while he is in Sleep or FinishTask. Why he could not walk from the slot (no path from it, or the `0x800`
pose bit) was not settled statically; FinishTask's teleport takes him off it either way. Not seen in a game yet.

**Why a follower walked toward home when the player was out of reach (0.2.0-dev.32.3, Living Legends #50) [dis].** Roam
(state 7, `0x1fd460`): enter and update share one path. When NpcCommon.currentTargetPosition (`+0x64`, float3, reflection
name `currentTargetPosition`) is (0, 0, 0) (the compare `0x47680` with a small tolerance), `0x1ec460` picks a random point
around the context's copy of his home (worker ctx `+0x14`) within his roaming range and writes it there; then the walk
step `0x1ee250` copies the target into the walker every update and reads its status: 8 arrived (FinishState(0), Roam to
Idle), 10 (and 9 the first time, which also sets NpcCommon `+0x68c`) **writes (0, 0, 0) into the target and keeps Roam**
(`0x1ee45c`, `0x1ee49c`), 9 again and the others fail (FinishState(1)). Exit (phase 2) writes (0, 0, 0) too. ProcessCommands' GoTo calls SetState(Roam) **before** it
writes the target (`0x1f347a`, then `+0x64` at `0x1f353c`), so Roam's enter runs with the target the last exit cleared and
picks a point around home, which the command then overwrites. So a GoTo to a point with no path (a bridge, a ladder, a
platform) ends in a cleared target, and Roam's next update sends him to a random point around home: Marshall's "walks
about 12 m toward home". The game also enters Roam by itself after WaitingCloseToPlayer (a player talking: its success
transition), after a seat (FinishTask `0x1fc620`) and after the way home (`0x1fe7c3`), each with a cleared target: a random
walk around home, the pacing near a standing player. Idle (state 3, inline in the dispatch at `0x1ef68d`) only counts
down a random duration (template `+0x48..+0x50`) and finishes to DecideTask. Since 0.2.0-dev.32.3 a Follow's hold
(KILN_ROUTINES_HOLD_NO_ROAM) turns a SetState(Roam) outside a command into SetState(Idle) and, at the interrupt pass's
SleepCheck (before Roam's update), a Roam with a cleared target into Idle; Kiln's Follow teleports a follower who made no
headway for 6 s toward a target beyond his start distance. Not seen in a game yet.

**The game's base adoption: why a follower's home moved inside a base (0.2.0-dev.32.3, lane lv-follow; Living Legends
#51) [dis].** In the worker's player-near branch, before the interrupt pass and the state machine, `0x1f55f0` runs every
update: it returns in Start; clears ActiveNpcStateSaved `+0xd` (`wasSleeping`, which Sleep's update sets); then, with a nonzero home,
**when he stands more than 150 m from his home** (squared distance against 22500.0 at `0xbe8b3c`) **and inside a player
base** (`0x208560` -> `0x208c60`: the first base whose box, `+0x120..+0x134` of a 0x130-byte entry, and then one of its
sub-boxes contain the position; status 0 found, 0x1f none), **it writes his position into spawnPosition** (`0x1f5908`,
through the tracked getter `0x1ef500`). Then it clears NpcCommon.bedId when `0x6451f0` says that entity is not there (not
identified further). The client 26430625 has the same function at `0x458e90` (the compare at `0x45915f`, 22500.0 at
`0x13d5294`; same layout), so a solo or hosted world does the same. Consequences:
- a vanilla villager never meets it: his 51 m leash takes him home long before 150 m; a Kiln follower or waiter (wider
  leash) does, at the first update with a player near after he is in a base more than 150 m from home, **whether he walked
  in or a teleport put him there** (Cade beside the player at a Flame Altar; Braelyn at her own base's edge, 46 m from
  her real home, so her home had moved once before, somewhere out of the desert trip); in the open (RR1) nothing moves;
- it fires **again at every update** while he stays there: a put-back is overwritten at once (R5: `Villager.SetHome`
  answered OK and the bed request still measured from the altar; a Reset to the far home, whose deferred teleport lands
  after Start has ended, was overwritten 3 s later because the rule skips only Start);
- while a Follow or HoldAt runs, Kiln's wider bed radius keeps the bed; it goes when that ends (the layer off, the bed
  beyond 50 m of the new home), or when a HoldAt at the new home needs no wider leash (a "Wait here" 1 s bed loss).
**Kept since 0.2.0-dev.32.3** (KILN_ROUTINES_HOLD_KEEP_HOME, sigdb feature `routines.keep_home`). ActiveNpcStateSaved is
worker ctx `+0x1e0` with its write tracker at `+0x208` (the record's bookkeeping words between, as for the dynamic and
common records): `@routines/SavedRecord` captures it at ProcessCommands' Reset (the tracker read at `0x1f35fe`, the store
`mov rax,[rdi+0x1e0]; movss [rax],xmm6..` at `0x1f365d`) and at the adoption itself (`lea rcx,[rbx+0x1e0]` at `0x1f58d7`
before the getter `0x1ef500`, which marks through `[rcx+0x28]`); both resolve to `0x1e0` on the server and on the client
(offline, `tools/sigport/sigdb_check.py`; static on both records). kiln.routines takes the home at the start of a held
villager's worker call (the record must be the ActiveNpcStateSaved kiln.world names, 48 B with `spawnPosition` at 0 in the
reflection), and when the adoption moved it in this update writes it back on return from `0x1f55f0` / `0x458e90`, before the interrupt pass and every state-machine path,
through the tracker. The interrupt pass can return before SleepCheck (water, dialogue, the build cursor), but its caller
still runs the FSM and leash, so SleepCheck or worker return would be too late. The adoption's post-write calls
(`0x1f72a0` / `0x45b820`, `0x1f1120` / `0x454310`) do not read spawnPosition; all subsequent readers see the restored home. A Reset taken in the update stays; a
home written between updates (Villager.SetHome) is the next update's and is kept. Follow, HoldAt and Stay ask for it by
default (Stay with KILN_ROUTINES_HOLD_PASSIVE, a hold that decides nothing); after the hold a tail keeps the home until an
update with a player near leaves it alone, so the game's way home (measured from the real home) takes him there instead of
the adoption pre-empting it. Not seen in a game yet.

**The biome map** `keen::BiomeMapResource` (type `0x6287e034`, `509feadb…`): `keen::Biome` values from the client's
reflection: Default 0, Grassland 1, Desert 2, Wetland 3, Steppes 4, Deepforest 5, ColdHeights 6, TallTrees 7,
AncientLand 8 (nine; the map has eight). The resource as kiln.assets reads it on the server (lab, 0.2.0-dev.31.33):
1,638,428 bytes; header `00000000 00000000 00050000 00050000 08000000 08000000 00001900`: origin (0, 0), 1280 x 1280
cells, **8 as a u32** (whole metres per cell; read as a float it is a denormal that the game's FPU mode turns into 0),
then the BlobArray (offset 8 from its own field, so the cells start at 28; 1,638,400 of them). Kiln's `Biomes.At` reads
cells row by row along Z, each row along X, from the origin (`mods/tests/ll-api-test` writes the map and the biome at
the lab base).

**The HUD's experience line** (client 26430625): `keen::ds::FbUiLocaHudXpSources` has a text for `xpSourceQuest`,
`xpSourceCombat`, `xpSourceLore`, `xpSourceExploration`, `xpSourceMining` and `xpSourceItemSet`, and none for None: a
grant with `ExperienceSource.Quest` has a label (Kiln.Quests' xp rewards use it). Producers of `XPGainedEvent`
(`0x5d5171db`, 24 B: player `+8`, amount `+0xc`, source `+0x10`) on the client include combat (source 4, `0x3322e6`) and
mining (5, `0x495ecd`). Why Living Legends' quest grant of 50 showed no line in a solo world was not settled
statically; the two leads are a grant made while the NPC's dialogue screen is open (the reward runs at the dialogue
line's action) and the hosted world's own event path. A client look settles it.

## 19. Level, players and the absolute numbers (0.2.0-dev.32.17; servers 26430253, 27054986, 27094742) **[dis]**

Static reading (capstone) of the three server exes in sfi/out/binaries for Kiln.Admin's `creature_stats`
(mods/Kiln.Admin/Ops.CreatureStats.cs); nothing was run for it. The functions are the same instructions on all three
(only jump-table and call addresses move); the four clients have them too (the two probes of creatures.stats below match
there). All arithmetic is float32 in this order, and
"int" is `cvttss2si` (truncation; out of range gives `0x8000000000000000`).

**enemy_scaling** (27054986 `0x131a20`; §1.5's program #37) for a creature with `EnemyScaling`:
- players = max(the creature's player count (ServerPlayers), `playerCountScaling.minPlayerCount`, 1).
- health factor = `enemyLevelScaling.healthScaleFactor`, times `(players - 1) x playerCountScaling.healthScaling + 1`
  when `scaleHealth`. `Health_Max_Base` = MaxHealth(Level, that factor).
- `DamageMod_Multiplier` (`0x91E2FBBF`) = the world's damage factor (`enemyDamageFactor`, `bossDamageFactor` for a template
  with `Boss`), times `(players - 1) x playerCountScaling.damageScaling + 1` when `scaleDamage`. The attribute's formula
  makes `DamageMod = DamageMod_Base x DamageMod_Multiplier + DamageMod_Adder` (slots `dataStorage[0..3]` = DamageMod,
  _Base, _Multiplier, _Adder). Armour is not scaled here.
- Level: the Level attribute and native layers.cpp keep it in [1, `Level_Max`].

`EnemyScaling` layout: updateInterval `+0`; playerCountScaling `+8` {scaleHealth `+8`, scaleDamage `+9`, scaleStamina
`+10`, healthScaling `+12`, damageScaling `+16`, staminaScaling `+20`, allowDownScaling `+24`, minPlayerCount `+25`};
enemyLevelScaling `+28` {healthScaleFactor `+28`, staminaScaleFactor `+32`}.

**MaxHealth** (27054986 `0x9476b0`, 27094742 `0x947c40`, 26430253 `0x9363b0`), L = the level:
```
power  = int(genericWeaponSeed x powerCreepWeapon x L + genericWeaponSeed)
health = (1 + baseCritChance x critBonus) x power x (L x 0.01 + 1)^4 x epicWeaponBonus x worldHealthFactor
         x (L / playerLevelMax x (htkEndPve - htkStartPve) + htkStartPve) x factor
MaxHealth = max(1, int(health))
```
worldHealthFactor is the world setting `enemyHealthFactor` (`bossHealthFactor` for a boss). The `0.01` is in the code, not
the data: an f32 in `.rdata` that `movss xmm2, [rip+...]` loads (27054986 `0x94772f`) and the four growth terms multiply
L by. sigdb `creatures/HealthGrowthPerLevel` captures its address from that load (probe `@creatures/MaxHealth.growth`,
sigdb/symbols/server.d/creature-stats.json), and kiln.creatures reads the float there (since 0.2.0-dev.32.17). With the balancing table below and the Vukah's healthScaleFactor 1.2 this gives 119, 417, 511 and
1031 at levels 1, 10, 12 and 20, the numbers seen in labs (§1.5, §11).

**A hit's damage** (27054986 `0x92f9f0`, 27094742 `0x92ff80`, 26430253 `0x91e710`), called by the damage distribution's
applier (26430253 `0x190e50`) with the attacker's Level and DamageMod; `0x936040` then multiplies the total by the
distribution's shares:
```
playerHealth = playerHealthPerAP x (L x 3) x flameLevelMax / playerLevelMax + playerBaseHealth
hitsToKill   = htkStartEvp - (htkStartEvp - htkEndEvp) x (L / playerLevelMax)
hit          = int(|playerHealth / hitsToKill x expectedBaseDamageFactor x DamageMod|)
```
The `3` (a player's attribute points per level) is in the code too: an f32 in `.rdata` that `mulss xmm0, [rip+...]` multiplies
L by (27054986 `0x92fa2f`); sigdb `creatures/AttributePointsPerLevel` captures its address (probe
`@creatures/AttackDamage.points`) and kiln.creatures reads it. The function switches on a byte first and
gives 0 for the values 7 and 12; that byte looks like the attacker's faction (Player, FarmAnimal) but is not confirmed,
so `creature_stats` does not apply it. Not settled: how the attack's own `FloatImpactConfig` (17.5 for the Vukah swing,
§3.2) enters, and the defender's side (armour, susceptibilities, block, crit; docs/re/combat.md).

**BalancingTable** (the world's `keen::BalancingTable`, the same layout on 26430253 and 27054986): genericWeaponSeed
`+0`, flameLevelMax `+4`, playerLevelMax `+0xc`, critBonus `+0x20`, baseCritChance `+0x24`, powerCreepWeapon `+0x28`,
htkStartPve `+0x2c`, htkEndPve `+0x30`, playerBaseHealth `+0x38`, playerHealthPerAP `+0x3c`, htkStartEvp `+0x6c`,
htkEndEvp `+0x70`, epicWeaponBonus `+0x7c`, expectedBaseDamageFactor `+0xc8`. Values seen on these builds: seed 10,
creep 0.15, critBonus 0.8, baseCritChance 0.1, epic 1.6, htkStartPve 5, htkEndPve 10, playerLevelMax 100,
playerBaseHealth 100, playerHealthPerAP 50, flameLevelMax 20, htkStartEvp 5, htkEndEvp 3, expectedBaseDamageFactor 2.5.
`creature_stats` reads them from kiln.gamedata by these names at run time, never from these numbers, and the two values of
the code from kiln.creatures (sigdb creatures.stats: the f32 at each captured address, on all 7 builds 0.01 and 3). On a
build where a probe does not match or a value does not read as a finite number above 0, creatures.stats is off with the
reason and so is `creature_stats`; there is no copy in Kiln to fall back to. A build whose code changes needs the probes
ported like any sigdb name (native/services/creatures/tests/creature_stats_sigdb_test.py checks them).

## 20. Tamed animals: needs, feeders, beds (0.2.0-dev.32.37, kiln#257; server 27235125 `41bef056`) **[dis] [refl] [data]**

What `Animals` (Kiln.Creatures, [animals.md](../kiln/services/animals.md)) reads and writes. Static reading only: Ghidra
12.1.2 headless decompiles (no auto-analysis) of the program updates `tools/typegen/catalog.py` finds by their
descriptors; layouts from the build's reflection. Lane notes and decompiles: `dev32/out/animals-api-257/re/`.

| Program | S RVA (27235125) | Role |
|---|---|---|
| `animal_behavior` | `0x4d310` (worker `0x4d0a0`) | the state machine (16 `keen::animal::State`s), bed search, needs Sleep/Shelter; pauses when no player is within 150 m (`NpcCommon.closestPlayerDistance`) |
| `animal_food_consumption` | `0x4d940` | feeder search (range then path queries), meals, need Food; runs without a player |
| `animal_target` | `0x4f000` | per bed/feeder: `isAvailable` (not in water), and the link's upkeep |
| `check_animal_bed_is_reachable` | `0x4f6a0` | a path from the animal to its new bed; on failure drops the bed |
| `animal_to_network` | `0x4f2b0` | `AnimalSaved.needs` to `NetworkAnimal.needs` (the icons) |

Helpers: FindBed step `0x48fb0`, target range query and pick `0x49830`, feeder range query `0x49460`, feeder path query
`0x52f10`, target free test `0x4ac40`, SetState `0x4c9f0`, the sleep task `0x51360`, the step's needs upkeep `0x4be80`.

- **Pick-up and put-down.** A tamed animal is a placeable item (BuildTools: `Animal_Pet_Cat_01_Black` "Captain
  Whiskers", `Animal_Farming_Goat`...); the farm transformer gives it `DismantleOverride`. Picking it up is the building
  dismantle, putting it down places a new entity from the template: fresh `DynamicAnimal` and `NpcCommon`,
  `AnimalSaved.spawnPosition` = the place, every link of the old entity gone with it.
- **Needs** (`AnimalSaved.needs`, saved; bits of `keen::animal::Needs`: Shelter 0, Sleep 1, Food 2; a set bit is an
  unmet need). Food: set when a meal is due (`lastFoodConsumptionTime` + the template's hunger time) and no feeder in
  `foodTargets` gave food, or when there is none; cleared by a meal. Sleep: set when the bed search found none (the
  sleep task). Shelter: set when the animal has no live bed, else from its sheltered state while in it (`0x4be80`).
- **Feeders** (`DynamicAnimal.hungerState`): `foodTargets[8]` are filled by a range query around the animal for
  entities with `AnimalTarget` (template `setup.isFood`), the animal's kind (below) and an inventory slot with an item,
  then each is checked by a path query and cleared when no path is found. A meal takes from the first feeder with food
  (no walk). The search is started every 256 frames (an entity-staggered frame test, `0x6a1950(ctx, 7)`) **only when
  neither query's status is 2** (`AnimalQueryStatus`: Idle 0, Requested 1, WaitForResult 2, Canceled 3): a query that
  never answers blocks every later search, and the animal stays hungry beside a full feeder until it is a new entity.
  Status 3 with a query id makes the game cancel the query (`0x1405ff9d0` / `0x1405ff950`) and clear the id; status 2
  with no id makes it ask a new range query at the next step. `Animals.Reset` uses exactly these two.
- **The bed link** has two ends: the animal's `NpcCommon.bedId` (+0x48) and the bed's `DynamicAnimalTarget.associatedAnimal`.
  `animal_target` clears `associatedAnimal` each step unless the bed `isAvailable`, the animal exists and is not dead,
  and (bed) its `bedId` is this bed, (feeder) its `currentTargetId` is this feeder (an actor state flag `0x24` keeps it
  too). `NpcCommon` is not saved, so every load rebuilds the link by a search.
- **The bed search** (`0x49830`, from the step's upkeep when the animal has no live bed, `nextSearchBedTime` passed and
  it is not asleep, and from the sleep task when `bedSearched` is 0): a range query centred on the **home**
  (`AnimalSaved.spawnPosition`) with radius `Animal.searchTargetSetup.bedRadius` (sleep) or `.targetRadius` (others);
  candidates must serve the kind, be free (`associatedAnimal` 0, dead or the animal itself, and `isAvailable`), lie
  within the radius of the home, not be `previousTargetId`, and not be in `unreachableBeds` with a check less than 30 s
  old (`0x6fc23ac01` ns); the nearest to the animal wins. Found: `bedSearched` = 1, `bedId` = it, and
  `CheckAnimalBedIsReachable` is added; its path check failing records the bed in `unreachableBeds` (4 entries, oldest
  replaced), sets `bedId` = 0 and `nextSearchBedTime` = now + 5 s. The search's range query id is `NpcCommon.queryId`
  (+0x38): asked when it is 0, then polled at each search; with results it is cancelled and cleared (found or not), but
  **a poll with no results returns "none" and keeps the id**, so every later search polls the same query again and asks
  no new one. If that query never gets results (a search at a load or a fast travel before the beds were there), the
  animal stays bedless until it is a new entity. `Animals.Reset` hands the id to the game's own cancel (below) before
  the search forgets it, and clears `previousTargetId`, which the next search skips.
- **Range queries** (the query system `*(world + 8)`; review of kiln#257, 2026-12-11). A request (`0x5ff7c0`, command
  9) takes an id from a counter and is refused (id 0) past 2048 in flight; the table that keeps them (`0x62eb50`
  inserts: a 0x470-byte slot per query, keyed by id, with the owning entity at +4) holds **at most 2048 live queries
  for the world** (`+0x1fc` counts them). Poll (`0x5ffd90`, command 10: the query's centre again) and results
  (`0x657f70`: found only when the slot's +0x34 says ready) leave it there; only the cancel (`0x5ff9d0`, command 11,
  then `0x643170` removes the slot by id) or the owner's destruction (`0x65adc0`, the entity destroy path: every field
  the reflection marks as a range query is cancelled, then every slot whose owner is the entity is removed) frees it.
  No expiry. So a query id cleared without the cancel holds a place in the world's 2048 for as long as the animal
  lives. The cancel's arguments are the query system, the **entity being updated** (`0x65f4b0` reads the current
  entity's id from the program context) and the id: the feeder search's cancel of `foodSourceQueryInfo` and the bed
  search's cancel of `NpcCommon.queryId` are the same call for the same animal. `Animals.Reset` uses that: once the
  feeder search's slot is free (no id, status not 2) it writes the bed query's id there with status 3, the food
  program cancels it at its next step, and only then the search forgets it (`queryId` = 0, if still that id).
- **The food program's order each step** (`0x4d940`): the 256-frame trigger first (status 2 when neither status is 2),
  then a failed check (`0x179600`) sets both to 3, then the feeder query step (`0x49460`: status 3 with an id: cancel,
  clear; status 2 without an id: request; with an id: results or poll), and status 0 after it ends; then the path step
  (`0x52f10`: status 3 with an id: path cancel `0x5ff950`, clear; the path status stays 3, a resting state). The
  trigger can therefore write 2 over a 3 a mod wrote in the same step: Reset checks and cancels again.
- **Base membership** (`register_animal_in_base_server` `0x4fad0`): about every 32 steps (staggered, `0x6a1950(ctx, 5)`)
  each tamed animal is registered with the base its position lies in (`0x20e190`: the base lookup by position
  `0x20c7c0`, then a map entity -> (base index, baby, kind) in the base system), or unregistered when dead (`0x20f720`).
  So an animal belongs to the base it stands in: `Bases.Of(entity)` makes the same lookup.
- **Kinds** (`AnimalTarget.types`, `keen::animal::TypeMask` over `keen::animal::Type`: None 0, Fish, FarmAnimal 2,
  Bunny, Catdeer, Goat, SandDigger, Turkey, Yak, Capybara 9, Pet 10, Cat, Dog, Panda 13). A target serves an animal of
  kind k when its mask is 0, has bit k, has bit 2 and 2 <= k <= 9, or has bit 10 and k > 9 (the same test in the feeder
  and the bed search).

**Lab** (`mods/tests/animals-lab/run.sh`, server 27235125, a lab bot standing beside two spawned cats, two pillows and a
bowl; 38/38): with the player near, the game's bed search runs (it picks a pillow; its path check to a freshly spawned
pillow sometimes fails and records it unreachable, then a later search links it), the feeder search finds the filled
bowl, AssignBed's links hold for 300 steps with the behaviour running. A feeder query id the table does not know, with
status 2, stays stuck (no new search for 600 steps) until AutoRepair resets the animal; a bed query id it does not know
keeps the cat bedless beside a free pillow for 600 steps, and after Reset (5 writes: searches, links, the hand-off, the
forget, the new feeder search) the game's search links the pillow within the same few steps. The server stepped at
30 to 60 steps a second under load.
**Not seen yet:** what makes a query never answer in a player's world (unloaded chunks around a fast travel are the
likely cause); the lab makes the stuck states with a query id the table does not know.

### Feeder inventory at meal time

Static trace of server 27410843 (`8fbc801b`, RVAs). The `animal_food_consumption` descriptor at `0x13650b0`
(contract `0x306a1c2b`) points to `0x4d990`. Its range query helper `0x494b0` checks `AnimalTarget.setup.isFood`,
the kind mask and a nonzero inventory ID. The program has no `ItemCollectionComponent` accessor.

- The call at `0x4dc86` passes a feeder from `foodTargets` to `0x47a30`. It scans the eight 12-byte `Inventory.slots`
  in order (`0x47a91`), stops at the first nonzero ID and requests one of that ID via `0x1b3fe0` →
  `items/InventoryRemoveItems` (`0x1b4010`). The slot helper `0x1b42f0` matches the ID. Available quantity
  (`0x94be70`) is the stack count, or one for a stack with an item entity (`pide`). An error or a nonzero
  remainder triggers rollback. Success commits and clears the Food need (`0x4defe`).
- `items/InventoryCommit` (`0x1b2ae0`) looks up the operation's ID via `items/ItemRegistryFind`
  (`0x1b2be9` → `0x94ceb0`, map at `g38_items::ItemRegistry + 0x38`). When a take empties a stack with an
  item entity, cleanup can test `ItemInfo.flags & 4` (`IsContainer`, `0x1b2cbe`). The inventory empty-state
  update (`0x1b2f6f` → `0x93de00`) checks remaining stacks for nonzero count and ID and a map hit
  (`0x93dfd0`–`0x93dff5`). Neither lookup selects a food.
  No meal-time comparison with a collection item or category, food tag, nutrition or durability was found.

The server archive (game 1326332) has nine feeder templates with an explicit item, including
`Animal_Feeding_Feeder_Cat` → `Material_T2_Cat_Feeding` (1175242603). `Animal_Feeding_Feeder_Piglet` has
`itemId = 0` and `collectionCategoryId = 1608474576`. Only `Material_T2_Piglet_Feeding_CozyWinter_DLC`
(1140666474) lists that category in `ItemInfo.collectionInfo.categories` on this build. The six beds and 62
other non-feeder `AnimalTarget` templates in this archive have no collection.

## 15. Circling (0.2.0-dev.33.42; server 27410843) [dis] [data] [refl]

The enemy state machine's state 26 (`Circling`) is what kiln.creatures' circle orders steer.

- **Data.** `DynamicEnemy01BehaviorState.circlingData` (offset 496): `state` (`CirclingState`: MoveIntoRange 0,
  MoveToTargetAngle 1, MoveContinuously 2), `targetAngle`, `centerPosition` (WorldPosition), `radius`, `direction` (Left 0,
  Right 1), `nextDirectionChangeTime`, `centerHeightOffset`. The template's `Enemy01BehaviorState.circlingSetup`:
  `initialRadius`, `initialHeightOffset`, `useOuterCircleAsCombatPosition`, `initialDirection`, `changeDirection`. Field
  paths and enum values read from the reflection of server 27410843 and client 27410447 (same offsets).
- **Young Dragon** (`Enemy_Boss_Fog_Dragon`, `2a96cb70-4c58-42d9-82b1-2b3163ca0502`): radius 50 m, 75 m up, Right,
  `useOuterCircleAsCombatPosition`; features Move, Combat, Circling. Its arsenal phases set radius 5 or 70 and height 0.
- **Who writes what.** The Start state (`0x125610`) is the only writer of `centerPosition`. Entering Circling
  (`0x13d22c`) writes `direction`, `targetAngle` and `state` and only reads centre, radius and height. The Circling step
  (`0x134ba0`) returns for a flyer without the `Flying` actor flag; in states 1 and 2 it takes centre + radius at the
  current angle each step (no division by the radius, so a radius of 0 is a point).
- **Take-off.** Entering Circling also calls `0x12d7e0`, which sends the creature `keen::ecs::StartFlyingEvent` (16 bytes:
  `timeStamp`, `targetId` at 8) when it is a flyer that doesn't fly; the flying step takes it in `FlyingState` NotFlying
  ([flight-water.md](flight-water.md)). Nothing sends it again: a flyer put into Circling on the ground without it stays there.
- **Who enters it.** The behaviour update (`0x137450`, every step in every state) raises `IsReadyForCircling` when the
  Circling feature is on (and, for a flyer, when it is in the air); Idle + IsReadyForCircling leads to Circling. The ways
  out of Circling in the table: death, TargetSelected (Combat), IsFinished (Idle), a noise, an interaction, WantsToFlee,
  falling, a hit, landing, a marker, a stun. No leash, guard or roaming. `HandleCondition` (`0x12e490`) lets a
  transition into Combat pass only with the Combat feature (bit 12), ReturnHome with 0x400, FleeHome with 0x800,
  Investigate with 0x4000000, Stunned with 0x1000000.
- **SetState** (`0x12ced0`) does more than write `state`: the old state's exit, `stateChangeTime` = now, `targetCounter`
  = 0, the path walker's reset, the new state's enter, the new state's bit in `executedStates`. `targetCounter` matters:
  `0x136bb0` raises TargetSelected or TargetLost only when SelectedTargets' change counter (+0x80) differs from it, so once
  per change of the target. A creature whose TargetSelected was refused never gets it again until its target or its state
  changes.
- **Combat's exit** sets `combatData.state` None, `selectedAttackIndex` 0xff and `isTargetReachable` 1; of the combat states
  only Block (4) has an exit of its own (it stops its clip). Circling's exit does nothing.
- **So a circle order** writes centre (and radius, height, direction when given) each Pre, sets state Circling and
  `MoveContinuously` from a calm state (MoveIntoRange keeps a target it computed once), and holds fire by switching the
  creature's Combat feature off. With each state it writes, it also writes what SetState and Combat's exit leave (above),
  and it sends the take-off itself. The path walker's request needs no reset: the behaviour update clears it every step.
  Not run in a game.


# Spells, abilities, skills, buffs and animations: engine evidence (svn 1285601)

Builds: dedicated server Steam 26404334 / svn 1285601 (`enshrouded_server.exe` sha256 `c5c9fe50…`), client Steam
26404966 (`enshrouded.exe` sha256 `ce6fdba6…`), image base `0x140000000`, RVAs below (server unless marked "client").
Sources: EMF 0.3.3 docs (MIT: `ENGINE_MAP.md`, `engine_parts/plumbing.md` §5, `combat.md` §2/§5, `ecs_programs.md`);
the game's own reflection and resources read offline with `tools/kfc` (Kiln, MIT; the client exe's 12,658 types);
Ghidra 12.1.2 headless decompiles (no auto-analysis) and capstone; the lab `abilities` (a copied world, no
player, port 26085) with a probe mod; runtime notes from the creatures-research worker. From kfc-parser (GPL-3) only one
documented fact was used: an Impact program has code, shutdown code and data. Its code was not read.

Evidence tags (all but `[hyp]` count as proven):
- **[dis]** disassembly/decompile;
- **[refl]** game reflection;
- **[data]** decoded game resources;
- **[rt]** our lab;
- **[peer-rt]** creatures-research's lab;
- **[emf]** EMF statement, not re-checked;
- **[hyp]** hypothesis.

## Short answers
- **Everything is data plus one VM.** Spells, weapon attacks, abilities, perks, buffs, skill-tree nodes and enemy
  attacks are all built from the same three things:
  1. **actor sequences** (`keen::actor::ActorSequenceResource`): timed events. The animation state, VFX/SFX, the
     spawn of a projectile or impact, cost payment, ability locks, buffs, impulses.
  2. **entity templates** (`keen::ecs::TemplateResource`): projectiles and AoE volumes with an `ecs::Impact` component.
  3. **Impact programs** (`keen::ImpactProgram`): u32 bytecode on a 30-opcode stack VM that calls 108 C++ natives
     (ApplyDamage, ApplyBuff, SpawnEntity, …).

  Every binding passes **typed config values** (`keen::impact::Configurations`) into the program's variables by
  config id. So almost every number (damage, mana cost, radius, duration, buff, spawned template) is a config value or
  a field, not bytecode. **[refl] [data] [dis]**
- **The server runs it all.** The Impact VM, hits, costs and buffs run in the server world. The dedicated server has
  every gameplay resource **byte-identical** to the client, including all 5,461 animation clips and 278 animation
  graphs. It lacks only VFX, sound, render models and UI textures. **[data] [rt]**
- **Clients render from their own copies.** They see templates by GUID, animation states by id, buffs by id, and their
  own tooltips (`uiValues`). Server-only number changes work with vanilla clients; their tooltips and local
  prediction show vanilla.
- **All 571 programs disassemble cleanly.** With the opcode table recovered from the interpreter, every program decodes
  with 0 unknown opcodes, and all calls resolve to the 108 registered natives. **[dis] [data]**
- **Every ability resource re-encodes byte for byte** with `tools/kfc` (decode → encode): programs, sequences, templates,
  items, perks, the buff and skill collections, the registries. **[data]**
- **New natives can be registered.** `registerNative` inserts into or overwrites a hash map that has room (107 of 256
  slots used at run time). Programs reach a native only through its name hash, so a new native needs bytecode that
  calls it. **[dis] [rt]**
- **No player cooldown system exists.** "Cooldowns" are sequence timing (ability masks re-enabled at set times) plus
  costs (mana, stamina, special-ability charge, item charges). Only enemies have `enemy01::AttackCooldownGroup`.
  **[refl]**

## 1. How behaviour is bound: program + configs

| Binder | Program field | Values field | Where | Tag |
|---|---|---|---|---|
| entity template (projectile, AoE, zone) | `ecs::Impact` (24 B: `program` ObjectReference, `programId`, `impactId`) | `ecs::ImpactConfiguration` (72 B: `configValues`, `damageDistribution` + `IsSet`) | template components | [refl] [data] |
| item | `ItemInfo.equipment.program` (+0x104+0x34), `equipment.impactEntity` (template, +0x24) | `ItemInfo.impactValues` (+0x5F8), `damageSetup` (+0x67C), `perkReferences` (+0x608) | ItemInfo (2088 B) | [refl] |
| sequence event `actor::SpawnImpact` (488 B) | `impact` (+0x148) | `impactValues` (+0x1D4), `damageDistribution` (+0x168), `colliderData` | ActorSequenceResource | [refl] [data] |
| perk `keen::Perk` (204 B, 365 resources) | `impact` (+0x30) | `impactValues` (+0x4C), `damageModifier` (+0x5C), `perkArmorSetup`; `simpleAttributeBuff` | Perk | [refl] [data] |
| buff `keen::BuffType` (184 B, 274 in one `BuffTypeCollectionResource`) | `impact` (+0x4C) | `impactValues` (+0x60), `defaultLifeTime`, `slot`, `applyType`, `factionExcludeMask` | collection 02022e86-… | [refl] [data] |
| skill node `keen::SkillTreeNode` (140 B, 243 in one `SkillTreeResource`) | `impactReference` (+0x4C) | `configValues` (+0x64), `costs`, `maxLevel`, `activeSkillUnlock` (+0x18 ItemReference) | 108ac23f-… | [refl] [data] |

- `impact::Configurations` = `{simple, scaled}`, each a `BlobArray<BlobVariant<impact::ImpactConfig>>`. Variant
  types include Float, Sint32, Uint32, Bool, Time, Float2/3/4, Template, Buff, Item, ItemId, Material, Faction,
  FactionMask, HitReactionType, PushBackForce, MajorDirection, Skill, WeaponCategory, EntityTag, AttackCategoryMask,
  AttributeReference and DamageTerraformingSetup, plus Scaled* (`scaleFactor`, `function` None/Linear/Percentage/
  WeaponPowerCreep, `source` Self/Parent/Root/Weapon + attribute). Each carries `configId` (HashKey32). **[refl]**
- The program side: `ImpactVariable` (24 B: `name`, `configId`, `type`, `size`, `offsetInBytes`, `dbgName`). A
  variable with a non-zero `configId` gets the binding's value of that id when the instance starts. **[refl] [dis]**
- **Config vocabulary.** 571 programs, 13,850 variables, 2,979 config-bound, only **346 distinct config ids**, which
  programs share:

  | Config id | Variable name | Used by |
  |---|---|---|
  | `0x72864524` | Damage / DamageSetup | 100 programs |
  | `0x5adb2644` | BuffType | 68 |
  | `0x130a0ef2` | Duration / DebuffDuration | 25 |
  | `0x242c6bbe` | AttackCategory | 104 |
  | `0x5333fdf6` | DamageScaleAttribute | 77 |
  | `0xbf09083f` | Material | 138 |
  | `0xf6a785cd` / `0x29aa2976` | SpawnTemplate / SpawnTemplate2 | |
  | `0xa19409b2` | NoiseRange | |

  The full map (scratch): `abil/cfgindex.json`. **[data]**
- **Ids are FNV-1a-32 of the GUID's 16 bytes** (game order = .NET `ToByteArray`), the same rule as ItemId:
  - ProgramId: `bae6dc9c-…` → `0x1d4402ef`. impact_initialize computes it with `0x40720` when the component's id is 0.
  - SkillNodeId: `dc0e7a77-…` → `0xffd5f940`.
  - Animation StateIdHash: `bcde8195-…` → `0xa34996b4`.

  **[dis] [data] [rt]**

### Binding at instance start (`impact_initialize` 0x197250, client 0x3f5ed0) **[dis]**
For every entity whose `ecs::Impact` has no instance yet:
1. programId = FNV(GUID) if 0. `getProgram` (0x992f80): `ProgramId → ImpactProgram*` map in the ImpactRegistry (bits
   `+0x70`, cap `+0x78`, keys `+0x90`, values `+0xa8`, count `+0xbc`).
2. `createImpactInstance` (0x993eb0). Add `ImpactInitialized` (`0xadf19f25`).
3. Apply configs with `0x98c7f0(system, impactId, Configurations*, dataLayout)`, in this order:
   - the entity's `ImpactConfiguration`, plus its `damageDistribution` when set (`0x190e50`);
   - `BuffComponent` → `getBuffType` (0x933710) → `BuffType+0x60`;
   - `ImpactDirection`;
   - `SequenceEventImpactConfig` (sequence id, sub-sequence, event GUID) → that event's `impactValues` (`0x98ca50`,
     which also sets config `0x220e6b10` "UsedItem");
   - `UsedItem` → ItemRegistryFind → item config (`0x191c10`);
   - `SkillIdComponent` → skill node `+0x64`;
   - `ImpactItemConfig` (used item + ammunition, `0x1933b0` twice) → `ItemInfo.impactValues`.

Values are copied **once per instance**, so a changed config applies to the next cast, projectile or buff, not to
running ones. A type mismatch logs `[impact] Config Variable '%k' type did not match. Expected '%s' got '%s' …`.

### Runtime (lab `abilities`, probe detours on getProgram and the interpreter) **[rt]**
```
abilities-probe: ImpactRegistry f08201f0: count(+0xbc) = 571
abilities-probe: idle world (75 steps after Run): interpreter calls 74, distinct ProgramIds resolved 2: 0xd38d5f4dx20941 0xf5f9de3ex151
abilities-probe: after Explosion_Player_Spell_Fireball_1: ... distinct ProgramIds resolved 3: ... 0x7a120ee8x14
abilities-probe: after Projectile_Player_Staff_Fireball_1: ... 0x1d4402efx123 0x7a120ee8x14
```
- The two idle programs are zone impacts: `739dc772` in `Zone_OxygenReplenish_AirBubbles(_Savepoint_Altar)`, and
  `ab167681` in `Zone_Ancient_HolyFlame_PushBack` and two other push-back zones. So Impact programs run on the
  dedicated server with no player near.
- Spawning the vanilla templates with kiln.spawn started their programs by FNV(GUID).

### Program room (0.2.0-dev.33.40; server 27410843, client 27410447) **[dis] [host] [lab]**
A server with many mods ran out of places for programs: 2,047 were in, and each refresh tried hundreds again and logged each.

- **The list.** The ImpactRegistry (constructor S `0x9a0420` / C `0x1266ef0`) keeps `HashMap<u32, ImpactProgram*>` at
  registry+`0x68` (sigdb `abilities/progreg.map`): the engine's map of "Perk room" in [gamedata.md](gamedata.md), with the
  same offsets inside (bits `+0x70`, slots `+0x78`, keys `+0x90`, values `+0xa8`, limit `+0xb8`, count `+0xbc` of the
  registry). Another map at `+0x10` belongs to the loading of the list and holds no program.
- **Its size.** The loader (S `0x9ae260` / C `0x1274a40`) makes it in its first-load branch only (call at S `0x9ae447`),
  with the registry's allocator, the resource's count and halfLimit 1: 572 programs, limit 1,024, **2,048 slots**. The
  game's own insert (S `0x9a8490` / C `0x126ef60`) grows a full map (S `0x9acea0`); Kiln writes its entries itself, up to
  one free slot, where lookups stop.
- **The same code** **[dis]** on all 13 recorded builds (`tests/program_room_sigdb_test.py`, sigdb feature
  `abilities.program_map_layout`): its create (S `0x9aba60` / C `0x1272320`) and destroy (S `0x9a12f0` / C `0x1267dc0`) are
  the perk map's (S `0x96f850`, `0x93a810` / C `0xed7000`, `0xea2ce0`) byte for byte, but for what their calls point to. So
  Kiln grows this map with `gamedata.perkMapCreate` and `gamedata.perkMapDestroy`; no new game function.
- **Who reads it** **[dis]**. getProgram (S `0x9a4ed0` / C `0x126b9a0`) gives back the stored program pointer, never a place
  in the arrays. Its 10 callers on each side lead, over 21 functions, only to update functions of ECS programs, which run
  inside a step. The map read without getProgram: only the loader was found. The search went by the registry's offsets.
  Two other pairs use those offsets on different objects. S `0x97d900` / C `0xee50b0` reads a flag at `+0x1c0`
  beyond the 0xf0-byte registry. S `0x2b3b0` / C `0x4b7d70` locks at `+8` and mixes keys with `0x45d9f3b`.
  The program lookup masks the id with slots minus one and probes linearly, wrapping until a free bit or a match.
- **Who writes it** **[dis]**. The loader reads the header again for each insert. Its caller loads the registry from
  the server's holder at `+0x238` (S `0x23e9a1` / C `0x4a88f1`). The update calls that loader path at S `0x7c6e45` /
  C `0xe81045`, before it calls the step wrapper at S `0x7c73d4` / C `0xe815e2` or S `0x7c7486` / C `0xe8169d`.
- **When it grows.** Kiln's server `Pre` runs before SimStep (S `0x6cccd0` / C `0xa334b0`). The previous step's
  parallel ECS work has joined in StepPrograms (WaitTaskGroup at S `0x64e4d6` / C `0x9b56d6`). No streaming reader
  was found. An offset and call search cannot rule out every indirect reader. A registration needing space at
  another time waits for `Pre`. The new table starts at most half full. Its header is written in parts, so a reader
  spanning the swap could see a mixture. Keeping the old arrays until the next `Pre` protects a complete old snapshot
  during that step only.
- **Who frees it.** The game creates all three arrays with the registry allocator. Kiln calls the game's destroy on
  the saved header at the next `Pre` of that registry. The registry destructor (S `0x9a1a10` / C `0x12684e0`) destroys the
  current map at S `0x9a1afa` / C `0x12685ca`. Teardown calls this path at S `0x7b786e` / C `0xe7224e`, before WorldDestroy
  at S `0x7b78d9` / C `0xe722b9`. If the world ends first, Kiln discards the saved header at STOPPING without touching
  the dead registry. The old arrays can remain allocated until their allocator is reclaimed.
- **Other limits by program:** none found. What runs is counted per instance (docs/re/impact.md, section 10). A client that
  joined a server runs no Impact programs, so only the server's world grows.
- `tests/program_grow_test.cpp` (the growth on a map like the game's), `tests/programs_test.cpp` (when), lab
  `labs/abilities.program-room`.

## 2. A spell end to end: Fireball I (staff) **[data]**

| Step | Resource | Content |
|---|---|---|
| item | `ItemInfo` ffdf27a5-… `Ammo_T1_Spell_Fire_Ball_lvl10` | category Ammunition, `ammunitionType` Spell, `equipment.slot` Spell, `itemClassAlignment` Mage, `sequences[0]`: trigger Primary → `deff43ba-…`. `damageSetup` {speedMod 3.5, dmgMod 1.08, fire 1.0, wood 5}. `impactValues`: Sint32 `0xaf236ece` = **53 (mana cost)**, Float `0x579b2657` = 2.5, Float `0x41a7d373` = 1.0, Float `0x63d242a0` = 2.6, Material, AttackCategoryMask [Magic, AoE], DamageScaleAttribute. `uiValues` 53 / 2500 ms / 2.6: the tooltip only. `itemTargetingSetup.targetingRange` 42. `equipment.placedEntity` = the projectile template. |
| staff | `Weapon_T1_2H_Staff_01` | slot RangeWeapon, `primaryAnimationSet` Staff, `secondaryAnimationSet` StaffCast, `ammunitionType` Spell, `impactEntity` 7100f7c2-… (shared by staffs and wands), weapon category 15ab545f-…, 5 perks. Spells are the staff's ammunition: the equipped spell item's sequence is what plays. |
| cast | `ActorSequenceResource` deff43ba-…, sub-sequence `Attack_Player_Staff_FixedAnim_Fireball_fast`, 2.083 s | 0.00 AvoidHoles, ShowAmmunition, SetAnimationOverlay, EnableAbility. 0.20 Loop/KeepAlive. 0.40 DisableAbility (evade, block, jump, …) and **SetAnimationEvent** state `bcde8195-…`. 0.63 **VfxNotifier** (hand R). 0.65 SfxNotifier, **SpawnEntityEvent** (RangedCrosshairOrTowardsCombatTarget, template empty: the ammo's `equipment.placedEntity` **[dis]**, see below), **PayUsageCost** (mana), PayUsageCost consume=1 (one charge), CameraShake, TriggerNoise 7.5. 0.70 SetActionOportunity (Evade follow-up). 0.90–0.97 EnableAbility in three steps (the "cooldown"). |
| projectile | `TemplateResource` 65b758f6-… `Projectile_Player_Staff_Fireball_1` | `Impact` → program bae6dc9c-… (id `0x1d4402ef`), `ImpactConfiguration` {Material, AttackCategoryMask [Magic], **Template `0xf6a785cd` = 31e7c423-…** (the explosion)}, Projectile, Gravity + StaticGravityModifier 0.1, LifeTime 5 s, sphere collider, `VfxComponentResource` d623ff26-…, `AudioResourceComponent`, `LerpRenderTransform` from the weapon's head slot, DoNotSave |
| projectile program | `ImpactProgram` bae6dc9c-… (153 words, 28 variables, stream OnCollision) | onEvent(OnCollision) → filterFriends → filterSameRoot → loop forEachCollisionInStream: itemBasedMaterialReaction; if not water: **spawnEntity(SpawnTemplate)**, spawnEntity(SpawnTemplate2), triggerNoise(NoiseRange), **DSELF**; RVM (yield) each tick. The game ships 28 `Explosion_Player_Spell_*` templates (Fireball_1..7 each with an `_on_Water` twin, IceBolt_1..7, AcidCone, Icicle, LightBurst, Meteor, Totem_Fire), so a config swap can change the element of the impact |
| explosion | `TemplateResource` 31e7c423-… `Explosion_Player_Spell_Fireball_1` | `Impact` → 80a2448f-… (`0x7a120ee8`), configs: HitReactionType Medium, WeaponCategory (staff), Material, AttackCategoryMask [Magic, AoE], NoiseRange 25. Combat sphere collider, LifeTime 1 s, VFX b0b78a7d-… |
| explosion program | 80a2448f-… | generic AoE: forEachCollisionInStream → **applyDamage** (25 args; Damage `0x72864524`, AttackMod, HitReaction, PushBackStrength, DamageScaleAttribute, IgnoreConsecutiveHits) → if not blocked: **applyBuff** (DebuffType `0x5adb2644` + DebuffDuration `0x130a0ef2`) and a second applyBuff; optional SpawnTemplate_Pre/Post, WaitTime |

**What an empty SpawnEntityEvent spawns [dis]** (server svn 1287369; `actor_spawn_entity` `0x454f0` → the command builder `0x3f6a0`, the event's
`templateReference` is `+0x80`; the trigger context's `usedItem`/`usedAmmunition` ItemInstanceInfo are `+0x30`/`+0x44`, itemId at `+8` of each):
1. Item of `usedItem.itemId` found: if the event's template is empty, the template is that item's `+0x3c0` = `equipment.placedEntity` (`+0x104 + 0x2bc`). Unless
   `ignoreSpawnVelocity` (event `+0x12f`), the velocity is its `+0x430` (`+0x434` on 27410843) = `equipment.placedEntityLocalSpawnVelocity`.
2. Item of `usedAmmunition.itemId` found: the same, and it wins: with the event's template empty, the template is the **ammunition's** `placedEntity`. Its velocity replaces the
   weapon's only when it is not zero. With `ignoreSpawnVelocity`, the velocity is the event's own `spawnVelocity` (`+0x130`).

A spell item whose velocity is zero is therefore launched at the staff's 20 m/s. Kiln's placed spells (zones) had a zero up to 33.26: their entity flew off along the
aim, measured in a lab on 12-22 (`Velocity` [0, -0.7, 19.99] on five zones). Kiln now writes 0.001. The ground ring
the client shows while aiming does not read this speed (client 27410447: `0x224970` is the only reader, called by actor_spawn_entity alone; read, not run).

So a staff cast fires the spell item's `placedEntity` at the spell item's local velocity: `Ammo_T1_Spell_Fire_Ball_lvl10` {0, 0, 30}, Fire Bolt 42. **A spell's speed is on the item, not on its
projectile template.**

**Where a real cast's damage comes from [dis].** The command carries the used items; the spawned entity gets `ImpactItemConfig` (`0x4006f1f8`, 0x2c B: the two ItemInstanceInfo). The spawnEntity
native's helper (`0x18c260`) passes it to what a program spawns, so a projectile's explosion has it too. At instance start, after the template's configs, `impact_initialize` runs
`0x191c10`: both items' `impactValues` go in, then `0x192250` writes the config `Damage`:
`Damage[kind] = (power(weapon) + power(ammo)) × (weapon.distribution[kind] + ammo.distribution[kind])`, wood, stone, metal and explosion unscaled (`0x936040`), when the powers are not both 0.
`power(item) = int(int(genericWeaponSeed × powerCreepWeapon × level + genericWeaponSeed) × dmgMod × speedMod)` (`0x91e9d0`; `keen::BalancingTable` 82706b40-…: seed 10, creep 0.15). Items without
`damageSetup.isSet` count 0. Check: Glacier's dmgMod 1.6 gives 17, 20, 22 at levels 1, 2, 3 and 132, 136 at levels 49, 50, the numbers docs/re/items.md read on real instances.

So in a real cast **a `Damage` config on the explosion template is overwritten**; without used items (kiln's `RunImpact`, a trap) it stands. A staff's distribution is empty, so the spell says
the element and the staff adds power: Fireball I (level 10, dmgMod 1.08, speedMod 3.5) has power 94, a level 5 staff (dmgMod 0.5) 8, so 102 fire before attributes and armour.

**What a hit applies: the debuff [data] [dis] [rt]** (debuff-perkhits, 32.37; server 27235125 `41bef056`, client 27234833 `598f0973`;
`tools/kfc` decodes of the 102 `Ammo_*_Spell_*` items, their `equipment.placedEntity`, their cast sequences' `SpawnEntityEvent`s and
the templates their programs spawn, `tools/impact dis` of every program met; survey script and output in
`dev32/out/debuff-perkhits/re/`). A spell's status is applied by the program of the template that deals the hit, with
`applyBuff(<BuffTypeReference variable>, target, damage, _, <Time variable>)`, right after a landed `applyDamage`. The buff and its
time are config-bound variables, and the game's spells set them on the **hit template's** `ImpactConfiguration`, never on the item:
no spell item holds a `BuffImpactConfig` (their configs: mana cost, charge and fire time, material, attack kinds, damage scale
attribute, the tooltip-only `0x63d242a0`, the Shroud time `0xbc3567e0`).

| Config the program binds | Type | Programs (of 571) | The spells' hit programs that read it | Time read with it |
|---|---|---|---|---|
| `0x5adb2644` BuffType / DebuffType | BuffTypeReference | 64 | the generic explosion `80a2448f` (Fireball, Ice Bolt, Acid Cone, Shroud Meteor explosions), Fire Bolt's projectile `c0a8231a`, the totems' `b027381b`, the wisps' `18ef0b22`, the heal beam's `0aebcac4` | `0x130a0ef2` DebuffDuration in `80a2448f` (program default 12 s); `0x663d391d` TimeValues in `c0a8231a`, `b027381b`, `18ef0b22` |
| `0x81456618` Debuff1 | BuffTypeReference | 33 | the zones `62b4d50e` (Blizzard, Fire Pillar), `36a8c144` (Ice Bolt's slowing ground), `5e913a5f` (Root), Ice Bolt I's own projectile `d8f3b9a5` | `0x130a0ef2` (`62b4d50e` 2 s, `d8f3b9a5` 1 s, `5e913a5f` 6 s defaults) |
| `0x0c7e1ddd` DebuffType1, `0x43101755` Debuff2 | BuffTypeReference | 4, 8 | second statuses of `80a2448f` and the zones (unset on every spell) | `0x49d7c77a` |

- Values on the templates: Ice Bolt's explosions and zones Frost Slow (`0x5f5d2f5c`, `0x5cc7475e`, `0xa738df45`), Acid Cone
  `0x8d4e6374`, Fire Pillar's zones the Burning variants (`0xb8aa3e49` ...), Root its program's own three defaults. Fireball's,
  Fire Bolt's, Meteor's, the totems' and the wisps' hit programs have the slot and no value: they apply no status.
- The **Shroud Beam and Shroud Meteor's Shroud debuff is not a hit**: their cast sequences hold an `actor::ApplyBuffEvent` with
  `buffTypeOverride` `366d398b-…` (buff `0x51098401`, Debuff slot, 900 s), which the sequence applies to the **caster** (the time
  in the Shroud it costs); the beam's program `b1ff7af3` applies no buff, and the meteor's explosion (`80a2448f`) none either.
- **An item's value wins.** `impact_initialize` copies the template's configs, then the used items' `impactValues`
  (`ImpactItemConfig`, which the `spawnEntity` native's helper passes on to what a program spawns, so a projectile's explosion has
  the spell item too: the lab's explosion hits carried the cloned item's power and were attributed to it). So an item config
  `0x5adb2644` (Kiln's `items.debuff`) and `0x130a0ef2` (`items.debuffDuration`) reach every hit program above that binds them,
  the game's own value replaced; the programs that bind `0x81456618` or take their time from `0x663d391d` do not read them.
- **Why 32.37's first lab saw nothing:** Kiln never wrote the edit. A BuffType record holds its `buffTypeId` and no GUID, Kiln
  names a game buff `game:buff_<id>` and learns GUIDs only from the few buffs the game data references (gamedata.md), and the live
  binder refused the reference to Poisoned as "no entry of buffs in this world" while the registry's read gave the model's value.
  Every reader of a `BuffTypeReference` (applyBuff, getBuffType) takes the FNV-1a of its 16 bytes and looks the id up, so Kiln
  now writes 16 bytes with that FNV-1a for a buff it knows by its id (`registry/buff_ref.h`, the same bytes as Kiln.Abilities'
  `Buffs.GuidWithId`).
- **Lab [rt]** (server 27235125, lab `dev32-dph-spells`, `mods/tests/spells-test`, a lab bot's item use of the spell): a cloned
  Fireball I (`items` add, `debuff` Burning `0x25e2886a`, `debuffDuration` 7) holds the reference `6059524b-…-91986977b728`
  (FNV-1a `0x25e2886a`) in its configs, and its hit's explosion (program `0x7a120ee8`) called
  `applyBuff(0x25e2886a, Vukah, 7 s)` (then its unset `DebuffType1`), Burning's own program (`0x72c71373`) ran on the Vukah; a
  cloned Ice Bolt launching the cloned Fireball projectile (`debuff` Poisoned, 4 s) gave `applyBuff(0x5f425faf, Vukah, 4 s)` from
  the same explosion and Poisoned stood on the Vukah with 3.95 s left.

The damage number is not in any program. ApplyDamage (`0x17cf80`) combines:
- the config `Damage`, written as above;
- `AttackMod`;
- the attacker's attributes (MagicDamageMod, Intelligence through DamageScaleAttribute);
- the target's armour, susceptibility, block and crit (combat.md §3).

**Tooltips pair with configs.** Each `uiValues` entry belongs to the `impactValues` entry whose `locaTag` hashes to
its `locaId` (FNV of the GUID), with the value scaled by `valueFormat`:
- ManaCost 53 → uiValue 53 (Normal);
- `0x579b2657` 2.5 → 2500 (Duration, ms);
- `0x63d242a0` 2.6 → 260 (Float, ×100).

A tweak can therefore update the matching tooltip number. **[data]**

`impactValues` that no program reads are C++ parameters. Proven for costs: `actor_pay_usage_cost` (0x45360) walks
the current sequence window's `PayUsageCost` events (type hash `0x4e5c0937`). `0x40d00` then reads ItemRegistryFind
(cost item) → `ItemInfo+0x5F8` and the event's own `impactValues` through `0x1ba980(…, configId)`:

| configId | Cost | Attribute | ignoreCostMask bit |
|---|---|---|---|
| `0x727d7f78` | stamina | `0x04B6AA8B` | 1 |
| `0xaf236ece` | mana | `0x6AA2574E` | 2 |
| `0xc8492400` | fuel amount | Fuel `0x05B0BF75` | 4 |
| `0xe99aaff8` | fuel charges | ×charge factor | 8 |
| `0x2de5f1f5` | special ability | `0x046F1FB4` | 0x10 |

`consume` (+0x71) uses up the item. Abilities pass a **cost item**: `Ability_DoubleJump` stamina 10,
`Ability_Blink_Cost` 20, `Ability_SpecialAbility` special 100, `Ability_Skill_Warrior_WhirlAttack` stamina 75.
**[dis] [data]**

### The cost item of an item use (GitHub #118) **[dis] [data]**
- **The payer reads costItem.** `actor_pay_usage_cost` (`0x45360`) runs, for each PayUsageCost of the step's window,
  `0x40d00(&ctx.costItem, event, …)` with a copy of `triggerContext.costItem` (`+0x1C`, 20 bytes) when
  `costItem.itemId != 0` or the event's own impactValues are not empty (`event+0x64`). `0x40d00` finds the item
  (`ItemRegistryFind(costItem.itemId)`), reads each cost from the item's impactValues (`ItemInfo+0x5F8`) and the
  event's (`0x1ba980`), skips the bits of `ignoreCostMask` (`+0x70`) and adds `-cost` to the attribute (`0x3cfc0`).
  With `consume` (`+0x71`) and an item it runs `InventoryRemoveItems(tx, actor, costItem.itemId, costItem.slotId, 1)`
  (`0x1b0d90`) and commits only on success; a spent ammunition stack is re-equipped (`ItemInfo+0xcc == 8`,
  `0x93a5b0`). `usedItem` is never read here.
- **Who writes it.** `TriggerSequence`'s writer has six inlined variants after `0x369d0` (each clears the context and
  writes the runtime id, trigger and input type): `0x36a80` usedItem = costItem = item, usedAmmunition = a second
  item (1 caller, `0xd9430`); `0x36b60` usedItem = costItem = item (21 callers in the player's item actions);
  `0x36c20` costItem only (1 caller); `0x36ce0` usedItem = item, costItem = another (6 callers); `0x36db0` usedItem
  and the song id (instruments). At `0xb6243` the choice is the item sequence entry's `costOverride`: none →
  `0x36b60` with the slot's item, else `0x36ce0` with `{no slot, the override's id}` as cost.
- **So a hand use of an item pays with the item.** Of the game's 4,268 items, 2,609 have a Primary sequence (Kiln's
  pick: the first Primary entry with no requirements, else the first Primary) and none of those entries names a
  `costOverride`. 103 of the sequences have a PayUsageCost with `consume`: 102 spells (`Ammo_*_Spell_*`, category
  Ammunition, the staff casts `Attack_Player_Staff_*`) and `Consumable_RepairKit_T3` (`UseItem_Consumable_RepairKit`
  `e46613ca-…`: PayUsageCost consume at 0.067 s, no impactValues, then `RepairAllItems` 0.08 at 0.53, 1.2, 2.1, 2.73,
  3.4 and 4.3 s), whose only consume it is. The scrolls (Prayer of the Flame `0x7ab33fcf`, Prayer to the Vukah, Meteor
  Shower, Fire Wisp, Experience) consume through an ApplyBuffEvent / SpawnImpact / SpawnEntityEvent and have a
  PayUsageCost with consume off and no impactValues of its own: their `ManaCost` (`0xaf236ece`: 55, 55, 80, 80) is on
  the item, so it is paid only when the item is the cost item. The same holds for the mana grenades (Necromancer
  Grenade T2-T6 30-150, Critter Crawler Bomb 95, Shroud Pheromone Grenade 56). Read offline with `tools/kfc` from the
  server's KFC (build 26430253); Kiln's `item_use` sets the cost item with `KILN_ITEM_USE_COST_ITEM` (since
  0.2.0-dev.31.5).

The tooltips name two of them: `0x579b2657` is **Charge Time**; `0x63d242a0` is a tooltip-only slot with no reader, whatever its loca tag says (Radius on Fireball I, Debuff Duration and Slow on Ice Bolt I, twice on one item) **[data]**. `0x41a7d373` (1.0, 1.25; no tag) is open. Who reads Charge Time is
probably `server_player_ranged_weapon` [hyp].

**Wand (Frost Wand `Weapon_T5_1H_Wand_01_Ice`)**: slot MidRangeWeapon, animation sets Wand / WandCast.
- Five sequences:
  - Primary `Attack_Player_Wand_IceChain_normal` 1.417 s: PayUsageCost 0.05, SpawnEntity 0.35 and 0.40, TriggerNoise.
  - SpecialAbility: needs skill 9db5d6f3-…, cost item `Ability_SpecialAbility`.
  - Primary with `IsEvading` + a skill (dodge attack).
  - Heavy with `IsAirborne` + a skill (jump attack).
  - Heavy.
- Configs: ice damage, dmgMod 1.0, speedMod 0.666.

So a wand's spell is its own sequence; staffs take the spell from the ammo item. **[data]**

Counts **[data]**:
- 120 spell ammo items, 108 wands and 55 staffs (by `primaryAnimationSet`), 26 `Ability_*` items.
- 2,688 items with sequences (triggers: Primary 3385, Heavy 1089, Interact 652, SpecialAbility 462, Parry 417,
  Block 415, Secondary 101, Evade 4, Jump 3).
- 3,347 items with impactValues, 1,434 with an `impactEntity`, 30 with `equipment.program`.

### The entity tags of an item's trigger (kiln#339; server 27410843 `8fbc801b…`) **[dis] [data]**

- **What needs them.** `ActionSequenceTriggerContext.entityTags` (+0xEC, `StaticArray<EntityTagReferenceEntry,8>`;
  ActorInput +0xF4) gates a sequence's events by their `requiredEntityTag`: `Attack_Player_1H_Single_LightChain1`
  (`23542042-…`) `events[18]`, its hit, requires `7c353e00-…`, the tag of `Weapon_T4_1H_Sword_01`'s entry 7 (kiln#339:
  0 hits in 71 swings without it). Its damage reads the item's level through `usedItem.pide` (none: level 1, 32 instead of
  139).
- **The writers.** The trigger writers clear the 0x170-byte context and copy whole 20-byte `ItemInstanceInfo`s, `pide`
  and `stateMask` included: `0x37850` (plain, 80 callers), `0x37900` (used + cost + ammunition, 1 caller at `0xdb180`),
  `0x379e0` (used = cost = item, 22), `0x37aa0` (cost only), `0x37b60` (used, another cost, 6). The item instance fill
  `0x146f00` takes `stateMask` from the item entity's `ItemState`+0x0E. None of them writes `entityTags`; their callers
  do, with `0x373b0` (adds a list: each non-empty tag not already there into the first free of the 8; a ninth is logged
  through `0x5793e0` and dropped), `0x37310` (one tag) and `0x34e80` (clears all 8).
- **The hand use** (`0xb7470`, the player's attack and item use). The entry picker `0x164110` (called at `0xb78c5`,
  `0xb7921`, `0xb79b7`) walks `ItemInfo.sequences` (stride 0xEC) for the pressed `triggeredBy` and
  `specialInteractionType`; the hand use asks for none (`xor r8d, r8d` before each call: a plain press). It drops an
  entry whose requiredSkill is not unlocked, whose forbiddenSkill is, or whose requirement bits fail, and returns the
  one with the most satisfied conditions (skills count: a required skill held, a forbidden one not held), the first on a
  tie (`0x164520`: only a higher count replaces). The bits (`keen::SequenceRequirements`): Combat_Target 0,
  Combat_Target_Static 1 and _Not_Static 2 (the actor's target, `+0x64`/`+0x82`), TargetLockEngaged 3, IsAboveTarget 4,
  IsEvading 5 (state 3), IsGrounded 6 (state 0), IsAirborne 7 (not state 0), IsAirborne_Falling 8 and _Not_Falling 9
  (the vertical speed), HasNpcTarget 10, ValidPrimaryCursor 11, MaxTameAnimalCountNotReached 12, NotInBuildingFlyMode 13.
  Then:
  the trigger (`0xb7c7e`, `0x379e0`; `0xb7d29`, `0x37b60` with a costOverride), the entry's `combinedEntityTags`
  (`0xb7d33..0xb7d6b` → `0x373b0`), player-only tags (`0xb7d70..0xb7e77`: constants, one through `0x958720`/`0xb3690`,
  the `0x17ac60` condition), `jumpType` at ActorInput+0x60 and the knowledge unlock (`0xb7ea4..0xb7f08`). The same
  combinedEntityTags step: `0xb4e5f` (in `0xb47f0`), `0xb8e7d` (`0xb8960`), `0xce8b3` (`player_control_action_sequence`
  `0xca800`, after `0x37aa0` at `0xce8ae`). `0xba010` adds `sequenceEntityTag` (`0xba7db`, `0x37310`) and
  `extraSequenceEntityTags` (`0xba802`, `0x373b0`) instead.
- **The ranged trigger** (`0xd9960`). `0x210f10` (called at `0xda6fc`) takes the entry from the **ammunition** first
  (`0x210faf`), else from the weapon (`0x211016`). Then: the trigger (`0xdb180`, `0x37900`), clear the tags (`0xdb4df`),
  the weapon's `ItemInfo.equipment.itemSequencesEntityTag` (ItemInfo+0x108, `0xdb4f0..0xdb508`), the entry's
  combinedEntityTags (`0xdb50d..0xdb544`), `01d3077b-62dd-42f9-bcba-85ddf84090df` when `[rsi+0xf8] & 0x20`
  (`0xdb54e..0xdb56f`). Last, the sequence's `SetAttackChainVariationEvent.followUpSequenceTag` (from `0x3a700`), else
  `4d1eb59d-88ae-4998-82ad-15ea69ab6834` (`0xdb574..0xdb587`).
- **A combo follow-up** (`0x35f90`, chunk `0x3604d`). A press may add state tags (`0x3639b..0x364a2`). It then copies
  ActorInput+8 (0x170 bytes, `0x364b9..0x36555`) into the follow-up slot (Actor+0x1D8 + i·0x1A8). A slot with its own
  sequence (+0x170) and the same item instance (slot, item, pide: `0x365a0..0x365cf`) gets that sequence's id
  (`0x365d1`); `wasTriggered` is set at `0x365ec`. So a follow-up plays with the press's tags: those of the item's
  entry for the press's trigger.
- **The data** (`tools/kfc`, 4,386 ItemInfo, 6,724 entries).
  - `combinedEntityTags` bakes the entry's `sequenceEntityTag`, its extras and the item's equipment tag. 213 entries
    have tags only there; 3 others differ.
  - Tags per entry: none 5,386; one 1,283; two 55; never more than 8.
  - 338 sequences have several entries in one item. Two shapes give one sequence different tags:
    - a plain Primary entry with a tag beside a Heavy + IsAirborne (+ forbiddenSkill) entry without one. The sword:
      entry 7, Primary `23542042`, tag `7c353e00`; entry 9, Heavy IsGrounded `565411c6`, tag `7c353e00`; entry 10, Heavy
      IsAirborne + a forbidden skill, `23542042`, no tag;
    - the water tools (`Tool_Water_Pouch_Refillable`, `Tool_T3_Channelled_Water_Hose_Tool`, `Tool_T1_WateringCan`: 5
      sequences): a plain entry with tag `78216ca7` and, after it, an `ItemVsPropInteraction` (5) entry of the same
      sequence and trigger with `787134d1`, which only a use on a prop picks.
  - LightChain1's opportunities: Primary → `b28fd813` (LightChain2, then `e9fdb3a1`, LightChain3), Heavy → `565411c6`.
  - 24 Consumables Primary entries carry tags, which `item_use` gave none before 0.2.0-dev.33.17.
  - The bow shot `ca6fdde3`: its SpawnEntityEvents require `5f69ab04` (19 physical arrows), `b6e99650` (14 special) or
    `deef773c` (11 magic), each the arrows' own Primary entry tag. The bow's tag `8494414e` gates two sounds and an
    overlay; the ranged state tag `01d3077b` gates buffs, a JumpEvent, a fall-damage reset and a VFX, no spawn.
- **Clients.** Hits, damage and costs run on the server only (§6). The server's Actor → NetworkActor sync (`0x71420`,
  called from `0x8823a`, `0x882c8`) copies the playing context's `usedItem.itemId` (Actor+0x38) to
  `NetworkActor.usedItemId` (+0xC8), its `triggerType` to +0xCC and its 8 entity tags (Actor+0xEC, 128 bytes: a compare
  at `0x71bb3`, the copy from `0x71be8`) to `NetworkActor.currentActionEntityTags` (+0x48), which replicates. A
  server-started sequence is not predicted (§9: as emotes, every client plays it from NetworkActor), so clients get the
  tags Kiln writes the way they get the game's own; nothing is written on a client.
- **Kiln** (since 0.2.0-dev.33.17, `native/services/abilities/item_tags.h`). `item_use` and `sequence_play_used` write the
  slot's pide and stateMask (kiln.items' `KilnItemsSlot.pide`, `.state`) and the tags from the data, players and NPCs
  alike:
  - the entry that plays the sequence: one without a special interaction first (the hand use's plain press), then the
    least demanding, then the first (item_use ranks Primary entries before all that);
  - with ammunition: the ammunition's entry first, and the weapon's equipment tag first;
  - no entry for the sequence: the trigger of a follow-up that hands over to it (breadth first from the item's entries'
    sequences, 8 links, 64 sequences) picks the entry, with the same rank.

  Kiln has no actor state to pick with, so "least demanding" stands in for the game's "most satisfied". Checked against
  the picker above on every item (server 27410843, the bits modelled as listed): for a standing actor (grounded, with or
  without a combat target, with no skill or every skill) both give the same tags for every sequence the game plays and
  every follow-up trigger. They differ only off the ground and in a skill dodge: an airborne actor's Heavy takes the
  IsAirborne entry (no tag) where Kiln gives the grounded one's tag (329 item and trigger pairs for the sequence, 269 for
  a follow-up), and a dodge with the skill takes its IsEvading entry (394 follow-up pairs). Of the 2,214 follow-ups
  without an entry of their own, none is reached through two triggers whose entries carry different tags, so the search
  order does not matter on this build.

  Not copied: the player-only tags, the ranged state constant, the chain-variation tag and the follow-up's state tags.
  Layouts come from kiln.types. Every field is present on all six mapped server builds (26404334, 26430253, 27054986,
  27094742, 27235125, 27410843); ItemInfo.sequences is at +0x544 on the first two and +0x548 after.

  Live edits: an item's sequence entries can change while a world runs (kiln.content's live registry, `items.ability`;
  loaded scalar writes), and kiln.assets has no change event. kiln.abilities reads the items' bytes at every call and
  derives again when they changed; the sequences a follow-up search reads are kept until the server world stops.

## 3. The Impact VM

### Format (reflection; kfc-parser's docs agree: code, shutdown code, data) **[refl] [data]**
`keen::ImpactProgram` (64 B, resource type `0xd4922d88`, 571 resources, 1.28 MB, listed by the one
`ImpactRegistryResource` c4933fae-… = 8 + 571×16 B):
- `+0x00 id` ProgramId; `+0x04 programGuid`; `+0x14 u16 stackSize` (256 in the examples);
- `+0x16 usedStreams` (Bitmask8 OnCollision/OnHit/OnParry/EntityInRange);
- `+0x18 code` and `+0x20 codeShutdown` (`BlobArray<u32>`);
- `+0x28 dataLayout` (`BlobArray<ImpactVariable>`); `+0x30 data` (initial values, also the literals: e.g. a "1::value"
  variable); `+0x38 queryCallIds`.

Editor metadata `ImpactInfo` (node GUIDs, `programFlow`, debug info `ImpactFunctionCallDebugInfo{nodeName, nodeId,
pc}`) is not shipped (0 resources).

### Opcodes (enum `keen::ImpactOps`; operands from the interpreter 0x990920, client 0x1239960) **[refl] [dis]**
| # | Op | Operands | Effect |
|---|---|---|---|
| 1–4 | IADD ISUB IMUL IDIV | – | int, pop 2 push 1 |
| 5–7 | ILT IEQ ILEQ | – | compare |
| 8 / 9 / 10 | BR / BRT / BRF | pc | jump; pop and jump if ≠0 / =0 |
| 11 | ICONST | u32 | push (also variable handles `0xFFFF0000 | index`) |
| 12 / 13 | ICONST0 / ICONST1 | – | push 0 (= "input not connected") / 1 |
| 14 / 15 | INC / DEC | – | top ±1 |
| 16 | COPY | src var, dst var | copy `size` bytes between variables of the same type (error 0x2C/0x1F otherwise) |
| 17 | DUP | – | |
| 18 | CALL | target pc, u32 | pushes operand 2, frame, return pc (subroutine) |
| 19 | ECALL | call-site u32, native name hash | pops `argc` handles (≤31), calls the native, pushes its result byte; result codes 1–3 = suspend (the same ECALL runs again next tick) |
| 20 | RET | – | |
| 21 / 23 | LOAD / STORE | frame slot | frame-relative |
| 22 / 24 | GLOAD / GSTORE | var handle | typed by the variable's type hash: 32-bit (`0x32940bec`, `0x9859f31e`, `0xe89f7410`), bool (`0xc894953d`), Time (`0xdfe4e404`, ns ↔ ms); else "Can not laod/gstore Type" |
| 25 | LTIME | – | push ECS time (ms) |
| 26 | TIMEFF | – | float seconds → ms |
| 27 | POP | – | |
| 28 | RVM | – | yield: resume at the next pc next tick |
| 29 | DSELF | – | instance flag 0x40 = `Result_DestroyEntity` |
| 30 | HALT | – | flag 0x08 `Halt` → `ImpactHalted` component (runImpact 0x99c1e0) |

- Instance flags follow `keen::impact::Flags`: Initialized, Executed, CleanupDone, Halt 0x08, Error 0x10,
  TemporaryDisabled 0x20, Result_DestroyEntity 0x40, ShutdownSheduled 0x80. Instance layout as in EMF plumbing §5.3:
  `+0x18` data, `+0x30` stack, `+0x1EC` pc, `+0x1EE` sp, `+0x1F2` flags. **[dis]**
- Variable value address = instance data + `dataLayout[h & 0xFFFF].offsetInBytes`. **[dis]**
- A prototype clean-room disassembler built from this table (scratch: `abil/impdis.py`) decodes **all 571 programs
  with 0 unknown opcodes**; every ECALL hash is one of the registered natives. **[data]**

### Natives **[dis] [rt]**
- **Registration.** `registerNative` (0x996b80, client 0x123fbc0; EMF signature unique on both)
  `(registry, u32 FNV1a(PascalCase node name), fn, Slice<char>* name, u8 argc)`.
  - The registry is `[systems+0x3E8]`, reached from programs as `EcsIterCtx+0x110`. It is a hash map at `+0x20`:
    bits `+0x28`, cap `+0x30`, keys `+0x48`, 0x50-byte values `+0x60` (`+0 fn`, `+8` name slice into an inline
    32-char buffer, `+0x48` argc), count `+0x74`.
  - An existing key is **overwritten** (fn, name, argc).
  - All 108 calls sit in the server world setup 0x233ee0 at sites 0x23650a..0x2381ce. Full table (site, fn, hash,
    argc, name): scratch `out/natives_server.json`.
- **ABI.** `Result* fn(Result* out, Slice<u32>* args, NativeCtx* ctx)`. `out`: u8 error, value byte at +8.
  `ctx`: `+0` dataLayout, `+8` count, `+0x10` instance data, `+0x30` EcsIterCtx. A null fn pushes 1 (the three
  debugDraw natives).
- **Runtime facts (kiln.abilities lab)**: the server world fills its ImpactRegistry at step 2 (empty at the first
  Pre); natives and runImpact ran on the tick thread on the dedicated server; instance layout `+0 impactId, +4
  programId, +8 entity, +0x18 data, +0x20 data size, +0x1ec pc, +0x1ee sp, +0x1f2 flags` (checked against the
  program at run time); the native context `+0x40 impactId, +0x54 programId, +0x58 call-site id`; the native result
  `1..3 = suspend` re-runs the ECALL with the same stack next step (a C# native answered one step later).
- **Runtime:**
  ```
  native registry (EcsIterCtx+0x110) 108de8ad0: count(+0x74) = 107, cap(+0x30) = 256
    native 0x61b11b03 SpawnEntity: fn +0x18bd80 argc 13 name 'spawnEntity'
    native 0x91f30b26 ApplyBuff: fn +0x17cb50 argc 5 name 'applyBuff'
    native 0xb04d0e7a ApplyDamage: fn +0x17cf80 argc 25 name 'applyDamage'
    native 0x044e4187 changeAttributeValue: fn +0x180ee0 argc 6 name 'changeAttributeValue'
  ```
- **Native set (by use across the 571 programs):**
  - most used: applyAttributeValue/revert 397 calls (106 programs), applyBuff 286 (162), getRoot 280, spawnEntity
    277 (168), getTransform 201, applyDamage 190 (161), getSelf 189, mul 143, fetchAttribute 142, onEvent 127,
    forEachCollisionInStream 125, forEachHitEvent 105, hasFaction 100, changeAttributeValue 98, hasBuff 92;
  - also: removeBuff, isEnemy, applyOffset, filter* (friends, same root, faction, consecutive hits, entity tag,
    random), queries (start/fetch/count), terraforming, SetEnemyVariable, IsSkillUnlocked, addSkillLevel,
    triggerKnowledge, SendBaseHitEvent, consumeItem, GetSlotTransform, SetTransform, randomBranch/Value.
  - Full counts: scratch `abil/prog_stats.txt`.
- Selected argc: ApplyDamage 25, forEachHitEvent 25, forEachHitEventInStream 25, createDamageSetup 14, spawnEntity 13,
  fetchOnCollisionEvent 11, forEachCollisionInStream 11, terraforming 9, applyBuff 5, applyAttributeValue 7,
  changeAttributeValue 6.

### Execution **[dis] [emf]**
- `impact_simulation` (0x197cb0, flags 0x1200, a job inside the sim step) → `runImpact` (0x99c1e0): instance lookup
  0x9932f0, `getProgram`, interpreter on `program.code`. It runs **every step for every live instance** (lab: the
  projectile program ran 240 times in its 5 s life).
- Shutdown code, instance destroy and `ImpactHalted` per EMF plumbing §5.2.
- `ecs::Impact`, Health, BuffComponent and the attribute components are server-only (EMF combat §6). Clients never run
  Impact programs; they see the results (entities, hits, replicated attributes, `BuffNetworkData`). [emf]

### Lab limits **[rt]**
Spawned on a Vukah with no player near:
- `Explosion_Player_Spell_Fireball_1`: its program ran 14 times and the entity was gone within 10 steps.
- `Projectile_Player_Staff_Fireball_1`: it sat for its 5 s LifeTime without moving.

Neither changed the Vukah's health (119/119, no HurtEvent). Collision streams get no events where nothing is
simulated: AI, physics and paths need a player near (spawn.md; creatures-research saw the same for AI movement).
Damage from spawned ability templates therefore needs a real client to verify.

## 4. Abilities, skills, perks, buffs

### Active abilities are hidden items **[data]**
- 26 `Ability_*` items (category Materials, no slot) carry `sequences` by trigger: Jump (`Ability_DoubleJump`),
  Evade (`Ability_Evade`: 3 variants), Primary/Heavy (jump and dodge attacks), SpecialAbility, Skill_Warrior_*.
- `ItemSequence` (236 B):

  | Field | Content |
  |---|---|
  | `triggeredBy` | `actor::ActionSequenceTrigger`: Primary, Primary_Tap/Hold, Heavy, Secondary, Tool, Evade, Block, Parry, Jump, Glider, Interact, SpecialAbility, DropItem, Sneak, Sit, Climb, HitReaction, Respawn, **ExternalTrigger**, Parried, ExternalAbortAndOverride, Death, … |
  | `requirements` | `SequenceRequirementMask`: IsEvading, IsAirborne, TargetLockEngaged, … |
  | `requiredSkill` / `forbiddenSkill` | skill-node GUIDs |
  | `costOverride` | the cost item |
  | `knowledgeTrigger` | |

- Examples:
  - The double jump: `Ability_DoubleJump` Jump → `e7b5dbb5-…` (`Ability_Movement_Skill_JumpDoubleSecond`, 2 s:
    SetAnimation, JumpEvent, PayUsageCost 0.017 s, glider allowed at 0.2 s), required skill dc0e7a77-… (FNV
    `0xffd5f940` = an ActiveSkill node, cost 2, `activeSkillUnlockRef` = the `Ability_DoubleJump` item).
  - Blink (`Ability_Evade` with skill 3576302f-…, cost `Ability_Blink_Cost`): `Ability_Movement_Skill_Blink` 0.95 s:
    3 SpawnImpact (programs f2e7b050, d192fd60, 1b8b4e3a), SetGravity, ChangeColliderSetup, camera override.
- **Event vocabulary** (2,157 actor sequences, 2,162 sub-sequences, 89 event types):
  - presentation and control: SfxNotifier 3802, SetAnimation 2718, EnableAbility 2217, VfxNotifier 1993,
    TriggerNoise 996, DisableAbility 980, SetState 667, RotationLerp 661, SetActionOportunity 474, EnemyCommand 412,
    KeepAlive/Loop 398, CameraShake 220, RootMotionWarp 202;
  - gameplay: SpawnImpact 1270, SpawnEntityEvent 992, PayUsageCost 230, ApplyBuffEvent 120, JumpEvent,
    ImpulseEvent, TeleportToTarget, SetGravity, ChangeColliderSetup, CleanseBuff, ChangeVoxel.
- Execution: `actor_spawn_entity` (0x454f0, flags 0x200) switches on the event type hash:
  - `0x51e20bf3` SpawnEntityEvent;
  - `0x64b5dc20` SpawnImpact: spawns `templateReference`, or a default impact template (GUID bytes in the immediates
    `0x47674ea2e97a20a4/0xc14858f41fc4ae89`), with `ecs::Impact`, a collider when `colliderData` is set, and
    `SequenceEventImpactConfig` (`0x0e19190e`);
  - `0xbc11b989` (probably SpawnEntityPerAggroTarget) [hyp for the name].

  `actor_pay_usage_cost` handles PayUsageCost, `player_control_action_sequence` (0xc8c40) player triggers. The same
  code serves players and enemies. **[dis]**
- Player input is a fixed enum `ecs::PlayerInputType` (56 values: Mainhand*, SpecialAbility*, QuickUse0..7, Block,
  Evade, Jump, Glider, RangedCombat*, …) inside the replicated `PlayerInput.fromClient` (`ClientPlayerInputData`, 952 B,
  plus versioned actions such as `unlockSkillAction`, `itemAction`, `triggerEmoteAction`). A vanilla client cannot
  send a new key. **[refl]**
- Server-side start of a sequence: `ActorInput.triggerContext` (`ActionSequenceTriggerContext` 368 B: runtime id,
  trigger type, input type, cost item, used item, ammunition, …). The writer is `0x369d0` (80 call sites: death
  0x89a64, fall damage 0x8a720, player actions 0xc9aaa, …): `(SequenceRuntimeId* out, ActorInput*, {u32 entity, i64
  time}*, u32 sequenceId, u16 trigger, u8 inputType)`; it clears the context (0x170 bytes at +8), writes
  `{sequenceId, time, entity, callIndex = ActorInput.triggerCallCounter (+0x178)}`, `triggerType` (+0x20) and
  `inputType` (+0x22). Fall damage passes trigger 24 (ExternalAbortAndOverride) and inputType 0x38. The actor's
  sequence system consumes the context in the next step (it reads back 0 two steps later). **[dis] [rt]**: kiln.abilities
  `sequence_play` triggered the Vukah swing a837f190 on a spawned Vukah with no player near: `Actor.sequenceRuntimeId`
  became 0x485a4a65 and the swing's SpawnImpacts ran (2 instances of 0c3a7176, root = the Vukah).

### Skill tree **[data] [refl]**
- One `SkillTreeResource` (108ac23f-…, 78 KB): 243 nodes (Root 12, Attribute 65, ActiveSkill 43, PassiveSkill 123;
  Ranger 74, Mage 74, Warrior 64, Neutral 31) and 312 links (`source`, `target`, `isBidirectional`).
- Node fields: `id` (= FNV of the editor node GUID), `uiPosition`, name/description/perLevel LocaTagIds, icons,
  `impactReference` + `configValues` (172 nodes have a program), `uiValues`, in/out links, `costs` (skill points),
  `type`, `classAlignment`, `maxLevel`, `levelIndex`, `activeSkillUnlock` (5 nodes unlock an Ability item).
- Programs:
  - `player_skilltree` (0xd4780, flags 0x210) handles `UnlockSkillAction` input → `UnlockedSkillNodes` (256 known
    ids, `activeSkillImpacts`, levels, version) and `PlayerSkillsUi`;
  - `handle_skill_impacts` (0xc2d40) spawns the nodes' impacts (attribute and passive effects as programs with
    `SkillIdComponent`);
  - the client draws with `skilltree_ui` (client 0x318460, flags 0x201) from its own SkillTreeResource.
- Gates: item sequences check `requiredSkill` against the actor's unlocked nodes; programs call `IsSkillUnlocked`
  (28 calls).

### Expanding the skill tree (skilltree; server svn 1287369 / client 26430625)
Ghidra 12.1.2 decompiles of the current exes; the game's reflection (`tools/kfc types`); the lab `skilltree` (port
26290, mods/tests/skills-test). Usage: docs/kiln/services/skills.md.

**The two components [refl] [dis]:**
- `UnlockedSkillNodes` (2316 B) is a **slot list by id**: `initialized` +0, `knownSkillNodes[256]` +4,
  `activeSkillImpacts[256]` +0x404, `unlockLevel[256]` +0x804 (level = byte >> 5), `version` +0x904, `changeCount`
  +0x908. NodeSet (`0x91fe90`) takes the first free slot. So 256 is the most nodes **one character** can have
  unlocked, not a cap on the tree.
- `PlayerSkillsUi` (136 B) is derived from it by SkillUiRebuild (`0x92d670`):
  - `skillUnlockMasks` = 4 × u64, **one bit per tree index**: the id → index map at SkillTree+0xf8, bit index;
  - `unlockLevel[100]` +0x20, **one byte per levelIndex**;
  - `changeCount` +0x84.
- The rebuild has no bound check. An index ≥ 256 would write into the level bytes, and a levelIndex ≥ 100 into
  `changeCount` and beyond. An id the tree doesn't know makes it return false.
- So the **hard caps are 256 nodes in the tree and 100 level slots**. The vanilla tree uses 243 nodes and levelIndex
  0..90: 13 native slots are free, 9 of them for nodes with levels.

**The tree singleton [dis] [rt]:**
- Layout of `g38_skilltree::SkillTree` (0x1a0 B, created in world setup `0x234903` = `0x926890(alloc, resource
  system, &config+0x1a0 GUID)`):

  | Offset | Field |
  |---|---|
  | +0x08 | resource system |
  | +0x10 | handle |
  | +0x20 | SkillTreeResource data |
  | +0x2c | resource version (`unlocked.version` is compared with it) |
  | +0x38 | GUID |
  | +0x48 | HashMap node id → node* |
  | +0xa0 | link id → link* |
  | +0xf8 | node id → index |
  | +0x150 | id list by index (reserved 256, grows) |
  | +0x178 | roots |

- The loader `0x96ea80` [`0xec6be0`] runs from the per-tick registry update (`0x23b0a0`, before the ECS step) while
  +0x20 is 0. It gets the data with ResourceData, reserves each map for the resource's counts, and inserts every node
  and link.
- Kiln serves the expanded resource (kiln.assets override) right before the loader runs, and the game builds
  everything from it. **[rt]** "skill tree loaded 261 nodes and 330 links ...: node map 261 of 1024, link map 330 of
  1024, index map 261 of 1024, id list 261 of 512": the game sizes its own maps; only the masks cap the tree.
- Every node of the 312 game links is in its source's `outgoingLinks` and its target's `incomingLinks`. Reachable
  (`0x91f990`) walks both lists: a node is unlockable when the source of an incoming link is unlocked or a root, or the
  target of an outgoing link is unlocked. **[data] [dis]**

**Joins, saves, unknown ids [dis] [rt]:**
- The character save keeps `count, (u32 id, u8 level)*` (the save editor's `player_character` block). `initialized`
  is not saved, so `player_skilltree` runs the join check (`0xe00b0`) for every joining player:
  1. SkillUiRebuild;
  2. connectivity (`0x96f8b0`: BFS from the roots over native lists);
  3. levels (`0x96f900`);
  4. spent ≤ total (unless the free-skills flag `0x9398f0` is set).
- Any failure → the free reset `0xb9a00(iter, 0)`: every id without levels removed, every level 0.
- So **a node id of a mod that is gone resets the player's whole tree** on the next join. **[rt]** simulate: "AddRaw
  0xdeadbeef: ... rebuild False"; after Kiln's strip "rebuild True".
- The check waits (result 1) until the player's skill-point knowledge is there (PointsTotal `0xaa810`): a
  player-template entity (`1_Player`) never gets past it **[rt]** ("UnlockedSkillNodes initialized 0" for ever).
- **A forced tree can fail it [data] [rt]:** the 21 nodes of a forced relearn left out `0xffd5f940`; `0x4475e8dd`'s other neighbours aren't in the
  list, so step 2 fails and each join resets the tree. With `0xffd5f940` in, the same list passes (skills-test, the game's own check).
- Unlearning one node (`0xbbab0`) charges its cost in respec items (`0xb9230(iter, cost)`) and undoes the NodeSet
  without them. A paid respec charges the points spent.

**The client's screen [dis]:**
- `skilltree_ui` (client `0x318540`, flags 0x201; reads PlayerSkillsUi and its own SkillTree) walks the tree's id list,
  and keeps one 0x44-byte record per node in G38UiPlayData (HashMap at +0x449198: level `+0x41`, low bits `+0x42`,
  unlocked `+0x43`).
- It sets "unlocked" from the mask bits, bounded by both 256 and the id-list count. It copies the masks to +0x44b218
  and computes the points shown with the client's PointsSpent (`0xe7b170`).
- So the screen draws whatever the client's own tree holds. A vanilla client with 243 nodes ignores bits past 243,
  but its PointsSpent would read past its node array.

**Who reads the masks (the shadow table's census) [dis]:**

| Function | Call sites (server / client) | Kiln |
|---|---|---|
| IsUnlocked `0x94c480` [`0xea5230`] (id → index → bit) | 50 in 23 functions / 53 in 25 (item sequences' `requiredSkill` `0x53b30`/`0x53c70` ×7 each, the natives, buffs, durability, mining, camera, progress scaling, ...) | hook |
| NodeSet `0x91fe90` [`0xe78d20`] | 3 (+ kiln.progression) | hook |
| Reachable `0x91f990` [`0xe78960`] | 1 | hook |
| PointsSpent `0x9222f0` [`0xe7b170`] | 3 / 4 | hook |
| Reset `0xb9a00` [`0x2ce370`] | 2 | hook |
| Join check `0xe00b0` [`0x2f4110`] | 1 | hook (login guard) |
| skilltree_ui [`0x318540`] | client | post-hook |
| SkillUiRebuild, the level check `0x96f900` | 3, 1 | none: they only see UnlockedSkillNodes |
| connectivity BFS `0x9160a0` (in `0x92e000`) | 2 | none: shadow links stay out of native nodes' lists |
| per-class sums `0x922690`, camera SkillModifier `0x91afd0` | 1, 1 | none (inline; skip shadow nodes) |

- Every query that matters goes through one helper (IsUnlocked). The only inline mask readers are the connectivity
  walk (avoided by the link rule), the camera modifier and the per-class sums.
- A skill impact (`0xb69a0`) is an entity with: SpawnTime, `SkillIdComponent`, `ImpactHierarchy` (the player),
  `Impact`, `DespawnLink` (the player), `DoNotSave`, and for nodes with levels `Level {storage = {level, 99}}`. Kiln
  spawns its shadow nodes' impacts the same way. **[refl] [dis]**
- **[rt]** the shadow path through the game's own input handler (`PlayerInput.fromClient.unlockSkillAction` +0x180,
  `ServerConsumedPlayerInput.consumedUnlockSkillAction` +0x58):
  - "the game's unlock handler put the shadow node in Kiln's table (level 1), not into UnlockedSkillNodes";
  - "IsUnlocked(skilltest_deep_a) is true now, and skilltest_deep_b (linked from it) is reachable";
  - "the game's PointsSpent adds the shadow table: 0 -> 6";
  - "the game's respec ... clears the shadow table too".
- Per build (kiln#175, 12-01): player_skilltree's input handler reads `[PlayerInput+0x188]` (versionData) against
  `[ServerConsumedPlayerInput+0x58]`, then `+0x185` (reset), `+0x184` (unlearn) and `+0x180` (skillId) before its
  unlearn/unlock calls, byte for byte the same on server 26430253 (`0xd47c0`) / 27054986 (`0xd64d0`) and client 26430625
  (`0x2e8820`) / 27054636 / 27063612 (`0x2eb950`); sigdb `skills/input.unlock` captures the `+0x180`. The reflection agrees
  on all five: `PlayerInput` 1472 -> 1480 B on the 12-01 builds because `ClientCursorInput` grew 168 -> 176
  (`selectObjectAction` 24 -> 32), after `unlockSkillAction` (+0x178 in `ClientPlayerInputData`, which grew 952 -> 960).
  `PlayerState` grew 96 -> 104 (`processedActionbarSelectionVersion`); `UnlockedSkillNodes` 2316, `PlayerSkillsUi` 136,
  `PerkContainerNew` 2 and `SlotSelection` 216 did not change. **[refl] [dis]**
- **A hosting player's input is not a clientless lab entity's input** (review of kiln#175). `players/InputApply` on
  server 26430253 / 27054986 (`0x600ff0` / `0x604cd0`) and client 26430625 / 27054636 / 27063612
  (`0x9653e0` / `0x96bbf0` / `0x96bb60`) selects an unconsumed queued packet at the world's step (or the newest older
  eligible packet) and copies its entire component payload into the entity's `PlayerInput`, not just its movement.
  On client 27063612 the component lookup is at `0x96bf22`, the payload copy at `0x96bf3a`; the host has this same
  server-world receive/apply path. The client's `client/InputMessage` (`0x3ad230`) gets `ClientPlayerInput` and sends
  its `data`, which contains `unlockSkillAction`. A direct server-side edit does not change that client-owned source.
  The skill handler (`0x2ebaad..0x2ebb3b`) compares versions for inequality, runs reset/unlearn/unlock, then stores
  the input's version into `ServerConsumedPlayerInput.consumedUnlockSkillAction` **even if the action failed**. Thus
  a packet can erase an injected request before it runs, or restore an old client action whose version now differs
  from the synthetic consumed version and replay it. This is static evidence, not a hosted-client runtime test.
  `GameTree.GameRequest` ops 0-2 therefore refuse client-owned entities (host and remote) before writing, and refuse
  when `kiln.players` live ownership records cannot be read. Clientless diagnostic entities keep the reflected path;
  the earlier round-trip labs prove only that clientless path, not a real player's paid respec. **[dis] [host test]**

#### The client side of a skill request
(skills-client-request, 12-01; client 26430625 `5d9ef2f1…`, 27054636 `9dc2f50d…`, 27063612 `20f1d447…`; static: capstone
over read-only copies, the build records, `sigdb/types/client`; `out/skills-client-request/static/trace.txt` and
`tools/sigport/tests/test_client_skill_input.py`.) Used by `kiln.client.skill_input` / `ClientSkills.Unlock`
([services/skills.md](../kiln/services/skills.md#from-the-local-players-client-unlock-unlearn-reset)).

| | 26430625 | 27054636 | 27063612 |
|---|---|---|---|
| UI command dispatcher: case 0x4e posts `UnlockSkillEvent`, 0x4f `UnlearnSkillEvent` (16 B: `timeStamp` from the client game, `playerEntityId` = the local player, `skillId` = the command's) | `0x85d4a6` / `0x85d4fe` (fragment `0x85c81a`) | `0x86391b` / `0x863973` (fragment `0x862c6a`) | `0x8638db` / `0x863933` (fragment `0x862c2a`) |
| the event-type ids both read (globals) | `0x152b4f0` / `0x152b4f4` | `0x155c098` / `0x155c09c` | `0x155d098` / `0x155d09c` |
| the input action writer (`esi` = input object `+0x65c`, the local entity; `r14` = its `ClientPlayerInput`) | `0x3af670` | `0x3b3f70` | `0x3b3f70` |
| its unlock block's version store / unlearn block's | `0x3b12b6` / `0x3b1388` | `0x3b5bcb` / `0x3b5c9d` | `0x3b5bcb` / `0x3b5c9d` |
| the stamp (`mov eax, [rcx + step]; ret`, = `client/WorldStepOf`) | `0x9bd990` (+0xe17e9c) | `0x9c40d0` (+0xe19a9c) | `0x9c4040` (+0xe19a9c) |
| the client frame: writer / input message / action writer calls | `0x87a778` / `0x87a810` / `0x87a94d` | `0x880b81` / `0x880c1a` / `0x880d5b` | `0x880b41` / `0x880bda` / `0x880d1b` |
| kiln.client's observation (`client/InputObserved`, in the writer) | `0x3af55f` | `0x3b3e5f` | `0x3b3e5f` |

- **The path to mirror** **[dis]**: a skill screen's button sends UI command 0x4e (unlock; skill 0 = reset all, the Flame
  Altar's reskill) or 0x4f (unlearn, the respec tree's); the dispatcher posts the event into the client world (the input
  object's event writer, size 16). Two more posts of each event are the event types' own allocation thunks (no direct
  caller). The **input action writer** runs after the step's input message and the client world's programs (step 5 of
  the client frame, docs/re/client.md "The local input path"); for each queued event whose `playerEntityId` is the local
  player's it writes `unlockSkillAction`: `version` = the client world's step counter first, then `skillId`, then for an
  unlock `unlearnSkill = 0`, `resetAllSkills = (skillId == 0)`, for an unlearn one 16-bit store `unlearn 1, reset 0`.
  The last event of a step wins (one action per step); nothing clears the action afterwards.
- **What goes out** **[dis]**: the next step's input message copies the whole `ClientPlayerInputData` (960 B on the new
  builds, 952 on 26430625) out of the record; so every later message carries the action with the same version until the
  next one replaces it. The server (`players/InputApply`, above) takes one queued input per step, the newest older one
  when it is behind (older ones are dropped), and the handler runs a version once. An action replaced in the record before
  any message with it was applied never runs. Standing unchanged for any fixed number of local observations does not
  prove delivery or consumption: on resumption after a long stall the server can discard every older queued input.
- **No per-action consumed version comes back** **[refl]**: `network_consumed_player_input` copies only
  `ServerConsumedPlayerInput.inputConsumer` (digital consumption) into `NetworkConsumedPlayerInput`, which adds no field;
  the per-action `consumed*` versions stay on the server. `player_skilltree` is host-only (flags `0x210`): a joined
  client does not predict an unlock; the change reaches it as the replicated `PlayerSkillsUi` (masks, levels,
  `changeCount` +132). A host reads the hosted world's `ServerConsumedPlayerInput` directly (ids are shared).
- **Kiln's version** **[dis] [host test]**: the game stamps an action with the counter of the frame whose step 5 wrote it,
  so the version the step before (the counter at the observation minus one) is never stamped again once the observation
  saw the record unchanged since its previous visit (the action writer of that frame wrote nothing). It is above every
  version the record held, so it never equals the server's consumed one either. Stamping the current counter instead would
  collide with a click the player makes in the same frame (step 5 stamps that counter after Kiln's write): the server would
  drop the second action as already consumed.
- **On a hosting client** the message goes to the in-process server world through the same receive/apply path, so the
  same rules hold and the hosted world's consumed version confirms exactly.
- **Review correction (review-skills-client-request)** **[dis] [host test]**: `NetworkConsumedPlayerInput` inherits
  only the 24-byte `BaseServerConsumedPlayerInput.inputConsumer` (digital consumption), not an input tick or action
  receipt. A joined client's 60-visit wait cannot protect the player's previous action. The regression holds the server
  for 70 visits, then resumes its newest-input selection: the old producer loses the player's click. Kiln now replaces
  a nonzero action only with an exact, same-session hosted consumed-version sample; joined requests are unavailable with the missing-acknowledgement reason. `Applied` is only a hint and `Delivered` is unconfirmed, not permission to overwrite. Joined loadout chaining
  needs a real acknowledgement path, not a longer timeout.
- **Write gate:** the producer checks the matching live client session/world, kiln.ui's Play/InGame screen, the reflected
  `NetworkActor.currentState` (`Dead`, `Spawning`, `IsReadyForGameplay` by enum name) and absence of `Teleport`. A missing
  source refuses the producer; a temporarily unsafe state waits without writing and invalidates the previous idle visit.
- **Not seen yet:** no client ran this. Screen-state freshness, life/teleport replication and real networking remain
  client-test obligations; the static trace and host stand-in are not runtime proof.

**Why not grow the components:**
- PlayerSkillsUi and UnlockedSkillNodes are fixed-size reflected components, replicated (the network serializer
  works from the type's layout) and saved (UnlockedSkillNodes in the character file).
- Growing them would mean changing the ECS type registry's size, every archetype chunk holding them, the replication
  and save serializers, and every reader that hard-codes 256 / 0x20 / 0x804 (the census above). It would also make
  every character saved on such a server unreadable for vanilla servers and clients.
- The shadow table changes no layout and no save. Its cost: 7 hooks on the client, 6 on the server.

**In a client [rt]** (client 26430625, a hosted local game):
- The client's own SKILLS screen draws Kiln and shadow nodes from the served resource, and its input works for them.
  kiln.log: "the new world's skill tree loaded 263 nodes and 332 links (expected 263 / 332, Kiln's resource)", once for
  the hosted server world and once for the client world. Space unlocks a shadow node: "skills: shadow node 0x7cb432ed
  of entity 1: level 0 -> 1 (the game's skill tree)".
- The game's UI has no free respec: unlearning and respec cost respec items, also for Kiln nodes.
- The session found two gaps in Kiln.Skills, not in the game. Both are fixed and lab-tested, not yet client-tested:
  - a hosted game's request for a data-only Kiln tree had no scheduler to run on, so Ember Arts reported "the server
    does not have Kiln talent trees";
  - kiln.players reports the host of a local game with Steam id 0, so its shadow table and talent state lasted only the
    session. The save key is now the Steam id, else the account id, else 1 for the host.
- Details and the manual test: docs/kiln/services/skills.md, "What a client shows".

**Attribute references [rt]:**
- The game's attribute nodes use one program (`937e39f4`) with an AttributeReference config (`0x36f0ee47`) and an
  amount (`0x0a0c87e7`).
- The GUIDs, matched in the lab through each attribute component of a player entity:

  | Attribute | GUID |
  |---|---|
  | Strength | `64810163-…` |
  | Constitution | `0b1ceec5-…` |
  | Intelligence | `2609852d-…` |
  | Spirit | `0e31beac-…` |
  | Dexterity | `4be83310-…` |
  | Endurance | `6bd1a147-…` |

### The skills registry (dev.32; server 26430253 `f0d824be…`, client 26430625 `5d9ef2f1…`) **[refl] [data] [dis] [lab]**
What schema/registry/skills.json and regmap/common/skills.json rest on.
- **Entries.** The one `SkillTreeResource` (`108ac23f-…`, 78,424 bytes) holds `nodes` (243 `keen::SkillTreeNode` of 140
  bytes) and `links` (312). A node has no debug name and no GUID member: `id` (`+0x00`, a `SkillNodeId` = FNV-1a-32 of the
  editor's node GUID) is its 32-bit id, so a node is `game:skill_<id>` (kiln.gamedata's `skill_<id>`, the catalogs' name).
  The node layout is the same on both exes: `costs` u16 `+0x84`, `type` u8 enum `+0x86` (Root, Attribute, ActiveSkill,
  PassiveSkill), `classAlignment` u8 enum `+0x87` (Warrior, Mage, Ranger, Neutral), `maxLevel` u8 `+0x88`, `levelIndex` u8
  `+0x89`, `activeSkillUnlock` `+0x28` with `activeSkillUnlockRef` `+0x18`. Data: costs 0 (12 nodes, the roots), 1 (124),
  2 (40), 3 (43), 4 (16), 5 (8); maxLevel 0 (152) or 3 (91); 5 nodes unlock an ability item.
- **When the game reads `costs`.** The world's `g38_skilltree::SkillTree` builds its node map once per world (the loader
  above), and the map's values are pointers into the resource's data (`+0x20`), never copies: NodeById returns the node
  inside the resource. PointsSpent (`0x9222f0` [`0xe7b170`]) reads each unlocked node's `costs` through it at the unlock
  check, the join check and a respec; kiln.skills' tree dump reads the cost the same way (NodeById, `t_tree`). So a write of
  a node's `costs` in the resource the tree was built from is what the next unlock, join and respec count: read now.
  **[lab]** registry-proof-test (dev.32): the game's own PointsSpent over a scratch tree holding only the probed node
  (GameTree.Simulate) and the tree's NodeById cost follow a registry write at once (the proof's `effects`). kiln.gamedata's
  `skills` section has always written the same member (`"skills": {"0x4475e8dd": {"costs": 0}}`, Free Airborne
  Architect).
- **Which bytes.** kiln.gamedata's skills entries point into the resource kiln.assets resolves at the world's start: the
  game's own, or, when a mod adds nodes through kiln.skills, the expanded copy kiln.skills serves before the world's loader
  runs (kiln.assets resolves the override). A world built before the override was served would hold the old bytes; kiln.skills
  serves it before a world's tree loads (skills.md "When it takes effect").
- **A joined client.** The client builds its own tree from its own resource with the same loader (`0xec6be0`), its node map
  pointing into that resource. The content sync sends kiln.gamedata's skills slots that differ from the game's (packs.cpp's
  export: `skills` section, the registry's layer included, gd_value_slot registers it), and a Kiln client writes them into
  its resource: its screen and its own PointsSpent read the new cost. A vanilla client keeps its own costs (its screen
  shows them; the server's unlock check decides).
- **Saves.** A character's save keeps unlocked node ids and levels, never costs. The join check (`0xe00b0`) counts the
  unlocked nodes' costs against the character's points: a raised cost can put a saved character over them, and the game
  resets the whole tree for free at that join (registry/saves.cpp `skillTree`, warn). `maxLevel` and the links stay
  read-only (a saved level above a lowered maxLevel, or a node cut off from a root, resets the whole tree too).
- **Values (dev.32 R3c: `skills.amount`, `skills.amountPerLevel`).** 151 nodes hold the amount config `0x0a0c87e7` (the
  program variable every attribute and most passive nodes read: how much the node gives), never twice, in five storage kinds:

  | Kind (array) | Nodes | Of them | `value` | `scaleFactor` |
  |---|---|---|---|---|
  | `Sint32ImpactConfig` (simple) | 76 | 59 attribute nodes, 16 active, 1 passive; none with levels | 1 (59), 5..100 | – |
  | `FloatImpactConfig` (simple) | 10 | 7 passives without levels, 3 with | 0.08..0.5 | – |
  | `ScaledFloatImpactConfig` (scaled) | 60 | 56 passive + 4 active, all with levels (maxLevel 3) | 0.0 | -1.0..5.0 (0.05 and 0.1 on 15 each) |
  | `ScaledSint32ImpactConfig` (scaled) | 4 | passives with levels | 0 | 1.0 (3), 60.0 |
  | `ScaledUint32ImpactConfig` (scaled) | 1 | a passive with levels | 0 | 1.0 |

  Every scaled one has `function` Linear over the node impact's own attribute `bbf879a8-…` (its level: a skill impact of a
  node with levels carries `Level {level, 99}`, section 4 above; **[inf]**), so a node with levels gives about `scaleFactor`
  more at each level, over a `value` of 0. No amount config has a loca tag and no node holding one has a `uiValues` row: no
  tooltip value follows (the skill screen's texts are loca strings).
  - *Fields.* `amount` is the config's `value` (whole numbers on the Sint32 kinds: a fraction is refused, never rounded, as
    items' costs; ScaledUint32 takes no negative number); `amountPerLevel` is a scaled config's `scaleFactor` (a float on all
    three scaled kinds). A node without the config reads both null; a node with a simple one reads `amountPerLevel` null.
  - *When the game reads them.* A config's value is copied into each impact instance as it starts (section 1, "Binding at
    instance start") **[dis]**; a node's impact is started by `handle_skill_impacts` (section 4 above) when the node is
    unlocked, and for a character's unlocked nodes when the character comes into a world **[inf]**. So an edit reaches a
    character's node effect the next time its impact starts (an unlock, a join); an impact already running keeps the values it
    started with. The same as `perks.value`: `now`, with that said in the field's doc.
  - *Which bytes, who follows.* The configs are blob arrays inside the skill tree resource the world's tree points into
    (above), the same bytes kiln.gamedata's `skills` section edits (`configValues.0x0a0c87e7`,
    `configValues.0x0a0c87e7.scaleFactor`): the registry's layer goes there, and the content sync carries it to Kiln clients
    as the section's own. The effect runs on the server (attribute and buff results replicate) **[inf]**.
  - *Saves.* None: a save keeps unlocked ids and levels, never config values.
- **Links (dev.32 R3c: `skills.links`, read-only).** The 312 links (`SkillTreeNodeLink {id, sourceNode, targetNode,
  isBidirectional}`, 16 bytes; all `isBidirectional` false) are each in their source's `outgoingLinks` and their target's
  `incomingLinks` (blob arrays of link ids). Reachable (`0x91f990`) walks both lists through the tree's link map (built once
  per world from the resource, its records pointing into it): a node can be unlocked when one node it is linked with,
  either way, is unlocked or is a root. So `links` is the nodes linked with a node (sources of its incoming links, targets
  of its outgoing ones): 1 to 7 per node on this build, read at every unlock check and by the join check's connectivity
  walk (`0x96f8b0`).
  - *Writable since dev.32 G6b.* A link edit changes three lists (both nodes' lists and the links array), and the world's
    link map is built once per world, so a new link id is never in it before the next world: a link added between game nodes
    is kiln.skills' (a link definition, built into the tree at the start). A link taken away needs no new id: the registry
    writes both nodes' lists without it, in the resource the world's tree points into, which Reachable and the join check's
    connectivity walk read at every check **[inf]** (from the walk above; not yet seen in a lab); the link record stays in the
    links array (a client's screen draws it). A removal that would cut a node off every root is refused, since the join check
    answers a cut-off unlocked node with the free reset of the whole tree (above: "Joins, saves, unknown ids").

### Perks **[data]**
365 `Perk` resources, listed by `PerkCollectionResource`. Two kinds:
- simple attribute buffs with `damageModifier`/`perkArmorSetup` and no program, e.g. `Perk_Damage_Ice`;
- programmed perks, e.g. `Perk_OnKill_Restore_Durability` → b000cad2-…: forEachHitEvent → getRoot/isSameEntity →
  wasKillingBlow → fetchAttribute(DurabilityMax) → add → set.

Items carry 5 `perkReferences` + `perkIds`. `equipment_impacts` (0x147330) creates perk and gem impacts from
`PerkContainerNew`; `apply_armor` and `rebalance_perks_and_level` read the PerkRegistry. **[dis] [rt]** per item in an equipment slot
(`0x145570`): for i < `unlockedPerks`, a perk with a program gets an impact entity (`equipmentImpacts[slot].perkEntities[i]`); locked ones get
none, and a new item has none unlocked, whatever its rarity. Leaving the slot destroys them; a hotbar switch does (slot 0 follows the selection).
Lab `perkhit-test`: "perk entities [0,2601,2602,0,0]", "another hotbar slot: the perk's program is gone", "2602 -> 2617".

The one on-hit program (`usedStreams` OnHit), `4abf7534-…` (all seven `Perk_OnDamage_Dealt_Debuff_Poisoned_T*`): for each hit: same root?
`hasWeaponCategoryType([Dagger])`, enemy faction, `ChanceSkill` 0.3 with the skill `f21866ab-…` else `ChanceValue`, applyBuff(`BuffType`). The weapon check is why
it does nothing on a sword. `applyDamage` with an empty AttackCategoryMask returns without a hit. **[dis] [rt]**

### Buffs **[data] [emf]**
- 274 BuffTypes in `BuffTypeCollectionResource` 02022e86-… (`buffMap` hashed index + `buffs`): Buff 127, Debuff 118,
  Food 17, TerrainDebuff 11, Rested 1; 223 with a program, 45 saved.
- A buff is its own entity with `BuffComponent` (60 B) under the target's `BuffContainer` (4 food + 16 + 16 + rested +
  terrain slots). It is applied by the ApplyBuff native, `actor::ApplyBuffEvent` (sequence event, can override the buff
  and pass impactValues/damage) or `applyBuffCore` (0x15e130, client 0x3b3460).
- `BuffNetworkData` {lifetime, end, buffTypeId, level} replicates for the UI.
- `getBuffType` (0x933710, client 0xe8c4e0).

### Attributes
Health, Mana, Stamina, SpecialAbility and the ~50 modifier attributes are AttributeComponents (docs/re/combat.md).
Abilities change them through `applyAttributeValue`/`changeAttributeValue`/`setAttribute`. Clients see
`NetworkPlayerAttributes` (256 B: armor, base attributes, movement speeds, crit, damage mods, susceptibilities),
`NetworkHealth`, `NetworkDurability`. **[refl]**

## 5. Animations **[data] [refl]**

| Resource | Count (client = server) | Content |
|---|---|---|
| `JointAnimation` | 5,461 / 5,461 (169 MB) | `hierarchyHash`, `positionFactor`, `positionTangent`, `scaleFactor`, `headers` (segments of ~63 frames: frame range, used/non-constant orientation, position and scale joints), `data` (16-byte `vf32_data` blocks: quantized SIMD), `fps` (60), `frameCount`, `jointCount`. Example dfce565d-…: 399 frames, 102 joints, 7 segments, 5,846 blocks |
| `RootMotionAnimation`, `LveAnimation` | 578 / 578 each | root motion (float4/float3 keys); LVE tracks |
| `anim_graph::runtime_graph::AnimationGraphResource2_0` | 279 / 278 | parameters (float/uint/int/bool/id), `hierarchy`, 36 slot bones, `nodeDefinitions` (variants: StateMachine, StateMachineState, Transition, SampleAnimationClip, BlendSpace_1D, LayerBlend, SelectPoseBy*, IK solvers, Retarget solver, …), IK chains, sync nodes, feet IK |
| `ModelHierarchyResource` | 257 / 246 | skeleton: joint name hashes, parent indices, skin matrices, default pose (player: 87b29df6-…, 102 joints) |
| `anim_graph::RetargetDataResource` | 3 | bone scale/elongation factors |
| `AnimationSequenceContainer` + `SequenceResource` | 2,896 + 2,901 | notifies inside clips: SfxNotifier 7565, FoleyEffect 1344, EnvironmentEffect 1324, foot planting 1190, cloth 533, VfxNotifier 343, TriggerNoise 131. **Only presentation and noise** |

- **The player graph** 21319e83-… has 2,944 nodes, among them 1,064 SampleAnimationClip, 396 states, 72 transitions,
  293 + 118 IdParameterEquals conditions and 107 SelectPoseByParameterId.
- **How a sequence picks an animation.** `actor::SetAnimationEvent.animationName` is a StateId GUID. Its FNV
  (`0xa34996b4` for the Fireball cast) is the value the graph's id parameter `1563163402` is compared against
  (IdParameterEqualsConstant / …List nodes in the player graph; found only there).
- **State replication.** The server writes `ServerAnimationGraphInput` (state hash, inputs, overlays);
  `server_to_network_animation_graph_input` copies it into the replicated `NetworkAnimationGraphInput`; the client turns
  it into `ClientAnimationGraphInput`. The client animates from **state ids and inputs**, not clips. **[refl]**
  (program names/flags: server 0x1099c0, client 0x3415d0 flag 0x1)
- **Clip nodes.** `SampleAnimationClipNodeDefinition` (212 B):

  | Field | Meaning |
  |---|---|
  | `animation` | JointAnimation reference |
  | `rootMotionAnimation` | root motion |
  | gender alternatives | |
  | `animationDuration` | |
  | `loop` | |
  | `speedController` | raw `speedMultiplier` (1.0 in all 1,064 player clips) or an input-driven factor |
  | `hasSequences` / `sendEvents` | the clip's notifies |

- **Weapon sets.** `ItemInfo.equipment.primaryAnimationSet` (None, SingleAndShield, SingleNoShield, DualWield,
  TwoHanded, Bow, Staff, Wand, GreatSword) and `secondaryAnimationSet` (None, Bow, StaffCast, WandCast) go into the
  `EquipmentAnimationSets` component (2 B), which graph inputs read (`actor_trigger_jump_land_animation` reads it). The
  attacks themselves come from the item's sequences.
- **What the server needs.** Hit timing is **sequence time** (SpawnImpact/SpawnEntity events at fixed times), not an
  animation notify. The server still evaluates the graph (`server_update_animation_graph_2`, root motion,
  `RootMotionWarpEvent`, slot transforms for SpawnImpact `attachmentSlot` colliders and `GetSlotTransform`). So a
  changed clip changes the server's root motion and melee hitbox positions. [refl] [hyp for the slot dependence]

## 6. Server, clients, networking

| Thing | Server | Vanilla client | Tag |
|---|---|---|---|
| resources (programs, sequences, templates, items, perks, buffs, skill tree, arsenals, animation clips and graphs) | all, byte-identical to the client | its own copy | [data] |
| VFX, SFX, render models, UI textures | none (0 VfxResource / SoundResource / RenderModel / UiTexture) | yes | [data] |
| Impact programs, hits, buffs, costs, attributes | run here (server-only components) | results only | [emf] [dis] |
| entities spawned by abilities (projectiles, AoE) | created | created by **template GUID**; drawn from its own template (VFX, model) | [hyp, strong: the spawn path replicates templates] |
| animation | graph evaluated (root motion, slots) | plays the replicated **state id** with its own graph and clips | [refl] |
| sequences | timed gameplay events | `NetworkActor` (`sequenceRuntimeId`, `usedItemId`, `triggerType`, masks) replicates; `actor_client_play` (client 0x2652d0, flag 0x1) plays the client's own sequence copy for notifiers (VFX/SFX/camera) | [refl] [hyp for "own copy"] |
| tooltips | – | `ItemInfo.uiValues`, `uiBuffValues`, `Perk.uiValues`, skill `uiValues`: display-only and client-side; paired with configs by `locaId` = FNV(`locaTag`) | [refl] [data] |
| prediction | authority | a prediction world (kind 1, 80–90 Hz) exists; which actor/cost programs it runs for the local player is **unknown** | [hyp] |

Consequences:
- A server-side number change (damage, mana cost, durations, radius, which existing template a config spawns, buff,
  ability cost) is correct for vanilla clients. They only show stale tooltips and possibly predict with vanilla costs.
- A server-side **timing** change in a sequence makes the server act at the new time while vanilla clients play VFX and
  animation at the old one.
- New GUIDs (templates, sequences, buffs, programs) work on the server. A vanilla client cannot draw an unknown template
  or buff icon: it needs Kiln with the definitions, the same rule as new items in docs/kiln/services/content.md.

## 7. Live editing: where the bytes are and when a write applies
- Resources are resident and read-only:
  - item, recipe and loot data sit in a ~450 MB `PAGE_READONLY MEM_PRIVATE` allocation (content.md) **[rt]**;
  - the arsenal registry points into its resource data in a ~160 MB read-only region **[peer-rt]**;
  - template components are one shared read-only copy per template; a VirtualProtect write "showed up at once in
    existing and newly spawned Vukahs" **[peer-rt]**.
- kiln.assets finds any resource's data by key (`game_handle`/`game_data` inside native/services/assets), so the
  address of any resource is reachable. No public "address of" call exists yet.
- When a write takes effect:
  | Data | Takes effect | Tag |
  |---|---|---|
  | config values in items, templates, sequence events, buffs, skills | next instance (impact_initialize copies at start) | [dis] |
  | costs (`PayUsageCost` + cost item's impactValues) | each payment | [dis] |
  | template components | live: spawn and shared reads | [peer-rt] |
  | sequence events | next playback | [hyp: read from the resource while walking the window, `0x34520`] |
  | program `code` | every run, including running instances (dangerous) | [dis: runImpact fetches the program each call] |
  | program `data` | new instances only | [dis] |
  | animation graph data | unknown: may be baked into per-entity graph instances | [hyp] |
- Size changes (more events, more config entries, more buffs) need BlobArray re-pointing (kiln.content's recipe-list
  technique). New entries in indexed collections need the index updated as well: ImpactRegistry map, BuffTypeMap,
  skill ids in `UnlockedSkillNodes`.

## 8. Open questions
1. Which programs the client's prediction world runs for the local player (costs, sequences, ranged weapon), i.e. what
   a vanilla client predicts when the server's cost or timing differs (real client).
2. ~~The writer of `ActorInput.triggerContext`~~ answered (§4): `0x369d0`; kiln.abilities `PlaySequence`. ~~Why a
   server-started sequence stops on a player~~ answered (§9): keep-alive gates, not prediction; the player's own
   vanilla client shows them (session). Open: the used item / ammunition in the trigger context for real casts.
3. Meaning of item configs `0x41a7d373`, `0x4e133b42`, `0xbc34a504`, `0x1e8302eb` (not program variables: C++ readers in the ranged-weapon programs?). `0x579b2657` and `0x63d242a0`: §2.
4. The JointAnimation codec (`vf32_data` quantization, segment layout), needed for new clips (L4).
5. Animation graph instances: are clip references and speed multipliers read live from the resource?
6. How the client resolves a spawned entity's visuals (template GUID through the replication of creation;
   docs/re/network.md has the channels only) and what it does with an unknown template GUID.
7. Whether `ImpactConfiguration` on a spawned entity is copied from the template or read through the template (both
   would give "next spawn").
8. Collision events for Kiln-spawned impacts near a player (the lab has none): does a Kiln-spawned
   `Explosion_Player_Spell_Fireball_1` damage enemies when a player is near? Does `ImpactHierarchy` (root = player)
   give the hit to the player (XP, faction filters)?

## 9. Sequences on player characters (server svn 1287369, lab `ai-anim` port 26210)

Session #7 saw `PlaySequence` set a player's `Actor.sequenceRuntimeId` to the Fireball cast for about 10 steps, then
nothing (no animation, no mana). The cause is the sequence, not the player:

- **The game's own path for a server-started sequence on a player is the one Kiln uses [dis].** Emotes:
  `player_control_not_predicted` (#43, `0xcfa60`) compares `PlayerInput.fromClient.triggerEmoteAction` with
  `ServerConsumedPlayerInput.consumedTriggerEmoteAction`, looks the emote up in the `EmoteRegistry` (`EmoteResource`
  `ba29e2d5-…`: 11 `{emoteId, chatMessage, actionSequence}`, e.g. `Ability_Player_Emote_Greet` 13fd798d-…) and calls
  the TriggerSequence helper `0x369d0(…, sequence, trigger 22 ExternalTrigger, inputType 0x38)`: the same call, trigger
  and input type as `PlaySequence(…, abortCurrent: false)`. Emotes are not predicted ("not_predicted"): every client,
  the emoting player's own included, plays them from the replicated `NetworkActor`.
- **Keep-alive gates [dis].** The event walker (`0x34980`) handles `KeepAliveEvent` (`0xc6b36da5`) by storing its
  `keepAliveMask`/`abortMask` (`+0x60`/`+0x68` in the event) in the playback context (`sequenceKeepAliveMask`
  `Actor+0xbe8`, `sequenceAbortMask +0xbe0`); `0x36620` checks them **every step** from then on: the sequence ends
  unless the effective state `(Actor.currentState +0xbf8 | playback.setStateMask +0xbd0) & ~unsetStateMask +0xbd8`
  (`0x3b770`) has every bit of the mask. A later KeepAliveEvent replaces the requirement (an empty mask clears it).
  `LoopEvent` (`0xb52eef3f`, `+0x60` mask, `+0x70 jumpToLoopEndOnAbort`) leaves its loop when the mask drops and
  repeats it while the mask is held at its end. For players the masks are input states set by the ranged weapon
  program: `InRangeCombat` 25, `InRangeCombatPreparing` 26, `InRangeCombatShooting` 27 (`keen::actor::StateFlag`).
  The Fireball cast `deff43ba` has KeepAlive InRangeCombat at 0.2 s and InRangeCombatShooting at 0.4 s, loops
  [0.2, 0.4) Preparing and [0.533, 1.966) Shooting, and its animation event at 0.4 s: without held input it ends at
  0.2 s, before its animation and its cost (0.65 s). Session #7's result exactly.
- **Survey [data]:** 257 player sub-sequences; 87 have KeepAlive events, 106 Loop events. Gated: staff casts (57),
  bows and ranged specials, fishing, run-start turns. Not gated: emotes (10), melee (1H 12, 2H 32, dual 10, melee
  specials 45), wand attacks (29: loops only, skipped without input), unarmed, torch, consumables, hit reactions.
- **Lab, a player-template entity [rt].** Spawning `1_Player` (c3db66d6-…) gives a server-side player character
  (`Actor 3832 ActorInput 456 PlayerInput 1472 NetworkActor 208 PlayerState 96`) whose actor/sequence programs run
  like a joined player's (no client behind it; it does not stream terrain). abilities-test:
  ```
  PASS the Greet emote plays on the player character for 92 steps (3.83 s) ... (NetworkActor.triggerType 22)
  PASS a melee attack (Attack_Player_Unarmed_Fists_LightChain01, 1.68 s) plays on the player for 41 steps (trigger 24)
  INFO Fireball cast: 5 steps without the hold, 46 with it (replicated states seen 0x40000e000000)
  PASS a bow shot: 4 steps without the hold, 18 with it (0.8 s = 20)
  ```
- **Kiln's hold** (`native/services/abilities`, "held sequences"): with `SequenceOptions.HoldInputs` (default) Kiln
  parses the sequence's KeepAlive/Loop events (resource bytes through kiln.assets), ORs the needed bits into the
  running sequence's own `setStateMask` a little ahead of each gate, lets a loop's own bits go just before its end (it
  plays once; when the loop needs nothing beyond the sequence's requirement, that release ends the sequence, as a
  player's release would), and takes back only the bits it added. The bits replicate (`NetworkActor.setStateMask`
  `+0x28` carried `0xe000000` during the cast). A held cast spends what the sequence spends (PayUsageCost reads the
  used/cost item: the lab entity has no staff, so nothing).
- **In a client [rt]** (vanilla client joined the lab, the player's own character): emotes started this way animate
  on the player's own screen, a melee special (greatsword whirl) swings with the game's hit markers, the held staff cast
  shows its pose and the sequence's ammunition HUD (client-side events of the replicated sequence). Mana stayed 255: the
  trigger context's `usedItem`/`usedAmmunition` (+0x30/+0x44) are empty, so PayUsageCost and the ammo spawn have no item
  (open: fill them from the actor's equipment).

## Facts for programs Kiln generates **[dis]** (server build 26430253, svn 1287369)
- **A used item's damage.** `0x192250` writes the item's power into a program's first variable of type `impact.DamageSetup`. The scan at `0x98c9d0` compares the type (`0x4af58ef7`) and never the config id. So any program run with `ImpactItemConfig` has its first damage overwritten when the used items' power is not 0, bound to a config or not. Kiln.Blocks keeps that variable for the main hit, or for nothing.
- **Buff references are hashes.** `applyBuff`, `removeBuff` and `hasBuff` run FNV-1a over the 16 bytes (`0x40720`) and go on with the id; nothing else reads the GUID. `BuffType` records hold only the id, and only the references found in items, perks and sequences give a GUID, for a few of the 274 buffs. So any 16 bytes with the right hash refer to a buff (`BlockIds.WithFnv`). Lab: frost slow by its id is applied and removed this way.
- **Arguments read with no check.** A native reads `args[i]` through a pointer it leaves null when the argument is unconnected. Most test a flag first and return an error; some do not, and the process dies. `natives.json` marks those `"unchecked"` (74 arguments of 42 natives, found by a scan of the decompiles and kept only where all 571 vanilla programs connect the argument). `hasAttackCategory.matchAll` (`0x1885d0`) took a lab down.
- **Consuming with no used item.** The spawn path `0x42390` reads `ItemRegistryFind(id)+0x42c` with no check (`0x42586`), so a `consume` event with no used item takes the server down. The cost payer `0x40d00` returns when there is no item, so `PayUsageCost.consume` is safe: 75 vanilla staff events have it on. Events with `consume` on, of 2,157 sequences: SpawnEntityEvent 79, PayUsageCost 75, SpawnImpact 15, ApplyBuffEvent 11, PlaceVoxelObjectEvent 1.
- **Item clones share lists.** A clone made by copying `ItemInfo` and rebasing its offsets still points at the base's lists, so a change to one of their elements changes the base and every other clone. kiln.content now copies every list per clone.

## 10. Read times of the buffs and abilities registries (dev.32; server f0d824be, build 26430253) **[dis] [data]**
Evidence for `regmap/common/buffs.json` and `abilities.json` (docs/kiln/modding/registries/buffs.md, abilities.md). Capstone over a
read-only copy of the server exe; RVAs of this build.

**Buffs: applyBuffCore `0x15e130`** (callers through GetBuffType `0x933700`, e.g. `0x5de2b` at `0x5e221`/`0x5e25a`). Its fourth
argument is the `BuffType*`:
- `+0x49 despawnOnDeath` with ActorStateTest 7: a dying target gets no buff (`0x15e19d`).
- `+0x08 defaultLifeTime` at every application (`0x15e249`), replaced by the caller's own time (`[r12+0x60]`) or by a duration
  config of the used item (`ItemInfo+0x5f8`, found by `0x994a70`, its value at `+0x50`): **read now**; an applier with its own time
  overrides it.
- `+0x05 applyType` when the target already holds a buff in the slot found by `0x161540` (`0x15e46e`): another buff type there
  is always treated as `Replace` (3). `Invalid` (0) returns result `0x11` (nothing applied); `ResetTime` (1) writes the running
  buff's new end (`0x15e6af`: WriteOther, ProgramTime, `[rdi+8]`); `Replace` (3) and `ReplaceAtEnd` (2) destroy the running buff
  entity (CmdDestroyEntity `0x15e4b3`) and apply a new one. **Read now.** No other GetBuffType caller reads `+0x05`
  (registers tracked after each call). On this build ReplaceAtEnd and Replace behave the same here.
- (review of dev.32) The `ResetTime` path's new end is ProgramTime plus the running buff entity's own `lifeTime` (`[rdi]`,
  `0x15e712`, written to `[rdi+8]` endOfLife at `0x15e734`), not `+0x08`: a refreshed buff restarts with the length it started
  with, so a `buffs.duration` edit reaches a running buff only when it ends and is applied again.
- (review of dev.32) `+0x04 slot` Food (0) multiplies the time by the float `0x9378f0` returns (`0x15e395`..`0x15e3d8`; the world's
  food buff duration factor, settings.md `foodBuffDurationFactor`); `slot` Debuff (2) for the one buff id `0x946f50` returns takes
  a value off it (`0x15e306`..`0x15e393`).
- The 274 buffs (`BuffTypeCollectionResource` 02022e86-…, decoded with tools/kfc): applyType ResetTime 211, Replace 38,
  ReplaceAtEnd 15, Invalid 10; slots Buff 127, Debuff 118, Food 17, TerrainDebuff 11, Rested 1; defaultLifeTime 0 to 900 s.
- Magnitude and tick rate are configs of each buff's own program (`impactValues`: 346 config ids in the game, the buffs use
  75; the most common are AttackMod 23, Stamina_Recharge 19, DebuffType 19, SpawnEntityOnTick 15 and a TimeImpactConfig
  whose programs call it Duration, Interval or WaitTime, 15): no single field means the same in every buff. Since round 2 the
  registry names the one amount a buff carries (`buffs.magnitude`) and the tick interval of the programs whose wait it has traced
  (`buffs.tick.interval`): section 11.

**Abilities: the sequence window walker `0x34520` -> `0x34620`.** It reads each event's `time` (`+0`) and `duration` (`+8`) from
the sub-sequence's events at every step and stops at the first event whose time is at or after the window's end
(`0x3474c: cmp rcx, rdi; jge 0x34801`). Every consumer of a kind of event takes its window from it:
- actor_spawn_entity `0x45539` (SpawnEntityEvent `0x51e20bf3`, SpawnImpact `0x64b5dc20`), call at `0x4569f`;
- actor_pay_usage_cost `0x4539e` (PayUsageCost `0x4e5c0937`), call at `0x45408`;
- actor_apply_buff `0x75c09` (ApplyBuffEvent `0xf02be4c8`), call at `0x75caf`.

- dev.32 J1b (out/j1b/re, the exes read as data with capstone): two more of the walker's 43 callers dispatch the kinds
  SpellTweaks moves by path: `0x7805e` (call at `0x780ee`) compares each window event's type hash with CameraShakeEvent
  `0x500a1d72` (`0x7811b`), and `0x79cb1` (call at `0x79d61`) with SfxNotifierEvent `0x306db875` (`0x79da9`) and
  TriggerNoiseEvent `0xed2e6db7` (`0x7a12e`) among others. No server function uses VfxNotifierEvent `0x8e653f0` as an immediate:
  the server never reads a visual effect's time. On client 5d9ef2f1, `0x2653f1` and `0x2fe42f` dispatch VfxNotifierEvent with
  SfxNotifierEvent, `0x2674d1` SfxNotifierEvent with TriggerNoiseEvent, `0x264f1e` CameraShakeEvent and `0x260a7d`
  TriggerNoiseEvent: the notifiers the client plays from its own sequence copy (below). These are `abilities.timing.sound`,
  `.effect`, `.shake` and `.noise`.
- (review of J1b, client 5d9ef2f1, capstone over a read-only copy) the client's window walker is `0x217580` -> `0x217680`, the
  server's `0x34520` -> `0x34620` instruction for instruction (`test byte [rdx+0x1b1], 1`, the sub-sequence accessor `0xe8b790`,
  the window's ends from `+0x1b8`/`+0x1c0`). `0x2653f1` calls it at `0x265737` with no type filter (the filter's flag
  `[rbp-8]` cleared at `0x2656ed`) and switches on each window event's type hash: VfxNotifierEvent at `0x2657bc`,
  SfxNotifierEvent at `0x2657d4`; `0x264f1e` calls it at `0x264fae` (CameraShakeEvent at `0x264fdb`) and `0x2674d1` at
  `0x267581` (SfxNotifierEvent `0x2675c9`, TriggerNoiseEvent `0x26794e`). So on the client too these times are **read now**, at
  each playback **[dis]**, `effect`'s included (its one reader). `0x2fe42f` and `0x260a7d` walk a list another path builds
  (`0x25c1e0`, not the sequence walker; not traced), and the server's other TriggerNoiseEvent user `0x73bbd` walks the list
  `0x9a5600` builds (a normalised-time walker, not the sequence walker; not traced). Server `0x79cb1`'s SfxNotifierEvent case
  (`0x79eeb`) makes a 0xa8-byte record (hash `0xd079d101`, through `0x5fcfc0`) for each sound with a non-zero `+0xa4`; what reads
  it on a dedicated server is not traced.

So an event's time is **read now**, at each playback (Kiln keeps the list sorted after a change: gamedata.md "Event order").
The sub-sequence accessors `0x9328d0` / `0x932930` (registry Find `0x9327c0`) hand the sub-sequence to the walkers; no caller
reads `length` (`+8`) right after them; the sequence start copies it (section 11: `abilities.length`).
- The 2,157 sequences (decoded with tools/kfc): 5 have a second part; every events list is sorted by time and the first event of
  a kind is its earliest. First moments: SpawnImpact in 442 sequences, SpawnEntityEvent 418, PayUsageCost 152, ApplyBuffEvent
  106; another event of the same kind at the first moment in 99, 42 and 31 of them (Fireball I: two PayUsageCost at 0.65 s).
  Only 1 of 230 PayUsageCost events carries a cost of its own (ManaCost): costs are the cost item's (items.manaCost,
  items.staminaCost; the special-ability bar's `0x2de5f1f5` has no registry field yet).
- No player cooldown exists beyond this timing (section "Short answers"). Two programs (a742438c-…, b1e3f38c-…) take a cooldown
  as a buff (configs CooldownBuff, CooldownDelayBuff, CooldownDebuffDuration); where that buff's time is its own, it is the
  buff's `buffs.duration` [hyp for which items use them].

## 11. Buff magnitude and tick interval, ability length, impacts and the launch (dev.32 round 2; server f0d824be, build 26430253) **[dis] [data]**
Evidence for `regmap/common/buffs.json` (`magnitude`, `tick.interval`), `abilities.json` (`length`), `impacts.json` and
`items.json` (`launch.*`). Buff records decoded offline with tools/kfc from the lab base install's KFC; the buff programs with
`tools/impact/impact.py dis` (both read as data); capstone over a read-only copy of the server exe, RVAs of this build.

**Buff magnitude.** A buff's amounts are its record's `impactValues` (`BuffType+0x60`), copied into the buff entity's impact
instance as it starts (§1, `impact_initialize` 0x197250: the BuffType's configs, then the used item's, which override an id they
share). The 274 records: 156 carry no config at all (their program's own literals act), 56 carry exactly one Sint32 or float config
(19 Sint32, 37 float) and 32 carry more than one. The one config of the 56 is the amount the buff's program applies: the slows'
MovementMod (program 7273aee2: -0.3 to -0.9), the burn's FireDamage per tick (51a10f44: 3, 6, 9, 12), the shock-like debuffs'
AttackMod passed to their applyDamage (11dc1506, 659c5f91, e96e628e, c89da6d4), a stamina regeneration's points (c5f04f2b: 10 to
60), an attribute buff's Value with its AttributeReference (937e39f4, 00d95bee, 9781b46d), the shroud time loss (07d4ce76: -60,
-240). So `buffs.magnitude` is the regmap's `"config": "shown"` (the one whole or fractional config, as `perks.value`), and a buff
with none or several reads null. The food buffs carry their 20 to 22 attribute configs at 0 and the potions their percentage at 0:
the food or potion item applies them with its own configs (the used item's override), so their amounts are the item's. Review [data]: the buffs referenced only by items (an item's `equipment.appliedBuff`, or an `ApplyBuffEvent.buffTypeOverride` of a use sequence and the items naming that sequence) whose own `impactValues` hold the buff's one config id: 6 of the 56 (the bandages' heal 0x703d61ca, the Fog Elixir's 0xc106d384, the bad Butter's slow 0x65d4559d, a gem's burn 0x854ea8fa, two attribute buffs 0x0a0c87e7), 7 with the health potions' heal over time (0xbbe4bf53: all 12 items naming its use sequence carry it; its other sequence is named by no item). An edit of such a buff's amount changes nothing where its item applies it. The mana potions' buff (0xec54a581) is applied by 10 items, 5 of which carry their own (the over-time ones).

**Tick interval.** A ticking buff's program waits on a Time config between two ticks with the VM's wait loop (`gload $X; ltime;
iadd; L: dup; ltime; ileq; brt; rvm; br L`) and loops. Per program (tools/impact dis):

| Program | Loop | The interval's config |
|---|---|---|
| 51a10f44 (burn, 5 buffs) | wait InitialWaitTime, fire damage (FireDamage), wait WaitTime (0 in every record), repeat | `0x765574f2` InitialWaitTime (0.9 s) |
| 11dc1506, c89da6d4 | applyDamage (AttackMod), wait WaitTime, repeat | `0xe21b4b72` WaitTime (0.2 s, 0.333 s) |
| 659c5f91, e96e628e | wait InitialWaitTime (unset: 0), applyDamage, wait WaitTime, repeat | `0xe21b4b72` WaitTime (0.2 s) |
| 8131057d | wait (its variable WaitTime2 binds `0xe21b4b72`), spawn on tick and applyDamage, repeat | `0xe21b4b72` (0.5 s) |
| 38094cc1 | wait WaitTime2 (`0xaa1f9d8c`, PostWaitTime), applyDamage and spawn on tick, repeat | `0xaa1f9d8c` (0.32 s on one record) |

The config ids mean different things in other programs (WaitDuration `0x952ec6b4` is a one-time delay before a follow-up buff in
9130bf18), so the row maps a program to its config (`"config": "program"`, `"programs"`), by the record's `impact` (`+0x4c`) as it
holds it. 16 of the 274 records carry the time; the other buffs of these programs (the poison f10ff30e) take their program's default.
Like every config, the time is copied into the instance as it starts: a buff already running keeps its interval.

**Ability length [dis].** The sequence start (the chunk at 0x373b8) finds the playing sub-sequence (`0x9328d0`, call at 0x37431:
the sequence registry's record, `+0x10` its sub-sequences, 72 bytes each, the index at the playback's `+0x170`) and copies its
`length` (`SequenceResource+8`, 0x3756f) into the actor's playback end (`+0x188`, 0x3759e); the start's other chunk (0x366ba)
zeroes it first. The step's end check 0x348a0 runs while the sequence plays (`+0x1b1` bit 0), is not held by a loop (bit 2) and has
no keep-alive mask (`+0xbe8`): when the playback time (`+0x180`) reaches the copy (0x348d5) it ends the sequence (the state cleared
at 0x34915). Nothing else reads `+0x188` but a queued trigger's own (0x3710b, another structure). So the length is read at each
start: the next playback takes a change; one playing keeps its end; a looping or kept-alive sequence ends by its own rules.

**Impacts [data].** 863 of the 12,269 templates hold an `ecs::Impact` component: 339 also hold `Projectile` (`Projectile_*`, 301 of
them by name; the component is an empty tag), 524 do not (148 `Explosion_*`, 81 `Zone_*`, attack and terraform volumes). 672 hold a
`LifeTime` (all 339 projectiles), a dynamic component copied into each entity as it spawns (docs/re/creatures.md 1.3; the lab of
docs/kiln/services/gamedata.md: a Fireball projectile spawned after a change had the new LifeTime). `ImpactConfiguration` (a
template-only component) is copied into the impact instance as its program starts (§1); 267 carry PushBackStrength
(`PushBackForceConfig` `0xe5254945`, values None, Small, Normal, Big, VeryBig, VerySmall, PullSmall, PullNormal), the variable their
applyDamage passes. The collider's size and a projectile's gravity were left unmapped by R2c (their readers were not traced); dev.32 J1c traced
both (below).

**Impact size and gravity (dev.32 J1c) [dis] [data].** The two values R2c left unmapped (`impacts.radius`, `impacts.gravity`):
- **Size.** `ColliderResourceComponent` is a template-only component (the `tpl` list of the programs that read it; docs/re/world.md:
  `resolveAccess` takes tpl names from the template map). It holds one `ColliderResourceData` per collider mode (`colliders`,
  stride 0x38: `dataArray`, a list of `ColliderData` variants: `SphereColliderData`, `BoxColliderData`, `CapsuleColliderData`,
  `CylinderColliderData`, ...; a sphere's shape is `SphereColliderShape {radius}` at +0x50). The `collider` program (server update
  `0x6b9170`, every step) makes an entity's collider when its `Collider.colliderId` is 0: it takes the element of the entity's
  collider mode (`activeColliderSetup`, clamped to the count) and calls the ColliderSystem's create (`0x61b6a0`), which **keeps that
  element's address** (`+0x68` of the system's collider record) and takes the collider's bounds from it (`0x619d20`: every shape of
  `dataArray`); `move_colliders` (`0x6b9bb0`, every step) updates the colliders as their entities move. No copy of the shape is
  made: the shapes are read from the template's own memory, so an impact that spawns after an edit has the new size, and one in
  the world takes it at its next bounds update. The registry maps the radius of the first sphere of the normal collider
  (`colliders[0]`, the Default mode): `colliders[0].dataArray[keen::ecs::SphereColliderData#0].shape.radius`; an impact whose
  first collider has no sphere reads null.
- **Gravity.** `StaticGravityModifier {modifier}` is a dynamic (per-entity) component: it is in the `read` list of
  `gravity_calculate_static_modifier` (`0xa1d50`, every step, which scales the entity's `Gravity` by it) and written by
  `airwolf_skill` (template components are never written). A dynamic component is copied from the template into each entity as
  it spawns (docs/re/creatures.md 1.3, the lab of nine such components; LifeTime above), so an impact spawned after an edit gets
  the new factor, and one in the world keeps its own. 60 of the impacts hold one on f0d824be (59 projectiles and one area, `game:vfx_player_icendiary_grenade_fuse`; the J1c lab's values export; the Fireball projectile 0.1).

**The launch [dis] [data].** A spawn event with an empty template spawns the used item's (or the ammunition's) `placedEntity` at its
`equipment.placedEntityLocalSpawnVelocity` (`ItemInfo+0x430`), read by actor_spawn_entity at each spawn (§2, "What an empty
SpawnEntityEvent spawns"). Of the 4,268 items, 209 launch straight ahead (z only: staffs 20, wands 15 to 45, spells 30 to 42, bows 90
to 100) and 51 throw with an upward part (y: grenades, baits, thrown food). Review [data]: of the 52 SpawnEntityEvents with an empty template in sequences that items with a velocity name, one sets `ignoreSpawnVelocity` (Attack_Player_Staff_FixedAnim_LightningBall, the Lightning Ball spells' cast): it launches at the event's own `spawnVelocity`, so those items' `items.launch.*` change nothing there. Whether a spawn with a template of its own takes the item's velocity is not traced.

## 12. A buff's configs as a raw map (dev.32 round 2, R2d; server f0d824be, build 26430253) **[data] [dis]**
Evidence for `regmap/common/buffs.json` `configs`: every config a buff record carries, by its config id, for power users. Buff
records decoded offline with tools/kfc from the lab base install's KFC (read as data).

**What the record holds [data].** A BuffType's `impactValues` (`+0x60`, `impact::Configurations`) is two lists, `simple` and
`scaled`, of variants, each with its `configId` (`HashKey32`). On this build the 274 records carry 485 configs, all `simple` (no
`scaled` one), over 75 distinct ids; 118 records carry at least one, 156 none. By variant type: `Sint32ImpactConfig` 184,
`FloatImpactConfig` 161, `TimeImpactConfig` 43, `BuffImpactConfig` 37, `TemplateImpactConfig` 20, `MaterialIdImpactConfig` 13,
`Uint32ImpactConfig` 11, `AttributeReferenceConfig` 10, `HitReactionTypeConfig` 3, `PushBackForceConfig` 3 (the last two hold an
enum). The type is the record's, not the id's: `0xc24ecbbb` and `0x0a0c87e7` are a Sint32 config in some records and a float one
in others, so a map key's kind is read per entry, never per id.

**When the game reads it [dis].** Every config of the record is copied into the buff entity's impact instance as it starts
(section 1, `impact_initialize` 0x197250: `BuffComponent` -> getBuffType 0x933710 -> `BuffType+0x60`, through `0x98c7f0`), then the
used item's configs, which override an id they share. A program variable with that `configId` takes the value; a config no variable
of the buff's program names is copied and read by nothing. So every key is read at each application (the next application takes an
edit; a running buff keeps what it started with), the same read time `buffs.magnitude` and `buffs.tick.interval` rest on (section
11).

**What a key means is the program's [data].** The same id is bound by unlike variables in different programs (section 11: WaitTime
`0xe21b4b72` is a shock's interval and a burn's extra wait; `0x952ec6b4` a one-time delay in 9130bf18); `0xa92ea7be` and
`0x854ea8fa` are carried by buffs of 12 programs each. Kiln proves a key's read, write, revert and the record's bytes after a revert,
never what the value does: that is why the named fields map a meaning per program (`"config": "shown"` / `"program"`), and why the
raw map's meaning is unproven by design.

**Writable kinds.** A key's value keeps its record's variant type (Kiln never changes a config's type, so the program's
`Config Variable ... type did not match` check cannot fire): Sint32 and Uint32 (whole numbers; a fraction refused, never rounded),
float, time (seconds; the game keeps nanoseconds) and bool, and an enum config by the game's value name. References (a buff,
a template, an attribute) and material ids (the raw map's `other`) are read, not written: a reference is checked against loaded resources by kiln.gamedata's
own paths (`docs/kiln/services/gamedata.md` "Paths"), which the raw map does not take over.

**One value, two names.** A key that is a buff's `magnitude` config (its one Sint32 or float config) or its `tick.interval` config
(the time its program waits on) is one place in the record: the registry composes an edit of either as that named field's edit. Which key
that is comes from the game's own records; a data pack that sets the buff's `impact` or adds a config can move it in a world, which the
live binder checks (adding-a-registry.md P114).

## 13. Who applies a buff: applyBuff, its source, and the shelter (dev32/shelter-buffs; server f0d824be, build 26430253; client 5d9ef2f1, build 26430625) **[dis] [data]**
Evidence for `Combat.Shelter`'s buffs (docs/kiln/services/combat.md "Shelter", `kiln_combat_shelter.h`; sigdb
`server.d/combat-shelter.json`, feature `combat.shelter.buffs`; `tools/sigport/tests/test_combat_shelter.py`). Static, capstone
over read-only copies of both exes; game data decoded offline with tools/kfc and tools/impact from the lab base install (and the
client install's English text for buff names). Scratch: `/mnt/Dongus/kiln-wave/dev31/out/dev32-shelter-buffs/re/`.

**applyBuff [dis].** Registered by the server world's setup as hash `0x91f30b26` (FNV-1a of `ApplyBuff`), argc 5 (S `0x2371db`,
C `0x49f10b`); the function is S `0x17cb50`, C `0x3db990`, instruction for instruction the same (natives.json's client `0x3db8b0`
is an older client's). `Result* fn(Result* out, Slice<u32>* args, NativeCtx* ctx)`:
- `args = [rdx]`, the layout `[ctx]`, the data `[ctx+0x10]`. `args[0]` the BuffTypeReference, `args[1]` the target
  (`ecs.EntityId`), `args[2]` a DamageSetup, `args[3]` an item, `args[4]` the lifetime; a connected argument is the variable at
  data + `layout[low 16 bits].offset` (`+0x0e` of the 24-byte ImpactVariable). Buff or target not connected: error `0x18`
  (`0x17cf49`). Target 0 or a zero buff reference: error 0, value 0, nothing applied.
- FNV-1a of the reference (`0x40720`), GetBuffType (`0x933700`); an unknown buff logs and answers value 0.
- `applyBuffCore(out, target, source, BuffType*, context)` (S `0x15e130`, C `0x3b3540`) at `0x17cf19` with `edx` = the target
  and `r8d = *IterSelf([[ctx+0x30]])` (`0x65b870`, the core's `world/CurrentEntityId`): the **source is the iterator's entity**,
  the impact entity whose program called applyBuff. The answer: error 0, value 1 when applyBuffCore's result byte is 0 (applied),
  value 0 otherwise (`0x17cf1e..0x17cf3a`). Every one of the 286 vanilla calls (162 programs) pops it.
- **What the buff entity inherits.** applyBuffCore reads the source's ImpactHierarchy through the iterator's accessor (`[iterator
  +0x168]`, the one `combat/pvp.acc_hierarchy` names; read at `0x15e696`) and gives the new buff entity that hierarchy with the
  iterator's entity as parent (`0x15e750..0x15e778`); a source with no ImpactHierarchy (an actor applying to itself) becomes the
  root (`0x15e6a7`). So the buff of an enemy's attack has the enemy as its root, as the attack's impact, projectile, explosion and
  the pool it leaves do (spawnEntity under the impact hierarchy).

**applyBuffCore's other callers [dis].** Seven functions call it directly, the same on both exes (the test pins them by their
program descriptors): applyBuff, and six the game runs on its own, none of them an enemy's attack: `actor_apply_buff`
(S `0x75bc0`; an actor's sequence `ApplyBuffEvent` on itself: food, drinks, potions, bandages), `thirst_and_hunger` (S `0x5ddd0`),
`update_buffcontainer` (S `0x5e400`, through S `0x5d740`, its only callers: a buff's `onTimeout.followUp` when it ends),
`movement_collider` (S `0xfe790`; ground-material buffs), `actor_wet_soaked_apply` (S `0x219b90`) and `daytime_temp`
(S `0x21aca0`). **Every buff an impact program gives goes through applyBuff**, so answering applyBuff covers an enemy's
attacks, area attacks aimed at someone else and lingering pools alike.

**The game data [data].** Of 12,269 templates, 422 run one of the 162 programs that call applyBuff; 172 of them have Enemy or
Boss in their name, and 72 of those give a buff (a BuffImpactConfig of the template bound to the call's config id, or the
program's own initial value): 21 buff types in the Debuff slot (Poisoned, Burning, Ablaze, Shroud Fire, Shroud Burn, In Deadly
Shroud, Frost Slow and unnamed ones such as the Scavenger mage's acid `0x3ce1aaf6`), 3 TerrainDebuff (Snapjaw Bile, Frost Slow:
the crocodile's mud and tar mortars, ice bolts), and 4 in the Buff slot (an enemy's own: the Vukah shaman totem, the scavenger
support's encourage, a soaked marker on itself; and the Vorgoth's Shroud bombardment `0x7b138a15`). The lingering pools are
impacts of their own: `Zone_Enemy_Scavenger_MageHeavy_Acid` (program `47746ed5`) waits 0.48 s, keeps its collision stream's
enemies (`filterFriends`, inverted) and calls `applyBuff(DebuffType, otherRootEntity, DamageSetup)` twice per entity: the pool's
damage is the debuff's. Traps and hazards give theirs the same way (`Prop_Fire_Burn_Debuff_*`, `Zone_Prop_Fog_Barrel*` HitAll,
the jump pads' zones), with no creature behind them.

**What else an enemy's impact does to a player without a hit or a buff [data].** Three programs change a player's attribute
directly: `ed303974` and `be53b7e9` (19 enemy templates: the Fogger Jelly's fog streams and zones, the fog grenades and spit zones
of the infested boar, cyclops, critter queen, fog monstrosity, spitter plant and rangers, the Vorgoth's organs) take 1 from the
`FogResistance` attribute (`50749714-…`, the Shroud timer in whole seconds: docs/re/rules.md) of each player inside every 0.48 s (`fetchAttribute`, `add` -1, `setAttribute`) beside
their `applyBuff`; `77bea00e` (the bat's shock scream, the Fogger Heavy's three shock waves) changes mana with
`changeAttributeValue`; `a561432e` (the fog dragon's five Germinate projectiles) changes stamina the same way. The shelter drops
none of these (not a hit, not a buff).

**A buff already running [data] [rt].** The Poisoned debuff's own program (`0f6f5e4a`, Debuff `0xc1c49a48`, 6 s, Replace) ticks
with `applyDamage(_, GetDefaultTarget, GetDefaultTarget, …)` and gives its follow-up Hemotoxication with `applyBuff`, both from the
buff entity, whose root is the enemy (above). The lab (dev32/shelter-buffs r3 to r5): the ticks of a poison the enemy's blast put on are
hits whose attacker is the enemy and whose source is the buff entity (4 ticks of 6 in 5 s unsheltered), so the shelter's hit rule
drops them (0 ticks, health unchanged, when the hold starts right after the poison landed); the debuff itself stays on the player
until it runs out (6 s).

**The shelter's attachment.** kiln.combat attaches a Before handler to `0x91f30b26` through kiln.abilities' `native_attach`
(every program and site, priority 1000) while anyone is sheltered: kiln.abilities' thunk takes the place of the game's function
pointer in the server world's native registry, so the game's code is not patched (no detour, no 14-byte jump, no register or flag
state to keep; a fault in Kiln's part runs the game's native). For a call whose target (`args[1]`, read as the native reads it) is
a sheltered player, it reads the source with the game's IterSelf on the call's own iterator, the source's ImpactHierarchy root
(the reflected `rootImpactId`, +4), and the Faction (and for a trap's faction the DynamicAggro) of the root, else the source (the
source's own Faction when the root's does not read: an enemy gone while its pool lingers), and answers error 0, value 0 when the
hit rule would drop a hit of that creature. The sigdb fragment pins the registration, the argument reads, the IterSelf call and
the answer, and the five constants kiln.combat checks at its load (`target_arg` 4, `var_offset` 0x0e, `ctx_data` 0x10, `ctx_iter`
0x30, `applied` 1). Lab (docs/kiln/services/combat.md "Shelter", lab results): a real spider spit's ImpactHierarchy root is the
spider, so the shelter judges its poison by the spider; the spit itself was not seen on a sheltered player (with the aggro part
on, the spider did not attack the bot while it was sheltered).

## 14. Abilities beyond timing: later events, impulses, durations, costs (dev.32.2 reg-abilities; server f0d824be, build 26430253; client 5d9ef2f1, build 26430625) **[dis] [data]**
Evidence for `regmap/common/abilities.json`'s event lists (abilities 0.1.2: `releases`, `hits`, `costs`, `buffs`, `sounds`, `effects`,
`shakes`, `noises`, `impulses`; Jace's report Appendix A, Abilities). Static: capstone and Ghidra over read-only copies of both
exes (never run); the 2,157 sequences decoded offline with tools/kfc from the lab base install's KFC. Every client function named
here is the server's twin, byte for byte with rel32 and rip displacements masked. Scratch: `out/reg-abilities/` (decomp, re).

**Later events [dis] [data].** The window walker (S `0x34620`, C `0x217680`) walks a sub-sequence's events in the list's order and
hands a consumer every event whose `time` is in the step's window (`[start, end)`). Every consumer of the registry's kinds passes
0 as its fourth argument (spans off: S `0x4569f` spawn, `0x45408` cost, `0x75caf` buff, `0x780ee` shake, `0x79d61` sound and
noise, `0x7e6ea` locomotion), so an event of these kinds fires once when its time comes, whatever its `duration`; its duration
is the consumer's to read (below). An event's identity is its kind and its place among the events of that kind: no event of these
kinds has a name, and of the 89 event types only `SpawnImpact`, `CameraSpanEvent` and `SetOpportunity` carry a GUID. The registry
addresses the k-th event of a kind in the game's own order (kiln.gamedata's `[<Type>#<k>]`, resolved over the store's original
events header as the timing fields are, P60), and every such event is read at each playback: **read now** on both sides (the
client runs the same actor programs for the actors it simulates itself, its player among them).
First parts (the registry's entries) with more than one event of a kind, and with one at a later moment than the first:
releases 139 / 111 of 418, hits 218 / 144 of 442, costs 37 / 11 of 152, buffs 7 / 7 of 106, sounds 726 / 703, effects 429 / 342,
shakes 36 / 34, noises 65 / 65, impulses 4 / 1 of 19 (most in one part: 40 releases, 39 hits, 20 costs, 51 sounds).

**Impulses (`ImpulseEvent`, 144 bytes) [dis] [data].** `actor_locomotion` (S `0x7e490`, C `0x26bcb0`; it `write_opt`s `Impulse`)
takes the window's ImpulseEvents (`cmp eax, 0x81f6f852`, S `0x7e74f`, C `0x26bf6f`) and reads `orientedImpulse` (+0x60),
`uprightImpulse` (+0x6c), `impulseScaleWithStrength` (+0x78), `durationScaleWithStrength` (+0x7c), `impulseType` (+0x80),
`keepAliveMask` (+0x88) and `duration` (+0x8): S `0x7e78a..0x7e7bd`, C `0x26bfbb..`. The vector builder (S `0x38b50`, C `0x21b920`,
called at S `0x7e8d9`): `oriented` turned by the character's orientation (or the sequence's direction override) and `upright`
turned by its yaw only (up stays up), summed, times the strength scale. The duration (times the strength's duration scale, at
least 0.01 s) divides the vector into a speed, and the impulse goes into the character's `Impulse` component from now to now +
duration (S `0x15e050` called at `0x7e9d5`, C `0x3b3460` at `0x26c1f5`): one of four slots (`StaticArray<ImpulseData,4>`), the first
free one; a fifth impulse while four run is dropped (a game constraint). `locomotion_impulse` (S `0x1dfb10`) moves the character's
position by the sum each step, eased by the impulse's curve (`S_Curve`, `FadeOut`). So the vector is about how far the push moves
the character, in metres, over the duration (the easing not measured). Read at each playback: **now**; the client predicts its
player with its own copy (Kiln clients through the content sync). Data: 23 impulses in 19 first parts (player jump, dodge and
special attacks, the glider's updraft skill 22 m up over 2.25 s, the wolf's bite lunge 3 m forward), all with a duration.
`ApplyImpulseEvent` (23, an instant impulse on others) is another kind and not mapped.

**Event durations by kind [dis] [data].** The walker's own read of `duration` (+8) only matters for span consumers (none above).
Per consumer:
- `SpawnImpact` (`hits`): actor_spawn_entity (S `0x454f0`, C `0x228130`) gives the spawned impact a `LifeTime` component of the
  event's duration when it is not zero (`puVar33[1]`, type hash `0xf22c253c`, 24 bytes `{lifeTime = duration}`), so the hit's
  impact lives that long (a weapon swing's hit volume) instead of its template's lifetime (`impacts.lifetime`). 1,200 of 1,263 hits
  have one (0.017 s to 25 s). Read at each spawn: **now**.
- `ImpulseEvent` (`impulses`): above.
- `SpawnEntityEvent`, `PayUsageCost`, `ApplyBuffEvent`, `SfxNotifierEvent`, `TriggerNoiseEvent`, `CameraShakeEvent`: their consumers
  never read it (the shake consumers S `0x78020` / C `0x264ee0` read only `trauma`, +0x60). Not a field.
- `VfxNotifierEvent`: the client hands the whole event to its effect player (C `0x2653b0` -> `0x44cd20`); whether that reads the
  duration is not traced (12 effects carry one). Not a field.

**A buff event's own time [dis] [data].** actor_apply_buff (S `0x75bc0`, C `0x262a80`; the ApplyBuffEvent branch `0xf02be4c8`)
looks up config `0xbee6d4a9` in the event's own `impactValues` (+0x74; S `0x75d98`, C `0x262c58` load the id) and passes its time as
the applier's time (`+0x60` of the context applyBuffCore gets); applyBuffCore (S `0x15e130`) takes a non-zero applier's time instead
of the buff's `defaultLifeTime` (`0x15e244..0x15e255`), else the used item's duration config, else the buff's own. So the event's
config is the duration of the buff it applies, read in C++ (one meaning, never a program's): **now**, at each application. 67 of
the 119 buff events carry it (0.5 s to 10 s); the others leave the buff's duration (`buffs.duration`) or the item's.

**Costs (`PayUsageCost`, 120 bytes) [dis] [data].** actor_pay_usage_cost (S `0x45360`, C `0x227fa0`; the walker with the PayUsageCost
type at S `0x45408`) calls the payer (S `0x40d00`, C `0x223940`) for each cost event of the window. The payer reads each cost kind
through S `0x1ba980` (C `0x41a540`): the event's own configs first (`simple` +0x60, then `scaled` +0x68), then the cost item's
(`ItemInfo` +0x5f8) — **an event's own cost replaces the item's** — then skips a kind whose bit `ignoreCostMask` (+0x70) holds:
`test byte [r14+0x70]` with 1 stamina (S `0x40f46`, C `0x223b86`), 2 mana (`0x40fbb` / `0x223bfb`), 0x10 special ability
(`0x4101e` / `0x223c5e`), 4 fuel (`0x41063` / `0x223ca3`), 8 fuel charges (`0x410bd` / `0x223cfd`; charges times the item's charge
factor), the bits of `UsageCostType` (Stamina 0, Mana 1, FuelAmount 2, FuelCharges 3, SpecialAbility 4). `consume` (+0x71,
S `0x41138`) uses the item up. The cost ids: stamina `0x727d7f78`, mana `0xaf236ece`, fuel `0xc8492400`, fuel charges `0xe99aaff8`,
special ability `0x2de5f1f5` (.rdata S `0xbdb7c4..0xbdb800`). Read at each payment on both sides (the client predicts its player's
mana and stamina): **now**. Data: 1 of the 226 cost events carries a cost of its own (the glider's updraft skill: mana 100) and 1
an ignore mask (the buff pouch's use: fuel); the rest pay their item's costs (`items.manaCost`, `items.staminaCost`).

**A hit's configs (not mapped here).** A SpawnImpact's `impactValues` reach the impact it spawns by reference (the event's
`SequenceEventImpactConfig`, `0x0e19190e`, added at spawn when the event carries configs) and are copied into the impact's
instance as its program starts (section 1): their meaning is each program's (38 ids over the hits, AttackMod-like floats on 689),
so they are raw configs, which the registry's raw tier holds only as a top-level map today (section 12).

## 15. A release's chance, count, ammunition and skills (dev.32 attr-gear R4; client 27234833, server 27235125) **[dis] [data]**

From the attr-gear research (ranged weapons, section 1, run against these two builds; nothing was run against a game or server)
and a census of the server build's data (`tools/kfc` over `enshrouded_server.exe` and its archive, read as data).

**The members [refl].** `keen::actor::SpawnEntityEvent` (hash `0x51e20bf3`, 336 bytes): `requiredSkill` +0x60 and `forbiddenSkill`
+0x70 are `keen::skilltree_nodes::NodeReference` (a typedef of `ObjectReference<keen::skilltree_nodes::Node>`, 16 bytes),
`consume` +0xea `bool`, `minSpawnCount` +0x12c and `maxSpawnCount` +0x12d `uint8`, `chance` +0x140 `float32`.

**When the game reads them [dis].** `items/ActorSpawnUpdate` (C `0x22a710`, S `0x46310`) takes each spawn event of the step's window
and calls `SpawnEventPasses` (C `0x227470`, S `0x43070`) on it:
- `requiredSkill` goes through the GUID-to-node-id function (C `0x2259f0`, S `0x41550`): an all-zero GUID gives 0 (no
  condition), any other the FNV-1a-32 of its 16 bytes (no lookup, so any 16 bytes with that hash name the node). A non-zero id
  needs `IsSkillUnlocked` (C `0xec6520`) true; an actor without a skill tree fails it.
- `forbiddenSkill` the same way; `IsSkillUnlocked` must be false; an actor without a skill tree passes.
- `chance`: within a small epsilon of 1 passes; else one MWC roll (`imul 0x9069` / `0x4650`, times 2^-32) passes when
  `chance >= u`. One roll per event, after the skill checks.
- Then `minSpawnCount` / `maxSpawnCount` are read as bytes (C `0x22a9e5`, `0x22aeb0`, `0x22b5c3`; S `0x465e5`, `0x46ab0`) into
  `RollCount` (C `0x3be290`): max at or below min gives min, else a random count in [min, max]. Each entity of the count goes
  through `spawn/ActorSpawnEntity` (C `0x2275c0`, S `0x431c0`).
- `consume` is read per spawned entity (C `0x227610`, `cmp byte [r14+0xea],0`): the used item is removed, returning at
  `rules/AmmoConsumed` (C `0x22788d`, S `0x4348d`).
All at each release: **now**. The runtime skill tree (`keen::SkillTreeNode`) holds only the node's 32-bit id, never its GUID, so a
node's GUID exists only where the game data references it.

**Census [data]** (server 27235125): 2170 sequences, 432 with spawn events in their first part, 1030 events. `chance` 1.0 on 948,
the rest 0.05 to 0.75; counts (1, 1) on 876, the largest (7, 7), (0, 1) on 16 and (0, 0) on 1, never a max below its min;
`consume` on 79; `requiredSkill` on 47, naming four nodes (the wands' `0x2c059ea4` on 35, Multi Shot `0xbd804792` on 6, Multi Shot
Spread `0xb66eb956` on 3, Multi Shot Trigger `0xb5331fa3` on 3), all in the tree; `forbiddenSkill` on none. The bow shot
(`Attack_Player_Ranged_Bow_Shoot`, the arrow's sequence) releases 0-2 at 0.400 s for the three arrow kinds, 3-8 at 0.433 s and
0.483 s (Multi Shot, or Trigger for special arrows; chance 0.2), 9-11 at 0.550 s (Spread or Trigger; chance 0.25, no consume).

## 16. Explosions (0.2.0-dev.32.37, Explosions.Explode and Terrain.Damage; server 27235125, client 27234833) **[dis] [data]**

From the research report of 12-11 (REA on both exes and `tools/kfc` / `tools/impact` over the game data; kept in the lane's
notes, `dev32/out/rea-explosions/REPORT.md`) and this lane's own disassembly of program `80a2448f` (`tools/impact dis`).

- **There is no explosion system.** An explosion is a short-lived entity whose Impact program damages what touches its
  Combat collider sphere. 98 of the 164 `Explosion_*` templates run program `80a2448f` (id `0x7a120ee8`): wait `WaitTime`
  (config `0xe21b4b72`, default 0); getRoot, getSelf, getTransform, applyOffset(`SpawnOffset`); spawnEntity(
  `SpawnTemplate_Pre`, config `0xf6a785cd` alias SpawnTemplate, breakImpactHierarchy true); onEvent(OnCollision),
  filterConsecutiveHits, filterFriends (its 4th argument `impact_nodes.BoolValueNode::value`, config `0x5bc6cb10`, true by
  default; barrels, mines and the bomb crate set it false), filterSameRoot (inverted); for each collision of **that one
  step**: applyDamage(root, other, ..., `PushBackStrength`, `hitReactionType`, `Damage1` config `0x72864524`, ...) and the
  two debuffs (`DebuffType`/`DebuffDuration` 12 s, `DebuffType1`/`DebuffDuration1`); then wait `PostWaitTime` (150 ms),
  spawn `SpawnTemplate_Post`, dself. A Fireball has no SpawnTemplate config: the program spawns "no template" there
  without harm, which is what Kiln writes to turn a carrier's own crater off.
- **Damage without an item:** `Damage1` is (power(weapon) + power(ammo)) x distribution in a throw. A spawned explosion
  without an item (RunImpact, traps) gets only its template's configs: TNT's template has no damage, so it hits for 0;
  barrels and mines carry a damage distribution of their own. Explosion damage times the target's
  `DamageSusceptibility_Explosion` (424 of 435 enemies 1.0, up to 6.0).
- **Craters** are separate `Terraform_*` impacts that call `terraforming` once (19 programs; `Base_Terraform_Explosion`
  `ea4abbf1`: getSelf, getTransform, applyOffset, terraforming(root unbound, transform, `TerraformingType`, 
  `DamageTerraformingSetup` 5 x sint32 soft..veryHard, `Material`, `RangeTerraforming`), template defaults 3 m and
  3000/2500/2000/1500/100, lifetime 2 s). Work box = position ± range, used as a sphere. Damage per cell = setup[hardness]
  x the server's miningDamageFactor x the wood/stone/metal modifier (`rules/TerrainDamage`); cost = health / damage;
  Unbreakable (terrain ids 5, 16, 34) gives error 6. Craters outside bases are not saved.
- **Base protection** of a crater: gameplay.md 5, "Terraforming: whose call it is".
- **No falloff, no line of sight** [inf]: one Damage1 per target, no distance term in the program; there is no raycast
  native. Knockback = the hit's push-back; no physics impulse on props or terrain. Camera shake: the hit's weapon
  category and the caster's sequence, not the explosion. The lab (`mods/tests/explosions-test`) compares two targets.
- **Explosions.Explode** (Kiln.Abilities, `Explosions/`): Carrier path = RunImpact of the look's vanilla template closest in
  radius (TNT T1/T3/T4 2.5/3/3.5, Barrel 5, SmallBombCrate 8, Fireball 1..7 2.6..6.2, IceBolt 1..7 1.0..2.8, Meteor 3,
  scavenger mine 4) with `Damage1` always, push-back and reaction by the game's enum names (kiln.types:
  `keen::impact::PushBackForce`, `keen::impact::HitReactionType`), `NoiseRange`, the debuff, the friend filter and
  `SpawnTemplate_Pre` = none for a crater child. Exact path = Kiln's program `explosion_area`
  (`6b696c6e-6578-706c-8000-000000000001`): forEachEntityWithFactionInRange(every faction, Radius) at the impact, skip the
  root unless HitsOwner, skip non-enemies of an owner (isEnemy) for NotFriends, applyDamage and applyBuff; the look is
  the carrier with `WaitTime` 60 s (it dies at its LifeTime before its hits). Only vanilla templates: colliders are shared
  resources, and a cloned template crashes a vanilla client. A creature's parts without health of their own are skipped
  (below, "A fresh creature and the exact path").
- **Terrain.Damage** (Kiln.Terrain over Kiln.Abilities): RunImpact(`Base_Terraform_Explosion`, Root = owner) with the
  three configs written; kiln.abilities observes `terraforming` (`0x9aabd181`) and hands the call's error byte back (0
  ran, 6 the game's permission, 0x18 a Kiln zone inside the call). kiln.abilities records native calls only in a step
  whose interest (the listener's answer in the Pre before it) asked for them, so the first blast waits a step for it.
- **Lab facts (12-11, server 27235125, `mods/tests/explosions-test`) [rt]:** an unowned TNT carrier (no ImpactHierarchy,
  no Faction) with its friend filter on hit nothing; owned by a player it hit both Vukahs, with the hits credited to the
  player; with the filter off (config `0x5bc6cb10` false) the unowned one hit both. `DamageSetup`'s wood, stone, metal and
  explosion are sint32: an `Explosion` written as the float 20.0 hit for 1,101,004,800 (killed at once); as the integer
  20 it hit for 20. Two Vukahs 0.3 m and 2.0 m from a 3 m blast's centre took the same 20: no falloff. The terraforming
  call's value byte (+8 of its result) is the kernel's "something changed": 1 for every crater that dug, 0 for
  `Flatten`, `FlattenHorizontal` and `OvergrowthAdd` run through `Base_Terraform_Explosion` (no root, no `rangeFlatten`)
  at the surface over a crater and 1 m under untouched open ground, whose cells stayed as they were; `DecayAdd` there
  answered 1 (paint: not in the cells' fill or material). `Terrain.Damage`'s `Reason` reports it.
- **A fresh creature and the exact path (explosion-fresh, 12-11) [dis] [rt]:** the teleport-blink lab's fresh Kiln-spawned
  Vukah took 0 from an exact 20 fire or blunt blast (owned or not, after a direct `Combat.Damage` that landed, with an
  unrelated status on it), and 30 once a fire weakness was on it; `Combat.OnDamageCalculated` saw no landed hit on it.
  Server 27235125:
  - `forEachEntityWithFactionInRange` (`0x19143416`, registered at `0x23b69e`, function `0x187730`): range = |arg 5|,
    nothing under an epsilon; `0x9a36c0` keeps a per-site state (by the ECALL's site, `queryCallIds`; none: 0x1F
    NotFound). The first call starts an asynchronous spatial query (`0x5ff7c0`: the origin, the range, mask byte 0x40) and
    answers 1 (suspend, retry next step); a later call fetches it (`0x658060`), releases it and keeps the entities that
    have the component at accessor `+0x160` (`Faction`) with its bit in the mask (`bt ax, cx`: 16 bits, so `0xffff`
    passes every faction) and the one at `+0x230` (their transform, handed out with the entity). Each call writes the
    index back +1. So a creature's child entities (the Vukah's head weak spot, its VFX link on HandL, the hookshot anchor:
    docs/re/spawn.md; `copyFaction`) are found as well as the creature.
  - `impact_hit_conclusion` (`0x199000`): per root target (`rootTarget` `+0xa0` if set, else the target `+0x94`) and impact
    (`+0xd4`) it keeps one hit, replacing the kept one only when the new |healthChange| is strictly larger (`0x1998e0`:
    `cmp existing, new; jge keep`). So at equal damage the first applyDamage call wins. A part's hit first in the query
    (no `handleHits`; a weak spot propagates to its creature, a VFX link or the anchor does not) took the creature's hit
    and was lost; a fire weakness made the creature's own hit larger (30 > 20), so it won. Not a spawn or state issue: the
    explosions-api labs saw the same flake on fresh Vukahs (lab1 no hit, lab6 a hurt event with health unchanged), and
    the game's own TNT (its sphere's collision stream) hit them (labs 2-7).
  - `getEntityParent` (`0xaf655170`, function `0x189c40`): the entity record's `+0x14` (the parent kiln.spawn reads), 0
    for an entity without one or not found (`0x65f620`). `isSameEntity` (`0x18bfc0`) compares the two ids' words.
  - Fix: `explosion_area` reads each found entity's parent; one with a parent is hit only when it has Health of its own
    (`fetchOptionalAttribute`, non-zero), as Kiln.Blocks' areas skip what has no health. Model test:
    `tools/impact/tests/test_explosion_program.py`; lab: `mods/tests/aim-effects-test` (TestResist).

## 17. The special ability full notification (0.2.0-dev.32.37, kiln#259) **[dis]**

Static analysis of clients 26430625, 27054636, 27063612, 27093864, 27234833 and servers 26430253, 27054986, 27094742,
27235125; nothing run. Feature `abilities.special_full` (`sigdb/symbols/server.d/abilities-special-full.json`), service
`kiln.special_ability` (`docs/kiln/services/special-ability.md`).

- **The program.** `special_ability_update` (descriptor flags 0: the server world and a client's prediction storage; tpl
  `SpecialAbilityChargeFx`, write `SpecialAbility`, events in `HitEvent`, out `NotifyEvent`) has its update at client
  `0x23fb10` (26430625: `0x23d550`), server `0x5b220`. Per entity: when `0x2392c0` says no special ability is equipped the update resets focus
  to 0; at or above max it skips; otherwise it adds the step's gains (records whose target is the iterated entity,
  `world.currentEntityId`), keeping the start value at `[rsp+0x38]`, the max at `[rsp+0x34]`, the running value in edi.
- **The test.** `mov eax, [rsp+0x34]; cmp [rsp+0x38], eax; jge skip; cmp edi, eax; jl skip` (`0x23ff00`), then
  `EmitEvent(JobEventBuffer(job), 0xebbf6cfe /* NotifyEvent */, 0xe0, JobProgramId(job))` filled from the template
  `SpecialAbilityChargeFx` (notifier GUID -> typeGuid, fxAttachmentOffset -> offset, fxSlot -> slot, attach) with
  sourceEntityId = the entity. `handle_notifier_events` (a client program) plays the notifier's VFX and sound. edi is
  dead after the test on both outcomes; r12 is the ProgramContext there (reloaded from its home slot after the loop).
- **Not the HUD.** The HUD's focus-full sound comes from a UI-side watcher on the play data (`docs/re/game-ui.md`, "The
  player's resource bars"), not from this event. NotifyEvents are not known to cross the network, so the server's copy
  is not seen by anyone; the prediction storage's is the one a player sees.

## 18. The spell cast lifecycle (0.2.0-dev.32.37, SpellEvents and kiln.combat.cast; server 27235125, client 27234833) **[dis] [data]**

From lane spells-events' research (capstone over read-only copies of both exes; every staff spell family decoded with
`tools/kfc` / `tools/impact`; full notes and the census in `dev32/out/spells-events/HOW-SPELLS-WORK.md`). Guide:
docs/kiln/modding/spell-events.md; native: docs/kiln/services/combat.md ("Spell cast phases").

- **The ranged weapon state machine** (S `0x214870`, C `0x47e840`, instruction for instruction the same; one caller each,
  `server_player_ranged_weapon`'s update S `0xd9b75` / C `0x2ef225`) takes `(StateMachine* = &RangedWeapon.stateMachine, Input*,
  new WeaponParameters*, now, blocked, sequencePlaying)`. `keen::ranged_weapon::Input` is `{aim, charge, fire, specialAbility}`,
  built by the update's input step (S `0x213150`), which also writes `RangedWeapon.currentTrigger`, `triggerWeaponInstance` (the
  staff) and `triggerAmmunitionInstance` (the spell) and leaves the inputs off for an item that cannot be used (S `0x210840` sets
  `usageFeedbackMask`: the "not enough mana" feedback). `isFireQueued` (+0x39) is set by a fire press (S `0x2130c0` / `0x210be0`:
  a staff at once, a bow only in the last 250 ms of its draw). Transitions: Holster/Aim with `charge` -> AimAndCharge; AimAndCharge
  with fire queued and `elapsed >= chargeDuration` (S `0x214640`) -> Fire; Fire after `fireDuration` -> FireEaseOut for a
  channelling spell, else AimAndCharge again while held, else Aim or Holster by `aim`. Every branch meets at S `0x21499e` /
  C `0x47e96e` (`movzx ecx,[rsi]; cmp al,cl`): Kiln's start/ready link. The new parameters are latched only from Holster, to a
  lower state, or for a special ability (S `0x2149a9..0x2149cc`). A cast the game refuses (no mana) has `charge` and `fire` off,
  so from every state it goes to Aim or Holster by `aim`: kiln.combat.cast sends a refused start and an aborted ready there too
  (from Fire it would otherwise sit in Fire, Shooting set, step after step).
- **The cast sequence starts in AimAndCharge.** On its initial update the update sets the actor's InRangeCombat (25) and
  InRangeCombatPreparing (26) bits, clears Shooting (27) and triggers the spell's sequence through the TriggerSequence writer
  S `0x378b0` with trigger `ExternalAbortAndOverride` (0x18) and the trigger weapon and ammunition as used item and ammunition
  (S `0xdb130`). So refusing the change into AimAndCharge starts no sequence and spends nothing.
- **Releases.** `items/ActorSpawnUpdate` rolls a count (`RollCount` S `0x166d90`) per SpawnEntityEvent (S `0x471d7`,
  Combat.OnRelease's site) and per SpawnImpact (S `0x46ac4`; the count returns at S `0x46ac9`, C `0x22aec9`); the SpawnImpact branch
  keeps the Actor at `[rbp+0x390]` and reloads the program iterator from `[rbp+0x660]` (the update's first argument's home) for its
  spawn (S `0x47045`). Of the 26 staff spell families: SpawnEntityEvent own projectile (Fire Bolt, Fireball, Ice Bolt, Lightning
  Ball), SpawnEntityEvent fixed templates (beams `Attack_Player_*Beam_Follow`, meteors, zones, totems, skeletons, light burst,
  acid cone, magic shield), SpawnImpact programs (mana drain, lightning, bone and heal channels, chain lightning and chain heal,
  shock wisp).
- **The spawn parameters** (`ActorSpawnParams`, built per spawn by `visuals/ResolveSpawnEntity` S `0x404d0` at `rbp-0x60` of
  `items/ActorSpawnUpdate`, read by `spawn/ActorSpawnEntity` S `0x431c0`): `+0x8` the template reference (the item's
  `placedEntity` for an empty event template), `+0x30` the spawn rotation (quaternion x, y, z, w; local +z forward, +y up),
  `+0x80` the launch velocity in the spawn's frame (x, y, z: the item's `placedEntityLocalSpawnVelocity` `+0x434`, the
  ammunition's when not zero, or the event's `spawnVelocity` `+0x130` with `ignoreSpawnVelocity` `+0x12f`), `+0xe0` consume.
  ActorSpawnEntity turns the velocity by the rotation (S `0x45219..0x45343`: `v' = v + 2 q x (q x v + w v)`) and adds it to the
  spawn command as the entity's Velocity (component hash `0xfb332100`, 12 bytes). So a spawn's direction is its rotation and
  its speed the velocity's length: kiln.combat.release writes both at the spawn call (`combat/release.params_rot`,
  `params_velocity`) for a handler's `direction` and `speed_scale`. The SpawnImpact branch builds the same parameters and calls
  the same function (S `0x47045`): not steered by Kiln (its impact appears where its program aims).
- **Payments after releases.** `actor_pay_usage_cost` (#262, update S `0x46180`) runs after `actor_spawn_entity` (#261) in a
  step: both touch `Actor` (spawn writes it, pay reads it), so the scheduler orders them by registration. Per actor it walks the
  step's window and calls the payer `combat/CostPay` (S `0x41b30`, C `0x225f30`; its only caller, S `0x46289`, which reads no
  result) for each PayUsageCost event with `rcx` = a copy of the trigger's cost item, `rdx` = the event, `r8` = the program
  iterator (the Actor at `[r8+8]`, `combat/cast.pay_actor`); the game skips the call when there is no cost item and the event has
  no costs of its own. A staff spell's costs sit at its release's time (Fireball: SpawnEntityEvent, PayUsageCost mana and
  PayUsageCost consume at 0.65 s), so they are paid in the release's step, after it: kiln.combat.cast's refund cancels those
  calls for a refused release's Actor.
- **Paths.** Bolts: `Projectile` + `Velocity` (the spell item's `placedEntityLocalSpawnVelocity`, z 26 to 42), `Gravity` x
  `StaticGravityModifier` (0.1, 0.075), continuous spheres; spawn mode `RangedCrosshairOrTowardsCombatTarget`. Beams:
  `MoveColliderWithRay` (`PlayerCameraDirectionOrTowardsCombatTarget`, picking ray from the crosshair against World/Solid/Fluid,
  cut-off ray from the hand against World/Fluid, `maxLength` 20 m, `TargetPosition` written), `LifeCondition`
  InRangeCombatShooting, program ticking every 0.25 s. Ground spells: spawn mode `Cursor`. Channels and chains: `getLockedTarget`
  and `SetTransform` to the target. No spell program raycasts; the acid cone's `RayCastSpawner` drops pools along its path.
- **Impacts.** Collisions reach a program's OnCollision stream through `impact_prepare`; `forEachCollisionInStream` gives other
  entity, root, position, normal, transform, material and a combat-target flag; hits are `applyDamage` (result 1 = landed,
  `wasBlocked` out) and `applyBuff`. `impact_simulation` declares `ImpactItemConfig` (used item, ammunition) and `ImpactHierarchy`
  for other entities, which kiln.abilities' `native_ecs_read` reads inside a call: that is how SpellEvents tells a spell's impact
  (ammunition in the Spell equipment slot) from the rest.
- **Every spell delivery has a lifetime** [data]: of the spell items' `placedEntity` templates in the census, every projectile
  carries `LifeTime` (bolts 4 to 8 s, Lightning Ball 6 to 8 s) and every zone too (4.5 to 12 s; Magic Shield 45 to 60 s). So a
  delivery whose world touches are all passed through (SpellEvents' cancelled `Landed`) still ends.
- **The beam's length** (`MoveColliderWithRay.maxLength`) is a template component, read from the template each step for every
  beam of it: no per-entity copy, so no per-cast length (a clone template with another length, as Kiln.Blocks' held beam
  `Range`, is per spell).
- **Not traced:** what the prediction world spawns at a release; whether a terrain collision's other entity is 0 on every
  surface.

## 19. A summon's link to its caster (0.2.0-dev.32.37, SummonBlock despawnWith/max; server 27235125) **[dis] [data]**

From the summon-lifecycle lane (`dev32/out/summon-lifecycle/`: the disassemblies, and a survey of the 572 programs with
`tools/impact dis`). RVAs of server 27235125 (image base 0x140000000).

- **The link is `DespawnLink`** `{parentEntityId @0, despawnOnDeath @4}` (8 bytes, hash `0x7a10128f` of
  `keen::ecs::DespawnLink`). The `despawn_link` system (`0xf5240`, its descriptor at `0x13af540`) visits every entity with
  it: parent id 0: a component command (type 4, the same call `0x5fda50` that adds components with type 3) with the
  DespawnLink hash, i.e. the link is taken off, not the entity; parent not found (`0x652190`): the child is destroyed
  (`0x5ff910`); found and `despawnOnDeath` set: destroyed when the parent has no component of the system's second accessor
  (an actor state) or that state's test 7 (dead, as `ActorStateTest 7` elsewhere) is true; else kept.
- **Who sets it.** (a) An actor's sequence spawn (`0x45351`, around `0x459fc`): when the event's byte `+0xec` is set, a
  type-3 command gives the spawn `DespawnLink {the actor, 0}`. (b) An Impact program's `spawnEntity` (native `0x18f5b0`,
  worker `0x18fa90`): `addDespawnLink` (`args[2]`, request byte `+0x6f`) adds `{request +0x48, 1}` at `0x191092`, where
  `+0x48` is `0x65f4b0`'s answer, the current row's entity: **the program's own entity**, with `despawnOnDeath` forced on.
  Of the 278 vanilla `spawnEntity` calls, 2 set it (`c3b8b9f6`, `d850d2b7`; both spawn and `dself` at once). The
  `owner` argument does not reach the link (request `+0x64` is the `OverrideLevel` written at `0x1908b4`).
  (c) Templates: the player totems (`Prop_Player_Ally_Totem_*`, 17 templates) carry `DespawnLink` and `SpawnLimit` in the
  template itself (how their parent is filled was not traced).
- **The game's cap**: `SpawnLimit {spawnLimitPool}` (1 byte) on the summon's template; `LimitedEntitySpawn`
  (`spawnedEntities[12]`, hash `0x3cab2a43`) on the owner. `limited_entity_spawn` (`0xfd4b0`) sorts the owner's list by pool
  (8: Totem, Skeleton, GemOfLesserNecromancy, GemOfNecromancy, GemOfGreaterNecromancy, RootSpellZone, BlizzardSpellZone,
  FirePillarSpellZone), drops ids that are gone, and destroys the oldest of a pool over its limit: Totem the owner's
  `MaxTotemCount` (`0xa46406e3`), Skeleton `0xef5720fe`, the others constants (`0xfd8d0` jump table). There is no
  despawn on the owner's leave or death in it.
- **So for a SummonBlock** (whose program is its delivery: it ends with `dself` and has no actor state) the game's link
  can only name the delivery, and `despawnOnDeath` would take the summon at the next `despawn_link` pass; a program can
  name no other parent, and the pools' limits are the game's. Kiln keeps the link and the cap (`Summons`, native
  `kiln.Summon`; docs/kiln/services/abilities.md "Summons"). A mod's own C# spawn can still give `DespawnLink {caster, 1}`
  through `SpawnOptions.Components` (applied before the entity's first tick).
- **Not checked:** the order of `despawn_link` and `impact_simulation` in a step; which component the death test reads;
  how a totem's template DespawnLink gets its parent.

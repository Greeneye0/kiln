# Villager combat bodies and the villager death guard (since 0.2.0-dev.31.33)

Kiln provides the framework for villager companions that fight: the game's own survivors (Gunther Galeforth, Hannah
Reed, the crafters' assistants) can carry a combat body and fight with the player's moves, as Living Legends'
Sidekicks and Vanguards do. This page is the body and its guard: which villagers can fight in a start, what their
template gets, and how Kiln keeps a fighting villager alive. A mod's orders (VillagerCombat's Fight, Order and Stand)
are on [npcs.md](npcs.md); the evidence and the plan are [docs/re/villager-combat.md](../../re/villager-combat.md).
Asked for by Marshall (Living Legends).

| Layer | Where |
|---|---|
| Block | `VillagerCombatBlock` and `NpcBlock.Combat` / `NpcCombat` (Kiln.Blocks, `VillagerCombat.cs`, `Npc/NpcModel.cs`): staged in `OnBoot`, `"villagerCombat"` in `blocks/*.json`, or `"combat"` on an `npcs` block |
| Bodies | kiln.content's patches collector: `native/services/villager_templates.h` (58 templates), `native/services/content/villagercombat.hpp` (the brains and patch), `gamedata_bootpatch.cpp` (prepare, `kc_npc_combat_v1`), `gamedata_bootstruct.cpp` `boot_merge_colliders` (the collider union); kiln.quests: `native/services/quests/native_pack.cpp` (`npc_block_index`), `questpack.cpp` |
| Guard | kiln.combat: `native/services/combat/villager_guard.h` (the rules), `combat.cpp` (the hit hook, floors, backstop); table `kiln.combat.villagers` v1 (`native/core/abi/services/kiln_villager_guard.h`) |
| Targeting | kiln.npcai: civilians with a body are no one's hostile target (`npcai.cpp`, "villager combat bodies") |
| Downed | Kiln.Creatures: `VillagerDownedPolicy`, `VillagerDownedOutcome` and the driver `VillagerDowning` (`VillagerDowned.cs`) |
| Tests | `native/services/content/tests/villagercombat_test.cpp`, `villagercombat_collector_test.cpp`, `bootpack_test.cpp`, `mergecolliders_test.cpp`; `native/services/quests/tests/bootpack_compile_test.cpp`, `bootpack_native_test.cpp`, `quest_clone_order_test.py`; `native/services/combat/tests/guard_test.cpp`; `native/services/npcai/tests/shield_test.cpp`; `managed/tests/Kiln.Blocks.Tests/VillagerCombatTests.cs`, `NpcBodyTests.cs`; `managed/tests/Kiln.Host.Tests/BootFingerprintTests.cs`; lab `mods/tests/villager-guard-test` (a dedicated server, no player; the lab switch `kiln/data/kiln.creatures/force-ready`) |

## Which villagers can fight

```json
{
  "format": 1,
  "villagerCombat": {
    "sidekicks": {
      "villagers": ["game:townsfolk_male_villager_01_gunthergaleforth", "game:townsfolk_female_villager_01_hannahreed"],
      "styles": ["swordAndShield", "greatsword"],
      "brain": "companion"
    }
  }
}
```

```csharp
public override void OnBoot(BootContext boot) =>
    BootDefinitions.For(boot).Define("sidekicks", new VillagerCombatBlock
    {
        Villagers = ["game:townsfolk_male_villager_01_gunthergaleforth", "game:townsfolk_female_villager_01_hannahreed"],
        Styles = [VillagerFightStyle.SwordAndShield, VillagerFightStyle.Greatsword],
    });
```

- The mod needs `"boot": true`, `"side": "both"` and `"clients": "mod"`: a body is a change of the villager's template,
  made before the game starts, and every client needs the same one. The join check covers the block and what kiln.content
  made of it in that process (row `villagers.combat.body`: the villagers that got a body, or none): a client whose death
  guard was off, and so kept the game's villagers, does not match a server with bodies.
- **`villagers`**: creatures registry ids, `"game:"` and the template's name in lower case. Since 1.0, all 58
  game villager templates can have combat bodies. This includes the 39 on the player's skeleton and the 19
  templates that use the [eight crafters' skeletons](villager-moves.md#the-eight-crafters).
- To name a [villager block](../modding/npc-blocks.md#a-combat-body-for-one-villager), use the mod id and original
  block name, for example `"villagers": ["village:tobin"]`. Use the value of `was` after a rename. The block must
  be present at startup and clone one of the supported game villagers. A missing block, an authored model or a
  regular quest NPC is refused. If another mod supplies the block, declare that mod as a dependency.
  The block's own author can also set `NpcBlock.Combat` or `"combat": {}` directly on the NPC.
  The block's own brain takes precedence. A mod asking for another brain for that NPC is refused.
- **`styles`**: the player's melee moves his graph gets (`unarmed`, `swordAndShield`, `greatsword`, `hammer`,
  `dualDaggers`); default sword and shield. Several blocks naming one villager add up their styles.
- **`brain`**: the tuning premade of his enemy brain, `companion` (the default: `AIs.Companion`, the game's own
  player-ally fighter), `vukah`, `scavenger` or `heavy`. One villager has one brain in a start: a second brain for him
  refuses the later mod.
- A body changes nothing by itself: the villager stays a civilian, his routines run, he talks, sleeps and keeps his
  quests. He fights only when a mod orders it, and Kiln never makes him fight by itself.
- Capability **`villagers.combat.body`**: available with the villagers that got a body in this start ("2 villager
  template(s) get a combat body: game:..."), unavailable with the reason. kiln.log: `boot: villager combat: <id>
  (<template>) gets a combat body from mod <mod>; styles ...` per villager.

[Quest clones](npcs.md) inherit the combat body of the patched original at startup. Name the original once.
The clone has its own entity and can receive orders independently. A clone of an unpatched civilian stays a civilian.
An explicit NPC block request applies only to the named clone. Kiln checks its source, brain and styles at the join.
The original and siblings never receive that patch. If another mod gives the original a body, the clone inherits it
without adding the colliders twice. A different brain for that clone is refused.

### What the body is

One resource patch of his template, owned by the first mod that names him:

- copied whole from the brain's template: the enemy brain (`Enemy01BehaviorState`, `EnemyArsenalReference`, `Aggro`,
  `ClearPathToTarget`, `FleeSensor`, `NetworkEnemy`), what a hit needs (`Health`, `NetworkHealth`, `Stamina`,
  `NetworkStamina`, `CombatFlags`, `DamageSusceptibility`, `DamageMod`, `Strength`, `Dexterity`, `Intelligence`), how his
  health and level come about (`Level`, `NetworkLevel`, `EnemyScaling`) and the client's `HealthBar`;
- the player's `HitReactionBehavior` (his flinches are the player's);
- the player's Combat and Solid collider shapes added beside his own Interaction and Steering shapes, mode by mode (a
  collider mode on another bone than the player's keeps his shapes alone), so he can be hit and players can still talk
  to him;
- the brain's switches: he moves, turns, runs, uses the threat system, goes back to his home zone and investigates hits from
  outside his 90° view cone (with `Awareness`, `investigateSetup.useSuspiciousSequence` and
  `awarenessSetup.checkFriendHitDistance` off, so neither noises nor nearby friend hits pull him off post and no skeleton
  sequence plays); no roaming, fleeing home, alarms, calls for help, taunts, prowling, idle turns, cover search or
  interaction, no dodges or flanks, never "guard me", and never destroyed after a death sequence;
- his `ClientLocomotion.runSpeed` 4.5 (the game's villagers have 6.5, the Vukah 4.5): the speed from which the game plays his
  Run state when the brain lets the game pick his gait, so a fighter faster than about 4.5 m/s runs (his real walk and run
  speeds stay the game's). **Combat is off in the template:** his
  brain fights only once a mod's order turns Combat on for him alone (kiln.creatures' per-creature features), so a body
  never fights by itself, also where a mod's order or Kiln's brain switch is not there.

The body is written into the template Kiln serves, so a mod that replaces that template whole keeps the body (since
0.2.0-dev.33.33, [assets.md](assets.md)); remove that mod and the body is back at the next start.

His faction (the players' side), home, bed, routine, dialogue and every component of his own stay. No loot, no XP
source, no fall, drowning or spawn-time components. Health and level are per villager and not saved: Kiln sets them again
after a load. A world saved with bodies loads without the mod as plain villagers, and the other way round (lab,
docs/re/villager-combat.md §2).

### Fail closed

A villager with a body who dies is deleted by the game (lab 2: "removed by the game" 1.6 s after his death). So kiln.content
makes no body unless kiln.combat's villager death guard is on in this process (row `combat.villager_guard`). Without it
the start goes on with the game's villagers, the mod's own resource patches still apply, and `villagers.combat.body` says
why. A start in which a block cannot be read refuses its mod before the game starts, naming the block.

## The villager death guard

kiln.combat guards every villager with a body in the server world (a dedicated server or a host), from his first step,
in any start where bodies were made (`villagers.combat.body`). In any other start none of this runs.

| His mode | Hits on him | His hits |
|---|---|---|
| Civilian (the default: no order) | none land (no damage, no reaction); no one targets him | none on the players' side |
| Fighting, targetable (and the death backstop holds) | land; a lethal one leaves him at 1 health and downs him | none on the players' side |
| Fighting, not targetable | none land; no one targets him | none on the players' side |
| Downed | none land; no one targets him | none |

- **The players' side** is players and everything of the Player, AutomatedPlayer and PlayerAlly factions: players, their
  summons and allies, the other villagers. A villager's hit on any of them never lands. Heals always land.
- **Never deleted.** A lethal hit is lowered so he keeps 1 health; no hit lands while he is down. Kiln's own health writes
  (`Combat.SetHealth`, `Heal`, `Attributes.Set` of Health) never take him below 1. In each Pre every villager with a body
  below 1 is put back to 1 before the game's death program runs again: the fighting and downed ones, and every one the scan
  of about once a second found, a civilian too (a game write that is no hit, a burn's attribute change or an admin's kill,
  reaches him as well). kiln.decisions' native death guard skips his death at the death boundary (the backstop: kiln.log
  `villager guard: armed ... death backstop on`).
- **Targeting.** kiln.npcai answers "no" for every hostile check about a civilian, downed or untargetable villager (the
  enemies' target gather and sensors), from the first scan after he appears (about a second; his hits are dropped from
  his first step either way). Friendship and the faction table stay the game's.
- **Orders.** The mode is the owning mod's order (`VillagerCombat`); Kiln never sets Fighting by itself.

### The death backstop (Kiln's guard beside the others)

The game re-scales an enemy brain's health in `enemy_scaling` (program #37) right before its death program (#38), so a
villager at 1 health whose maximum drops (a player leaves, his level or health factor goes back down) can reach 0 inside
one step, before any Pre. Only kiln.decisions' native death guard stops that death. So **a villager fights only while Kiln's
guard is set and works**: without it no hit lands on any villager with a body (as for a civilian), `set_mode` refuses
Fighting, and `villagers.combat` is unavailable with the reason (kiln.log `villager guard: no death backstop, so no
villager fights ...`, a warning). kiln.combat checks it at the server world's first Pre and about once a second after
(a fault of kiln.decisions or a refused death hook lowers `decisions.native_guards` or `events.death`).

kiln.decisions' `set_death_guard` takes one native guard per owner, from any number of owners (since 0.2.0-dev.32; in
0.2.0-dev.31.33 it took one at a time and refused a second owner): at each lethal visit every guard is asked in the order
they were set, and the death is skipped when any of them says so. In a start with villager combat bodies kiln.combat sets
its guard at the server world's first Pre; dev.32's pets (kiln.pets) set theirs when a pet is guarded, so villager bodies
and guarded pets share a start (kiln.log `decisions: a native death guard is set (owner N): 2 guard(s) ...`). Each owner
removes only its own guard. A refusal is left only for an owner that asks for a second guard function
(`decisions: owner N asked for a second native death guard: refused`).
- kiln.log (`combat:`): `villager guard: armed (villager combat bodies in this start): ...`, the first downing
  `villager guard: a lethal hit on villager N (by M) left him at 1 health; he is downed`.

### Downed

What a downed villager does next is his mod's choice, `VillagerDownedPolicy` (the Downed option of a fight order):

```csharp
var policy = new VillagerDownedPolicy { Duration = TimeSpan.FromSeconds(30), RecoverHealth = 0.5, Then = VillagerDownedOutcome.Recover };
```

| Member | Default | |
|---|---|---|
| `Duration` | 20 s | how long he stays down (tested 1 s to 1 h; other positive durations warn once) |
| `RecoverHealth` | 0.25 | his health when he gets up, a share of his maximum (more than 0; tested up to 1, higher values warn once) |
| `Then` | `GoHome` | `GoHome`: a civilian again, his routine walks him home; `Recover`: he fights on (his order goes on); `StayDown`: down at 1 health until his mod stands him up |

`VillagerDownedPolicy.Default` is Kiln's default: down for 20 s at 1 health, then up at a quarter of his health, as a
civilian, walking home.

## Native: `kiln.combat.villagers` v1

`api->service("kiln.combat.villagers", 1)` (kiln-combat.dll; `kiln_villager_guard.h`): `set_mode(entity, mode, flags)`
(tick: `KILN_VILLAGER_CIVILIAN`, `_FIGHTING`, `_DOWNED`; flag `KILN_VILLAGER_TARGETABLE`; `NOT_FOUND` for an entity that
is no villager with a body, `UNAVAILABLE` when the guard is off or not armed, or for `_FIGHTING` without the death
backstop), `mode(entity, &flags)` (any thread),
`read_downed(out, capacity)` (tick: the downings since the last read, `KilnVillagerDowned` 32 bytes), `status(out)`
(`KilnVillagerGuardStatus` 264 bytes: on, armed, backstop, records, the counters, a detail text). Records and downings end
with the server world.

## Capabilities

| Row | Reported by | On when |
|---|---|---|
| `combat.villager_guard` | kiln-combat.dll at its load | the hit hook and the health functions are in (`combat.hits`, `combat.health`); whether villagers may fight also needs the death backstop (status `backstop`, `villagers.combat`) |
| `villagers.combat.body` | kiln.content's patches collector, in the boot generation's prepare | a block gave at least one villager a body in this start (the text names them); unavailable with the reason when the guard is off |
| `kiln.combat.villagers` | core (the table is registered by kiln-combat.dll) | the table is here |

## Lab results

Dedicated lab server, no player (Kiln 0.2.0-dev.31.33, server 26430253, 2026-11-29; `mods/tests/villager-guard-test`,
evidence kept with the dev.31 villager-body lab), 24 PASS, 0 FAIL:

```
boot: villager combat: game:base_npc_townfolk (Base_NPC_Townfolk) gets a combat body from mod villager-guard-test; styles swordAndShield
boot: resource patch .../villagerCombat@lab/base_npc_townfolk: ... 21 component(s) copied
boot: resource patch ...: 14 collider shape(s) of c3db66d6-... added beside its own (2 collider mode(s) on another bone kept as they were)
villager guard: armed (villager combat bodies in this start): ... death backstop on (kiln.decisions' native guard)
PASS the body: he has Health (84/84)
PASS civilian: a hit of the Vukah does not land (Dropped, 84/84)
PASS Combat.SetHealth(0) leaves him at 1 (1)
PASS civilian: the Vukah does not take him as its target (target 0)
PASS his brain does not fight by itself (state Idle: no Combat feature without an order)
PASS fighting: a hit lands (Applied, 84 -> 74)
PASS a lethal hit leaves him at 1 health (Applied, 74 -> 1, killing blow False)
PASS 5 s later he is still in the world (True)
PASS downed: no hit lands (Dropped)  /  downed: Combat.Kill does not land either (Dropped)
PASS his hit on a player-ally skeleton does not land (Dropped, 84 -> 84)  /  his hit on the Vukah lands (Applied, 119 -> 109)
PASS the default policy: up at a quarter of his health (21, want 21), a civilian again (mode 0)
```

## Not seen in a real game yet

The game villagers were checked on hand-made data on the host and on a dedicated lab server without a player
(`mods/tests/villager-guard-test`). The NPC block path has host tests only. Not seen: the merged colliders and the health bar drawn in a client, his flinches, a
fight with a player near (the villager's own worker then runs), a hosted world, a client joined to a server.

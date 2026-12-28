# kiln.combat: engine evidence (server svn 1285601)

Build: dedicated server, Steam build 26404334, svn 1285601, exe sha256 `c5c9fe50…`, image base `0x140000000`. Addresses
are RVAs. Sources: EMF 0.3.3 (MIT) `docs/engine_parts/combat.md` (build 1269579) and `re_attributes_menu.md` Part 1
(1273043), re-found on this build with capstone (`tools/sigport/peimg.py`), the program list parsed from
`RegisterAllPrograms`, and Ghidra 12.1.2 headless decompilation (no auto-analysis) of the functions named below; then
checked live in the `combat` lab (a copied world, no player connected, test mod `mods/tests/combat-test`).

Everything below that the code depends on is captured at boot by `sigdb/symbols/server.d/combat.json` (patterns with
typed holes). The same file resolves on the old build 1273043 with that build's addresses
(AttrFind `0x986f90`, ApplyHit `0x18b8c0`, HitConclusion `0x190670`, AllocPendingHit `0x9819c0`, death `0x85bf0`) and
identical layout constants.

Tags: **static** = read in the code at the address given; **live** = seen in the running lab.

## Programs involved (registration order on this build, from `RegisterAllPrograms` `0x245960`)

| # | Program | Update | Flags | Access (abridged) | Role |
|---|---|---|---|---|---|
| 38 | `death` | `0x89660` | 0 | read Health, PlayerState?; write Actor, ActorInput; sys-read AttributeRegistry; events-out EntityDiedEvent | Health < 1 -> Actor dead state; EntityDiedEvent (see below) |
| 248 | `clear_hit_candidates` | `0x195c80` | 0x4 | sys-write impact::ImpactSystem | empties the pending list (`0x98d760`), moves the overflow pool in |
| 253 | `actor_basics` | `0x76630` | 0 | events-out EntityDiedEvent | second EntityDiedEvent source |
| 390 | `fall_damage_infliction` | `0x8a3c0` | 0 | write Health | fall damage without a hit (mid hooks, see "Fall damage") |
| 417 | `combat_experience_source` | `0xf17d0` | 0x4 | events-in EntityDiedEvent, HitEvent; other-write ExperienceSource | kill credit / XP from HitEvent.rootSourceId |
| 454 | `trigger_knowledge_on_kill` | `0x1bd4e0` | 0x4 | events-in EntityDiedEvent | the events-in queue reader Kiln copies |
| 510 | `impact_simulation` | `0x197cb0` | 0x1200 | sys-write ImpactSystem | impact graphs; the ApplyDamage native queues hits |
| 511 | `impact_hit_conclusion` | `0x195e00` | 0x4 | sys-read BasicPlayerInfos, ColliderSystem, AttributeRegistry, ImpactRegistry; sys-write TrackingSystem, WaterSimulationServer, ImpactSystem; other-write Health, Mana, DynamicOnDestroy, Stamina; events-out HitEvent, NoiseEvent | applies the pending hits |
| 524 | `network_health_attribute` | `0x8bf20` | 0 | read Health; write NetworkHealth | copies Health into the replicated NetworkHealth |
| 672 | `health_recharge` | `0x57190` | 0 | write Health | regeneration (no hit; mid hook, see "Regeneration") |

## Health attributes

| What | Value | Where | Tag |
|---|---|---|---|
| `attrFind(out, id, registry)` | `0x991820` | pattern `89 54 24 10 53 48 83 EC 20 48 8B D9 48 8D 54 24 38 49 8D 48 {68}`: `lea rcx,[r8+0x68]` = the registry's id map; result `{u8 err; u32; AttrInfo* info}`, info `+0` rootId, `+0xC` u16 slot | static |
| `attrAdd(comp, registry, delta, id)` | `0x190810` | rel32 of the call in applyHitToEntity's Health block (`44 8B 0D … 49 8B CE E8`); `slot += delta`, re-runs the root's formulas, no clamp, no markWritten | static |
| Health component | hash `0xDC101091`, 40 B: `+0` rootId, `+4` u16 storage offset, `+6` flags (bit 0 initialised), `+7` count, `+8` 8 x s32 | death program `0x89660` and applyHitToEntity use exactly this | static |
| current / max ids | `0x8EB84995` / `0xDC8358BE` | immediates in death (`mov edx,0x8eb84995`) and applyHitToEntity | static |
| registry | singleton `impact::AttributeRegistry` (`api->singleton`), the object attrFind takes | death passes its iterator slot; live: `AttributeRegistry 000000000A834BE8` | static, live |
| live | spawned `Enemy_Vukah_Melee`: `GetHealth(A) = 119/119`, `NetworkHealth(A) = 119/119 matches`; after `Damage(A, 10)`: `119 -> 109`, `NetworkHealth(A) follows: 109` two steps later; `SetHealth(A, 59)` -> `NetworkHealth(A) after SetHealth: 59` | combat-test | live |

So an attribute write through attrAdd from the tick thread (Pre or Post, no program running) reaches clients: the
game's own `network_health_attribute` copies it into `NetworkHealth` and marks that written. Health itself is
`server_only` + `do_not_save`.

## Attributes: stamina, mana, body heat, oxygen (kiln.combat v2; server build 26430253, svn 1287369, exe `f0d824be…`)

Health is one of many attribute components. The same two engine functions read and write all of them, so v2 generalises
`attrAdd` from Health to the other four; nothing new had to be hooked. Tags as above.

**Where the ids come from (static + data).** The game builds `impact::AttributeRegistry` from one resource,
`keen::AttributeContainerResource` (`8f1fd455-a5bf-4184-a77c-7123955d6e04`, 17,579 bytes, 59 groups). Decoded with
`tools/kfc` (`kfc.py decode`) and the game's reflection:
`attributes` = `BlobArray<BaseAttributeResource>` (28 B each: `type` HashKey32 +0 = FNV-1a of the value type, `sint32`
for these five; `ids` +4; `structure` +0xC; `debugNames` +0x14). A BlobArray is `{s32 offset from the field's own address,
u32 count}`, a BlobString `{s32 offset, u32 length}`. `ids[i]`, `debugNames[i]` and `structure[i]` describe slot `i` of the
component's `dataStorage`; `ids[0]` is the group's root id, which is the component's `rootId` (+0). `structure[0].calculation`
is the formula `attrAdd` re-runs: u32 commands `op << 16 | argument` (`keen::AttributeOps`: Load0 1, Load 2, Clamp 12...).
**[data] [refl]**

| Pair | Component (hash) | Size | Current | Minimum (slot) | Maximum (slot) | Slots | Formula of the current value |
|---|---|---|---|---|---|---|---|
| Health | `keen::ecs::Health` `0xDC101091` | 40 | `0x8EB84995` | `0x80ABBEB8` (1) | `0xDC8358BE` (7) | 8 | `[Load 0, Load 1, Load 7, Clamp]` |
| Stamina | `keen::ecs::Stamina` `0x92410664` | 40 | `0x04B6AA8B` | `0x519C89A1` (1) | `0xF443C410` (2) | 8 | `[Load 0, Load 1, Load 2, Clamp]` |
| Mana | `keen::ecs::Mana` `0x4D7229A8` | 40 | `0x6AA2574E` | `0x9FD4B645` (5) | `0x17536777` (1) | 8 | `[Load 0, Load 5, Load 1, Clamp]` |
| BodyHeat | `keen::ecs::BodyHeat` `0x2F5BF675` | 40 | `0xC7AEAF1D` | `0x227C527E` (7) | `0x783EC3B6` (1) | 8 | `[Load 0, Load 7, Load 1, Clamp]` |
| Oxygen | `keen::ecs::Oxygen` `0xCE399097` | 32 | `0xF0E36BEC` | `0x5B8230C8` (2) | `0x13B6298C` (1) | 6 | `[Load 0, Load 2, Load 1, Clamp]` |

Health, stamina and mana equal EMF's `EMF_ATTR_*` ids (`emf_api.h`), which is how EMF's `attribute_get`/`attribute_add` map
onto this table. Every component is `{u32 rootId, u16 storageOffset, u8 flags (bit 0 initialised), u8 storageCount}`
followed by `dataStorage`; Health, Stamina, Mana and Oxygen derive from `SInt32Attribute`, BodyHeat from
`UInt32Attribute` (the resource still types the group `sint32`, and the formula is a signed clamp, so Kiln reads every slot
as s32). `host test native/services/combat/tests/run.sh` resolves the table from the real resource bytes and checks all of it.

**BodyHeat runs on the signed interpreter** (dev.31; server exe `f0d824be…`, client exe `5d9ef2f1…` of Steam build
26430625; static reads of copies, the game was not run). The engine has three attribute interpreters: signed (`idiv`;
S `0x14003d730`, C `0x140220410`), unsigned (`div`; S `0x140064920`, C `0x140251cc0`) and float (S `0x140052800`, C
`0x1402359c0`). Which one runs is the registry's choice, by the type the resource gives the root, not the component's
class: the generic attribute dispatcher (S `0x14018b0e0`) reads the type hash at `info+8` of `AttrFind`'s answer (S
`0x14018b15f`, C `0x1403e9ebf`) and sends `sint32` (`0x9859f31e`) to the signed one (S `0x14018b53a`, C `0x1403ea29a`),
`uint32` (`0x32940bec`) to the unsigned one (S `0x14018b6ba`, C `0x1403ea41a`). The root recalculation after a plain add
(S `0x140052700`, C `0x1402358c0`: the root by the component's `rootId`, each non-empty program from the last entry to
the first, the result stored) uses the signed one, and that is what the BodyHeat recharge and depletion code calls after
adding its delta (`AttrFind(0xC7AEAF1D)`, then `add dword [slot]`; S `0x140054d46`..`0x140054d8d`, also `0x1400c1175`;
C `0x140237e96`..`0x140237edd`, also `0x1402d51d5`); `attrAdd` calls the signed one too (S `0x140190921`). The unsigned one has six direct
callers on each side, none for BodyHeat: the dispatcher's `uint32` branch, FreezingResistance_Heat_Source, Experience's
Experiance_Gain (twice), Level, and one site with ids `0xBBAEBAF7`/`0x5AB0B361` (a scan of direct calls: an
indirect one is not excluded). So BodyHeat's Clamp and BodyHeat_Max's
`ScaleToNewMax(LoadRef BodyHeat, Load0, BodyHeat_Max, BodyHeat_Max_Base + BodyHeat_Max_Adder)` are signed computations,
which is why kiln-sfi and kiln-eml (and the ShroudForge fork from its dev.31 pin) admit this one root's calculation as
`sint32` while every other root whose resource and storage disagree in signedness stays refused (`ENGINE_SIGNED_ROOTS`). **[dis] [data]**

**The add path clamps.** `attrAdd` (`0x190810`, the same function the Health block calls) does: `AttrFind(id)` →
slot `info+0xC`; refuse when the component is null or flag bit 0 is clear; `slot += delta` (a plain dword add, and the
root of the id is **not** compared with the component's, so Kiln checks that); then it walks the root's `structure`
from the last entry to the first (`0x991860` finds the root, `0x14003d730` is the formula interpreter) and stores each
result into its own slot. Entry 0 is the clamp above, so after `attrAdd` the current value is inside `[min, max]` for
all five pairs. Kiln clamps first as well (it needs the numbers for its result, and for the pairs that failed this check
on another build). `AttrFind` is `0x991810`: an open-addressing id map at `registry+0x68` → `{u8 err; u32; info*}`, info
`+0` the group's root id, `+0xC` the slot. **[dis]**

**How Kiln resolves it at run time** (`resolve_attributes`, `native/services/combat/combat.cpp`; the parser is
`attr_table.h`, portable and host-tested): kiln.types gives the layout (`keen::AttributeContainerResource.attributes`,
`BaseAttributeResource` size and field offsets, the element sizes of `ids`, `debugNames`, `structure`, `calculation`, the
values of `keen::AttributeOps` Load and Clamp) and refuses a shape it does not know; kiln.assets `resource_list` /
`resource_read` give the bytes; the five groups are found by the debug name of their first attribute (`Stamina` ...) and
their `<name>_Min` / `<name>_Max` neighbours; every id is then checked against the registry's own `AttrFind` (same root,
slot equal to its index) and the component type against kiln.types (`keen::ecs::<name>`, a struct deriving from
`keen::ecs::AttributeComponent`, big enough for its slots). The first server world logs one line per pair and
a total of five, or six when the optional Shroud timer below qualifies.

**Who carries what (templates, `kfc.py find-templates --components`).** Stamina: 600 templates with Health (all creatures);
Oxygen: 288 (most creatures: `Enemy_Vukah_Melee` has Health, Stamina, Oxygen); Mana: `1_Player`, `1_Player_AG2`,
`AutomatedPlayer` and `Player_Vukah_Melee` only; BodyHeat: `1_Player`, `1_Player_AG2`, `AutomatedPlayer` only. A creature
therefore has stamina and oxygen; the lab uses `Player_Vukah_Melee` for mana and `AutomatedPlayer` for body heat.

**What the game copies for clients.** Creatures: `NetworkStamina {u16 stamina, u16 staminaMax}` (hash `0xB1D0B93C`).
Players: `NetworkPlayerAttributes` (256 B) holds u16 copies: health `+0x84`, stamina `+0x8C`, mana `+0x94`, bodyHeat `+0x9C`,
oxygen `+0xB2` (each followed by its max). A raw `attrAdd` marks nothing written, so these copies are what reaches a client.
**[rt]** Both are written by the game's own programs within the step after a Kiln write (below).

**Lab (`mods/tests/combat-test`, lab `dev20-wp04`, port 26240, a copied world, no player; 203 PASS / 0 FAIL, `perkhit-test`
18 PASS / 0 FAIL on the same build).** **[rt]**
- Boot: `attributes: kiln.types found, kiln.assets found`, one line per pair (`attributes: Stamina: component
  keen::ecs::Stamina (0x92410664), current 0x04B6AA8B, min 0x519C89A1, max 0xF443C410, 8 slots, the game's formula clamps
  current to [min, max]`), `attributes: on (5 pairs resolved from the game's attribute resource)`. The resolved Health, Stamina
  and Mana ids equal EMF's constants and Kiln's old built-in Health ids.
- `Enemy_Vukah_Melee` carries Health 119, Stamina 24, Oxygen 10 and no Mana or BodyHeat (`Get` is null, `TrySet`/`TryAdd`
  are false, `Set` throws). `Player_Vukah_Melee` adds Mana 100 (Health 99, Stamina 12, Oxygen 30). `AutomatedPlayer` has
  all five (Health 200, Stamina 480, Mana 140, BodyHeat 10,000, Oxygen 30; the spawn needs no player).
- For every attribute a spawned entity carries: `Set(mid)` reads back `mid`; `Add(+5)` and `Add(-3)` land exactly;
  `Add(+100,000,000)` and `Set(int.MaxValue)` stop at the maximum (`BodyHeat 10000/10000`); `Add(-100,000,000)` and
  `Set(int.MinValue)` stop at the minimum (0); `TrySet`/`TryAdd` return the pair; Health through `Attributes` is
  `Combat.SetHealth` (`Set(Health, int.MinValue)` on a god-mode entity leaves 1).
- Replication: `NetworkStamina follows: 12/24 (stamina 12 after 2 steps, set 12)` on both Vukahs; `AutomatedPlayer
  NetworkPlayerAttributes.Stamina follows: 168/336`, `.Mana 70/140`, `.BodyHeat 5000/10000`, `.Health 100/200`,
  `.Oxygen 16/30 (value 17, set 15)` (oxygen regenerates one point a step). A game creature's own recharge moves stamina
  and oxygen a little after a write; the copy trails by a step.
- By id: `Get(0x04B6AA8B)` is the current value, the maximum id and the minimum id read their values with
  `IsCurrent` false; `Set`/`Add` on them throw; `0x12345678` and `0` (unknown) throw for Get, Set and Add; so does the id of
  `Level` (a component Kiln does not handle); `Stamina_Max_Adder` (`0x4114B3E5`) reads. Off the tick thread and for a
  missing entity: `InvalidOperationException` / null.
- Fail soft (a lab boot without `kiln-types.dll`): `attributes: kiln.types MISSING, kiln.assets found`, three attempts 250
  steps apart, then one `attributes: off: kiln.types or kiln.assets is not available`; health, hits and deaths kept
  working (the 48 pre-existing checks passed) and the server stayed up.

**Not seen in the lab.** A joined player's own values (the client reads `NetworkPlayerAttributes`; whether the client's
prediction overrides a server-side change to stamina or oxygen), saves of players (a raw `attrAdd` marks nothing written, so a
value that the game does not re-derive at login may not be saved; Kiln's only mark-written path, kiln.world
`mark_written`, needs the write record of a running ECS program, so a tick-thread call cannot use it, the same as for
Health), and whether the game's recharge programs for body heat
and oxygen fight a set value on a real player (client checklist).

## Remaining Shroud time

The resource and reflected storage match on clients 27093864, 27234833 and 27410447 and servers
27054986, 27094742, 27235125 and 27410843. These checks used offline copies. The sole `AttributeContainerResource` on each build has a signed 32-bit `FogResistance` group.
The initialized 32-byte attribute component stores six whole-second slots at +8. The game carries
fractions separately in `FogResistanceState`. See [the drain and HUD path](rules.md#5-the-shroud-timer-dis-dec-cap).

| Slot | Resource name | ID | Computation |
| --- | --- | --- | --- |
| 0 | FogResistance | `6951df16` | clamp(current, slot 2, slot 1) |
| 1 | FogResistance_Max | `b34ad82f` | max(60, slot 4 + (slot 3 − slot 5)) |
| 2 | FogResistance_Min | `11c09660` | stored |
| 3 | FogResistance_MaxAdder | `5a8b0a0f` | stored |
| 4 | FogResistance_MaxFlameBase | `31a34ef4` | stored |
| 5 | FogResistance_MaxSubstract | `b3a1581c` | stored |

The two resource formulas are `Load 0, Load 2, Load 1, Clamp` and
`Push 60, Load 4, Load 3, Load 5, Substract, Add, Max`. The game spells both names with “Substract”.
The signed interpreter on server 27410843 subtracts the last operand from the previous one at
`3e8f1`, adds at `3e877` and selects the greater signed value at `3edc8`. Both Hotfix 9 Shroud Fatigue
buffs (`51098401` and `513d7d7d`) refer to Impact program `07d4ce76-4466-4935-a378-c93411780d3b`
with a −240-second configuration. The program targets slot 5. Gear and buff adders use slot 3.
Slot 1 is already effective. Kiln checks it against the formula using widened arithmetic and refuses
inconsistent inputs or a signed overflow. Slot 0 may still exceed a newly reduced cap.

The ordinary `GameAttribute.ShroudTime` pair qualifies independently of the five required groups. It needs
the reflected operations, exact signed formulas and slots, matching component storage, registry mappings
and the server clock. Only the current id is writable. An Add of zero or a positive Add at or above max
returns the original reading without calling the game. Otherwise a change uses one AttrAdd and verifies
the same component, expected current and all five other slots. The native write reserves
`KILN_ERR_INTERNAL` for an uncertain outcome. A managed Try call throws in that case so a false result
always means the timer was untouched. The other pairs retain their ordinary downward clamp.

The server tick opens Pre before running the simulation. Post follows WaitWorldJobs and the end of the
world windows. Without that wait, the core skips Post. Thus back-to-back Get and TryAdd in the same
server callback see the live component without a simulation step between them. Pre precedes that step's
drain. A caller checking expiry should use Post and avoid intervening callbacks or writes.

On client 27410447 the server world's network copy looks up current, effective maximum and reduction
separately (`27d611`, `27d62f`, `27d64d`) and saturates each to a 16-bit unsigned value in
`NetworkPlayerAttributes` at +AC, +AE and +B0. UI data copies those fields at `2bbc6d`, `2bbc81` and
`2bbc95`. The player service reads the replicated values on a vitals scan (`playerstate.cpp`,
`t_scan` → `read_vitals`), even on the server. A Post write can follow the network copy for that step.
Neither that copy nor a snapshot establishes what the next HUD frame will show.

The `rules/ShroudDrain` dispatch is at server RVA `c39e5` on 27235125 and `c3a35` on 27410843.
On clients 27234833 and 27410447 hosting a server world it is at `2d9095`. On 27235125,
the server program clears Actor bit 13 at `c3866`, checks Dead and UnderWater, reads EnvironmentSensor
and treats a safe zone as temporarily clear. Dangerous and Death drain at different rates and set
InFog (`c3ce1`) before the lethal checks. The player snapshot reads the separate, 16-bit
`NetworkPlayerAttributes` copy. A mod cannot infer a gain from the next observation of that copy.

Checked restore therefore runs only in server Post, after the simulation and WaitWorldJobs, on the
world thread. It checks the live connection token, actor, health, sensor and all six slots together.
One game AttrAdd to slot 0 is followed by a fresh check of those same inputs and measured delta
before the call returns. It never modifies the fractional accumulator, equipment, rules or maximum.
No readback can establish HUD timing on a remote client. The host tests cover component data,
session and hazard changes, an uncertain write and the mod's single claim. In-game HUD, countdown,
hazard transitions and multiplayer replication after a gain still need direct observation.

## The hit pipeline

| What | Value | Where | Tag |
|---|---|---|---|
| pending list | `ImpactSystem + 0x110` {data, count `+0x118`, cap `+0x120`, grow fn `+0x128`}; overflow pool `+0x138` {data, count `+0x140`} | AllocPendingHit `add rcx,0x110` (captured `combat/hits.pool`), the clear function `mov rdx,[rcx+0x120] … mov [rcx+0x118],rdi` (captured cap/count), the conclusion's getter `0x992ed0` (`mov rax,[rdx+0x110]; mov rax,[rdx+0x118]`) | static |
| `AllocPendingHit(sys, kind)` | `0x98c040` | push onto `+0x110`, else onto `+0x138` (type byte not set there); push `0x99bab0` zeroes 0x150 bytes and sets unit scales / quaternion w at `+0x2C..+0x38` and `+0x12C..+0x138` | static |
| record | 0x150 B (3 captures: push `imul …,0x150`, clear, conclusion stride `add r12,0x150`) | first 0xF8 B = HitEvent; `+0x08` target transform, `+0x6C` hit point (float m; applyHit scales by 2^32 for terrain hits), `+0x78` normal, `+0x84` direction, `+0x90` rootSource, `+0x94` target, `+0x98` flags (2 captures), `+0xA0` rootTarget, `+0xA4` source, `+0xA8` permission source, `+0xBC` healthChange (captured), `+0xC0` staminaChange, `+0xC8` aggro, `+0xD4` impactId, `+0xE0` u16 reaction, `+0xE2` push-back, `+0xF0` target faction, `+0x108` source transform, `+0x140` mana cost, `+0x144` kind (captured; 0 entity, 1 terrain, 2 building), `+0x148` part (`combat/hit.part`, captured by `@combat/ApplyDamage.part`: original struck child entity saved when `applyDamage` propagates via `ImpactHierarchy` and overwrites `+0x94` with the parent; `0` on ordinary hits), `+0x14C` send HitEvent, `+0x14D` ignore consecutive | static |
| `impact_hit_conclusion` update | `0x195e00` | reads the list once at its start (`0x992ed0`), checks existence (`0x6451f0`), the consecutive-hit record (`0x994b00`, with `+0x14D`), mana (`+0x140`), Destructible minimum, then dedupes per root target (`rootTarget` if set, else target) and impactId keeping the largest abs(healthChange), the first at a tie (27235125: `0x199000`, `cmp existing, new; jge keep` at `0x1998e0`; why Kiln's area hits skip a creature's parts without health, docs/re/abilities.md "Explosions") | static |
| per-target impact map | capacity **4** (`FUN_140194a40(map, alloc, 4, 0)` per root target; root-target map 0x100) | static; **live**: 40 hits per step on 7 targets with distinct impact ids -> 2,252 of 3,200 applied (= 7 x 4 per step + rest), every extra hit reported `Dropped`. kiln.combat now defers a target's 5th+ Kiln hit to the next step: `3200 applied` with `HitsDeferred` > 0 | static, live |
| `applyHitToEntity(bool* propagate, EntityRecord* handle, ctx, HitCandidate* copy)` | `0x190fb0` | called 3 times by the conclusion (`0x196a19`, `0x196cee`, `0x196f10`), always on a **stack copy** of the record whose `+0x94` the conclusion rewrites with each ImpactHierarchy parent (`mov [rbp+0x2d4],eax` at `0x196a6c`). Returns early unless `CombatFlags.handleHits` (+2); `*propagate = CombatFlags.propagateHits` (+1) and is initialised by the caller (`mov [rbp+0x3e8],dl` at `0x1969bc`). Health block: `attrFind(0x8EB84995)`, `attrAdd(delta)`, killing blow when `> 0 -> <= 0` (`or [rbx+0x98],0x2000` at `0x1919d5`); Destructible without Health gets one through a kind-3 add (`0xdc101091`, size 0x28) | static |
| `alreadyHit(sys, impactId, target)` | `0x994b00` (rel32 of the conclusion's call at `0x1962d9`, captured) | impact instance (`0x9932f0`) -> its hit set (`+0x40`) lookup; pure reads. Kiln calls it in Pre for held hits with `+0x14D` set and does not report the repeats the conclusion will skip (not exercised in the lab: Kiln's own hits never set `+0x14D`) | static |
| entity handle | `0x64e480(ctx, id)` = the EntityRecord* from the entity map (`storage+0x148`) | static |
| `CombatFlags.immune` | not read by applyHitToEntity (only `+1` and `+2` are) | static |

### Hook points Kiln uses
- **`impact_hit_conclusion` update (`0x195e00`), before the original.** It is a SYSTEM program that sys-writes the
  ImpactSystem, so nothing else touches the list while it runs (clear #248, prepare #507, simulation #510 and cleanup
  #514 are serialised with it). Kiln (worker thread) moves the step's entity hits (`kind 0`) out of the list when they
  must be shown to managed handlers first, appends the hits decided in the previous Pre (`AllocPendingHit` + a 0x150 B
  copy) and its own damage() hits. Pushing in Pre or Post would be wiped by `clear_hit_candidates` at the start of the
  step (EMF's finding; the order is confirmed by the program list above).
  - live: `held game hit, handler None: delta 10 (want 10) … result Applied after 1 step(s)`, `Double: delta 20`,
    `Cancel: delta 0`; a held record copied out and re-injected one step later applies exactly like the original:
    the round trip is safe for the record (plain data: the push zeroes it, the tail +0xF8..+0x150 holds only scalars).
- **`applyHitToEntity` (`0x190fb0`).** One call per entity whose health the hit changes; the target is `copy+0x94`.
  Kiln returns without calling the original for damage on invulnerable entities (no health change, no HitEvent), and
  reads Health before/after (the conclusion owns other-write Health) for the DAMAGED event, the killing blow's attacker
  and damage() results.
  - live: `Damage(A, 10, attacker B): hit 2542: 119 -> 109`; `god mode drops a hit: Dropped, health 119/119, blocked 1`;
    `EntityDamagedEvent after the hit: 2542 -10 by 2543 119->109 Kiln`.
- No interception is possible on the tick thread: hits are produced (impact_simulation) and applied (conclusion)
  inside the same sim step, on worker threads. So handlers that change or cancel game hits need the one-step hold.

### Kiln hits (damage / kill)
A Kiln hit is a HitCandidate built like the game's (unit transforms, the target's CurrentTransform at +0x08, the
attacker's at +0x108, direction attacker -> target, rootSource/permission = attacker, rootTarget = target, a unique
impact id `0xCBxxxxxx`, `+0x14C` = 1 unless silent). It is "true damage": the conclusion does not re-run armour,
susceptibility, crit or block (that happens in the ApplyDamage native before queuing). Kill = healthChange of minus the
target's health read inside the conclusion. Kill credit: `combat_experience_source` reads the HitEvent's rootSourceId
(player ids get XP; client checklist). live: `Kill(A, attacker B): hit 2542: 119 -> 0 (killing blow)`, then
`EntityDeathEvent: victim 2542, killer 2543, source 2543, origin Kiln … 45 ms after the kill`.

## Repeats of a blow (server 27410843, exe `8fbc801b…`) [static]

**The game records that an impact hit a target only when it applies the hit.** The conclusion (`0x199050`) asks
`alreadyHit(impactId, target / rootTarget)` (`0x9a6a50`) only for records with `ignoreConsecutive` (`+0x14D`), keeps one
record per root target and impactId, and calls the per-hit apply (`0x1941d0`), which inserts `(impactId, target, time)`
into the impact's hit set (`0x9ab040`, called at `0x194428`) at its start, whatever the health change.

- A record that leaves the pending list before the conclusion (kiln.combat's canceled hit), or that is dropped before the
  apply body runs (god mode, shelter, villager guard, pet rule), is never inserted. The program's next `applyDamage` on that
  target is not filtered, so the blow is made again, in each step it lasts (lab: docs/kiln/services/combat.md, god mode;
  a hit dropped at apply by the shelter, villager guard or pet rule: every other step while a handler listens, see below).
- **A hit whose health change was set to 0 does not come again.** The conclusion has no test of the amount, and the insert is
  before the apply looks at it. Kiln's hold puts the hit back one step late; it lets the program make no other in between
  (below). The HitEvent goes out as for any hit, so reaction and push-back still come. Not tested in a running game.
- **Strikes without a filter.** 56 of the 161 programs that call `applyDamage` can call it again from the same instance with neither
  `filterConsecutiveHits` nor `ignoreConsecutive`: damage over time that waits between strikes (`433ed73d` 90 ms, `462c2dad` 144 ms,
  most 0.5 or 1 s) and perks that strike at each HitEvent. Each is a new blow with the same impact id, so
  `EntityHurtEvent.IsRepeat` looks back two steps only.
- **What one blow is** (vanilla programs, server): a creature's ordinary swing is one impact instance per strike (the
  sequence spawns an impact for each). 14 impact programs call `clearConsecutiveHits`, on a timer: zone spells and a few
  creature attacks, which strike again from the same instance. A canceled strike of those is offered every step anyway
  (it never enters the hit set), so nothing in the record separates its next strike from a repeat of the last.

### A held hit and the programs' own filter (0.2.0-dev.33.31; static, not tried in a running game)

`alreadyHit(impactSystem, impactId, entity)` (`0x9a6a50`: the impact instance, then a lookup of exactly that entity in its
set at `+0x40`) is asked by the conclusion (`0x1995e3`, `0x199600`, records with `ignoreConsecutive` only), by
`filterConsecutiveHits` (`0x185ca4` in `0x185ba0`: removes each entry of the program's stream whose entity it says yes
for), by `isConsecutiveHit` (`0x18bd1b`) and by one path of `applyDamage` that queues no record (`0x18116b`). The set is
written by the per-hit apply (`0x194428`, whatever the amount) and by that path (`0x18123b`). Client 27410447 has the same
function (`0x126d520`) and the same five places; `impact_simulation` runs in the server world only, so a hosting player's
client world does not ask. An impact id carries a generation in its top 8 bits, which the instance lookup compares
(`0x9a5240`): an id used again after its impact ended is another id.

What one applied hit is written down for: the conclusion keeps one record for each (root target or target, impact), the one
with the largest absolute health change and the first at a tie. It applies it to the record's target and then, while the
entity's `CombatFlags.propagateHits` is set and it is not the root target, to its `ImpactHierarchy.parentImpactId` (the root
target when it has no hierarchy), six entities at most (`0x199cf5` to `0x199d85`). Each of them is written into the set. In the
game's data 61 child parts do not pass hits on, 14 of them pieces of armour with health of their own (masks, hands and feet of
the cyclops and the heavy skeletons), and in 83 places a part that passes hits on hangs from another one that does.

`clearConsecutiveHits` (`0x184470` to `0x99d070`) takes out each entry that is at least the given time old, counted for each
entry from when it was applied. So with a hit handler every tick of such a zone comes one step later after the one before.

A program that filters only for itself (no `ignoreConsecutive` on its call), on a target it keeps touching:

| step | no hit handler | handler, without Kiln's answer | handler, with it |
|---|---|---|---|
| N, programs | filter passes: record 1 | record 1 | record 1 |
| N, conclusion | applied and **recorded** | held: nothing recorded | held |
| N+1, Pre | | the handler gets record 1 | record 1 |
| N+1, programs | filtered: no more | filter passes: **record 2** | filtered |
| N+1, conclusion | | record 1 applied, record 2 held | record 1 applied and recorded |
| N+2, N+2 conclusion | | the handler gets record 2; **applied too** | filtered |

No timing luck is needed: it happens whenever the contact lasts into the next step (a lab saw one swing offer an
invulnerable Vukah four times in four steps). The conclusion does not check record 2 (no flag), and `PendingImpacts`
covers only flagged records.

kiln.combat answers `alreadyHit` after the game (`on_already_hit_after`): yes when a hit of that impact is held or about to be
put back and the game will write it down for that entity, by the rule above (`counted_entities`, `each_counted`). At every place
that asks, this is what the game would have said had it applied the hit in its own step. Not inside the conclusion (which asks
about those very records), not for Kiln's own question in Pre (`held_repeat`), not for a hit that a stronger one of the same blow outdoes, not for damage on a god-mode target (the
game writes none down), and not for another world's `ImpactSystem`. A canceled hit leaves both lists in Pre, so its program
offers it in the next step as before. A repeat with the flag is still dropped by `PendingImpacts`, which goes by the same rule.
Without the two fields in the build's types a hit counts for its target and its root target, with one line in `kiln.log`. Test:
`native/services/combat/tests/repeat_hold_test.cpp` (red without the answer, and without each part of the rule).

**0.2.0-dev.33.31 had this wrong, 0.2.0-dev.33.32 repairs it.** Pre asks the same function whether a held hit with
`ignoreConsecutive` repeats one the game has written down. The answer was given to that question too, and the hit being judged was
still in the list: every such hit was its own repeat and was dropped, never reported and never applied. So while a mod listened
to hits, blows with the flag did nothing (server lab, two Vukahs on one player: 6 and 7 blows landed in 20 s without a handler,
1 in 30 s with one that does nothing; of 94 hits held then, 1 was put back). Pre now asks for the game's own record alone.
A mod that calls `alreadyHit` itself from its hurt handler, about the hit it was just given, is still told yes.

Limits: a hit dropped at apply for another reason than god mode (shelter, villager guard, pet rule) is offered every
other step, not every step. No program of the game reads `GetConsecutiveHitCount` (`0x189730`), which counts a held hit only
once it is applied. A program that filters and also clears its hit set at every step would hit every other step
while a handler listens; the game has none (its shortest reset is 50 ms, on a program without a filter; those with one
wait 200 ms or more).

**Which of the game's attacks this was** (the ten programs a reviewer listed as filtering only for themselves, and the
one found beside them):

| program | the attack | before the answer |
|---|---|---|
| `c27c41b9` (not among the ten; zone, reset 500 ms) | Ball Lightning I and II, Eternal Ball Lightning I | **each tick could land twice** |
| `0c3a7176`, `3143d48b`, `64635f37` | the ordinary melee swing; the Vorgoth boss's second form; the pickaxe swing in building flight | the strike passes `ignoreConsecutive` true: covered. Only the second call after a blocked overpower has no flag (health change 0: stamina and push-back could count twice) |
| `0b0b4e2a`, `b8326171`, `e28f0d79` | Chain Heal, Arc Lightning, Chain Lightning | wait 100 ms or more before asking again: once |
| `19b143a8`, `c10bbc0d`, `266018a4` | the Shockwave skill's blast; the bear trap and the Vukah ground spikes; `266018a4` (no resource names it) | run once: once |
| `8f952141` | a projectile (no resource names it) | destroys itself after its hit: once (from the program; the destroy's timing not traced) |

No other vanilla program filters for itself, asks again in the next step and can still be there: `3c683241` passes no
flag but destroys itself right after its hit.

## Death

| What | Value | Where | Tag |
|---|---|---|---|
| Actor dead bit | `Actor + 0xBF8` bit 7 (2 captures in `death`: `or qword [rax+0xbf8],0x80` / `and …,~0x80`) | `0x8981b` | static |
| state test | `0x3b7a0(actor, n)`: bit n of `[+0xBF8]` (or, with flag `+0x1B1` bit 0, `([+0xBF8] | [+0xBD0]) & ~[+0xBD8]`) | static |
| `death` per entity | health < 1 and not in state 12: if not dead, set bit 7 and `Actor+0xEAA = 1` (event pending), skip the send. **EntityDiedEvent is sent only when the actor is in state 12, or once health >= 1 again** (then the dead bit is cleared too). Players: extra respawn bookkeeping at `+0xEA8/+0xEAB/+0xEAC` | decompiled `0x89660` | static |
| live | a Vukah killed 40 m from the base with no player near: dead bit set the next step (`A is dead: 0/119 dead`), its child entities (weakspot head, hookshot pull, VFX link) removed, **no EntityDiedEvent and no loot for 12 s**. The only game EntityDiedEvents seen came when a dead Vukah got health back (`first EntityDiedEvent read: entity 2545`, after `SetHealth(D, max)`) | combat-test | live |
| state test (svn 1287369) | `hasState(actor, bit)`: `m = 1 << bit; v = [actor+0xBF8]; if ([actor+0x1B1] & 1) v = (v \| [actor+0xBD0]) & ~[actor+0xBD8]; return (v & m) == m`. 0xBD0/0xBD8 are an override layer (forced-on / forced-off bits; written from data-driven state ops by hash at server `0x34e00`). Pattern unique on server 26430253 (`0x3b7a0`), client 26430625 (`0x21e4f0`) and both previous builds, offsets identical; `combat/ActorStateTest` (+ a rel32 witness from the death program's `mov dl,7; call`) | server `0x3b7a0`, client `0x21e4f0` | static |
| `death`, exactly | Health > 0: `and [actor+0xBF8], ~0x80` (always), then send a pending EntityDiedEvent (`+0xEAA`). Health <= 0: `hasState(12)` → skip; `hasState(7)` → skip; else `or [actor+0xBF8], 0x80`, `+0xEAA = 1`; players (an optional component with `+0x34` bit 0, or none) continue to the respawn bookkeeping and the death sequence (`+0xEAC` via ActorInput `0x369d0`) and get their EntityDiedEvent in the same step | `0x89660` | static |
| live | the dead mark lags any health write outside `death` by one step: `SetHealth(0)` → game mark False until the next step; `SetHealth(max)` / `Heal(+119)` of a dead Vukah → game mark True in that step, False one step later (`the game clears its mark 1 step(s) later`). In a client: the host player died (`first EntityDiedEvent read: entity 1`), `abt heal` in the next command answered `health 413/413 dead` from that raw mark | hosted-test, client logs | live |

State 12 is set by the actor's death sequence, which, like AI and physics, only runs for actors near a player (spawn
doc: no simulation without a player). Kiln therefore reports a death when the dead bit appears: for candidates it saw
coming (killing blows in applyHitToEntity, set_health to 0, the 16 player slots polled each Pre) in the Pre right
after the death program ran, and for anything else when the game's EntityDiedEvent arrives; each death once (the
report is forgotten once the actor is alive again).

### EntityDiedEvent queue (events-in)
Read by Kiln's own SYSTEM program `kiln_combat_deaths` (registered through kiln.world with events_in EntityDiedEvent;
the iterator slot holds the queue, as for `trigger_knowledge_on_kill`). Layout captured from `0x1bd515`: `u32 count`
at `+0x18`, block base `+0x30`, first block index (u16, 1-based) `+0x40`, blocks of `1 << 0xB` bytes, next index at
`block+2`; records packed from `block+8`, a 16-byte record never crosses the block end (`cmp ecx,0x7f8`). The sender
`0x5fcfc0(sender, hash, size, u16)` writes an 8-byte header and returns the payload; `death` writes the dead entity id
at payload `+8`, which the reader takes at `block + 8 + offset + 8`. live: the id read (`2545`) is the entity that died.

## Loot at death (what the lab could and could not show)
- The game spawns enemy loot from the death sequence (EMF re_content.md 4.1, inferred: `actor_spawn_entity` reads
  RandomLoot*; `LootContainer_Enemy_*` templates carry DestroyOnLoot, Inventory, DefaultInventory). Not seen in the lab:
  without a player the sequence never runs (`t+12s near the corpse: … +0`).
- Kiln reports drops by watching a corpse for 30 s: entities with `DestroyOnLoot` of a `LootContainer_*` template (one
  kiln.world `find` every 12 steps while a corpse is watched, template names from kiln.spawn) that appear within 4 m, or the corpse itself once it has an Inventory
  (transform_to_loot). live with a stand-in: a `LootContainer_Enemy_AncientConstruct_Critter` spawned 1 m from the
  corpse -> `EntityDropsEvent: victim 2542, container 2558 …, killer 2543`; canceled -> `container exists False`.

## Respawn
Death clears the dead bit only when Health >= 1 again; a respawn or revive restores health, so Kiln watches dead
players and reports RESPAWNED when the bit clears. live (lab switch `kiln/data/kiln.combat/watch-all`, which watches
non-players too): `revived D … respawn event 2545 health 119/119`, and the revived Vukah could be killed again
(`a revived entity can die again: killer 2544`). A real player's respawn: client checklist.

## Revive (Players.Revive, PlayerRevivedEvent; since 0.2.0-dev.33.23; server 27410843, exe `8fbc801b…`) [static]
A friend holding Interact on a downed (Dead) player starts the game's revive, an **Impact program** under the reviver:
GUID `bde68244-f183-4001-a4d5-4831b3f66e57` (id `0x385bfa41`), the only program of the build that calls the native
`SendRevivedPlayerEvent` (hash `0xbe0e869d`; found by scanning every program's calls). Its code, after its hold:

| Step | What |
|---|---|
| parent | `getParent` = the reviver; it waits the reviver's revive time (FetchWaitTime, attribute `91216372…`) |
| target | `getLockedTarget(Interaction)` = the downed player; `isInState(Dead, target)` or `dself` (already back: nothing) |
| health | `fetchAttribute` Revive_Healing (`4c8abd88…`, float) from the reviver, HealthMax (`99d04119…`) from the target, `mul(sint32, Mul, hpMax, pct)`, `setAttribute` Health (`61f22138…`) on the target |
| copies | the reviver's FogResistance / shroud time (`50749714…`), BodyHeat (`13197077…`) and Oxygen (`ca75e932…`) set on the target |
| event | `SendRevivedPlayerEvent(target, reviver)`, then `dself` |

**Thread:** Impact programs run in the game's `impact_simulation` ECS program (events_out `RevivedPlayerEvent`;
update `0x19afd0` on 27410843), on the server's simulation step: the tick thread Kiln's managed side runs on. The death
program (`death`, above) clears the Dead bit at its next run because Health > 0, so the player is back a step later
(RESPAWNED). `RevivedPlayerEvent` is 8 bytes, `targetEntityId` +0, `sourceEntityId` +4 (reflection, all 6 client and 5
server type dumps); no game program on the server or client walks its queue (`player_control_not_predicted` lists it
among its events_in and walks only `DeclinedInteraction`), so the event has no game-side outcome of its own: the
outcome is the attribute writes.

**Kiln's revive** (`managed/services/Kiln.Abilities/Revive/programs/revive_player.kimp`, GUID `6b696c6e-7265-7669-8000-000000000001`)
is the same outcome with no hold and no Interaction lock: run with `Abilities.RunProgram` at the target, configs Target,
Reviver, Share (in place of Revive_Healing) and CopyReviver; `isInState(Dead, Target)`, Health < 1, then the same
`fetchAttribute`/`mul`/`setAttribute` (at least 1 health), the copies when the reviver is a standing player (in the
game, not downed: review 12-20; the game copies from the player holding the button, and a creature or a downed player
may have none of the three, or none left), and `SendRevivedPlayerEvent(Target, Reviver)` with any reviver in the world.
The three copies share one variable (`$Copy::value`), so a `fetchAttribute` that found no such attribute would carry the
previous value on: a standing player has all three. It reports Done/Revived in two bool variables Kiln reads from the instance.
The natives it calls (`isInState`, `fetchAttribute`, `mul`, `setAttribute`, `SendRevivedPlayerEvent`) are in the
native tables of servers 26430253, 27054986, 27094742, 27235125, 27410843 and clients 26430625, 27054636, 27063612,
27093864, 27234833, 27410447 with the same argument counts (checked statically; no binaries here for server 26404334
and client 26404966). A native that does not resolve makes kiln.abilities refuse the program at registration: the
result says why, nothing runs.

**Any heal stands a downed player up** (owner 12-20, and what `death` above does): the Dead bit clears at the death
program's next run once Health > 0, whatever wrote it (a heal hit, `setAttribute`, Kiln's `Combat.Heal`/`SetHealth`,
which write the Health component through `add_health_noted` with no dead check). The player gets up where they lay
with that health; nothing else happens (no attribute copies, no RevivedPlayerEvent). The game's revive and Kiln's are
that plus the reviver's copies and the event.

**The respawn** is an action sequence of the player (decoded game data, review 12-20: holster-hk
`out/re-anim/data/sequences.json`): `Player_Respawn`, ActorSequenceResource `04a0b842-e6a6-4b33-8853-ed5e65353196`,
1.75 s, entered from the death idle (`Die_Idle`/`Death_Loop`), with `TeleportToTargetEvent`, `SetStateEvent`,
`ClearStateEvent`, `SpawnEntityEvent` and `RequestUiCover` among its events and no health or attribute event; the
player's input `Respawn` (`PlayerInputType.Respawn`) and the action trigger `ActionSequenceTrigger.Respawn` exist in the
reflection (`PlayerStateId.InputRespawn`, `ActionRespawn`). Other sequences around it: `Player_Death` (2.667 s),
`Player_Spawn_Being_Revived` (1.417 s), `Player_Spawn_Fast`, and the reviver's `Interaction_Revive_OtherPlayer` (15 s,
`SpawnImpact`). So the teleport can come up to 1.75 s (about 42 steps) after the sequence started, later than the
health write that clears Dead. The function that writes the health was not pinned. **The race with a give-up.** What
is certain: every way back ends in the same place (Health >= 1, then `death` clears the Dead bit), and a respawn
teleports the player to their altar or bed (a `Teleport` component, docs/re/gameplay.md section 7). Kiln's program checks
Dead and Health < 1 at the step it runs, inside `impact_simulation`, so a respawn or a heal that set health first makes
it stand down (result "not downed", no event), and two revives in one step write once. When Kiln's revive runs first,
the player is back with the share; whether a respawn input already queued in that step still moves them to the altar is
not known statically (the lab cannot press Respawn with a bot).

**Events.** kiln.combat reads `RevivedPlayerEvent` with its own SYSTEM program `kiln_combat_revives` (events_in, the same
queue layout as `EntityDiedEvent` above; the record's size and offsets from reflection) and reports `KILN_COMBAT_REVIVED`
in Pre. Kiln.Combat tells the ways back apart (`PlayerReviveWatch`): REVIVED is a revive (`PlayerRevivedEvent`, kind
`KilnRevive` when Kiln.Abilities started a `Players.Revive` of that player naming that reviver in the 24 calls before,
else `Revive`), posted at once. Otherwise Kiln decides 12 listener calls after the clear: the player's respawn sequence
(kiln.playerstate's current action is `Player_Respawn`) at the clear or in those calls, or a
teleport of the downed player (kiln.gameplay's `TeleportEvent`, observed at Monitor) from the moment they went down, is
a give-up (`PlayerGaveUpEvent`); neither is a heal (`PlayerRevivedEvent` kind `Heal`). A revive in those calls wins.
The reports reach Pre from different places in the step, so they may come in any order. A downed player who is not back
is kept however long they stay down, and forgotten once they are not in the game (looked at every 24 calls). Not known
statically: whether the respawn's sequence is the actor's current action when the clear is reported (the sequence
name comes from kiln.playerstate's sequence-name read); the action trigger `Respawn` is not used, as what else the game
starts with it is not known (the lab logs it at a heal); a respawn whose sequence is not read and whose teleport comes
after the window would read as a heal (lab: a bot cannot press Respawn).

**Who is reviving whom** (`Players.ReviveTargetOf`, review 12-20) [static]: `getLockedTarget` (native hash `0x1f5adf94`)
reads the caller's `SelectedTargets.targets[type].targetEntityId`: `imul rcx, rax, 0x88; mov eax, [rcx+rdx+0x64]`
(TargetInfo stride 136, `targetEntityId` +100; servers 26404334 (exe `c5c9fe50…`) and 26430253 at `0x187615`, 27410843 at `0x18a685`;
`SelectedTargets` 0x888, docs/re/npc-internals.md). `keen::ecs::TargetType.Interaction` = 2 of 16 entries. The game's
`network_revive_data` program reads the same `SelectedTargets` entry to set both players' revive state
(`NetworkPlayerAttributes.revivieData`: state, duration, time left; no partner entity). Kiln reads it back: the reviver in
state `Reviving` and its interaction target a downed player; the layout from the build's reflection, resolved once.
Whether the game's friend test (`isFriend` = faction only, two players are always friends, docs/re/admin-protect.md)
finds downed players in a range query is the lab's step 3.

## God mode
Hits: dropped in the applyHitToEntity detour (live `blocked 1`, also for a held game hit). Other losses (fall damage
writes Health directly in #390, after `death` #38 in the same step): restored in the next Pre, before the next death
check (live: `god mode restores a non-hit health loss … restored 1`). A Kiln SetHealth below 1 on a god entity leaves
1 (live: `SetHealth(0) leaves 1, restored to 119/119 god, no death event`), because a value of 0 written in Pre would
be seen by `death` in the same step.

## Knockback (KILN_COMBAT_KNOCKBACK → EntityKnockbackEvent)
- The push is part of the hit: HitCandidate `+0xE2` u8 pushBackForce, `+0xE0` u16 hitReaction, `+0x84` float3 hit
  direction, flag `0x400000` UseHitDirectionForPushBack (EMF). The conclusion copies the record into the HitEvent;
  its readers turn it into movement (enemy01 → `ApplyPushBackEvent` → `enemy_pushback_events` #223 → `Impulse`;
  players' control programs read the reaction). So Kiln edits the held record (all hits of the group) between the hold
  and the re-injection, like the damage amount. live (events-test, AsGameHit Kiln hits on a spawned Vukah, values read
  back from the DAMAGED event built in applyHitToEntity from the record as applied):
  `knockback event of a held hit: strength 100, reaction Medium, direction <-1, 0, 0>, after its hurt event (1)`,
  `changed to strength 7, Heavy: applied with 7, Heavy`, `canceled: the damage applies (119->116) without push-back
  (0) or reaction (None)`, `Combat.Damage knockback 50 -> 42: applied 42 Light`.
- Whether the creature/player actually moves accordingly needs simulation (a player near): client checklist.

## Fall damage (KILN_COMBAT_FALL → EntityFallEvent)
| What | Value | Where | Tag |
|---|---|---|---|
| programs | `fall_damage_detection` #389 `0x89e50` (writes DynamicFallDamage from Actor/Velocity/MovementCollider), `fall_damage_calculation` #390 `0x89cb0`, `fall_damage_infliction` #391 `0x8a3c0`; all write DynamicFallDamage, so they run in this order in one step | descriptors | static |
| DynamicFallDamage | 16 B: `+0` wasFalling, **`+1` resetFallAltitudeOnApex**, `+4` fallStartAltitude, `+8` detectedFallDistance, `+0xC` detectedFallDamagePercentage (dev.28 reflection/detection recheck, [players.md](players.md)) | EMF; current reflection and calc/infliction reads | static, refl |
| calculation | `if (FallDamage.start >= lethal) pct = 0; else if (dist >= start) pct = clamp((dist-start)/(lethal-start), 0, 1) + pct` | `0x89cb0` | static |
| infliction | per entity: `if (pct <= 0) skip` (`comiss xmm8,[rax+0xc]; jae` at `0x8a4a4`); `hp = max(0, floorf(hp - max*pct))` written straight into the Health slot (no hit, no attrAdd), `attrRecalc 0x52700`; FallDamage `+8` sequence → ActorInput (hard-landing stagger, `0x369d0`); then `pct = -pct` (`xorps xmm6, sign` + `movss [rax+0xc], xmm6` at `0x8a793`), which makes the next calculation produce 0; player deaths: TrackingSystem stat | `0x8a3c0` | static |
| hook points | mid hooks `combat/FallCheck` `0x8a4a0` (`mov rax,[rbp-0x50]`: rbp disp captured as `combat/fall.frame` 0xB0, pct offset `combat/fall.pct` 0xC) and `combat/FallStore` `0x8a793` (the flip store; `combat/fall.pct2`); entity = `CurrentEntityId(r15)`, the call at `0x8a79b` captured as `combat/FallEntityId` and compared with `world/CurrentEntityId`. 1273043: `0x86a30` / `0x86d23` | sigdb | static |

Kiln holds a fall exactly like a hit: in FallCheck a positive pct is recorded and zeroed (the entity is skipped: no
damage, no stagger, no flip); the Pre after reports it; the decision is applied when the program reaches the entity
in the next step: canceled → pct = -orig (the game's own "applied" mark), kept → pct = orig, changed → pct = (amount -
0.5) / max (so `floor(hp - max*pct) = hp - amount`), and FallStore replaces the flipped value by -orig so the next
calculation still yields 0. infliction #391 runs before `network_health_attribute` #525, so clients see a fall's
health loss one step later than vanilla (41 ms). live (pct written into a spawned Vukah's DynamicFallDamage in Pre,
detected distance 0 so the calculation leaves it; the game's own infliction applies it):
`fall event: fraction 0.25, damage 30 (expected 30), distance 0; health 119 -> 89`, `after the fall pct = -0.25`,
`canceled fall: health 119 -> 119`, `canceled fall left the applied mark (-0.5)`, `fall damage changed to 7: health
119 -> 112`, `applied once (no second infliction): 112/119`, `lethal fall: 119 -> 0` (then `0/119 dead`), `god mode:
the fall event arrives canceled, health 119 -> 119`. That run did not exercise detection from movement.
Dev.28 later reproduced a carried mortal player's lethal 25.50 m fall and a combined reset+cancel guard; see
[players.md](players.md), Carried-player fall detection. The original injected-percentage tests remain separate.

## Regeneration and attribute heals (HEAL events with a cause)
- `health_recharge` #673 `0x57190` (read Actor, read-opt HealthRechargeMod, write Health + HealthRecharge, sys-read
  BalancingRegistry, AttributeRegistry): skips dead actors (`Actor+0xBF8 & 0x80`), reads Health current/max and four
  regen attributes (`0x95DA4F21`, `0x4C1DAA74`, `0xDEE8D7AC`, `0xA4F5866E`: delay/rate inputs), keeps HealthRecharge
  {`+0` u64 time of the last loss, `+8` float accumulator, `+0xC` last health}; when health dropped it restarts the
  delay; `0x537c0` adds rate × time to the accumulator after the delay; whole points: `acc -= floor(acc)`, then
  `add dword [slot], eax` (`0x57801`) and `attrRecalc`. The same shape (pattern `F3 0F 2C C6 4C 03 C3 41 01 04 88`)
  appears in mana_regeneration, oxygen_update, stamina_recharge, fog_resistance_update. Mid hook `combat/RegenAdd`
  (scoped to `combat/RegenProgram`, the prologue with `mov edx, 0x8EB84995`; 1273043 `0x54131`): the points (eax) are
  recorded and set to 0; Pre re-adds the decided amount with attrAdd (clamped to max). health_recharge runs after
  network_health_attribute, so the hold adds no latency for clients.
- `changeAttributeValue` impact native (`0x180ee0`, registered twice with hash `0x044e4187`; `setAttribute`
  `0x18afe0`, `applyAttributeValue` `0x17c7d0`, `revertApplyAttributeValue` `0x18a9a0`): for Health/Stamina/Mana
  (`cmp ebx, 0x8EB84995 / 0x04B6AA8B / 0x6AA2574E`) it pushes a change record `{+8 entity, +0xC attribute, +0x10
  delta}` onto `ImpactSystem+0x160` (`0x98c0d0`, its only caller) with ebx = attribute, edi = entity, r13d = old,
  r14d = new value. Mid hook `combat/AttrChangeRecord` `0x18113a` (1273043 `0x17bb7a`) records Health gains; Pre
  reports them after the fact and corrects the health if a handler changed or canceled the heal. Which game effects
  use it (potions, food, skills) and whether the record gives clients a heal number: client checklist.

## Releases: the spawn loop's bounds (kiln.combat.release, 0.2.0-dev.32.37; server 27235125) [dis]
- **The loop** after `RollCount` (S `0x471d7`): `mov esi, eax` ... `sub rsi, 1; jne` (S `0x472a1`): any 32-bit count
  runs, one `spawn/ActorSpawnEntity` per iteration (each builds a ~90 KiB command on its own stack and returns). The
  event's own min/maxSpawnCount (`+0x12c`, `+0x12d`) are bytes, so the game's data never asks more than 255.
- **Each projectile is a new replicated entity.** The world's entity update queue (S `0x5fd870`, "Entity Update Queue is
  full for create") is a 4096-entry ring (`and eax, 0xfff`); full, it drops its oldest entry. kiln.combat.release keeps a
  handler's count in 0..255 (the event's range) and takes each extra's yaw modulo 360 (a NaN rotation would replicate).
- **Consume.** ActorSpawnEntity removes the used item when its params' consume byte (`+0xe0`) is set (the removal
  `0x1b3fc0` returns at `rules/AmmoConsumed` S `0x4348d`); a failed removal (none left) jumps to the cleanup
  (S `0x4371c`) and the call returns false: no projectile. So an extra with consume never fires past the last arrow.
- **Skipped iterations.** An iteration whose parameter build (S `0x404d0`) returns false skips its spawn call; Kiln's
  spawn link counts calls, so on such a shot the extras' yaw and consume shift by one (the game spawns one fewer anyway).

## Usage costs (kiln.combat.resources, 0.2.0-dev.32.37; server 27235125 / client 27234833) [dis]
- **The reader** S `0x1bdb10` / C `0x41f8e0` (`Result<s32>* read(Result* out, configs* item, holder* event, u32 configId,
  AttrView* view)`): prologue saves rbx/rsi in the homes, stores r9d (the config id) in its home, pushes rbp rdi r12 r14
  r15, `lea rbp, [rsp-0x2f]`, `sub rsp, 0xa0`; so the entry rsp E = rbp + 0x57, the config id at rbp+0x77 (E+0x20), the
  view at rbp+0x7f (E+0x28), the caller's rdi at E-0x10 and r12 at E-0x18. It looks the config up in the event holder's
  `+0x60` (plain) and `+0x68` (scaled) lists first, then the item's list and `+8` (scaled). Plain path: `value = [cfg+0x4c]`;
  `if configId == 0xaf236ece (ManaCost): value = (int)(value x ManaCostMod)` (`0x8D19048A`, 1.0 without the attribute;
  view `+0x18` the ManaCostMod component, `+0x40` the attribute registry). Scaled path (`+0x58` the source attribute: Mana,
  Mana_Max, Stamina, Stamina_Max, Fuel, Fuel_Max; view `+8` Stamina, `+0x10` Mana, `+0x28` Fuel) also times ManaCostMod
  for a Mana source. Every exit (the plain store, the scaled store, the not-found error `byte [rsi] = 0x1f`) sets
  `rax = rsi` and reaches `lea r11, [rsp+0xa0]` (S `0x1be0bb` / C `0x41fe8b`): `combat/CostResult`. A 14-byte patch there
  covers no branch target (the two jumps land on its first byte).
- **The payer** S `0x41b30` / C `0x225f30` (`void pay(CostItem* costItem, event*, View* view)`, called once, from
  `actor_pay_usage_cost` S `0x46180` / C `0x22a580` whose rdi is its program context, `mov rdi, rcx`): `r12 = rcx`,
  `ItemRegistryFind(costItem->itemId (+8))` -> ItemInfo, `rbx = ItemInfo + 0x5fc` (`impactValues`), builds the AttrView at
  `rbp-0x60` from the program's view, saves rdi (`mov [rsp+0x73d0], rdi`) and reads five costs in a row (config ids from
  globals: `0x727d7f78` stamina, `0xaf236ece` mana, `0xc8492400` fuel, `0xe99aaff8` fuel charges, `0x2de5f1f5` special
  ability), then adds `-cost` to each pool (C `0x222290`, after a component-change note; `ignoreCostMask` bits skip one).
  rdi and r12 are not written between its entry and the last read, so at the reader's exit the saved rdi is the
  program context (`world/CurrentEntityId` gives the payer) and the saved r12 the cost item copy.
- **The can-afford check** S `0x1bd5f0` / C `0x41f3c0` (`bool check(u16* reasons, configs*, holder*, AttrView*)`): the
  same five reads, compared with the pools (a short pool sets a bit in `*reasons`). 15 callers on each side (player
  control, the ranged weapon, sequence starts); none passes an entity, so Kiln names the player by the AttrView's Stamina
  or Mana component pointer (`GetComponent(world, keen::ecs::Stamina / Mana, player)`). Two more reads in a third
  function (S `0xb5f20` / C `0x2cc020`).
- **ManaCost and the tooltip.** The item row shows the raw cost; ManaCostMod applies in the reader only.

- **Check, then pay.** The check (S `0x1bd5f0`) keeps the item configs in r14 (`mov r14, rdx`), the payer in rbx; the
  reader itself overwrites rbx and r14 (S `0x1bdc2e`, `0x1bde7a`, ...), so the exit has no item for a check.
  kiln.combat.resources keys each check's answer by the view's Stamina and Mana component pointers (view `+8`, `+0x10`,
  the same AttrView type on both paths), the config and the game's amount, and the payment within 5 s reuses it.

## Regeneration rate (kiln.combat.resources, 0.2.0-dev.32.37; server 27235125 / client 27234833) [dis]
- **The ramp** S `0x545d0` / C `0x238f50` (`void ramp(ctx, int timeoutMs, int rampupMs, int recharge, State* st,
  Balancing*, float mod)`): `if recharge <= 0 return`; pushes rsi rdi r14 after saving rbp, `sub rsp, 0x40`; `now - st->lastLoss`
  in ms against the timeout (returns before); `x = clamp((elapsed - timeout) / rampup)`, `s = x^3 (6x^2 - 15x + 10)`;
  `f = BalancingTable.rechargeModifier` (`0xeb03c0` / `0x947da0`, `+0x240`) for entities 1..1023, else 1;
  `xmm2 = recharge x s x mod x f` then `mulss xmm2, xmm1` (xmm1 = the step's seconds), `addss xmm2, [r15+8]`, store. The
  entity is `world/CurrentEntityId(rdi)` (rdi = the program context, `mov rdi, rcx`).
- **The rate site** `combat/RegenRate` = the `mulss xmm2, xmm1` (S `0x5476e` / C `0x2390ee`): xmm2 is the complete rate
  per second. Not after the add: a 14-byte patch there would cover the exit label (`jle` to S `0x5477e` / C `0x2390fe`).
- **Its callers**, one call each, the return address at `rsp + 0x40 + 0x18` at the site: `health_recharge` S `0x57fa0` /
  C `0x23c890` (`combat/RegenProgram`), `stamina_recharge` S `0x5b930` / C `0x240220`, `mana_regeneration` S `0x594d0` / C
  `0x23ddc0`, `bodyheat_recharge` S `0x55640` / C `0x239f50`; each program's prologue loads its root attribute first
  (`mov edx, Health 0x8EB84995 / Stamina 0x04B6AA8B / Mana 0x6AA2574E / BodyHeat 0xC7AEAF1D`), which scopes the call
  patterns. `oxygen_update` and `fog_resistance_update` do not call the ramp.
- **After it**, each program adds `floor(acc)` to the pool (health: `combat/RegenAdd`, Kiln's regeneration hold), only
  once `acc >= 1.0` (`comiss acc, xmm7 (1.0); jb`, the same in all four programs: stamina S `0x5c097`, health `0x58515`,
  mana `0x59a66`, body heat `0x55a96`), then `acc -= floor(acc)`; `acc` is reset to 0 only on the branch that stamps
  the pool's last loss (stamina S `0x5be95`). So the ramp only fills: a negative rate would leave a negative `acc` that
  adds nothing and holds regeneration back until the pool next drops. kiln.combat.resources keeps a handler's rate at 0
  or above.

## Open questions
- What exactly sets actor state 12 (death sequence end?) and how long after the dead bit it comes for a simulated
  creature (client checklist: compare Kiln's DIED step with the game's EntityDiedEvent step).
- The real loot spawn path (sequence event -> `actor_spawn_entity` -> queued create `0x5fb340`); a direct hook there would
  give the item list before the container exists.
- Which consumables heal through hits, changeAttributeValue or buffs (client checklist); the ImpactSystem `+0x160`
  attribute-change list's consumer.
- Whether `CombatFlags.immune` is honoured in `applyDamage` (impact native, before queuing): not needed by Kiln.
- Overflow pool (`+0x138`): hits pushed there when the primary list is full are only processed next step; Kiln never
  uses it.

## Health-driven death decision (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`; dossier chapter 07, events VERIFY claim 1 confirmed. [static] [lab]
Death program S `0x89660` / C `0x277960`, `void(ProgramContext*)`, has a pre-Actor-write MID at
S `0x8971a` / C `0x277a1a`: EAX=signed current HP, RBX=Health*, RSI=context, Actor* at stack `+0x48`.
Skip only the current entity via next-iterator site S `0x89b30` / C `0x277e30`, **not** a return from the program.
A 5-byte patch covers the initial mov; a longer patch must relocate the following short conditional branch.

This is after health loss but before raw Dead `+0xbf8 bit7` / pending-death `+0xeaa` writes. EntityDiedEvent is later/
conditional and too late for this decision. It is **not damage cancellation**: hit effects/HP debit may already exist.
[lab] Synthetic player held at HP=0 for three passes without transition, cancel restored HP=1, allowed control died.
The probe wrote Health inside a read-only death access; this is **not** an approved production write contract—restore
through a normal tracked safe-phase API. Coverage of forced Dead, creatures and all fall paths was not established.
Death slices are worker-eligible with live-player scheduling even though this small fixture stayed on the world thread.

### Pending death and direct hazard loss (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`; dossier chapter 19d, pets VERIFY. [static] Death event join S `0x89a69` only
emits when Actor.sendDeathEvent `+0xeaa` is set: reached on death-sequence start, Spawning or Health>0. Healing after
mark can clear Dead **and still emit the pending death**; with allowDeathSequence=0 and HP<=0 it may stay pending.
OxygenUpdate S `0x59210` / C `0x23c340` debits Health storage directly and refreshes attributes, no ApplyHit.
Thus hurt listeners alone are not universal survival/downed interception. Pet safety/retirement probe limits are
in [creatures.md](creatures.md) §15; carried-player fall detection/reset is in [players.md](players.md).

## Damage computation (kiln#174; servers 27054986 / 26430253, clients 26430625 / 27054636 / 27063612)

Static (capstone + Ghidra decompiles of the functions named; both servers byte-identical in this code apart from call
targets, frame offsets equal). Kiln's use: `kiln.combat.damage` (`native/services/combat/damage.cpp`), sigdb
`server.d/combat-damage.json`, qualified by `native/services/combat/tests/damage_sigdb_test.py`.

| What | 27054986 | 26430253 |
|---|---|---|
| applyDamage native (hash 0xb04d0e7a, argc 25; registered at) | `0x17ff50` (`0x23a461`) | `0x17cf80` (`0x236b71`) |
| Sum(vec) = round_half_away(abs(v[7]) - (v[0..6] + v[8..12])) | `0x189f00` | `0x186ed0` |
| Step(u16* changed, A, B, F in xmm3): A[k] += (F - 1) x B[k], k = 0..6, 8 | `0x1828f0` | `0x17f8f0` |
| category bit 3 ToolDamageMod / 0 Melee / 1 Ranged / 2 Magic | `0x183c60` / `0x182de0` / `0x183390` / `0x182a60` | `0x180c60` / `0x17fde0` / `0x180390` / `0x17fa60` |
| crit chance helper (CritChance + category and soaked adders) | `0x189750` | `0x186720` |
| susceptibility (A[k] x= DamageSusceptibility_{Physical,Magical} x _{type}) | `0x183710` | `0x180710` |
| armour (A[k] - A[k] x Armor_*_Mod - ArmorPoints_{type}, floor 0; k = 0..5 only) | `0x17f190` | `0x17c1c0` |
| mid sites: raw sum / hit sum / before target / final sum | `0x1813ee` / `0x1819a7` / `0x181bac` / `0x181c38` | `0x17e3f4` / `0x17e9ad` / `0x17ebac` / `0x17ec38` |

Frame (`lea rbp,[entry rsp - 0x708]`): the 13-float vectors V at `[rbp+0x90]` and A at `[rbp-0x10]`, the raw sum
`[rbp-0x60]`, the hit sum `[rbp-0x38]`, AttackMod's float* `[rbp+0x38]` (used when the byte `[rbp-0x5c]` is 0), the
healing byte `[rbp+0x728]`, the NativeCtx* `[rbp+0x720]` (impact id +0x40, program id +0x54), the crit byte
`[rsp+0x41]`, the immune byte `[rsp+0x48]`. Registers: r12d root source, r15d target, sil attack category mask, xmm11 crit
chance, xmm13 crit factor, xmm14 weapon-category scale, xmm15 stat scale.

The order (attribute names from `keen::AttributeContainerResource` 8f1fd455-…):
1. V = abs(Damage config); `raw = Sum(V)`.
2. Step(V, V, StatScale) (`1 + attribute(damageScaleAttribute) x BalancingTable+0xd0`, `0x947310`), Step(V, V, WeaponScale)
   (the attacker's float attribute the weapon category names, `0x17c8d0`), Step(V, V, AttackMod) (healing: heal x AttackMod).
   V is now **B**, the reference ("base") vector.
3. A = B; additive steps A += (f - 1) x B: DamageMod (root source a player, ids 1..1023), the category functions
   (`<Cat>DamageMod - 1 + <Cat>DamageMod_<type> - 1` per type), SkillShot (DamageModSkillShot, the target's
   DamageSusceptibility_SkillShot), DamageModAgainst_{Melee|Ranged|Mage by the target's kind, Flying, Faction_*}.
   `hit = Sum(A)`.
4. The roll (MWC 0x9069 / 0x4650 -> u32 x 2^-32; crit when xmm11 >= u). Damage: Step(&mask, A, B, CritFactor), then per
   changed type the target's susceptibility must not be 0 for the crit byte; healing: heal += (F - 1) x heal.
   **A crit adds (F - 1) x B: the percent bonuses of step 3 are not critted.**
5. Backstab / sneak / merciless (DamageModBackstab | DamageModSneak | DamageModMerciless): Step(A, B, f).
6. Susceptibility, B = A (the pre-armour copy), armour; `final = Sum(A)`, 0 when the target is immune.
   **Armour touches cut, pierce, blunt, fire, ice and fog only** (review of 0.2.0-dev.33.23's max-health share, static, server
   27410843: the armour function `0x17f1d0`, its one caller applyDamage at `0x181c6a`, then Sum `0x189f40`). Its only stores
   to the vector are `[r15+0x0..0x14]`, A[0..5]; it reads Armor_Physical_Mod (0x7beacafd), Armor_Magical_Mod (0xf5fd8b82) and
   ArmorPoints_{Cut, Pierce, Blunt, Fire, Ice, Fog, Lightning, Physical, Magical}, and no game attribute is named
   ArmorPoints_Poison. Lightning (A[6]) and poison (A[8]) leave it as susceptibility made them; susceptibility (`0x183750` on
   27410843) is a product per type (mulss/maxss), so a poison hit's health lost is linear in its setup: lost = factor x
   setup (rounded), no flat part.
7. After: ineffective (final 0, raw not), visceral kill rule (hit x 9 >= the target's health), block (health 0, stamina
   from Sum(B)), aggro from final; the HitCandidate (rootSource r12d, target r15d, flags with 8 from the crit byte,
   healthChange final, category sil) pushed through AllocPendingHit.

Zone spells: Blizzard (`Ammo_T*_Spell_Ice_Blizzard_*` -> placedEntity `Zone_Spell_Blizzard_2`, program 62b4d50e-… id
0x396274c4) loops clearConsecutiveHits / filterFriends / filterConsecutiveHits / forEachCollisionInStream -> applyDamage
(ignoreConsecutiveHits true: record +0x14D) -> applyBuff. Its ticks are ordinary applyDamage calls: `Abilities.OnDamage`
and `Combat.OnDamageCalculated` see them.

**Review correction (dev.32.9).** Rounded amount, target and impact are not a call identity. Two allocation-return mid
sites bind the four-stage snapshot to the actual allocated primary pending slot: `combat/DamageQueued` /
`combat/DamageQueuedFallback` at `0x1826d6` / `0x182796` (new server), `0x17f6d6` / `0x17f796` (old),
`0x3de516` / `0x3de5d6` (old client), `0x3e3476` / `0x3e3536` (both new clients). RAX is AllocPendingHit's returned
slot (NULL is ignored), RBP is still this applyDamage frame. The two sites cover the ordinary and alternate-target
pushes. The latter overwrites the pending target (`0x18282c` new server), so the handler's Target comes from the pending
record, not the earlier R15 computation target. The slot index is captured against the current primary pending array
(existing combat/hits.pool and record size), not its address, so later pool growth cannot invalidate the association.
The conclusion selects that exact slot, even when two calls round to the same damage or block / visceral overrides the
amount. Changing a group's amount equalises its members; move the original winning record first so the new tie retains
its target, flags and reaction. The scale registers are guarded at their Step calls (`@combat/DamageHit.scales`), not
only inferred from the prologue. The signature test checks incoming branches across the complete displaced instructions
for a 14-byte fallback jump at both new handoffs (not only the usual near jump). In particular the shared send-event
store is **not** a safe 14-byte hook site: no-hit branches enter the following instruction eight bytes later.

The player-attacker flag also reads the game's own entity-range operand (`combat/dmg.player_limit`, 1022 on these
five exes; `@combat/DamageHit.player`): `(rootSource - 1) <= limit`. No 1023 ceiling is compiled into this reader.

**Spell preview follow-up (kiln#209; static, server 27094742 / all 7 pinned server & client builds):**
- **Whole-number damage kinds (`wood`, `stone`, `metal`, `explosion`)**: `DamageWriter` (`0x1956dd..0x19570c` on 27094742;
  `preview/DamageWriterWhole`) sums weapon + ammo signed `int32`s for kinds 9..12 (never reading ammo perks or weapon perks'
  whole-number kinds) and calls `0x9478d0` (`preview/DamageScaleTail` at `0x947980`), which scales floats 0..8 by
  `(float)(uint32)totalPower` and copies 9..12 verbatim without scaling. `applyDamage` converts `DamageSetup[9..12]` via
  `|(float)(int32)|`, skips them in `Step` (`0x1828f0`), `Magic` (`0x182a60`) and `Armour` (`0x17f190`), multiplies them by
  `DamageSusceptibility_{Wood,Stone,Metal,Explosion}` in `0x183710`, and includes them in `Sum` (`0x189f00`). Across all
  1,523 `Actor`/`Health` templates in the 27094742 KFC, 100% of all 435 `Enemy_`/`Boss_`/`NPC_` and Player templates have
  `Wood = Stone = Metal = 0.0` (terrain/prop mining damage only) and `Explosion >= 1.0` (424 of 435 enemies = `1.0`, 11 =
  `1.5..6.0`, 0 = `0.0`).
- **Equipment impact slots (`equipment_impacts`, `0x145590` on 27094742)**: `ImpactEquippedItems` has 11 slots (`0=MainHand`,
  `1=Shield`, `2..6=Armour`, `7..8=Rings`, `9=Arrow`, `10=Spell`). When a weapon is sheathed or disabled, slot 0 and slot 10
  are cleared cleanly while `SlotSelection` still reports the selected item; slot 9 (`Arrow`) is populated only for
  `ammunitionType == 1` (bow) and slot 10 (`Spell`) only for `ammunitionType == 2` (staff).
- **Consecutive-hit filtering & zero-damage stun triggers**: per-hit apply (`0x194190` on 27094742) inserts
  `(impactId, target, worldTime)` into the impact's hit set (`0x9aafd0` at `0x1943e8`) unconditionally (no branch on
  `ignoreConsecutiveHits`), and `filterConsecutiveHits` (`0x185b60 -> 0x9a69e0` `combat/AlreadyHit`) strips already-hit
  targets from the collision stream before `applyDamage`, so `clearConsecutiveHits(T)` + `filterConsecutiveHits` enforces the
  same `floor(lifeNs / T) + 1` hit ceiling as `ignoreConsecutiveHits` (e.g. `Projectile_Player_Staff_LightningBall_3`
  `c27c41b9`: 8 s / 0.5 s -> at most 17 hits). Its spawned stamina-break child `Base_Player_ApplyStaminaDamage_IntScaling`
  (`1704a6f1`) calls `createDamageSetup` with 13 constant zeros immediately before `applyDamage` (0-damage stun trigger).
  `applyDamage` `args[8]` (`noiseRange`) is read only after damage math to emit AI noise (`applydamage-new.c:1658`).
- **Ranged cast re-entry (`ranged_weapon::StateMachine::update`, `0x214880` / `preview/CastReentry` `0x214924` on 27094742)**:
  `isChanneling` (`0x214200`) reads item bool config `0xd2a76272` (true on all 28 channelled spells, absent/false on all
  non-channelled spells). When `Fire (3)` completes (`isStateDone` `0x214650`: `elapsed >= fireDuration`), only
  `isChanneling != 0` enters `FireEaseOut (4)`; non-channelled spells skip `FireEaseOut` and re-enter `AimAndCharge (2)`
  directly, proving `ChargeTime + FireTime` as a strict lower bound for `CastInterval` (exact time depends on simulation
  step rounding and input timing).


## Block and parry (server 27410843, exe `8fbc801b…`) [static]

**Block is decided inside `applyDamage`** (`0x17ff90`), by the hit being computed. Its inputs (index: name): 0 `wasBlocked`
(out), 1 `attacker`, 2 `target`, 15 `attackCategory`, 19 `canBeBlocked`, 20 `canCrit`, 7 `staminaMod`.

- **Eligible** (`0x180c58..0x180c76`): the target's guard condition (`CombatFlags.canBlock`; no `CombatFlags` counts as yes)
  and `canBeBlocked` unconnected **or** true. So a call that leaves the input alone **can be blocked**.
- **Taken** (`0x181d58..0x181db9`): the angle computation succeeded, the target's actor has `actor::StateFlag.Blocking` (bit 2;
  `0x3c620`), and the angle is within 80 degrees of straight ahead either way (`0x3c070`). For a player target (id 1..1023)
  the angle is between the player's aim and the direction to the **attacker's** transform (`0x18a230`); for others between the
  two transforms (`0x18a4c0`). Only x and z count (`0x3aa30`). An attacker without a transform blocks nothing. The path is the
  same for guarding creatures.
- **A taken hit**: health change 0; stamina from the un-armoured damage sum times `staminaMod` (1.0 unconnected, `0x180923`)
  and the blocker's block modifiers of the hit's category; `HitEventFlags.WasBlocked`; `wasBlocked` written when connected
  (`0x182504`). The apply (`0x1941d0`) takes the stamina, and sets `BlockBroken` in the HitEvent when none is left (`0x194c36`); the
  health stays. With health change 0, kiln.combat reports neither a hurt nor a damaged event.
- **What the other inputs cost.** `attackCategory` unconnected is `Other` (`0x180ae7`), and an empty mask makes the call do
  nothing. `canCrit` unconnected allows the crit roll of a damaging hit (`0x1815a4..0x1815bb`, roll `0x1819e7`) with the
  attacker entity's critical chance. The attacker's `DamageMod` (where the root source is a player), its modifiers against kinds
  of targets and the hit-from-behind factors apply as well; those of an attack category do not to `Other`.
- **What `attacker` feeds**: the attacker stats (damage modifiers, critical chance), the guard angle, and the source
  transform at record `+0x108` (`0x1824bb`, the push-back's direction). The record's `rootSource` (`+0x90`) and `source`
  (`+0xA4`) come from the impact, not from this argument. So an entity without stats at a chosen place can strike for
  somebody: Kiln's blockable typed hit (`DamageOptions.Blockable`) does that.
- **A creature's melee attack** in the data passes `attackCategory` `[Melee]` with `canBeBlocked` true (config values).
- **Parry is not decided on a hit.** The player's own action program sends `keen::ecs::ParryEvent {attackerEntityId,
  blockerEntityId, staminaDrain}` for targets the player's client chose (server program around `0xb6d60`); the attacker's
  locomotion reads it and its attack stops. `applyDamage` sets no `WasParried` bit, and no hit carries an "is parryable"
  input. Which creatures the client offers as parry targets was not read.
- **Read back (kiln.combat, since Kiln 1.0).** Kiln reads both event queues after the step that filled them, by reflected offsets.
  - A block is a `HitEvent` with `WasBlocked` and health change 0. Its `staminaChange` is negative: what the blocker paid.
    `WasBlockBroken` is in the same event, so a broken guard is no event of its own. A hit that several levels of one body take
    (a part and its root) is folded by impact and root target.
  - A `ParryEvent` has two entities and `staminaDrain`, no position and no impact. Who pays the drain was not read.

## Maximum health (kiln.combat, since 0.2.0-dev.32.11; server 27054986, exe `d6037fd6…`)

Static reads of the copy in sfi/out/binaries and the 27054986 lab base's data (tools/kfc); the lane's notes:
`/mnt/Dongus/kiln-wave/dev32/out/creature-maxhealth/RESEARCH.md`. **[data] [dis] [refl]**

- **Slots.** `keen::ecs::Health` holds 8 s32 slots: Health `0x8EB84995`, Health_Min `0x80ABBEB8`, Health_Max_Base
  `0x59185EF5` (2), Health_Max_Adder `0x8BC688F7` (3), Health_RechargeTimeout / _RechargeRampup / _Recharge, Health_Max
  `0xDC8358BE` (7). Health_Max's formula is `[LoadRef 0, Load 1, Load 7, Load 2, Load 3, Add, ScaleToNewMax]` (AttributeOps
  LoadRef 3, Add 6, ScaleToNewMax 13): max = base + adder, and the current value (by reference) keeps its share of
  [min, max] when the max changes.
- **The game's modifier.** Food, rings and armour carry the impact config Health_Max_Adder (`0x9d74c0c0`, items.md section
  23); their programs add it to the Health_Max_Adder attribute with applyAttributeValue and take it back with
  revertApplyAttributeValue. ApplyBuffById of a food buff on a creature applies no amount (the buff's own configs are 0:
  the eaten item supplies them), so Kiln writes its own share into the same slot with attrAdd.
- **enemy_scaling** (`0x131a20` on 27054986; `0x131a10` on server 27235125 / `0x3743e0` on client 27234833, same offsets
  across all 9 pinned builds): skips when `DynamicEnemyScaling.nextUpdateTime` (+0) > worldTime, or when both
  `lastTargets` (+8, u32) and `lastLevel` (+0xC, u32) match the current values. When either changes, it saves
  `prevLastLevel = lastLevel`, updates `lastTargets` and `lastLevel`, updates `DamageMod_Multiplier` only when
  `|new - lastDamageMultiplier (+0x10)| > eps`, writes Health_Max_Base (`0x13249f`/`0x1325c2` on 27235125) and
  recalculates (the Adder stays), then updates Health (and Stamina) via two branches: if `prevLastLevel != 0 &&
  oldHealthMax != 0`, proportional `trunc(new base * old current / old max)` (`0x132423`); if `prevLastLevel == 0 ||
  oldHealthMax == 0`, initial fill to `new base` (`0x13264a`, full heal). A creature with an Adder therefore lands at its
  share of the base, not of the max; kiln.combat corrects that for the creatures it raised (the Pre after; the base
  changed and the creature has DynamicEnemyScaling). `prevLastLevel` is only tested against 0 (`0x1323e5`, and again at
  `0x132656` for Stamina); the level the health formula reads is the current Level, never lastLevel, and enemy_scaling is
  the only program that reads or writes DynamicEnemyScaling (program descriptors, all 9 builds). The proportional branch
  is float (`newBase / oldMax * oldCurrent`, `cvttss2si`): exact when the base and max are unchanged, and a dead creature
  (0) stays at 0. Because `prevLastLevel == 0` heals to full, kiln.creatures leaves `lastLevel == 0` alone on never-scaled
  entities (`lastTargets == 0` already forces scaling because `targets >= 1`) and invalidates already-scaled entities with
  a non-zero sentinel (`~0u`, or `~1u` if level is `~0u`) resolved via runtime reflection on
  `keen::ecs::DynamicEnemyScaling`, only when an EnemyScaling edit changes the bytes the entity reads; an edit that brings
  them back before enemy_scaling ran restores the lastLevel it replaced. A forced re-run at the same base would set a
  creature with an Adder to its share of the base, which kiln.combat's correction (base changed) does not catch, so Level
  writes clear only nextUpdateTime.
- **Clients.** `network_health_attribute` (around `0x8d040`) copies Health and Health_Max into `NetworkHealth {u32 health,
  u32 healthMax}` with markWritten when they change (`0x8d12a`, `0x8d164`).

## Resource nodes and harvest hits (Harvesting.Hit, since 0.2.0-dev.32.17; server 27094742)

Static reads of the 27094742 server copy in sfi/out/binaries (capstone through `tools/sigport/peimg.py`, the program list
through `tools/typegen/catalog`) and the 27094742 lab base's data (`tools/kfc`, the lab copy, never the live install);
the lane's scratch: `/mnt/Dongus/kiln-wave/dev32/out/harvest-api` (kfc/aloe_c.json, kfc/itemreg.json, kfc/all-templates.jsonl, evidence/*.asm).
Asked by Archer ("Make our NPCs work!", REQUESTS.md ~381). Tags as above; **data** = the game's template or resource
data, **refl** = the game's type reflection.

- **Why `Combat.Damage` drops a harvest hit.** Not the damage type, the attacker, the side or `AsGameHit`: the managed
  `Combat.Hit` (managed/services/Kiln.Combat/Combat.cs, the `TryGetHealth` check before any native call) returns
  `HitState.Dropped` when the target has no `Health`. A resource node has none before its first hit: its template has
  `Destructible {maxHealth 150}` (Aloe `..._c_harvest`) and no `Health`; the game's hit application adds `Health` to the
  entity when the first hit lands (the kind-3 component add of applyHitToEntity). So `Combat.GetHealth` is null on an
  untouched node and every `Combat.Damage` there is Dropped before the game sees it. Kiln's own hit is also a raw
  HitCandidate ("true damage", above): it skips the ApplyDamage native, where the game turns a weapon's damage types
  into the node's damage. **static** **data**
- **The player's harvest path.** The game's impact native `applyDamage` (hash `0xb04d0e7a`, 25 arguments, `0x17ff50`)
  computes the hit and queues it (AllocPendingHit); the hit conclusion posts a `HitEvent`; the ECS program
  `mining_node_events` (update `0x1ac8b0`) takes `HitEvent` as its events-in, reads `MiningNode`,
  `ResourceNodePickupDrops`, `Health` and the attacker's `PlayerSkillsUi`, writes the attacker's `Inventory` and the
  node's `DynamicMiningNode {isInitialized, canBeDestroyed, remainingDropCount}`, and posts `PickupEvent` /
  `InventoryFull`. Drops per hit = numberOfDrops × (1 − health / max) − the drops already given, so one hit that empties
  the node gives all that is left. Root = a player is what credits the player (backpack, skills). **static** **refl**
- **Route.** Kiln ships its own Impact program (`managed/services/Kiln.Abilities/Harvest/programs/harvest_hit.kimp`)
  that calls `applyDamage` from `getRoot` at the node, run with `Abilities.RunProgram` (Root = the player): the same
  hit as Kiln Auto Loot's smash program, proven in game by Auto Loot and by Archer's Aloe test, so it needs no new
  sigdb symbol, hook or native code. A direct call of the `applyDamage` native from Kiln was rejected: it needs an
  impact VM context Kiln would have to forge. Dropping the managed health check for Kiln's raw hit was not chosen: it
  is unproven on nodes and skips the damage types and categories the node's damage comes from. **static**
- **Which entities qualify.** A resource node is an entity whose template has `keen::ecs::MiningNode`
  (`resourceType` +0: `keen::ecs::GatherResourceType` Wood 0 / Stone 1): 534 of 12454 templates on 27094742 (trees,
  bushes, `Scatter_Loot_*_harvest` plants, rocks, clay, ore veins). 36 Fogger enemy templates carry `MiningNode` too;
  they have `Actor`, and Kiln never hits an `Actor`. A planted crop's root (`T4_Plant_Growth_Aloe`) carries the runtime
  `keen::ecs::DynamicUpgrade {entityId +0, shouldPlayAnimation +4, spawnedLevel +8}` (size 12); `entityId` is the
  current growth stage the upgrade program (update `0x958c0`; growth `0xf9dc0`) spawned. Aloe's stages: `Seedling_0`
  (an interaction offer and a DefaultInventory, gathered with E, not a node), `b_harvest_small`, `c_harvest` and
  `d_driedUp` (nodes, Wood). **data** **refl** **static**
- **The weapon category.** `applyDamage` FNV-1a-hashes the 16-byte WeaponCategoryReference (`0x41550`) and looks up the
  category's damage scale (`0x9586b0`); `Skill` and an unconnected category get the same scale. Kiln passes the
  game's `Skill` category (`keen::ItemRegistryResource.weaponCategories[i]` whose `weaponCategory.categoryType` is
  `keen::WeaponCategoryType` `Skill`; `3832918e-…` on this build, no damageMod), found by name at run time, so the
  HitEvent carries the Skill id and Kiln's gem triggers (their `$skip` mask is `[Skill, Gem]`) do not fire. The attack
  category is left unconnected: `0x10` = Other (`0x180abd`). **static** **data**
- **Review checks (32.17).** Native-table fakes exercise the production adapter, not only `IHarvestWorld`: distinct
  entity/template component stores (Actors excluded from both), moved reflected offsets and renumbered resource enum
  values, registry category lookup and disappearance, registration of the exact embedded program, spawn components
  (root, parent and permission-check id = player), and the target/category config overrides reaching `RunProgram`.
  Program tests pin all 25 `applyDamage` arguments, its five 100000 damage channels, and its only three natives:
  getRoot, getTransform and applyDamage. There is no collision query, radius or neighbouring-target loop; explosion
  is one damage channel, not an area-spawning native. This proves the wiring/content, not the game's outcome.
- **Not seen live (32.17).** Kiln's own copy of the hit did not run in a lab; `DynamicUpgrade.entityId` naming the stage
  is read from the reflection and the upgrade program, not observed in a running world. The 100000 values are chosen
  hit strengths, not proof that every node under every game damage modifier is emptied. Player skills/drop amounts,
  base protection/ownership equivalence, and despawn/id-reuse between queueing and execution are unverified. Resolution
  keeps no per-id cache, but a stale DynamicUpgrade id reused for another eligible node has no generation in that
  field to establish its original identity.

### A creature's or nobody's blow, and without drops (Harvesting.HitWith, since 0.2.0-dev.33.31; server 27410843)

Static reads of the server program (capstone) and the build's templates and type reflection; scratch:
`/mnt/Dongus/kiln-wave/dev33/out/fell-trees-3331` (`re/*.asm`, `game/nodes.json`). Asked for felling by a mod's creature
and by nobody, and without wood. Tags as above. Nothing here has run in a game.

- **Where the game decides about drops.** `mining_node_events` (update `0x1ac8f0`), per `HitEvent` with
  `healthChange < 0` on a node with `Health`, `CurrentTransform` and `DynamicMiningNode.canBeDestroyed == 0`, without
  `DefaultInventory`. It gives drops only when `ResourceNodePickupDrops.drops` is not empty (`0x1acce8`) and the new
  "drops left" (`numberOfDrops` minus the share of health still there, 0 on death) is **below**
  `DynamicMiningNode.remainingDropCount`: `0x1acd4a cmp bl, byte [r15+2]; jae` (skip). So `remainingDropCount = 0` pays
  nothing to anyone. `dropInWorld` then puts them on the ground, else into `sourceId`'s `Inventory` (nothing without
  one); the extra drop of a skill reads `sourceId`'s `PlayerSkillsUi` (none: no bonus). **static**
- **`DynamicMiningNode`** is reflected: `isInitialized` 0, `canBeDestroyed` 1, `remainingDropCount` 2 (u8).
  `mining_node_init` (`0x1ad840`) sets the count from `MiningNode.numberOfDrops` once, at spawn. **refl** **static**
- **A killing blow counts only from a player's id.** Before depleting a node the program calls `0x1a4be0(rootSourceId)`,
  which fails unless `rootSourceId - 1 <= 0x3fe` (`0x1a4c0d`), and the whole event is then skipped (`0x1acc93`): no
  dissolve, no drops. A tree struck with a creature (or 0) as root keeps standing at 0 health (`destructible`,
  `0xf5870`, leaves entities with `DynamicDissolve` to the node program; a rock without it would break with no drops).
  **static**
- **The permission check is applyDamage's, not the conclusion's.** For a root in the player range the native
  (`0x17ff90`, around `0x181066`) reads the player table and drops the hit without `CanEditWorld` (or `CanEditBase` in a
  build area); a root with no player has no rights, so `applyDamage` cannot strike for a free id. A raw HitCandidate
  (kiln.combat) does not pass the native. The conclusion (`0x1941d0`) adds `Health` from `Destructible.maxHealth` to a
  target without it, sets `WasKillingBlow` and posts the `HitEvent`. **static**
- **So HitWith.** For a creature or nobody Kiln queues a raw true-damage hit (1,000,000, `AsGameHit`) with
  `rootSourceId` = 65 (`Combat.NoPlayer`) and `sourceId` = the creature (nobody: 65 too). No entity has that id, so
  nothing is counted for anyone. For `HarvestDrops.None` Kiln writes `remainingDropCount = 0` first and, 25 steps
  later, gives a node that still stands its count back.
- **Why 65.** A player's entity is `(handle & 0x3f) + 1` (`0x160ee0`), so 1..64 at most, and allocated ids start at
  1024: nothing ever has 65..1023, however many slots a server has and whoever joins in that step. Entity and component
  lookups answer null for it. Five server functions test 1..1023 and then index the 16-row player table (0xA0 a row)
  without a bound (`0x1662c0`, `0x166290`, `0x1689a0`, `0x1be630`, `0x13f5b0`); of the programs that read `HitEvent`
  five reach one of them by direct calls, none with a node hit's root (`combat_experience_source` needs
  `ExperienceSource` on the target, which no node has; `locomotion_execution`, `player_control_action_sequence` and
  `server_player_fishing` work on the player's own entity; `enemy_combat_targets` takes source and target, and only its
  own entries). 65 is the lowest such id, so a lookup missed here would read about 10 KB past the table's start, not
  the 160 KB of 1023. The client's readers compare the root with the local player or look it up null-safe. Indirect
  calls were not traced. **static**
- **What mods see.** Kiln's combat events (Hurt, Damaged, Died, Drops) would name 65 as attacker and, by its range, as
  the owning player: `Combat.OnEvents` puts the source in its place first (None for nobody).
- **The amount.** A target without `Health` gets `Destructible.maxHealth + healthChange` clamped to 0 (`0x1941d0`,
  `0x194788`), so the first blow fells; 1,000,000 does not overflow. 27 nodes have `Health` in their template and take the
  ordinary branch. **static** **data**
- **Order.** The fall (`0x1a7290`) comes before the drop comparison (`0x1acd4a`), so a node with no drops left still
  falls. A blow lands within about 4 steps (raw) or 8 (the impact program); 25 steps are about 1 s on a dedicated server
  (24.5 steps/s) and 0.4 s at 60. **static**
- **Not saved.** `DynamicMiningNode` (hash `0x6f6411f4`) is in neither the save code nor its component table
  (`0x1336c40`..`0x1336ff0`); a node that loads is counted anew (`mining_node_init`, `isInitialized` 0). A save or an
  unload between the blow and the giving back leaves no tree without wood. **static**
- **How many a step.** The hit conclusion's map of root targets holds 256; past it the game drops the hit and logs "Too
  many Hit Candidates. Dropping Hits". Four impacts per root target a step; Kiln defers more. **static**
- **Nodes with an inventory of their own.** `mining_node_events` passes by a node with `DefaultInventory` (`0x1acb18`):
  9 templates without `Actor` (hazelnut and coffee trees with fruit, gathered with E; two bare coffee stages; four base
  and test templates). **static** **data** But a node has it only while it has just appeared: `default_inventory`
  (`0x1a7b20`) fills the node's inventory and sets `applied` (`+0x11`), and on its next pass takes the component off a
  node that has `applied` and not `keepOnRandomLoot` (`0x1a7ba4`; the removal's record at `0x1a7bef`). It tries again
  each step while the drop table isn't loaded (`0x19ec40`), so it can last longer than a step. **static** 40 of 40 spawned hazelnut and coffee trees with fruit had it when the spawn
  answered and none a step later (`mods/tests/template-read-test`), and from then on a hit pays like any node's (6 items
  each from a ripe hazelnut and a ripe coffee tree). So `Harvesting` answers `NotHarvestable` for them that
  long and `Ok` after it. An earlier version of this note, read from the code alone, said a hit never pays. **lab**
- **Where the drops go.** 474 of the 489 other nodes without `Actor` have `dropInWorld`; the 15 without it are the 14
  skill-point plants and a base template. So a creature's or nobody's blow pays onto the ground wherever it is allowed.
  **data**
- **Sound.** A raw hit has no materials, so the strike plays no hit sound or sparks. 451 of the 498 nodes without `Actor`
  have `onResourceDepletion`, which plays when they break; 47 (32 stone, 15 wood) have none. **static** **data**
- **Not the node's drops.** `RandomLootOnDestroy` (2 templates, `Prop_Ancients_Container_Mining_02_B`/`03_B`) pays on
  destruction whatever the node's count says; `MiningNodeKnowledge` (14 skill-point plants) teaches the root's player.
  HitWith refuses the first without drops and the second without a player. **data**
- **The way a tree falls.** The server writes no direction: `DynamicDissolve` carries a time and a flag, and the client's
  dissolve (client 27410447 `0x30bfc0`) turns the model by the template's `Dissolve` (`rotationAngle`,
  `rotationOriginOffset`, `duration`) from its own transform. `HitEvent`'s direction is not read. No `Way` parameter.
  **static** **data**

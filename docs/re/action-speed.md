# Action speed: the sequence clock, the animation graph delta, bow timing and the melee sampler

Client Steam build 26430625 (`enshrouded.exe`, sha256 5d9ef2f1...), dedicated server 26430253 (`enshrouded_server.exe`,
f0d824be...), svn 1287369. RVAs are given as C (client) / S (server). Static evidence only: the exe bytes read with
`tools/sigport` (peimg, sigdb_check's resolver), capstone 5, the `.pdata` unwind table, the program descriptors
(`tools/typegen/catalog.py`'s readers, which give each program's update) and the reflected layouts in `sigdb/types/`.
Nothing was run. Kiln's definitions: `sigdb/symbols/{server,client}.d/combat-speed.json`. Checks:
`tools/sigport/tests/test_combat_speed.py`. Service: `native/services/combat/action_speed.cpp` (the sampler's hook
bodies in `sampler_bind.h`), guide [docs/kiln/services/combat.md](../kiln/services/combat.md#action-speed).

Input: the Combat And Attack Tweaks author's native notes for their beta.6 (20 sites, both exes). Sites 01-18 are this
lane's (19 and 20, the local input, are kiln.client's). Each of the author's patterns matches exactly once where they say
and nowhere on the other exe where they say it doesn't. Every call target and caller they name checks out. The two
corrections are in the table: site 17's stock bit test and site 18's displacement.

## Sites

| # | Kiln symbol | C | S | Agrees | Evidence |
|---|---|---|---|---|---|
| 01 | `speed/SeqClock` | 0x21A83F | - | yes | In the per-actor sequence advance 0x21A800 (`speed/SeqAdvance`). Both branches before it (0x9BC010 or 0x9C4DA0, by the result of 0x9D1A00) return a pointer to the step's elapsed time in a stack slot (`[rsp+0x60]` or `[rsp+0x78]`, the helper's home area). `mov rbx,[rax]` then loads it, and 0x18FF30 advances `[rdi+0x180]` by it. At the site: rax = that pointer, rbx = the row accessor (the helper's rdx), rdi = the ActionSequence (rcx). With 7 pushes and `sub rsp,0x20`, the return address is at `[rsp+0x58]`. |
| 02 | `speed/SeqClock` | - | 0x377DC | yes | 0x377A0, the same helper. rsi = the ActionSequence; rdi is the delta the next instruction loads. 6 pushes and `sub rsp,0x28`: the return address is again at `[rsp+0x58]`. Before the time arithmetic, the server version compares the times against ±INT64_MAX sentinels, so Kiln leaves sentinel values alone. |
| 03 | `speed/SeqServerRet` | 0x21A6EE | 0x3768E | yes | The E8 at match+6 targets 0x21A800 / 0x377A0. It sits in 0x219EE0 / 0x36E80, whose only caller is 0x274B7A / 0x86C7A in actor_simulation_start's update 0x274620 / 0x86720 (program descriptor). |
| 04 | `speed/SeqClientRet` | 0x2656C6 | - | yes | The E8 at match targets 0x21A800, in actor_client_play's update 0x2653B0 (client-only program, flag 1). The helper has exactly two callers on C (03 and 04) and one on S (03). Checked by a rel32 scan of `.text`. |
| 05 | `world/CurrentEntityId` | 0x9BF9E0 | 0x65B870 | yes | Already Kiln's: `world/CurrentEntityId`, also used by kiln.combat's falls, kiln.rules, quests and dyes. `uint32* (accessor, uint32* out)`. |
| 06 | `speed/GraphBind` | 0x286080 | 0x97D70 | yes | In the binding wrapper 0x286040 / 0x97D30 (`speed/GraphWrap`), after 0x93ACB0 / 0x773B90 found the instance. rax = the instance, rsi = the wrapper's r9 (the input payload), `[rsp+0x50]` = its fifth argument (the state id), `[rsp+0x28]` = its return address. 0x93F970 copies the payload into the instance (`+0x1B8`, 0x210 bytes) and keeps the state. The wrapper doesn't touch rbp, so the caller's frame is intact. |
| 07 | `speed/GraphServerRet` | 0x34AC1F | 0x10A27F | yes | The E8 targets the wrapper, in server_update_animation_graph_2's update 0x34A6E0 / 0x109D40. The program keeps the row's entity at `[rbp-0x7C]`: `call world/CurrentEntityId; mov ecx,[rax]; ...; mov [rbp-0x7C],ecx` at 0x34A9FD / 0x10A05D (`@speed/GraphServerActor`). |
| 08 | `speed/GraphClientRet` | 0x307BAA | - | yes | The E8 targets the same wrapper, in client_update_animation_graph_2's update 0x307580. The entity is at `[rbp+0x14]` (0x307913, `@speed/GraphClientActor`). The wrapper has exactly these two callers on C and one on S. |
| 09 | `speed/GraphEval` | 0x92ED10 | 0x7673F0 | yes | The evaluator's entry. With `r8b == 0` it stores xmm3 into the instance at `+0x54C`, otherwise it loads `+0x54C` into xmm6 (`@speed/GraphEval.cache`), so scaling xmm3 on the first pass scales both passes. It is reached from a job, not from the wrapper: 0x947120 (no direct caller, a function pointer) calls it with `r8d = 0`, rcx = the instance and `xmm3 = min(prepared delta, cap)`. The other callers are 0x946F50 and 0x9477C0. So the binding is matched by instance, not by thread. |
| 10 | `speed/BowTiming` | 0x2EBE15 | 0xD7DB5 | yes | In server_player_ranged_weapon's update 0x2EBC70 / 0xD7C10. `lea rcx,[rbp+0x1B0]; call 0x476700 / 0x20EF80` builds `keen::ranged_weapon::WeaponParameters` (weaponType u8 +0, chargeDuration +8, fireDuration +0x10; reflected layout) and returns it in rax. The site is the next instruction, which copies the 32 bytes to `[rbp+0x238]`. r12 = the update's rcx (the row accessor). The parameters reach the ranged state machine 0x478490 (C), which latches them into its own copy (`+0x18`) only on a state change: from Holster, or to a lower state (0x4785DB). So a draw in progress keeps the durations it started with, as the author says. |
| 11 | `speed/HandSlots` | 0x34AF4B | 0x10A5AB | yes | server_update_animation_graph_slots_2's update 0x34AC90 / 0x10A2F0, the end of a row before `world/IterNext` (the E8 targets 0x9C2780 / 0x65E610). r15 = the accessor; `[rsp+0x48]` = the row's ServerAnimationGraphSlotComponent, whose mask (`mov [rax],rbx`) was stored by the two instructions before the site. See "The sampler's sites" below. |
| 12 | `speed/SlotToWorld` | 0xF80010 | 0x81C080 | yes | Function entry. `uint8 (WorldTransform* out, const float3x4* slot, const WorldPosition* origin)`: decomposes the slot's 3x3 into rotation (out+0x18, via 0x81C300) and scale (out+0x28), returns 0 when that fails; position = origin + (int64)(slot.w * 2^32) per axis (constant 4294967296.0 on both exes). Pure: only its arguments and constants, the CRT's sqrtf on the error path. |
| 13 | `speed/ColliderCreate` | 0x3F741B | 0x1986BB | yes | sequence_event_collider's update 0x3F7100 / 0x1983A0 (descriptor flags 0x200). The E8 targets 0x97F810 / 0x61B6A0, followed by `jmp` over the move branch. rcx = the ColliderSystem `[rbp+0x10]`, edx = the impact (`world/CurrentEntityId` of the row), r8d = the source actor (0x65FC00: the root of the impact's DespawnLink chain, the row's own entity without one), r9 = `rsp+0x70`, a pose pair (End = CurrentTransform, Start = LastTransform or End again), `[rsp+0x28]` = r14 = event + 0x19C. |
| 14 | `speed/ColliderMove` | 0x3F74B0 | 0x198750 | yes | The same update, existing-collider branch. The E8 targets 0xA21D70 / 0x6BE620: rcx = the ColliderSystem, rdx = the collider id (`Collider+8`), r8 = `rsp+0x70`, one pose (CurrentTransform: position and scale x as float4, then the rotation), `[rsp+0x28]` = r14 = event + 0x19C. The impact is the row's entity (rsi = the accessor). |
| 15 | `speed/CastShape` | 0x9A6CC0 | 0x642B50 | yes | Function entry. `void (ColliderSystem*, uint32 impact, uint32 source, uint32 shapeType, ShapeRef*, PosePair*)`; returns at once when `ColliderSystem+0x1A0` (the Jolt physics object) is null, else calls 0x9A6D00 / 0x642B90 with that object. Two callers on each exe (collider_physics_cast 0x331A40 / 0xF1560 and move_collider_with_ray 0x33D920 / 0xFD420). 0x642B90 compares End with Start (0x47680) and, for the box type 0x88154C34, runs an overlap when they are equal (0x1C960) and a sweep otherwise (0x1B1D0). |
| 16 | `speed/ContactWriter` | 0x9A7B30 | 0x6439C0 | yes | Inside 0x9A6D00 / 0x642B90, the head of the loop that appends the query's hits: r13 = physics + 0x5D8 (`add r13,0x5D8` just before), the collision event list {records, count +8, capacity +0x10, grow +0x18}. The physics query ran under a shared lock (`[physics+0x1C]`, released by `lock dec` at 0x643994) that is already released here; the list itself is written without a lock. With no grow callback a full list ends the loop. |
| 17 | `speed/ImpactContacts` | 0x123ED53 | 0x995C33 | partly | In 0x123EA50 / 0x995930, whose only caller is impact_prepare's update 0x3F6950 / 0x197BF0. **The stock instruction at the selected address tests bit 1 (`test byte [rsi+0x1F3], 2`), not bit 0**: it is block B's first test. Block A just before it runs when bit 0 of `+0x1F3` is set and bit 0 of `+0x1F4` clear: it resets the stream at `rsi+0xC0` and refills it from the collision event list (the same physics+0x5D8 list, via 0x659060) with each event whose entity A or B is the impact and whose queryId is 0, each unordered pair once. So the author's condition on bit 0 is right for "the stream was rebuilt", and the site is the junction after block A. The impact entity is the local `[rbp-0x69]`. |
| 18 | `speed/CollisionBackend` | 0x9CFFA0 | 0x66BEF0 | yes (their fix) | `cmp byte [rip+disp32],0; sete al; ret`. The flag is at the 7-byte instruction's end + disp32: 0x283F334 / 0x14DB314. beta.6 read +6, the neighbouring byte, which the author reports themselves. Kiln calls the getter, not the byte: a sigdb rel32 hole counts from the hole's end (+6) and would repeat the beta.6 bug. Six callers on each exe. The byte is 0 in the image (true: the Jolt path); its only writer, 0x69C8D0 (S), has no direct caller (a function pointer, likely a debug setting). |

The mid sites (01/02, 06, 09, 10, 11, 13, 14, 16, 17) were checked: the 5-byte jump covers whole instructions, none of
them RIP-relative, and no branch in the containing function lands inside the relocated bytes. 13 and 14 relocate the
call itself (a rel32 call, re-targeted by the trampoline); 11, 16 and 17 are themselves branch targets (the jumps land
on the hook's start). At 0x21A83F the first instruction is
itself a branch target (`jmp 0x21A83F` at 0x21A833), which is fine because the jump lands on the hook's start.

## The sampler's sites (0.2.0-dev.31.31; static, both exes)

The functions at sites 11, 13/14, 16 and 17 (the slots update, the collider update, the cast's inner function and the
impact preparation) are instruction for instruction the same on both exes (addresses aside), so the register contracts
and frame offsets are the same. Every frame and layout value the binding reads is a sigdb capture with a fixed value
(`speed/hand.*`, `speed/col.*`, `speed/event.*`, `speed/cast.*`, `speed/impact.*`); another build that moves one refuses
the sampler, and Kiln checks the values by name again before it installs (`sampler_bind.h` `layout_of`).

| Data | Layout | Evidence |
|---|---|---|
| ServerAnimationGraphSlotComponent (0x6E0) | slotsInitialized u64 +0, origin WorldPosition +8, localSlots float3x4[36] +0x20 (48 bytes each), HandR 8, HandL 9 | reflected (AnimationGraphSlotComponentBase, AttachmentSlot); the slots update stores the origin at `+8` and each slot at `+0x20 + i*0x30`, `i*0x30 < 0x6C0` |
| WorldTransform (0x38) | position 3 x sint64 32.32 +0, rotation +0x18, scale float3 +0x28 | reflected; SlotToWorld writes exactly these |
| The cast's pose (0x20) and pose pair (0x40) | position xyz and scale x as float4, rotation; the pair is End then Start | the collider update and collider_physics_cast build them from transforms (`cvtsi2ss` * 2^-32) |
| ShapeRef (0x10) | data pointer, size (u64) | collider_physics_cast builds it from the event's shapes |
| The event's shapes, event + 0x19C | BlobArray: rel i32 +0, count u32 +4; entries of 12 bytes: type u32, rel i32 (from entry + 4), size u32 | collider_physics_cast walks them; the impact spawner adds a SequenceEventCollider only when `+0x1A0` (the count) is not 0 |
| A sequence event's window | start sint64 at data + 0, duration at data + 8 | the event selector (S 0x34620) treats an event as active while start < span end and start + duration >= span start |
| SpawnImpact (type 0x64B5DC20) | GUID +0x158, attachment slot u8 +0x91 (mode +0x90, 0x24 = none at +0x92), shapes +0x19C | the lookup speed/EventData (S 0x344A0 / C 0x217500) matches the GUID; the spawner's attachment (S 0x3F798) copies `+0x91` |
| SequenceEventCollider (24) | sequenceId +0, subSequenceId u8 +4, eventGuid +8 | reflected; the spawner fills it from the ActionSequence's `triggerContext.sequenceRuntimeId.sequenceId` (+0) and `playbackContext.subSequenceId` (+0x170) |
| The step's sequence time | currentTime +0x180 before the advance at the clock site; the server site saves it into +0x178 and stores the sum | the clock helper (S 0x377DC) |
| CollisionEvent (0x40) | entityA +0, entityB +4, queryId +8, position +0x0C, normal +0x18, colliderFlagsA +0x30 (the shape's +0), colliderFlagsB +0x34, materialIdA +0x38 (the shape's +0x34), materialIdB +0x3C | reflected; the writer fills it so (query 0) |
| The impact's contact stream, impact + 0xC0 | records, count +8, capacity +0x10, grow +0x18 | block A of the preparation appends with exactly the writer's list code |

### Threads and order

| Site | Program (flags) | Runs on | What the binding does there |
|---|---|---|---|
| 01/02 | actor_simulation_start (0) | workers once a player is in the world (parallel slices; one entity per slice) | records the player's step interval in a per-player seqlock (one writer per entity and step) |
| 11 | server_update_animation_graph_slots_2 (0; writes only its own component) | workers, in parallel slices | SlotToWorld (pure) and a per-player, per-hand seqlocked history; it does not conflict with sequence_event_collider, so the two may overlap: readers retry, and give up rather than wait |
| 13/14 | sequence_event_collider (0x200 CHUNKED; sys_write ColliderSystem, no parallel write) | the world thread when the world config byte `+0x3D17F8` is set (it was in every lab and real session); its slices are exclusive with every other ColliderSystem writer and with impact_prepare (a reader) | calls CastShape like the stock callers (collider_physics_cast and move_collider_with_ray, also ColliderSystem writers), so the physics list is no more shared than theirs |
| 15/16 | inside Kiln's call on the same thread; the stock casts on theirs | the writer link tests a thread-local flag and the list's address: only Kiln's own call is redirected | |
| 17 | impact_prepare (0; sys_write_parallel ImpactSystem) | workers, in parallel slices, after sequence_event_collider (it reads what that program writes) | takes the impact's pending contacts (atomic keys; one slot per impact) and appends to that impact's own stream |

Registration order (static: the calls in the server's program registration, in address order): actor_simulation_start
(251) < server_update_animation_graph_2 (357) < sequence_event_collider (478) < server_update_animation_graph_slots_2
(490) < server_slot_attachment (491/492) < collider_physics_cast (497) < impact_prepare (509). The scheduler runs a
world's programs in table order, overlapping only those that do not conflict. So in a step the collider is created or
moved at the impact's CurrentTransform written by the previous step's slot attachment, from the previous step's hand
slots, and the hand history's newest pose (keyed by the previous step's sequence time) is the one the collider hangs
on. Kiln requires exactly that (the history's last step is the previous one) and leaves the collider to the game
otherwise (counted as "out of step" in kiln.log). This order is static evidence, not seen in a lab.

### What the binding does differently from beta.6
- **The collider's pose between frames** is the hand's pose at the sample time (lerp and slerp between the hand's
  measured poses, one per step) composed with the collider's offset from the hand, taken from the current pose. beta.6
  interpolates the box's own endpoints, which moves the box along the chord; through the hand's rotation the blade
  follows the arc. When the collider is far from the hand its event names (over 4 m), Kiln leaves it to the game.
- **Each action's history starts with the previous step's pose**, so the first step of a swing has two poses.
- **A cast that faults switches the sampler off** for the process: the cast holds the physics object's shared lock
  during its query, so an exception there may leave that lock taken. Kiln only casts finite, unit-rotation poses inside
  the world's range, with the game's own shape data.
- **Budget:** at most 10 casts per impact and step, 64 per step in all; 32 contacts per cast (no grow callback), 16
  kept per impact, merged only within the stream's capacity.

## Skill speed nodes and the greatsword gap (kiln#172; static, server 27054986 + its data, server 26430253, client 26430625)

cykel-far measured (client 26430625, 60 steps a second, 120 s runs): greatsword combo 3.033 s without a node, 2.733 s
with the Warrior's Heavy Hitter, 2.783 s with `ActionSpeed` 1.10 (every combo identical within a run); a one-handed
sword 0.633 s per attack without a node and 0.554 s both with Swift Blades and with 1.15. All of it follows from the
game's data; there is no rounding difference in Kiln and no phase the clock misses. Scripts and the full table:
`dev32/out/atkspeed/evidence/gap.md` (wave folder).

- **The nodes are not uniform rates.** Heavy Hitter is skill node `0xC9513401` (GUID 568efd0b-…, ActiveSkill, Warrior),
  Swift Blades `0x958028F4`: no impact program, one FloatImpactConfig (Percentage) of 0.10 / 0.15, the tooltip's "+10%" /
  "+15%". The skill-gated hand-overs below account for the measured timing, rather than a uniform multiplier. Neither the
  config id `0x63D242A0` nor the node ids were found in `.text`; that bounded search does not prove no generic reader ever
  reads the config value. **[data] [dis]**
- **What they do: earlier combo hand-overs in the weapons' own sequences.** A light attack's sequence carries
  `SetActionOportunity` events (`keen::actor::SetActionOportunity`, type `0xF6C3E0B8`: `triggeredBy` +0x60,
  `requiredSkill` +0x64, `forbiddenSkill` +0x74, `followUpTime` +0x88, `override` +0xA0, `followUp` +0xA8). Next to each
  default one there is one gated by the node with an earlier `followUpTime`: the greatsword chain (9121c278 → 50813e0e →
  cdbf252e) 816 / 900 / 1316 ms, with Heavy Hitter 716 / 816 / 1116; the one-handed chain (23542042 → b28fd813 →
  e9fdb3a1) 550 / 550 / 800, with Swift Blades 450 / 450 / 760. The hit windows (SpawnImpact) do not move. **[data]**
- **Which opportunity wins** (the event switch's SetActionOportunity comparison: S27 `0x77ED9`, S26 `0x76F69`, C26
  `0x263E29`; the same selection): `requiredSkill` not unlocked or `forbiddenSkill` unlocked → skipped (IsUnlocked
  `skills/IsUnlocked` after FNV-1a of the GUID); `override == 0` → the first free follow-up slot of the six (`0x35050(seq, 0)`); `override != 0` → the
  slot of that trigger unless it was triggered (`+0x1A4`). The slot gets `localExecutionTime` = `followUpTime` (`+0x188`).
  The input takes the first slot of its trigger (S27 `0x360AB`, S26 `0x3527B`, C26 `0x2182DB`: `cmp di, [rax]` from
  slot 0). So of two registered opportunities the one listed first wins. On the greatsword's second link the default
  (900 ms) is listed before Heavy Hitter's (816 ms) and shadows it. **[dis]**
- **Steps.** The hand-over happens on the first step whose sequence time reaches `followUpTime`, and the next link starts
  at 0. Kiln scales each step's elapsed time (`scale_elapsed`). At 60 steps a second: greatsword 49 + 54 + 79 = 182
  steps, Heavy Hitter 43 + 54 + 67 = 164 (2.733 s), `ActionSpeed` 1.10 45 + 50 + 72 = 167 (2.783 s), 1.12 44 + 49 + 71 =
  164; one-handed 33 + 33 + 48 = 114, Swift Blades 27 + 27 + 46 = 100, 1.15 29 + 29 + 42 = 100. Every measured number,
  to the step (`speed_test` `combo_timing`). The one-handed match is a coincidence of totals.
- **So:** a uniform multiplier cannot equal a node link by link. On the greatsword chain 1.12 gives Heavy Hitter's 164
  steps; on the one-handed chain 1.15 gives Swift Blades' 100. Not verified in a game beyond cykel-far's runs.
- **Kiln's read of it** (since 0.2.0-dev.32.9, `combo_core.h`, `combo_speed`): the item's opener is its first
  `ItemInfo.sequences` entry triggered by Primary with no requirement and no skill gate; each link's events are read from
  the ActorSequenceResource (sub-sequence 0, `BlobArray<BlobVariant<SequenceEvent>>`, a variant `{u32 type hash, s32
  offset from the offset field, u32 size}`), the SetActionOportunity variants picked by the type's hash; the selection
  above with the input held; the chain ends when a sequence repeats. Factor = the default time per attack over the
  player's. On the real data: greatsword + Heavy Hitter 3.032 / 2.732 s = 1.1098, one-handed sword + Swift Blades 1.900 /
  1.660 s = 1.1446 (`speed_test` `combo_read`, the bytes extracted with tools/kfc). The greatsword's opportunities are the
  same in server 26430253's data. **[data] [dis]**

### Combo hand-over (since 0.2.0-dev.33.42)
Per-player scaling of `keen::actor::SetActionOportunity.followUpTime` without changing the sequence clock or animation
graph. Static evidence across all 11 pinned client and server builds (26404334..27410843): **[dis] [refl]**

- **Site `speed/FollowUpTime`** (C26 `0x2644E4`, S26 `0x77624`, C27 `0x26C954`, S27 `0x798D4`): inside `actor_basics`
  (program descriptor flags 0, runs in both server world and client prediction). Immediately after the
  `SetActionOportunity` branch selects or allocates a `FollowUp` slot (`rbx`), loads `followUpTime` from the event
  (`mov rax, [rsi + 0x88]`, `keen::Time` in nanoseconds) and copies `triggerContext` (`[rbx + 0x18]` trigger, `[rbx +
  0x38]` used item), the store `mov [rbx + 0x188], rax` (`48 89 83 88 01 00 00`, 7 bytes, non-RIP-relative, no branch
  lands inside) writes `FollowUp.localExecutionTime`.
- **Frame capture `@speed/FollowUpTime.frame`**: earlier in the same function, `speed/fu.actor` (`[rbp - 0x58]` =
  `Actor*`, `48 89 45 {speed/fu.actor:d8}`) and `speed/fu.ctx` (`[rbp + 0x340]` = `ProgramContext*`,
  `4C 89 A5 {speed/fu.ctx:d32}`) identify the player entity via `world/CurrentEntityId(ctx)` and the active sequence's
  used item when the opportunity slot carries none.
- **No floor or cap:** `scale_follow_up_time` multiplies `int64_t` nanoseconds by any finite factor `>= 0.0` (sentinels
  left alone, clamped only on `int64` overflow). `actor_basics` is wrapped with `KILN_WORLD_SERVER` and
  `KILN_WORLD_PREDICTION`; the mid-hook installs lazily on the first non-1.0 combo rule. Checked by
  `tools/sigport/tests/test_combat_speed.py` and `native/services/combat/tests/speed_test.cpp`.

## Weapon classes (since 0.2.0-dev.32.9; static + data, server 27054986 and 26430253 / client 26430625 reflection)

- `keen::ItemRegistryResource.weaponCategories` (+0x10 on 27054986) = `BlobArray<keen::WeaponCategoryResource>` (88
  bytes: `guid` +0, `weaponCategory` +0x10 = `keen::WeaponCategory` {locaTag, damageMod (an attribute), camera trauma,
  durabilityMod, `categoryType` +0x44, `classType` +0x45}). 16 entries on this build, one per `keen::WeaponCategoryType`
  value (OneHandAxe 0 … Gem 15); the category's id is FNV-1a-32 of its GUID (`keen::WeaponCategoryId`, what a HitEvent
  carries: GreatSword `0x1573FFB0`, OneHandSword `0x53B27F39`). **[data] [refl]**
- `keen::ItemInfo.weaponCategoryReference` (+0xD0 on 27054986) is the category's GUID (16 bytes; zero: none). **[refl]
  [data]**
- kiln.combat.speed reads both with the item catalog (kiln.assets resources, kiln.types offsets, sizes and the enum's
  names; `weapon_class.h`): class id = 1 + `categoryType`, name = the enum value's name. Nothing about the classes is
  compiled in; a build that changes the shape turns only the classes off, with the reason in the status.

## Programs, worlds and how Kiln tells the runs apart

| Program | C update | S update | Flags (C) | Runs in |
|---|---|---|---|---|
| actor_simulation_start | 0x274620 | 0x86720 | 0 | server world (authority), client prediction storage |
| actor_client_play | 0x2653B0 | - | 1 (client) | client world (presentation) |
| server_update_animation_graph_2 | 0x34A6E0 | 0x109D40 | 0 | server world, prediction |
| client_update_animation_graph_2 | 0x307580 | - | 1 | client world |
| server_player_ranged_weapon | 0x2EBC70 | 0xD7C10 | 0 | server world, prediction |

None of the three shared programs has flag 0x1, 0x10 or 0x40, so kiln.world can put a PREDICTION wrap on each
(`systems.wraps.prediction`). CATT tells authority from prediction with Kiln's managed `Systems.Wrap(WorldKind.Prediction)`
around the stock call, plus return-address filters. kiln.combat.speed uses the same wraps natively
(`game_program_wrap` with SERVER, PREDICTION and CLIENT stages on these five programs). A BEFORE stage marks the thread
with the world kind, the program and the step. The AFTER stage clears it. A stage runs on the thread that runs the
slice, around the game's update, so a mid hook inside the update sees the mark of the run it is in. A hook that finds
no mark scales nothing. Each helper has exactly the anchored callers above, so the program mark identifies the path.
The anchors stay in sigdb as resolve-time proof of that: their rel32 must name the hooked helper or the feature is off.

## What Kiln does differently from beta.6, and why

- **Classification (the "routes").** beta.6 routes by SequenceRuntimeId plus known graph states and overlays, which are
  game-data constants in the mod. Kiln classifies the running action from its own trigger context, read through the
  game's reflection (`keen::actor::ActionSequence`: `triggerContext.triggerType` +0x18, `triggerContext.usedItem.itemId`
  +0x38; `playbackContext.currentTime` +0x180, which equals the clock site's captured displacement), and the used item's
  `EquipmentSlotType` from kiln.items' catalog:
  - MeleeWeapon with Primary, Primary_Tap, Primary_Hold or Heavy is Melee;
  - Tool, or BuildTool when the item is gear that digs (ItemFlag HasPIDE and IsTerraformer: pickaxes; since
    0.2.0-dev.31.32), with the same triggers, Tool or
    SpecialAbility (the tools' skill swings; since 31.32) is Tool;
  - RangeWeapon or MidRangeWeapon with a Primary trigger (the draw) or ExternalAbortAndOverride (24: the shot, which
    server_player_ranged_weapon starts itself, S 0xD9414 / C 0x2ED474; since 31.32) is Bow, but only while the actor's
    ranged weapon type at site 10 is Bow (0), so staffs and wands are never Bow. Since 0.2.0-dev.32.37 the same actions
    are Staff (1) or Wand (2) while that type is Staff or Wand (kinds of their own, `KILN_ACTION_STAFF` / `_WAND`).

  Why each 31.32 addition: [actionspeed-audit.md](actionspeed-audit.md).

  Everything else (blocks, dodges, spells, eating, interactions) keeps its timing. A guest has no item catalog (it is read
  from the server world's item registry), so the server sends its classified item list over kiln.net.
- **Graph scaling** applies while the actor's classified action runs (recorded by the sequence hook in the same or the
  previous step of that world), to the whole graph instance of that actor. beta.6 confines it to matching graph states
  and overlays. The difference: legs keep the rate while a player moves during an attack.
- **Bow:** as beta.6, the fresh, skill-adjusted durations are divided at site 10, only for weaponType Bow.
- **Staffs and wands (since 0.2.0-dev.32.37):** site 10 follows the builder's unconditional call (S `0xd9ab0` call
  `0x212ae0`, site `0xd9ab5`; C `0x2ef160` / `0x2ef165`), so it sees every weapon type's parameters; Staff and Wand blocks
  are divided at their own rates. What the builder put in [dis, both exes]: Bow and Staff (`[rsi]` 0 or 1) take
  max(weapon, ammunition) of configs `0x579b2657` / `0x41a7d373` times the Arrow or Spell `*DurationMod` attributes; Wand
  (2) jumps past them to the scale with a factor of 1.0 (S `0x212d14` → `0x212f21`, the constant at S `0xbe8b90` reads
  1.0), so a wand's charge and fire are its own 0.25 s and 0.416 s; trigger `MainhandAction_Hold` with `0x1e8302eb`
  gives charge 0, fire 1.5 s, and the special triggers 9-11 give charge 0, fire `0xef8da388`.

## Fragile places

- **Site 09** is the evaluator of every animation graph in the world (players, creatures, NPCs). When a rate is set,
  each evaluation costs a lookup in a small instance table. When none is set, the links aren't installed at all.
- **The evaluation runs later on a job** (0x947120), so the binding is matched by instance pointer. An instance freed
  and reused by another actor's graph is cleared at that actor's next bind, which happens before each evaluation, and
  entries older than 250 ms are ignored.
- **Prediction and presentation compare the row's entity with kiln.client's local player.** On a host the ids are
  shared (kiln_client.h). For a guest, a mod author's report of 2026-12-26 (client 27410447, 0.2.0-dev.33.36,
  joined to a dedicated server) shows the guest's own melee swings at the raised speed, so the id is the same in the
  prediction and client worlds there. If it ever differs, the guest's own swing stays at server timing, the fallback.
- **The register contract differs per exe** (rdi vs rsi). It is captured from the instruction's ModRM
  (`speed/seq.modrm`, fixed 0xA7 / 0x86), and the service accepts only those two bases.

## Not verified here
- That the elapsed time at 01/02 is the only input to event evaluation for the step (the author's emulation says so; a
  lab run of the server shows it on authority).
- The sampler in a running game: the program order above, the hand slots of a player during a swing, a real
  CastShape overlap from inside sequence_event_collider and the contacts reaching damage. CATT beta.6 runs the same
  sites in the real game (the owner played it with 2 players); Kiln's binding of them has not been seen in a game.
- Which `AttachmentSlot` each weapon's impact names (`+0x91`): Kiln samples HandR and HandL impacts only.

## Creatures and NPCs (not done yet)

Asked for 32.37 by the More Spells author (an attack-speed debuff on enemies). Static evidence only (server 27235125
reflection in `sigdb/types/server/`, the sites above, the attribute catalog), about 1 h of RE; nothing was run.

- **No attribute.** None of the game's 307 attributes is an action, attack or animation speed (`GameAttributes`; the
  arsenal attack's `speed` is its movement, `ServerActionSequenceData.rotationSpeedFactor` its turning). A status cannot
  write one. **[data] [refl]**
- **No rate field.** `keen::actor::ActionSequence` (3064 B: `triggerContext` +0, `playbackContext` +0x170) and its
  `ActionSequencePlaybackContext` (`playedTime`, `currentTime`, `sequenceLength`, scope times, `followUps`) hold times, no
  playback rate; `ServerActionSequenceData`, `ServerAnimationGraphComponent2` and `AnimationGraphComponent2` have none either.
  A sequence runs at the step's elapsed time, nothing else. **[refl]**
- **The clean hook is Kiln's own.** A creature's attack is an arsenal attack's `ActorSequenceResource`
  ([creatures.md](creatures.md): the AI's `PlayActionSequence`), advanced by the same per-actor helper as a player's (site
  01/02, `speed/SeqClock`, in actor_simulation_start's update, every actor), and its graph is evaluated by site 09
  (`speed/GraphEval`, every graph in the world). So `kiln.combat.speed`'s two scaling points already see creatures; what
  stops them is Kiln's, not the game's:
  1. `speed_core.h` keys every rate by player id (`kPlayerMax` 1023, fixed arrays `t_[e]`, `c_[e]`): creatures need a small
     hashed per-entity rate table (set, cleared when the entity goes).
  2. Classification is by the used item (`triggerContext.usedItem`, the item's slot); a creature's attack has none. Which
     trigger type the AI's PlayActionSequence gives is not checked (likely `ExternalTrigger`, the enum's 22); HitReaction 20
     and Death 25 must stay at 1: a creature rate would scale every sequence but those, or tell attacks by the arsenal's
     sequence list.
  3. Clients: the server's hit windows follow the server's clock, but a game client plays the creature's sequence and graph
     itself (actor_client_play, client_update_animation_graph_2). `ActionSpeedRelay` sends players' rates only; without a
     relay of creature rates a sped-up creature hits before its swing shows (and a slowed one after). The relay and the
     client sites exist for players; creatures need their own entries.
  4. The melee sampler (above 2x) samples players' hand slots only; creatures would stay unsampled (fine up to 2x).
- **Verdict:** a clean server-side hook exists (the sequence clock and graph evaluation Kiln already wraps), but no
  attribute or data field, and the client side is needed for it to look right. Not built in 32.37. Estimate: 10-14
  agent-hours (native per-entity table + classification + relay entries + managed `Creatures.SetActionSpeed(entity,
  factor)` / a status stat + a lab with a creature attack timed on server and client).

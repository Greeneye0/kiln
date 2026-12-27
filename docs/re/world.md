# kiln.world: engine evidence (server svn 1285601)

Build: dedicated server, Steam build 26404334, svn 1285601, exe sha256 `c5c9fe50…`, image base `0x140000000`. Addresses
are RVAs. Sources: EMF 0.3.3 (MIT) `docs/engine_parts/re_custom_programs.md`, `re_teleport.md`, `ENGINE_MAP.md` and its
signature table (`sigdb/evidence/emf-0.3.3-signatures.json`), re-checked here by disassembly (capstone over the PE image,
`tools/sigport/peimg.py`) and then live in the `world` lab (a copied world: base, villagers).

Everything below is captured at boot by `sigdb/symbols/server.d/world.json` (typed holes), not hard-coded. The same
file resolves on the old build 1273043 too, with that build's values (`programs.count` 0xE15350, stride 0x1F20, slice
entity list +0x828 / count +0x830), which is the point of capturing them.

Tags: **static** = read in the code at the address given; **live** = seen in the running lab.

## Programs

| What | Value (1285601) | Where / how | Tag |
|---|---|---|---|
| `RegisterAllPrograms` | `0x245960` (EMF sig 18 unchanged) | one caller, `0x2381f6`: the **last** call of the server world setup (`0x233ee0`); 757 `RegisterProgram` calls, each `call getDesc; mov rdx,rax; xor r8d,r8d; mov rcx,rbx; call RegisterProgram` | static |
| `RegisterProgram` | `0x67ede0` (EMF sig 3) `bool(World*, ProgramDesc*, bool disabled)` | skips desc flag 2 (`test byte [rdx+0x180],2`), linear duplicate-name scan, `cmp ax,0x380` full check, zeroes the entry and fills it | static |
| program count | u16 `world+0xE16F50` (was `0xE15350`, **+0x1C00**) | `66 3B B9 {count}` / `0F B7 86 {count}` / `66 FF 86 {count}`, 3 captures agree | static |
| table capacity | `0x380` (896) | `41 BE 80 03 00 00; cmp ax, r14w` | static |
| table / stride | `world+0x746350`, stride **0x1F28** (was 0x1F20) | `imul rbx,rax,0x1F28; add rbx,0x746350`; entry `+0x00` desc*, `+0x08` u16 id (index+1), `+0x10` name, `+0x20` flags, `+0x24` interval | static |
| name map / init list | `world+0xE17660` / count `world+0xE17658`, list `+0xE16F58` | same function | static |
| "finalized" | u8 `world+0` | `FinalizePrograms` `0x6c2500` returns at once while it is set and sets it at its end (C `0xa25f97`) | static |
| "may finalize" | u8 `world+0xE17958` | `FinalizePrograms` `0x6c2500`: `cmp byte [rcx],0; jne; cmp byte [rcx+0xE17958],0; je` (it finalizes only while this byte is **set**; setter `0x69de40`). A permission, not a state: a client world is made with it set (section "Client and prediction registration") | static |
| engine vanilla count | 817 programs | game log `[ecss] Programs: 817` (lab2, vanilla) | live |
| with kiln.world | 821 (kiln_world + 3 self-test programs) | `[ecss] Programs: 821`; kiln.log `program kiln_world registered as #818` | live |

### Descriptor (0x188 bytes, unchanged)
Checked against the game's own static descriptors (in `.data`, returned by 757 one-instruction getters): e.g. `teleport`
at `0x1344550` = write `CurrentTransform, LastTransform, Teleport, TeleportCount`, write-opt `LerpTransform,
MovementCollider, ServerSubmerge, Velocity`, sys-read `ecs::ColliderSystem, ecs::PathGridSystem, ecs::VoxelGrid`,
other-read `PlayerSpawnPoint`, flags 0x10, interval 1. Field reads in `resolveAccess` `0x69ef00` are at exactly the EMF
offsets (+0x18 … +0x170); `RegisterProgram` reads flags `+0x180`, interval `+0x184` (both captured; kiln.world refuses to
register if they move). Struct: `native/services/world/world_internal.h` (`EngineDesc`, static_asserts).

### How names resolve at finalize (why kiln.world validates first)
- `resolvePrograms` `0x69eb20` → `resolveAccess` `0x69ef00` per program. **It stops at the first list that fails**
  (`test al,al; je 0x69f29c` after every list), leaving the later masks empty; the return value is ignored by the caller.
- Component lists: `resolveComponentList` `0x61e3b0(bits, registry, list, dynamic)`: map = `registry + (dynamic ? 0x88 :
  0x30)`, key = `componentHashFromName` `0x6595d0` = FNV-1a32(`"keen::ecs::"` + name, max 0x100); missing → logs
  `Could not find component` and returns false. read/read-opt/write/write-opt/all-read/all-write use the dynamic map
  (`+0x88`); tpl/tpl-opt/with/without/any-of use `+0x30`; other-tpl uses `+0x30` inline.
- Singletons: `0x6264f0` hashes the raw name (FNV-1a32, no prefix) into the map at `registry+0x7459D0`; a missing one
  is **skipped** and the function still returns true (the plan later marks the program skipped, entry flag 0x20).
- Events: `0x626190`, FNV-1a32(`"keen::ecs::"`+name) into the map at `registry+0xE16DB8` (was +0xE151B8, +0x1C00);
  missing → false (abort).
- So kiln.world looks every component and event name up in the same maps before calling `RegisterProgram` and refuses
  the program if one is missing (live: `program kiln_world_selftest_bogus refused: read: unknown component
  'NoSuchComponentKiln'`); a missing singleton only warns; after the first step it reads entry flag 0x20 and reports
  `KILN_PROGRAM_SKIPPED`.
- Slot order = bit order of the access bitsets = the u16 values from those maps. kiln.world lays slots out by name
  (`"keen::ecs::"+name`, byte order) at `register_program`, recomputes them from the real type indices at world
  registration, and refuses the program if they differ. They do differ for some groups: the game sorts a component's
  `Dynamic...` half under the component's own name (`DynamicAggro` #7, `CurrentTransform` #129; kiln#376). A program
  with `KILN_PROGRAM_WORLD_SLOTS` takes each world's own order instead (docs/kiln/services/world.md, "Slots in the
  world's own order"): it is laid out at each world's registration and `program_slot` answers -1 outside a world. The
  tracked writer and, since 0.2.0-dev.33.24, kiln-emf's relays and EMF mods' programs use it (33.x through a
  Kiln-internal bit of the same value).

### The update and its iterator
- Corrected 2026-11 (dev.28 RE, server 26430253 `f0d824be…`, client 26430625 `5d9ef2f1…`): `0x64ab18` is the
  check on the **dead RunSlice path**. Live `ProgramRunner` is S `0x64ac00` / C `0x9aed70`; its indirect update call
  is S `0x64b171` / C `0x9af2e1`, and the server's post-call check is `0x64b173..0x64b190`. It accepts index 0 or
  **index >= count**, failing only for `0 < index < J+0x838`. `ProgramContext = {J*, u32 index, u32 pad}`.
  Kiln should still leave exactly 0 or count; after a mid-iteration fault it sets count and disables the program.
  [static] [lab]; systems VERIFY claim 5 confirmed with correction. See Scheduler and threads below.
- `IterBegin` `0x663b30` (EMF sig 15 unchanged; the size argument is ignored). Group counts it reads from J (captured):
  T u8 `+0x4B0`, R u16 `+0x4B8`, W u16 `+0x4BA` (records 0x30 bytes), singletons `*(J+0xC0)` count u8 `+0x400`, other-tpl
  u8 `+0x7F8`, other u8 `+0x7A8`, events-in u64 `+0x1A8`, events-out u32 `+0x1B0`, in that order after the ctx slot.
  kiln.world compares these with its own counts on every update (a mismatch disables the program).
- `IterNext` `0x65e610` (hand port: `cmp rax,[r8+0x838]`), `CurrentEntityId` `0x65b870` (`J+0x830` list, 16 B/entity).
- Iterator size formula checked on the game's `teleport` update (`0x916a0`, `mov r8d,0x1B0`): 8·(1 + R1 + 6·W8 + S3 +
  O1) = 0x1B0; its write records sit at consecutive 0x30 strides in name order (CurrentTransform, LastTransform,
  LerpTransform, MovementCollider, ServerSubmerge, Teleport, TeleportCount, Velocity).
- `MarkWritten` `0x66f040` (EMF sig 22) called as `(rec[5], rec[1], rec[2], rec[3], u16 rec[4], u8 rec[4]>>16)`
  (teleport update `0x917f2`).
- Other-entity accessors: `planOtherAccessors` `0x64c670` appends `typeinfo + 0xB2` (stride 0x100) per set bit, i.e.
  per list in type order, at most 0x5D. `ReadOther` `0x64e9e0` = `GetComponentByType` `0x64ea80(out, *(J+0x30),
  accessor /*u16* type*/, entity)` (`JobStorage` `0x65ba10` = `mov rax,[rcx+0x30]`).
- live: self-test programs (each-mode read `LastTransform, CurrentTransform` + optional `TeleportCount, NpcCommon`; raw
  mode `CHUNKED`; SYSTEM with singleton `ecs::PathGridSystem` + other-read `CurrentTransform`) compared every slot with
  `GetComponent`: 1208/1208, 726/726 and 121/121 matches, 0 differences.

### other_write_unser, all_read and all_write (0.2.0-dev.32.3, Living Legends #52) [static]
Server 26430253 (`f0d824be…`) and client 26430625 (`5d9ef2f1…`), read-only copies, capstone and rizin; nothing was run.
Until 0.2.0-dev.32.3 kiln.world refused a slot view to a program whose descriptor uses one of these three lists ("does
not model"), 15 programs on both builds, among them `enemy01`: the villager brain gate's Before stage on it never had the
slot of `DynamicEnemy01BehaviorState`, on a dedicated server (the dev.31 `vc` lab of 2026-11-29 logged the same two
lines as Marshall's hosted world) and in a hosted world alike.

**`enemy01` on both builds.** Its descriptor (server `.rdata` `0x13533c0`, getter `0xafeea0`, registered at `0x24758b`;
client `0x1dfa150`, getter `0x12ec270`, registered at `0x4aebab`; both `RegisterProgram(world, desc, false)` from
`RegisterAllPrograms`) has the same 21 lists on both, contract `0xb9305360` as in `sigdb/programs`: `other_write_unser`
= `DynamicEnemyMarker, Velocity` (both also in its `other_read`), `all_read` and `all_write` empty, flags 0, interval 1.
Group counts: T 7, R 16, W 22, S 13, OT 2, O 11 (9 other_read + 0 other_write + 2 other_write_unser), EI 8, EO 11: 201
iterator qwords. Of the 15 programs, 14 use `other_write_unser` and `collider_system` uses `all_read` (`Collider`); none
uses `all_write`.

**The same scheduler on both builds.** Each of these is instruction for instruction the same on the two exes (call
targets and rip-relative addresses masked): FinalizePrograms S `0x6c2500` / C `0xa25c50`, resolvePrograms `0x69eb20` /
`0xa01ab0`, resolveAccess `0x69ef00` / `0xa01e90`, the other-list resolver `0x620fb0` / `0x985120`, the conflict view
`0x619590` / `0x97d700`, the conflict test `0x645470` / `0x9a95e0`, the per-type usage flags `0x68ff50` / `0x9f3db0`,
the iteration builder `0x628e70` / `0x98cfe0`, planOtherAccessors `0x64c670` / `0x9b07e0`, ProgramRunner `0x64ac00` /
`0x9aed70`, IterBegin `0x663b30` / `0x9c7b80`, StepPrograms `0x649ce0` / `0x9ade50`, the write-queue claim `0x65ebf0` /
`0x9c2d60` and its apply `0x6c1400` / `0xa24b50`.

**Where each list goes.** resolveAccess fills the entry's access record A (entry `+0x30`) by list: read `A+0x000`,
read_opt `+0x050`, tpl `+0x0a0`, tpl_opt `+0x0f0`, singletons read `+0x140`, other_read `+0x150`, other_tpl `+0x1f0`,
**all_read `+0x240`**, events_in `+0x290`; write `+0x2b0`, write_opt `+0x300`, singletons write `+0x3f0`, other_write
`+0x400`, **other_write_unser `+0x450`**, **all_write `+0x4f0`**, events_out `+0x540`, without `+0x560`, with `+0x5b0`,
any_of `+0x600` (bitsets of type indices). all_read and all_write resolve through the dynamic component map like read
(`0x61e3b0(..., 1)`), other_write_unser like other_read (`0x620fb0` without the flag pointer other_write passes).
- **The iterator.** The iteration builder appends to the entry's "other" array (entry `+0x938`, count `+0xc20`, at most
  93) with planOtherAccessors, in this order: other_read (`A+0x150`), other_write (`A+0x400`), other_write_unser
  (`A+0x450`), each in type-index order. ProgramRunner copies that array and count into the job (`J+0x4c0`, `J+0x7a8`),
  and IterBegin copies it into the O group of the iterator (one type-info pointer each), between OTHER_TPL and
  EVENTS_IN. So other_write_unser types take O slots after the other_write ones, and a type listed in both other_read
  and other_write_unser takes two. all_read and all_write are in no iterator group, and not in the archetype match set
  (resolvePrograms ORs with, read, tpl and write into entry `+0x680`).
- **The order between programs.** The conflict view (`0x619590`) ORs all_read into the reads (read | read_opt |
  all_read) and all_write into the writes (write | write_opt | all_write), and copies other_read, other_write and
  other_write_unser apart. Read symbolically over all its paths (a script that tracks every qword it loads as an atom;
  no emulation), the conflict test answers for two programs A and B (a set = "a common type"): independent for reads
  against reads, other_read against other_read, singletons read against read; ordered for writes against reads or
  writes, and for other_write or other_write_unser against any read, other_read, write, other_write or
  other_write_unser of the other program. So other_write_unser orders programs exactly as other_write does, all_read as
  a read and all_write as a write of the type. (With archetypes that exclude each other, a without of one against the
  other's with, reads or writes, only other_write and other_write_unser against the other's reads, writes, other_write
  and other_write_unser still order them: own accesses, other_read and singletons no longer do.) Conflicting programs
  run in registration order, never at once (section "Where the write sits in the step").
- **What "unser" is.** resolvePrograms sets entry flag `0x100` when other_write_unser is not empty. For such a program
  StepPrograms claims one of two "Async Entity Write Queue"s (`0x65ebf0`; the message on failure is `Failed to allocate
  Async Entity Write Queue`) and ProgramRunner puts that queue's per-worker block at the job's command buffer `+0x30` for
  the update's call only; after the program's slices the serial path applies the queue (`0x6c1400` at S `0x64a452`:
  `Only ChangeEntityComponent commands allowed in entity queue`, the change tracker `0x66f170` per change). So the
  program's writes to other entities' unserialized components are queued ChangeEntityComponent commands applied after
  all its slices ran, not writes in place while they run.
- **Parallel queue application, independently re-read for review.** StepPrograms constructs the apply task at S
  `0x64a261` / C `0x9ae3d1` (callback S `0x602570` / C `0x966960`) with one initial prerequisite, and puts it in the
  slice task descriptor's parent field at S `0x64a2e0` / C `0x9ae450`. Task creation S `0x5d4d90` / C `0x8ea050` copies
  that parent to task `+0x40` and its prerequisite count to `+0x4c`. The slice task callback S `0x68ad50` / C `0x9eebb0`
  returns from ProgramRunner before releasing dependents; task completion S `0x5d6f20` / C `0x8ec1e0` releases the parent
  only after all slice invocations finish (`lock xadd [task+0x54]`, old value 1). Readying the parent S `0x5d5fd0` / C
  `0x8eb290` queues it only when `lock xadd [task+0x4c]` sees its last prerequisite. The apply callback calls S
  `0x6c1400` / C `0xa24b50`, then releases program dependents itself (S `0x671c90` / C `0x9d5da0`). StepPrograms counts
  the apply task as one more prerequisite of dependent programs, beside the slice count (S `0x64a32d` / C `0x9ae49d`).
  Thus neither a Before nor an After stage in a slice overlaps application of that program's queued writes, and a later
  conflicting program waits for application too. These task bodies and the complete scheduler bodies (including chained
  unwind ranges) were decoded from each exe and matched after masking external branch targets and RIP-relative addresses.

**What kiln.world models since 0.2.0-dev.32.3.** The layout (`native/services/world/layout.h`) adds the three lists
after the public `KILN_GAME_LIST_*` ones (no public id): other_write_unser takes O slots after other_write, by type
index; all_read and all_write take none (their names are still looked up, as the engine does). The engine's own job
counts check every view at its first slice, as before (a disagreement turns the view's slots off and `game_wrap_info`
says so). A stage reaches only the public lists, the program's own components in its own slice, on the program's thread
before or after its update: what the program itself declared and what the scheduler already orders for it. No public
list id exposes an other_write_unser accessor or either whole-world list. A type can also appear in a public list
(`enemy01` reads `DynamicEnemyMarker` and `Velocity` through other_read), but the queue applies only after all stages and
updates of that program finish. The wrap adds no access outside the existing declaration or concurrent queue application.
Host tests: `native/services/world/tests/wraps_test.cpp`: `unserialized_and_whole_world_lists` (the layout, the slots,
the engine's counts as the proof) and `brain_gate_on_enemy01` (kiln.creatures' villager brain gate over
the real wraps, on `enemy01` with the game's 21 lists and the job counts the engine builds for it: active, the switch
written off and on through its write slot, on a fixture of the server world of a self-hosted client). This is host-test
evidence, not a real hosted-game run. Static inspection of the stock exes cannot establish whether the third-party
ShroudRunner proxy in Living Legends #52 changes a descriptor or update at runtime; its presence is not needed to
explain the stock `enemy01` layout refusal on either build.

## Command buffer

| What | Value | Where | Tag |
|---|---|---|---|
| cmdbuf | `*(J+0x08)` | `0x659270` = `mov rax,[rcx]; mov rax,[rax+8]; ret` (called by the game's teleport program) | static |
| `QueuePush` | `0x5f9f60(cb, cb+0x10, u8 kind, u32 size, u32 entity)` (EMF sig 49) | 16-aligned; capacity check `cmp rax,[rdx+8]` → NULL; header `+0 u16 size, +2 kind, +3 0, +4 u16 cb[0x28], +6 u16 cb[0x2a], +8 entity`; zeroes from +0xC; bumps count `+0x14` and used `+0x10` **after** filling (on this build) | static |
| kind 3 add | size `0x6C + n`, `+0xC` hash, `+0x4C` u16 size, data `+0x6C` | `actor_teleport` `0x86f6c..0x86fa1` (Teleport: size 0xBC, 0x50) | static |
| kind 4 remove | size `0x4C`, `+0xC` hash | game teleport update `0x917c1` | static |
| kind 0x10 checkpoint | size `0x10`, `+0xC` = player entity | helper `0x5fbf80` | static |
| live | `queue_add` of a Teleport onto prop 3825467744 → present after the step; `queue_remove` → gone after the next | self-test | live |

## Entities

| What | Value | Where | Tag |
|---|---|---|---|
| `GetComponent` | `0x64ed50(out{ptr,size}, world, hash, entity)` | registry = `*(world+0xE179C0)`, map `registry+0x88` (captured) → u16 type → `GetComponentByType` | static |
| entity map | `storage+0x148` (storage = `world+0xE179C0`) | `GetEntityTransform` `0x64fd40` and `GetComponentByType` (2 captures); cap `+0x158`, values `+0x188` | static |
| keen hash map | bits `+0x08`, cap `+0x10`, keys `+0x28` (u32), values `+0x40`, count `+0x54` | derived from the entity map (cap, values) + the singleton map's inline fields, cross-checked with the event map's | static |
| entity record | `+0x18` layout, `+0x20` chunk, `+0x30` index; layout bitset `+0`, offsets `+0x84`, strides `+0xA84` | `0x64ea80` | static |
| `GetEntityTransform` | `0x64fd40` → `0x5ea2a0`: CurrentTransform (`0x027ac564` looked up in the `+0x30` map) | static |
| live | 2818 entities; `find(TeleportCount)` = 6 (0.43 ms incl. a one-time cross-check of 256 entities with GetComponent: `find: archetype bitset agrees with GetComponent`); `find(NpcCommon)` = 8 | live |

### Template values (0.2.0-dev.33.33; server 27410843, client 27410447)

What `GetTemplateComponent` answers, and when that is a template value at all.

- **A component's two parts [dis].** The registry's type table (`registry+8`, count `+0x10`, 0x100 B each, filled by S
  `0x620be0`): `+0` name, `+0x20` name hash, `+0x28` the type of the per-entity part or 0, `+0x30` the type of the
  template part or 0. A component marked `is_dynamic` (`DefaultInventory`, `Actor`, `CurrentTransform`) has the first
  alone; any other has the second, and the first too where a `Dynamic…` twin exists (`MiningNode`). **[rt]** 634 types on
  a dedicated server: 473 per entity only, 97 template only, 64 both.
- **The map at `registry+0x30` is not a map of template components.** S `0x6219d0` puts every type into it by its own
  name, whatever parts it has; `registry+0x88` has the `Dynamic…` names, and both give the same number t. **[dis]**
- **One bitset for both [dis].** An archetype's bits at `+0` say that the entity has component t, in either part. The
  template slots' columns are at `+0x584 + 2t` (u16), and the layout builder (S `0x607910`, the test at `0x607d3b`)
  makes one **only for a type with a template part**. For any other the column stays 0.
- **`GetTemplateComponent` doesn't look [dis].** S `0x653850` → `0x653770`: t from `registry+0x30`, the archetype's bit,
  then `*(chunk + column + row·8)`. For a type without a template part that is the chunk's own header: row 0 and 1 the
  links to the next and previous chunk (0 with one chunk), row 2 the row count and flags (`0x05c0004000000028` for 40
  rows), and from row 8 on the chunk's list of entities. **[rt]** 40 hazelnut and coffee bushes, `DefaultInventory` one
  step after the spawn: column 0 for all, 5 slots hold 0, 35 an unreadable pointer. Over the 2311 entities of a fresh
  world and every component each has: 4833 slots hold the template's own value; 19,014 belong to types without a
  template part, of which 2150 hold 0, 16,454 an unreadable and **410 a readable pointer to something else**.
- **The game's own condition [dis].** `RegisterTemplateInfo` (S `0x66aec0`, C `0x9d1fa0`) writes two lists into the
  `TemplateInfo` an entity's record names at `+0x28`: `+0x78` the per-entity values, `+0x88` the template values, each
  `{entries, u64 count}`, an entry 16 B `{u16 t, …, pointer +8}`. `CreateEntity` fills an entity's template slots from
  the second list alone (S `0x62858d`), at once, before the entity can be found. So an entity has a template value of t
  exactly when that list names t. Sigdb: `gamedata/tmplinfo.tpl_spans` 0x88, `tpl_span_shift` 4, the same on all eleven
  supported exes.
- **A slot nobody filled can exist.** A template that names only the `Dynamic…` half of a component with both has the bit
  and a column, and its entities keep what the chunk's memory held. None of the game's 12,454 templates does it, and no
  entity of the survey had one **[rt]**.
- **A component added to an entity that exists gets a wrong slot [dis].** Every change of an entity's archetype goes
  through S `0x673ad0` (C `0x9dac70`; its callers S `0x5ffe90`, `0x605b00`, `0x632f30`, `0x6898b0`, `0x6c5610`). It
  carries the slots of the components the entity had, and for a new one with a template part writes
  `list[t].pointer` (S `0x673db8`, C `0x9daf58`): the entry at **place t** of the template's list, not the entry that
  names t. The list has one entry for each component the template gives, so the slot then points at another component's
  value, or takes what lies behind the list. It happens to a component the template doesn't list, and to a listed one that was taken off the
  entity and put back. The game's own programs read that slot too. Not seen in a game; a mod that adds a component with
  a template part (`Aggro`, `Flying`, `Growth`) to a live entity would meet it.
- **What Kiln does.** kiln.world's `template_component` and `template_read` ask the template's list first and answer none
  without an entry; then the slot is taken as the game has it (kiln.creatures points one creature's slot at a copy of its
  own), if it can be read. A slot that holds the pointer from place t is the wrong one of the point above: they answer the
  list's own value for t instead. Before 0.2.0-dev.33.33 a caller got whatever the slot held, and copying it ended the server.
  Lab: `mods/tests/template-read-test`.

## Teleport

| What | Value | Where | Tag |
|---|---|---|---|
| component | `Teleport` hash `0x23384d40`, 80 B: target WorldTransform @0 (i64×3 32.32, quat @0x18, scale @0x28), targetEntityId @0x38, applied @0x48, searchBestSpawnPosition @0x49 | game `teleport` update `0x916a0`: `cmp byte [rbx+0x48],0` → kind-4 removal; `mov ebx,[rbx+0x38]` → `ReadOther(PlayerSpawnPoint)`; `cmp byte [rax+0x49],0` → ground search; `mov byte [rax+0x48],1` | static |
| move | 56-byte copy into CurrentTransform and LastTransform.transform, `inc byte [TeleportCount]` (`0x91cbf`), lastTeleportTime @+8 | same | static |
| program #701 needs | write `CurrentTransform, LastTransform, Teleport, TeleportCount` (desc `0x1344550`) | entities without all four keep a stuck Teleport | static |
| dead | `Actor` (`0x009e8b34`) `currentState` u64 `+0xBF8`, bit 7 = Dead | `death` program `0x89660` (desc `0x1340a40`): `or qword [rax+0xBF8],0x80` at `0x8981b`, `and …,~0x80` at `0x89754` | static |
| live | villager 1156: hop +3 m x → moved exactly in **2 steps**, TeleportCount 0→1; back home; FindGround from +3 m → landed on the floor (y 836.5 → 833.47, 5 steps); ToEntity next to villager 1157 (1.35 m off the aim point after the ground search); duplicate in flight refused; prop refused (no TeleportCount); counter ended at 6 after 6 moves | world-test | live |

## Live results (lab `world`, a copied world, 2818 entities)
- Registration: `kiln_world` #818 + 3 self-test programs #819-#821; the items service's `kiln_items` (SYSTEM, 4
  singletons, 7 other-write accessors, 2 events-out) through `register_program` as #822, and its own check
  `accessors verified against the world's component map` passed. Game log: `[ecss] Programs: 821` with the four kiln.world programs (vanilla 817), 822 with `kiln_items`.
- Self-test (`kiln/data/kiln.world/selftest`): `PASS each-mode slots (3678 entities match GetComponent, 0 differ)`,
  `PASS raw-mode … (2208 match, 0 differ)`, `PASS system program singleton + read_other (200 ok, 0 bad)`,
  `PASS queue_add`, `PASS queue_remove`, `PASS watchdog` (a forced Teleport on a prop that the engine never applies:
  kind-4 removal after 10 s, `TIMED_OUT`, component gone; 246 steps).
- `world-test: done, 24 passed, 0 failed` (three runs); `reload-test world-test 6` with a teleport in flight on each
  load: `0 leaked context(s)`.
- Idle cost, 5 min each, no requests (tick-stats.jsonl, minutes 2-5): with kiln.world step p50 0.82-0.91 ms, Kiln Pre
  p50 0.005-0.007 ms; without kiln-world.dll step p50 0.90-0.98 ms, Pre p50 0.006-0.007 ms: no measurable difference
  (one more Pre subscriber; the own program returns at once without work).

## Open questions
- A missing singleton: does the engine skip the program on 1285601 exactly as on 1269579 (entry flag 0x20)? The check
  is in place; no case was seen.
- Players: not testable without a client (see the client checklist in docs/kiln/services/world.md).


## Programs v2 (dev.20)

`EngineDesc.other_write` already reaches the real engine registration at descriptor offset `0xF0`; v2 keeps that
scheduler declaration and uses the tracked `items/WriteOther`, `items/JobTracker`, and `items/JobWriteFlag` symbols
already captured by `items.json` (see [items evidence](items.md), section 12). The helper checks the accessor belongs
to this callback's declared other-write list. It passes the real job's storage, tracker, and write flag.

The event-name resolver sets event-type bits. `IterBegin` copies the resolved queue vector into its input slots.
Input slots therefore follow event type-index order, including when the descriptor names them in reverse order.
Queue records pack at their reflected size, including 4-byte events. EMF and the managed program reader now use
that size without requiring an 8-byte multiple.

Managed server mods load on the first Pre, after scheduler finalization. `kiln.programs.json` therefore reserves real
access declarations at native `on_ready`; `EcsPrograms.Bind` only installs a callback into the reserved entry. An
unbind drains callbacks and leaves the entry inert, so hot reload never rebuilds an active scheduler plan.

The `dev20-wp14` dedicated lab used the stopped `world` lab's populated save and a reviewed runtime dependency
baseline (`56f9e14`), overlaid with current world/types/EMF DLLs and managed API. Observed results:

- EMF: `emf-probe done: 124 PASS, 0 FAIL`; tracked Health write `118 wanted 118`; spawn-time scale `1.750000`
  present on the first read; Start/StopGuardingEvent and packed TestEvent1 each emitted/read three times.
- Managed: `world-programs-test: done, 11 PASS, 0 FAIL`; both input types read three events; Health `118` read back;
  immediate spawn component; unregister/rebind of the reserved descriptor; hook removal stops callbacks.
- Both C# and EMF hooks: `100/100 = profiled 100` for before/after callbacks and the independent runner profiler.
- Existing probes: world `24 passed, 0 failed`; hooks `17 passed, 0 failed`; spawn phases `43`, `9`, and `5` PASS,
  each with `0 FAIL`. Eight reloads with a live program and system hook reported `0 leaked context(s)`.

Update hooks retain at most 64 distinct native trampolines for process lifetime. Only the callback lease retires.
The portable production helper is tested with one world's original update blocked during retire/rebind, including
freeing the old user record under ASan. The old invocation cannot call the new owner's after callback. This tests the
concurrent-world lifetime policy without claiming an actual joined-client/multiple-world run.

## Tracked writes (dev.27; server 26430253, exe `f0d824be…`; client 26430625, exe `5d9ef2f1…`)

How kiln.world v3 changes a component of any entity so that the game's save and replication see it
(`World.Write`, `World.Update`; docs/kiln/services/world.md). Tags: **[dis]** read in the disassembly of the exe
file at the address given, **[cap]** captured by sigdb, **[rt]** seen in the running lab, **[hyp]** not proven.

### The path
The same path kiln.items uses for water (docs/re/items.md section 12), made general: one system program of Kiln's,
`kiln_world_writes` (flags SYSTEM | HOST_ONLY), with the listed component types as its `other_write` list and
`impact::AttributeRegistry` as an optional read singleton. Per request, inside its update:
`ReadOther(storage, accessor, entity)` for the block, then `WriteOther(storage, JobTracker(job), accessor, entity,
JobWriteFlag(ctx))` for the same block, the copy, and for an attribute `AttrChanged(component, registry)`.

| What | Server | Client | Notes | Tag |
|---|---|---|---|---|
| `WriteOther` inner | `0x64e7c0` | (wrapper `0x9b2900`) | `(out, storage, tracker, u16* accessor, u32 entity, u8 flag)`. Returns the empty pair for a null accessor, entity 0, an entity that is not in the entity map (`storage+0x148`, bound check against `+0x158`) or one whose archetype lacks the type (layout bitset). So a stale entity id costs a lookup and nothing else. For a found block in the server world (`storage+8 == 0`) it calls the mark | [dis] |
| the mark | `0x66f170` | `0x9d3280` | `(storage, tracker, entity record, u16 type, u8 flag)`: replication when a peer is connected (`u16 storage+0x7bc2d0 != 0`) and the type's bit in `registry+0x190` is set, through `0x66f2c0`; the save when the entity is one the save tracks (below) and the type's bit in `registry+0x230` is set, through `0x66f360` | [dis] |
| `MarkWritten` | `0x66f040` | | what a program calls for its own write slots: the same two tests on the same two bitsets, the same two callees. A component type without the save bit is marked for the save by nobody, the game's own programs included | [dis] |
| replication bits | `registry+0x190`, one bit per component type index | same | `mov rdx,[r8+rax*8+0x190]; shr rdx,cl; test dl,1` in the mark; sigdb `world/registry.replicated` | [cap] both sides |
| save bits | `registry+0x230`, one bit per component type index | same | `mov rdx,[rax+rdx*8+0x230]` in the mark; sigdb `world/registry.saved` | [cap] both sides |
| which entities the save tracks | entity record `+4` id, `+0xC` u8, `+0xD` flags | | ids 1..1023 (players): only with flag 8; every other entity: when `+0xC != 0` or flag 8. `+0xC` is the template's `TemplateFamily` (server 27410843: `RegisterTemplateInfo` copies TemplateResource `+8` to TemplateInfo `+0x20`, `createEntity` that to the record, 0x628c04), so an entity of family `None` is never saved; what a tracked one needs besides: [spawn.md](spawn.md#persistence). Flag 8 is not decoded | [dis]; flag 8 [hyp] |

The two bitsets are captured from the mark itself (`@world/WriteMark.bits`, feature `world.component_bits`): one
match each on the server and on the client exe, the same two values. kiln.world reads the two bits at the world's
first live step (inside the world's setup the replication bits are not set yet: see the table below) and hands them
out with every answer (`Saved`, `Replicated`); for a type nobody listed, `World.WriteInfo` answers from a catalog of
every component type of the world's component map (the game's writers and sizes from the setup, both bits from the
first step) that kiln.world publishes whole, so no thread reads the live world's maps for it.

### Which entity a waiting request names
Entity ids are not all fresh: a player's entity is `slot + 1` (docs/re/players.md, `0x160ee0` **[dis]**), so the next
player in a slot gets the id of the one who left. kiln.world keeps three facts with each request:
- the server world it was made in (worlds are counted before `g_world` names a new one; a request of an earlier world
  is dropped, and `write_info` answers "not ready" until the new world's catalog, tagged with it, is published);
- its entity's generation: the entity's `SpawnTime` (8 bytes; the game gives one to the entities it spawns into the
  world, Kiln.Spawn to its own, docs/re/spawn.md), read at submit and compared through the write program's `SpawnTime`
  read accessor right before the write. Another value: the id names a new entity, and nothing is written. Entities
  loaded from the save have no `SpawnTime` **[rt]** (docs/re/spawn.md, Persistence), and neither had a watering can
  given into a chest with `Items.Give` in the lab (an item entity) **[rt]**; whether a player's entity has one is not known
  **[hyp]**. A request for an entity without one is taken only when it runs in the next update: behind a full update's
  share (512) it is answered DROPPED at once. Submits come from the tick thread between two steps
  (`KILN_ERR_WRONG_THREAD` otherwise), and the engine applies a step's structural changes at its end (the command
  buffers, **[dis]**), so a request that runs in the next update finds the entities the submitter saw;
- whether its entity lacked the component at an update while it waited (it then never runs).
What this does not cover: a hook callback (mod code inside a game function, mid-step) that submits for an entity
without a SpawnTime; its request runs in the same step's update or the next one, after that step's structural
changes. Only player ids are known to be handed out again, and a player's removal and the next player's spawn in the
slot are several states of the player record apart (4 removing entity, 5 removing, 0 free, 1 loading, 2 waiting for
the login, 3 spawn) **[dis]**, so for them the gap is many steps; for the others, no id handed out twice in one world
was seen (ids grow at every spawn in the lab) **[hyp]**.

### Where the write sits in the step
- The scheduler orders two programs whose access conflicts by registration order, and a program that declares
  `other_write` on a type conflicts with every program that reads or writes that type (FinalizePrograms' pairwise
  matrix, `.out/foundations/systems.md` section 1.4 **[dec]**). kiln.world registers its programs after the game's
  `RegisterAllPrograms` returned, so `kiln_world_writes` runs after every program of the game that touches one of
  its types: **its write is the last of the step for that type.** kiln.items' keep-full policy rests on the same
  rule and was measured: a can drained by the game 20 times was full again at the end of the same step 20 times
  (docs/kiln/services/items.md) **[rt]**.
- The marks go into the job's own tracker (`JobTracker(job)`), as for any program of the game, so the place in the
  step does not matter for the save or for replication: only for the value.
- **What the place does not decide** is the next step. The game's writers of the type run again then, see Kiln's
  value, and do what they do: add to it (a well's refill), clamp it, or write a value they derive from somewhere
  else. No static rule tells these apart, so kiln.world does not guess: it reads which of the game's programs write
  each listed type from the world's own program table (every descriptor's `write`, `write_opt`, `other_write`,
  `other_write_unser` and `all_write` lists; client-world programs, flag 0x1, left out; INIT programs, flag 0x8,
  counted apart) and, for a type with such writers, holds the answer one step and compares the bytes it wrote with
  what the component holds after the game's programs ran once more (`Kept`).

### Which component kinds are proven
| Kind | What is proven | How |
|---|---|---|
| No program of the game writes the type on the server | Kiln's write is the only one: the value stays until a mod changes it; no check is needed | the program table of the running build [rt]; the count is in the lab table below |
| Attributes with event-driven or incremental writers (`Fuel`) | the value stays (`Kept`), the game's formulas run after it, the game's own mirror program copies it for players in the next steps, a save and restart keep it | lab `dev27-world`, below [rt]; kiln.items' `fuel-test` before it |
| A type one of the game's programs derives every step (`NetworkFuel` from `Fuel` by `fuel_network`) | Kiln's write is written over in the next step and the answer says so (`Kept == false`): nothing is lost silently | lab, below [rt] |
| Every other type with writers of the game | the write lands last in its step and is marked; whether it stays is answered per write (`Kept`), not known beforehand | the rule above [dec]; per write [rt] |
| A type without the save bit | not saved, whatever the write | the mark [dis]; lab below |
| `Fuel` of a can a player character carries (in its backpack) | kept like any other: none of the 9 game writers writes it back on the server; `fuel_network` copies it to `NetworkFuel` | lab, a spawned `1_Player` with no client, below [rt] |
| A container a kiln.items water refill covers (`Items.Fuel.Refill`, `KeepFull`, a player's `Water` rule) | written back to its level one step later by Kiln's own `kiln_items` (`#823`, registered before `kiln_world_writes` `#831`, so it runs first in each step and refills in the step after the write); the answer names the refill (`WrittenOverBy`) | lab, below [rt]; native/services/items/items.cpp `run_fuel_jobs` [src] |
| Replication to a player's screen | not proven here: a lab has no client. The replication mark is taken on the same path as the game's own writes [dis] | guided checks `world-writes-test/world.tracked-water`, `world.tracked-water-rejoin` (and `-after`) |
| Replication transport | Corrected 2026-11 (dev.28 RE): [lab] tracked Fuel → NetworkFuel updates were decoded through the game's replication pipeline (10,004 live-byte comparisons, 0 differences). A byte-neutral tracked touch caused 40 re-snapshots on four fake peers; see [network.md](network.md), dev.28 replication. This establishes transport/re-queue behavior, not a rendered HUD check | dev.28 dossier, chapters 11/15; the original screen checks remain separate |

### What the save does with it (lab) **[rt]**
The save mark (`0x66f360`) works per entity: it compare-exchanges a stamp in the entity's slot of its chunk and puts
the entity on the tracker's list **[dis]**; the type only decides whether the mark is taken at all. In the lab:
- a tracked write of a save-tracked type on an entity a save had already written was there after a save and restart;
  a raw write of the same field on a twin entity was not (three kinds: `Fuel`, `UsedItem`, `ServerToggleState.state`);
- a type without the save bit (`ScaleComponent`) was back at its template's value after the restart, tracked or raw,
  also on an entity that a tracked write of another type had marked for the same save: the save record of that prop
  does not hold the component at all;
- the game writes a save-tracked component through a save record of its own, not as raw bytes:
  `ServerToggleState.lastChange`, written tracked together with `state`, read 0 after the restart while `state` was
  kept. Which fields a type's save record holds is the game's; kiln.world does not know it.

### Transform scale and the save
Lab **[rt]**, dev.28 fix round, server 26430253.
- A tracked write of `CurrentTransform.transform.scale` (+40, three float32) on a placed chest
  (`Prop_Decoration_T1_Storage_24_Magic`, a player base's prop) answered `Written`, kept one step later, `SaveTracked`
  true; after the shutdown save and a restart the chest stood at 1, 1, 1 again (dev.28 13b labs, and the fix round's
  boot 2 below, where Kiln's own log shows the game's value before Kiln sets it again: `(1, 1, 1) -> (1.25, 0.75, 1.5)`).
- The save file says why: `world0.ksd` (SV2C container, zstd blocks) before and after that write holds the three floats
  nowhere, neither as float32 nor as float16, in any block. The `base00` block (the player base) is byte-identical
  before and after; `entity_chunk00` changed only where the run's other writes (Fuel) went. The entity records seen in
  `entity_chunk00` are template + float32 position + a packed rotation, with no scale field. So the save's record of a
  placed prop has no transform scale, whatever the write tracking marks: the loaded prop takes its template's.
- Kiln keeps the scale beside the save instead (kiln.saves' entity attachments, bundle `entity/kiln:world`) and sets it
  again through the same tracked write when the loaded entity is matched: world loaded 12:28:35.510 (step 260),
  matched 12:28:36.378, set again 12:28:36.576 (`world-writes-test`: `PASS world.scale-persist`, then `PASS
  world.scale-forgotten` after a restore and a third start). Putting the scale into the game's own record would need a
  hook in the base/entity serializer and its loader plus a format the game does not know: large, and broken by any
  change of the format.

### Lab results (lab `dev27-world`, the standard save with a base, no player; server 26430253) **[rt]**
`mods/tests/world-writes-test`, built with Kiln.Sdk (its manifest lists `NetworkFuel`, `UsedItem`,
`ServerToggleState` and the made-up `NoSuchComponentKiln`; the build added `Fuel` and `ScaleComponent` from the
typed calls). Three boots: 27 PASS, 9 PASS, 11 PASS, 0 FAIL.
```
program kiln_world_writes: the world has no component 'NoSuchComponentKiln'; registered without it
program kiln_world_writes registered as #830 (T0 R0 W0 S1 OT0 O5 EI0 EO0, iterator 56 bytes, flags 0x14)
tracked writes: program kiln_world_writes runs in world 0x…, 5 accessor(s) verified against the component map, attribute formulas on
PASS the build's answer for every component type: 687 types, 404 that no game program writes, 40 tracked for the save, 88 tracked for replication (components.tsv)
   (the review-fix run of the same lab, logs/lab-rf-boot1: 91 for replication; the three listed types below were read too early, see the next list)
PASS a type that is not listed: NotDeclared: Stamina of 2542: no loaded mod lists Stamina under "writes" in its kiln.mod.json: add "writes": ["Stamina"] (…) and restart the server; …
PASS World.Update<Ecs.Fuel> 0 -> 1234: Written: Fuel of 2542 (9 game writers, kept, marked for the save); in 2 steps
PASS the game's own fuel_network program picked the write up: NetworkFuel 1234
PASS the game's formulas ran after the write: 999999 asked, 6400 held (the result says 6400)
PASS a change that throws writes nothing: Faulted: Fuel of 2542: the change threw InvalidOperationException: on purpose; the component is as it was
PASS ComponentWrittenEvent for each write that changed bytes, none for the unchanged or refused ones: 4 event(s)
INFO NetworkFuel (the game copies it from Fuel) written to 77: Written: NetworkFuel of 2542 (4 game writers, written over by the game one step later, a type the save does not track); three steps later it reads 2000
PASS a type with no game writer answers one step later, no check needed: Written: ScaleComponent of 1026 (a type the save does not track); in 1 step(s)
-- boot 2 (entities a save has written; props found again by where they stand: entity ids are handed out anew at every start)
PASS Fuel on containers a save has written: can 4321 (tracked: Written: Fuel of 1028 (9 game writers, kept, marked for the save)), control 3000 (raw)
PASS UsedItem (no game writer, tracked for the save): 1032 tracked (Written: UsedItem of 1032 (marked for the save)), 1044 raw; and a raw ScaleComponent 1.75 on 1032
PASS ScaleComponent (no game writer, not tracked for the save): 1053 tracked 1.25 (…), 1061 raw 1.5
PASS ServerToggleState.state (the game writes the type too, tracked for the save): 1175 tracked to 0 (Written: ServerToggleState of 1175 (28 game writers, kept, marked for the save)), 1177 raw to 0; and lastChange of 1175 tracked to 12345
-- boot 3
PASS Fuel kept the tracked write across the save and restart: 4321 (written 4321)
PASS the raw Fuel control was lost: the save skipped the untracked write: 1000 (raw 3000, saved before it 1000)
PASS UsedItem kept the tracked write across the save and restart: 1032 0x8ec15337 (written 0x8ec15337, before 0xf1147751)
PASS the raw UsedItem control was lost: 1044 0x0cc076a8 (raw 0x8ec15337, saved before it 0x0cc076a8)
INFO the raw ScaleComponent 1.75 on 1032, the prop the tracked UsedItem write marked for the save, reads 1 (before 1)
PASS ScaleComponent, which the save does not track, was not kept either way: tracked 1.25 reads 1 (before 1), raw 1.5 reads 1 (before 1)
PASS ServerToggleState.state kept the tracked write across the save and restart: 1175 0 (written 0, before 1)
PASS the raw ServerToggleState control was lost: 1177 1 (raw 0, saved before it 1)
INFO ServerToggleState.lastChange, written tracked with the same component: reads 0 (written 12345, before 0): the game's save record of the type does not carry this field
```
- **The table** (`components.tsv`, written by the test from `World.WriteInfo` for each of the 687 component types;
  not committed, it is read from the game): 404 types have no writer among the game's server programs, 283 have one
  or more; 40 are tracked for the save (6 of them without a game writer: `DoNotSave`, `LogicGraphComponent`,
  `PerkContainer`, `SpawnTime`, `TeleportZoneConnection`, `UsedItem`), 91 for replication (the `Network*` and
  `Client*` mirrors, transforms, inventories, item state, `ScaleComponent`, `UsedItem`); 20 for both; 63 are
  attributes. The first run said 88 and 19: kiln.world then read a listed type's bits inside the world's setup, where
  the game has not set the replication bits yet (every type reads "no" there), and the three listed types that the
  historical catalog reported with the bit (`NetworkFuel`, `ScaleComponent`, `UsedItem`) came out "no". Since the review fixes the bits are read at the
  world's first live step; the other 684 types read the same at both times **[rt]**, placing initialization between
  `RegisterAllPrograms` and the first step in those observations.
  **Corrected 2026-11 (dev.28 RE, server 26430253 `f0d824be…`, client 26430625 `5d9ef2f1…`) [static] [lab]:**
  the direct registry census in dossier chapter 11 finds **98 replication-bit components and UsedItem is not among
  them**. UsedItem still travels on the client channel through the entity's network row; without another tracked
  carrier moving the entity version it can remain stale. The older 91-type World.WriteInfo census/log is retained
  as historical evidence, not a current bit-membership authority; the packet does not reconcile that census with
  the newer registry count. See [network.md](network.md), Channel sets, tracked writes and wire format.
- `Fuel` is not tracked for replication, and `fuel_network` copies it every step into `NetworkFuel`, which is: so a
  player's game gets the value through the derived component. A clear replication bit therefore does not say
  "players never see it" **[rt for the bits; the route is what fuel_network does, not proven on a screen]**.
- Host tests (no game): `native/services/world/tests/run.sh`: boot declarations 26 checks, program boundaries 26
  checks (the write program is registered without the names a world lacks), tracked writes 174 checks since the review fixes
  (every status, the check one step later, the queue and its limits, world identity, the watch over waiting requests'
  entities, the delivery, the watchdog, the catalog, a consumer compiled against the dev.26 header, the layout of
  every field in `tests/abi.json`, the shared boundaries in `tests/parity.json`). The review-fix lab run
  (`dev27-world`, a new lab on the standard save, three boots) gave 27, 9 and 11 PASS, 0 FAIL, the lines above with
  91 for replication. The confirm-review run (same lab, new) gave 29, 9 and 11 PASS, 0 FAIL, among them:
  ```
  tracked writes: program kiln_world_writes runs in world 0x…, 5 accessor(s) verified against the component map, attribute formulas on, generations (SpawnTime) on
  INFO generations: chest 1026 has a SpawnTime: False; can 2542: False
  PASS 513 writes in one step to an entity without a SpawnTime: 512 ran (Unchanged, in 1 step(s)), the 513th was not kept waiting: Dropped: ScaleComponent of 1026: entity 1026 has no SpawnTime, …
  PASS an entity with a SpawnTime (2083, ServerToggleState) waited behind a full step and its generation still matched right before the write: Unchanged: ServerToggleState of 2083 (28 game writers, marked for the save); in 2 step(s)
  ```

### A carried can, and the first real-game try (13 Nov 2026) **[rt]**
In the owner's hosting game (test build 6) `world.tracked-water` answered, three times, `Unchanged` for the fill and
`Written: Fuel of <can> (9 game writers, written over by the game one step later, marked for the save)` for the write
to half. The game did not write it back: the owner's Creative menu entry had applied Kiln's `creative` rule set to the
player (kiln.log 15:01:31, `kiln.rules: applied #1 kiln 'creative' ... "water": { "chargesPerSecond": "Infinity" }`,
`refill 1: entity 1 (its inventories) item 0x00000000, keep full`; ended 15:14:08, after both failing runs; the
13:24 run of the earlier session ran after the same entry at 13:22). Kiln.Rules' `Water` rule
(`managed/services/Kiln.Rules/RulesRuntime.cs`, `Water`) calls `Items.Fuel.Refill(player, FuelRefill.Full)`, and
kiln.items' program refills every can in the player's inventories every step (`run_fuel_jobs`). The old answer said
"by the game" for any write that did not hold. Lab `dev27-carriedwrite` (standard save, no client), a spawned
`1_Player` with a can given into its backpack, the unfixed build:
```
PASS carried, no refill: none of the game's 9 Fuel writers wrote the carried can back: fill Written: Fuel of 2554 (9 game writers, kept, marked for the save); half Written: Fuel of 2554 (9 game writers, kept, marked for the save); three steps later Fuel 3200, NetworkFuel 3200
refill 4: entity 2544 (its inventories) item 0x00000000, keep full (owner 52)
INFO carried, refill on: fill Unchanged: Fuel of 2554 (9 game writers, marked for the save); half Written: Fuel of 2554 (9 game writers, written over by the game one step later, marked for the save); three steps later Fuel 6400; the refill's own reports for the can: [3200->6400]
PASS carried, the refill ended: the write is kept again: Written: Fuel of 2554 (9 game writers, kept, marked for the save); three steps later Fuel 1600
```
The owner's two answers, word for word, with the refill on; the write kept with it off. Since the fix the answer names
the refill (`WrittenOverBy`); the same lab, rebuilt, three boots 35, 9 and 11 PASS, 0 FAIL:
```
PASS carried, refill on: the answer names the refill that wrote over it: WrittenOverBy "kiln.items' water refill 4 (keep full) of the inventories of 2544, set by world-writes-test"
```
What a lab cannot show: that a real
client's character behaves as the spawned one (client prediction of inventory moves, `inventory_actions` flags
`0x200`, docs/re/player-state.md) and what the player's screen shows: the guided checks, run with Creative off.

### Still open
- A player's screen: whether and when a tracked write shows there. Guided checks, above (run them with no water
  rule on the player: the checks now refuse to start while one is). The dev.28 replication work establishes the
  decoded transport, not these screen checks.
- A client host: the write program is HOST_ONLY in the server world of a hosting game, as kiln.items' is: HOST_ONLY
  selects the hosted server world, not its presentation world. dev.28 observed hosted server programs on workers;
  the pin/affinity rule below determines a particular program's thread, so `World.Update`'s callback may run on a
  game worker thread. A direct `World.Update` hosted acceptance check is not established by that census.
- Which fields each type's save record holds (seen: `ServerToggleState` keeps `state`, not `lastChange`).
- The conflict rule of `0x645470` was re-read in 0.2.0-dev.32.3 on both builds (section "other_write_unser, all_read and
  all_write"): `other_write` and `other_write_unser` order against every read and write of the type, `read_opt` counts
  as a read.


## Scheduler and threads (dev.28; server 26430253 / client 26430625)

Builds: S `f0d824be…`, C `5d9ef2f1…`; old server O `d7baa768…` (svn 1273043) only where stated.
Source: dev.28 dossier, chapters 06a/14; systems VERIFY confirmed the scheduler, with the live-call/index corrections
above. `[seen]` below is coordinator-run real-client evidence, not a new run for these notes.

### Live dispatch [static] [lab]

| Role / signature | Server RVA | Client RVA |
|---|---|---|
| `SimStep(Storage*, bool ticked)` | `0x6c8f10` | `0xa2c660` |
| `RunInitPrograms(Storage*)` | `0x648dd0` | `0x9acf40` |
| `bool StepPrograms(Storage*, u32* nextProgram)` | `0x649ce0` | `0x9ade50` |
| `void ProgramRunner(Storage*, Slice*, u32 index, u32 workerArea)` | `0x64ac00` | `0x9aed70` |
| `void SliceTaskFn(Task*)` | `0x68ad50` | `0x9eebb0` |
| Dead `RunPrograms` / `RunSlice` | `0x64b260` / `0x64a5b0` | `0x9af3d0` / `0x9ae720` |

SimStep sets byte `storage+0x518=1` at S `0x6c8f49` / C `0xa2c699`, selecting the stepper rather than the old
runner path. Dead RunSlice recorded zero calls in dedicated and hosted probes. INIT programs also reach the live
ProgramRunner and `entry+0x28` (e.g. 41 `init_spawn_time` slices in the dedicated census). [static] [lab] [seen]

`R=*(Storage+0)=world+0x928`; table `R+0x745a28=world+0x746350`, u16 count `R+0xe16628=world+0xe16f50`.
Entry `+0x28` is fetched anew per slice. Slice is 0x38 B: entry pointer `+0x10`, archetype layout `+0x18` (the archetype
object, bitset at +0, the same object as an entity record's `world/entity.layout`; ProgramRunner passes it to the column
setup S `0x629570` / C `0x98d6e0`), archetype group `+0x20`, first/end rows u32 `+0x28/+0x2c` (end - first = the job's
count). ProgramRunner's rdx is this record, and the update call reads `[[rdi+0x10]+0x28]` from it (S `0x64b169`), so the
update runs inside the runner call of its own record: kiln.world's `world.slice_record` (sigdb
`@world/ProgramRunner.slice` / `.layout`, dev.29) keeps rdx for WhenArchetype with a typed link around the runner: the
record is set for exactly the one continuation call (the single update call at F+0x571, the return at F+0x5b6) and the
outer value is restored when it returns, is skipped by a later hook or unwinds (Windows `__finally`), so it never
outlives the runner call it came from; a trampoline takes it once. [static] Job J: Storage `+0`, command buffer `+8`, entity list `+0x830` (16 B/entry), count `+0x838`.
Task: Storage `+0`, slices `+8`, slice index u32 `+0x10`, worker value u32 `+0x14`. [static] [lab]

### World stop and the world's jobs [static]

Each world has its own TaskQueue at `world+0xe17960` (`world.jobs`), made in WorldCreate's constructor (C `0x983a5b`).
StepPrograms waits for the whole queue before its only return whenever it ran slices as tasks (`WaitTaskGroup` at
S `0x64a516` / C `0x9ae686`); RunInitPrograms and the serial path run ProgramRunner inline. So no program slice of a world
outlives the StepPrograms call that ran it, on every kind. WorldDestroy does not wait: after its teardown has begun it
hands the queue to the release (S `0x5d6510` / C `0x8eb7d0`), which only checks idleness and logs `[task] TaskQueue '%s'
is not idle during destroy!`. A world is destroyed on the thread that steps it (GameServer thread; main thread for the
client world). WaitWorldJobs (`mov rcx,[world+0xe17960]; jmp WaitTaskGroup`) is called by the game only at the end of the
GameServer update; the core calls it on the server and (since 0.2.0-dev.29) the client world before their STOPPING
(capability rows `world.stop_drain.*`). Listings: out/06a-program-wraps/client-static/r8.

### Parallel selection and affinity [static] [lab] [seen]

StepPrograms S `0x649d02` / C `0x9ade72` selects by byte `storage+8`:
- kind 0 (server): parallel iff **u16 `storage+0x7ddc0a != 0`**;
- kind 1 (prediction): serial;
- kind 2 (client): always the task path, regardless of the player mask.

Corrected 2026-11: `+0x7ddc0a` is the **live-player mask**, not a worker count or a host-only switch. Set at
S `0x625730` in creation `0x623ce0` for ids 1..1023 using `(id-1) mod 16`; cleared for player ids 1..16 at
S `0x63edd8` in destruction `0x63e8a0`. The removed-player mask is `storage+0x7ddc08`. [static]

In parallel mode, flag `0x400` (PINNED), or `0x4` (SYSTEM) / `0x200` (CHUNKED) with byte
`storage+0x3d17f8 != 0`, receives affinity mask 1 (world thread), S `0x64a2f2..0x64a327`. The byte is copied from
world config `+0x23` at S `0x62d8cc`. It was 1 in the dedicated, hosted server and client worlds. [static] [lab] [seen]

An empty dedicated server ran on one thread. With a **real player** (session 5), mask `0x0001`, 265–270 of about 430
active programs ran off the world thread across seven threads; zero bad iterator indices. After leaving, one thread
again. Forced-mask tests separately reproduced the split, and managed GameSystems.Hook callbacks ran on six workers.
Hosted session 2 showed the same split; its `impact_simulation` stayed on GameServer because it is CHUNKED and pinned
by this configuration. Different non-conflicting programs and slices can execute concurrently. [lab] [seen]

`entry+0x28` swaps in the world's Pre covered 634 updates, restored 634/634, and Replace skipped the original for
600 slices; no trampoline calls after restoration. An inline detour on an update affects **every world** using that
function; a table swap is per-world. Swaps hide the original update identity from pointer-based profilers/switches
(kiln.types and native SET), so they are not transparent to such consumers. No arbitrary mid-step swap is proved.
Pre is after the previous tasks have been waited for. [lab] [static]; design details stay in chapter 06a.

### Client and prediction registration [static] [seen]

Client setup C `0x3a60b0` (caller `0x84d681`) calls attribute registration `0x124afe0`, then
RegisterAllPrograms `0x4acf80` at `0x3a85a5`. Hosted server setup C `0x49be10` / S `0x233ee0` calls it at
C `0x4a0126` / S `0x2381f6`. RegisterProgram C `0x9e2e40` / S `0x67ede0` is shared by the worlds. No
RegisterAllPrograms call exists for kind 1: prediction uses the **client world's table**, not the hosted server's.
This table ownership was observed in both hosted session 2 and joined session 4.

The two state bytes of the table (client exe `5d9ef2f1…`, read for the owner's 29.18 client, where Kiln refused every
client world): FinalizePrograms C `0xa25c50` returns while `world+0` is set (`0xa25c66`) or while `world+0xE17958` is
**clear** (`0xa25c7e`), and sets `world+0` at its end (`0xa25f97`); its only callers are the world's step functions
(C `0x9d545a`, `0x9d5a35`). createWorld C `0x983140` copies `world+0xE17958` from its config `+0x43` (`0x98320d`). The
client world's config sets it: `mov dword [rbp+0x40],0x1000000` (`0x84d05d`, kind byte 2 at `0x84d06e`, createWorld at
`0x84d076`). The server world's clears it (`0xe53bc6`), and its GameServer sets it later through the setter C
`0xa00dd0`, whose only caller is `0xe61339` (on GameServer+0x1d0, the server world). Client setup `0x3a60b0` runs at
`0x84d681` in the same function as the client world's createWorld, with no step in between. So in every client world's
RegisterAllPrograms the may-finalize byte is 1 and `world+0` is 0, and only `world+0` says that a client table is closed.
0.2.0-dev.29 to 29.18 refused a client world when either byte was set, so they never registered a client program
(`client world 0x… is already finalizing its programs`). The server world keeps both checks. [static] [seen]

Server kind 0 selects programs without flag `0x1`; client kind 2 selects flag `0x1`; prediction excludes `0x1`,
`0x10` and engine bit `0x40`. A test SYSTEM program with flags `0x5` ran in the client world on its main thread,
including after reload and on a joined client (systems VERIFY claim 21 was initially unverified, then settled by
these sessions). Prediction ran 205 distinct eligible programs, all main-thread, zero bad indices; no
`impact_simulation`. The client world had 35–36 ordinary entity programs on workers. All 108 vanilla RegisterNative
calls occur in server setup; joined clients logged none. [static] [seen]

### Capacity, identity and signature anchors [static] [lab]

The **engine** inline table holds 896 entries, not 64: u16 count `+0xe16f50`, stride `0x1f28`, 1-based id `+8`.
FinalizePrograms S `0x6c2500` / C `0xa25c50` builds **0x70-byte = 896-bit dependency rows** (multiply at
S `0x6c27af`). Descriptor flag `0x2` at `+0x180` returns true without insertion; inspect the resulting count/entry.
Registration is before finalization. The dev.28 baseline had 817 game entries; one full deployment added 13
Kiln/compat entries, total 830/896. Its 19 free Kiln slots (32 total) and 66 engine slots were configuration-specific.
Kiln's 32-program / 8-per-file quotas are separate source guards, not engine storage limits. Caps VERIFY claims 8–10
confirmed. Full catalog/access lists stay in chapters 06a/17.4.

The static catalog's E8-only scan misses tail-registered `client_event_tracking`: S `0x249d1b` / C `0x4b133b`,
client update `0x481200` (server null). Include that registration when counting 817 total / 197 client programs.
Old server comparison: names unchanged, 72 registration positions and seven access/flag contracts changed; numeric
positions are not stable identities. [static]

Scratch names: `world/StepPrograms`, `world/storage.players_mask`, `world/RunInitPrograms`, `world/SliceTaskFn`,
`@caps/ProgramDependency` (capture-only dependency-stride probe). Current S/C patterns resolve uniquely with equal constants. The
StepPrograms/player-mask prologue does **not** resolve on old server O; INIT/task anchors do. These are dossier
signatures, not new production sigdb entries.

### Weather sampling ABI (dev.28 correction) [static]

`weather/SampleAt`: S `0xa21940`, C `0xaaa4d0`, O `0xa16cc0`:
`WeatherSample* f(WeatherSample* out, const WeatherSystem*, const WorldTransform*, int64_t now)`.
Output is **four floats** at `+0/+4/+8/+0xc`, returned in RAX; argument 4 is a **64-bit time value in R9**, not a
Time pointer. The four are the weights {clear, rain, snow, blizzard}, adding up to 1 ([wind.md](wind.md)). Systems VERIFY refuted the earlier prototype; chapter 06b now carries this correction. It is the eighth
call in `fuel_setup` (S `0xf73e0`, C `0x3378e0`), fed by GetGameTime. `@weather/SampleAt.site` uniquely captures the
callee on all three builds. No arbitrary-thread call or runtime weather-sampling proof was established here.
Other current helper prototypes and Win64 lane/return-buffer evidence are in [hooks.md](hooks.md).

## The change recorder for untracked components (server 26430253, client 26430625) [static]

Kiln's compare-exchange writes from task threads (docs/kiln/services/world.md, "World writes from task threads") do
not call the engine's ECS change recorder. This is why, from static disassembly of read-only copies of both exact
builds. The recorder is `ecsWriteLayout.changeTrackerRva` in sigdb/engine: server `0x66F170`, client `0x9D3280`; its
first 33 bytes are the profile's `changeTrackerBytes`, and the two bodies are instruction for instruction the same.
Arguments (Win64): rcx the entity manager, rdx the tracking context, r8 the entity record, r9w the component's
registration index.

```
mov  r10, [r8+0x20]                 ; the entity's layout record
mov  r9d, [r8+0x30]                 ; its row
movzx eax, word [r10+0x14]          ; rbx = r10 + eax + row*16 (a per-row descriptor)
cmp  byte [rcx+8], 0                ; jne -> skip A
cmp  word [rcx+0x7bc2d0], 0         ; je  -> skip A
mov  r8, [rcx]                      ; the registry owner
test bit index of [r8 + 0x190 + (index/64)*8]   ; tracking bit A (changeTrackerRegistryAOffset 400)
je   skip A                         ; clear: no call (set: call S 0x66F2C0, the save-tracking queue)
skip A:
mov  eax, [rbx+4] ; movzx ecx, byte [rbx+0xd] ; cmp byte [rbx+0xc], 0   ; reads only
test bit index of [registry + 0x230 + (index/64)*8]   ; tracking bit B (changeTrackerRegistryBOffset 560)
je   return                         ; clear: no call (set: call S 0x66F360, the replication-tracking queue)
```

With both bits clear the recorder reads the manager (`+0x8`, `+0x7bc2d0`, its registry pointer), the registry's two bit
words for the index, the entity's layout record and row and one 16-byte row descriptor; writes only its own stack frame;
has no `lock`-prefixed instruction and no call on that path; uses no `gs:` or `fs:` state. It records nothing.

The tracked paths are different: S `0x66F2C0` claims a per-component stamp with `lock cmpxchg` and appends to a growable
buffer (S `0x6B7C70`) whose grow callback is called through a pointer (`call [rcx+0x18]`, an allocator), then
`lock inc`/`lock dec` on a counter; S `0x66F360` follows the same pattern into the queue code at S `0x650C50`. That is
one more reason the write policy refuses tracked components.

What Kiln relies on: for the components the policy admits (both bits clear), calling the recorder has no effect on these
two builds, so the write path leaves it out and no engine code runs inside Kiln's hold. The live check inside the hold
reads exactly the two words the recorder tests, at the profile's offsets `0x190` and `0x230` (the host test checks the
profiles name them, and that setting either bit after the policy was cached refuses the write with nothing written).
A new game build needs the recorder's body and both offsets re-checked; until it has an exact profile, every write is
unavailable.

## A mod's client-world program and wraps, checked for their first real use (0.2.0-dev.29.18; client 26430625)

Client exe `5d9ef2f1…` (Steam 26430625, svn 1287369). Static reads with capstone over the PE image, except where
marked. Asked for by the Holster Hotkey rework (a client-world program that moves the local player's weapon visual by
writing its `SlotAttachment`, and a server wrap of `equipment_visuals`). **[seen]** = the owner's own Kiln
0.2.0-dev.29.17 client logs of 2026-11-18 (a hosted world) and the dev.28 client sessions' censuses.

### The path resolves and is called for the client world
- sigdb offline (`tools/sigport/sigdb_check.py sigdb/symbols/client.json`, composed client.d): 1646 names resolve, one
  `@` capture probe does not (`@net.session_kick_command`, feature `net.disconnect`, off on this build as before); every
  world feature is on (`world.programs`, `.names`, `.queue`, `.write`, `.read_other`, `.entities`, `.find`,
  `.systems`, `.slice_record`, `world.lifecycle`, `client.local_player`, `types.systems`, `tick.wait_jobs`).
  `world/RegisterAllPrograms` 0x4acf80, `RegisterProgram` 0x9e2e40, `IterBegin` 0x9c7b80, `IterNext` 0x9c2780,
  `CurrentEntityId` 0x9bf9e0, `MarkWritten` 0x9d3150, `ReadOther` 0x9b2b50, `types/ProgramRunner` 0x9aed70,
  `world/StepPrograms` 0x9ade50, `WaitWorldJobs` 0xa2d7d0. **[static]**
- `RegisterAllPrograms` 0x4acf80 has two callers: client setup 0x3a60b0 (at 0x3a85a5) and hosted server setup 0x49be10
  (at 0x4a0126); it holds 816 of the 817 `RegisterProgram` calls (the 817th is `client_event_tracking`'s tail call).
  **[static]** The owner's client hooked it (`raw link "world/RegisterAllPrograms" on rva 0x4acf80`) and it ran for the
  client world (`RegisterAllPrograms for a world of kind 2: not the server world; no Kiln programs there`: no mod
  declared a client program), and the rows `world.programs.client` and `systems.wraps.client` were available with
  `world.stop_drain.client`. **[seen]**
- The storage kind byte is `storage+8` (0 server, 1 prediction, 2 client): the game's own world label switch reads the
  same byte and prints `s`, `p`, `c` (processMessage 0x9c69b0 at 0x9c69fa, createEntityWithId 0x987e50). **[static]**

### When it runs, against the game's programs
- `StepPrograms` 0x9ade50 builds the step's program set per storage kind from each table entry's flags (`entry+0x20`
  = the descriptor's `+0x180`, +2 when registered disabled: RegisterProgram 0x9e304c..0x9e3068): it skips
  INIT (0x8), disabled (0x2) and skipped (0x20) entries; kind 1 also skips 0x40; kind 0 takes entries without 0x1,
  kind 1 entries without 0x1 and 0x10, kind 2 entries with 0x1; a non-SYSTEM entry also needs a matching archetype
  group in that storage (`word [storage + (id-1)*24 + 0x3cc40c] > 0`). **[static]**
- So a mod's client program (registered after `RegisterAllPrograms` returned, flag 0x1 + SYSTEM or the declared flags)
  runs in every client step, and two programs whose access conflicts run in registration order (section "Where the
  write sits in the step"). A program that writes `SlotAttachment` conflicts with `slot_attachment` (flags 0x201,
  write `SlotAttachment`, `RenderTransform`) and `slot_attachment_init` (0x9): **it runs after them**. Its write is what
  `slot_attachment` reads (and turns into `RenderTransform`) in the **next** client step: one step late on a change,
  and a new visual entity is drawn with its template's pose for its first step. **[static]** (the first-step look:
  **[inf]**, from the order)
- In the same step and before the game: a client-world wrap `Before`/`BeforeEach` on `slot_attachment` (and
  `slot_attachment_init` for an entity's first step) runs in that program's slot before its update. Its view has only
  that program's lists (`SlotAttachment`, `RenderTransform`, `ScaleComponent`; other-read
  `AnimationGraphSlotComponent`, `DespawnLink`, `RenderTeleportCount`), so it cannot tell weapons apart by
  `ModelResource`; a mod's own program can (and caches its answer per entity for a wrap). **[static]**
- The owner's client stepped its client world at 19.2 steps/s (its clock 60/s, interval p50 48.8 ms) and the
  prediction storage at 72.6/s while hosting (tick-stats.jsonl, 13:40:30). A client program runs once per client
  step, as `slot_attachment` does. **[seen]**

### A client program's `RenderTransform` write is not drawn (0.2.0-dev.33.22, client 27410447) [static] [seen]
Kiln#370 (Maskinen): guided check `programs.client-visual` wrote a placed barrel's `RenderTransform` 1 m up and the barrel
stayed where it stood. Why, from the client's program catalog (`sigdb/programs/client/189a2b13….json`) and the exe:
- **What draws from `RenderTransform`.** `static_render_model` (flags 0x9, INIT: once per entity as it enters the query;
  entities with none of `ClientToggleState`, `Hide`, `HighlightColor`, `ModelDynamic`, `Transparency`) and
  `dynamic_render_model` (0x601) make the model at the entity's `RenderTransform` (docs/re/client-render.md). After that
  one program moves a made model: `move_model` (0x601; read `ModelComponent`, `RenderTransform`, opt
  `RenderTeleportCount`; sys_write `RenderScene`; **without `StaticTransform`**), through the render scene's
  set-instance-transforms (character-editor-body.md 3.1). **[static]**
- **What writes it every step.** `render_transform` (`CurrentTransform` to `RenderTransform`; without
  `PlayerBuildingSpark`, `RenderTeleportCount`, `SlotAttachment`, `StaticTransform`), `render_transform_with_teleport`,
  `render_transform_player_building_spark`, `lerp_render_transform`, `client_entity_attachment`, `slot_attachment`, and
  the effect programs `dissolve`, `wiggle`, `energy_rotation`, `health_based_scale`, `upgrade_animation`. **[static]**
- **The order.** The exe's `world/RegisterProgram` call sites in address order (tools/typegen/catalog.py's scan, not
  sorted by name; 758 of the 817 sites are one run at 0x4b3c26..0x4b747c, the rest elsewhere), 0-based:
  `render_transform_init` 550, `render_transform` 551, `render_transform_with_teleport` 554, `lerp_render_transform` 556,
  `client_entity_attachment` 608, `slot_attachment` 609, `local_visual_equipment_hide` 626, `render_equipment_models_ag2`
  627, `static_render_model` 632, `dynamic_render_model` 633, `move_model` 634. The 1-based numbers in
  docs/re/player-state.md for 27234833 (627, 628, 633, 634) agree. Conflicting programs run in registration order and a
  mod's client program registers after the game's (above), so in each step the game's writer runs, then `move_model`,
  then the mod's write; the next step's writer replaces that write before `move_model` reads it. **[static]**
- **So** a client program's `RenderTransform` write reaches no drawn model: on an entity with `StaticTransform` nothing
  moves the model after it is made, and on any other the game's writer replaces the value first. A creature is no better
  target than the barrel. **[static]** (not run on a moving entity)
- **Seen.** Client 27410447, 0.2.0-dev.33.22, a hosted world, `Prop_Deco_Steppeprops_Barrel_01`: the fixture's writes
  landed, 3 a run, each 1 m up from the one before, and the barrel was drawn where it stood. **[seen]** Three is what the
  fixture writes when nothing resets the value between steps: it writes the value it read + 1 m while that is within 2 m
  of the target, so +1, +2, +3, then stops. With `render_transform` on the barrel it would have written in every step. So
  no game program rewrote that barrel's `RenderTransform`, which fits `StaticTransform` (or a draw `move_model` does not
  reach). The template's components were not read. **[inf]**
- **What a client program can move.** An input that a game program turns into `RenderTransform` before `move_model` in
  the next step: `SlotAttachment` (`slot_attachment` 609, before `move_model` 634; "When it runs" above). Not run in a
  game. `slot_attachment` also writes `SlotAttachment`, and what it writes there was not read. **[static]** **[open]**
- A client-world wrap's stage runs in the game program's own slot: an After on `render_transform` writes before
  `move_model` in the same step (kiln.visuals' drawn body size does this). **[static]**

### What a client program can reach on an entity it did not create
- Replicated entities keep the **server's ids** in a client's world. ProcessClientMessage 0x9db7f0, create case: the
  header's `u32 entity` (`msg+8`) goes to `r14`, is looked up in the client storage's entity map (`storage+0x170` keys,
  `+0x188` records) and is passed as the id to `createEntityWithId` 0x987e50 (call at 0x9dbcb8; `[rbp+0x8c8]` set at
  0x9dba59); the header's `u32 parent` (`msg+0xC`) and GUID (`msg+0x10`) go with it. A host's own client gets its
  entities through the same pipeline (machine 0, docs/re/network.md). So the server's id of a player's character names
  the same character in every client's world, and that character's visual entities name it as their parent. An id that
  is already in that map is not created again: its record's tick (`+0x80`) is compared and a newer state updates the
  entity (0x9dbc17..0x9dbc47). `createEntityWithId` uses any nonzero id it is given as the entity's id (looked up in
  the storage's entity map at `storage+0x148` with the map's find 0x9b4dc0, at 0x988954), takes the next value of the
  storage's own counter (`lock xadd [storage+0x498]`, 0x988933) only for id 0, and hands a bit-31 id to its world
  group (0x98884e; bit-31 ids are world-group ids, docs/re/network.md). Ids a client makes for itself are not
  covered, and whether that counter can reach an id the server sends was not read. **[static]**
- The current entity's components: through the program's own iterator slots (`TryRead` read lists, `TryWrite` and
  since 0.2.0-dev.29.18 `TryReadWritable` write lists). A client job's slot for a write component is a pointer into the
  entity's chunk, as on the server (one IterNext, 0x9c2780, builds the slots for every world of the client). Writes there are local:
  `SlotAttachment`'s replication bit is clear (docs/re/mounts.md) and Kiln does not call `MarkWritten` in a client
  world. The game writes only `attachedToEntityId` of it (updateSlotAttachment 0x3215e0, re-native dossier §2.1): a
  written offset and slot stay until the entity is made again. **[static]**
- Other entities: `TryReadOther` runs the engine's `ReadOther` (GetComponentByType through the job's storage) under
  the guard in a client job; the game's own `client_player_fishing` (0x201) declares `SlotAttachment` under
  other_write, so other access to it in a client job is the game's own pattern. `TryWriteOther` stays refused in a
  client world. The client's network apply (ClientReceive → ProcessMessages → ProcessClientMessage) runs on the main
  thread outside StepPrograms, which waits for the world's tasks before it returns (docs/re/network.md), so it does not
  change the client storage's entity map while a client slice runs. **[static]**
- Template data: a `tpl` slot is the entity's per-entity pointer column for that template component
  (0x98d870: chunk + `layout[0x584 + 2·type]` + row·8, null when the archetype lacks it). 40 of the game's 197 client
  programs use `tpl` / `tpl_opt` (`static_render_model` tpl `ModelResource`, `dynamic_render_model` tpl_opt
  `ModelResource`, ...), so a client program's `tpl: ["ModelResource"]` is the game's own route. No game program, server
  or client, declares `tpl` on a component that is also read or written dynamically (`SlotAttachment` is): a `tpl`
  `SlotAttachment` slot is not proven; read the template's values from the template data (`Content.Templates`) or
  keep the live value you overwrote. **[static]**
- Typed: Kiln.Game's generated `Ecs.SlotAttachment` (48 B), `Ecs.Offset` (40 B), `Ecs.EquipmentAnimationSets` (2 B),
  `Ecs.DespawnLink`, `Ecs.ModelResource` and the enums `Ecs.AttachmentSlot`, `Ecs.AttachmentTarget`,
  `Ecs.PrimaryAnimationSet`, `Ecs.SecondaryAnimationSet` come from the server dump `f0d824be…`; the client dump
  `5d9ef2f1…` has the same 1839 types with 0 differences. The owner's client ran kiln.types (12658 types, 687
  components), which `TryRead`/`TryWrite` size against. **[static] [seen]**

### The prediction storage recomputes the stance
- `equipment_visuals`, `locomotion_animation` and `server_to_network_animation_graph_input` have descriptor flags 0,
  so the prediction storage (kind 1) steps them where its storage has their archetype. The dev.28 joined-client census
  (`client-session4/sysprobe-census-k1-*`, 205 programs) lists all three in the prediction storage, each 1800 calls
  over 1800 entities (one entity a call: the local player), on the main thread. **[seen]**
- So on the player's own screen `EquipmentAnimationSets` is recomputed from the held item every prediction step; a
  server-only override reaches the other players and not that one. `equipment_visuals` (#336 in that census) comes
  before `locomotion_animation` (#410) and conflicts with it on `EquipmentAnimationSets`, so an After in
  `equipment_visuals`' slot runs before `locomotion_animation` reads it, in the server world and in prediction alike.
  Since 0.2.0-dev.29.18 a wrap can be the prediction storage's: `WrapOptions.World = WorldKind.Prediction`
  (docs/kiln/services/systems.md). **[static] [seen]**
- The prediction storage's write records carry no tracker, so a write there is not marked. `IterNext` 0x9c2780 (one
  for every world of the client) fills a write record's `[5]`, the tracker `MarkWritten` takes, with
  `storage + 0x7bc030` only when the job's write entry has byte `+0xc` or `+0xd` set and `J+0x1c0` is not null, and
  with 0 otherwise (`[1]` to `[3]` the same way; 0x9c28ab..0x9c2963). `MarkWritten` 0x9d3150 reads through `[5]` at
  once (0x9d316e), and the game's own write helpers test it first: 0x216bd0 calls `MarkWritten` only when the record's
  tracker is not null, then returns the data pointer (the server's helpers in docs/re/rules.md do the same). Its
  replication arm skips every storage whose kind byte is not 0 as well (0x9d3192). Which of the two inputs is zero
  in the prediction storage was not followed. **[static]**
- In the owner's hosted game (0.2.0-dev.29.18 trial, client 26430625, 2026-11-19) Holster Hotkey's prediction wrap of
  `equipment_visuals` threw at its first write of `EquipmentAnimationSets`: kiln.world's `game_slice_mark` answered
  `KILN_ERR_UNAVAILABLE` (3), its answer for a record without a tracker, while the server world's wrap of the same
  program in the same process reported no fault. Since then Kiln.Systems writes such a slot unmarked outside the
  server world, as the game's own update does there. **[seen]**

### The server world's write records without a tracker (0.2.0-dev.32.2, EMBER #17; server 26430253) [static] [seen]
- The server's IterNext (`0x65e610`, the same code as the client's `0x9c2780`: the pattern at server `0x65e73b` / client
  `0x9c28ab` matches once in each exe) fills a write record's `[5]`, the tracker `MarkWritten` takes, with
  `storage + 0x7bc030` only when the job's write entry has byte `+0xc` or `+0xd` set (and the job's tracking context is
  not null); otherwise `[5]` is 0 (`0x65e7dc`..`0x65e7f3`). So in the server world too, a component whose write entry
  sets neither byte has no tracker: the game's own write helpers then skip `MarkWritten`, and nothing of that write is
  saved or sent. **[static]**
- EMBER (JaceTheGrayOne, dev.30.4, a hosted world) saw kiln.world answer `KILN_ERR_UNAVAILABLE` for a server-world wrap's
  writes of `HookShotTargeting` and `HookShot`, its answer for exactly such a record; other components marked in the same
  process. **[seen]** `EntityView.WriteUnmarked<T>` (Kiln.Systems) writes such a slot without asking for the mark;
  `Write<T>` still refuses a server-world write it cannot mark.

### Only a real client proves
- That a mod's managed client program's `SlotAttachment` write moves a weapon on screen for its first time. Its
  registering and running were seen (`14-client-world-programs`, client 27410447, 0.2.0-dev.33.22); no guided check
  writes `SlotAttachment` yet: `programs.client-visual` writes a placed barrel's `RenderTransform`, which is not drawn
  (section above).
- That a prediction `EquipmentAnimationSets` write is what the local player's animation uses. (A prediction wrap's After
  stage and its writes work on a joined client: a mod author's report of 2026-12-26, client 27410447, 0.2.0-dev.33.36,
  `NetworkRangedWeapon` in `server_player_ranged_weapon`, seen on the reticle's charge circle. No guided check yet.)
- That the entity ids match on a joined client in practice (one log line: a character's id in the server's
  `players:` line and in a joined client's program), and what `attachedToEntityId` resolves to for dagger children.

## Keeping a far area (since 0.2.0-dev.32.14)

`World.KeepAreaLoaded` (kiln.world.area, `native/services/world/area.cpp`). Every site, layout and behaviour below is
from Town Portals 2.0.4 (GreeneyeDS / Greeneye0, MIT; `src/portal_travel.cpp`: `ObserversHook`, the despawn gatherer
hook, the scene cell unload hook, and their comments). Kiln did no reverse engineering of its own here: his patterns
are used unchanged in `sigdb/symbols/server.d/world-area.json`, and the offsets his code compiles in are captures cut
from the same functions (`world/storage.*`, `world/send_state*`, `world/gather_*`, `world/cell*`), per build.

| Site | What his code shows | Kiln's use |
|---|---|---|
| `world/ObserverList(block, storage, simd)` | lists each player's observer points once a server step. Before it, a player's second streaming point ("hot point", 16 of 12 bytes: x and z in whole metres and a set byte; cleared by the game each step, read by the relevance test and the scene cell loader) decides what that player is sent (entities within 100 m, some kinds 200 m) and which cells load. Each player has a send state (`{data, count}` block, in-use byte at +0, the player's index byte, a factor 1.0 down to 0.1 that scales the send radius) | `world.keep_area.relevance`: sets a lease's player's hot point at the lease's centre unless the game set it this step (a teleport takes it) or that player's factor is under 1; reads the in-use byte and index to see that the slot has a player (`PlayerLeft`) |
| `world/DespawnGather(list, query)`, called from `world/DespawnCheck` (returns at `world/DespawnGatherReturn`) | the creature despawn check destroys a spawned creature once no player stands within its range; the positions come from this gatherer, players only. The list is `{data, count, capacity}` (16 inline), entries `{u32 id, the entity's CurrentTransform}`; the check reads only x, y, z. It runs on several worker threads at once | `world.keep_area.creatures`: after the game's gatherer, for that caller only, appends one entry per lease while there is room (never grows the list); the transform's fields come from kiln.types (`keen::WorldTransform`) |
| `world/SceneCellUnload(storage, cell)` | the loader unloads a 256 m cell when every corner is over 258 m from every player and hot point; the request is asked again every step and returns at once for a cell already in that state, and refusing it holds up no other cell (his static check 2026-11-11) | `world.keep_area.cells`: answers "did nothing" for a cell whose square touches a lease's circle |

**[static]** Every pattern matches once on server 26430253 and 27054986 and client 26430625, 27054636 and 27063612
(`tools/sigport/build_record.py --refresh`), so the client uses the server file unchanged.

**[lab]** Lab `dev32-gel-area` (a new world on server 26430253, exe `f0d824be…`; one lab bot in player slot 15;
mod `mods/tests/keep-area-lab`, runs 1 and 2 on 2026-12-03, 25 of 25 checks in run 2):
- Nothing of the three sites is hooked until a lease asks; the first lease without a player hooks cells and creatures,
  the first with a player slot relevance.
- Relevance: a point 778 m from the bot, 1 entity within 100 m before the lease; 1 s after a lease for the bot's slot,
  2030 entities (the area loaded round the hot point; 61 hot points set by then).
- Cells: 724 entities within 100 m of the bot's spawn; the bot teleported 778 m away with a lease (no player) on the
  spawn: 40 s later 729 entities there and 1329 unload requests refused; 1 s after the release, 22 entities.
- Creatures: about 1,100 points a second were added to the despawn check's list with one or two leases (the gatherer runs
  very often); none found the list full.
- The bot's lease ended `PlayerLeft` within a second of the bot's logout. On a dedicated server's SIGINT the mods unload
  before the world stops, so a lease held to the end ends by its owner's retirement.
- 11 steps left the hot point to the game (the teleport's own step, or the send factor).
- A voxel ray answered `NotLoaded` at the far point before and after it loaded, and at the bot's own spawn: on this lab
  server a voxel ray says nothing about scene cells (the checks count entities instead).
- No fault in either run.

What his code does not show, so Kiln does not do it: a call that loads a far cell on its own (the cells load round
players and hot points only; without a player a lease keeps what is loaded), anything that grows the despawn list, and
a setter of the hot point other than the plain write before `ObserverList` (the game's own setter is in its teleport
system, which his code does not use).

### Water (kiln.queries, since 0.2.0-dev.32.14)

`Queries.WaterAt` / `WaterDepth` (`native/services/queries/water.cpp`), from Town Portals 2.0.4's `src/portal_water.cpp`
(`sigdb/symbols/server.d/queries-water.json`): the GameServer's update reads the WaterSimulationServer resource first
(`queries/WaterServerUpdate`, the server's pointer at `queries/water.server_sim`), and the game's in-water test
`queries/WaterInside(resource, const i64 fixed[3])` answers true under the surface. Town Portals calls it right after
the update, on the update's thread; Kiln does the same (an observer on the update records the server and its thread;
a read on another thread answers `OtherThread`). The depth search follows his `LevelAt` (0.25 m steps, then eight halvings
since 1.0, raised from four so 0.5 m cells resolve to 1/1024 m, half a 1/256-cell unit; lower bound),
with Kiln's own rise limit (and, until 0.2.0-dev.32.17, a per-step budget). **[dis]** On server 27410843 (`0x8c8f40`,
tail identical on 27235125 `0x8c8d60`), `WaterInside` shifts the 32.32 fixed-point position by `origin * 0.5f * 2^32`,
converts to float32 `rel` metres, computes `cell_y = floor(rel_y * 2.0f)`, reads exact integer `cell_units` (`0..256`)
from `0x8b90f0` (`256` below a layer's top cell, `((volume - 1) & 0xff) + 1` in the top cell of LOD-0 active chunks),
and tests `(cell_units / 256.0f) * 0.5f > rel_y - cell_y * 0.5f` (`comiss` + `seta`). **[lab]** (same lab): the update's hook went in at on_ready; the reads ran on the
tick thread (never `OtherThread` on this dedicated server), dry in the air; one step answered 4096 in-water tests and
refused the next 104 with `BudgetExceeded` (4096 tests in 0.9 ms, about 0.2 µs a test, on dry points). No water was found
within 480 m of the spawn or of the far point between 60 m below and 10 m above them (about 144,000 points), so a wet
answer, the depth search and the surface were not seen in a game. Not shown by his code: the water's flow, and a
dispenser that can be removed (his register call keeps a switched-off dispenser until the world unloads); see
[queries.md](../kiln/services/queries.md#water-since-020-dev3214) for why Kiln has no dispensers.

### Water writes (kiln.queries, since 0.2.0-dev.32.17)

kiln.queries' `water_add`, `water_remove` and `water_clear_box` (`native/services/queries/water.cpp`,
`sigdb/symbols/server.d/water-write.json`) call the game's own writes on the WaterSimulationServer. **[dec]** Ghidra on
server 27054986, the calls between them checked on four builds; **[dis]** every pattern and capture on all seven.

- **The handle.** Each takes the server's handle to the simulation: the value at `queries/water.server_sim` in the
  GameServer (the reads' constant); the simulation is `*handle`.
- **Add** `Result* (Result* out, Handle*, const i64 position[3], u32 units, f32 radius, u8 asSphere)` (the radius is
  the fifth argument, on the stack): the Watering Can's pour and a broken barrel's spill. It asks InArea first, then
  AddCore, whose `Result` is copied to the caller's: `u8 error` at +0, `i32 added` at `queries/water.add_added` (+8).
  Error 0 done (also outside the area, with 0 added), 2 out of memory, 3 the chunk is not active (AddCore asks for it,
  RequestChunk at priority 4) or the simulation is not running. AddCore queues the cells within the radius, about
  r³ × 16 bytes: Kiln does not cap the radius (a large one is the game's work; it answers error 2 when it has no room).
  Kiln reads any other error as a fault (fail closed).
- **Remove** `u32 (Handle*, const i64 position[3], u32 units, f32 radius)`: the can's and the pump's fill at open water.
  The units removed; 0 also when the chunk is not active (it asks for it then too), so 0 does not tell "dry" from
  "not loaded".
- **ClearBox** `void (Handle*, const f32 box[8])`, box = `{min xyz, 0, max xyz, 0}` in world metres, read with `movaps`
  (16-byte aligned): the Flame Altar's "Remove water". It removes the layers inside the box, also of chunks that are
  not active (from the stored chunk data). It clamps the min up to the area's start and the max down to its end, once
  each, then walks the columns with an unsigned count: a box wholly past one side wraps that count to about 4 billion.
  Kiln clamps the box to the area itself and refuses one that does not meet it, also when the game's own float sums
  would still see it inverted (a sliver at an edge).
- **InArea** `u8 (Handle*, const i64 position[3])` and its area test: inside when `0 <= world + origin * cell <
  size * cell` on each axis. The origin (i32 cells) is at `queries/water.origin` (+0x84, x and y read as one `movsd`)
  and `queries/water.origin_z` (+0x8c), the size (u32 cells) at `queries/water.size` (+0x60) and `queries/water.size_z`
  (+0x68), the cell's size in metres is a float the code loads (`queries/WaterCellSize`, 0.5 on every build). All are
  captured from the instructions that read them.
- **Units.** 256 units fill one 0.5 m cell; a Watering Can pass pours 128 (FINDINGS: `waterChargeAmount` 64 item units
  = one cell). Positions are metres as 32.32 fixed point, as for `queries/WaterInside`.
- **What the game does after** (not Kiln's): the water is simulated at 10 Hz, flows, drains into 25 soil and sand ids,
  boils on 6 (lava, mud, goo, tar, fog); stone, rock and building blocks hold it. Outside bases a lake keeps its level.
  The game saves water only inside save records (bases, and boxes Kiln.Build adds); the server sends each changed
  chunk to every peer after a water step, and clients only show it.

| Build | Add | Remove | ClearBox | InArea | area test | cell size |
|---|---|---|---|---|---|---|
| server 26430253 | `0x8f7b50` | `0x8dfb40` | `0x8e1fb0` | `0x8ba2b0` | `0x8b9f50` | `0xbd6b94` |
| server 27054986 | `0x907f30` | `0x8ef440` | `0x8f1a20` | `0x8c8760` | `0x8c8400` | `0xbe8b94` |
| server 27094742 | `0x9084c0` | `0x8ef9d0` | `0x8f1fb0` | `0x8c8cf0` | `0x8c8990` | `0xbe8b94` |
| client 26430625 | `0x11711e0` | `0x1159e30` | `0x115c2a0` | `0x1134640` | `0x11342e0` | `0x13d0c94` |
| client 27054636 | `0x119f010` | `0x1187180` | `0x1189760` | `0x1160540` | `0x11601e0` | `0x13ffc94` |
| client 27063612 | `0x119faf0` | `0x1187c60` | `0x118a240` | `0x1161020` | `0x1160cc0` | `0x1400c94` |
| client 27093864 | `0x119f070` | `0x11871e0` | `0x11897c0` | `0x11605a0` | `0x1160240` | `0x13ffc94` |

The offsets are the same on all seven (`origin` 0x84, `origin_z` 0x8c, `size` 0x60, `size_z` 0x68, `add_added` 8).
`native/services/queries/tests/water_write_sigdb_test.py` checks this table on explicit exe copies, and that breaking
one pattern turns off only the feature that needs it. **The sphere flag:** no game caller passes `asSphere` = 1 to Add
(the barrel's spill passes 0; the addWater native's sphere pour calls AddTracked `0x870300`, which keeps a tracked
record and calls AddCore with the flag). Add hands the flag to AddCore unchanged, so `KILN_QUERY_WATER_F_SPHERE` takes
AddCore's own sphere path, without the record. **Not seen in a game yet:** any write; the sphere pour; whether players
see the change at once; a hosted game.

### Water boot resources (server 27235125 and client 27234833) [data]

The server has one `keen::WaterWorldResource`, part 0 of `509feadb-4c60-425f-9c7c-deeefd9b6920`.
The client has five, including that same world. Select the shared world by GUID.
Its 276 bytes are the two-dimensional tile count, three-component origin and a fixed array of 256 one-byte
`keen::WaterBehaviourType` members at +20. The two builds agree on all four enum values and the distribution.

| Behaviour | Stored value | Number of material ids |
|---|---|---|
| Waterproof | 0 | 225 |
| SlowDrain | 1 | 7 |
| FastDrain | 2 | 18 |
| Boil | 3 | 6 |

The managed enum has an extra `Unknown` sentinel. The boot factory emits the game enum name, so its ordinal
cannot be confused with the stored byte. Of the templates, 23 have `keen::ecs::WaterDispenser` with
`sourceVolume` at +4 and 47 have `keen::ecs::WaterDrain` with `drainVolume` at +0. Both fields are unsigned
32-bit volumes. The named component path preserves `dispenserType`, including the separate KeepLakeLevel mode.

The sole `keen::BalancingTable` contains the unsigned 32-bit `waterChargeAmount` at +252, initially 64.
The conversion pair on 27054986 (RVAs 0x933240 and 0x933280) scales by the integer quotient of 256 by
that amount and its reciprocal. A zero amount would divide by zero and a value above 256 would give a zero
scale. `WaterPatches.ChargeAmount` accepts only exact positive divisors.

`keen::water::LakeInfo.surfaceHeightToKeep` is a 32-bit member at +20 in a 40-byte record. The only reflected
container of those records is `keen::water::LakeInfoMessage.lakes`. Neither the record nor the message has an
archive resource on either side. The 1,600 `WaterChunkResource` parts contain a content reference, a wet flag
and tile masks. There is no member path from a boot resource to the target height.

The Hotfix 9 archives (server 27410843, client 27410447) have the same 276-byte shared part
(SHA-256 `52fe530f290e5a24ba90660e2c6ce39a73296b6797d6b4cf694bd644de59901f`), distribution,
23 dispensers and 47 drains. The balance getter reads +252 at 0x9586a0 and 0xec0ab0 respectively.
The conversion routines at 0x933840 and 0xe9bd10 divide 256 by the configured amount. The two
lake types still have no rows. The two KeepLakeLevel templates both start with zero source volume.

### Runtime lakes and surfaceHeightToKeep

The server's simulation maintains its own vector of lake pointers. The game uses the target
directly during refill, so no message interception is required. These are Hotfix 9 RVAs.
The client column covers its hosting server. The same eleven routines, including the worker
batch, job-queue enqueue/wait and server update, matched on 27235125 and 27234833 after normalizing RIP-relative
references and external branch destinations. Their measured field offsets and cell size also match.

| Role | Dedicated | Host |
|---|---|---|
| Wait for water job queue quiescence | 0x5df3c0 | 0x8f7420 |
| Allocate 96 bytes and assign a 16-bit id | 0x899110 | 0x11315d0 |
| Test bounds, then membership | 0x8b3fd0 | 0x114c190 |
| Iterate occupied dispenser slots | 0x9167f0 | 0x11ad840 |
| Dispatch dispenser type 2 | 0x918e70 | 0x11afec0 |
| Establish the target | 0x8cb760 | 0x1163720 |
| Remove dead lakes and select a lake | 0x878db0 | 0x1111a90 |
| Compare a sampled column to the target | 0x875390 | 0x110e070 |

From the simulation, +0x40 leads to the state. Its vector is at +0x1460/+0x1468
(data/count), previously +0x1420/+0x1428 on 26430253 and 26430625. The lake's XZ
pairs at +0 and +8 have an exclusive high end. Y at +0x3a and +0x38 is inclusive.
The id is at +0x3c. Deleted records (+0x3f), zero extents (+0x20) and empty column
counts (+0x1c) are skipped. Average surface (+0x34) and target (+0x44) use 256 units per
cell. Convert back to world Y with `(units / 256.0 - originY) * cellSize`.

The type-2 path skips a disabled device (+0x30) and reuses its linked lake (+0x28).
An unkept lake takes the sampled or average height via +0x14, then the routine writes
the target and sets +0x40. The step clears the volume delta (+0x28) before calling the
kept-lake calculation. The calculation passes `maxY + 1` to the column sampler, which
increments that 16-bit coordinate once more (`maxY + 2`, so Kiln caps `maxY` at `UINT16_MAX - 2`),
checks base intersections and compares the sampled surface with the target. On the dedicated
image a difference over 16 units takes the correction path through 0x874890. When a lake is
removed, the game's lake-unlink routine (`0x8a3b90` on server 27410843) skips scanning dispensers
whenever `keep == 0`, so releasing a lake must pause and clear `disp->lake` (`+0x28`) before
clearing `lake->keep` to avoid a dangling pointer after lake reallocation. A readback of a target
cannot prove that a column has settled or that another player has seen a change.

Because `GameServer::update` enqueues the early water worker batch onto `sim->jobs->queue`
(`sim+0x08 -> +0x08`) before Kiln's server tick runs, and `lake_busy` (`+0x3e5d8`) is only set
inside the worker and cleared before the worker's trailing completion job finishes, runtime lake
reads and writes also verify that the water job queue (`job_lock` +0x148, `job_queued` +0x1a0,
`job_active` +0x1c0) is quiescent before and after walking or before committing stores.

`native/services/queries/tests/water_lakes_sigdb_test.py` checks the composed definition
against eleven build records and each pattern independently against an in-memory mutation.
Runtime access checks the exact build qualification, the server tick thread, the early batch
busy flag and water job-queue quiescence. Writes also wait out a suspended lake calculation.
A set updates enabled type-2 entries linked to the selected pointer without re-enabling disabled
ones; a release pauses and unlinks linked type-2 entries before clearing the keep flag.
Kiln edits no lake message, chunk file or save record.

On a fresh Windows dedicated server 27235125, the disposable water-patches-test probe
saw an empty list at first. When a kept lake appeared it set its target from 760.498046875
to 760.623046875 metres, read the change through a separate list, released it, read the
cleared flag and restored the old value in the same tick. This checks target readback
only. The test did not wait for refill.

### Water simulation and lateral transfer [dis]

The game advances the world clock, schedules water work, supplies base zones and runs the later player and
replication pass at different sites. The client columns below cover **hosting** code. A joining client cannot
set server flow speed. All addresses below are RVAs for these exact images.

| Role | Server 27410843 | Host 27410447 | Server 27235125 | Host 27234833 |
|---|---|---|---|---|
| GameServer update | 0x7c6770 | 0xe809f0 | 0x7c6710 | 0xe80920 |
| Shared time decision on server +0x1d0 | 0x6755e0 | 0x9dc780 | 0x675580 | 0x9dc6b0 |
| Early enqueue on server +0x1a8 | 0x9077d0 | 0x119ea90 | 0x9075f0 | 0x119e840 |
| Task callback → batch selection | 0x8e1200 → 0x8f6e60 | 0x11791c0 → 0x118ec00 | 0x8e1020 → 0x8f6c80 | 0x1178f70 → 0x118e9b0 |
| Select work → run nonempty batch | 0x880f00 → 0x8e2260 | 0x1119be0 → 0x117a180 | 0x880d20 → 0x8e2080 | 0x1119990 → 0x1179f30 |
| Schedule → job → column | 0x8a6f60 → 0x8e1550 → 0x913a20 | 0x113f1f0 → 0x1179510 → 0x11aaa70 | 0x8a6d80 → 0x8e1370 → 0x913840 | 0x113efa0 → 0x11792c0 → 0x11aa820 |
| Neighbour preparation → advance | 0x906d10 → 0x9073b0 | 0x119dfd0 → 0x119e670 | 0x906b30 → 0x9071d0 | 0x119dd80 → 0x119e420 |
| Four-direction transfer → deposit | 0x8de440 → 0x8ad2d0 | 0x1176400 → 0x1145490 | 0x8de260 → 0x8ad0f0 | 0x11761b0 → 0x1145240 |
| Vertical advance over a gap | 0x8e0b20 | 0x1178ae0 | 0x8e0940 | 0x1178890 |
| Resource initialization → span packing | 0x8d14b0 → 0x8ce1b0 | 0x1169470 → 0x1166170 | 0x8d12d0 → 0x8cdfd0 | 0x1169220 → 0x1165f20 |
| Queue → consume → create on miss | 0x870d40 → 0x8a0560 → 0x89f5b0 | 0x1109a20 → 0x11389a0 → 0x11379f0 | 0x870b60 → 0x8a0380 → 0x89f3d0 | 0x11097d0 → 0x1138750 → 0x11377a0 |
| Base zones (`queries/WaterServerUpdate`) | 0x7c3490 | 0xe7da30 | 0x7c3430 | 0xe7d960 |
| Later pass → refresh comparison | 0x7cdaa0 → 0x888c20 | 0xe87bb0 → 0x11216e0 | 0x7cda40 → 0x888a40 | 0xe87ae0 → 0x1121490 |
| Slot fan-out → callback → per-slot work | 0x918590 → 0x918570 → 0x918200 | 0x11af5e0 → 0x11af5c0 → 0x11af250 | 0x9183b0 → 0x918390 → 0x918020 | 0x11af390 → 0x11af370 → 0x11af000 |
| Position inputs → maintenance | 0x91af30 → 0x916530 | 0x11b1f80 → 0x11ad580 | 0x91ad50 → 0x916350 | 0x11b1d30 → 0x11ad330 |
| Accumulator update | 0x912930 | 0x11a9980 | 0x912750 | 0x11a9730 |
| Replication | 0x895b60 | 0x112e180 | 0x895980 | 0x112df30 |

#### Where timing enters

The shared clock subtracts an initial 16,666,667 from a timestamp and divides elapsed time by the interval
at +0x15feec0. The caller uses the result for several game systems. The dispenser description's ten updates
per second does not establish the cadence of a particular column. The simulation handle's +0x124 comparison
in the later pass skips an optional input refresh. Both outcomes reach the fan-out. The routine previously
identified as the simulation update (0x917f90 on server 27054986) scans 17 entries at stride 0x84480 from
simulation +0xd420, selecting up to 16 with a nonzero byte at +8. Its callback indexes a slot by that stride.
That count controls how much work is scheduled for slots.

The early path dereferences the handle and requires mode bytes +0x3e5ec/+0x3e5ed equal to 2/3,
nonzero handle field +0x118, clear byte +0x3e5d2, nonzero count +0x3e5c0 and clear busy byte +0x3e5d8.
The mode checks repeat after the +0x3e5d5 branch. The path increments the 32-bit counter at
+0x3e5bc before submitting the callback. Batch selection takes the smaller of 116 and a count at
`[sim+0x40]+0x1020`. A nonempty batch sets the busy flag, schedules column jobs and clears it on the
completion path. Changing this limit changes the work budget. Skipping or duplicating dispatch also
changes the counter, the busy protocol and the ordering relative to replication.

#### A water speed setting: what would do it (read for 1.0, not built)

Read statically on server 27410843 (RVAs below; the client columns are in the table above). Nothing here was built or
run.

- **The rate is the dispatch.** `GameServer::update` calls the early enqueue 0x9077d0 (from 0x7c6eae) once per update.
  It returns without submitting anything when the mode bytes +0x3e5ec/+0x3e5ed are not 2/3 (unless +0x3e5d5 is set, which
  still needs them), the handle's +0x118 is 0, +0x3e5d2 is set, the count +0x3e5c0 is 0 or the busy byte +0x3e5d8 is set.
  Otherwise it increments the counter +0x3e5bc and submits one job (callback 0x8e1200). Each job moves water by one pass
  over at most 116 chosen columns (batch selection), at most 5,000 units per direction and pass (state 3 is not bounded).
- **Slower water.** Not calling the original on some updates is the same as the game's own "busy" return: no counter step,
  no job. Calling it on N of every M updates would move water at about N/M of the normal pace, and no record, volume or
  save path changes. The later pass (maintenance, accumulators, replication) still runs every update.
- **Faster water.** Calling it twice in one update is not safe to assume: the busy byte is set inside the worker, so a
  second call can submit a second job over the same columns. Raising the 116-column budget or the 5,000 bound changes how
  much one job does, not how often, and neither gives a per-second guarantee (the direction-mask loop repeats).
- **What a build of it needs:** a sigdb symbol for 0x9077d0 and the client's 0x119ea90 (hosting) with anchor tests on all
  pinned builds; a before-hook that decides per update; a per-world value with a getter; and a lab that watches a pour
  at 1/2 and 1/4 pace on a dedicated server with a joined client, then saves, reloads and compares the water records.
  Open questions for that lab: whether the water-wake and dispenser bookkeeping tolerate long runs of skipped updates,
  and how a joined client draws water that arrives in larger gaps.

#### Which way water can move

Code offsets below are relative to the named functions in the table and agree across the four images.
A fluid layer has a 32-bit volume at +0, base height at +6 and flags at +0xf. For bases above 1,
advance looks up a packed terrain span at `base - 1` (+0x176). On a miss it looks for a fluid layer
there (+0x2f0). A distinct layer gets the source volume and the source gets flag 4, which subsequent
layer searches skip. If both lookups miss, advance calls the vertical routine (+0x347). That routine
can lower the base by one without moving volume between records. With chunk byte +2 equal to 4 it
can also debit volume into an accumulator or queue shared with the lateral path. One branch bounds
the amount by 256 or 1,024 according to bit 7 of the accumulator's +0x3c flags. These are separate
decisions from the four-direction transfer.

A span underneath the source leads to lateral transfer (+0x298), subject to the source checks below.
Transfer builds four 0x40-byte direction records per pass. The state at `[rbp + direction*0x40 + 0xe8]`
selects the destination. For example, with both a layer and a span, +0xf93 compares their bases.
A layer at or below the span base selects 1. Above it, a first-pass gap can select 3. Otherwise a
layer starting exactly at the span end selects 1 and a different height selects 2. Some selections
request a chunk update and clear the state before any transfer.

| State | Dispatch at transfer +0x1c5b | Bounds on a nonzero proposal |
|---|---|---|
| 0 | Skip the direction | No debit |
| 1 | Index an existing fluid layer, then jump to the first deposit site | At most 5,000, no minimum of 4 |
| 2 | Search for a layer or obtain one at the target height, then use the second deposit site | 4 to 5,000 |
| 3 | Search below the edge. Can deposit into a layer or use separate accounting | At least 4, bypasses 5,000 |

Each accepted direction contributes a shifted difference to the sum. If count is positive,
`(sum / count) >> 1` gives an unsigned bound. The first candidate has separate logic. All proposals
are bounded by remaining source volume at +0x18eb. With chunk +2 different from 4 and +0xeb set,
the check against 16 controls a priority-4 work request. A zero count skips the division and reaches
cleanup (+0x2563). The mask check at +0x2582 can loop back to +0x980 for another pass. Consequently
a per-proposal limit gives no per-step guarantee.

#### Volume accounting

Initialization looks up `keen::WaterWorldResource` (FNV-1a 0x577a5583) and copies 256 bytes from +0x14
to `[sim+0x40]+0x1698`. On the chunk +2 == 4 path, the span packer indexes that copy by the first
byte of a two-byte voxel sample. It stores the low two bits of the selected byte in bits 13–14
of the second span word (+0x202). The low 13 bits of that word hold the span base. These behaviour
bits are independent of the direction state. With chunk +2 == 4 and mode 3 (Boil), advance at +0x1bc
subtracts `volume >> 2` before lateral transfer when source volume exceeds 16. At 16 or less it
sets flag 4 and skips lateral transfer.

The deposit calls at transfer +0x1f0d and +0x23f4 use a proposal `P`. For a destination with at most
10 units and a supplied lower span, deposit computes an effective amount `E` by single-precision
multiplication and truncation for SlowDrain (0.95) and FastDrain (0.8). Otherwise `E = P`.
For a valid layer with sufficient integer range, the returned remainder at result +0x18 is
`R = max(0, E - free space)`, or zero without a ceiling. The destination gains `E - R`.
The caller charges `P - R` to the direction, remaining budget and pass total, then subtracts the total
from the source at +0x1c4f. The difference `P - E` is lost even on a partial fill. For example, with
10 of 256 units, SlowDrain and a proposal of 300, the destination gains 246, the remainder is 39
and the source pays 261. A pre-existing overfull layer takes a separate diagnostic and clamp path.

State 3 can instead credit an object's +0x18 balance directly (+0x2074) and track step totals at
+0x44 and a peak at +0x48. A fallback can queue the proposal by position (+0x2113), accumulating
it at +8 in a 20-byte record. Both paths charge the full proposal at +0x211d. The maintenance pass
consumes the queue before updating accumulators. On a lookup hit the consumer adds the queued amount
to the balance. The update can add a separate input and later stores a distribution remainder back
at +0x18. Counting the step total or peak as additional stored water would double count transfers.

**Qualification remains open.** At transfer +0x20f0 a populated secondary lookup skips the queue
and still reaches the debit. A queue call's return value also goes unchecked. On a consumer miss
(+0x18d) the creation path has no direct load of the queued amount at +8 before the queue is cleared.
Reachability and compensating credits on those paths remain unproved. This is insufficient evidence
for either a game defect or a safe speed setting.

The next experiment is a sealed drop with one destination, alternating a pre-existing receiver,
a missing receiver and two proposals at the same position. Compare layer, pending and accumulator
balances before transfer, after consumption and after redistribution. Record the direction mask,
skip branch, creation result and any independent inputs or losses. Repeat across a chunk boundary
before comparing a proposed per-step bound. Replication, catch-up and save/reload remain unverified.

`native/services/queries/tests/water_flow_sigdb_test.py` checks the four build records, scheduling,
span packing, destination branches, deposit arithmetic and deferred accounting. It runs bounded
deposit examples and mutates only in-memory image copies. No runtime setting or hook is installed.

## The water store: World Capacity "Water" (since 0.2.0-dev.33.17)

MiniMageSammy's report (12-17, 12-18): the Water row of the World Capacity Info panel at 87.9%, then 89.2% in orange,
on a world with 24 bases. **[dis]** marks static reads on all 11 pinned builds (`native/services/build/tests/
water_store_dynamic_sigdb_test.py`), **[lab]** the dedicated lab `dev33-b3318-water` (server 27410843, Kiln 33.17
lane build, a fresh world, 2026-12-18; logs in the lane's out folder), **[read]** a static read on server 27410843
and client 27410447 only.

**What the Water % is [dis].** The fill of one TLSF heap, `"WaterData_Server"`, which the water simulation lives in.
`WaterHeapCreate` (server `0x8a08b0`, client `0x1138cf0`, the hosting path) makes a 0x138-byte handle with the
`TlsfAllocator` at handle + 8 (`build/water.heap_alloc`), 0xbe00000 bytes (190 MiB, `build/water.heap_size`, the
same on every build) and allocator flags 0 (no AllowNull). GameServer keeps the handle at +0x1a8 [read].
`WaterUsedBudget` (server `0x8831d0`, client `0x111beb0`) answers

    (used(A) - capacity(B)) / (capacity(A) - capacity(B))

with A the heap (`[sim + 0x10]`, `build/water.sim_heap`) and B a sub-heap the simulation carves out of it whole
(`sim + 0xd308`, `build/water.sim_subheap`), both read with AllocatorGetStats (used at +0, capacity at +0x50). In the
lab B is 90 MiB, so a fresh world's 133 MiB shows as 43.8% and the row reaches 100% at 190 MiB.

**Which side [read].** Only the machine that runs the world has this heap: the dedicated server, or the client exe
when it hosts. The update stores the fraction at sim + 0x3e5dc; its one reader is the water memory message (type 5,
server `0x89ea43`) that sends it to every player. Their games only show it (UI + 0x469dbc: a tooltip from 0.8, the
colour from 0.9). A player's game, the host's own included, has its own 40 MiB `"WaterData_Client"` heap for the
chunks it is sent, made by `WaterDisplayCreate`, not `WaterHeapCreate` (below, "A player's water display memory").

**Which water a player is sent [read, server 27410843].** The server keeps a send state per player: 17 slots of
0x84480 bytes at `[sim + 0xd420]` (in use: byte +8), each with three chunk lists (+0x18, +0x40, +0x68: near, middle,
far) and a bitset of the chunks already queued. A player who joins is queued every chunk the server holds (`0x86e890`
walks both chunk lists at `[sim + 0x40] + 0x1018` and `+ 0x1040`), and a changed chunk is queued to every player
(`0x8c61e0`). The chunk's distance from that player's position slot (sim + 0xd8 + slot * 0x2c, in chunk units) picks
the list: under 3, under 25, else far (`0x8b76b0`, squared limits 9.0 and 625.0). The only cut-off is a radius per
player (slot + 0xf8) that applies while that player's connection is behind (state byte slot + 0xf0, `0x918200`): it
starts at 600 chunks and shrinks with the bytes still to send. Each step re-sorts up to 1,000 entries a list by
distance and age (`0x9154d0`) and sends at most 50 chunks (`0x8b31a0`). So a player is sent the server's whole water,
nearest first, not only the water near them: without Kiln the server's 190 MiB heap is what bounds it. A server whose
heap grew can send a player more than that player's 40 MiB display heap holds; a game that does not grow it then drops
the water it has no room for, puts the small chunk records in its Fallback heap and, when that is full too, stops with
its fatal out-of-memory break (below). Not seen in a game.

**Does a grown server send a player more than a vanilla one? [dis = all 11 builds; read = server 27410843 and client
27410447]** Yes, once the world's water needs more than the game's 190 MiB; how much more depends on chunk count and
active waterfalls, not on keeping distant lakes flowing. The join walk (`0x86e890`) queues both the flowing chunks
(`[sim + 0x40] + 0x1018`) and the packed ones (`+ 0x1040`), so the 90% trim packs far water without removing it from
replication. Without Kiln the 190 MiB heap bounds total water; a grown heap keeps water that would otherwise fail to
load or be dropped, and every player is sent every chunk. The server's per-slot replication callback (`0x895c60`) sends
six message types (dispatched on the client at `0x1156540`):
- **Type 0 — water chunk surface/layers (S `0x89c8b0`, C `0x1156810`):** carries **both** flowing (active) and packed
  (stored) chunks in the exact same wire format (reading active table `block + 0x00` via `0x899540`, else packed table
  `block + 0x800` via `0x8998c0`, both using bit-encoder `0x89b2e0`). Distance-based LOD `0..4` (`dist_m * tan(0.7°) ≈
  dist_m * 0.012218` against `1, 2, 4, 8`: `<= 81.8 m` → LOD 4 `16×16`, `82–164 m` → LOD 3 `8×8`, `164–327 m` → LOD 2
  `4×4`, `327–655 m` → LOD 1 `2×2`, `> 655 m` → LOD 0 `1×1`; sticky while `sent_version == cur_version && sent_lod >=
  desired_lod`, `0x89cdfa`). On the client, each Type-0 chunk allocates from `WaterData_Client`: a `0x68`-byte
  `ClientChunk` (`0x112f3f0`, flags 8), a cell-offset table of `2 * (1 << (2 * lod)) + 2` bytes (`0x112f4be` →
  `0x88d480`, flags 8: 4 B at LOD 0 up to 514 B at LOD 4), layer arrays (`heights` + `depths`, `4 * total_layers` bytes:
  full update `0x1113d90` → `0x11a7a70` → `0x88d400` uses AllowNull; partial Y-slice update `0x1157af0` at LOD 4 with >6
  layers/cell → `0x118e130` → `0x88d1a0` uses flags 0), plus one `0x808`-byte superblock directory per occupied
  16×16-chunk region (`0x11945a0`, flags 8). Far Type-0 chunks (`> 655 m`) cost ~216–300 B/chunk with TLSF overhead
  regardless of whether they are flowing or packed on the server, so ~33.1 MiB usable holds ~110,000–150,000 far chunks.
- **Type 2 — `WaterflowChunk` (falling water / vertical flow columns; S `0x89d390`, C `0x1158210`):** sent **only** for
  active/flowing chunks whose vertical flow column object `[active + 0xc8]` is non-null (created by
  vertical-drop/accumulator paths `0x870ff0` ← `0x89fe10` ← `0x8c4370`/`0x90c810`), **never** for packed chunks
  (`0x911bcc` normally refuses to sleep chunks with `[+0xc8] != NULL`; `0x8a3900` → `0x8a4270` → `0x8c6a10` destroys
  `[+0xc8]` and queues Type 3). Unlike Type 0, Type 2 has **no distance LOD** (always full 16×16). On the client it
  allocates a `0x130`-byte `WaterflowChunk` (`0x1158ff8`, flags 8) and a `512 * max_layers` column-index array (initial
  4-bit `max_layers` `0..15` = 0–7,680 B via `0x11592fe` → `0x88d400`, AllowNull; growing an existing chunk via
  `0x11592a7` → `0x118e550` → `0x88d1a0`, flags 0); individual flow columns use the fixed pre-allocated `0xbfff4`-byte
  pool (`65,535` × 12 B).
- **Types 1, 3, 4, 5:** Type 1 (S `0x89dc30`, C `0x11597c0`) deletes a Type-0 chunk and frees its memory/empty
  superblock; Type 3 (S `0x89e010`, C `0x1159960`) marks a Type-2 chunk dead for fade-out GC; Type 4 (S `0x89e4e0`, C
  `0x1159ba0`) resets a 32×32-chunk SceneChunk; Type 5 (S `0x89e8c0`, C `0x1156789`) carries the 4-byte server water
  ratio float (0 allocs).

**What the game does above 90% [dis] [lab].** `WaterTrimCheck` (server `0x88e7c0`, client `0x1127280`) and the
simulation update call the meter and compare it with 0.9 (float `0x3f666666`). At or below it they set the trim radius
(`[[sim + 0x40] + 0x132c]`, `build/water.sim_world`, `build/water.trim_radius`; +0x12ec on the 2643xxxx builds) to
100; above it they run the trim pass (server `0x8e2ea0`, client `0x117adc0`), which takes 10 off the radius each step
down to 10 and measures every water chunk's distance against the 17 position slots at sim + 0xdc (stride 0x2c).
In the lab, with the cap at the stock 190 MiB and 38 MiB of heap taken (`waterballast`), the game freed about 10 MiB
and 16,000 blocks within two seconds and then held the meter between 0.88 and 0.898 for minutes (`runA2-cap190`).
This is why the panel sits just under 90% on a busy world: Sammy's 87.9% and 89.2%.

**What the trim does to the water [read, server 27410843; not seen in a game].** The trim pass (`0x8e2ea0`) looks only
at chunks farther than the trim radius from every player, and keeps their water:
- a stored chunk (the table at block + 0x800, listed at `[sim + 0x40] + 0x1040`) that holds no water columns is freed
  (`0x8a3db0`); one that holds columns only loses two cached arrays (+0xb0, +0xd0);
- while the meter is still above 0.9, active (flowing) chunks (listed at `+ 0x1018`) lose their cached arrays (+0x138,
  +0x158);
- while it is still above 0.9 (and mode byte sim + 0x3e5ec is 2), far active chunks are put to sleep (`0x911b90`): their
  columns are copied into a new compact stored chunk, allocated from the same heap (`0x89ebe0`), and the active chunk is
  taken off the active list (`0x8ec740`) and freed. The water stops flowing there but is kept. Players are sent nothing:
  `0x8ec740` queues a chunk delete (`0x8c4f30`) only when its fourth argument is set, and the sleep step sets it only
  when no stored copy was made. The chunk's version block (active +0xd0, stored +0x48) is copied both ways, so a chunk
  that slept and woke is not sent again for that either.
- Only when that compact chunk cannot be allocated (the heap is at its very end) is the active chunk freed without a
  copy: that chunk's water is lost.
At or under 0.9 none of this runs, so on any world below that the game itself never puts flowing far water to sleep.
The other mode's path (`0x8e3a30`, through `0x9123e0`) was not traced. The lab saw the meter held under 0.9 but did not
look at the water itself.

**Waking a sleeping chunk, and the 100-chunk ceiling [read, client 27410447 and server 27410843] [lab, server
27410843].** Anything that needs a stored chunk to flow (a water source in it, a neighbour, a SceneChunk reset) adds it
to a map of wake requests (world + 0x1118, count + 0x116c). The maintenance step (server `0x9144c0`, client `0x11ab510`)
has 6 wakes a step, split between the kinds of work waiting (3 for the requests in the lab). A request whose wake fails
goes into a second set (world + 0x12d0, count + 0x1308). That set gets 256 places when the simulation makes its world
(server `0x8967c0`) and then loses its allocator, so it never grows: it holds at most 128, and the game's
insert (client `0x8f32d0`) drops a further failure without a word (that chunk stays an ordinary request). Each step first
copies the set into a fixed 100-entry array, which has no allocator either, and tries each one again until the step's
wakes are spent; one with no request left leaves the set. With more than 100 in the set the copy is refused (server
`0x9145fd`-`0x914614`, client `0x11ab64d`-`0x11ab664`): none of them is tried again. Then the step tries up to 100 other
requests (the first 100 outside the set in the map's order, from another point among them each step), and a failure goes
into the set while it has room. That pass skips every chunk in the set, so above 100 those chunks are never tried again
until the world is loaded again: besides the step, only the code that builds the world (server `0x8661e0`, `0x8967c0`)
and frees it (`0x868390`) touches the set. They keep their water and stay still until then.
A wake fails while the chunk's SceneChunk is on the reload list (world + 0x1090), and a SceneChunk reset (client
`0x118c660`) puts its scene on that list, keeps only the water inside base boxes, and asks for every kept chunk to wake.
A failed try costs little: the wake (client `0x1164380`) checks the reload list with a short walk and returns, with no
allocation, no message to a player, no log line and no new reload request. It also fails early on a flag of the
simulation (+ 0x3e5d1) or when a count the wake itself raises, which the step sets back to 0 (world + 0x1314), is past 6,
and later when the water heap has no room for the flowing chunk (no log line either: "At 100%" below).
The server resets a SceneChunk 1,800 s after the last player left it (a constant in the code of `0x6cba40`, at
`0x6cc054`). In one player's 33.17 log the scene they teleported out of was reset 30.0 minutes later 6 times out of 12
(the other six later or not at all; the log does not show whether they walked back in). The set is one for the whole
world, so it takes more than 100 kept water chunks (8 m squares) in all the scenes reset at about the same time.
In a lab [lab, server 27410843, dedicated, `dev33/out/water-no-trim/lab`]: 174 pits of water in 8 bases (173 wet, one
pit per 8 m chunk), the reset shortened to 60 s by changing that constant in the lab server's memory only. About 65 s
after the only player left, 128 to 181 chunks were asked to wake at once, the failed set went from 0 past 100 to 128 (full)
within half a second, and it stayed at 128 while the player was away and for 90 s after they came back; then 123 of the
174 pits refused new water ("not loaded"). The chunks the full set did not take woke as ever (51 pits took water).
With the game's own 1,800 s (nothing changed) the reset came 1,810 s after the player left, with the same result: 179
chunks asked to wake, 128 stuck to the end, 124 pits refusing water after the return.

The trim was read to prevent this by accident: it runs right after the maintenance step, every step the meter is above
0.9 (server `0x91678b`-`0x9167a9`, client `0x11ad7db`-`0x11ad7f9`), and in mode 2 it drops every wake request beyond its
radius, after which the next step's retry takes a chunk without a request out of the second set. The lab did not bear
that out (reset shortened to 60 s): with the stock 190 MiB heap filled by heap blocks until the game's meter sat just
under 0.9 (0.893 to 0.899 in every sample, where the trim holds it), the set went to 128 and stayed, the same as with
Kiln's growth. Whether the trim ran in the steps right after the reset was not measured (the radius read 100, its value at
or under 0.9, in every sample). It is no protection to count on, with or without Kiln.

**Kiln's fix (since 0.2.0-dev.33.23).** `native/services/build/water_wake.cpp` runs before every maintenance step,
inside the game's call of it and on that call's thread. With more than 100 chunks in the set it empties the set the way
the game does when it makes the world (every bit of `[world + 0x12d8]` to 0, over `[world + 0x12e0]` places, then the
count to 0). The bits go first, so a write that fails half way leaves the count at or above the bits: more bits than
the count, with a count of 100 or fewer, would overflow the retry array, whose grow has no allocator and stops the game.
Every chunk in the set still has its wake request, so the step's other pass tries those wakes again (up to 100 a step)
and puts the ones that fail again back in the set. At 100 or fewer Kiln writes nothing, and it never touches a water
chunk, a request or the heap. It first checks that the set looks as expected (places a power of two and at least twice
the count, as many bits set as it counts) and switches itself off with a warning when it does not.
It empties the set at most once a second; the first time is at once. Wakes that keep failing (a scene that stays on the
reload list, a full heap) refill the set within two or three steps, and between emptyings the game parks those chunks in
the set and keeps waking the others. A step tries at most 100 failed wakes and 100 others, with or without Kiln (the
game's two 100-entry arrays). In the host test's model of 300 wakes that never succeed [read, model], the paced fix made
1.07 times the game's own tries in 90 s and the same number of the other chunks woke (46 of 60); emptying every other
step instead made 1.5 times the tries and fewer woke (40).
The sigdb feature is `build.water_wake_retry`; its pattern covers the limit of 100, the skip and the set's fields, so a
game build that changes any of them has no fix and acts as without Kiln. 26430253 / 26430625 have no such set.
A hosting player's game [read, client 27410447]: the step is the same function (`0x11ab510`, the same pattern and
offsets), called from four places (`0x11ad7db`, the tail jump at `0x11af8a5`, `0x119df99` and `0x11afd0c`), and the hook
sits on its entry, so every call goes through it. The step changes the set without a lock, so whichever thread calls
it, nothing else uses the set meanwhile; besides the step, only the client's code that builds the world (`0x10fef40`,
`0x112ede0`) and frees it (`0x11010f0`) touches the set. Not run in a hosted game.
In the same lab with the fix [lab]: the set reached 128 and was emptied twice (128 each time) within 0.2 s, then held
100 or fewer while the game's own retry woke them (3 a step in the samples); every chunk flowed again within 4 s of the
reset, whether the player came back or stayed away, and all 174 pits took water after the return. The 51 pits that
took water without the fix (never asleep there) held the same water with it: totals within 0.1% before the reset, after
the return and after the pour, and the largest gap in one pit (6.75 cells) was before the reset, where the fix writes
nothing. With the game's own 1,800 s the same: 128 emptied, every chunk flowing again 2.3 s after the reset, 174 of 174
pits taking water, and the 49 pits that were wet and took water without the fix within 0.02% of it (the largest gap in
one pit 1.1 cells). The step, and so the write, ran on the server's tick thread. (Those runs used the fix before its
once-a-second pacing, which emptied the set every step it was over 100; the paced fix has not been run in a lab yet.)

**At 100% [lab] [read].** With the heap at its end, the game's own allocations that did not fit came back empty
(6 of the game's calls, up to 213 KiB each, some while the meter still read under 0.9; the run's count of 8 hand-backs
includes the ballast's last refused block twice): no Fallback heap use, no crash and no game log line. Per the code [read],
`Add` answers error 2 (out of memory) and the game has these lines for the other paths: `Cannot allocate
WaterflowChunk(s). WaterDataAllocator out of memory!`, `Failed to allocate memory used to load water of base. Base
contained %u FluidColumns.` (server `0x8a44c3`, error 0x27), `Failed to allocate memory used to save water of base.`
and `Failed to save all water in base.` A call with flags 0 that does not fit would take the game's Fallback heap
(`0x14f5718`, 512 MiB on every server: "When it is full" below) and then its fatal out-of-memory break
(`allocInternal` `0x599410`); the lab never saw one. The lab could not fill the heap with real water: four bots spread
over the map and 6,400 Watering-Can-sized adds took it from 137 to 165 MiB, so the end was reached with heap blocks
taken through the allocator.

**Kiln's growth (since 0.2.0-dev.33.17).** `native/services/build/water_store_dynamic.cpp` attaches this one heap to
the registry the Solid and Fog stores grow in (`store_growth.h`, `StoreKind::Water`):
- a full heap gets a VirtualAlloc'd pool added (32, 64, 128, then 256 MiB) within the OS headroom guard and
  `waterStoreMaxMiB`; a call Kiln cannot grow for goes to the game's own alloc with the caller's flags (exactly what the
  full heap does without Kiln), and a free of a block outside the heap and Kiln's pools goes to the game's free (its
  Fallback heap's blocks);
- the meter answers the fill over the room the heap can reach (capacity plus OS headroom, or the cap), so the trim
  above 0.9 starts near the real limit;
- `TlsfAllocator::destroy` releases the pools;
- with `waterStoreCapForVanilla` (off by default), while kiln.net lists a player without Kiln in the world (a game
  peer, not this machine, not proved, record state 3: the state the game's slot loop `0x7cde68`-`0x7cdefe` needs
  before it feeds that player's water slot through `0x86e890`, also `0x7cda5c` on 27054986), the cap is the stock
  190 MiB and the meter is the fill of 190 MiB, so the trim above 0.9 runs as without Kiln. Pools added before stay
  until the world closes, and the water chunks already made stay on every player's send list (the trim packs them).
In the lab [lab] (`runB-grow`): 300 MiB of heap blocks grew it by 32 + 64 + 128 + 256 MiB to 670 MiB with no trim
(the live blocks kept rising), real water adds at 465 MiB used all went in, and the world's close released the four
pools (480 MiB).

**No other way in [read].** Server and client: the only direct callers of the TLSF alloc and free (`allocInternal`,
`freeInternal`) are the allocator's own wrappers, and no function in the water code (server `0x86d000`-`0x91c000`,
client `0x1100000`-`0x11b3000`) reaches those wrappers within four direct calls; the water code uses the heap through
its vtable, whose alloc and free slots Kiln replaces (the other three slots stay the game's).

**Saves and network.** Saves hold the water (FluidColumns inside save records), not the heap, so a world from a grown
heap has the same format [read]. A server without the growth loads it into 190 MiB: the trim and the paths above apply,
a base's water that does not fit fails to load (the line above) [read, not seen]. The fraction is sent to players, the
heap is not, so players need nothing to join; a vanilla or older Kiln player on a Kiln server sees Kiln's meter [read].
A grown server can send more water than a player's own 40 MiB display heap holds (above). A Kiln 0.2.0-dev.33.17 player's
game grows that heap too (below); a player without it cannot get that from the server.

| Build | WaterHeapCreate | WaterUsedBudget | WaterTrimCheck |
|---|---|---|---|
| server 26430253 | `0x894030` | `0x877950` | `0x8827e0` |
| server 27054986 | `0x8a02b0` | `0x882bd0` | `0x88e1c0` |
| server 27094742 | `0x8a0840` | `0x883160` | `0x88e750` |
| server 27235125 | `0x8a06d0` | `0x882ff0` | `0x88e5e0` |
| server 27410843 | `0x8a08b0` | `0x8831d0` | `0x88e7c0` |
| client 26430625 | `0x110e840` | `0x10f2a00` | `0x10fd670` |
| client 27054636 | `0x1138510` | `0x111b6d0` | `0x1126aa0` |
| client 27063612 | `0x1138ff0` | `0x111c1b0` | `0x1127580` |
| client 27093864 | `0x1138570` | `0x111b730` | `0x1126b00` |
| client 27234833 | `0x1138aa0` | `0x111bc60` | `0x1127030` |
| client 27410447 | `0x1138cf0` | `0x111beb0` | `0x1127280` |

**Not seen:** a hosted game (the client exe's heap; the same code at the client addresses), a real client's panel with
the growth on, the trim's effect on real water, a world whose real water needs more than 190 MiB, and that world on a
server without the growth.

### A player's water display memory (since 0.2.0-dev.33.17)

**[dis]** marks static reads on all six pinned client builds (`native/services/build/tests/
water_display_dynamic_sigdb_test.py`, which also checks the five servers), **[read]** a static read on client 27410447
only, **[seen]** players' own game logs in their reports.

**The heap [dis].** `WaterDisplayCreate` (client `0x1137570` on 27410447) takes 0xbc8 bytes from its parent allocator
for a display object whose first 0x110 bytes are a plain `TlsfAllocator` (its ctor `0x10ffe40` stores the vtable the
world's heap has), and makes it with the world heap's TLSF create (`0x8c5060`): 0x2800000 bytes (40 MiB,
`build/water.display_size`, the same on all six builds), named `"WaterData_Client"`, allocator flags 0. Then [read] it
takes a 6 MiB block from itself for a message free-list at +0x110 (`0x894440`), a 0xbfff4-byte table (+0x1a8) and a
queue of 0x400 entries (+0x380), and returns the object: about 33 MiB is left for water chunks.

**Who makes it [dis] [seen].** One caller, the client's connect state machine (`0x853200` on 27410447), logs
`[Client][Water] Begin creation` and `Finished creation` around the call and keeps the object at session + 0x46a7d0
(+0x4671c0 on 26430625). Its teardown (`0x113e800`, two call sites) frees the chunks, gives the message block back
through the object's vtable, then calls `TlsfAllocator::destroy` on it, the member destructor and the parent's free.
Players' own logs show it on joined games (`[Client][Water]` lines only; one run has three creations, one per connect)
and on hosted games (`[Server][Water] Begin creation`, then `[Client][Water] Begin creation` in the same process; three
reports, 12-15 to 12-18, MiniMageSammy's among them): the host's own game has a display heap too. Each server exe holds
an uncalled copy of the function (only its .pdata entry names it): a dedicated server has no display heap.

**When it is full [dis = all 11 builds for the Fallback size; read = client 27410447 and 26430625; seen = 59/59 client
logs].** The heap answers each call by its flags. `allocInternal` (`0x8c2f70`; `0x8bc680` on 26430625) returns null for
AllowNull (4, on the call or the heap) or NoFallback (2); any other call that does not fit goes to the game's global
`"Fallback"` TLSF heap (`[0x20441d8]`, flags & 8), and when that does not fit either, to the fatal out-of-memory break
(`0x8c3187`, `[tlsf] alloc: '%s' is out of memory!`, then `0x8a7680`, a write through a null pointer). **Every client's
Fallback heap is 512 MiB (0x20000000 bytes), with no setting or command-line option for it.** On 27410447
`configureParameters` (`0x84f0a0`) writes 0x20000000 to `[rbx + 0xa8]` at `0x84f1c2` with no branch before it (the
`--use-kfc` check's answer is not used); `mem_init` (`0x90ffa0`) reads it at `[rdi + 0xb0]` (`0x91009d`), maps the
`GF_Fallback` block (preferred base 0x40000000000, MEM_RESERVE|MEM_COMMIT, else anywhere) and makes `"Fallback"` on it
with flags 2, NoFallback (`0x8c5120`, pointer at `[0x20441d8]`). Write / read on the six clients: 26430625
`0x8487e2`/`0x90957d`, 27054636 `0x84e9c2`/`0x90fbad`, 27063612 `0x84e972`/`0x90fb1d`, 27093864 `0x84ea82`/`0x90fc1d`,
27234833 `0x84f152`/`0x91000d`, 27410447 `0x84f1c2`/`0x91009d`. 59 of 59 player logs that got that far say `[memory]
Alloc block 0x0000040000000000-0x0000040020000000 (536,870,912 bytes) for 'GF_Fallback'` [seen]. The five servers'
Fallback heap is 512 MiB too, made another way: a leaf setter writes 0x20000000 (`0x53a0e0` on 27410843, called from the
memory start-up `0x57f7c0` at `0x57f980`), and the start-up takes that block from its own system heap and makes
`"Fallback"` on it (`0x59b670`, flags 2, called at `0x57fc2d`); servers have no `GF_Fallback` block (setters: 26430253
`0x536550`, 27054986 `0x53a0d0`, 27094742 `0x53a080`, 27235125 `0x53a090`, 27410843 `0x53a0e0`). The display's calls are
of both kinds (frees all go through the vtable's free, `0x8a2f00`):
- AllowNull, so a full heap gives null and the game drops that data: a Type-0 chunk's full layer arrays (`0x1113d90` →
  `0x11a7a70` → `0x88d400`: `4 * total_layers` B; frees arrays and leaves an empty chunk shell, no log line); a Type-2
  flowing chunk's initial column-index array (`0x11592fe` → `0x88d400`: `512 * max_layers`, 0–7,680 B), `[client][water]
  Cannot allocate WaterflowChunk columns. WaterDataAllocator out of memory!`; and the `WaterflowChunk` map's rehash
  (`0x1174a60` → `0x11a4750`), `[client][water] Cannot insert WaterflowChunk into Map. Map is out of memory at %,u
  entries`. That water does not show.
- Flags 8 or 0 (no AllowNull), so a full heap spills silently into the shared 512 MiB `Fallback` heap: Type-0
  `ClientChunk` (`0x68` B, `0x112f3f0`, flags 8), Type-0 cell-offset table (4–514 B, `0x112f4be` → `0x88d480`, flags 8),
  Type-0 superblock directory (`0x808` B per 16×16-chunk region, `0x11945a0`, flags 8), Type-0 partial Y-slice layer
  resize (LOD 4 with >6 layers/cell, `0x1157af0` → `0x118e130` → `0x88d1a0`, flags 0), Type-2 `WaterflowChunk` struct
  (`0x130` B, `0x1158ff8`, flags 8), and Type-2 column-index growth on an existing chunk (`0x11592a7` → `0x118e550` →
  `0x88d1a0`, flags 0). The null lines on `0x1158ff8` and `0x112f3f0` (`[client][water] Cannot allocate
  WaterflowChunk...`, `[Client][Water] Failed to allocate new Client Chunk. Out of memory.` at `0x112f51d`) are not
  reached with these flags.
So without growth, a full 40 MiB display heap does **not** crash on the first overflowing record: bulk AllowNull water
arrays return null first (water stops showing), while non-AllowNull records and resizes spill into the 512 MiB Fallback
heap; the fatal out-of-memory break occurs only if that Fallback heap, which the rest of the game shares, fills too. The
same code is on 26430625 (`0x112c0f0`, `0x11053c0`, columns through `0x886ac0` with AllowNull). Incoming water messages
are copied into the fixed 6 MiB block (`0x119ec10`); when it is full the game logs `Declined Message. Message data
allocator is full.` (warning) and drops that message. Messages are freed once applied (`0x115a150`), so the block holds
a backlog, not the water. The game's own display fill, (used - 6 MiB) / (capacity - 6 MiB) at object + 0xbc0 (update
`0x11afac0`), has no reader found (its getter `0x11511f0` has no callers). No player report has any of these four lines
or any `[tlsf]` Fallback OOM line (the reports folder, 12-18; 44 reports have `[Client][Water] Begin creation`, 59 have
the 512 MiB `GF_Fallback` alloc line).

**Kiln's growth (since 0.2.0-dev.33.17).** `native/services/build/water_store_dynamic.cpp` hooks `WaterDisplayCreate`
(After, gate function `build.waterDisplayCreate`) and, when the heap's stock size and name match, attaches its
`TlsfAllocator` to the registry the world's heap grows in (`StoreKind::Water`, `StoreSide::Client`):
- the same steps (32, 64, 128, then 256 MiB), the same OS headroom guard and the same switch (`waterStoreDynamic`); no
  cap (`waterStoreMaxMiB` caps the world's heap, which is what the server sends from);
- a full heap gets a pool before the game's Fallback heap is asked; with no room left (the free-memory reserve), the call
  goes back to the game unchanged, as without Kiln;
- the teardown's `TlsfAllocator::destroy` releases the pools and puts the game's vtable back (the registry's hooks);
- a hosted game holds six grown heaps at once (Solid and Fog on both sides, the world's water, the host's display),
  twelve across a world switch, inside the registry's 20.
Kiln does not grow the 6 MiB message block (a block inside the heap, not a heap). `kiln.log` says once, in plain words,
when growth could not help: growth off, a game build Kiln cannot grow it on, the free-memory reserve, or the message
block full (`water display: ...`). A player without Kiln on a Kiln server whose water grew past what 40 MiB holds keeps
the game's own answer: nothing from the server side can change a player's own heap. The server can only keep its
world at the game's own size while such a player is in it (`waterStoreCapForVanilla`, above).

| Build | WaterDisplayCreate | its call | session field | teardown | teardown's `TlsfAllocator::destroy` call |
|---|---|---|---|---|---|
| client 26430625 | `0x110d0c0` | `0x84c992` | +0x4671c0 | `0x1113e20` | `0x111408b` |
| client 27054636 | `0x1136d90` | `0x852c82` | +0x46a7d0 | `0x113e020` | `0x113e28b` |
| client 27063612 | `0x1137870` | `0x852c42` | +0x46a7d0 | `0x113eb00` | `0x113ed6b` |
| client 27093864 | `0x1136df0` | `0x852d42` | +0x46a7d0 | `0x113e080` | `0x113e2eb` |
| client 27234833 | `0x1137320` | `0x853412` | +0x46a7d0 | `0x113e5b0` | `0x113e81b` |
| client 27410447 | `0x1137570` | `0x8534a2` | +0x46a7d0 | `0x113e800` | `0x113ea6b` |

The server copies: `0x8928b0` (26430253), `0x89eb30` (27054986), `0x89f0c0` (27094742), `0x89ef50` (27235125),
`0x89f130` (27410843).

**Not seen:** a display heap growing in a real game (the lab runs no game client), a player on a server whose water grew
past 40 MiB, and what a full display heap does in a game (dropped water, then the 512 MiB Fallback heap and its fatal
break: read from the code only).

## A seated player's focus (since 0.2.0-dev.33.28)

The server decides what a player is sent, and what their own game predicts, by distance from `PlayerFocus.position`
(an entity, the player too, enters the prediction set within 18 m and leaves beyond 22 m; kinds with the far flag: 98
and 102 m, or by the hot point). One server step runs, in this order: `teleport` (#100), `player_focus` (#109, the focus
= the body), `server_entity_attachment` (#490) and `server_slot_attachment_write` (#493, a seated body goes to its
seat), then `world/ObserverList` and the relevance that reads the focus. **[static]**

So a rider who is teleported without leaving the seat, or whose mount is, ends that step with the body in one place and
the focus in another. Far enough apart, the player leaves their own prediction set; the next step they enter again, and
if the entry marked for destruction has not been acknowledged by then no new one is made. Nothing repairs that until the
player leaves the world. **[static] [seen]** (three emergency teleports of a rider on 2026-12-22: lost by the first and
the third, back by the second.)

Kiln (`native/services/world/rider_focus.cpp`) sets the focus of every seated player to their `CurrentTransform`
position before `world/ObserverList`, on the server's storage only, where the two are more than 8 m apart (one step of
seat motion is the game's own gap: 4.5 m at 90 m/s). Seated = the entity has `EntityAttachment` or
`ServerSlotAttachment`; every ride is one (the game has no mount of its own, and its chairs move a player once). Left
alone: building fly (`player_control_building_fly_mode` writes the spark's position when
`PlayerState.buildingSparkEntityId` is set) and the free camera (`player_focus` writes the camera's position for
`ClientPlayerFlags.IsInFreeCam`), the game's only other values of the focus on the server. No game program reads
`PlayerFocus`, so the write needs no change mark. The fields are read by name from the running build's reflection
(`kiln.types`); `world/ObserverList` is the pattern `world.keep_area.relevance` uses. Host test
`native/services/world/tests/rider_focus_test.cpp`; not yet run in a game.

## Per-template visibility range (since 0.2.0-dev.33.37)

Two layers make creature replication range controllable without touching client code or wire format:

### Layer 1: TemplateInfo replication-flag mirror (`gamedata.template_flags`)

**[dis]** `RegisterTemplateInfo` copies `TemplateResource.farCulling` (`+0x0a`) into `TemplateInfo+0xa5` and
`TemplateResource.omitTransformReplication` (`+0x0b`) into `TemplateInfo+0xa7` once when a template enters a world's
`TemplateInfo` array (`alwaysRelevant` sits at `+0xa4`). Later writes to `TemplateResource` — Kiln template clone
`fields`, `CreatureBlock.Tweak`, data-pack `templates` rules, or runtime `Content.Templates` edits — mutate the
resource buffer in place without refreshing `TemplateInfo`. `native/services/content/template_flags.{h,cpp}` captures
all offsets from `RegisterTemplateInfo` (`gamedata/tinfo.always_relevant`, `tinfo.far_culling`, `tinfo.omit_transform`,
`tmplres.far_culling`, `tmplres.omit_transform`; verified across all 12 recorded server and client exes by
`native/services/content/tests/template_flags_sigdb_test.py`) and cross-checks the `TemplateResource` offsets against
`kiln.types`. Only templates whose flag bytes actually changed are mirrored into each live world's `TemplateInfo`
(server immediately; hosted client world queued for its next Pre tick); untouched templates keep the game's exact bytes.

### Layer 2: Per-template horizontal replication range (`world.relevance_range`, `kiln.world.relevance`)

**[dis]** Each server replication step builds an `Observers` block via `world/ObserverList` (count at `+0x204`, entries
at `+0x04` stride `0x20`: `posX +0x00`, `posY +0x04`, `posZ +0x08`, `hotX +0x0c`, `hotZ +0x10`, `playerSlot +0x14`,
`sendStateIdx +0x15`, `normalRadius = 100 * factor` at `+0x18`, `farRadius = 200 * factor` at `+0x1c`), then evaluates
each replicated entity via either `world/RelevanceScalar` or `world/RelevanceAvx2` (both share the Win64 ABI
`void (EntityTrack* rcx, RelMasks* rdx, const int32_t pos[3] r8, const Thresholds* r9, const Observers* stack0)`).
Both paths read `EntityTrack.flags` (`+0x0d`: bit 0 `alwaysRelevant`, bit 1 `predictEntity`, bit 2 `farCulling`),
test horizontal distance against each observer's main and hot positions with ±2 m enter/leave hysteresis against the
previous mask, and write `RelMasks.cur_main_inv` (`+0x00`, inverted per-slot mask: bit `slot == 0` means relevant,
`1` means not relevant) while computing the 20 m client prediction mask in `RelMasks.pred_inv` (`+0x04`).

| Build | `world/RelevanceScalar` | `world/RelevanceAvx2` |
|---|---|---|
| server `f0d824be` (26430253) | `0x6c07f0` | `0x6c0a20` |
| server `d6037fd6` (27054986) | `0x6c4370` | `0x6c45a0` |
| server `3eda8e4e` (27094742) | `0x6c4720` | `0x6c4950` |
| server `41bef056` (27235125) | `0x6c45b0` | `0x6c47e0` |
| server `8fbc801b` (27410843) | `0x6c4610` | `0x6c4840` |
| client `ce6fdba6` (26404966) | `0xa23e60` | `0xa24090` |
| client `5d9ef2f1` (26430625) | `0xa23f40` | `0xa24170` |
| client `9dc2f50d` (27054636) | `0xa2a5f0` | `0xa2a820` |
| client `20f1d447` (27063612) | `0xa2a560` | `0xa2a790` |
| client `12360f80` (27093864) | `0xa2aab0` | `0xa2ace0` |
| client `598f0973` (27234833) | `0xa2ad20` | `0xa2af50` |
| client `189a2b13` (27410447) | `0xa2adf0` | `0xa2b020` |

`native/services/world/relevance_range.{cpp,_core.h}` installs hooks lazily on the first non-zero `visibilityRange`
(`ObserverList` After, `RelevanceScalar` Before/After, `RelevanceAvx2` Before/After; atomic rollback if any subscribe
fails) and unsubscribes them again once the last custom range is removed. In `ObserverList` After (server storage only
— a hosted client world is skipped), Kiln resolves active template GUIDs through `spawn/registry.template_map`
(`+0x745810`, `HashMap<Guid[16], TemplateInfo*>`, distinct from `world/registry.templates` at `+0x30` which maps
component hashes to `uint16_t` type indices), then refreshes an 8-slot lock-free `(entityId -> custom_range_m)`
snapshot (8,192-bit atomic Bloom filter + open-addressed table, per-slot seqlock, and idle-slot table reclamation)
from the live entity map (`storage_entities`, 2^20 slots on a dedicated server): each step it reads a sixteenth of the
map's occupancy bits and records for new entities and looks the known ones up by id, template included, so a reused
entity id is right in the same step; another range, template map, world or map array reads all of it at once. In
`RelevanceScalar` / `RelevanceAvx2`, Before checks the zero-RMW Bloom filter once per entity and saves the pre-call
`RelMasks.cur_main_inv` and matched range in a thread-local slot only on hits (non-custom entities return from After
in one TLS check); After — only for matched entities with `!(track_flags & 1)` — recomputes `RelMasks.cur_main_inv`
using `r = floor(custom_range_m * (normalRadius / 100.0))`, `enter = max(0, r - 2)`, `leave = r + 2`, 128-bit squared
distance against both `(posX, posZ)` and `(hotX, hotZ)`, preserving the prior bit in the hysteresis deadband and
leaving `RelMasks.pred_inv` untouched. Every pattern and offset capture is verified across all recorded exes by
`native/services/world/tests/relevance_range_sigdb_test.py` and exercised under ASan/UBSan + TSan by
`native/services/world/tests/relevance_range_test.sh`.

### Flight when a 256 m cell unloads (~258–620 m depending on position in the cell) [dis / source check]

Checking whether `World.KeepAreaLoaded` allows an airborne-only creature driven by `kiln.creature_control` flight to
keep flying after its 256 m cell unloads (all four corners over 258 m from every player, so roughly 258–620 m horizontally
depending on where the creature stands in its cell): **no, not on its own**.
- `actor_is_ready_for_gameplay` (`0x7e120` on server 27410843, evaluated every 16 ticks) sets `Actor` bit 50
  (`IsReadyForGameplay`) only when **both** the 128 m level-6 `VoxelGridReady` check (`0xa56e00` → `0x84b590 == 2`) and
  the 256 m `SceneChunkLive` check (`0x671480`) succeed.
- `World.KeepAreaLoaded` without `playerSlot` (`KeepAreaParts.Cells` + `Creatures`) only refuses unload of already-loaded
  256 m scene cells and prevents despawn; it never pins or loads 128 m voxel tiles. With `playerSlot`,
  `KeepAreaParts.Relevance` moves that player's single hot point (one lease per player slot, conflicts with teleports,
  skipped when `send_state.factor < 1`, covers one stationary point rather than a 300 m orbit).
- In `native/services/creature_control/flight.cpp`, `read_body` answers `Body::NotReady` when bit 50 or the collider's
  `isWorldColliderReady` clears; the engine holds the body in place meanwhile, a read of the flight says `Suspended`, and
  `goes_on` holds the flight waiting (`f.waits = true`) for `kReadyPatience = 30 s` before it ends the flight with
  `LostAuthority` (the lease stays its owner's). Although velocity
  orders with an infinite ceiling do not depend on ground rays, keeping an open-air creature flying
  after cell unload requires a separate future lane: verifying live whether `FlyingStep` (`0x1d48b0`) halts on bit 50 clear
  (and if so adding a narrow airborne-only readiness override for Kiln-controlled flying bodies high above terrain) plus
  an opt-in open-air cruise flag in `flight.cpp` that suspends the 30 s `kReadyPatience` drop when ceiling is infinite
  and no landing is active.

## When travel is allowed (since 1.0)
Client 27410447 and server 27410843 [static, not yet seen in the game]. Air Time, Deshrouded and Embervale Teleport
(Greeneye0, MIT) showed the places.

The game asks one function whether a travel may start: `players.travelRefusal(maskOut, fogType, stateBits)` (client
`0xeb1360`, server `0x948e50`). The answer byte says why not: 1 in the Shroud (`EnvironmentSensor.fogType` 2 or 3, or fog
level >= 2), 2 falling (`keen::actor::StateFlag.Falling`), 4 under water (`UnderWater`). `InSaveZone` lets a travel pass
anyway. The server has one call site (the player system), the client six (the player system and the map's five places),
so a map and its server must be told the same.

The player system (`world.PlayerSystem`) judges a travel request (the input's action count at +0x17c differs from the
control's at +0x54) like this: it refuses a dead character; while another action overrides the state it asks
`actorStateTest(actor, Sleeping)` and refuses everyone else (a glide and a long fall are such states); then it calls the
check and compares the answer with 0. Kiln has two places there:

- `world/TravelGateRet`, the instruction after the check's call (`cmp byte [rbp + world/travel.mask], 0`): the player's
  grants are taken out of the answer byte, in that frame only.
- `world/TravelStateTest`, `test al, al` after the state test: al is set for a falling or gliding character whose grants
  allow it. The Actor is at `[rbp + world/travel.actor]`.

Both read the ProgramContext in `rsi`. The server world is told from a client's by the job storage's kind (0 = server);
there the grants are the entity's, none for a rider, and in a client's world the local player's. The map's calls are
covered by an after-hook on the check itself, which applies only the local player's grants; the player system's place
restores what that hook took out before it applies the player's own, so a hosting game's grants never reach a guest.

## The travel action (since 1.0)
Client 27410447 and server 27410843 [static, not yet seen in the game]. Embervale Teleport and Town Portals
(Greeneye0, MIT) showed that a travel starts when a request is written into the player system's input.

One player's pass of the player system (`world.PlayerSystem`, `ProgramContext` in `rsi`): the input component in `rdi`,
the control in `r13`. A travel request is the input's action count (+0x17c) differing from the control's consumed one
(+0x54), with the target entity at +0x174 and the teleporter type at +0x178 (`keen::ecs::TeleporterType`, `Normal`).
`Teleport.Cast` writes all three at `world/TravelAsk` (the compare), with the player's own entity as the target, and
puts the input and the consumed count back at `world/TravelPassEnd`, where every way through a player's pass meets. So a
request is never there between two steps: not when the game refuses it, when the player leaves or dies, or when two
mods ask at once. A request the player made in the same step is left alone.

- `world/TravelStarted` (`movzx ecx, byte [rdi + 0x178]`, after the action was started) tells that the game took it. A
  start with no request of Kiln's is the game's own travel.
- At `world/TravelGateRet` the answer byte of a mod's cast is cleared, or read as the reason when the cast keeps the
  game's rules.
- The action adds `keen::ecs::Teleport` when it is done. Kiln looks on the tick after the step, before the game's
  `teleport` program moves anybody: it writes the target (position, target entity 0, and for its own casts the ground
  search) or sets `applied`, which makes the game drop the component. `TeleportCount` changing means the player arrived.
- The game gives no word when it breaks an action off, so a cast with no component 7 s after it started is over.

## Landing where the ground is loaded (since 1.0)
Client 27410447 and server 27410843 [static, not yet seen in the game]. Embervale Teleport, Town Portals and Hollow
Halls Progression (Greeneye0, MIT) showed that a pending teleport can be left for a later step.

The game's apply step for `keen::ecs::Teleport` (`world/GuardedTeleportUpdate`: client `0x282120`, server `0x92880`)
takes one pending traveller at a time: it skips an applied one (queued for removal), copies the component to its stack, works out
the target (with the target entity, if any) and, for a player's entity (ids 1 to 1023), makes the destination that
player's second streaming point, so the server starts to load it. Then it looks at the ground-search flag. While its own
ground search has no answer it goes straight on to the next traveller and comes back the next step.

Kiln holds a traveller in the same way, at the test of the ground-search flag (`world/TeleportApplyHold`), after the
streaming point is set:

- The component is at `[rbp + world/teleport_wait.component]`, the target at `[rsp + world/teleport_wait.x]` and the two
  values after it (32.32 fixed point; the z slot is `world/teleport_wait.z`), the ProgramContext in `rsi`.
- A held traveller's next instruction is the step's own "next traveller" code (`world/TeleportApplyNext`).
- When a wait ran out and the caller chose to stay, `applied` is set first, so the game drops the teleport next step
  without moving anybody.

`kiln.queries` says whether the destination is loaded (two steps in a row before it is let through). Only the server's
world is held. Nothing is hooked until a travel asks to wait.

The game uses the same component for more than travels: the respawn after a death, bringing a player back when their
time outside the world is over, and getting one out of rock. A travel rule therefore holds only a teleport that comes
within 7 s of that player's `world/TravelStarted`, that `kiln.world` did not push, and not once the player has died. A
traveller who dies while waiting (or, for a travel, gets on a creature) stays: Kiln sets `applied` between two steps, so
the seat of a rider does not take it for a move (`rider_departures.h` looks for the flag to change during the step).

## Sending a player everything near again (since 1.0)
Client 27410447 and server 27410843 [static, not yet seen in the game]. Town Portals (GreeneyeDS / Greeneye0, MIT)
found it: a player's game keeps the server's messages in a short store, and a long stall loses some of them after the
server counted them as delivered, so what they created never arrives.

The server keeps a send factor per player (`world/storage.send_states`, one state each: in use at +0, the player at
`world/send_state.player`, the factor at `world/send_state.factor`), from 0.1 to 1, which scales the distances things
are sent within. The game lowers it for a player whose game reports it is not keeping up, and raises it again later.
The observer list (`world/ObserverList`) reads it once a step, and multiplies it into two distances it loads before its
loop over the players: `world/send.radius_near` and `world/send.radius_far` (constants of the image, 100 and 200 m).
`Players.SendRangeOf` reads them from there; a build that loses them reports 0 metres.

Kiln writes 0 there before the observer list runs, every step for 300 ms (the game raises a 0 back to 0.1 each step),
then puts the factor it found back, unless something above 0.15 is there by then. With nothing sent from further than
0 m, everything that is not always sent is taken away from that player and sent anew afterwards.

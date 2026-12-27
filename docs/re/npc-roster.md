# The NPC roster's unlock cache: every consumer, both executables

Package 17c's consumer audit (chapter 17.3 §2, §3, §8), the gate of the roster's second page. Static reading of the two
executables as files (Capstone over the PE image, the program descriptors as `tools/typegen/catalog.py` reads them);
nothing was run for it. Builds: dedicated server Steam 26430253 (`enshrouded_server.exe` sha256 `f0d824be…`), client
Steam 26430625 (`enshrouded.exe` `5d9ef2f1…`). Addresses are RVAs of those two files. Signatures:
`sigdb/symbols/server.d/quests.json` (feature `quests.npc_pages`; `sigdb/symbols/client.d/quests.json` extends it unchanged).

## The object

`NpcRegistry` is a world singleton (registered by name, once per world: the server's world setup at `0x233ee0`; on the
client the client world's setup `0x3a60b0` and the hosted server world's `0x49be10`). It is not a reflected type
(`keen::NpcRegistry` is unknown to the reflection), so no reflection-driven save or replication path touches it. Its
loader (server `0x96c3a0`, called from the world's system loader `0x23b000` with the systems aggregate's `+0x200`)
builds it from the NpcCollection resource:

| Offset | What |
|---|---|
| +0x18..+0x30 | the NpcCollection resource handle; +0x20 the resource (a BlobArray of 136-byte NpcResource at +0) |
| +0x38 | id map: NpcId (the entry's u32 at +0) to entry index (u64) |
| +0x90 | u16: the knowledge version the cache was computed at |
| +0x98 | the cache, a 16-byte result: u8 status at +0x98 (0 valid), u64 payload at +0xa0 (bit i = entry i unlocked) |
| +0xa8 | item map: the summon tool's ItemId (entry +0x24) to NpcId |

The loader sets the version to 0 and the cache to status 0x10 ("not computed"). Nothing else writes +0x90/+0x98/+0xa0
but `NpcRegistrySetUnlocks` (server `0x96c6a0`, client `0xec4800`), which stores the version and {status 0, payload}.

## The three functions

- `NpcEvalUnlocks` (server `0xa2ef90`, client `0xf0c510`): `Result64* (Result64* out, knowledge context, u16* seen,
  {NpcResource* p, u64 n})`. If `*seen` equals the knowledge state's version: status 6 ("unchanged"), payload 0, `*seen`
  untouched. Else for each entry i: an empty requirement (query id 0) counts as unlocked; otherwise the game's query
  evaluator decides (status 0x1f "unknown" counts as locked; any other error marks the result failed but the loop
  goes on); unlocked entries set bit i with `bts rbx, rsi`, which takes i modulo 64. At the end: failed: status 1,
  payload 0, `*seen` untouched; else `*seen` = the knowledge version, status 0, payload the mask.
- `NpcRegistrySetUnlocks` (above): `void (NpcRegistry*, u64 mask, u16 version)`.
- `NpcIsUnlocked` (server `0x94bf00`, client `0xea4cb0`): `ResultBool* (ResultBool* out, NpcRegistry*, u32 NpcId)`.
  Cache status not 0: status 1. Id not in the map: status 0x1f. Else status 0, bool = `(payload >> index) & 1` with
  `shr rax, cl`, which takes the index modulo 64.

So an entry at index 64 or more both is produced onto bit `index & 63` and is read from it: entry 64 shares entry 0's
state.

## Every consumer

From the program descriptors, every program whose access lists name `NpcRegistry` (nine on both builds), plus every
direct, RIP-relative and data reference to the functions above, plus the holders of the pointer outside programs.

| Consumer | Exe | Where | What it does with the registry | At index 64 and above |
|---|---|---|---|---|
| `npc_unlock_state_server` (write) | server | update `0x1fa330`: version getter `0x1fa349`, span `0x1fa360`, Eval `0x1fa384`, SetUnlocks `0x1fa3a3` | computes the cache, stores it when Eval says status 0 | entry i lands on bit i & 63 |
| `npc_unlock_state_server` / `npc_unlock_state_client` (write) | client | `0x45fb10` / `0x45fa90`, byte-identical bodies; Eval `0x45fb64`/`0x45fae4`, SetUnlocks `0x45fb83`/`0x45fb03` | the same, for the hosted server world's and the client world's own registry | the same |
| `unique_npc_spawns` (read) | server, client | `0x1fb0f0` (body `0x1fb124`), IsUnlocked `0x1fb279`; client `0x4627d0` (body `0x462804`), IsUnlocked `0x462959` | for each entity with ActiveNpcStateSaved: NpcId = FNV-1a of its template GUID; IsUnlocked; status 0 and locked (and no debug override) destroys it; status not 0 is treated as unlocked (kept, subject to the base's duplicate check) | reads bit index & 63: a page-2 NPC takes another entry's bit. Without paging that bit is entries i and i + 64 OR-ed (a locked NPC can be kept: the lab's negative control shows it); with page 0 computed from entries 0 to 63 only and no query hook, an unlocked page-2 NPC would read its page-1 partner's state and could be destroyed |
| `player_assign_npc` (read) | server, client | `0xc4170`; client `0x2d81d0` | item map only (`0x92ff80`, client `0xe88db0`: ItemId to NpcId) | no index involved |
| `actor_spawn_entity` (read) | server, client | `0x454f0`, `NpcFind` at `0x447cd`; client `0x228130`, `NpcFind` at `0x22740d` | entry by id (map +0x38, index × 0x88) | u64 index, no 64-limit |
| `server_cursor_no_prediction` (read) | server, client | `0x9cbd0` (`NpcFind` through `0x1ee6e0`, `0x1ee530`); client `0x297840` (`0x450e30`, `0x450c80`) | entry by id | no 64-limit |
| `client_cursor` (read) | client only (no update in the server exe) | `0x294620`, `NpcFind` through `0x450e30` | entry by id | no 64-limit |
| `fill_ui_npc_directory` (read; the Survivors directory) | client only | `0x45d160`: the roster span `0x45d19a`; per entry the entry's own requirement (entry +0x10) through the knowledge evaluator `0xf0aa20` in two modes | does not read the cache; writes the directory map in G38UiPlayData (a hash map that grows when full) | evaluates every entry itself: no 64-limit in the unlock state |
| `unlocked_recipes_ui` (read) | client only | `0x31b730`: the roster span `0x31bd7b` | entries' assistant flag and workshop id | no index |
| UI code outside programs | client only | 24 functions read the client world's registry pointer that the client world's setup stores in G38UiPlayData+0x4667e8 (`0x3af165`) | `NpcFind` (`0xb32cbe`) and the roster span only; none reads +0x90/+0x98/+0xa0 on it | no index |

Whole-image census (both exes), for an inlined or indirect reader the table could miss:

- references to the six typed functions: only the call sites above; no RIP-relative operand and no data pointer to any of
  them (no function-pointer use).
- a variable-index bit taken from a u64 at +0xa0 (`mov r, [X+0xa0]` followed by `shr r, cl`, `bt r, ...`, `shrx`,
  `bextr` within 8 instructions): exactly one function per exe, `NpcIsUnlocked` itself. No memory bit test (`bt [X+0xa0]`).
- fixed-bit tests at +0xa0..+0xa7 (4 server, 8 client), 16-byte loads of +0x98 (19 server, 41 client) and functions
  reading a byte at +0x98 and +0xa0 of one base (7 server, 14 client): each is another struct (none touches +0x20, +0x38
  and +0x90 of the same base the way the registry is laid out; most are 16-byte-stride copies), and none is reachable
  from the nine programs.

## Verdict

**Static verdict, consumers only: no reader of the value in either executable escapes a second page kept beside the
registry**, with these hooks (this reads the code; it says nothing about the lifecycle: which world owns a registry,
world stops, the loader's reset, worker threads. Those are the service's design, its host tests, the lab and the
guided checks: [services/npcs.md](../kiln/services/npcs.md#the-rosters-size-since-020-dev29)): `NpcEvalUnlocks` (page the
span into runs of at most 64 entries, call the game's evaluator once per page), `NpcRegistrySetUnlocks` (attach the
extra pages to the registry it writes, same thread), `NpcIsUnlocked` (answer an id whose index is 64 or more from the
registry's extra pages, or fail closed with the game's own "cache invalid" status 1, which `unique_npc_spawns` treats
like an unlocked NPC: kept). The cache's only reader in the game is `unique_npc_spawns`, a server-world program; the
client world's cache has no reader in the game at all (the directory evaluates knowledge itself). The cache is derived:
the loader resets it, only the producers write it, only the query reads it, and the registry is not reflected, so
nothing found saves or sends it. What only a run can show: the evaluator's unchanged/error behaviour per page and the
pairing on worker threads (lab), a save and restart (lab: knowledge is what is saved), and on a client the directory,
summon and beds with entries 0 and 64 (guided check `17-roster-client`).

## The summoning menu's lists: 16 entries, no allocator (b335, all six client builds)

The Summoning Staff's screen (`NpcSummonerMenu`, a Play screen) rebuilds, on every frame it is open, **six lists of
villagers on its stack**: three per mode (traders, assistants, and villagers: the NPCs with a workshop id of 0), each a
`BaseDynamicArray<Entry72, 16>`: `{data +0, count +8, capacity +0x10, grow callback +0x18, allocator word +0x20, inline
buffer +0x28}` with room for **16 entries and allocator word 0**. Entries are 72 bytes. The frame function (`0xc4ce60`)
calls the fill function (`0xd38470`; rcx = traders, rdx = assistants, r8 = villagers, r9b = unlocked only), which walks
the roster span (`NpcResource` stride `0x88`: workshop id `+0x1c`, assistant flag `+8`, summon tool `+0x24`; directory
entry stride `0x928`, first dword = unlocked) and pushes one entry per NPC (`0xd85fd0`). At the 17th push the list's grow
callback (`0xb36280`: capacity doubles from `max(capacity, 1)`) jumps to the one function that changes these lists'
capacity, `BaseDynamicArray<T72,16>::changeCapacity(list, newCap, canFail)` at **`0xda0a60`** (four identical copies of it
exist in the executable: `0x3043e0`, `0xda0890`, `0xda0a60`, `0x10ed430`; the six releases at the frame's end
`0xc4f05c…0xc4f0f7` call it with capacity 0). With the allocator word's bits `&~1` equal to 0 and a capacity above 16 it
logs `No allocator set in BaseDynamicArray` (`0xda0bea`) and **faults on purpose** (`mov dword ptr [rax], 0x2a` at
`0xda0bff`: the ACCESS_VIOLATION; in the report the fault is logged about 2.4 s after the fatal line). The frame itself
(`0xc4d827`, into the first list) and `0xd2c720` (called once per list) push more entries through the same push and grow
callback.

**Who reaches `0xda0a60`** (code and data references, every client build): eight code references and no data reference
(the two `.rdata` words that name it are its own chained unwind entries). They are the grow policy's tail jump
(`0xb362be`; the policy's only reference is the frame's `lea` that stores it in the six lists, `0xc4d27f`), the six
releases, and a `ja` in a reserve helper (`0xd98be0`) that nothing references. So the function runs only for the
summoning menu's six lists.

The allocator word is the allocator object's address **or 1** (bit 0: may grow; a word with an address and bit 0 clear
stops the game with a second fatal at `0xda0c0b`). The object's first qword is a table of the engine's allocator
interface. The interface has five slots: the base table at `0x1401380` (pure calls but a default for slot 3) and the TLSF
allocator's table at `0x14013a8` read: slot 0 (`0x313b0`) the deleting destructor `(this, flags)`; slot 1 (`0x8c37c0`)
`allocate(this, size, align, mode, flag)` with mode and flag bytes; slot 2 (`0x8c6990`) `free(this, ptr, flag)` with a flag
byte; slots 3 (`0x8a3b90`, the base's default) and 4 (`0x8c6ff0`) small queries `(this, out) -> out` that fill one byte of
the caller's struct. The grow reaches only slots 1 and 2, through two engine helpers: `0x88d110` (`call [vtbl+8]` with
`this, newCap * 72, 16, mode 0, flag 0`, then a fatal on a null; a list that may fail uses `0x88d370`, mode 4, which these
lists never do) and `0x8a2e70` (`jmp [vtbl+0x10]` with `this, ptr, 0`). It frees the old buffer only when the old capacity
was past 16, and the release (capacity 0) frees the heap buffer the same way; the frame then zeroes the list's callback
and allocator words.

**Why the game never meets it:** its own 35 NPCs fit (at most 17 have no workshop, at most 10 of those unlocked in
practice). A mod's roster NPCs with a summon tool add to the villagers' list: 10 + 31 clones is 41 entries, so the 17th
push needs room the list has no allocator for. With one clone the list holds 11 and the screen opens. What counts is the
**category's** count (villagers with a workshop id of 0), not the roster's total (66 = 35 + 31), and about 7 clones with
ten villagers unlocked already pass 16.

Crash stack of a 31-clone report (requiredfield, Kiln 0.2.0-dev.33.2, build b975a41d = Steam client 27234833): fault
`0xda0bff` ← `0xda0bf8` (the fatal) ← `0xd86006` (the push calling the grow callback) ← `0xd38617` (the fill function) ←
`0xc4d545` (the frame function). Kiln built the arrays right: the list is the game's own and never Kiln's.

**Kiln's fix** (`native/services/quests/summon_room.cpp`, signatures `sigdb/symbols/client.d/quests-summon-room.json`, feature
`quests.npc_summon_room`): on a client where the boot build added roster NPCs, `quests/NpcSummonListGrow` (the
function above) is hooked before it runs (gate function `quests.npcSummonListGrow`): a list that must leave its inline
room (`newCap > 16`, capacity 16, allocator bits 0) gets **Kiln's allocator** (`summon_room_core.h`: an object whose
table has eight slots: Kiln's allocate and free at the offsets the two helpers call, a destructor that does nothing in
slot 0 and the base's default query everywhere else) written into its allocator word, and the game then allocates,
copies and releases it itself. No count is limited. The symbol is named by a capture from the six release calls
(`quests/NpcSummonMenuRelease`; the function's own bytes match four times); the layout constants (capacity `+0x10`,
allocator `+0x20`, inline room 16, inline buffer `+0x28`) and the two slots (`quests/npcsumlist.alloc_slot` 8,
`quests/npcsumlist.free_slot` 0x10, from the helpers `quests/NpcSummonListAlloc` and `quests/NpcSummonListFree`) are read
from the game's code. Host test: `native/services/quests/tests/summon_room_test.sh` (a port of the game's functions as
disassembled: before the fix every case above 16 stops with the game's own message; after it 1, 6, 7, 31 and 1000 clones
run, three frames each, with every block released).

**Every client build** resolves the feature offline (`static`; nothing was run in a game):

| Client | `NpcSummonMenuRelease` | `NpcSummonListGrow` | alloc / free helper | release strategy |
|---|---|---|---|---|
| 26404966 | `0xc412cf` | `0xd86e20` | `0x886780` / `0x89c520` | find[1] (lists 0x20 lower) |
| 26430625 | `0xc413af` | `0xd86f00` | `0x886860` / `0x89c600` | find[1] |
| 27054636 | `0xc4e845` | `0xda0260` | `0x88cc60` / `0x8a2a00` | find[0] |
| 27063612 | `0xc4e7d5` | `0xda0150` | `0x88cc20` / `0x8a2980` | find[0] |
| 27093864 | `0xc4edd5` | `0xda07e0` | `0x88cd20` / `0x8a2a80` | find[0] |
| 27234833 | `0xc4f055` | `0xda0a60` | `0x88d110` / `0x8a2e70` | find[0] |

On each the grow has the same eight references (the policy, the six releases, an unreferenced reserve helper), the
policy is referenced once by the frame, and the helpers are byte-identical (slots 8 and 0x10). On 26430625 the frame's
init (`0xc3f62c`) sets the same six lists (capacity 16, allocator 0) at frame offsets 0x20 lower. A future build whose
code differs turns off only `quests.npc_summon_room`, with a warning in `kiln.log`, and its game behaves as it always did.

## The journal's lists of NPCs: 64 entries, no allocator (client builds 26404966 to 27410447)

The journal's NPC Directory (the game's log: `Journal: Opened Npc Directory`) is drawn by client 27410447 `0xc54070`. It
lists **one tab's** NPCs in a `BaseDynamicArray<NpcResource const*, 64>` on its stack: `{data +0, count +8, capacity
+0x10, grow callback +0x18, allocator word +0x20, inline buffer +0x28}` with room for **64 entries and allocator word 0**
(setup `0xc541cf`). For each roster entry it pushes the NPC when the directory map says it is **unlocked** (an entry with
no unlock requirement always is), it has a summon tool (`+0x24`) and it belongs to the open tab: crafters (workshop id
`+0x1c` set, assistant flag `+8` clear), assistants (workshop and assistant) or villagers (workshop id 0). **Placed or not
makes no difference**, and the tab the page starts on is the first, crafters. At the 65th push the grow callback
(`0xb357c0`: capacity doubles) jumps to `changeCapacity` for this type at **`0xd9c390`**, which finds no allocator, logs
`No allocator set in BaseDynamicArray` and faults on purpose: the summoning menu's fault in a second list.

The journal's **document browser** (`0xc82350`) builds a second list of the same type with the same callback (setup
`0xc82922`): the crafters with a summon tool, **unlocked or not**. It frees a grown buffer itself (`0x8a2f00`).

**Who reaches `0xd9c390`** (every client build): the callback's tail jump, the page's release (capacity 0) and a `ja` in a
reserve helper that nothing references; no data reference. The callback is stored by exactly those two lists.

**How many fit.** The game has 35 roster entries, 28 with a summon tool: 11 crafters, 7 assistants, 10 villagers. So with
all of the game's own unlocked a tab holds 53 more crafters, 57 more assistants or 54 more villagers; the document
browser holds 53 more crafters. A mod's clones of townsfolk have no workshop and are all on the villagers tab. The roster
holds 128 (35 of the game's and 93 of mods), so a mod can fill any of the tabs past its room. A report: 72 added
townsfolk with no unlock requirement, 82 entries on the villagers tab.

**Kiln's fix** (`native/services/quests/directory_room.cpp`, signatures `sigdb/symbols/client.d/quests-directory-room.json`,
feature `quests.npc_directory_room`): the summoning menu's way (`summon_room_core.h`, unchanged, with 64 as the inline
room). On a client where the boot build added roster NPCs, `quests/NpcDirectoryListGrow` (`0xd9c390`) is hooked before it
runs (gate function `quests.npcDirectoryListGrow`); a list that must leave its inline room and has no allocator gets
Kiln's, and the game allocates, copies and frees through it (engine helpers `0x88d1a0` and `0x8a2f00`, the summoning
menu's: slots 8 and 0x10). No count is limited. The function is named from the page's setup (`quests/NpcDirectoryListSetup`,
then the callback it stores, then that callback's tail jump). Host test: `native/services/quests/tests/summon_room_test.sh`
(`directory_room_test.cpp`: the service itself hooked into a model of the page and the browser; without it 55 added
villagers stop the model with the game's own message, with it 72, 200 and 1000 run). **Not yet seen in a real game.**

**Every client build** resolves the feature offline (`static`; `tests/directory_room_sigdb_test.py`):

| Client | setup | grow callback | `NpcDirectoryListGrow` | alloc / free helper |
|---|---|---|---|---|
| 26404966 | `0xc4609b` | `0xb2e9b0` | `0xd82680` | `0x886780` / `0x89c520` |
| 26430625 | `0xc4617b` | `0xb2ea90` | `0xd82760` | `0x886860` / `0x89c600` |
| 27054636 | `0xc538ef` | `0xb34f90` | `0xd9bac0` | `0x88cc60` / `0x8a2a00` |
| 27063612 | `0xc5387f` | `0xb34f30` | `0xd9b9b0` | `0x88cc20` / `0x8a2980` |
| 27093864 | `0xc53e7f` | `0xb35480` | `0xd9c040` | `0x88cd20` / `0x8a2a80` |
| 27234833 | `0xc540ff` | `0xb356f0` | `0xd9c2c0` | `0x88d110` / `0x8a2e70` |
| 27410447 | `0xc541cf` | `0xb357c0` | `0xd9c390` | `0x88d1a0` / `0x8a2f00` |

**The other places a longer roster reaches** (static, client 27410447 and server 27410843):

| Place | Its list | With a longer roster |
|---|---|---|
| Summoning menu (`0xd38470`) | 16, no allocator | grows through Kiln (above) |
| NPC Directory page and document browser | 64, no allocator | grow through Kiln (this section) |
| The directory's map (G38UiPlayData; filled by program `0x463460`) | hash map with an allocator | grows |
| Map screen's NPC marks (`0xc43c20`, `0xd77880`) | asked to grow with "may fail" | warns `Too many NPCs for mapRelevantNpcs` and goes on |
| NPC speech bubbles (`0xb3fa90`) | fixed pool | warns `too many NPC speech bubbles` and goes on |
| HUD interaction, play state, world statistics ("assistants n/m") | none: counts | no list |
| Workshop screen, quest journal, recipe list | none: one entry looked up | no list |
| Unlock state programs | the game's one u64 | Kiln's second page (up to 128) |
| Server: bed assignment (`player_assign_npc`, `npc_bed`, `base_register_npc_bed_server`) | per action or per NPC | does not collect the roster |
| Server: `unique_npc_spawns`, `npc_behavior`, `npc_active_behavior`, `npc_shelter`, `animal_behavior` | per NPC; their small lists hold one NPC's action data or nearby players | does not grow with the roster |

## Summoning Staff decisions on the server

Static trace on server 27235125 and client 27234833. Addresses below are RVAs. On the client, the menu fills
72-byte rows at `0xd38470`. It reads the roster tool item at entry +0x24 and writes it to row +8. The selected
row's +8 goes from `0xc4ec4e` to `0xd88110` at `0xc4ec6d`, which queues UI command 0x4e (selection byte +1,
item +4). The range control separately calls `0xd8d300` at `0xc4ed67` with an NPC id and a float (command
0x5a). Neither is an authoritative placement. See [the tool's two sequences](creatures.md#76-recruitable-npcs-rescue-summon-beds-uniqueness-dis-data).

| Decision | Server | Hosted server | Evidence |
|---|---|---|---|
| Prepare the actor spawn | `0x404d0` | `0x224970` | Current item from actor +0x38 goes to params +0x98. A null event template takes the held item's template at +0x3c4. |
| Apply the spawn | `0x431c0` | `0x2275c0` | Reads the GUID at params +8. Its FNV-1a id goes to NpcFind at `0x455ed` / `0x2299ed`. |
| Existing survivor | `0x45606` | `0x229a06` | The base registry returns a live id. Queue a Reset (0x4b001be5, 72 bytes) with the 56-byte transform at params +0x18. A miss takes CommandCreateEntity. |
| Caller tests success | `0x47297` | `0x22b697` | A zero byte leaves the success accumulator unchanged. Refusal returns zero before the builder, so neither branch can run. |
| AssignNpc | `0xc5c20` | `0x2db2d0` | Sequence event 0xc8407ec1 reads the held item and the selected bed. Immediately after NpcFromTool at `0xc5d32` / `0x2db3e2`, r13 holds the program context, edi the bed, eax the roster id. Zero skips this event before either endpoint is changed. |

The placement hook tests the exact roster id and tool pair, so the same action's VFX goes through. Both hooks
check the job's storage against the server world and confirm the current entity in the player snapshot. The host's
client storage cannot qualify. The original game's UI may still show a placement effect. Live client presentation
after refusal remains unverified.

**Hotfix 9 (`27410843` server / `27410447` client, svn `1326332`):** verified offline via `sigdb_check.py --fptool`
across all 13/13 images (`survivors.staff = true`, `survivors/StaffBed` site contract `match`). Normalized
disassembly of `survivors/AssignNpcProgram` (661 B, 143 insns), `spawn/ActorSpawnEntity` (12,219 B, 2,444 insns)
and `items/ActorSpawnUpdate` (4,834 B, 958 insns) is instruction-for-instruction identical to `27235125`/`27234833`:
server `ActorSpawnEntity 0x43210`, `AssignNpcProgram 0xc5c70`, `StaffBed 0xc5d82`; client `ActorSpawnEntity 0x2275c0`,
`AssignNpcProgram 0x2db2d0`, `StaffBed 0x2db3e2`; constants `8 / 24 / 152 / 0xe195c0 / 8`.

## How to repeat it

`tools/typegen/catalog.py` finds the programs; the audit scripts of the package (outside the tree) did the reference
census, the reachability walk (calls, jumps, fall-through chunks and function-pointer LEAs from each program's update to
depth 4) and the shape census. A new game build needs the census again before the second page is trusted: the
signatures (feature `quests.npc_pages`) only say that the four functions are still there.

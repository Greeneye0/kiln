# World saves on the dedicated server (svn 1285601)

Evidence for `kiln.saves` (native/services/saves, managed/services/Kiln.Saves). Build: dedicated server svn 1285601
(Steam build 26404334, exe sha256 `c5c9fe50…`), image base `0x140000000`; addresses are RVAs. Old build 1273043
(that build's exe) in brackets where it was checked. Static analysis: python capstone,
a `.pdata`-based caller walk (`E8 rel32` scan + chained unwind info), `tools/sigport/sigdb_check.py`. Runtime: lab
`saves` (a copied save, world `11111111-2222-4333-8444-555555555555`), no player, test mod
`mods/tests/saves-test`. Starting point: EMF 0.3.3 docs (MIT) `engine_parts/re_saves.md`, `plumbing.md` 3.2-3.5,
`ENGINE_MAP.md` (client builds 1269579/1273043).

## Functions

| Name | RVA [1273043] | Signature / role | Source |
|---|---|---|---|
| requestServerSave | `0x7b9390` [`0x7afea0`] | `void (GameServerInstance*)`: if `inst+0x18AA == 0`, save state `ss+0x78 == 0` and `ss+0x70` bit 2 (world running): sets bit 0 (pending), copies the play time `inst+0x17B8` to `ss+0x80`, state 1, `inst+0x17B0 = now` (ns, `0x55cf40`). `ss = *(inst+0x20)` | disasm; EMF pattern |
| serverInstanceTick (Run) | `0x7bbeb0` | per server tick: ECS world update `0x6c8e40` (which calls SimStep `0x6c8f10`) at `+0xc64`/`+0xd16`, then serverSaveTick at `+0xdbb`, then the autosave timer at `+0xfad`: `if (now - inst+0x17B0 > 0x6FC23AC00 /*30e9 ns*/) requestServerSave(inst)` | caller walk |
| serverSaveTick | `0x7c2d00` | `(result*, saveSys, ctx, u8 shutdownFlag = inst+0x1820)`; runs serverSaveStateMachine `0x7c3aa0` (which waits for the previous Save2 job `0x734270`, snapshots the ECS world `0x62df70` = ecsCreateSavegameSnapshot, hands the blobs to Save2) | EMF patterns, caller walk |
| save2WriteWorld | `0x72cb30` [`0x724360`] | `void (Save2System*, sd2User*)` on the Save2Thread (called once, from its loop `0x729620`). Writes `<saveDirectory>/world<N>.ksd` and its `backup/` copy | EMF pattern |
| loadSavegameStep | `0x7b1a10` [`0x7a8780`] | `KeenResult* (out, inst)`: instance state 3; `out->code` 1 while loading, 0 once (called from `0x7bd610`) | EMF pattern |
| serverShutdown (state 6) | `0x7b9060` | first call: `inst+0x1820 = 1`, `requestServerSave` unless `reason == 2`, then the final client saves (`0x70eaf0(save2, handle, flag)` for the 16 player records at `inst+0x1E0`, stride `0x148`); returns "busy" while `ss+0x70` bit 0 or `ss+0x78` is set or a player's final save runs, with a 10 s limit (`0x2540BE400` ns) | disasm |
| message dispatcher | `0x7bdb20` | a jump table on the message type; one case sets a player record's state 3 (in game) to 4 (removing entity) and calls `requestServerSave`: the game saves when a player leaves | disasm |

`requestServerSave` has exactly these three callers on both builds. Kiln tells them apart by the return address
(sigdb symbols `saves/RetAutosave` `0x7bce74`, `saves/RetShutdown` `0x7b90bb`, `saves/RetPlayerLeave` `0x7be2df`
[`0x7b3904`, `0x7afbcb`, `0x7b4d6f`]); its own calls set a thread-local reason first.

### Order inside one server tick
1. ECS world update → SimStep (Kiln's Pre, the step, Kiln's Post).
2. serverSaveTick: a pending save is snapshotted and handed to the Save2Thread here.
3. Autosave timer → `requestServerSave`.

So a save requested by the timer in tick N is snapshotted in tick N+1, after that tick's sim step. Kiln's hook on
`requestServerSave` runs on the server thread, which is the tick thread (`saves: world loaded: ... server thread 388
(tick thread)`), so `WorldSavingEvent` handlers run before the snapshot. Kiln calls `WaitWorldJobs(world)` first
(SimStep returns with grid jobs running), which makes the handler context equal to Post.

## Layouts

- **GameServerInstance** (unchanged from 1273043): `+0x20` ServerSaveSys*, `+0x1C8` Save2System*, `+0x1754` u16 world slot
  id, `+0x1756` u8 slot valid (0 = adventure), `+0x17B0` i64 last save request (ns), `+0x17B8` play time (ns),
  `+0x1820` u8 shutting down, `+0x18AA` u8 "no saves" (requests refused while set), `+0x18C0` u8 new world.
- **ServerSaveSys**: `+0x08` Save2System*, `+0x70` flags (bit 0 pending, bit 1 enabled, bit 2 world running, bit 3 error),
  `+0x78` u8 state (0 idle, 1 requested ...), `+0x80` play time copy, `+0x498` u64 count of failed tries (below).
- **Save2System on the dedicated server** is not the client's layout (EMF's `+0xB7287`/`+0xB728C`/`+0xB7294`/`+0xB72A4`
  are client offsets): `+0xDF` u16 world slot id, `+0xE4` u64 result of the last world job (byte 0: 0 = ok; 3 while
  writing), `+0xEC` 16-byte world GUID, `+0xFC` u32 revision (`+0x10` from the GUID; `save2WriteWorld` builds the
  container ref with `rev + 1` and stores it back only on success, `0x72dbe6`). Captured as sigdb holes from
  `save2WriteWorld` itself (EMF's "code offsets" idea): `mov [rcx+0xE4], rax` at `+0x5a`, `lea rsi, [rdi+0xEC]`,
  `movzx eax, word [rdi+0xDF]` at `+0x2c7` and `+0x36e`, `mov eax, [rsi+0x10]; inc eax`.
- **Slot id**: low byte = index + 1, high byte = storage (0 Local). The lab's world is `0x0001` = `world0.ksd`.
- **World file header** (`<saveDirectory>/world0.ksd`): `"SV2C"`, `+0x0C` GUID (Windows byte order, .NET
  `new Guid(bytes)`), `+0x1C` u32 revision, `+0x20` u32 UTC seconds of the write. `backup/world0.ksd.backup-0` has the
  same revision as the main file (the game writes both); `backup-1..9` are older revisions at uneven spacing.
- **How the world file is replaced** (read on server 27410843 and client 27410447, same code): in place. The container
  write (`0x98ce90` [client `0x1069c90`]) opens `world<N>.ksd` itself (`0x5c3150` mode 3: `CreateFileW` with `GENERIC_WRITE`,
  `FILE_SHARE_READ`, `CREATE_ALWAYS`), so the file is emptied, then written from the start with `WriteFile`; the `backup/`
  file follows the same way. There is no temporary file and no rename (`MoveFileExW` only moves old saves when they are
  migrated). A reader that is open meanwhile doesn't stop the game (it has to share writing), but sees the new bytes: an open
  handle or a hard link doesn't keep the old save. With Steam Cloud the write goes through `ISteamRemoteStorage::FileWrite`;
  how Steam replaces the file isn't known.
- All of it resolves on both builds without edits (`sigdb/symbols/server.d/saves.json`, 13 constants, 9 symbols).

## The save buffer (client 27410447 / server 27410843, static)

The game has one buffer for a world save: **64 MiB** (`0x4000000`), allocated once when SaveData2 starts (client
`0x1067fae`/`0x1067fdb` in `0x1067a50`, server `0x98b1ae`/`0x98b1db`; object `+0x1200` data, `+0x1208` capacity;
sigdb `saves/container.buffer`). The whole container is built in it, then written.

- **Too big to write:** the stream writer is bounded (`0x8a9f30`). Running past the end logs
  `[savedata2] Blob write stream error: eof reached` (`0x1064000`) and the world write returns KeenResult 11,
  "eof reached" (`0x8a3f90`). This happens before the world file is opened, so the file keeps the save before.
- **Too big to read:** loading reads a file into the same buffer and refuses a larger one:
  `[savedata2] File container '%s' too big (%'u)` (client `0x106de00`), `Steam file '%s' is too big` (`0x106e740`).
  **So the buffer is not made bigger:** a file over 64 MiB could be written and then not loaded by any game without Kiln
  (a player, or a dedicated server).
- **What fills it:** the container is `"SV2C"` (`+0x08` u32 file size, `+0x28` u32 directory offset, `+0x2C` u32 blob
  count), the blobs, then a directory at the end: 40 bytes, 20 bytes a blob {name offset from the entry, name length,
  blob offset, size, checksum}, the names. (The directory offset counts from its own field, which gives these 40 bytes: the
  blobs lie end to end from `+0x30` and can reach into them; the entries begin at the next multiple of 16.) The blobs `base00`, `base01`, ... are one per base record (terrain and
  water). In two world files looked at (13.7 and 31.2 MB) they were 98-99 % of the file. kiln.saves reads this
  directory after a save to say how full the buffer is (`save_budget.h`).

## Failed saves: the retries (client 27410447 / server 27410843, static; the retry itself seen in a player's log)

serverSaveTick: an error result sets flags bit 3. With saves enabled (bit 1) and `ss+0x498 < 5` (client `0xe877e7`,
server `0x7cd6d7`: `cmp rax,5; jae`), it counts, clears bit 3, sets bit 0 and state 1 and logs
`[server] Failed to Save. Retry %k`; the next tick takes a new snapshot (no new `requestServerSave`). The next failure
after five retries clears bit 0, leaves state 0 and returns `0x11`; the caller (client `0xe81742`) calls `0xe7dec0`
with kind 2, which sets the stopping flag (`+0x1820`) and **skips the final save**: what was played since the last good
save is gone.

**The count is never set back by a save that works.** The only other write to it found (a scan for the displacement) is
the ServerSaveSys constructor (client `0xe718ae`, server `0x7b6dee`), so five retries have to last a whole hosting
session. Kiln.saves sets it back to 0 at the next `requestServerSave` with no save running or pending and the last
world write worked (`give_retries_back`; sigdb `saves/ss.retries`, `saves/ss.retry_limit`). Bit 3 has to be clear too:
it stays set once the game has given up, and tries can fail before the write (result of the snapshot step), which leaves
the last write's good result standing.

**What a result of 0 means.** The write (client `0xe39d70`) stores the result at save2 `+0xdc44` only after the container
is committed (`0x10646c0`, `0x1069c90`) and the file written and closed (`0xf80170`: `WriteFile` in a loop; a write of
nothing and a failed `CloseHandle` are errors; with Steam a failed `FileWrite` is 0x11). The save thread marks itself done (`+0xdc3c` =
4, `0xe35b1a`) after the write returns, so Kiln's after-hook has run before the server step sees the result: a retry
can't start, and a new save can't be accepted, before Kiln has noted how the last write ended.

The sigdb patterns `@saves.save_buffer` and `@saves.retries` match once on each of the six client and five server
builds on file.

## What a save looks like (lab, kiln.log)

```
saves: save #2 accepted (autosave, revision 3007 next, step 988, handlers run now, before the game's snapshot)
saves-test: INFO Saving Autosave revision 3007 (before snapshot: True, step 988): counter -> 1
saves: world written: revision 3007, world0.ksd, header ok (rev 3007, 1793770110), 119.9 ms after the request (autosave save #2, Save2Thread 384)
saves: save #4 accepted (request, revision 3008 next, step 992, ...)
saves: world written: revision 3008, world0.ksd, header ok (rev 3008, 1793770110), 46.9 ms after the request (request save #4, Save2Thread 384)
saves: save #10 accepted (shutdown, revision 3011 next, step 1210, ...)
saves: world written: revision 3011, world0.ksd, header ok (rev 3011, 1793770119), 56.6 ms after the request (shutdown save #10, ...)
```
- Autosaves come every 30 s (the timer resets on any request, including Kiln's). A request to file complete took
  30-120 ms; the file's header revision always equalled the Save2System revision read in the hook.
- The game logs nothing for a world save; `[server_save] Clear Chunk Persistent Data` appears only at load/shutdown.
- Refused requests (`Refused = 1` at boot) are the timer's calls before the world runs (flag bit 2 clear).
- The shutdown save comes ~100 ms after `[app] Trigger gameflow shutdown, exit: Ctrl_C`, inside the 218 ms the game
  spends in its Shutdown state. Kiln.Host unloads mods on the stop signal before that (`lifecycle: SIGINT received;
  stopping mods ...`), so Kiln.Saves gives mods the shutdown `WorldSavingEvent` at `ServerStoppingEvent` instead.

## Entity identity across a restart (for EntityData)

The game has no persistent entity id: loaded entities are renumbered (from 1025 on the client, EMF), the save keeps
template + CurrentTransform + a few components (EMF: CurrentTransform, OverrideLevel, CustomPlayerString,
BaseIdComponent), and Kiln's SpawnTime marker is not restored (docs/re/spawn.md, Persistence). Templates with the
DoNotSave tag never reach the save (3,654 of 12,269; most enemies, the generic loot pickup). Kiln therefore keys an
attachment by **template GUID + position at the save** and matches loaded entities of that template: props come back at
exactly their saved position (matched within 0.5 m), creatures/NPCs within 16 m (nearest unclaimed). Villagers are
unique per template (EMF ENGINE_MAP), so the radius is not a problem there. Player entities are slots (1..16) and map to
the player's Steam id instead.

## Verified in the lab (saves-test, 8 boots, 54 PASS / 0 FAIL)
- SIGINT restart: `the world file's revision 3012 is the shutdown save (ledger: {"rev":3012,"counter":6,...,"reason":"Shutdown"})`,
  `mod data generation 3012 (Exact, 0000003012-1793770317.json, 3 bundles)`.
- kill -9 during back-to-back saves (512 KB payload per save), three times: `after kill -9 #1: world file revision 3047,
  mod data Exact generation 3047: counter 41 (ledger 41) ... ledger sha match True`; in an earlier run two of three
  kills landed between the world write and Kiln's confirmation and loaded `(Staged, 0000003070.pending.json)` with the
  right data. A kill during a blob write left `….json.tmp-252-137` (144 bytes, never referenced); no manifest or blob
  was ever torn (`sidecar intact: 36 manifests, 108 blob references, 0 bad`).
- Restore of a Kiln backup at boot: `saves: restore applied before the game started: 20261104-053120-t1 (2 files)`, then
  `world file revision 3009 = backup t1's revision 3009`, `mod data generation 3009 (Exact, 0000003009-1793770280.json)`.
- The game's own backup file of the abandoned timeline (`world0.ksd.backup-3`, revision 3136, written before the restore)
  put in place offline: `mod data generation 3136 (Exact, 0000003136-1793771327.json)`, counter = ledger. Revision
  numbers repeat across timelines; the file time in the manifest name tells them apart.
- Entity attachments: a saved barrel `(was 2542) is back as entity 1311 with its attachment`; a Vukah's (DoNotSave) was
  session only; a destroyed barrel's attachment was dropped within 2.5 s.

## Old-format saves: the `migrated` folder (client 27410447, static; seen in players' logs and save folders)
At its start the client turns saves of the old format (`<hex8>`, `-1` to `-9`, `-index`, `_info`, `characters`) into `world<N>.ksd`
and `character<N>.ksd` and moves the old files into a folder `migrated` beside them (log tag `[savedata2-migration]`).
- **Two searches, both only for this**, called from `0x1067750` alone. The local one (`0x1064750`) walks one folder with
  FindFirst/FindNext and skips every entry that is a folder (`0x10648b0`). Steam's (`0x1065af0`) goes through
  GetFileCount/GetFileNameAndSize and skips every name with a `/` (`0x1065bf0`). Neither sees a file in `migrated`. In 112 game
  logs with the tag, no line names a file with a folder in its path.
- **The mover** (`0x106ac30`): local files go with `MoveFileExW`, flags 9 (replace existing, write through), so a file of the same
  name in `migrated` is replaced. Steam's (`0x106b520`) are written to `migrated/<name>` with FileWrite, the old file is deleted
  with FileDelete, and Steam is told to forget the new one (FileForget): it stays on this PC and is in no cloud.
- **The search takes more than saves**: any other short name in the folder too, a player's own `world0.7z` or
  `characters.backup` as well as a `.character0.ksd.kiln-editor-lock` that Kiln's editor left there (log: `Add container steam file`).
- Not looked at: three more callers of the file helper `0xf75b20` (`0xacb660`, `0xef6160`, `0xf66f90`), and a restore of these files
  with Steam running (they should raise no cloud conflict, as Steam doesn't sync them).

## Placed things and chests (server 27410843 / client 27410447, static; the box's round trip in a lab)
Read for furniture that holds items (`saves.furniture`, `native/services/saves/furniture*.{h,cpp}`). Names are sigdb's (`sigdb/symbols/server.d/furniture-save.json`);
the client has the same code, a hosted world runs it.

- **Who writes a placed thing.** Each template has a family (`TemplateFamily`: Animal, Altar, Container, Factory, ... Prop, Sign, ... Tombstone, Water; None is never saved).
  `saves/WritePiece` (server `0x730a40`, client `0xe36fc0`) gets the thing, its row and the family as a plain number and calls that family's writer. Two callers: a walk over
  a base's box, and jobs over chunks for the things marked as changed. The mark is set for a list of component types that is one for the whole world, on the thing or, through
  an inventory's pages, on its owner: a cabinet whose items change is marked like a chest. Writers run one after another under a spin lock, on worker threads too.
- **Failure of one piece.** The batch at server `0x7306f0` / client `0xe36c70` continues after a piece returns an error. The chest writer may have
  already discarded the old pages. `saves/FurnitureWriteResult` at `0x733487` / `0xe39e37` sees the serializer's return buffer in RAX, the local
  at `rbp-0x70`. On a failed conversion Kiln changes a successful status byte to the game's `saves/chest.full`. The next instructions release
  the snapshot and test that byte. The failure path copies the result, reports failure and skips file creation. A retry can use the same damaged
  record map, so the block lasts until a new world session. Never reset it on a mod reload or a stop request.
- **One record each.** The save being built keeps one handle for a thing (family u8, slot u16, turn u32, block) in one map. A writer that finds a handle **doesn't compare its
  family**: the chests' writer (0x88 bytes a record) on a prop's handle (0x78) would write past the record. `saves/TakeOutRecord` (server `0x72e870`) takes a record out by its
  own family and forgets the handle. So: the old record out, then the other writer.
- **Space for chests.** The map at save +0x178 is shared across the world. Insert (server `0x714720`, client `0xe157b0`) grows it at the
  threshold. Rehash (`0x73eb40`, `0xe47410`) quadruples the bucket count below 0x20000 buckets and doubles it thereafter.
  Chest 121 needs another 0x4000-byte block (`0x6e8477`, `0xddbdd7`). The game takes one from the pool or allocates more.
  Writer error 0x27 (`0x6e84a8`, `0xddbe08`) means it could not get the record. There is no fixed chest quota per base.
  This happens before file serialization. A failed rebuild can already have freed a prior inventory's pages.
- **What a prop's record has:** transform, template, `UsedItem`, `KnowledgeTrigger`, the interaction lock, a bed's villager. No inventory and no name.
- **A chest's record** (`saves/chest.*`): the transform, the name's id at +0x38 and whether there is one at +0x40, `UsedItem` at +0x48 (+0x4c), the lock, the area deposit's
  switch, the loot lock, the template's place + 1 at +0x56 (0: none), the inventory at +0x58. While it is built the inventory is a chain of pages (8 slots each, 0x38 bytes a
  stack); in the file it is a number of pages and a range of the file's list of stacks. The file's GUID comes from the place, so another place is another template.
- **A name** is the FNV-1a 64 of its UTF-8 text. The text is in a table of the world's strings, with a count of the things that use it.
- **The way back.** `saves/ChestReader` (server `0x7bb470`) copies the template's GUID, makes a list of parts, and calls the function that makes a placed thing at
  `saves/ChestReaderCreate`. A thing's components are its template's plus that list. A template the world hasn't got makes nothing, and what it held is gone.
- **Slots.** The loader makes as many pages as were saved and puts every stack in its slot. The inventory's setup then adds what is missing up to the slot number of
  `InventorySetup`. With **more** pages than that number it adds until there are 16. In a lab 8 stacks in the 16 slot box, 48 in the 56 and 120 in the 72 went through two saves of
  the game alone, each in its slot, each box once, with the cabinet's item still its `UsedItem`; a world read twice had 128 slots where 8, 48 and 120 were meant.
- **`ItemState` isn't saved.** The mark "new" (`ItemStateFlag.IsNew`, bit 6) is gone after any load, in the game's own chests too; level, rarity and the rest are.
- **Taking down and breaking.** The server's dismantle tool refuses a thing with something in its inventory. A hit is refused with `InventoryFlags.IndestructibleWhileNotEmpty`. The
  game's undo picks a thing up without looking (`gameplay/PickUpProp`).
- **When.** A dedicated server names its save in its first steps, has its registries a step or so later, and reads the placed things some 240 steps after that. In a lab a
  requested save was on disk 117 ms after the request. A server killed 50 ms after the request, the save accepted and not written, came up with the world as it was before
  the change; one killed after 300 ms with the world after it.
- Not looked at: a server killed in the moment the file itself is written, and what the game does with a world file that was cut off while it was written (the `backup/` copy).

## Safety notes
- Never write into the save folder's root: the game's migration scan moves unknown short file names there
  (EMF `re_saves.md` §4). Kiln's sidecars live in `kiln/data/worlds/<id>/`, backups in `kiln/backups/`.
- Restores replace `world<N>.ksd` only from `kiln_plugin_main`, before the game's entry point (it has not opened its save
  yet); the files replaced are copied to `kiln/backups/_before-restore-<stamp>/` first.

## Open questions
- `inst+0x18AA` (requests refused while set): when is it set? Not seen set on the dedicated server.
- The dispatcher's message type for the "player left" save (no client in the lab: client checklist).
- Not seen in a running game: Kiln's setting the retry count back, its save-size lines, and a retry's mod data and
  storage batch (unit tests only). The lab for it: `mods/tests/bigsave-test/drive.py` (its first lines say how to run it;
  it makes a save fail by holding the world file open without sharing it for writing).

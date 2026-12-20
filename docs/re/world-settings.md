# World settings: hosted-world saves, named presets and the difficulty menu

Client build 26430625 (`enshrouded.exe` sha256 `5d9ef2f1…`, image base `0x140000000`, RVAs below). Static analysis only
(capstone over the PE image, a `.pdata` caller walk, `tools/sigport/sigdb_check.py`); the game was never run. A read-only
copy of the exe: `/mnt/Dongus/kiln-wave/sfi/out/binaries/client-26430625/enshrouded.exe`. For the dedicated server's
settings (the live block, the reflection, `enshrouded_server.json`) see [settings.md](settings.md); this page is what
`Settings.Save()` does on a client-hosted or single-player world (feature `settings.world_save`,
`sigdb/symbols/client.d/settings.json`, `native/services/settings/world_save.cpp`).

## 1. Where a hosted world's settings live

Four copies of the same 144-byte block:

| Copy | Where | Who writes it |
|---|---|---|
| The world's own settings | the world's save slot record in the game's save system (Save2): record `+0xD8` (144 bytes), its `gameSettingsPreset` at `+0xC0` | the world menu's difficulty dialog (section 2), written to the slot by the slot pump (section 3); read back from disk when a world is left (section 3b) |
| The running world's copy | Save2 `+0xB7370` (144 bytes), its preset `+0xB7358`, for the world the save system loaded (slot id `+0xB7297`) | filled from the slot's file only when the world loads; **the world's own saves write the slot's settings from it** (section 3b) |
| The session's host settings | the client app's session object `+0x35080` (144 bytes), preset `+0x35110`, "set" byte `+0x35118` | filled from the world's record when the world starts (section 1, below) |
| The live block | the GameServer instance `+0x1758` points at the session's host settings: the same memory | kiln.settings' `Set`, the in-game admin action (`admin_player`) |

So kiln.settings' live writes change the session copy only. Nothing copies that back into the world's record or the
running world's copy: the record changes only through the difficulty dialog's message (section 2), the running copy
only at the world's load, and the dedicated-server path (`enshrouded_server.json`) does not exist on a client.

### The save slot record (Save2 world slot)

`ResolveWorldSaveSlot(save2, slotId)` `0xE16520`: record = `save2 + 0x990 + storage * 0xE60 + (index) * 0x170`, where the slot
id's high byte is the storage (`< 2`, checked by `0xEA52C0`) and its low byte is `index + 1` (`index < 10`, `0xE165BF`).
Record (`0x170` bytes):

| Offset | Field | Evidence |
|---|---|---|
| `+0x00` | u8 state: 0 empty, 2 loaded (clean), **4 changed** (the save system writes the slot), 6 delete; 2..6 count as loaded (`0xDEA1B0`'s table; 27054636 adds a loaded state 7: 2..7, `0xE066B0`) | `0xE23B83` / `0xE1523E` / `0xE23485` set 4 after a change; `0xE28284` sets 2 when it takes the record; `0xDDCD08` sets 6 |
| `+0x58` | the world's name: `{char* data, u64 length, u64 capacity, grow fn}` | rename (app message 0x18) `0xE151E0`: `lea rcx,[rbx+0x58]` then the string assign `0x2AE910`, then state 4 |
| `+0xC0` | u8 `gameSettingsPreset` (0 Default … 4 Custom) | getter `0xDE77B0` (`movzx eax, byte [rbx+0xC0]` at `0xDE77F2`) |
| `+0xC8` | u64 (written by `0xE23430`, then state 4) | not needed here |
| `+0xD8` | the world's `keen::ecs::GameSettings`, 144 bytes | getter `0xDE7750` (`lea rcx,[rbx+0xD8]` at `0xDE7790`); the store `0xE23AC0` |

The save system knows the current world: u16 slot id at `save2 + 0x1192BB`, a "set" byte at `+0x1192BD` (both read by
every current-world accessor: `0xDE7750`, `0xDE77B0`, `0xE23AC0`, `0xDDCC80`; set by `0xE23A50`, app message 0x16).

### The server world's instance (how it maps to the record)

The play state (`0x854250`) starts the server with parameters built at `0x854F45`–`0x855138`: the settings pointer is
`session + 0x35080` when its "set" byte (`+0x35118`) is 1 (`0x854FA7`–`0x854FB2`), the preset `session + 0x35110`
(`0x854FB6`), the slot id `session + 0x35078` and its "set" byte `+0x3507A` (`0x8550C4`–`0x8550F3`, logged `[play] Load local
save Slot: '%k'`); `StartScene` `0xE5D2C0` queues them (command 4, `0xE58FC0`); the server manager (`0xE61110` →
`0xE5D390`) passes them to `InstanceInit` `0xE4F4B0`, which copies:

| Instance | From | At |
|---|---|---|
| `+0x1754` u16 world slot id, `+0x1756` u8 slot set (0 = an adventure) | start parameters `+0x1C` / `+0x1E` (InstanceInit's `+0xA0` / `+0xA2`) | `0xE4F627`, `0xE4F637` |
| `+0x1758` the settings block pointer, `+0x1760` the preset | start parameters `+0x00` / `+0x08` (InstanceInit's `+0xA8` / `+0xB0`) | `0xE4F649`, `0xE4F65D` |
| `+0x1C8` the save system (Save2): the object the app's message handler passes to the store (`app+0x140`, `0x873FBB`) | the start parameters' `+0x68` points at `{play+0x138, play+0x130, play+0x140}` (`0x854F5A`–`0x854FF9`); InstanceInit copies the third (`+0x78`) | `0xE4F6DA` |

`ApplySettings` `0xE53A10` then logs `[server] Game Settings '%k'` (`0xE544F8`) and sets the send flag `+0x18E0`
(`0xE544C6`), as on the dedicated server.

### When the world starts: the record becomes the host settings

`EnsureHostGameSettings(app)` `0x870C60` (from the play state `0x87CAA8`): when the session has no host settings yet, the
preset is the current world's (`0xDE77B0`; an adventure's own preset otherwise); **only with Custom (4)** (`0x870D4B`
`cmp dil, 4`) it takes the record's block (`0xDE7750`) and clamps every float factor, `fromHungerToStarving`, the two day
lengths and `flameLevelFogRemoval` into `GameSettingsPresetsResource`'s min/max (`0x3D1D30`: `minss`/`comiss` per
field, `cmovg` for the `keen::Time` fields, a byte clamp for `+0x89`); any other preset copies that preset's block from
the resource (`0x870DCC`, stride `0x98`). Then `session + 0x35080..` = the block, `+0x35110` = the preset, `+0x35118` = 1
(`0x870E63`–`0x870EE3`). So the world starts with its record's values only when its preset is Custom, and a value
outside the game's own range comes back clamped.

## 2. How the game's own menu changes them

The world settings ("Difficulty") are edited in the main menu's world inspector (`[GameUi] Open World Inspector V2 Edit
Pane`, `0xC8A7D0`, reached from the world browser `0xC87950` → `0xC5EF50`). Its difficulty dialogs
(`doDifficultyPresetSelectionV2` `0xB91B40`, `editDifficultyDialogWindow` `0xBA24D0`) post one UI→app message:

- `0xD75E50` (the dialogs' only call at `0xB92711` and in `0xBA24D0`): message **0x1D**, `{u8 type, u16 slot, …, GameSettings
  at +8 (144 bytes), u8 preset at +0x98}` into the UI→app queue (`ui+0xD0 → +0x33CE0`, `0xD75E73`).
- The app's message dispatcher `0x873710` (main thread; jump table `0x874DDC`/`0x874D04`) handles 0x1D at `0x873FAF`:
  `WorldSettingsStore(app.save2, &msg[8], msg[0x98])`.
- **`WorldSettingsStore` `0xE23AC0`** (sigdb `settings/WorldSettingsStore`): returns at once unless the save system is
  ready (`+0x980 != 1`, `+0x984 == 3`) and a current world is set; resolves it (`0xE16520`), checks the record is loaded
  (`0xDEA1B0`), copies the 144 bytes to `+0xD8` (nine `movups`, `0xE23B1E`–`0xE23B86`), the preset to `+0xC0` (`0xE23B7C`)
  and sets the state to 4 (`0xE23B83`). Its only caller is the 0x1D handler. This is the "apply and store" path: it marks
  the save dirty (state 4), it does not touch the running server.
- When the pane opens it posts 0x1C (`0xC8ADA9`); the handler `0x873F02` copies the current world's record (`0xDE7750`,
  `0xDE77B0`) into the UI model (`app+0x270 → +0x12CC0`, preset `+0x12D50`, revision `+0x12D58`), which the pane shows.

The in-game admin action (`admin_player`, program descriptor `0x1E20C50`, run `0x2D0110`; as on the server: settings.md
section 3) changes the live block only. Neither it nor anything else calls `WorldSettingsStore`; the client program
`client_update_game_settings` (`0x307EA0`) only copies a `GameSettingsChangedEvent` into the client world. So a change made
while the world runs (by the admin action or by kiln.settings) is not saved with the world by the game.

## 3. How the save writes them

- The save system's slot pump `0xE2F410` (main thread: app update `0x8580B0` → `0xDEA2A0` → `0xE2F410`) walks both storages'
  ten records (`0xE2F670`–`0xE2F6EB`); for a state 2..6 record it calls `0xE28260`, which for **state 4** sets the record to 2,
  copies the record (header, metadata through `0xDD1310`, the 144-byte block `+0xD8`…`+0x168`) into the slot job at
  `save2 + 0x2650` (`0xE282AD`–`0xE28332`; the block lands at `save2 + 0x2728`) and marks the job pending (`+0x18E = 1`,
  `0xE28342`). The pump then wakes the save thread (`save2 + 0xB7294 = 5`, `0xE2F6F9`). One record per pump; a busy job waits
  for the next update.
- The save thread runs the job in `0xDFB950`: `0xE38470(…, &job+0x20, …)` with the job's block (`lea rax,[rbx+0x2728]`,
  `0xDFBBE1`) writes the world slot's container; on failure `[save2] Failed to save to slot %k, %k` (`0xDFBC35`); after three
  failed tries the pump gives up with `[save2] Failed to %k WorldSlot %k %k` (`0xE2F48A`, `0xE2F4C8`).
- So once a record is at state 4 the game writes the slot at its next save-system update (within a frame unless a write
  is running), independent of the world's own 30-second autosave (`requestServerSave`, saves.md). For the loaded world's
  slot the job uses the loaded world's data (`0xDFBA38`: job slot == `save2 + 0xB7297`), else it loads the slot's file
  first (`[save2] Failed to load slot %k for updating metadata`, `0xDFBAED`).

## 3b. The running world's own saves, and leaving the world (why 31.31's Save() was lost)

netjunk (31.31, 2026-11-29): every `Save()` logged "the world's save slot record holds them with the Custom preset and is
marked for writing (the game's own store)", the world closed, and the main menu and every later start had the old values.
The record store and the slot pump worked; two later steps of the game put the old values back:

- **The world's load fills a copy.** The save thread's command 1 (`0xE16EF0` → `WorldLoad` `0xDEAB20`, requested by
  `0xDEBE70` from the server's `ApplySettings` `0xE53A10`) reads the slot's file (`0xDEC1F0`) into
  `save2 + 0xB72B8` (the slot's metadata, the same layout as record `+0x20..+0xD8`: its preset at `+0xA0` =
  `save2 + 0xB7358`) and `save2 + 0xB7370` (the 144-byte settings), and the slot id into `+0xB7297` (u16).
- **The world's own saves write that copy.** Command 2 (`WorldSave` `0xE1B550`, requested by `0xE24720` and committed
  by `0xDE3300`, both from the server's save state machine `0xE67410` on the GameServer thread) writes the whole slot
  container: the info entry (id 0xA, `0xE3AC00`) from `lea r8, [rsi+0xB72B8]` (`0xE1B931`) and, when
  `cmp byte [rsi+0xB7358], 4` (`0xE1BA8F`), the settings entry (id 0xB, `0xE34510`) from `lea r8, [rsi+0xB7370]`
  (`0xE1BB00`). Nothing refreshes the copy from the record: the only other writer of `+0xB7370`, the leaf `0xE23010`
  (nine `movups` into it), has no caller and no pointer to it anywhere in the image; `+0xB7358` and `+0xB72B8` have no
  other writer by displacement (a scan of `.text`). The job reset `0xE15F00`, called with `save2 + 0xB7290` (by the
  load, by leaving the world `0xDDF650`, by the slot pump's job for another slot `0xDFB950`, by `0xDF7F00`), zeroes the
  copy and the loaded slot through that base (`+0x7`, `+0xC8`, `+0xE0..`); it never copies the record in. So every
  save of the running world (the autosave, a player leaving, the shutdown save: netjunk's log has Kiln.Saves' "player
  left" and "shutdown" saves at 10:58:42) wrote the settings and preset the world had when it loaded, over what the slot
  pump had written at 10:58:29.
- **Leaving the world reads every slot back.** The play state's exit (`0x855D10`) calls `0xDDF650`, which drops the
  loaded world (`0xE15F00`) and sets `save2 + 0x984 = 1`, `+0x980 = 1`; the save thread then reads every slot record from
  disk again (`0xDDF360` → `0xE16650`). The record, which the main menu shows and the next start uses, so held the old
  values again.
- **The save thread's flag.** `save2 + 0xB7290` (u32) is 1 from a job's commit until the save thread finishes it; the
  save request `0xE24720` refuses while it is 1, and the game's accessors of the loaded world's data (`0xDE47C0`,
  `0xDE6250`, `0xDE7250`) return nothing then. Who sets it (an `xchg` of 1, then the save thread's event `0xF51190`):
  - `0xDE3300`: the world's save (command 2), from the server's save state machine `0xE67410` (state 4 requests it with
    `0xE24720`, fills the save in the same call, state 5 commits it) on the **GameServer thread**: thread "GameServer"
    `0xE52690` (created at `0xE4D7E8`) -> `0xE61110` -> `0xE5FA70` -> the save tick `0xE66750` -> `0xE67410`;
  - `0xDEBE70`: the world's load (command 1), from the server's `ApplySettings` `0xE53A10`, at the world's start;
  - `0xE23770`: command 3 (set by `0xDF7F00`, which first resets the loaded world), from the app update `0x87C220`;
    it writes other files (`+0xB7798`, `+0xB7780`), not the world's slot;
  - `0xE2F410`: the slot pump's job (command 5, `0xDFB950`); for the loaded world's slot it writes the staged record
    (`+0x2670` info, `+0x2728` settings, through the same writers `0xE3AC00` / `0xE34510` as `WorldSave`) and reads
    only the 20 bytes at `+0xB72A4` of the job, not the copy.

  The save thread stores 0 when a job is done (`0xE1752E` after commands 1-3, `0xDFBCAF` after the pump's job). So a
  world save can start at any moment of the main thread: a check of the flag there does not hold it off. On the
  GameServer thread, between two calls of the save state machine, either a save is committed (the flag is 1) or none can
  start before that thread's next call: a write made there while the flag is 0 cannot meet `WorldSave` reading.

## 4. What kiln.settings does (Save() on a client-hosted world)

1. On the tick thread (server world): the instance's slot (`+0x1754`, set) must be the save system's current world and its
   record loaded; the live block is read; every setting inside the record's 144 bytes is held (all 38 on this build), any
   other would be refused by name; the bytes to store are the record's block with every held setting's live bytes.
2. Posted to the client world (`post_world(KILN_WORLD_CLIENT)`), which steps on the game's main thread, the thread of the app's
   0x1D handler and of the slot pump: the checks again, then `WorldSettingsStore(save2, bytes, Custom)` under a guard, then
   a read-back (block, preset 4, state 4). Without the symbol (a later build) Kiln writes the same three fields itself
   (warned once). The pump writes the slot as for the menu's own change.
3. Since 0.2.0-dev.31.34, then posted to the server world (`post_world(KILN_WORLD_SERVER)`, the tick thread: on a hosted
   client the GameServer thread, which commits the world's own saves): while the world flag (`+0xB7290`) is 1 (a save,
   or the world's load, which resets the copy and its slot id first) nothing is written and the job runs again at the
   next server step (up to 600 steps, 10 s); then, when the save system's loaded world is still this slot and the
   current world, the running world's copy gets the same bytes (`+0xB7370`) and the Custom preset (`+0xB7358`), read
   back, so the world's own saves (section 3b) write the saved values, and the slots read back when the world is left
   hold them. A job still waiting when a later Save() is posted is dropped (the later one
   holds every value); one whose world closed (the server world stopped) is dropped with an error line.
4. Not changed: the live block (it already holds the values), the session copy, the running server.

## 5. sigdb (`sigdb/symbols/client.d/settings.json`, over `server.d/settings.json`)

| Name | 26430625 | From |
|---|---|---|
| settings/WorldSettingsStore | `0xE23AC0` | function pattern; captures `save2.world_slot(_set)`, `slot.settings`, `slot.preset`, `slot.dirty`, `WorldSlotResolve` |
| settings/WorldSlotResolve | `0xE16520` | rel32 from the store; probe: `save2.storage_stride` `0xE60`, `save2.slot_count` 10, `slot.stride` `0x170`, `save2.slots` `0x990`, `WorldSlotIdValid` |
| settings/WorldSlotIdValid | `0xEA52C0` | rel32; probe: `save2.storage_count` 2 |
| settings/WorldSettingsCustom | `0xDE7750` | rel32 from `EnsureHostGameSettings`' Custom branch (`preset.custom` 4); second votes for `save2.world_slot(_set)`, `slot.settings` |
| @settings/WorldSlotRename.fields | in `0xE151E0` | `slot.name` `0x58`, a second vote for `slot.dirty` |
| @settings/InstanceInit.fields | in `0xE4F4B0` | `instance.slot` `0x1754` (next to a second vote for `instance.settings` `0x1758`), `instance.save2` `0x1C8` |
| slot.settings_size 144, slot.loaded_min 2 | fixed | the store's nine moves; `0xDEA1B0`'s table |
| slot.loaded_max (6 on 26430625, 7 on 27054636) | captured: `@settings/WorldSlotLoaded.fields` (`cmp eax, max` of `settings/WorldSlotLoaded`, WorldSettingsCustom's call) | `0xDEA1B0` / `0xE066B0`'s table: true for 2..max |
| @settings/WorldSave.fields | in `0xE1B550` | `save2.loaded_slot` `0xB7297` (`0xE1B8D3`), `save2.loaded_preset` `0xB7358` with a second vote for `preset.custom` 4 (`0xE1BA8F`), `save2.loaded_settings` `0xB7370` (`0xE1BB00`) |
| @settings/WorldSaveRequest.fields | in `0xE24720` | `save2.world_job` `0xB7290`, anchored on the request's command 2 (`0xE24783`) |

Feature `settings.world_save`: every constant above (the store's symbol is optional: without it kiln.settings writes the
record itself). The four running-world constants are required since 0.2.0-dev.31.34: without them `Save()` would again
be undone by the world's next save. Client only; the dedicated server's composition has none of these names (on server
26430253 the three `WorldSave` patterns match nothing; the save request's pattern matches once, over the server's own
save system, with its flag at `+0xD8`). Checked by `tools/sigport/tests/test_settings_world_save.py`
(`KILN_SETTINGS_CLIENT_EXE=<copy of 26430625>`, optional `KILN_SETTINGS_SERVER_EXE=<copy of server 26430253>`).

REA's Ghidra provider did not finish importing this 35 MB image within its 330 s start-up limit (2026-11-29); section 3b
was read with capstone over the image and a `.pdata` / displacement / rel32 scan of `.text`.

## 6. Open questions (not seen in a game)

- That the client world steps on the same thread as the app update (the save pump, the 0x1D handler): Kiln's core says the
  client world steps on the main thread; the app's update is reached from the same frame (static).
- That the pane shows the saved values with the preset "Custom" after a Kiln save (it reads the same record through 0x1C),
  and that after leaving the world the slots read back from disk hold them (section 3b).
- That the server world's step, where Kiln writes the running world's copy, and the save tick `0xE66750` run on the same
  thread (static: `0xE66750` is reached only from the GameServer thread's function `0xE52690`; the server world steps on
  the GameServer thread on a hosted client, seen at runtime).
- Runtime behavior after editing the named preset resource or the menu's separate copies (section 7): the resource data
  and read sites below are static evidence, not an in-game test.
- Whether a joined player's own copy of a world (their saves) has a record: Save() refuses on a joined client.


## 7. Named world-setting presets and the difficulty menu (0.2.0-dev.32.2 research)

Static findings from the scoped world-settings research, recorded here without claiming a runtime test. The canonical preset resource, the settings bounds, and the menu resource are distinct editing targets.

- **Proven** means observed in the supplied binaries, decoded game resources, or current Kiln source. It does not mean tested in a running game.
- **Inferred** means a conclusion or implementation recommendation based on that evidence.
- All executable addresses below are **RVAs**, with preferred image base `0x140000000`.
- **S:** `/mnt/Dongus/kiln-wave/sfi/out/binaries/server-26430253/enshrouded_server.exe`, SHA-256 `f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2`.
- **C:** `/mnt/Dongus/kiln-wave/sfi/out/binaries/client-26430625/enshrouded.exe`, SHA-256 `5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77`.

### Preset resource, complete values and readers

#### Resource and layout

**Proven:** both game archives contain one `keen::GameSettingsPresetsResource`, GUID `46e14df6-fb8f-4f66-9463-e23b9e19e48e`, type hash `0x6ffb1e9f`. Their decoded resources are **byte-identical**, including all preset values.

- Resource bytes: **904**; SHA-256 `efb35eb07a7391fc29b85cadcd67275cf58dfed1973dd69974407c113e41fb9a`.
- Root structure: **296 bytes**, not the complete resource size.
- Root fields: `minValues +0x00`, `maxValues +0x90`, `presets +0x120`.
- Reflection records: **S `0x1055760`**, **C `0x1af93e0`**.
- Preset element: `keen::ecs::GameSettingsPresetConfig`, stride **`0x98`**, with `presetId +0`, `settings +8`.
- Element reflection records: **S `0x1177e20`**, **C `0x172d6d0`**.

**Proven:** there are **four** array elements, in this storage order:

| Index | `presetId` | Enum value | Element offset in resource | Settings offset |
|---|---|---:|---:|---:|
| 0 | Relaxed | 1 | `0x128` | `0x130` |
| 1 | Hard | 2 | `0x1c0` | `0x1c8` |
| 2 | Default | 0 | `0x258` | `0x260` |
| 3 | Survival | 3 | `0x2f0` | `0x2f8` |

`Custom = 4` is an enum option, **not a fifth resource preset**. Enum reflection: **S `0x11771b0`**, **C `0x172c060`**.

#### Complete preset settings

**Proven:** each preset contains all **38** fields below. Offsets are relative to its 144-byte `settings` block. Decimal factors denote the corresponding binary32 values; for example, `0.9` is stored as `0.8999999761581421`, `0.7` as `0.699999988079071`, and `0.3` as `0.30000001192092896`. Durations are shown in seconds; their stored `keen::Time.value` is signed nanoseconds.

| Setting and offset | Default | Relaxed | Hard | Survival |
|---|---|---|---|---|
| `playerHealthFactor +0x00` | 1 | 2 | 1 | 0.75 |
| `playerManaFactor +0x04` | 1 | 2 | 1 | 1 |
| `playerStaminaFactor +0x08` | 1 | 2 | 1 | 1 |
| `playerBodyHeatFactor +0x0c` | 1 | 2 | 1 | 0.75 |
| `playerDivingTimeFactor +0x10` | 1 | 1.5 | 0.9 | 0.75 |
| `enableDurability +0x14` | true | false | true | true |
| `enableStarvingDebuff +0x15` | false | false | false | true |
| `foodBuffDurationFactor +0x18` | 1 | 1.5 | 0.9 | 0.7 |
| `fromHungerToStarving +0x20` | 600 s | 600 s | 600 s | 600 s |
| `shroudTimeFactor +0x28` | 1 | 1.5 | 1 | 1 |
| `tombstoneMode +0x2c` | AddBackpackMaterials | NoTombstone | AddBackpackMaterials | Everything |
| `enableGliderTurbulences +0x2d` | true | false | true | true |
| `weatherFrequency +0x2e` | Normal | Rare | Normal | Often |
| `fishingDifficulty +0x2f` (until game build 1313305, see below) | Normal | Easy | Normal | Hard |
| `miningDamageFactor +0x30` | 1 | 1.5 | 1 | 0.75 |
| `plantGrowthSpeedFactor +0x34` | 1 | 2 | 1 | 1 |
| `resourceDropStackAmountFactor +0x38` | 1 | 1.5 | 1 | 0.75 |
| `factoryProductionSpeedFactor +0x3c` | 1 | 2 | 1 | 1 |
| `perkUpgradeRecyclingFactor +0x40` | 0.5 | 1 | 0.5 | 0.3 |
| `perkCostFactor +0x44` | 1 | 0.5 | 1 | 1.25 |
| `experienceCombatFactor +0x48` | 1 | 1.5 | 0.5 | 0.5 |
| `experienceMiningFactor +0x4c` | 1 | 1.25 | 0.5 | 0.5 |
| `experienceExplorationQuestsFactor +0x50` | 1 | 1 | 1 | 1 |
| `randomSpawnerAmount +0x54` | Automatic | Few | Many | Many |
| `aggroPoolAmount +0x55` | Normal | Few | Normal | Normal |
| `enemyDamageFactor +0x58` | 1 | 0.5 | 1.25 | 1.5 |
| `enemyHealthFactor +0x5c` | 1 | 0.5 | 1 | 1 |
| `enemyStaminaFactor +0x60` | 1 | 0.5 | 1 | 1 |
| `enemyPerceptionRangeFactor +0x64` | 1 | 0.75 | 1 | 1 |
| `bossDamageFactor +0x68` | 1 | 0.5 | 1 | 1 |
| `bossHealthFactor +0x6c` | 1 | 0.5 | 1.5 | 1.5 |
| `threatBonus +0x70` | 1 | 0.5 | 1.5 | 1.5 |
| `pacifyAllEnemies +0x74` | false | false | false | false |
| `tamingStartleRepercussion +0x75` | LoseSomeProgress | KeepProgress | LoseSomeProgress | LoseAllProgress |
| `dayTimeDuration +0x78` | 1800 s | 1800 s | 1800 s | 1800 s |
| `nightTimeDuration +0x80` | 720 s | 720 s | 720 s | 1200 s |
| `curseModifier +0x88` | Normal | Easy | Normal | Hard |
| `flameLevelFogRemoval +0x89` | 11 | 11 | 11 | 11 |

#### When the authoritative preset resource is read

**Proven — dedicated server:** configuration/bootstrap function **S `0x53aba0`** loads the preset resource at **`+0xe43` (`0x53b9e3`)**. It checks `Custom` at **`+0xf9b` (`0x53bb3b`)**. For a named preset, it searches by `presetId`, stepping `0x98`, and copies all 144 settings bytes at **`+0xfec` (`0x53bb8c`) through `0x53bbeb`**. For Custom, it instead clamps the supplied settings against `minValues/maxValues` at **`+0x1054` (`0x53bbf4`)**, calling **S `0x172e00`**.

**Inferred timing:** these are process-start configuration values, not settings read only when generating a new world. Changing this resource does not itself rewrite an already-running settings block.

**Proven — client-hosted/single-player worlds:** **C `0x870c60`** first checks whether session host settings already exist. It reads the world’s preset, then searches the resource array at **`+0x16c` (`0x870dcc`)** and copies the selected block at **`+0x1b8` (`0x870e18`)**. It stores that block in the session at **`+0x203` (`0x870e63`)**. Custom follows the separate saved-settings/clamp path, calling **C `0x3d1d30`** at `0x870dc2`.

**Proven:** another client play-state path, **C `0x8520a0`**, performs the same selection at **`+0x2032` (`0x8540d2`)**, copies the block at **`+0x2074` (`0x854114`)**, then hands it to **C `0x86cea0`**, which copies it into session host settings.

**Inferred timing:** named presets are applied when establishing host settings for a world/session, including loading an existing named-preset world; they are not continuously consulted by gameplay.

#### Important client-menu distinction

**Proven:** `FbUiBundle.difficultySettings` contains separate preset records:

- `presetDefault → Default`
- `presetBuilder → Relaxed`
- `presetCombatChallenge → Hard`
- `presetSurvivalist → Survival`
- `custom → Custom`

The four named UI settings blocks equal their authoritative preset blocks in the shipped data.

**Proven:** the world inspector copies these **UI records**, not `GameSettingsPresetsResource.presets[]`, through **C `0xd54640`**. The calls originate in **C `0xc8a7d0`**, starting at **`+0x41f` (`0xc8abef`)**, from UI-resource offsets `0x13670`, `0x13588`, `0x13840`, `0x13758`, and `0x13928`.

**Inferred consequence:** modifying only the authoritative preset resource can change hosted-world startup values while leaving the menu’s preset descriptions/comparison values unchanged. Menu parity needs explicit handling of those additional UI copies; it must not be claimed as an automatic effect of a canonical preset edit.

### Slider-step layout, values, and client readers

#### Layout

**Proven — client reflection:**

- `keen::FbUiBundle` record **C `0x1aa8510`**, root size `0x14038`.
- `difficultySettings` at **`+0x13420`**.
- `keen::FbUiDifficultySettings` record **C `0x199ca50`**, size `0x600`.
- Its `settingValues` begins at `+0`, type `keen::FbUiDifficultyOptionValues`, record **C `0x1998f90`**, size `0x168`.
- Each numeric option is a **12-byte** `keen::FbUiDifficultyOptionValue`: `isAvailable` bool at `+0`, padding, and `steps` at `+4`.
- `steps` is `BlobArray<keen::float>`: signed 32-bit relative offset at `+0`, unsigned 32-bit count at `+4`; elements are binary32 floats. Option-value reflection record **C `0x1995f90`**.

Thus an option at offset `o` in `settingValues` has its steps header at resource offset **`0x13424 + o`**.

**Proven:** the client UI resource uses the same GUID as the authoritative preset resource but type hash **`0xfef918b8`**. It is **244,792 bytes**, SHA-256 `90d21609dacfdc79ada0096762ca9cd45e4e0d654753f144e9603dc6ee9e7cbd`.

**Proven — server absence:** S has an empty, one-byte `FbUiBundle` reflection type at **`0x1028db0`**, and its archive has **zero** resources of that type. There is no corresponding server slider function to cite.

#### Values and readers

**Proven:** all 29 numeric option records below have `isAvailable = true`. Preserve their ordering: several arrays run descending.

Reader notation:

- **A:** C function `0xba3e20`
- **B:** C function `0xc66890`
- **C:** C function `0xc81210`
- **D:** C function `0xcd2250`

Each cited instruction adds the exact option’s steps-header offset before decoding and copying the array.

| UI option; option offset | Stored steps, in order | Client reader |
|---|---|---|
| `enemyDamage; 0x000` | .25, .5, .75, 1, 1.25, 1.5, 1.75, 2, 2.5 | A `+0x20a` = `0xba402a` |
| `enemyHealth; 0x00c` | .25, .5, .75, 1, 1.5, 2, 3, 4 | A `+0xc7d` = `0xba4a9d` |
| `enemyStamina; 0x018` | .5, .75, 1, 1.25, 1.5, 1.75, 2 | A `+0x164c` = `0xba546c` |
| `enemyPerceptionRange; 0x024` | .5, .75, 1, 1.25, 1.5, 1.75, 2 | A `+0x18ba` = `0xba56da` |
| `enemyAttackFrequency; 0x030` | .25, .5, .75, 1, 1.5, 2, 3, 4 | A `+0x2149` = `0xba5f69` |
| `bossHealth; 0x03c` | .2, .3, .4, .5, .6, .7, .8, .9, 1, 1.5, 2, 2.5, 3, 3.5, 4 | A `+0x11e7` = `0xba5007` |
| `bossDamage; 0x048` | .2, .3, .4, .5, .6, .7, .8, .9, 1, 1.5, 2, 2.5, 3, 3.5, 4, 4.5, 5 | A `+0x713` = `0xba4533` |
| `miningXp; 0x054` | 2, 1.5, 1, .75, .5, .25, 0 | B `+0x1873` = `0xc68103` |
| `questXp; 0x060` | 2, 1.5, 1, .75, .5, .25 | B `+0x1ad9` = `0xc68369` |
| `combatXp; 0x06c` | 2, 1.5, 1, .75, .5, .25 | B `+0x1d3f` = `0xc685cf` |
| `playerHealth; 0x078` | 4, 3, 2, 1.5, 1, .75, .5, .25 | B `+0x1ef` = `0xc66a7f` |
| `playerStamina; 0x084` | 4, 3, 2, 1.5, 1, .75, .5, .25 | B `+0xc50` = `0xc674e0` |
| `playerMana; 0x090` | 4, 3, 2, 1.5, 1, .75, .5, .25 | B `+0x6ee` = `0xc66f7e` |
| `playerDivingTime; 0x09c` | 2, 1.5, 1, .9, .75 | B `+0x160d` = `0xc67e9d` |
| `shroudTime; 0x0a8` | 2, 1.5, 1.25, 1, .9, .8, .7, .6, .5 | D `+0xc3d` = `0xcd2e8d` |
| `durability; 0x0b4` | 2, 1.5, 1, .75, .5 | No reader located |
| `dayTime; 0x0c0` | 2, 4, 8, 12, 20, 30, 45, 60 | D `+0x18be` = `0xcd3b0e` |
| `nightTime; 0x0cc` | 2, 4, 8, 12, 20, 30, 45, 60 | D `+0x1b9a` = `0xcd3dea` |
| `foodDuration; 0x0d8` | 2, 1.75, 1.5, 1.25, 1, .9, .8, .7, .6, .5 | D `+0x1e91` = `0xcd40e1` |
| `productionTime; 0x0e4` | 2, 1.75, 1.5, 1.25, 1, .75, .5, .25 | C `+0x1ef` = `0xc813ff` |
| `plantGrowTime; 0x0f0` | 2, 1.75, 1.5, 1.25, 1, .75, .5, .25 | C `+0x6f0` = `0xc81900` |
| `weaponUpgradeCost; 0x0fc` | .25, .3, .5, .75, 1, 1.25, 1.5, 1.75, 2 | C `+0xc52` = `0xc81e62` |
| `perkUpgradeRecyclingFactor; 0x108` | 1, .9, .8, .7, .6, .5, .4, .3, .2, .1, 0 | C `+0x11b4` = `0xc823c4` |
| `worldRefreshTime; 0x114` | .5, .75, 1, 2, 3, 4, 5 | No reader located |
| `miningDamage; 0x120` | 2, 1.5, 1, .75, .5 | C `+0x1611` = `0xc82821` |
| `dropAmount; 0x12c` | 2, 1.5, 1, .75, .5, .25 | C `+0x1877` = `0xc82a87` |
| `starvingTime; 0x138` | 20, 15, 10, 8, 5 | D `+0x67d` = `0xcd28cd` |
| `bodyHeat; 0x144` | 2, 1.5, 1, .75, .5 | B `+0x11b2` = `0xc67a42` |
| `flameLevelFogRemoval; 0x150` | 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 | D `+0x1199` = `0xcd33e9` |

**Proven:** the common copy helper **C `0xd8b6e0`** takes the decoded pointer/count, copies the floats at **`+0xb1` (`0xd8b791`)**, and stores the count. The settings-panel dispatcher **C `0xb92d50`** calls these four section functions at `0xb93e5a`, `0xb93e6e`, `0xb93e82`, and `0xb93e96`.

**Proven:** day/night step values are **minutes**, not stored seconds or nanoseconds. For example, D converts the current nanoseconds to minutes, calls the slider, then converts back with `60,000,000,000` at **`+0x1a9b` (`0xcd3ceb`)** and **`+0x1ad6` (`0xcd3d26`)**. Preserve these UI units when exposing the raw step tables.

**Inferred:** `durability.steps` and `worldRefreshTime.steps` are currently unused remnants. I found no direct reader of either option/steps-header offset in the executable search and no use in the four traced section functions. This is **not proof of absence of every possible indirect reader**. Their gameplay effect remains unproven; a controlled client UI observation or a newly located indirect reader would resolve it.

**Proven:** the remaining 11 `settingValues` members are booleans, not step arrays: `tombstoneMode`, `randomSpawnerAmount`, `aggroPoolAmount`, `enableDurability`, `enableStarvingDebuff`, `pacifyAllEnemies`, `weatherFrequency`, `enableGliderTurbulences`, `tamingStartleRepercussion`, `cursesSetting`, and `fishingDifficulty`.

**`fishingDifficulty` left the world's settings with game build 1313305 [refl].** Both exes' reflection has it in
`GameSettings` (`+0x2f`) up to server 26430253 and client 26430625, and in `ClientPlayerSettings` (`+0xc` on build 1326332) from server
27054986 and client 27054636 on: each player's own setting. A `DifficultyPreset` holds a `GameSettings`, so
`difficultyPresets.fishingDifficulty` has no member to map to there. That is a change of the game, not a missing mapping.

#### The menu's copy holds 32 steps (0.2.0-dev.33.17)

HadToRegister's game closed to the desktop ("No allocator set in BaseDynamicArray") right after `[GameUi] Open Difficulty Detailed
Settings`, with a data pack whose lists held 59 to 217 steps (client 27410447, Kiln 33.16). The cause, from the code (client
27410447, `enshrouded.exe` SHA-256 `189a2b13...8478`, svn 1326332; static reads only):

- **Proven:** on this build `difficultySettings` is at **`+0x13a78`** of `keen::FbUiBundle` (size `0x14690`), so an option's steps
  header is at **`0x13a7c + 12k`**. The 27 readers are in four section functions: A **`0xbaf3c0`** (enemy and boss lists), B
  **`0xc77460`** (XP, player, diving, body heat), C **`0xc938c0`** (production, growth, upgrade, recycling, mining, drops) and D
  **`0xceb430`** (shroud, day, night, food, starving, flame level). `durability` and `worldRefreshTime` still have no reader.
- **Game build 1326332, `durability` and `worldRefreshTime` are never read [dis].** Every instruction of the exe that carries one of the
  settings block's offsets `+0x13a78..+0x13bdc`, as a displacement or as a plain immediate, was listed. Each of the 27 other lists has
  exactly one availability test and one `add rcx, <its steps>` (for example the lists right before and after
  durability: `0xcebf2d`/`0xcec058` and `0xcecc4d`/`0xceccb5`); `+0x13b2c..+0x13b34` (durability) and `+0x13b8c..+0x13b94` (worldRefreshTime) have none. No instruction forms the
  block's address, and none copies the bundle (size `0x14690`). This settles the "unused remnants" inference above for this client.
- **Proven:** each reader copies the list into a slider config of its own, built in place (A to C inline; D inline and through the
  constructor **`0xb2aae0`**): a dynamic array at config `+0x78`: data `+0x78` (pointing at its inline storage `+0xa0`), count
  `+0x80`, capacity `+0x88` = **32**, grow callback `+0x90` = **`0x391110`**, allocator word `+0x98` = **0**.
- **Proven:** the copy helper **`0xda5510`** (was `0xd8b6e0` on 26430625) sets the count to 0, and when the list holds more than the
  capacity calls the grow callback with no "may fail" flag (`r8 = 0`; no callback: the "Cannot increase slice capacity" stop at
  `0xda55fd`), then copies the floats and stores the count.
- **Proven:** the grow callback **`0x391110`** (a leaf) doubles the capacity until the list fits and tail-jumps to the array's resize
  **`0x39c8f0`**. Its inline storage is 32 floats (`cmp r14, 0x20` / `mov edx, 0x20` / `lea [rcx+0x28]`); past it, it takes the
  allocator word (`[rcx+0x20] & ~1`), and with 0 and no "may fail" flag jumps to **`0x39ca7a`**: `lea` of "No allocator set in
  BaseDynamicArray", error `0x2a`, a fatal stop (`int3`).
- **Proven:** the copies made later (the config's copy constructor `0xb2a950`, `0xb42770`, `0xd9a6b0`) are the same array, 32
  inline places, the source's allocator word. A list of at most 32 steps never grows anywhere on this path.

So the limit is **32 steps per list, each list on its own** (no limit on all lists together); 33 or more crashes when Detailed
Settings opens. The game's own lists hold at most 17 (bossDamage). **Proven on every client build Kiln maps difficultyUi on**
(26430625, 27054636, 27063612, 27093864, 27234833, 27410447; and 26404966, which has no regmap record) by
`native/services/content/tests/difficulty_ui_steps_sigdb_test.py`, which finds this chain on each build from its reflection and
code (no fixed addresses). Kiln 0.2.0-dev.33.17 holds difficultyUi's lists to it (schema 0.2.0, `maxItems` 32, `minItems` 1): a
longer or empty list is refused with one kiln.log line, and the slider keeps the list below.

**Not done (inferred unsound):** giving the array an allocator so longer lists work. The config is copied (`0xb2a950`, `0xb42770`)
and freed through that word in code Kiln does not own, with no runtime proof of the allocator's lifetime; Kiln's altar UI guard
(`altar_ui_guard.cpp`) refuses past the same kind of inline storage rather than adding one.

**Proven (static, 27410447):** the slider (`0xcb71b0`, called by the item function `0xadd130` with the config at item `+0xce0`)
guards one step: it divides by count-1 only after `comiss xmm14, xmm10` / `jbe` at `0xcb7d40` (count-1 above 0), so a list of one
step is drawn with nothing to step to. It does not guard no steps: the find-index loop (`0xcb7a1d`) is skipped, and the "next
step" key test at `0xcb7b4d` compares index 0 with count-1 unsigned (`dec rax` / `cmp r15, rax` / `jae`), which for count 0 is
the largest value, so a focused slider's right key (keyboard or gamepad) reads `steps[1]`, a float past the list in the inline
storage, into the setting. Kiln 0.2.0-dev.33.17 refuses an edit that would leave a list empty (schema `minItems` 1, kiln.log line).
**Unproven:** either shape in a game. Lists of 2 to 32 steps are the shape the game itself uses.

#### UI units and separate preset copies

The `dayTime`, `nightTime` and `starvingTime` step lists use **minutes** in the menu, not the seconds exposed by the settings API or the signed nanoseconds in the settings block. Their readers are the D-function sites in the table above; the explicit day/night conversion sites are cited after it. Other step lists keep their stored float units (factors, or flame levels). Ordering is data: do not sort the descending lists.

The five menu preset records are independent copies, including the menu-only Custom record. The four named copies have the same 38 settings as the canonical presets in shipped data; a write to one resource does not mirror into the other. `presetBuilder`, `presetDefault`, `presetSurvivalist`, `presetCombatChallenge` and `custom` begin at resource offsets `0x13588`, `0x13670`, `0x13758`, `0x13840` and `0x13928` respectively. Each wraps a settings block; the world inspector copies these records through C `0xd54640`, not the canonical preset array.

### Read timing, restart contract and multiplayer

| Data | Proven native read timing | Recommended initial Kiln contract |
|---|---|---|
| All 38 settings of each authoritative preset | S configuration bootstrap; C host-settings establishment/world-session start | `restart`, boot backend |
| 27 traced slider-step lists | Re-read when their UI section is evaluated, then copied into the slider setup | Native `read: now`; initially `applies: restart`, boot backend |
| `durability.steps`, `worldRefreshTime.steps` | Reader not located | No writable-effect promise; read-only/unproven |

**Proven Kiln constraint:** a boot backend may serve only an `applies: restart` field, even when the game itself reads the data at use: `native/services/content/registry/regmap.cpp:504-528`. Existing balance lists already use `read: now` with a boot backend: `/mnt/Dongus/kiln-wave/dev32/wt/next/regmap/common/balance.json:11-19`.

**Proven:** the current generic live registry routing lists neither preset resources nor `FbUiBundle`: `native/services/content/registry_live.cpp:257-282`.

**Inferred:** do not advertise live slider edits until a lifetime-safe live writer for these resource arrays exists. Their native readers support a next-panel-evaluation effect; the present boot-only route does not.

#### Which machines need the mod?

**Proven:** the server sends actual settings values, not instructions for a client to select its local preset. The full block is copied into outgoing server-info data by:

- **S `0x7c2610 +0x3b4` (`0x7c29c4`)**.
- **C hosted-server `0xe66060 +0x3b4` (`0xe66414`)**.

The ordinary client receive function **C `0x874ed0`** checks for the settings block at **`+0x235` (`0x875105`)**, copies all 144 bytes, and calls the native settings setter at **`+0x2b4` (`0x875184`)**. That setter, **C `0xece3f0`**, copies the supplied block at `+0x2a` onward without consulting either preset resource.

**Inferred client requirement:**

- **Dedicated-server preset changes:** the server needs the mod; joining clients do **not** need it merely to receive those chosen settings.
- **Client-hosted/single-player preset changes:** the hosting client needs the mod. Joining clients do not need the host’s preset table for the settings-message path.
- **Slider changes:** every client that should see the altered choices needs the UI mod. A dedicated-server installation cannot change another player’s local slider tables.
- **UI preset-mirror changes:** the client displaying that menu needs them.

**Recommendation — inferred:** do not blanket-set `clientNeeds: true` for authoritative preset values or local UI lists. Kiln’s join fingerprint specifically includes boot rows whose mappings say clients need their own copies: `native/services/content/registry/stage.cpp:2837-2865`. Runtime multiplayer behavior with these proposed registries was not tested here.

### Scope and evidence limits

- The research reported 111 static assertions passed, 0 failed: resource counts and hashes, four preset IDs, all 38 settings per preset, byte-identical server/client canonical resources, equality of the four named UI copies, and all 29 step arrays and availability flags. This documentation pass did not rerun those binary/resource assertions.
- The two arrays without located readers remain effect-unproven; no edit may claim they change gameplay.
- `difficultyPresets` is the canonical-preset registry, separate from the existing `difficulty` bounds registry. Preset identity is the reflected `presetId` name, never the array index; the identity is read-only, and entries cannot be added or removed. The four display names are Default, Relaxed, Hard and Survival.
- The `difficultyUi` registry is deferred until client-only boot singleton routing and its checks exist. The findings above document its source without implementing that mechanism or claiming UI parity.
- No game client, live server, player save, runtime proof, multiplayer session or UI observation was used here.

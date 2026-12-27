# Characters: how the game tells them apart and keeps their progress (svn 1287369)

Research for [character data](../kiln/services/character-data.md) and [server characters](../kiln/services/server-characters.md). Builds: dedicated server Steam 26430253 (`f0d824be…`, image base
0x140000000, RVAs below), client 26430625 (`5d9ef2f1…`, RVAs in brackets), both svn 1287369. Sources:

- **Saves**: read-only copies of the LOCAL set (`character0.ksd`, `character1.ksd`, `world0..2.ksd`, `global.ksd`, the rolling
  `backup/` copies), the character files of the Steam set (only their identity blocks), the lab's `world0.ksd` (a dedicated
  server's). Container format from the MIT save editor (`launcher/src/editor/shared/sv2c-web.mjs`, `knowledge.mjs`,
  `character.mjs`). Reader in scratch only.
- **Code**: Ghidra 12.1.2 headless (no analysis, functions created on demand) and capstone over read-only copies of both exes;
  reflection through `tools/kfc types`.
- **Data**: `tools/kfc decode` of `JournalRegistryResource` and `GameKnowledgeResource`.
- **Runtime**: lab `character-data` (UDP 26390, fake peers). No client was run: everything about a real join is **[dis]**,
  with a manual test in the service doc.

Tags: **[refl]** the game's reflection, **[save]** decoded save files, **[data]** decoded game data, **[dis]** read in the code
at the RVA given, **[rt]** seen in the lab, **[hyp]** hypothesis.

## Short answers

| Question | Answer | Tag |
|---|---|---|
| Does a character have an identity? | Yes: `keen::CharacterId`, a GUID. It is in the SV2C header of `character<N>.ksd`, in its `character_data` block, in the world's `known_users`, and in the join message. | refl, save, dis |
| What does the server see? | `GameMessageLoginRequest.characterId` at login, kept in the player record at **+0x50**. The account key is at +0x48. | dis |
| How stable is it? | One GUID for a character's whole life: a Steam `character0` keeps its id over revisions 1..2619 across 13 days and a rename. A copy made with the game's copy function gets a **new** GUID (the LOCAL copies of both characters differ from the Steam originals). | save |
| Where do a character's progress and knowledge live? | In the **client's character file**: `player_character` (level, XP, skill nodes, inventory...), `player_knowledge` (id → state), `fogofwar`, `voiceover`. The client uploads it at join; the server sends it back at each world save and finally when the player leaves. | save, dis |
| Does the world save hold PlayerKnowledge records per slot? | **No.** `docs/re/quests.md` section 4 is wrong on this: no world file has such a block (4 files, a dedicated server's among them). "[server] Failed to save PlayerKnowledge" is the step that copies each player's knowledge into that player's outgoing **client save**. | save, dis |
| What does a world keep per character? | Only `known_users`: account → up to 10 `KnownCharacter {characterId, baseId, lastRespawnPoint, lastVisitTimeStamp}`. | refl, save, dis |
| What about the world's quest progress? | `world_knowledge` in the world file, one map for all characters. In the default shared mode a quest step reads the world's object when one exists (section 5). | save, data, dis |
| What happens when a second character of an account enters a world? | It logs in with its own id and its own save. The known-user lookup finds the account but not the character, so it gets the default spawn; at its first spawn-info change it takes a free slot of the 10 (else the oldest is evicted). Its own player knowledge came with it; world knowledge is whatever the world has. | dis, save |

What matters: **a quest's world progress is per world and server-side**, in the world's own
knowledge. What a character brings is the player side: its skills and its player knowledge, including each quest's "rewarded" flag.

## 1. The character file **[save]**

SV2C container: `"SV2C"`, `+0x0C` a GUID, `+0x1C` revision, `+0x20` UTC seconds, then a block directory. For a character file the
header GUID **is** the CharacterId (all 35 files and backups read agree).

| Block | Type id (S2BH +8) | Payload (two characters) | What |
|---|---|---|---|
| `character_data` | 0x0a | 132 / 71 B | a flag byte, a hash, name (u32 length + UTF-8), **CharacterId (16 B)**, zeros, time; the slot's list entry |
| `player_character` | 0x09 | 876 / 201 B | appearance, `+0x3a` level, `+0x3e` XP, `+0x42` skill node count, `(u32 id, u8 level)` nodes, equipment, inventory (save editor `character.mjs`) |
| `voiceover` | 0x14 | 388 / absent | played voice lines |
| `player_knowledge` | 0x0f | 7224 / 392 B | `u32 state, u32 n, n × u32 id, n × u32 value`: 902 / 48 entries |
| `fogofwar` | 0x10 | 1,638,413 B raw | the map |

Block types form a fixed enum with names in a table (`0x12edbb0..`: `character_data`, `player_character`, `fogofwar`,
`player_knowledge`, `known_users`...), so an unknown block has no type the game would write back **[dis]**. Comparison of the
a LOCAL copy with its Steam original (revision 2619): 902 vs 901 knowledge entries, same 36 quest ids: a copy has its own id and
the same progress.

`global.ksd` block `known_players` = `ClientKnownPlayerEntry {playerId, lastPlayed, ...}`: the client's mute list. Its `playerId`
values are the same numbers as `known_users` account keys **[refl] [save]**. The key is not the plain
SteamID64, nor FNV-1a, xxh64, xxh3, MD5, SHA-1 or SHA-256 of the obvious encodings of it (tried offline); the reflected name is
`accountIdHash`.

## 2. The world's `known_users` **[refl] [save]**

```
KnownUsers { version; users: BlobArray<KnownUserData> }
KnownUserData 504 B { knownCharacters: StaticArray<KnownCharacter,10> +0; accountIdHash u64 +0x1e0; groupId +0x1e8; lastVisitTimeStamp +0x1f0 }
KnownCharacter 48 B { characterId +0; baseId +0x10; lastRespawnPoint UniqueSceneId +0x20; lastVisitTimeStamp +0x28 }
```
On disk (block type 0x0d, no compression): `u32 count`, then per user `u64 account, u32 group, u64 time, u32 10`, then 10 ×
`GUID, u32 respawn, GUID base, u64 time` (44 B). Decoded, names kept to the id prefix:

```
world1.ksd (hosted, LOCAL) <world>, revision 2135
  acct <A> group <g1> last <t>
     char <c1> respawn <r1> base <b> last <t>     character 1, Steam original
     char <c2> respawn 00000000 base <b> last <t>     character 2, Steam original
     char <c3> respawn 00000000 base <b> last <t>     a LOCAL copy of character 1, since replaced
     char <c4> respawn 00000000 base <b> last <t>     the LOCAL copy now (character0.ksd)
  acct <B> group <g2> last <t>
     char <c5> respawn <r1> base <b> last <t>
  acct 0000000000000000 group <g2> last <t>
     char <c5> respawn 00000000 base <b> last <t>
labworld0.ksd (dedicated server) <world2>, revision 3006
  acct <A>: char <c1>   acct <B>: char <c5>   acct 0: char <c5>
```
**Four characters of one account on one world, each with its own record**. The same
character can sit under two accounts: the world was hosted on another machine, where the host's account read 0 at the time. Kiln's
key follows the game (account + character), so such a character starts over on its side, as the game's spawn data does.

## 3. The join and the identity on the server **[dis]**

`GameMessageLoginRequest` (0x140 B) is described by a table the code reads generically (descriptor `.data` `0x14ad030`, fields at
`0x14aceb0`, reader `0x9a77e0`; the handler's error is "[server] Invalid login message"):

| Field | Offset | Present flag | Notes |
|---|---|---|---|
| `type` | +0 | | `GameMessageLoginType`: Login, SystemsReady, GameplayReady, Logout |
| `username` | +8 | length +4, max 0x100 | what the record shows as the name: the platform name, not the character's |
| `characterId` | +0x10c | +0x108 | |
| `inputToggleConfig` | +0x128 | +0x120 | record +0x138 |
| `buildVersion` | +0x134 | +0x130 | checked against GameServer +0x17c8 |
| `isNewCharacter` | +0x139 | +0x138 | record +0x140 |

The client fills it in [`0x84d880`] from the selected character slot (`0xde3ab0`'s result): `characterId` = slot `+0x120` (16 B),
`isNewCharacter` = slot `+0x150` bit 0, every present flag 1, `buildVersion` from the client object's `+0x174`, then the generic writer `0x11f6420` with the same
descriptor.

- Dispatcher `0x7bdb20`, machine message type 0 → AddPlayer `0x7af1c0(server, machine, msg)` → `0x7abbe0` → record setup `0x7ac690(server, handle,
  machine, &username, &msg.characterId)`:
  ```
  7ac709  mov rax,[rsp+0x80]        ; &characterId
  7ac711  movups xmm0,[rax]
  7ac714  mov [rsi+0x18],r15d       ; entity = 0
  7ac718  movups [rsi+0x50],xmm0    ; record +0x50 = characterId
  ```
  The same bytes on the servers 1273043, 1285601, 1287369 and the client. `sigdb/symbols/server.d/characters.json` captures the
  offset (`characters/rec.character`). AddPlayer sets the account (`rec+0x48`, from the session's player info).
- `0x7aded0` (the spawn point of a player): `0x7b0720(knownUsers, &out, &rec.account)` finds or creates the account's entry and
  stamps its visit time; it then walks the 10 characters comparing 16 bytes with `rec+0x50`. A match copies the base id and respawn
  point to `rec+0x60`/`+0x70`. No match, or `isNewCharacter`: the default spawn.
- `0x7aedc0` (consumes `ecs::PlayerSpawnInfoChangeEvent {playerCharacterId +8, baseId +0x18, sceneInstanceId +0x28}` **[refl]**): for a
  record whose `+0x50` equals the event's id, updates the record and the world's entry: the character's slot, else the first free
  one, else it clears the oldest (smallest `lastVisitTimeStamp`) and takes that **[dis]**. The eviction loop is `0x7ba690` too.

**[rt]** (on an empty lab) `characters: CharacterId at record +0x50, account at +0x48, 16 records of 0x148 bytes`; kiln.characters reads
all 16 records with `Known = 0`. A real id in a record needs a client: manual test.

## 4. The character's way in and back **[dis]**

Save2System holds, per player slot (stride 0x5620, pointer table at `+0x56cf0`), a replication object `R` and a save buffer (`0x702430` =
`slot × 0x5620 + 0x5b70`). `R`: `+8` the handle, `+0xc` state (0 none, 1 waits for the client's save, 2 idle, 3 sending, 4 waits for ack, 5 final
ack received, 6 cancelled), `+0x18` entity blob, `+0x98` knowledge, `+0x100` hash, `+0x110` receive buffer, `+0x140` flags.

1. **Login** `0x7ac690` → `0x70cfd0(save2, handle)`: `R.state = 1`.
2. **Upload**: the client sends the character (string "CharacterSaveGameMessage" [`0x15215e8`]; "SyncCharacterSaveGame" [state in `0x849ff0`];
   "[client] Send Character Failed", "[save2] Sending savegame to server timed out."). Server: player channel, dispatcher case → `0x7144a0`
   → `0x713f60`: message byte 1 = a chunk `{u32 hash, u32 total, u32 offset, u16 len, bytes}`, reassembled; FNV-1a-32 over the whole must equal `hash`.
3. **Parse** `0x714540`: `u8 compressed`, then `u8 isNewCharacter`, `u32` size + the entity blob (into `R+0x18`), `u32` size (≤ 0x157c4 = 88,004) + a sub-stream: `u32
   n` (< 0x2af9 = 11,001), `n` ids, `n` values (`R+0xa0`, `+0xc8`). Validation `0x73d760`: "too many entities" (0x40000), "too many family pages" (0x6a5), "too many knowledge
   pages" (0x2800), "too many inventory pages" (0x10000).
4. **Knowledge loads** into the slot's block; `0x9a1960` drops every id that the static player map lacks, once (`0x99fdb0`; `quests.md` section 4). That is what
   rules knowledge out as a carrier for a mod's data: a server without the mod's object deletes the id, and its next save sends the character back without it.
5. **At each world save** `0x7c3aa0`: for each of the 16 slots `0x9a2fb0(out, 0x702430(save2, slot), knowledge, slot)` ("[server] Failed to save PlayerKnowledge for %k") writes
   the slot's knowledge into the slot's save buffer; state 5 of the save machine calls `0x73b750`, which for each slot with a save `setPlayerSave`s it into `R`. So
   the character goes back about every 30 s. The player's entity data comes from the ECS snapshot (`player_character`).
   - **Buff capture and remaining-time math (server 27410843 / client 27410447) [dis] [host]:**
     `saves/CapturesDone` (S `0x721640`, C `0xe24570`) passes `BuffTypeCollectionResource*` in `r8` to `characters/Capture`
     (S `0x731cd0`, C `0xe38680`), which runs five loops (Food 4, Buff 16, Debuff 16, Rested 1, TerrainDebuff 1) into
     `CaptureOne` (S `0x730200`, C `0xe35fb0`). `CaptureOne` checks `BuffType.isSaved` (`+0x4a`) and stores **remaining
     time** at record offset `+0x10`. It subtracts the world clock from the end time (S `0x7303cc` calls
     `0x6fc70`, C `0xe3617c` calls `0x25e5c0`). `RestoreOne` (S `0x7b1f00`, C `0xe6cb80`) adds this duration to
     the new clock at S `0x7b227e`, C `0xe6cefe`. Both paths handle the special minimum and maximum times separately.
     The world's registry returns null on an unknown ID. `FindSlot` returns status `0x1f` and `RestoreOne` skips
     the record (S `0x7b1f64`, C `0xe6cbe4`). The caller unconditionally advances to the next 0x78-byte record
     (S `0x7b3f44`, C `0xe6eab4`). A known placeholder follows the normal restore path. Since 0.2.0-dev.33.39,
     Kiln's `gamedata/BuffCaptureCall` mid-hook (see
     `docs/re/gamedata.md`) swaps `r8` to a filtered capture table exposing explicitly-saved buff clones without touching
     the original resource (not yet seen in a real game). None of the client/server character readers (`Read`, `Write`,
     `SaveValidation`, `ParseUpload`, `PublishCharacters`, character preview/upload, or `crates/kiln-manage/src/saves/`)
     look buff IDs up in `BuffTypeCollectionResource` or drop unknown buff IDs.
6. **Back**: `0x73ad80`: state 3 sends chunks of 700 B `{u8 0, u32 version, u32 hash, bool fullKnowledge, u32 total, u32 offset, u16 len, bytes}`; state 4 waits for the ack (message
   byte 0, flags byte: 1 resend, 2 final request, 4 + u32 version the ack) with a 5 s timeout.
7. **Leaving**: the client's message with flag 2 → `0x7bdb20`: record state 3 → 4, and `requestServerSave`. "[save2] Server sent final client save for %k." then "[save2] Received
   final savegame ack from %k". The client waits for it: "[client] Server did not send an updated Character Save Game upon Exit".

Those are the points a Kiln transport mirrors: an offer at join, updates at each world save (including the one a leaving player causes, while the client still waits).

**A vanilla server holds no character between sessions.** Nothing about a character but `known_users` reaches the world file. The blocks of a world, at most these 12:
`world_metadata`, `game_settings`, `base00`, `entity_chunk00`, `snapping`, `miscellaneous`, `world_knowledge`, `custom_strings`, `weather`, `logic`,
`chunk_persistent_data`, `known_users` **[save]** (world1; the lab's dedicated world has no `custom_strings`). (Third-party server tools keep copies by hooking `setPlayerSave`: the save editor's "guardian" mode.)

### Server-held characters **[dis]**

The dedicated transport is opt-in. It needs `characters.server`, a verified executable and the
`qualified/characters.server` measurement. All seven hooks install before the transport accepts a character.
A missing symbol, mismatched layout or failed install refuses activation. The standalone client sigdb file is
empty, including for hosted worlds. The [service guide](../kiln/services/server-characters.md) covers the
world store and profile choices.

**Join.** On server 26430253 the login reset at `0x70cfd0` retires the previous binding for that slot.
`0x714225` compares the assembled FNV hash and `0x71423f` calls the reader with the result pointer and R.
Before the first read, Kiln checks the replication object and full handle recorded at login. A duplicate
or late upload cannot overwrite the active character. The game expands the outer stream, then the
transport takes a private copy of the original entity
(`R+0x18`) and both parallel arrays (`+0xa0`, `+0xc8`) before the game filters knowledge. A connection
uses the live record matching its generation-bearing handle for the account, GUID and platform name.
The upload diagnostic records the copied S2BH revision, encoded entity length including the header
and number of knowledge pairs. Compare these with the original disk file to check whether any
migration occurred before the server received the character.

The uncompressed upload passed to the profile codec and saved in the world store uses little endian fields.

```text
u8 0, u8 0, u32 entityBytes, entity, u32 (4 + 8*n), u32 n, u32 ids[n], u32 values[n]
entity = "S2BH", u32 2, u8 9, u8 0, u32 characterRevision, player_character payload
```

There are two compression choices. The client builds the entity at [`0xdf93aa`] with [`0xe37100`].
On the server, the spawn reader at `0x723690` checks the S2BH header, kind 9 and character revision,
then chooses the plain or zstd reader using byte 9. For the managed copy only, a compressed entity is
expanded with the game's bounded one-shot zstd decoder (`0x412770`). The private original preserves the
input encoding, order of ids and values. The second parse uses the same game reader on the server-held
upload. The reader borrows the wire span at `+0x110` and copies into its own arrays. Kiln restores the
receive span on return. The normal caller then processes the result and releases the message.

The upload byte and the parser result at `+8` differ by build. On 26404334, 26430253,
27054986 and 27094742, the parser returns `isNewCharacter` and the caller inverts it for
`R+0x14c` (`hasEntity`). On 27235125 the parser itself does the inversion at `0x71b1a9` through
`0x71b1b6` and the caller copies the result at `0x71a90b` through `0x71a919`. 27410843 keeps that code
0x60 bytes later (`0x71b209` through `0x71b216`, the copy at `0x71a96b` through `0x71a979`). Kiln tests
both reads using the measured meaning for that executable and preserves the game's return byte.
`upload_result` in `server_wire.h` names each qualified executable's meaning. A qualified build missing
there refuses every join ("Unknown character parser result format on this server build."). The sigdb test
fails on a missing or wrong entry even without that executable at hand.

The creator-only case has a distinct first byte after decompression, set to 1, and only 38 bytes of
appearance choices. It has no saved entity to return. A snapshot after creation would already describe a
played character. Kiln refuses this upload and logs the instruction to save the character locally once.
To exercise this case, create a character and try joining the configured dedicated server before entering
any world. Check for the refusal, save once in a local world, leave normally, then retry the same server.
The lab bot sends creator choices and has no local file, so it cannot prove file preservation.

**Spawn precedes the upload on a real login.** On 27235125 the login initializes the Save2 slot at
`0x7b6b28`. Record state 1 calls the chooser at `0x7ca82c`. Results 1 through 3 leave that update
at `0x7ca83a`. On success the server stores the position at record `+0x100`, checks the surrounding
area, sends the spawn response at `0x7ca951` and enters state 2 at `0x7ca95e`. See also the
[lab bot state machine](labbot.md). Waiting inside the chooser for an upload blocked a real client
in state 1 until login timed out, before the parser ran.

Kiln therefore selects the profile and plans the spawn once for the login response. No character
is created, saved or eligible for a reply at this point. After the upload, the server checks the slot,
full handle, account, character GUID and planned spawn before binding the session. A caller that
uploads first can still select the spawn during that upload.

Keeping spawn uses the game's existing lookup. Reset selects
the ordinary new-character branch of `0x7aded0` for this call only, restoring the login flag immediately.
For a supplied scene Kiln checks the same ready bit as the chooser at `0x7adef2`. It retries while the
world is loading. Once ready, the game's lookup `0x64efe0` finds the entity and `0x7aebf0` resolves the
transform. An unavailable scene fails the join.

**In-session journal.** The vanilla client preloads local player knowledge. An ordinary delta on
[channel 10](quests.md#4-persistence-and-replication-dis-rt) leaves any local keys the server never
mentions. On 27235125 the server loads player knowledge at `0x7c9e1e` and calls `0x9b36f0` to mark
it ready. At `0x7c980c` the server passes the full player handle to `characters/PlanKnowledge`
(`0x9b17b0`). Its world and player planners use a block at `state + (handle & 63) * 0x110 + 0x10`.

Kiln waits for a successfully bound session with that exact handle, the block's ready byte at
`+0x0e` and a valid player map in the dedicated registry. The registry pointer at `+0x98` selects
`0x90`-byte player blocks with a validity byte at `+0x8a`. The full path dereferences that map.
Kiln sets only the player full-request byte at replication block `+0x12` (slot `+0x22`) once per
join. The original planner still runs on every call. Its player half (`0x9b69e0`) selects the full
branch at `0x9b6a6e`, marks the outgoing buffer for clearing at `0x9b6b5b`, enumerates the map and
consumes the request at `0x9b6b0e`. The builder at `0x9b41a0` emits a clear chunk even for zero keys.

On client 27234833, [`0x124ef1d`] tests the clear bit. Type 0 clears the player map at
[`0x124ef8c`] before applying the incoming keys. Type 1 selects world knowledge. Kiln leaves the
world request and the Save2 reply alone. The log confirms a request. Verify the displayed personal
quests on a real join, including a later join with earned progress. Shared world steps can still appear.

**Save and reply.** `0x73ba82` advances the slot generation and `0x73baa6` copies its complete knowledge.
`0x73bb0c` consumes the final request into `R+0x14`. After publication the tick thread captures each
changed generation into the world store. Even if persistence fails, the only permitted reply is the
private original. Uploads and replies have different envelopes. The reply writer at `0x6fcee0` consumes
the following fields inside the outer compression envelope.

```text
u32 version, u8 final, u32 entityBytes, entity, u8 knowledgeMode, u32 n, u32 ids[n], u32 values[n]
```

The two one-byte flags have different meanings. On upload the byte after decompression marks creator
choices. On reply the byte after the version marks the final save. On 27235125, `0x714ccb` reads
the outbound capacity at `R+0x120`. Including its compression byte, an uncompressed full reply takes
`15 + entityBytes + 8*n` bytes. Kiln refuses an upload before profile creation if that fallback cannot fit.

On the worker, both calls (`0x70e92b`, `0x70e9c1` for the uncompressed fallback) use the private
entity and arrays with mode 2 for a complete map. The worker keeps the game's outbound version and
final flag. It computes FNV over the new envelope and enters state 3 at `0x70ea83`. The chunk sender
reads the outer full-map flag from `+0xf8` and sends only versions bound to an encoded private reply.
The final flag at `+0xf9` is separate. A matching acknowledgement in state 4 advances a final send to
state 5 at `0x714471`. No client code or local file is patched.

**Evidence limits.** `native/services/characters/tests/server_characters_sigdb_test.py` checks the dedicated
executables 26404334, 26430253, 27054986, 27094742, 27235125 and 27410843. The host test exercises the actual
handlers against simulated game callbacks. Both checks stop at the network boundary. Client storage
re-encodes the received data. Only before/after hashes on a real client can establish byte equality of
`player_character` and `player_knowledge`. Report `fogofwar` and `voiceover` separately, as neither
travels through this exchange.

**Vanilla client test, 12 December 2026.** On dedicated 27235125 with a stock 27234833 client under
Proton, a saved level 20 character uploaded revision 6 and 1,161 knowledge pairs. All ten parts of
`fresh` applied. The game showed level 1, no gear and zero quests. An earlier experiment that omitted
the full channel 10 update left seven active and thirteen completed local quests visible. The full update
cleared them. The game can still show a locally tracked title with an undiscovered page. Lore and tutorial
counts are separate from personal quest progress.

After granting 17 XP, two Health Potions and a visible personal quest step, the server saved at world
revision 11. All three survived a normal leave, a rejoin and a dedicated restart. A second character on
the same account got a separate fresh record. `everyJoin` recreated the first character. On both
current-format characters the closed-game SHA-256 comparisons matched for `player_character`,
`player_knowledge` and `fogofwar`. The `character_data` and `voiceover` blocks changed.

**Older saves.** A revision 5 character with 58 knowledge pairs on disk uploaded revision 6 and 54
pairs even on a join deliberately refused before replacement. All five disk blocks stayed unchanged
on that refusal. On a successful visit the vanilla client wrote its upgraded representation, including
with server characters off. The server cannot detect the older disk revision in that upload.
On client 27234833 the accepted-save handler commits at `0x87c449` before checking the final flag at
`0x87c45c`. An upload acknowledgement alone never completes the final wait. The game's disabled-save
mode skips the request that triggers the server's final capture. The dedicated server can then retire
the player before saving their last changes. Kiln keeps the normal request and acknowledgement.

## 5. Quests: what is per world, what is per character **[data] [save]**

188 quests with their steps' `knowledgeRequirement` and `completionRequirement`. Of the requirements that name an object directly (the rest, 556, are `Extern` named queries):

| Object the step names | Requirements | Read in shared mode from |
|---|---|---|
| exists as world + player object | 163 | the **world's** map (rule below) |
| player object only | 93 | the character's `player_knowledge` |

The evaluator's rule (`quests.md` section 11 R1): in shared mode a Simple query reads the world object unless `isExplicitPlayerKnowledgeQuery` (96 of the requirements), and a
player-only object falls through to the player's map. Personal progression (`PlayerQuestProgressionMode`) reads the player's twins.

| | World quests (80) | Auto (76) | Player quests (32) |
|---|---|---|---|
| Mostly names | world + player objects (65 of 80) | mixed | player objects (29 of 32) |

Each quest's own `entryId` ("rewarded") is a **player** Bool, 188 of 188, never a world object.

What the files show:
```
world1.ksd world_knowledge: 527 ids, all static world objects; 0 quest entry ids
char 1   player_knowledge: 902 ids, all static player objects; 36 quest entry ids; 38 of the 163 step-visibility ids
char 2   player_knowledge:  48 ids; 7 quest entry ids; 0 step-visibility ids; 47 of the 48 also in char 1's
                            world1 has 27 of those 163 visibility ids set
```
So, per world and shared by every character: the world knowledge a quest step is usually read from (`world_knowledge`). With the character across worlds: its player knowledge, the
"rewarded" flags among it, its `activeQuestId`. A character taking a done quest to another world keeps its rewarded flag and sees that world's own progress for the steps.

**Consequence for Kiln.** Kiln's QuestBook mirrors the world part and is keyed per character as well (two characters on one world keep separate quests): it
stays on the world, keyed as `known_users` keys a character. `journal: native` quests mirror the book into knowledge, and their player-scope ids come along in the character's
`player_knowledge`, so a join on another world must clear what that world's book doesn't hold (`Kiln.Quests/EngineCharacters.cs`).

## 6. Skills **[save] [dis]**

Native skill nodes are in `player_character`, so they follow the character; the world holds none (`progression.md`). Kiln's overflow ("shadow") nodes stay out of that block on purpose
(`services/skills.md`: the character must stay valid on vanilla servers), and Kiln talent trees have no game-side storage. Both are character progress in the game's model, so they travel with
the character. Which path can carry them?

| Path | Verdict |
|---|---|
| `player_knowledge` entries | Round-trips, but a server without the object deletes the id at load (section 4 step 4), one u32 per id, and objects must be in the static map at boot. A character passing through a server without the mod would lose the data. Rejected. |
| A new block in `character<N>.ksd` | The block types are a fixed enum; the client's writer would drop it, and it never reaches a server. Rejected. |
| `player_character` nodes | Valid only up to the game's 256 nodes / 100 level slots, and the login check resets the whole tree for an unknown id on a vanilla server. Rejected (that is why shadow nodes exist). |
| A Kiln channel and a client-side file | Works with what Kiln has, mirrors sections 3 and 4. Taken. Vanilla clients stay server-side, per character. |

## 7. Limits of the identity

- **A copy is a new character.** The game's own copy to another slot or storage tab gives a new id, so a copy starts without the original's mod data. Seen on both characters.
- **Account 0**: a record with account 0 exists on old hosted data; on current hosted saves the account is the real one, Offline too. Kiln's key includes the account, so a character whose account
  key changed starts over on that world (same as the game's spawn data); its carried data comes from its sidecar.
- **The client chooses the id it sends.** The server trusts it (`0x7ac690` has no check). A client could claim another character's id, so Kiln scopes by account + id; the id alone gets it nothing on
  another account. Also, `known_users` holds 10 characters per account with LRU eviction; Kiln's world data has no such cap.
- **Game log**: a player known only from the game log (records unavailable on an unknown build) has no id: Kiln falls back to an account-only key.

## 8. Open questions
The derivation of `accountIdHash` from the platform id remains unknown.

## 9. The character on a client **[dis]**

The client names its character from the save system's selection when it logs in: `0x84d880` takes the selected slot
(`0xde3ab0`) and copies its id into the login message's `characterId` (above). In the main menu the pregame holds that save
system (`pregame + 0x140`), with the selected slot id (`u16` at `+0x7024e`, valid byte at `+0x70250`; low byte the index
plus one, high byte 0 local or 1 Steam Cloud) and one `CharacterRecord` per slot (from `+0x2ad8`, `0x560` bytes each,
`0x5600` between the storages; name `{char*, u64}` at `+0x10`, `CharacterId` at `+0x130`), the same numbers on clients
27234833 and 27410447 (features `characters.local`, `devbridge.load_world`). Start Play can free the pregame inside its own
handler, so `kiln.characters` reads the selection before each `pregameState` call (the hook goes in only once a mod uses
the read) and keeps the last one: in a world it is
the character that entered it (`native/services/characters/local_character.cpp`, `kiln.characters` `local`, since 1.0).
Read only; not yet seen in a running game.

## 10. The players a client knows of **[dis]**

`player_ui` (the client's UI update; clients 27234833 and 27410447 at `0x2bb458`) builds G38UiPlayData's player list each
step, the one the name plates and the map's player markers read. Its loop (`0x2bdf10` to `0x2be5f3`) walks the client
world's `BasicPlayerInfos`, 16 records of `0xa0` bytes (entity id at `+0`, an account key at `+8`, permissions at
`+0x9d`), and appends one record of `0x240` bytes to `{+0x467890 data, +0x467898 count}` for every slot whose entity is
**in the client world** (`0x2bdf2d`). The record: entity id `+0`, position `+0x10` (three floats, metres, from the 32.32
world position), name `{char*, u64}` at `+0xc0`, level `+0x1f8`. The local player's entity id is at G38UiPlayData `+0x20`.
So a player in the game whose character the server does not send to this client has a `BasicPlayerInfos` record and no
list record: in the game, not loaded. Whether the game's servers send far players' characters is not measured. After that
loop a second pass can append records for further entities (empty names); Kiln takes only the records of roster slots.

`kiln.characters` `client_players` (since 1.0, `native/services/characters/client_players.cpp`, capability
`characters.client_players`) copies both at the end of each client-world step, once a mod uses the read, and keeps the names
it has seen, by account key and entity id (one account can come back with another character), until the client world's
session number changes. Nothing is hooked or written; not yet seen in a running game.

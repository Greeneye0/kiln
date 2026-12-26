# Character data: per-character mod data, and what travels with a character

With [server characters](server-characters.md), carried data stays on that server and never updates the player's
local sidecar. Both the character and mod-value channels honor the profile's per-mod import choices. The
server ignores client storage copies and uses its own storage. The usual travel and storage rules below apply
when server characters are off.

Mods keep data per character, the way the game does: a world keeps its own record of each character, and a character brings its
own progress with it. Evidence for everything below: [`docs/re/characters.md`](../../re/characters.md).

| Layer | File |
|---|---|
| Symbols | `sigdb/symbols/server.d/characters.json` (feature `characters.id`, constant `characters/rec.character`) |
| Native | `native/services/characters/` → `kiln/services/kiln-characters.dll` (`kiln.characters` v1, `kiln_characters.h`) |
| Managed identity | `managed/services/Kiln.Players/PlayerCharacter.cs`: `Player.CharacterId`, `PlayerCharacters` |
| Managed data | `managed/services/Kiln.Saves/Characters.cs`: `CharacterKey`, `CharacterData`, `CharacterData.Carried`, events, `CharacterSettings` |
| Transport | `managed/services/Kiln.Saves/CharacterSync.cs`: channel `kiln:character` v1, the sidecar |
| Users | `Kiln.Quests` (`EngineCharacters.cs`), `Kiln.Skills` (`TreeRuntime.cs`, `GameShadow.cs`) |
| Test | `mods/tests/character-test/` (mod + `charnet.py`) |

## The game's model, and Kiln's
| | The game | Kiln |
|---|---|---|
| Identity | `CharacterId`, a GUID in the character file, sent in the login message, kept at player record +0x50 | `Player.CharacterId`, `CharacterKey(account, id)` |
| Respawn point (since 0.2.0-dev.32.37) | the character's respawn scene id, player record +0x70 (CharacterId + 0x20, the world's `KnownCharacter.lastRespawnPoint`); `KilnCharacterInfo.respawn`, appended, written when the caller's size covers it | `Players.RespawnPointOf` ([player-state.md](player-state.md#respawn-point-since-020-dev3237)) |
| A world's record of a character | `known_users`: account → up to 10 characters → base, respawn point | `CharacterData` |
| Shared world progress | `world_knowledge` | `WorldData`, and the game's world knowledge |
| A character's own progress | `player_character`, `player_knowledge` in the client's file; goes up at join, comes back at each world save | `CharacterData.Carried`, sidecar in the client's Kiln folder; offered at join, comes back at each world save |

The world save holds **no** per-player progress (`docs/re/quests.md` section 4 said it did; `docs/re/characters.md` section 4 has the correction).

## What travels and what stays

| Data | Where it lives | Travels? |
|---|---|---|
| Kiln quests (`QuestBook`), player and party scope | this world, this character (`CharacterData`, "book") | **no**: quests belong to the world |
| Kiln quests, world scope | this world (`WorldData`) | no |
| The game's world knowledge | the world save | no (the game's) |
| The game's player knowledge, native quests' player mirror | the character's save | yes, by the game. A join clears a native quest's mirror when this world's book has no such quest |
| Native skill nodes (up to the game's caps) | the character's save | yes, by the game |
| Overflow ("shadow") nodes | `CharacterData.Carried`, "gameShadow" | **yes** |
| Kiln talent trees | `CharacterData.Carried`, "talents:&lt;tree&gt;" | **yes** |
| Your mod's data | your choice: `CharacterData` or `CharacterData.Carried` | your choice |
| Character-owned entity records (`OwnedEntityRecords`) | this world, this character | no |
| Your mod's data on one item in the character's inventory (`InstanceData`, `Persist.World`) | this world's record of the character (`character-instances/<key>/<mod>`) | **no**: the item's data stays with this world |
| The same with `Persist.Carried` (since 1.0.0) | this world's record, and the player's copy `kiln/data/characters/items/<character>.json` on their own machine | **yes**, when both worlds and the player's game run Kiln 1.0.0 or later; `InstanceData.CarriedStatus` says why not per player |
| `WorldData`, `PlayerData`, `EntityData` | this world | no. `EntityData` on a player entity is `PlayerData`: per Steam id, not per character |

So one character on two worlds has separate quests and the same talents, and two characters on one world have separate everything.

## C#
```csharp
using Kiln;

var who = CharacterData.KeyOf(player.Entity);                 // CharacterKey: None for an unknown player
var world = CharacterData.Get<Standing>(who, "standing");     // this world's record of this character
var bag = CharacterData.Carried.Get<Perks>(who, "perks");     // goes with the character
bag.Unlocked.Add("ember");                                    // a live object: change it, Kiln saves it

[Subscribe] void OnImported(CharacterImportedEvent e)          // a client's copy came in: check it
{
    if (CharacterData.Carried.TryGet<Perks>(e.Character, "perks", out var p)) p.Unlocked.RemoveWhere(x => !Known(x));
}

// data your mod kept per Steam id before characters: moves once, to the first character that asks
CharacterData.MigrateFromPlayerData(who, "standing", player.SteamId, player.AccountId);
```

| Member | Threads | Notes |
|---|---|---|
| `Player.CharacterId` | any | `Guid.Empty` when unknown. Stays readable after the player left, until the slot changes hands |
| `PlayerCharacters.Available`, `Status`, `IdOf`, `AccountOf` | any | the native service |
| `CharacterKey(account, id)` | | `.IsNone`, `.IsAccountOnly`, `.Text`, `TryParse` |
| `CharacterData.KeyOf(entity)`, `LastOf(playerId)` | any / tick | `LastOf`: the character a Steam or account id last played in this world |
| `CharacterData.Get<T>(key or entity, k)`, `TryGet`, `Set`, `Remove`, `Contains`, `Keys`, `Characters`, `MigrateFromPlayerData` | tick, mod code | stays on this world. Same rules as `WorldData`: keys per calling mod, JSON, live objects, saved with the world |
| `CharacterData.Carried.*` the same, and `Revision(key)` | tick, mod code | goes with the character. Client-side and editable: see below |
| `CharacterData.Status` | any | `Sessions`, `Imports`, `Refused`, `Kept`, `Dropped`, `Updates`, `SidecarWrites` |
| `Skills.HolderOf(characterKey, legacySteamId?)`, `TalentHolder.Character`; `QuestHolder.OfCharacter(key, legacyAccount?)`, `QuestHolder.Character` | tick | the services' holders. A holder with only a Steam id or account means the character it last played here, else the data from before characters |

| Event | When | Thread | Cancel |
|---|---|---|---|
| `CharacterImportingEvent {Character, Player, Revision, ServerRevision, Mods, Reason}` | a client offered newer carried data, before anything is applied. Not when the setting refuses | tick | refuses the whole offer; the server keeps its copy, the client keeps its file. Since 1.0.0 it refuses that visit's carried item values too (`Persist.Carried`), in either order, for the whole visit |
| `CharacterImportedEvent {Character, Player, Revision, Applied, Kept}` | the data is in place. Check it here | tick | no |

## A character's items
Data a mod keeps on one item (`sword.Get(Kills)`, [saves.md "Instance data"](saves.md#instance-data-values-that-stay-with-one-item))
follows the item, and an item in a player's inventory belongs to the character:

- **In this world's record** (`Persist.World`, the default): at each world save the items with data in a player's
  inventory are written into the scope `character-instances/<character key>/<mod>` of the world's generation, with the
  inventory's whole list of items (the witness). `CharacterData.Keys` and `CharacterData.Carried.Keys` do not list it.
- **At a join** the records are matched once the character's inventory is initialized: a character that comes back
  exactly as it left gets every record back in its own slot, twins included; a character that comes back changed (played
  elsewhere, its file edited) gets back only what is certain (the one item that fits), and the rest is set aside and
  reported, never guessed.
- **At a leave** the item entities are destroyed with the character going back to its client; the records wait with the
  character at their last slots (`InstanceDataParkedEvent`, `PlayerLeft`), with no limit in sessions while the character
  stays away. An item trashed while the player is still in game is dropped (`Destroyed`).
- **In `Carried`** (data that travels to other worlds with the character, since 1.0.0): a mod made for mod API 1.0.0 or
  later declares `InstanceData.Key(name, new() { Persist = Persist.Carried })`; a mod made before still gets
  `KilnUnavailableException("saves.instance_data.carried")` and keeps `Persist.World`. Each save snapshots the
  character's Carried values (kiln.items pairs each saved record with the item entity it came from at a capture, and
  each rebuilt item entity with its record at a join: `items.storage.carried`); the player's Kiln keeps the snapshot
  next to the character (`kiln:carried-items`), and the next world takes it at the join under its own import rules
  (`importProgress`, this visit's progress decision above, `CarriedItemsImportingEvent`). A copy it does not take is
  kept as set-aside records of the character, which `/instances` and `InstanceData.Parked`, `Claim` and `Discard`
  resolve (with a reason), while the player's copy stays theirs. [saves.md](saves.md#carried-values-persistcarried)
  has the rules.
- A character without an id on this build (account-only key) keeps its items' data for the session only.

What a real client must still confirm (the guided client checks in `mods/tests/instances-test/ClientChecks.cs`; none
has run): that a character's inventory comes back at a join with the same flat slots and record fields, and the order
of the leave save, the items' destruction and the leave event. A lab with simulated players shows only that a
character's records wait across a leave, a rejoin in another slot and a restart, and attach to nothing (a simulated
player has no inventory).

## Character-owned entity records

`OwnedEntityRecords` stores independently created records in the server world's sidecar. A different character on the
same account has its own records. Each mod creates and reads records under definitions in its own namespace. A record
keeps its stable ID, definition, nonempty display name, positive payload version, JSON payload, desired presence and
revision. The payload limit is 8 KiB of UTF-8 JSON and 16 levels of nesting. The display name is trimmed and may be at
most 128 characters.

`OwnedEntityRecords.Create` returns the in-memory record and a receipt task. `OwnedEntityRecords.Update` and
`OwnedEntityRecords.Delete` apply to a current snapshot from this world session. After a restart or world reload,
use `OwnedEntityRecords.Find` with the character and stable ID to obtain a new snapshot. A deletion hides the
record immediately and saves a tombstone at the next save that captures it.

The receipt names the world file revision and save time, the character and record ID, and the record revision that
the sidecar actually committed. A change during a save can wait for the following save. A failed game write or
sidecar confirmation issues no receipt. A still-current change can be confirmed by a later save, and a superseded
change without a qualifying save completes with a null receipt. The task can finish outside the tick thread. Use
the tick thread for further game calls.

Unavailable definitions keep their data. Readers skip record envelopes written in an unknown format and preserve
their contents when saving. An earlier Kiln reader preserves the service bundle through the generic sidecar store.
Back up the world file with its sidecar. When Kiln loads an older sidecar, it keeps its records readable and refuses
changes until a matching backup is restored. This applies even if the older sidecar predates the first record.
Existing pet records stay with
[Pets](pets.md) and use its independent lifecycle. The record API stores desired presence for non-pet entities.
It accepts no live body, entity ID, ride state or lease.

### Restoring the body

Register your mod's definition with `OwnedEntityRecords.DefineBody`. Supply the current spawn template, its compatible
payload version and the upright bounds it occupies at yaw zero, measured from the spawn position at its feet.
The bounds must enclose the body. Since 1.0 `OwnedEntityRecords.Body(id)` reads a definition back as it was given, and
`OwnedEntityRecords.Bodies` lists them by ID: the calling mod's own of this mod load, as each mod sees records for its own
definitions (another mod's body reads null). Both are server tick reads, as `DefineBody` (elsewhere they throw); a late call of
a mod that has unloaded reads null or an empty list on any thread without a throw, as its definitions went with it. Call `OwnedEntityRecords.Restore(record, feet)` from the server tick after the owner
joins and the placement site is loaded. The current record must request presence and match the registered payload version.

Kiln must be able to keep temporary bodies out of the game save. Dedicated server builds 27054986, 27235125 and
27410843 support this. Since 0.2.0-dev.33.20, client builds 27234833 and 27410447 also support it when hosting
or playing alone. The mod requests restoration for the owner in that world. Records stay with the world.

On other builds or without a local server world, `Restore` returns `OwnedTransientSpawnUnavailable`.
On a supported build, missing `world.entity_incarnation` coverage returns `OwnedLifetimeUnverified`.
Keep the record on either refusal. Once both checks pass, Kiln returns the existing live body if it
has one or checks the proposed site before spawning.

Placement accepts full clearance. Since 0.2.0-dev.33.36, `Queries.CheckBodyPlacement` returns a full-clearance
candidate with advisory reason `RegisteredCollidersOnly` once the voxel samples, the whole voxel volume and the
entity-origin check pass and the engine's overlap finds no registered collider in the body's box while the touched
cells stay loaded. That is still registered-only physics: a shape from a neighbouring scene part that is not loaded,
or one the engine has not registered yet in this step, can be missed ([why](../../re/collider-registration.md)).
`OwnedEntityRecords.Restore` also keeps the legacy `ColliderRegistrationUnverified` fallback for older native builds.
Any collider contact, an unloaded cell, an exhausted budget or an unverified lifetime still declines the site.
When placement is pending, retry on a later step with the current record. A declined site leaves the saved record
available for another location.

A bound body is retired when the character leaves, the definition unloads, or the record is dismissed, changed or
deleted. If Kiln cannot establish what happened to a spawned body, it holds the claim until that generation is gone or
the world ends. Successful restoration returns a live entity generation. The record's save receipt separately confirms
the durable record revision. Adoption and the restoration of existing pet records remain under Pets.

## When the mod list moves a skill node
Native nodes live in the character's save, shadow nodes in `Carried`. A mod list that moves a node across keeps its unlock and level both ways: [skills.md](skills.md) "When the mod list moves a node". What the join check moved out of the save stays through a client's older carried copy coming in.

## How a character travels
Channel `kiln:character` v1 (not required: a client without it just doesn't take part). JSON; ids in this order: 0 `CharHello`, 1 `CharOffer`, 2 `CharResult`, 3 `CharUpdate`,
4 `CharAck`, 5 and 6 lab peers only.

1. The player is in game (about a second later). The server sends `CharHello {Character, World, Imports, MaxBytes, Revision}`.
2. The client answers with `CharOffer {Character, Revision, Mods}` from `kiln/data/characters/<id>.json`. One offer per session; an offer for another character is refused.
3. **The newest revision wins.** Client newer: its copy replaces the server's, after the checks below. Equal or older: the server's copy stays, and the client gets what it lacks.
4. At each world save (autosave every 30 s, a player leaving, `Saves.Request`, shutdown), the server diffs the character's carried data against what the client has. A change makes a new
   revision and a `CharUpdate`. The client merges it into the file (keys the update doesn't name stay), keeps the previous file as `.prev`, and answers `CharAck`. What isn't acknowledged goes again at the next save.
5. Leaving: the game saves when a player leaves and its client waits for its character (`docs/re/characters.md` section 4), so the update arrives in that window. A last push runs when the session closes. Player storage captured with the leave save (or a closing hosted world's final save) commits after the session closed: for up to two minutes Kiln still sends that storage pair alone (a hosted player's sidecar is written directly), never progress. The player's game may already be closing when the last update arrives. So at a joined player's next join the server looks for the storage of the last update it sent in their copy. An update that is not in it stops counting (the revision goes back by one), so a copy that never got it is newer after they play elsewhere, and kiln.log says `its copy does not show that one` when the two hold different storage.

- **In a hosted game** this machine's player has no messages: the same code reads and writes the sidecar directly. Other players who joined that game use the channel.
- **Vanilla clients** never get a hello. Their data stays on the server, per character, at revision 0. If they later come with a Kiln client that has a newer file, the file wins.
- **Why not the game's path**: `player_knowledge` drops ids the server's static map lacks at each load, so a character passing through a server without the mod would lose them; the character file's block types are a fixed enum and never reach a server; skill nodes past the caps break vanilla servers. Details in `docs/re/characters.md` section 6.
- **Why the file isn't next to the character save**: nothing may be written into the game's save folders (the game's migration scan moves unknown files, Steam cloud owns the other set). The name carries the CharacterId, so it still finds its character.

## What a server checks
A client's copy is treated as the game treats a character: client-side and editable. So don't put anything in `Carried` that a server must trust.

| Check | Effect |
|---|---|
| Setting `importProgress: false` | no carried progress is taken or sent; this server keeps its own progress per character. Player storage has its own setting below |
| Setting `storage.trustClient: false` | no client storage is instantiated or sent back. This server uses its own paired storage; an unpaired copy is parked if the client reports a newer revision, because storage changed elsewhere |
| Over `maxImportBytes`, `maxKeys`, or `maxCharactersPerAccount` new characters | the whole offer is refused; nothing changes on either side |
| A value over `maxValueBytes`, a broken key, a mod id with other characters than letters, digits, `.`, `_`, `-`, `:` | that entry is dropped from what the server takes |
| A mod not loaded here | its data is **kept, not applied**: stored, passed on, read by nobody |
| A value that doesn't read as its type (`Get` throws `InvalidDataException`) | your mod decides. Kiln.Skills removes it, and the removal reaches the client's file |
| Talent trees (Kiln.Skills, at `CharacterImportedEvent`) | levels cut to `MaxLevel`, nodes whose requirements don't hold removed, a tree that costs more than the character has reset for free (as the game does at login). Nodes and trees this server doesn't have stay, not applied |
| Shadow nodes | levels of nodes this tree doesn't have aren't loaded and stay in the data. A set that costs more than the character has is reset for free, and only those nodes: the game's login check judges the native tree alone (skills.md). `Granted` points are taken as they are: use `importProgress: false` where that matters |

`kiln/config/characters.json` (server, read at each join; a file that doesn't parse refuses imports until it is fixed):
```json
{
  "importProgress": true,            // false: refuse imported progress
  "storage": { "trustClient": true }, // false: keep server storage; clients may withhold, never add
  "maxImportBytes": 204800,
  "maxValueBytes": 65536,
  "maxKeys": 256,
  "maxCharactersPerAccount": 32
}
```

Missing settings default to true. An unreadable `characters.json` disables both imported progress and trusted client storage until it is fixed. The settings are independent: `importProgress: false` with `storage.trustClient: true` refuses progress but still lets storage travel.

### Player storage copies (since 0.2.0-dev.30.7)

Kiln-owned storage uses mod `kiln-items`, key `storage`, over the same `kiln:character` v1 offer/update channel. The server copy is the generation scope `player-storage/<character key>`. It is frozen with the game's character capture and queued at captures-done; the existing stage barrier holds the world write (and therefore character publication) until the pending copy is durable. It is sent back only after world-written; a failed world write keeps the pending copy. As with other Kiln saves, the barrier is bounded: if disk writes fail or the wait expires, the game continues, storage is marked degraded, and its in-memory pair is retained for the next save instead of publishing an undurable carried copy.

Storage does not use the progress newest-revision rule. A carried pair marked `emptyFallback` cannot displace an existing server copy. Kiln sets this optional v1 flag when reading or rebuilding a personal pair rejects all its records into quarantine and leaves no live or parked records. The flag persists across empty saves and clears when a record is captured. Missing definitions normally stay parked. An unpaired arrival or an empty holder alone does not set the flag. Deliberate unequips travel as usual.

If a marked offer would win, Kiln keeps a newer valid current destination payload instead of reviving its superseded history. Only an exact match on the client's current payload or one of its aliases can override an otherwise winning failed server pair. Older hosts such as dev.32.37 ignore the flag and can drop it on recapture. Update both hosts before travelling. An already empty unmarked save cannot reliably distinguish an earlier failure from a removal.

Among eligible copies, a copy paired with the arriving character inventory wins, with the highest revision among matching pairs; only if none matches does the newest unpaired copy win, with a warning. History keeps up to 8 carried and 32 server pairs, within separate 128 KiB carried and 1 MiB server document caps (`kiln-items/storage` uses at least 128 KiB during offer validation even when `maxValueBytes` is 64 KiB). Kiln logs at Info when the byte limit requires dropping older pairs within those windows. It protects current storage, parked items, quarantine and the newest historical entry. If that protected minimum still exceeds a side's cap, its previous copy stays unchanged and `Saves.PlayerStoragePersistenceFailure` plus the `saves.player_storage` capability report degraded persistence; the next save retries. Equal consecutive contents share records through optional `pairs` witness aliases. Unknown storage keys and overflow after a slot-count reduction stay parked. Unsupported future document versions stay read-only, whole. Malformed entries go to quarantine with their bytes and reason. An unparseable sidecar is preserved as `.corrupt-<stamp>` before replacement; atomic writes retain `.prev`.

A player's game has 15 seconds from the join to offer its storage before the server chooses its own candidates (`client offer late` in the log). A client without Kiln is normally waited for just as long: a server that lets everyone in calls a client "without Kiln" only after 20 seconds in game (a server that holds such clients back before they enter knows it sooner, and does not wait). Hosted local players use their sidecar directly. Saving or leaving before restoration never replaces existing records with an empty pair.

Since 0.2.0-dev.33.31 the server goes on asking a Kiln client after those 15 seconds, every 30 seconds and at most ten times (not on a server with [server characters](server-characters.md)). A late offer never becomes live storage that session. From then on the player's copy is updated at this server's world saves, so the player goes home with what this server holds. Two cases change what is sent:
- The late copy holds storage this server has not had (a first visit with filled storage, or storage changed elsewhere): the server sends no storage for the rest of the visit, because an update replaces the player's storage whole. A late copy is replaced only when it is the last one this server sent, or holds what this server restored at the join, holds now, or once saved with the same inventory. An empty copy is judged the same way.
- The late copy has a newer revision than the server's: nothing of its progress is taken, and none is sent back. The player's copy gets only storage and give numbers, under the revision it offered, so the next join decides about progress as after a visit with no offer.

A copy left with the player stays theirs at later joins too. Which copy is loaded is decided as above; when that is the server's, the player's still gets no storage from there, as long as it holds what this server has not had. The same goes for a copy offered in time that was made in worlds the player hosted and never went through a server. The player is told at each such join. To use their own copy on that server they play in a world of their own, where it is loaded and saved with their inventory, and join again: it matches then and is loaded. It **replaces** what the server had stored for them in the meantime, so they take what they need from there first, in the backpack.

What only the server had is not lost when the player's own copy replaces its storage (since 0.2.0-dev.33.33). It is held beside the loaded storage with the reason "changed elsewhere since this server's copy", like the held items described below: the player gets a notice (the host of a world reads that they can release it themselves), kiln.log names each key and its release command, and `/playerstorage list <player>` shows it. That covers items added here while the copies were apart, and items of a last update that never reached the player's game.

- **What the player's copy had stays out of it**, whatever became of it there. So travelling between servers with one storage holds nothing, however long the player was away. Every update notes in the player's copy what this world put into it, so the copy itself shows what arrived. An older Kiln carries those notes along.
- **Items count by what they are and how many there are.** One that lies in another storage now, is more worn or was split off a stack is still the same one, and of a stack that grew only what was added is held. An item whose level, upgrades, look or gem changed here in an update that never arrived counts as another one: it is held, while the player has it as it was before.
- **Before a release, an admin looks at what the player carries.** After a crash of the player's game the same items can be in the backpack too, and an improved item can be there in its earlier state.
- **Held items go home with the player's copy while they fit** (128 KiB, several hundred stacks). When they don't, they stay on this server only, and the storage in use still goes home. kiln.log says how many stayed.
- **One list takes 64 stacks of a storage, held and waiting together.** Held ones without room there go to a further list named after the storage, such as `mod:bag.held2`. It has its own line and its own release command in `/playerstorage list`. What a mod noted on such an item (`InstanceData`) may not come along. When the player has 128 storages in all, no name is left for another list. Then the bytes go to quarantine, the notice and kiln.log say how many, and `/playerstorage release` cannot give them back.
- **Items that only wait for their mod need no release.** They can lie in one list with held ones, since a storage has one such list. They go back into the storage when the mod is there again, also when it stopped while the player was in game. An older Kiln holds that whole list until an admin releases it.
- **Sometimes the server can't tell what the player's copy had.** An older Kiln saved the storage here, the world was put back to an older save, or the items came here with another copy of the player's (from a second computer, or one that another server has replaced since). It does not hold the ones in doubt, and kiln.log says how many. Older saves of the world still have them.

This is tested with worlds that are saved, closed and loaded again, not yet between two real servers.

kiln.log numbers the visits and says at the end of each the last revision sent to the player's copy (or that none was), then what the player's game acknowledged afterwards. `its own extra storage was left as it came` marks a visit that sent no storage.

With `storage.trustClient: false`, client records are never instantiated. A newer client document can still **withhold** an unpaired server copy: it is parked with the reason "changed elsewhere since this server's copy", rather than duplicating items moved into the backpack on another world or by offline return. A forged revision can hold only that character's storage, not add items. Parked storage can be explicitly returned through the admin-only orphan-return command described below.

Offline return adds up to 8 explicit `returns` markers to the storage document. A marker records its positive revision and the old/new character witnesses. When no copy pairs with the arriving character, a return marker holds a server copy outside the client's exact post-return lineage, even if that server's revision is newer and either import setting is disabled. Pre-return recovery history is not permission to restore returned records. No marker means ordinary unpaired play keeps the normal selection rule.

A vanilla client sends no sidecar. If no valid client storage document arrives and Native reports extra main inventory pages, an unpaired server copy is held with reason **returned outside Kiln**. Extra backpack pages alone do not count. Another inventory mod may cause a conservative false-positive hold: nothing is deleted. A paired arrival bypasses this new hold, and the next save pairs the held state with the character, so the same arrival does not create another hold on every rejoin.

The player receives a plain chat notice, including on vanilla clients. Each held key logs its player's name, character id, stack count, reason and exact release command. An admin can inspect `/playerstorage list <player>` and use `/playerstorage release <player> <key>` to return what fits to the backpack; the remainder stays parked. `<player>` is the player's name as the notice and log print it (quoted when it has spaces) or the character id, not an entity id: entity ids pass to the next player in the slot. A release needs the player in game as that character. Release is admin-only because releasing a genuine offline-return hold can duplicate items. Do not delete the sidecar or server scope to clear a warning. A key has at most 64 parked records: when live records join a held bag, they get free slot numbers after the held records. Excess keeps its original bytes in quarantine (`parked storage full`) and is logged with player/key; it is not directly releasable by the orphan-return command in this document version.

## The move from account-keyed data
Kiln.Quests and Kiln.Skills kept `book`, `gameShadow` and `talents:<tree>` per Steam id, else account id, else host key 1.

- The first character of the account that loads a key takes it: the entry **moves** (`Kiln.Saves: ... the account-wide data of <id> now belongs to character <guid> (migrated once ...)`). Later characters start without it.
- Moved, never copied, and in the same world store: a crash before the next save gives the old generation, with the data where it was. Nothing can end up on two characters.
- Per world: another world's old data moves when a character first loads it there. If the character arrives with a carried `talents:<tree>` from its file, the file's copy stands, and that world's old entry stays for the next character without one.
- An offline `QuestHolder.OfAccount(id)` or `new TalentHolder(steamId, EntityId.None)` follows `CharacterData.LastOf`: the character that id last played here.

## Limits
- **A copy is a new character.** The game's copy to another slot or storage tab gives a new id, so it starts without the original's mod data, on every world. To keep it, copy `kiln/data/characters/<old id>.json` to `<new id>.json` with the game closed.
- **An unknown build** (the signature doesn't match): `CharacterId` is empty, keys are account-only (`CharacterKey.IsAccountOnly`), characters of one account share their data as before, nothing travels. kiln.log says so once. This is the most stable derivation without the game's id.
- **The account is in the key**, as in `known_users`: a character whose account key changed starts over on that world, except what its file brings.
- **The file and the character save aren't one transaction.** Restoring an old character save by hand leaves the file at its newer revision. The launcher's save backups, archives and transfers hold `kiln/data/characters/` too, since 1.0.0 with the travelling item values in `items/`, and put it back with the save; a backup from before 1.0.0 leaves those as they are.
- **A 1.0.0 transfer imported on an earlier Kiln.** That Kiln puts the travelling item values beside the records, as `items-<character>.json`, and doesn't use them. Neither it nor 1.0.0 changes or deletes that file by itself; only another import, a restored backup or a profile switch replaces it, each after a backup. After updating that PC to 1.0.0, import the transfer again and the values are in their place; but an import puts everything in the transfer back to the moment it was made, so anything newer there is then only in the safety backup the launcher makes first. To keep what is newer, before playing with 1.0.0 export a new transfer on that PC (`Kiln mod data only` is enough) and import that one there.
- **Profiles with their own saves, between 1.0.0 and an earlier Kiln.** A save set made by an earlier Kiln holds no travelling item values, and that Kiln leaves the ones of the profile played last in the game folder. A character that is in two such profiles can therefore have the other profile's values after a switch made there. No save set and no backup of that switch holds the ones it had: they are in the last world that saved them, which keeps its own at the character's next visit and sets values of another line aside ([kept offers](saves.md#carried-values-persistcarried)).
- **Restoring an old world** brings back its quests and its copy of the carried data; a character with a newer file overrides that copy at its next join.
- **Revisions count changes, not history.** A character played as a vanilla client on a server, then joining there with a Kiln client whose file is newer, loses that server-only progress (the world store's older generations still hold it).
- `maxImportBytes` also caps what the server sends. Changes over it stay on the server (error in kiln.log).
- A server you join can write your file, like it writes your character save; only `.prev` keeps the step before.

## C (`kiln_characters.h`)
```c
#include "kiln_characters.h"   /* native/services/characters/ */
const KilnCharactersApi* C = api->service((KilnStr){KILN_CHARACTERS_SERVICE, 15}, 1);   /* in on_ready */
KilnCharacterInfo i = {sizeof i};
if (C->by_handle(player.handle, &i) == KILN_OK) { /* i.id (16 bytes, the save's byte order), i.account */ }
```
`status`, `by_handle`, `by_slot`: any thread, from a snapshot taken each server-world step. `simulate(slot, account, id)`: labs only, `KILN_CHARACTERS_SIMULATE=1`.

## Testing
```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/character-test/CharacterTest.csproj -c Release -o $KILN_OUT/mods/character-test --artifacts-path $KILN_OUT/dotnet
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any
echo '{"labPort": <P>}' > ~/srv/enshrouded/labs/<lab>/kiln/config/network.json
tools/lab/lab.sh start <lab>            # boot 1: writes account-keyed data the old way
tools/lab/lab.sh stop <lab>; tools/lab/lab.sh start <lab>   # boot 2: the migration, two characters on one account
tools/lab/lab.sh stop <lab>; tools/lab/lab.sh start <lab>   # boot 3: everything came back
mods/tests/character-test/charnet.py --port <P> --lab <lab dir> --sidecar <scratch file> --phase first      # the channel, checks, the setting
# restart the lab: --phase restart. Move kiln/data/worlds aside (another server) and restart: --phase other. Put it back and restart: --phase back
# as a hosted game's local player: --phase hosted1; delete kiln/data/worlds, restart: --phase hosted2
KILN_PLAYERS_SIMULATE='kiln\mods\character-test\fixtures\two-characters.log' KILN_CHARACTERS_SIMULATE=1 tools/lab/lab.sh start <lab>   # on a clean store
```
`kiln/data/character-test/boot.txt` counts the boots (delete it and `kiln/data/worlds` to start over; write 0 for a boot 1 or 2 for a boot 3 when you swap stores). The simulated
run replays one Steam account as two players (slots 0, 1) playing two characters, through the real join and leave events.

## Lab results (no client)
```
characters: CharacterId at record +0x50, account at +0x48, 16 records of 0x148 bytes
character-test: PASS kiln.characters found the CharacterId at record +0x50 (... Resolved = True, Records = True, Known = 0, RecordOffset = 80 })
Kiln.Saves: kiln-quests key 'book': the account-wide data of 8502796096475496449 now belongs to character aaaaaaaa-… (migrated once; ...)
character-test: PASS migration: the first character got the account's quest where it stood (character-test:errand: Active at two)
character-test: PASS migration: the second character of the account has no such quest
character-test: PASS two characters: separate progress
characters: lab:lab-1 character aaaaaaaa-…a: took its carried data, revision 2 -> 3: applied [character-test, kiln-skills], kept unread [], dropped []
```
| Run | Result |
|---|---|
| boots 1, 2, 3 | 11, 29, 13 PASS, 0 FAIL |
| simulated players | 14 PASS, 0 FAIL |
| `charnet.py` first, restart, other, back, hosted1, hosted2 | 37, 8, 10, 4, 8, 6 PASS, 0 FAIL |
| regressions | skills-test 38 then 32; quest-engine-test 143 then 8; questnet.py 30; players-test 30; quest-native-test 56 then 39 (its other 6 checks need the sample mod deployed); saves-test 27 then 7 alone, its kill -9 phases not run (with other test mods in the lab its "first run: no mod data yet" check failed, most likely because their saves ran first: `Commit` sets the match to Exact); 0 FAIL otherwise |

## Manual test
Everything below is what the lab cannot show: a real record, a real client, the screens.

### Setup (game closed)
```sh
export KILN_OUT=<build dir>
tools/client/client.sh backup-saves
dotnet build mods/tests/character-test/CharacterTest.csproj -c Release -o $KILN_OUT/mods/character-test --artifacts-path $KILN_OUT/dotnet
dotnet build mods/samples/SkillTreeSample/SkillTreeSample.csproj -c Release -o $KILN_OUT/mods/skilltreesample --artifacts-path $KILN_OUT/dotnet
dotnet build mods/samples/quests-sample/QuestsSample.csproj -c Release -o $KILN_OUT/mods/quests-sample --artifacts-path $KILN_OUT/dotnet
tools/client/client.sh deploy --real --policy any --mod $KILN_OUT/mods/character-test --mod $KILN_OUT/mods/skilltreesample --mod $KILN_OUT/mods/quests-sample
```
LOCAL tab only; stop if kiln.log shows a world slot `0x01xx`. Client log: `tools/client/client.sh logs 3000 | grep -E 'characters:|account-wide|saves: world loaded'`.

### A. Two characters on one hosted world: separate quests and talents
Play → **LOCAL** tab → slot 1 (a character copy) → world1 → Start → Offline.

| # | Do | See | kiln.log |
|---|---|---|---|
| A1 | Spawn in | | `saves: world loaded: slot 0x0002 (world1.ksd)`; `characters: slot 0 handle 0x…: character <id A>, account <account>`; `characters: <name> character <id A> in game (this machine's player)` |
| A2 | First time with old data | your old quests and talents are still there | `the account-wide data of <id> now belongs to character <id A>`, once per key |
| A3 | F6 → the sample's quest; advance it a step (Q2..Q5 of `services/quests.md`) | the quest moves on | `character:<account>.<idA> quests-sample:ember_errand: step meet done` |
| A4 | Esc → Ember Arts → Unlock Kindle | Kindle 1/3, Intelligence +1 | `skills: skilltreesample:ember: … character <id A> Unlock kindle 0 -> 1` |
| A5 | Wait 30 s or quit to menu | | the game folder has `kiln/data/characters/<idA>.json`: `"kiln-skills"` with `talents:skilltreesample:ember`, no `kiln-quests` |
| A6 | Quit to menu. LOCAL slot 2 (a second character) → the **same** world1 → Start | The game's journal: the errand from the start, not at the first character's step; Ember Arts: Kindle 0/3, Intelligence as the second character's own | `character <id B>`; no second "account-wide" line |
| A7 | Advance the errand one step; unlock Kindle | only the second character's state moves | `character:<account>.<idB> quests-sample:ember_errand: step meet done`, `… character <id B> Unlock kindle 0 -> 1` |
| A8 | Quit. LOCAL slot 1, world1 | the first character's quest and Kindle as they were left | `its sidecar (revision N): the server's copy is as new or newer` |
| A9 | World quest (the sample's World Watch) | one state for both characters: same count on both | `world quests-sample:world_watch` |

### B. One character from a hosted world to a lab: same talents, separate quests
```sh
tools/lab/lab.sh start character-data     # UDP 26390; it has the same mods after: tools/deploy-server.sh ~/srv/enshrouded/labs/character-data --policy any
jq -r '.userGroups[] | select(.name=="Admin").password' ~/srv/enshrouded/labs/character-data/enshrouded_server.json
```
| # | Do | See | Lab kiln.log | Client kiln.log |
|---|---|---|---|---|
| B1 | Join "Kiln lab character-data" as the first LOCAL character with that password | | `characters: slot N handle …: character <id A>`, `in game; imports allowed`, then `took its carried data, revision 0 -> N: applied [kiln-skills]` | `characters: joined as character <id A>: offering revision N` |
| B2 | Esc → Ember Arts | Kindle 1/3, Intelligence +1: the talents came along | | |
| B3 | The game's journal | the errand from the start: this world's quests are its own | no `quests-sample:ember_errand` from before | |
| B4 | Unlock Kindle's second level; advance the errand one step; wait 30 s | | `update revision N+1`, debug level | the file's `revision` is N+1 |
| B5 | Leave the lab. Host world1 again with that character | Kindle 2/3 (from the lab); the errand where **world1** left it (A3), not the lab's | `its sidecar (revision N+1): taken` | |
| B6 | Lab: put `{"importProgress": false}` in `kiln/config/characters.json`, rejoin | Kindle as the lab last had it, your file unchanged (compare `revision`) | `imports refused here` | `this server keeps its own copy` |
| B7 | Optional: rejoin without Kiln (play-once vanilla), with `importProgress` back on | talents per `/talents`, kept per character on the lab | `in game` with no `took` | |

### C. Native quests across worlds (`"journal": "native"`)
With `mods/samples` native quest data on both sides: start a native quest on world1, then join the lab with that character: the game's journal must not show it there. Lab kiln.log: `… knowledge id(s) from another world cleared: no record of this quest in this world`. Back on world1 it is shown again (the mirror runs from the book).

### Afterwards (game closed)
`tools/lab/lab.sh stop character-data`; `tools/client/client.sh undeploy --real`, or redeploy your usual set. The test's sidecars are in the client's `kiln/data/characters/`; delete them to start over.

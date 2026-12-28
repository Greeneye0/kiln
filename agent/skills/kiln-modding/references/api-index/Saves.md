# Saves (Kiln.Saves)

## BackupInfo — A backup made by `Saves.Backup`: the world file and the matching Kiln sidecar generation.
- `BackupInfo(string Name, string Directory, DateTimeOffset Created, string WorldId, uint Revision, uint WorldUnix, SaveReason Reason, int Files, long Bytes, int DataBundles)`
- `Bytes { get; init; } -> long` — The total size of those files in bytes.
- `Created { get; init; } -> DateTimeOffset` — When the backup was made (UTC).
- `DataBundles { get; init; } -> int` — How many mod data bundles of the matching sidecar generation the backup holds.
- `Directory { get; init; } -> string` — The backup's folder.
- `Files { get; init; } -> int` — How many files the backup holds.
- `Name { get; init; } -> string` — The name given to the backup.
- `Reason { get; init; } -> SaveReason` — The reason of the save the backup was made from.
- `Revision { get; init; } -> uint` — The world file's revision in the backup.
- `WorldId { get; init; } -> string` — The world's GUID as text.
- `WorldUnix { get; init; } -> uint` — The save time in the world file's header (UTC seconds, 0 when unknown).

## CarriedItemsImportedEvent `1.0.0` — A player's carried item values (`Persist.Carried`) are on their items here: the snapshot is this world's last, and the next save descends from it.
- `Applied { get; } -> IReadOnlyList<CarriedItemValue>` — The values now on items.
- `Character { get; } -> CharacterKey` — The character whose carried values these are: the one the player is in game as.
- `DisplayName { get; } -> string` — "Carried item data of" the player's name (or the character's id).
- `DisplayNameSource { get; } -> DisplayNameSource` — `DisplayNameSource.Game` for the player's name, `DisplayNameSource.Derived` otherwise.
- `Kept { get; } -> int` — How many values of the snapshot were not attached: this world keeps them for inspection...
- `Player { get; } -> EntityId` — The player's entity in game: the values are on items in its inventory.
- `Revision { get; } -> ulong` — The snapshot's revision.

## CarriedItemsImportingEvent `1.0.0` — A player's Kiln offered carried item values (`Persist.Carried`) that this world would take: a first visit, or a descendant of the last snapshot this world made or took.
- `Character { get; } -> CharacterKey` — The character whose carried values these are: the one the player is in game as.
- `DisplayName { get; } -> string` — "Carried item data of" the player's name (or the character's id).
- `DisplayNameSource { get; } -> DisplayNameSource` — `DisplayNameSource.Game` for the player's name, `DisplayNameSource.Derived` otherwise.
- `Player { get; } -> EntityId` — The player's entity in game: the values go onto items in its inventory.
- `Reason { get; set; } -> string` — Shown in the log and sent to the player's Kiln when canceled.
- `Revision { get; } -> ulong` — The offered snapshot's revision.
- `Values { get; } -> IReadOnlyList<CarriedItemValue>` — The values that would go on items now.
- `WorldRevision { get; } -> ulong` — The revision of the last snapshot of this character's carried values that this world made or took (0: none, a first...

## CarriedItemStatus `1.0.0` — The answer to `InstanceData.CarriedStatus`: whether a player's `Persist.Carried` values can travel with their character now.
- `CanTravel { get; } -> bool` — True when the character's carried values go with it at the next confirmed save.
- `Character { get; } -> CharacterKey` — The player's character (none when the entity is no player with a known character).
- `DisplayName { get; } -> string` — A name to show: "Carried item data of" the player's or character's name.
- `DisplayNameSource { get; } -> DisplayNameSource` — `DisplayNameSource.Game` when the name is the player's, `DisplayNameSource.Derived` when Kiln made it from the...
- `ParkedCount { get; } -> int` — Unresolved offers of the character kept here, not attached (stale, refused, conflicting, or values that did not fit...
- `Pending { get; } -> bool` — True while this visit's carried values are still being decided (a snapshot on its way): carried values of the...
- `Reason { get; } -> string` — Why not, or what is pending; "" when `CarriedItemStatus.CanTravel` and nothing is pending.
- `Revision { get; } -> ulong` — The revision of the last snapshot of the character's carried values this world took or made (0: none).

## CarriedItemValue `1.0.0` — One carried value of a player's snapshot (`Persist.Carried`) and the item it is for: one that would go on the item (`CarriedItemsImportingEvent.Values`), or one now...
- `DisplayName { get; } -> string` — Whose value and on what: "\<mod's name>: \<key> on \<item's name>", the mod's id when it has no name here, and the...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where the item's name in it comes from.
- `Item { get; } -> ItemInstanceRef` — The live item in the player's inventory the value is for.
- `Json { get; } -> string` — The value as JSON, as the player's Kiln offered it (editable there: check it).
- `Key { get; } -> string` — The key's name, as that mod declared it (`Persist.Carried`).
- `Mod { get; } -> string` — The id of the mod that declared the key.

## CharAck — Client to server: an update was written to the client's sidecar.
- `CharAck(Guid Character, long Revision)`
- `Character { get; init; } -> Guid` — The game's character id.
- `Revision { get; init; } -> long` — The revision the client wrote.

## CharacterData — Per-character mod data of the calling mod: one world's record of one character (like `PlayerData`, but two characters of one account have separate data).
- `static Characters { get; } -> IReadOnlyList<CharacterKey>` — Characters the calling mod has data for in this world.
- `static Contains(CharacterKey character, string key) -> bool` — Whether the character has a value under `key`.
- `static EnsureStarted() -> void` — Starts the channel and the session tracking (Kiln.Skills does this at Kiln's first service tick).
- `static Get<T>(CharacterKey character, string key) -> T` — The object stored under `key` for the character, created with `new T()` if there is none.
- `static Get<T>(EntityId player, string key) -> T` — `CharacterData.Get` for a player in game.
- `static KeyOf(EntityId player) -> CharacterKey` — The character of a connected player (`CharacterKey.None` when the player is unknown).
- `static Keys(CharacterKey character) -> IReadOnlyList<string>` — The calling mod's keys for the character, a snapshot.
- `static LastOf(ulong playerId) -> CharacterKey` — The character last played by this Steam or account id in this world, none if unknown.
- `static MigrateFromPlayerData(CharacterKey character, string key, params ulong[] playerIds) -> bool` — Moves the calling mod's `PlayerData` entry to this character, once: only when the character has no such key yet.
- `static Remove(CharacterKey character, string key) -> bool` — Removes the character's key (from the next save on).
- `static Set<T>(CharacterKey character, string key, T value) -> void` — Stores `value` for the character under `key` (replacing what was there).
- `static Status { get; } -> CharacterSyncStatus` — Counters of the transport.
- `static TryGet<T>(CharacterKey character, string key, out T? value) -> bool` — Reads the object stored under `key` for the character without creating one.

## CharacterData.Carried — What travels with the character: the same API, but a Kiln client keeps a copy next to its character and offers it to the next server, and the server sends changes...
- `static Characters { get; } -> IReadOnlyList<CharacterKey>` — Characters the calling mod has carried data for in this world.
- `static Contains(CharacterKey character, string key) -> bool` — Whether the character carries a value under `key`.
- `static Get<T>(CharacterKey character, string key) -> T` — The object carried by the character under `key`, created with `new T()` if there is none.
- `static Get<T>(EntityId player, string key) -> T` — `Carried.Get` for a player in game.
- `static Keys(CharacterKey character) -> IReadOnlyList<string>` — The calling mod's carried keys for the character, a snapshot.
- `static MigrateFromPlayerData(CharacterKey character, string key, params ulong[] playerIds) -> bool` — See `CharacterData.MigrateFromPlayerData`.
- `static Remove(CharacterKey character, string key) -> bool` — Removes the carried key (from the next save on).
- `static Revision(CharacterKey character) -> long` — The revision of this character's carried data on this server (+1 each time a save finds a change, and one back when...
- `static Set<T>(CharacterKey character, string key, T value) -> void` — Stores `value` for the character to carry under `key` (replacing what was there).
- `static TryGet<T>(CharacterKey character, string key, out T? value) -> bool` — Reads the object carried by the character under `key` without creating one.

## CharacterImportedEvent — A character's carried data was replaced by what its client offered.
- `CharacterImportedEvent(CharacterKey character, EntityId player, long revision, IReadOnlyList<string> applied, IReadOnlyList<string> kept)`
- `Applied { get; } -> IReadOnlyList<string>` — Mods loaded here whose data came in.
- `Character { get; } -> CharacterKey` — The character whose carried data was replaced.
- `Kept { get; } -> IReadOnlyList<string>` — Mods not loaded here: their data is stored and passed on, nothing reads it.
- `Player { get; } -> EntityId` — The player, none for a lab peer.
- `Revision { get; } -> long` — The revision the server now holds, taken from the client's offer.

## CharacterImportingEvent — A client offered newer carried data for a character.
- `CharacterImportingEvent(CharacterKey character, EntityId player, long revision, long serverRevision, IReadOnlyDictionary<string, IReadOnlyList<string>> mods)`
- `Character { get; } -> CharacterKey` — The character whose data the client offered.
- `Mods { get; } -> IReadOnlyDictionary<string, IReadOnlyList<string>>` — Mod id -> its keys in the offer.
- `Player { get; } -> EntityId` — The player, none for a lab peer.
- `Reason { get; set; } -> string` — Shown in the log and sent to the client.
- `Revision { get; } -> long` — The client's revision and the server's.
- `ServerRevision { get; } -> long` — The revision the server holds for this character.

## CharacterKey — Who a character is: the game's CharacterId under the account that plays it.
- `CharacterKey()`
- `CharacterKey(ulong Account, Guid Id)`
- `Account { get; init; } -> ulong` — The game's account key (`Player.AccountId`).
- `static explicit operator PlayerRef(CharacterKey k) -> PlayerRef` — The person behind a character, as a `PlayerRef` with the character id only: no Steam id (the key's...
- `Id { get; init; } -> Guid` — The game's CharacterId.
- `IsAccountOnly { get; } -> bool` — The game's character id is unknown on this build: this key stands for the account, so every character of the account...
- `IsNone { get; } -> bool` — True for `CharacterKey.None`: no account and no character id.
- `static None { get; } -> CharacterKey` — The key of no character (the default value).
- `Text { get; } -> string` — The text used in storage scopes: "\<account hex>.\<id>".
- `static TryParse(string? text, out CharacterKey key) -> bool` — Reads `CharacterKey.Text` back.

## CharacterPart `0.2.57` — One independently configurable part of a server character.
enum: Quests, Knowledge, Level, Skills, Inventory, Equipment, Buffs, Appearance, Spawn, ModData

## CharacterPartResult `0.2.57` — The outcome of applying one rule.
- `CharacterPartResult(CharacterPart Part, CharacterPartStatus Status, string? Reason = null)`
- `Part { get; init; } -> CharacterPart` — Which rule was evaluated.
- `Reason { get; init; } -> string?` — The reason for failure or lack of support.
- `Status { get; init; } -> CharacterPartStatus` — Whether this rule was applied.

## CharacterPartStatus `0.2.57` — How the server handled one requested part.
enum: Applied, Unsupported, Failed

## CharacterProfile `0.2.57` — Starting rules applied when a server character is created.
- `CharacterProfile(string Name, string DisplayName, int Revision, IReadOnlyDictionary<CharacterPart, PartRule> Parts)`
- `DisplayName { get; init; } -> string` — Label for administrators.
- `Name { get; init; } -> string` — Stable file name without the extension.
- `Parts { get; init; } -> IReadOnlyDictionary<CharacterPart, PartRule>` — Starting rules.
- `Revision { get; init; } -> int` — Positive revision recorded on creation.

## CharacterProfiles `0.2.57` — Named starting states in `kiln/config/character-profiles`.
- `static Capture(Player player, string name) -> Task<CharacterProfile>` — Captures all parts of the latest server save as set rules.
- `static List() -> IReadOnlyList<string>` — Lists profile names, including the built-in fresh profile.
- `static Load(string name) -> CharacterProfile?` — Loads and validates a profile by name, or returns null if it does not exist.
- `static Save(CharacterProfile profile) -> void` — Checks and atomically saves a profile.

## CharacterSettings — `kiln/config/characters.json` (server): what a server takes from clients.
- `ImportProgress { get; init; } -> bool` — Take carried progress from clients, and send it back.
- `MaxCharactersPerAccount { get; init; } -> int` — Characters one account may bring to this world.
- `MaxImportBytes { get; init; } -> int` — The largest offer, in bytes of JSON values.
- `MaxKeys { get; init; } -> int` — Most keys in an offer.
- `MaxValueBytes { get; init; } -> int` — The largest single value.
- `Storage { get; init; } -> PlayerStorageSettings` `0.2.16` — Player storage trust, independent of imported progress.

## CharacterSyncStatus — The transport's counters.
- `CharacterSyncStatus(bool Started, bool ChannelOpen, bool ImportsAllowed, int Sessions, long Imports, long Refused, long Kept, long Dropped, long Updates, long UpdateBytes, long SidecarWrites)`
- `ChannelOpen { get; init; } -> bool` — The `kiln:character` channel is open (Kiln.Network is available).
- `Dropped { get; init; } -> long` — Offered values left out because they were broken or over a limit.
- `Imports { get; init; } -> long` — Offers the server took.
- `ImportsAllowed { get; init; } -> bool` — This server takes carried data from clients (`importProgress` in `characters.json`).
- `Kept { get; init; } -> long` — Mods whose offered data was stored unread because the mod is not loaded here.
- `Refused { get; init; } -> long` — Offers the server refused: the setting is off, a cap was passed, or a handler canceled the import.
- `Sessions { get; init; } -> int` — Characters in game that the transport tracks now.
- `SidecarWrites { get; init; } -> long` — Times a client-side sidecar file was written (a hosted game's own player, or an update received).
- `Started { get; init; } -> bool` — The transport started (`CharacterData.EnsureStarted` ran).
- `UpdateBytes { get; init; } -> long` — Bytes of JSON values in those updates.
- `Updates { get; init; } -> long` — Updates made to send a character's changes back to its client.

## CharHello — Server to client, sent when the player is in game: which character this is and whether the server takes carried data.
- `CharHello(Guid Character, string? World, bool Imports, int MaxBytes, long Revision)`
- `Character { get; init; } -> Guid` — The game's character id.
- `Imports { get; init; } -> bool` — The server takes carried data from clients (`importProgress` in `characters.json`).
- `MaxBytes { get; init; } -> int` — The largest offer the server takes, in bytes of JSON values.
- `Revision { get; init; } -> long` — The server's revision of this character's carried data.
- `World { get; init; } -> string?` — The world's id, or null when it is not known.

## CharLabJoin — Lab peers (tools/nettest) have no player: they say which character they pretend to be.
- `CharLabJoin(Guid Character, ulong Account, bool Local = false)`
- `Account { get; init; } -> ulong` — The account key it pretends to play under.
- `Character { get; init; } -> Guid` — The character the lab peer pretends to be.
- `Local { get; init; } -> bool` — True to act as the local player of a hosted game, whose sidecar is read and written directly.

## CharLabLeave — A lab peer (tools/nettest) leaves: its character is no longer in game.
- `CharLabLeave(Guid Character)`
- `Character { get; init; } -> Guid` — The character that left.

## CharOffer — Client to server: the character's carried data as the client's sidecar holds it.
- `CharOffer(Guid Character, long Revision, Dictionary<string, Dictionary<string, Json.JsonElement>> Mods)`
- `Character { get; init; } -> Guid` — The game's character id.
- `Mods { get; init; } -> Dictionary<string, Dictionary<string, Json.JsonElement>>` — The data, by mod id and then key, as JSON values.
- `Revision { get; init; } -> long` — The client's revision of the carried data.

## CharResult — Server to client: what happened to an offer.
- `CharResult(Guid Character, bool Accepted, string Reason, long Revision, List<string> Applied, List<string> Kept, List<string> Dropped)`
- `Accepted { get; init; } -> bool` — The server took the offer.
- `Applied { get; init; } -> List<string>` — Mod ids loaded on the server whose data came in.
- `Character { get; init; } -> Guid` — The game's character id.
- `Dropped { get; init; } -> List<string>` — Entries left out of the offer: a mod id that is not valid, or `mod/key` of a value that was broken or too big.
- `Kept { get; init; } -> List<string>` — Mod ids not loaded on the server: their data is stored and passed on, nothing reads it.
- `Reason { get; init; } -> string` — Why: `taken`, or the reason the offer was not taken.
- `Revision { get; init; } -> long` — The server's revision of the carried data after the answer.

## CharUpdate — A null value removes the key.
- `CharUpdate(Guid Character, long Revision, Dictionary<string, Dictionary<string, Json.JsonElement?>> Changes, bool Final)`
- `Changes { get; init; } -> Dictionary<string, Dictionary<string, Json.JsonElement?>>` — The changed values by mod id and then key, as JSON; null removes the key.
- `Character { get; init; } -> Guid` — The game's character id.
- `Final { get; init; } -> bool` — True for the last update of a session: the character left, or the server is shutting down.
- `Revision { get; init; } -> long` — The revision the client has after applying the changes.

## DataMatch — Which sidecar generation `WorldData` loaded for the world file on disk.
enum: None, Exact, Staged, Older

## EntityData — Data the calling mod attaches to an entity (Forge's capabilities / data attachments).
- `static Available { get; } -> bool` — True when kiln.saves and kiln.spawn are both available: every entity's data works.
- `static Clear(EntityId entity) -> bool` — Removes everything the calling mod attached to the entity.
- `static Entities { get; } -> IReadOnlyList<EntityId>` — Live entities the calling mod has attachments on.
- `static Get<T>(EntityId entity, string key) -> T` — The object the calling mod attached to the entity under `key`, created with `new T()` if there is none.
- `static Has(EntityId entity, string key) -> bool` — Whether the calling mod has a value attached to the entity under `key`.
- `static IsPersistent(EntityId entity) -> bool` — Whether the entity has a known, saved world template with a position for matching after a restart.
- `static Matched { get; } -> int` `0.2.7` — Saved attachments of the calling mod matched to a loaded entity since the world's data was loaded: with...
- `static Remove(EntityId entity, string key) -> bool` — Removes the calling mod's key from the entity.
- `static Set<T>(EntityId entity, string key, T value) -> void` — Attaches `value` to the entity under `key` (replacing what was there).
- `static TryGet<T>(EntityId entity, string key, out T? value) -> bool` — Reads the object the calling mod attached to the entity under `key` without creating one.
- `static Waiting { get; } -> int` — Loaded attachments of the calling mod still waiting for their entity: saved with the world, not matched to a loaded...

## InstanceChanges `0.2.54` — The instance data changes of one paid change: keys of one item set to values or removed, all applied in the same tick once the cost is committed, or none.
- `Count { get; } -> int` — The changes so far.
- `const MaxChanges = 16 -> int` — The most changes one paid change makes.
- `Remove<T>(InstanceKey<T> key) -> InstanceChanges` — Removes the item's value of `key` (nothing happens for that key when it has none).
- `Set<T>(InstanceKey<T> key, T value) -> InstanceChanges` — Sets `key` to `value` (replacing what the item has).

## InstanceClaimResult `0.2.2` — The answer to `InstanceData.Claim`: whether the mod's values of a parked record are on the item now.
- `Item { get; } -> ItemInstanceRef` — The item the values were to go on.
- `Keys { get; } -> IReadOnlyList<string>` — The keys that moved (or, when not `InstanceClaimResult.Ok`, the keys the item already has).
- `Mod { get; } -> string` — The mod whose values moved ("" for every mod: `/instances claim`).
- `Ok { get; } -> bool` — True when the values are on the item and the record no longer holds them.
- `Reason { get; } -> string?` — Why not; null when `InstanceClaimResult.Ok`.
- `RecordId { get; } -> string` — The record's id.

## InstanceData — Values that stay with one item: `sword.Get(Kills).Count++`, and the count follows that sword through moves between chests and players, saves, restarts, `kill -9` and...
- `static All<T>(InstanceKey<T> key) -> IReadOnlyList<(ItemInstanceRef Item, T Value)>` — Every item in this session that carries a value of `key`, with the value (the live object).
- `static CarriedStatus(EntityId player) -> CarriedItemStatus` `1.0.0` — Whether `player`'s carried values (`Persist.Carried`) can travel with their character now, and if not, why.
- `static Claim<T>(ParkedInstance<T> parked, ItemInstanceRef item) -> InstanceClaimResult` `0.2.2` — Puts a parked record of the key's mod on `item`: every value the mod has in that record (all its keys, not only this...
- `static ClaimUid(ParkedItemUid parked, ItemInstanceRef item) -> ItemUidClaimResult` `0.2.54` — Puts a parked item id (`InstanceData.ParkedUids`) on `item`, as if its record had been matched to it: the item...
- `static Discard<T>(ParkedInstance<T> parked) -> bool` `0.2.2` — Drops a parked record of the key's mod: every value the mod has in that record goes (other mods' values stay parked).
- `static DiscardUid(ParkedItemUid parked) -> bool` `0.2.54` — Drops a parked item id (`InstanceData.ParkedUids`) for good: it never goes on an item.
- `static FindUid(ItemUid uid) -> ItemInstanceRef?` `0.2.54` — The item that carries `uid` now, in this session; null when no item does: its item was destroyed, waits for its...
- `static Key<T>(string name, InstanceKeyOptions? options = null) -> InstanceKey<T>` — Declares a key of the calling mod.
- `static Parked<T>(InstanceKey<T> key) -> IReadOnlyList<ParkedInstance<T>>` — The saved values of `key` that are not on an item now: records waiting for their holder or their item...
- `static ParkedUids() -> IReadOnlyList<ParkedItemUid>` `0.2.54` — The item ids that are on no item now: records that wait for their holder or their item (`ParkedState.Waiting`) and...
- `static Synced() -> IReadOnlyList<SyncedItem>` `0.2.2` — Client: every item this game has copies for, as the server sent them: the items of this player's own inventory that...
- `static Synced(EntityId item) -> SyncedItem?` `0.2.2` — Client: the item with the server's entity id `item` as this game knows it; null when the server sent nothing for it.
- `static Synced<T>(EntityId item, InstanceKey<T> key) -> T?` `0.2.2` — Client: the server's value of `key` on the item with the server's entity id `item`, as a copy; null when the server...

## InstanceDataChangedEvent — A value was set or removed through the instance-data API.
- `Item { get; } -> ItemInstanceRef` — The item whose value changed.
- `Key { get; } -> string` — The key's name.
- `Mod { get; } -> string` — The mod id the value belongs to.
- `Removed { get; } -> bool` — True for Remove; false for Set.

## InstanceDataLostEvent — A record no longer goes with an item: the item was destroyed, the holder was over the cap, a mod or an admin discarded it, or it was set aside because it was not...
- `Detail { get; } -> string` — What happened, in words.
- `Item { get; } -> ItemId` — The item type.
- `Keys { get; } -> IReadOnlyList<string>` — The names of the mod's keys that were lost or set aside.
- `LastRef { get; } -> ItemInstanceRef` — The item as it was in this session (a destroyed item), `ItemInstanceRef.None` for a saved record.
- `Mod { get; } -> string` — The mod id the values belonged to.
- `Reason { get; } -> InstanceLossReason` — Why they no longer go with an item.

## InstanceDataParkedEvent — A record waits for its item: its holder was not found, the player left with it, or no item of its holder fits it.
- `Character { get; } -> CharacterKey` — The character for a player's record; `CharacterKey.None` otherwise.
- `Detail { get; } -> string` — Why, in words.
- `FlatSlot { get; } -> int` — The flat slot it was saved at (link x 8 + index).
- `Holder { get; } -> string` — The holder, in words (a template and position, or a character).
- `Item { get; } -> ItemId` — The item type.
- `Keys { get; } -> IReadOnlyList<string>` — The names of the mod's keys that wait.
- `Mod { get; } -> string` — The mod id the values belong to.
- `Reason { get; } -> InstanceParkReason` — Why they wait.

## InstanceDataRestoredEvent — A saved record found its item again after a load or a join: the value is on the item now.
- `Detail { get; } -> string` — Why this item, in words.
- `Item { get; } -> ItemInstanceRef` — The item the value is on now.
- `Key { get; } -> string` — The key's name.
- `Match { get; } -> InstanceMatch` — How the record was matched to this item.
- `Mod { get; } -> string` — The mod id the value belongs to.

## InstanceDataSyncedEvent `0.2.2` — Client: a copy this game holds of an item's value changed.
- `Change { get; } -> InstanceSyncChange` — What happened.
- `Item { get; } -> SyncedItem` — The item with its copies as they are after the change (for `InstanceSyncChange.Gone`: as they were last).
- `Key { get; } -> string` — The key's name.
- `Mod { get; } -> string` — The mod id the value belongs to.

## `InstanceKey<T>` — A typed key of instance data: one kind of value a mod keeps on single items (this sword's kill count, this ring's rolled bonus).
- `Mod { get; } -> string` — The id of the mod that declared it (its `kiln.mod.json` id).
- `Name { get; } -> string` — The key's name, unique within its mod.
- `Persist { get; } -> Persist` — Where its values are kept.
- `Sync { get; } -> InstanceSync` `0.2.2` — Which players get its values on their own game.

## InstanceKeyOptions — Options of an `InstanceKey`.
- `Items { get; init; } -> IReadOnlyList<ItemId>?` — The item types that may carry this key; null: any item with an item entity (gear, tools, cans).
- `NearbyRadius { get; init; } -> double` `0.2.2` — For `InstanceSync.Nearby`: how far from the item's holder a player still gets the values, in metres (1 to 256...
- `Persist { get; init; } -> Persist` — Where the values are kept (default `Persist.World`).
- `Sync { get; init; } -> InstanceSync` `0.2.2` — Which players get the values on their own game (default `InstanceSync.None`: nobody).

## InstanceLossReason — Why a record no longer goes with any item.
enum: Destroyed, Unmatched, Ambiguous, Capped, Discarded `0.2.2`

## InstanceMatch — How a saved record found its item again.
enum: Exact, Moved, Claimed `0.2.2`

## InstanceParkReason — Why a record waits.
enum: HolderAway, PlayerLeft, NoCandidate

## InstanceSync `0.2.2` — Which players get the values of an `InstanceKey` on their own game, where a mod's client side reads them (`InstanceData.Synced`).
enum: None, Holder, Nearby

## InstanceSyncChange `0.2.2` — What happened to a value this game holds a copy of (`InstanceDataSyncedEvent`).
enum: Set, Removed, Moved, Gone

## ItemInstanceDataExtensions — The calls on one item (`InstanceData`).
- `static Get<T>(this ItemInstanceRef item, InstanceKey<T> key) -> T` — The item's value of `key`, created with `new T()` if it has none: a live object, change it in place and Kiln saves...
- `static GetUid(this ItemInstanceRef item) -> ItemUid` `0.2.54` — The item's own id (`ItemUid`), drawn by Kiln now when it has none: a random one, never another item's, never made...
- `static Has<T>(this ItemInstanceRef item, InstanceKey<T> key) -> bool` — Whether the item has a value of `key`.
- `static Remove<T>(this ItemInstanceRef item, InstanceKey<T> key) -> bool` — Removes the item's value of `key` (from the next save on).
- `static Set<T>(this ItemInstanceRef item, InstanceKey<T> key, T value) -> void` — Gives the item `value` for `key` (replacing what it had).
- `static TryGet<T>(this ItemInstanceRef item, InstanceKey<T> key, out T? value) -> bool` — The item's value of `key` if it has one.
- `static TryGetUid(this ItemInstanceRef item, out ItemUid uid) -> bool` `0.2.54` — The item's own id when it has one; nothing is drawn.

## ItemUid `0.2.54` — Kiln's id of one particular item: a random 128-bit value (a version 4 `Guid`) Kiln draws on the server the first time a mod asks for the item's id...
- `ItemUid()`
- `ItemUid(Guid Value)`
- `IsNone { get; } -> bool` — True for `ItemUid.None`.
- `static None { get; } -> ItemUid` — No id (the default value).
- `static TryParse(string? text, out ItemUid uid) -> bool` — Reads `ItemUid.ToString` back: a GUID in any of the forms `Guid.TryParse` reads (`ItemUid.None` for `"none"` or the...
- `Value { get; init; } -> Guid` — The id; `Guid.Empty` is `ItemUid.None`.

## ItemUidClaimResult `0.2.54` — The answer to `InstanceData.ClaimUid`: whether the item id is on the item now.
- `Item { get; } -> ItemInstanceRef` — The item the id was to go on.
- `Ok { get; } -> bool` — True when the id is on the item and the record no longer holds it.
- `Reason { get; } -> string?` — Why not; null when `ItemUidClaimResult.Ok`.
- `RecordId { get; } -> string` — The record's id.
- `Uid { get; } -> ItemUid` — The id that was to go on the item.

## ItemUidLostEvent `0.2.54` — An item id no longer goes with an item: the item was destroyed (`InstanceLossReason.Destroyed`), its record could not wait for its item...
- `Detail { get; } -> string` — What happened, in words.
- `Item { get; } -> ItemId` — The item type.
- `LastRef { get; } -> ItemInstanceRef` — The item as it was in this session (a destroyed item), `ItemInstanceRef.None` for a saved record.
- `Reason { get; } -> InstanceLossReason` — Why it no longer goes with an item.
- `Uid { get; } -> ItemUid` — The id.

## ItemUidParkedEvent `0.2.54` — An item id waits for its item, not on any item now: its holder was not found or left the game with it, its player left with it, or no item of its holder fits its record.
- `Character { get; } -> CharacterKey` — The character for a player's record; `CharacterKey.None` otherwise.
- `Detail { get; } -> string` — Why, in words.
- `FlatSlot { get; } -> int` — The flat slot it was saved at (link x 8 + index).
- `Holder { get; } -> string` — The holder, in words (a template and position, or a character).
- `Item { get; } -> ItemId` — The item type.
- `Reason { get; } -> InstanceParkReason` — Why it waits.
- `Uid { get; } -> ItemUid` — The id.

## ItemUidRestoredEvent `0.2.54` — An item id is on an item again: its record found its item after a load or a player's join (`InstanceMatch.Exact`, `InstanceMatch.Moved`), or a claim or Build's undo...
- `Detail { get; } -> string` — Why this item, in words.
- `Item { get; } -> ItemInstanceRef` — The item that carries it now.
- `Match { get; } -> InstanceMatch` — How its record found this item.
- `Uid { get; } -> ItemUid` — The id.

## OwnedEntityBodyDefinition `0.2.58` — Declares the world body of an owned definition and the upright bounds it occupies at yaw zero.
- `OwnedEntityBodyDefinition(string Id, TemplateInfo Template, uint PayloadVersion, double HalfWidth, double HalfDepth, double Height)`
- `DisplayName { get; } -> string` — The template's name for players.
- `HalfDepth { get; init; } -> double` — The body's Z half extent in metres.
- `HalfWidth { get; init; } -> double` — The body's X half extent in metres.
- `Height { get; init; } -> double` — The body's height above the feet in metres.
- `Id { get; init; } -> string` — This mod's namespaced definition ID.
- `PayloadVersion { get; init; } -> uint` — The owned payload version this definition supports.
- `Template { get; init; } -> TemplateInfo` — The body's Kiln spawn template.

## OwnedEntityChange `0.2.58` — A change in the live record service, with separate confirmation of the world's save.
- `OwnedEntityChange(OwnedEntityRecord Record, Task<OwnedEntityReceipt?> Receipt)`
- `Receipt { get; init; } -> Task<OwnedEntityReceipt?>` — Completes when the exact revision is saved, or with null if superseded without confirmation or the world closes.
- `Record { get; init; } -> OwnedEntityRecord` — The revision produced by the change.

## OwnedEntityReceipt `0.2.58` — Confirmation that the game wrote a world file and Kiln confirmed the sidecar containing this record revision.
- `OwnedEntityReceipt(string WorldId, CharacterKey Owner, Guid Id, ulong RecordRevision, uint WorldRevision, uint WorldUnix, bool Deleted)`
- `Deleted { get; init; } -> bool` — Whether this revision is a deletion.
- `Id { get; init; } -> Guid` — The stable record ID.
- `Owner { get; init; } -> CharacterKey` — The owning character.
- `RecordRevision { get; init; } -> ulong` — The exact revision serialized with this save.
- `WorldId { get; init; } -> string` — The persistent world ID.
- `WorldRevision { get; init; } -> uint` — The revision of the written world file.
- `WorldUnix { get; init; } -> uint` — The UTC Unix seconds from the world file header.

## OwnedEntityRecord `0.2.58` — A character's saved entity record in the open world.
- `OwnedEntityRecord(Guid Id, CharacterKey Owner, string Definition, string DisplayName, uint PayloadVersion, string PayloadJson, bool DesiredPresence, ulong Revision)`
- `Definition { get; init; } -> string` — The namespaced definition ID.
- `DesiredPresence { get; init; } -> bool` — Whether the record requests a body when the owner is present.
- `DisplayName { get; init; } -> string` — The saved, nonempty name for this record.
- `Id { get; init; } -> Guid` — The stable record ID.
- `Owner { get; init; } -> CharacterKey` — The owning character, including its account ID.
- `PayloadJson { get; init; } -> string` — The mod's saved JSON.
- `PayloadVersion { get; init; } -> uint` — The mod's version for the saved payload.
- `Revision { get; init; } -> ulong` — The record's revision within this world, starting at 1.

## OwnedEntityRecords `0.2.58` — Character-owned entity records stored with this server world's saves.
- `static Bodies { get; } -> IReadOnlyList<OwnedEntityBodyDefinition>` `1.0.0` — Every body `OwnedEntityRecords.DefineBody` registered for the calling mod in this mod load, as given, by ID (ordinal).
- `static Body(string id) -> OwnedEntityBodyDefinition?` `1.0.0` — The body `OwnedEntityRecords.DefineBody` registered under `id` in this mod load, as it was given; null when the...
- `static Create(CharacterKey owner, string definition, string displayName, uint payloadVersion, string payloadJson, bool desiredPresence) -> OwnedEntityChange` — Creates an independent record for a definition in the calling mod's namespace.
- `static DefineBody(OwnedEntityBodyDefinition definition) -> void` — Registers a body's template and bounds for this mod load.
- `static Delete(OwnedEntityRecord expected) -> OwnedEntityChange?` — Deletes the current revision in this world session.
- `static Find(CharacterKey owner, Guid id) -> OwnedEntityRecord?` — Finds one of this mod's active records for the character by its stable ID.
- `static For(CharacterKey owner) -> IReadOnlyList<OwnedEntityRecord>` — Lists this mod's active records for the character.
- `static Restore(OwnedEntityRecord expected, WorldPosition feet) -> OwnedEntityRestoreResult` — Restores the current record at the supplied feet position in the overworld, or returns its existing qualified body.
- `static Update(OwnedEntityRecord expected, string displayName, uint payloadVersion, string payloadJson, bool desiredPresence) -> OwnedEntityChange?` — Updates the record if the supplied snapshot is current in this world session and the payload version stays the same...

## OwnedEntityRestoreResult `0.2.58` — The current result of an owned-body restore request.
- `OwnedEntityRestoreResult()`
- `OwnedEntityRestoreResult(EntityRef Body, string? Reason)`
- `Body { get; init; } -> EntityRef` — The live generation of this record, or `EntityRef.None` when no body was published.
- `Ok { get; } -> bool` — True when the record has a live binding now.
- `Reason { get; init; } -> string?` — The reason a body could not be published.

## PaidChangeRecoveredEvent `0.2.54` — A paid change that was running when the world was saved was decided after a load (Recovered, Uncertain or Refused), or a recovered one's item data was lost before it...
- `Result { get; } -> PaidChangeResult` — What became of it.

## PaidChangeRefusal `0.2.54` — Why a paid change was refused.
enum: None, Cost, RequestConflict, NotKept, ModUnloaded `1.0.0`

## PaidChangeResult `0.2.54` — A paid change's outcome.
- `Cost { get; } -> CostReceipt?` — The cost's receipt (null while `PaidChangeState.Pending`, or when no receipt is known).
- `DisplayName { get; } -> string` — The name players see for `PaidChangeResult.Item`, as `ItemInfo.DisplayName` gives it; "Nothing" for no item.
- `DisplayNameSource { get; } -> DisplayNameSource` — Which source answered `PaidChangeResult.DisplayName`.
- `Item { get; } -> ItemId` — The item type of `PaidChangeResult.Target`.
- `Keys { get; } -> IReadOnlyList<string>` — The keys it changes, as `"mod:name"`.
- `Mod { get; } -> string` — The id of the mod that asked for it.
- `Ok { get; } -> bool` — True when the cost was taken and the changes are made (`PaidChangeState.Applied` or `PaidChangeState.Recovered`).
- `Reason { get; } -> string?` — Why not `PaidChangeResult.Ok`; null when `PaidChangeResult.Ok`.
- `Refusal { get; } -> PaidChangeRefusal` — Why it was refused (`PaidChangeRefusal.None` when not refused).
- `RequestId { get; } -> Guid` — The request id the change was made under.
- `State { get; } -> PaidChangeState` — Where it is.
- `Target { get; } -> ItemInstanceRef` — The item the changes are for, as of this session; `ItemInstanceRef.None` for a change of before a restart whose item...

## PaidChanges `0.2.54` — One exact cost and instance data changes on one item, as one operation (kiln#248).
- `static Apply(ItemSelection cost, int amount, Guid requestId, ItemInstanceRef target, InstanceChanges changes, bool allowBreak = false) -> Task<PaidChangeResult>` — Pays `amount` of `cost` and, once the cost is committed, makes `changes` on `target` in the same tick.
- `static Find(Guid requestId) -> PaidChangeResult?` — What became of the paid change made under `requestId` (this world, this process or a save that came back); null when...
- `static Recovered() -> IReadOnlyList<PaidChangeResult>` — The paid changes the last load of the world decided (each also raised `PaidChangeRecoveredEvent`), as they are now.

## PaidChangeState `0.2.54` — Where a paid change is.
enum: Pending, Applied, Refused, Uncertain, Recovered, PaidNotApplied

## `ParkedInstance<T>` — A saved value that is not on an item now (`InstanceData.Parked`).
- `Character { get; } -> CharacterKey` — The character, for a record of a player's inventory; `CharacterKey.None` otherwise.
- `FlatSlot { get; } -> int` — The flat slot it was saved at (link x 8 + index).
- `Holder { get; } -> string` — The holder it was saved in, in words (a template and position, or a character).
- `Item { get; } -> ItemId` — The item type it was saved on.
- `Reason { get; } -> string` — Why it is not on an item, in words.
- `RecordId { get; } -> string` `0.2.2` — The saved record's id (what `/instances` lists and `/instances claim` takes).
- `SessionsMissed { get; } -> int` — Sessions that left it waiting: its holder or its item was not found, or the holder's items could not be read.
- `State { get; } -> ParkedState` — Whether it waits for its item or was set aside (`ParkedState`).
- `Value { get; } -> T?` — A copy of the value; null when it does not read as `T`.

## ParkedItemUid `0.2.54` — An item id that is on no item now (`InstanceData.ParkedUids`): its record waits for its holder or its item, or was set aside (after a damaged save, maybe a copy of an...
- `Character { get; } -> CharacterKey` — The character, for a record of a player's inventory; `CharacterKey.None` otherwise.
- `FlatSlot { get; } -> int` — The flat slot it was saved at (link x 8 + index).
- `Holder { get; } -> string` — The holder it was saved in, in words (a template and position, or a character).
- `Item { get; } -> ItemId` — The item type it was saved on.
- `Reason { get; } -> string` — Why it is not on an item, in words.
- `RecordId { get; } -> string` — The saved record's id (what `/instances` lists and `/instances claim` takes).
- `SessionsMissed { get; } -> int` — Sessions that left it waiting: its holder or its item was not found, or the holder's items could not be read.
- `State { get; } -> ParkedState` — Whether it waits for its item or was set aside (`ParkedState`).
- `Uid { get; } -> ItemUid` — The id.

## ParkedState — Whether a `ParkedInstance` still waits for its item or is set aside.
enum: Waiting, SetAside

## PartMode `0.2.57` — Where a starting value comes from.
enum: Keep, Reset, Set

## PartRule `0.2.57` — A starting rule.
- `PartRule(PartMode Mode, Json.JsonElement? Value = null)`
- `Mode { get; init; } -> PartMode` — Choose which value to use.
- `Value { get; init; } -> Json.JsonElement?` — The payload of a set rule, otherwise null.

## Persist — Where the values of an `InstanceKey` are kept.
enum: World, Carried, Session

## PlayerData — Persistent per-player data of the calling mod, keyed by the player's SteamID64 (Forge's player persistent data / player attachments).
- `static Contains(ulong steamId, string key) -> bool` — Whether the player has a value under `key`.
- `static Get<T>(ulong steamId, string key) -> T` — The object stored under `key` for the player, created with `new T()` if there is none.
- `static Keys(ulong steamId) -> IReadOnlyList<string>` — The calling mod's keys for the player, a snapshot.
- `static Players { get; } -> IReadOnlyList<ulong>` — Steam ids the calling mod has data for in this world.
- `static Remove(ulong steamId, string key) -> bool` — Removes the player's key (from the next save on).
- `static Set<T>(ulong steamId, string key, T value) -> void` — Stores `value` for the player under `key` (replacing what was there).
- `static TryGet<T>(ulong steamId, string key, out T? value) -> bool` — Reads the object stored under `key` for the player without creating one.

## PlayerStorageSettings `0.2.16` — Per-server player storage settings in `characters.json`.
- `PlayerStorageSettings()` — Creates the default settings: storage travels with the character.
- `TrustClient { get; init; } -> bool` — Accept the character's carried storage copy and send committed storage back.

## SaveReason — Why the game saved the world.
enum: Unknown, Autosave, Shutdown, PlayerLeft, Request, Backup

## SaveResult — The outcome of `Saves.Request`.
- `SaveResult(bool Success, SaveReason Reason, uint Revision, TimeSpan Duration, string? Error)`
- `Duration { get; init; } -> TimeSpan` — From the game accepting the request to the file being complete.
- `Error { get; init; } -> string?` — Why nothing was written; null on success.
- `Ok { get; } -> bool` `0.2.2` — The save was written: `SaveResult.Success` (the contract's name for it).
- `Reason { get; init; } -> SaveReason` — The reason of the save.
- `Revision { get; init; } -> uint` — The world file's revision after the write (0 when nothing was written).
- `Success { get; init; } -> bool` — The world file was written.

## Saves — The world save: events (`WorldSavingEvent`, `WorldSavedEvent`, `WorldLoadedEvent` on the event bus), "save now", the world's identity and paths, and consistent backups.
- `static Available { get; } -> bool` — True when the native service is loaded on this build.
- `static Backup(string name) -> Task<BackupInfo>` — Saves the world now and then copies the world file and the matching Kiln sidecar generation to...
- `static BackupDirectory { get; } -> string?` — Where `Saves.Backup` writes: `kiln/backups`.
- `static Backups { get; } -> IReadOnlyList<BackupInfo>` — Backups in `kiln/backups`, oldest first.
- `static CancelRestore() -> bool` — Cancels a staged restore; false if none was staged.
- `static DataDirectory { get; } -> string?` — Kiln's sidecar folder of this world: `kiln/data/worlds/<world id>`.
- `static PendingRestore { get; } -> string?` — The staged restore, or null.
- `static PlayerStoragePersistenceFailure { get; } -> string?` `0.2.16` — The player-storage persistence degradation reason, or null.
- `static Request() -> Task<SaveResult>` — Asks the game to save the world now (its own save, the one the 30 s timer makes).
- `static RestoreOnNextStart(string name) -> BackupInfo` — Stages a restore of backup `name` (its folder name or its given name, newest match) for the next server start...
- `static SaveDirectory { get; } -> string?` — The server's save directory (enshrouded_server.json `saveDirectory`).
- `static SavingStopped { get; } -> WorldSavingStoppedEvent?` `1.0.0` — The first permanent stop of world saving in this session, or null while no stop is known.
- `static SnapshotStagingAvailable { get; } -> bool` — The runtime restages WorldData after the request's final simulation and before the game's pending snapshot.
- `static Status { get; } -> SaveStatus?` — Last save, interval, counters; null when unavailable.
- `static WorldDataReady { get; } -> bool` — True when `WorldData`, `PlayerData`, `CharacterData` and `EntityData` read this world's data.
- `static WorldFile { get; } -> string?` — The running world's file (`<save dir>/world0.ksd` on a dedicated server).
- `static WorldId { get; } -> string?` — The world's GUID (from the world file header, or the game's memory once it saved), as text like...

## SaveStatus — What `Saves.Status` reports.
- `SaveStatus(string State, string? WorldId, DateTimeOffset? LastSaved, uint Revision, TimeSpan? AutosaveInterval, SaveReason LastReason, TimeSpan LastDuration, long Accepted, long Written, long Failed, long Refused, bool RequestPending, int Slot, uint DataGeneration, DataMatch DataMatch, bool CanRequest, bool CanObserveWrites)`
- `Accepted { get; init; } -> long` — Saves the game accepted this session.
- `AutosaveInterval { get; init; } -> TimeSpan?` — The game's autosave interval (30 s on this build; null if unknown).
- `CanObserveWrites { get; init; } -> bool` — World writes are observed (WorldSavedEvent).
- `CanRequest { get; init; } -> bool` — The game's save request was found (Request and Backup work).
- `DataGeneration { get; init; } -> uint` — The sidecar generation Kiln last loaded or wrote (= a world revision).
- `DataMatch { get; init; } -> DataMatch` — How the loaded sidecar matched the world file.
- `Failed { get; init; } -> long` — Failed writes and timed-out requests.
- `LastDuration { get; init; } -> TimeSpan` — Accepted request to finished file, newest save.
- `LastReason { get; init; } -> SaveReason` — Reason of the newest accepted save.
- `LastSaved { get; init; } -> DateTimeOffset?` — When the newest world write of this session finished (null: none yet).
- `Refused { get; init; } -> long` — Requests the game refused (a save was running, or the world was not running).
- `RequestPending { get; init; } -> bool` — A Kiln request waits for the next step.
- `Revision { get; init; } -> uint` — The world file's newest written (or loaded) revision.
- `Slot { get; init; } -> int` — The game's world slot id (low byte = index + 1, high byte = storage).
- `State { get; init; } -> string` — "none", "loading", "running" or "saving".
- `WorldId { get; init; } -> string?` — The world's GUID text (null before a new world's first save).
- `Written { get; init; } -> long` — Successful world writes this session.

## ServerCharacter `0.2.57` — The server's saved character for a connected player.
- `ServerCharacter(Player Player, ServerCharacterInfo Info)`
- `DisplayName { get; } -> string` — Player label for an admin display.
- `Info { get; init; } -> ServerCharacterInfo` — Saved information.
- `Player { get; init; } -> Player` — This connection.

## ServerCharacterCreatedEvent `0.2.57` — A profile has been applied and the new server character was stored.
- `Info { get; } -> ServerCharacterInfo` — The new record.
- `Parts { get; } -> IReadOnlyList<CharacterPartResult>` — The rules that were applied.

## ServerCharacterCreatingEvent `0.2.57` — Choose a profile or change its rules during login.
- `Key { get; } -> CharacterKey` — Identity supplied by the dedicated server.
- `Name { get; } -> string` — The player's login name.
- `Player { get; } -> Player?` — The joining connection if already in the roster.
- `Profile { get; set; } -> CharacterProfile` — The proposed profile.

## ServerCharacterInfo `0.2.57` — A server character's most recent durable save.
- `ServerCharacterInfo(CharacterKey Key, string Name, string Profile, int Revision, DateTimeOffset Created, DateTimeOffset LastSaved, long PlaySeconds, int? Level, bool Pending)`
- `Created { get; init; } -> DateTimeOffset` — Creation time in UTC.
- `DisplayName { get; } -> string` — Player label, falling back to the character key.
- `Key { get; init; } -> CharacterKey` — Account and character that last played this save.
- `LastSaved { get; init; } -> DateTimeOffset` — Last successful server save in UTC.
- `Level { get; init; } -> int?` — Level when known.
- `Name { get; init; } -> string` — Player name from login.
- `Pending { get; init; } -> bool` — A reset or recreation is scheduled for next join.
- `PlaySeconds { get; init; } -> long` — Whole seconds played here.
- `Profile { get; init; } -> string` — Profile used at creation.
- `Revision { get; init; } -> int` — Revision used at creation.

## ServerCharacterResult `0.2.57` — An immediate result or durable request for the next join.
- `ServerCharacterResult(bool Ok, bool Pending, IReadOnlyList<CharacterPartResult> Parts, string? Reason = null)`
- `Ok { get; init; } -> bool` — The change succeeded or was scheduled successfully.
- `Parts { get; init; } -> IReadOnlyList<CharacterPartResult>` — Results of rules evaluated now.
- `Pending { get; init; } -> bool` — True until the next join can build a new character before the game reads it.
- `Reason { get; init; } -> string?` — Why the request failed.

## ServerCharacters `0.2.57` — Dedicated-server characters.
- `static Delete(CharacterKey key) -> bool` — Delete an offline server character and its rolling copies.
- `static Enabled { get; } -> bool` — True when this dedicated server has enabled all required hooks.
- `static Get(Player player) -> ServerCharacter?` — The connected player's server character, or null if there is no saved record for this session.
- `static List() -> IReadOnlyList<ServerCharacterInfo>` — Lists saved characters on this world for the configured key type.
- `static Recreate(Player player, CharacterProfile profile) -> Task<ServerCharacterResult>` — Schedule a complete rebuild from a specific profile on the next join.
- `static Reset(Player player, params CharacterPart[] parts) -> Task<ServerCharacterResult>` — Reapply the specified profile rules at the next join.
- `static ResetWorldQuests() -> Task<WorldQuestResetResult>` — Reset shared quest progress on the entire world.
- `static Status { get; } -> ServerCharactersStatus` — The current configuration and transport verdict.

## ServerCharacterSavedEvent `0.2.57` — The dedicated server has stored a character snapshot from a world or leave save.
- `Final { get; } -> bool` — True for the final save requested on leave.
- `Info { get; } -> ServerCharacterInfo` — The updated record.

## ServerCharactersStatus `0.2.57` — Whether this dedicated server requested and activated server characters.
- `ServerCharactersStatus(bool Requested, bool Enabled, string? Reason)`
- `Enabled { get; init; } -> bool` — The complete transport and profile service are active.
- `Reason { get; init; } -> string?` — When unavailable, the setting, missing gate or other reason.
- `Requested { get; init; } -> bool` — The setting requested server characters, or the settings file could not be read safely.

## SyncedItem `0.2.2` — One item as this game knows it from the server, with the values the server sent for it: the copies of what the server keeps with `InstanceData`.
- `Entity { get; } -> EntityId` — The item entity's id on the server.
- `FlatSlot { get; } -> int` — The flat slot in the holder, as Kiln.Items numbers it on the server: 0 to 255 are the backpack and action bar slots...
- `Has<T>(InstanceKey<T> key) -> bool` — Whether this game has a value of `key` for the item.
- `Holder { get; } -> EntityId` — The server's id of the entity whose inventory holds the item: a player, a chest, a station, an NPC.
- `Item { get; } -> ItemId` — The item type.
- `Json(string mod, string key) -> string?` — The value of key `key` of mod `mod` as the server's JSON; null when this game has none.
- `Keys { get; } -> IReadOnlyList<(string Mod, string Key)>` — The values this game has for the item, as (mod id, key name).
- `Own { get; } -> bool` — True when this game's own player holds the item.
- `TryGet<T>(InstanceKey<T> key, out T? value) -> bool` — The value of `key` for the item: a copy read from the server's JSON at each call.

## WorldData — Persistent per-world data of the calling mod (Forge's `SavedData`): typed objects under string keys, stored as JSON (System.Text.Json, public properties and fields)...
- `static Contains(string key) -> bool` — Whether the calling mod has a value under `key`.
- `static Get<T>(string key) -> T` — The object stored under `key`, created with `new T()` if there is none.
- `static Keys { get; } -> IReadOnlyList<string>` — The calling mod's keys.
- `static Loaded { get; } -> DataMatch` — Which stored generation was loaded for the world file on disk.
- `static Remove(string key) -> bool` — Removes a key (from the next save on).
- `static Set<T>(string key, T value) -> void` — Stores `value` under `key` (replacing what was there).
- `static TryGet<T>(string key, out T? value) -> bool` — Reads the object stored under `key` without creating one.
- `static WorldId { get; } -> string?` — The world these keys belong to (null before a new world's first save).

## WorldLoadedEvent — Fired on the tick thread once the server finished loading the world save (Forge's `LevelEvent.Load`).
- `Data { get; } -> DataMatch` — Which sidecar generation was loaded for this world file.
- `NewWorld { get; } -> bool` — No world file existed: a new world (its file and id appear with the first save).
- `Revision { get; } -> uint` — The world file's revision at load.
- `WorldFile { get; } -> string?` — The world file's path; null when it is not known.
- `WorldId { get; } -> string?` — The world's GUID as text; null before a new world's first save.

## WorldQuestResetResult `0.2.57` — The outcome of explicitly clearing the world's shared quest progress.
- `WorldQuestResetResult(bool Ok, int Cleared, string? Reason = null)`
- `Cleared { get; init; } -> int` — Number of records cleared.
- `Ok { get; init; } -> bool` — True when the operation completed.
- `Reason { get; init; } -> string?` — What stopped the reset, if anything.

## WorldSavedEvent — Fired on the tick thread at the start of the step after the game finished writing the world file (or failed to).
- `Duration { get; } -> TimeSpan` — From the game accepting the request to the file being complete.
- `Reason { get; } -> SaveReason` — Why the game saved the world.
- `Result { get; } -> int` — The game's result byte (0 = ok).
- `Revision { get; } -> uint` — The world file's revision after the write.
- `Success { get; } -> bool` — True when the world file was written.
- `TimedOut { get; } -> bool` — A Kiln request the game did not accept within 60 s (nothing was written).
- `WorldFile { get; } -> string?` — The world file's path; null when it is not known.
- `WorldId { get; } -> string?` — The world's GUID as text; null when it is not known.

## WorldSavingEvent — Fired on the tick thread when the game has accepted a world save, before it snapshots the world (Forge's `LevelEvent.Save`).
- `BeforeSnapshot { get; } -> bool` — True when handlers run inside the game's request, before its snapshot (the normal case).
- `Reason { get; } -> SaveReason` — Why the game saved the world.
- `Revision { get; } -> uint` — The revision the world file will have (+0x1C of its header) once this save is written.
- `Step { get; } -> ulong` — The sim step the save request was seen in.
- `WorldFile { get; } -> string?` — The world file's path; null when it is not known yet.
- `WorldId { get; } -> string?` — The world's GUID as text; null before a new world's first save.

## WorldSavingStoppedEvent `1.0.0` — Posted once on the server tick thread when Kiln can no longer safely write this world's save.
- `DisplayName { get; } -> string` — A short label for this warning, never empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Kiln supplies the warning's label.
- `Reason { get; } -> string` — Why the world cannot be saved safely.
- `Since { get; } -> DateTimeOffset` — When world saving first stopped, in UTC.

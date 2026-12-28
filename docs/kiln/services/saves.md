# kiln.saves: save events and persistent mod data

| Layer | File |
|---|---|
| C table | `native/core/abi/services/kiln_saves.h` (`kiln.saves` v1) |
| Native | `native/services/saves/` -> `kiln/services/kiln-saves.dll` |
| Symbols | `sigdb/symbols/server.d/saves.json` (features `saves.request`, `saves.write`, `saves.load`, `saves.reasons`) |
| Managed | `managed/services/Kiln.Saves/` -> `kiln/host/Kiln.Saves.dll` (`Saves`, `WorldData`, `PlayerData`, `CharacterData`, `EntityData`, `InstanceData`, events) |
| Test mod | `mods/tests/saves-test/` (five boots: SIGINT, 3x kill -9, restore); `mods/tests/instances-test/` (item data); `mods/tests/instance-sync-test/` (item data on players' games, with `syncnet.py`) |
| Unit tests | `managed/tests/Kiln.Saves.Tests/` (instance data: `InstanceMatcherTests`, `InstanceMatcherPropertyTests`, `InstanceStoreTests`, `InstanceApiTests`, `InstanceSyncTests`) |
| Evidence | `docs/re/saves.md` |

Forge equivalents: `LevelEvent.Save` → `WorldSavingEvent`, `LevelEvent.Load` → `WorldLoadedEvent`, `SavedData` →
`WorldData`, player persistent data → `PlayerData`, capabilities / data attachments → `EntityData`.

## Events (the event bus, namespace `Kiln`)

| Event | When | Thread | Cancel | Fields |
|---|---|---|---|---|
| `WorldSavingEvent` | the game accepted a world save (autosave every 30 s, a player left, `Saves.Request`, `Saves.Backup`); before the game snapshots the world. For the shutdown save: right after `ServerStoppingEvent`, before mods unload | tick thread; normally inside the game's save request after Kiln waited for the world's jobs (= Post rules), `BeforeSnapshot` true | no | `Reason`, `Revision` (the world file's revision once written), `WorldId`, `WorldFile`, `BeforeSnapshot`, `Step` |
| `WorldSavedEvent` | the world file is complete (or the write failed / a Kiln request timed out); since 0.2.0-dev.29.3 Kiln.Saves' confirmation of that generation may still be being written off the tick thread | tick thread, Pre of the next step | no | `Reason`, `Success`, `Revision`, `Duration`, `Result`, `TimedOut`, `WorldId`, `WorldFile` |
| `WorldLoadedEvent` | the server finished loading the world save | tick thread, Pre | no | `WorldId`, `Revision`, `NewWorld`, `Data` (`DataMatch`), `WorldFile` |
| `WorldSavingStoppedEvent` | once when Kiln can no longer save this world safely for the rest of the session | server tick thread | no | `Since` (UTC), `Reason`, `DisplayName`, `DisplayNameSource` |
| `InstanceDataChangedEvent` | `Set` or a successful `Remove` (in-place edits of a `Get` live object are not intercepted; use `Set` to announce them) | tick thread, server only | no | `Item`, `Mod`, `Key`, `Removed` (false: set; true: removed) |
| `InstanceDataRestoredEvent` | a saved record found its item after a load or a join, or a mod or admin claimed it onto an item (one per key) | tick thread | no | `Item`, `Mod`, `Key`, `Match` (`Exact`, `Moved`, `Claimed` since dev.27), `Detail` |
| `InstanceDataParkedEvent` | a record waits: its holder was not found this session, the player left with the item, or no item of the holder fits it (one per mod) | tick thread | no | `Holder`, `Character`, `FlatSlot`, `Item`, `Mod`, `Keys`, `Reason` (`HolderAway`, `PlayerLeft`, `NoCandidate`), `Detail` |
| `InstanceDataLostEvent` | a record no longer goes with an item: destroyed, over the cap, discarded, or set aside because it was not certain (one per mod). A record whose holder or item is not found is not lost: it waits, never dropped for missed sessions (since 0.2.0-dev.33.16; before, `Unmatched` after 3 sessions) | tick thread | no | `Item`, `LastRef`, `Mod`, `Keys`, `Reason` (`Destroyed`, `Unmatched`, `Ambiguous`, `Capped`, `Discarded` since dev.27), `Detail` |
| `InstanceDataSyncedEvent` (dev.27) | **client:** a copy this game holds of an item's value changed: the server sent it, removed it, moved the item, or the item left this game's view (one per key) | tick thread: the main thread in a joined game; the server thread, a step later, for the host of a world | no | `Item` (`SyncedItem`), `Mod`, `Key`, `Change` (`Set`, `Removed`, `Moved`, `Gone`) |

All fields are read-only. The `InstanceData*` events name mods' values only: never Kiln's own owners, whose names have a
`:` that no mod id has (the Gate's `kiln:gate` marks; since 0.2.0-dev.32.35 also Kiln.Visuals' item colours,
`kiln:visuals`). Data written to `WorldData`/`PlayerData`/`EntityData` in a `WorldSavingEvent` handler is part
of that save's generation. Kiln.Saves starts by itself when a mod subscribes to one of these events or touches any of
its classes (module initializer).

### When world saving stops

Listen with `Events.On<WorldSavingStoppedEvent>(e => Log.Warn(e.ToString()));`. A mod that starts later can read the same
warning with `if (Saves.SavingStopped is { } stop) Log.Warn(stop.Reason);`. The read is null until a stop and clears
for the next world. A failed save that the game can retry still has its usual `WorldSavedEvent` with `Success` false.

**Stop playing and have the server restarted, or the game if you host the world yourself.** The last successful world file remains on disk. Anything done since
that save will be lost. Kiln tells players in its own notice or, without it, in chat. Players who join hear it too.
The warning repeats every five minutes for each player and every ten minutes in `kiln.log`, with the original UTC time.
Kiln leaves the server running and players can still use containers.

## Persistent data

```csharp
using Kiln;

public sealed class Bank : Mod
{
    public sealed class Ledger { public Dictionary<ulong, long> Coins { get; set; } = new(); public int Day; }
    public sealed class Wallet { public long Coins { get; set; } }

    public override void OnLoad()
    {
        var ledger = WorldData.Get<Ledger>("ledger");          // live object: change it in place, Kiln saves it
        Log.Info($"day {ledger.Day}, data {WorldData.Loaded}");   // Exact / Staged / Older / None
    }

    [Subscribe]
    private void OnSaving(WorldSavingEvent e)                    // runs before the game's snapshot
    {
        WorldData.Get<Ledger>("ledger").Day++;                   // lands in revision e.Revision
    }

    public void Pay(ulong steamId, long n) => PlayerData.Get<Wallet>(steamId, "wallet").Coins += n;

    public void MarkChest(EntityId chest, string owner) =>
        EntityData.Set(chest, "owner", new Owner { Name = owner });   // follows the chest across restarts
}
```

| API | Notes |
|---|---|
| `WorldData.Get<T>(key)` / `TryGet` / `Set` / `Remove` / `Contains` / `Keys` / `Loaded` | per world, per calling mod. `Get` creates `new T()`. JSON via System.Text.Json (public properties and fields) |
| `PlayerData.Get<T>(steamId, key)` / `TryGet` / `Set` / `Remove` / `Contains` / `Keys(steamId)` / `Players` | per world, per Steam id, per mod; the player need not be online. All characters of the account share it: for character progress use `CharacterData` |
| `CharacterData.Get<T>(key or entity, k)`, `CharacterData.Carried.*` | per character, per mod: this world's record of the character, and what goes with it to other worlds. [character-data.md](character-data.md) |
| `EntityData.Get<T>(entity, key)` / `TryGet` / `Set` / `Remove` / `Has` / `Clear` / `IsPersistent` / `Entities` / `Waiting` / `Matched` / `Available` | lives as long as the entity (destroyed: gone within about a second, see below); known, saved world templates with a position get it back after a restart. Inventory item entities are session-only here (`IsPersistent` is false for them): for data on one item use `InstanceData`. Player entities map to `PlayerData` (Steam id). `Waiting`: the calling mod's saved attachments not matched to a loaded entity yet (before 0.2.0-dev.29.15 it counted every mod's); `Matched` (0.2.0-dev.29.15): the calling mod's saved attachments matched since the world's data loaded. `Waiting` 0 after the world has loaded: every saved setting is back. A record can wait for a long time (a world object loads only while a player is near) |
| `InstanceData.Key<T>(name, options)` → `InstanceKey<T>` | declares a key of the calling mod, once (a static field of the mod's class, or `OnLoad`); the same name again returns the same key, another type or other options throw `ArgumentException`. `InstanceKeyOptions { Persist = World / Carried / Session, Items, Sync = None / Holder / Nearby, NearbyRadius }` (`Sync` since dev.27: [which players get the value on their game](#on-players-games-dev27)). Declaring needs no capability, and since dev.27 works on a game client too. [Instance data](#instance-data-values-that-stay-with-one-item) |
| `item.Get(key)` / `TryGet(key, out v)` / `Has(key)` / `Set(key, v)` / `Remove(key)` on an `ItemInstanceRef` | the value on that one item; `Get` gives a live object (create with `new T()`), saved with the world. `[ServerOnly]`, `[TickThreadOnly]` |
| `InstanceData.All(key)` / `Parked(key)` | every item of this session with the key, with its value; the saved records that are not on an item now (`Waiting` or `SetAside`, with the reason and `RecordId`; the values are copies) |
| `InstanceData.Synced()` / `Synced(entity)` / `Synced<T>(entity, key)` (dev.27) | **client:** the server's copies in this game: every `SyncedItem` (`Entity`, `Item`, `Holder`, `FlatSlot`, `Own`, `Keys`, `Has`, `TryGet<T>(key, out v)`, `Json(mod, key)`), one by the item entity's server id, or one value. `[ClientOnly]`, `[AnyThread]`, capability `saves.instance_data.sync`. [On players' games](#on-players-games-dev27) |
| `InstanceData.Claim(parked, item)` / `Discard(parked)` (dev.27) | puts a parked record on an item the mod names, or drops it: every value of the calling mod in that record moves or goes (other mods' values in it stay parked), and the record no longer waits, also not in the next save. `Claim` → `InstanceClaimResult` (`IKilnResult`: `Ok` false when the item already has one of those keys), `InstanceDataRestoredEvent` (`Claimed`); `Discard` → bool (false: no longer parked), `InstanceDataLostEvent` (`Discarded`). A record no longer parked, an item still being decided (a player leaving), a stale item or one the key does not allow throw `ArgumentException`. Admins: `/instances claim <record> <player\|holder entity> <flat slot>`, `/instances discard <record>` (every mod's values) |

Rules: tick thread, from mod code (handlers, `OnLoad`, tasks; in a hosted world, once `Saves.WorldDataReady`: see "In a game client"). Keys belong to the calling mod (`kiln.mod.json` id).
A stored value that no longer reads as `T` throws `InvalidDataException` and is kept as it was. A mod reload keeps the
data (objects are serialized when the mod unloads and read into the new instance's types).

### How consistency works
- The world file's header revision (+1 per successful write) names the generation. When the game accepts a save,
  Kiln runs the `WorldSavingEvent` handlers, serializes every mod's data and writes generation *R+1*
  (`manifests/<R+1>.pending.json`), then the game writes the world file as revision *R+1*; after the write Kiln
  confirms it (`manifests/<R+1>-<file time>.json`).
- With `Saves.SnapshotStagingAvailable`, Kiln serializes that generation once more at the first safe Post after the request: simulation jobs have finished, and the game's pending snapshot has not run yet. A request after Post waits until the following tick's Post. This catches inventory commits made by that last simulation. `WorldSavingEvent` handlers run once; JSON serialization callbacks can run twice. Later Posts during the background write do not replace the staged generation. Shutdown without another simulation keeps the initial stage.
- A world write that fails is retried by the game, which takes a new snapshot without a new request. Since
  0.2.0-dev.33.31 Kiln stages that snapshot too, so the mod data beside the world file is the retry's.
  `WorldSavingEvent` isn't raised again, and `WorldSavedEvent` comes once per try (`Success` false, then true).
- This ordering covers native inventory transactions, including container default loot. It does not promise that an arbitrary mod's writes in a later Post callback are captured; make save data changes before the final staging callback.
- Loading first tries a confirmation with the same revision and known, nonzero world file time (`DataMatch.Exact`).
  Next come that revision's pending manifest and its undated confirmation (`-0.json`), both `Staged`. With no
  world file time, a single dated confirmation can also count as `Staged`. Multiple dates are ambiguous, even
  if one looks newer. A clock can run backwards. With a known time, recovery can use one matching displaced
  copy as `Staged` if the ordinary candidates fail. Otherwise it tries earlier confirmed revisions in descending
  revision order (`Older`), then reports `None`. A backup requires a usable ordinary candidate of the saved revision.
- Kiln writes temporary files and renames them into place. Before reusing a blob or skipping an unchanged
  pending manifest, the writer compares the stored bytes. A load checks each bundle's SHA-256, declared size
  and structure before using the generation. If a rollback reuses a pending or confirmation filename, Kiln
  preserves the previous file as `<stem>.saved-<sha256>.json` and checks that digest during recovery. Multiple
  stagings within one save can replace each other. Two saves with the same GUID, revision and second can be
  indistinguishable after restart. Keep a named backup when switching between those timelines.
- **Off the tick thread (since 0.2.0-dev.29.3, issue #39).** The tick thread reads game state and freezes the mods' live
  objects as JSON at both stagings; arbitrary mod objects and their converters are never read by a worker. Since
  0.2.0-dev.32.21, instance-data staging captures positioned holders once per template, rather than searching the whole
  world for each chest, and copies its records, keys and inventory witnesses. The writer builds those instance JSON
  bundles from its private snapshot, so later item moves or edits cannot change the generation being written. Every
  file operation of a save (new blobs, the pending manifest, the confirmation and the pending
  manifest's delete, pruning's reads and deletes) runs on Kiln.Saves' writer, in order: stagings first, then
  confirmations. Since 0.2.0-dev.30 the writer is a task on Kiln's own pool ([tasks.md](tasks.md)), not a thread of its
  own: one LongRunning task, owner `kiln.saves`, named `SaveWriter` (so the pool's watchdog, `tick-stats.jsonl` and
  crash reports name it like any task), started with a save's first job, one at a time, and gone again as soon as
  nothing is queued (its pool time is snapshot encoding and file work). The order on disk is the one the tick thread kept: kiln.saves holds the game's world write (on the
  game's Save2Thread, not the server's step) until the writer has that generation's pending manifest on disk
  (`stage_progress`, below), so the world file of revision *R* normally never reaches the disk before generation *R*'s
  manifest. A staging whose write fails is tried 3 times (0.25 s and 0.5 s between the tries) while the world write
  waits.
- **Where that order does not hold.** The world write's wait is bounded and logged: 6 s, because the game gives its
  last save 10 s in all and kiln.saves does not always see the shutdown in time (without `saves.reasons` it knows the
  shutdown only from the game's log line, which a slow `kiln.log` write can hold up for seconds). Once the shutdown
  begins, every wait ends 6 s after that at the latest, also one already running. The shutdown counts from the first of: the game's log line "Trigger gameflow shutdown" (from the time the game
  logged it, which the core records; a line that reaches kiln.saves late applies at once when its 6 s have passed), a
  save request recognised as the shutdown's (`saves.reasons`), the world's stop. A wait that runs out lets the world
  write go and warns, and then does not wait again until the writer has caught up. So the world file of *R* can reach
  the disk without *R*'s manifest when the writer needs longer than that wait, when a staging still cannot be written
  after its 3 tries (0.25 s and 0.5 s between them, plus the tries' own file time; its confirmation writes it again,
  late), or after an earlier wait ran out and the writer has not caught up. A crash in such a window loads the newest
  usable older generation for world file *R* (`DataMatch.Older`), or none when there is none, where the tick thread's
  own writes would have held the server's step for as long as the disk needed instead.
- **Reads wait for the writer, bounded.** A world load or reload and `Saves.Backup` read the folder only once the
  writer has written everything it was handed, and while it writes nothing; they wait for that at most 10 s, so a disk
  that never answers cannot hold the server for good. A load that cannot read then is **deferred**: the world's mod
  data is unavailable as a hosted world's is before its load (`Saves.WorldDataReady` false, the data stores empty, what
  is written to them goes, instance data throws `KilnUnavailableException`), nothing is staged or confirmed over it (that
  save's world file gets no generation of its own; loading it later takes the newest one on disk, the data this world
  had), and it is read at the first pump (about once a second) after the writer is done; `WorldLoadedEvent` waits for
  that, and so do character sessions (carried progress imports and player storage restores). A backup fails if the writer is still busy, the latest staging failed or no usable manifest matches
  the save. The latest staging's bundle list prevents an earlier confirmation with the same date from being
  backed up in its place. If only the pending manifest survived confirmation, the restored generation loads as
  `Staged`. See [Saves](#saves) for restore checks and rollback.
  A world close and the shutdown save wait up to 10 s for the writer. Remaining queued work can be lost
  on exit. Recovery then uses the complete generations that reached disk.
- **The writer on the pool (0.2.0-dev.30).** At a normal exit the pool asks every task to stop (tasks.md, Exit): the
  writer still writes every job it was handed, each one whole, and then ends; kiln.log says how many it had (`the
  writer's task was asked to stop ... with N write(s) queued; it wrote N before it ended, in N ms`). The pool's exit
  waits 500 ms for running tasks and then names the ones still running (`kiln.tasks: parked at exit; ...`): a writer
  still busy then goes on until the process ends, and what it has not renamed into place by then is a temp file, never
  a torn one. A save handed over after the exit began, or when Kiln's task pool cannot run the writer here (safe idle,
  C# tasks off after a build mismatch), is written on the calling thread, after everything queued before it, as before
  0.2.0-dev.29.3; kiln.log says so once per reason (`Kiln.Saves: the writer cannot run on Kiln's task pool here
  (...)`, Info for the exit, Warn otherwise). A writer task the pool admitted but did not start within 1 s (every
  LongRunning thread busy, or the pool parked at the exit) does not hold the queue: Kiln.Saves writes what is queued
  itself, in order, from a timer (its line says `start check` instead of `writer`), well inside the world write's 6 s
  wait, and the next saves are written on the calling thread until the task starts (logged once). For a lab or a
  diagnosis, the environment variable `KILN_SAVES_WRITER=inline` keeps every save on the calling thread.
- **Back-pressure.** A staging that comes while an earlier one of the same generation still waits for the writer (the
  save request's staging, then the snapshot staging one step later) replaces it; stagings of different generations are
  never merged. Since saves-io (the patch after 0.2.0-dev.32.11) an earlier staging that a later one of its save is
  known to follow waits for it (at most 1 s), so a save is written once ("One write per save", below). Pruning stops between two files when a staging waits, and runs again (with the save folder, so it still
  keeps the generations of the game's backups) after the next confirmation. The writer normally prunes
  on confirmations 3, 13, 23 and so on. It also prunes at the first confirmation if the folder already holds
  more than 60 confirmed manifests. On Windows it asks for very low I/O priority during pruning.
- **Reads before deletion.** The writer caches world headers and kept manifests' blob lists by size and
  last write time. Before retiring manifests it rereads the live and backup headers, including any other
  discovered accounts or slots using the same world GUID. It verifies the candidates and blobs that
  protect an older fallback. Before deleting an apparently unreferenced blob it rereads cached manifests
  for references. A rotated backup can have exactly the same size and write time as its predecessor.
  An unknown active folder, incomplete inventory, unreadable required data or missing world date defers
  pruning until a later confirmation. A waiting staging can interrupt pruning between files.
- **Tick thread I/O.** Loads, explicit backup copies and their verification, restore preflight, the first
  save's folder creation and the first hosted read of `CharacterData.Carried` can touch disk on the caller.
  Without the writer barrier, the tick thread also writes the files itself.
- An unchanged generation is not forced to disk (since 0.2.0-dev.29): a generation whose bundles are those of the
  previous generation, which this process confirmed and which is still on disk, with no new blob (the usual autosave
  when no mod data changed; on a hard drive each forced write held the game for up to seconds) writes its pending
  manifest and its confirmation without forcing them. A staging whose manifest is already in its file (the snapshot
  staging when nothing changed since the save request) writes nothing. A game crash or `kill -9` finds exactly the
  same files: the system still writes what was renamed. A power loss or a system crash before the system wrote them
  can leave them missing or torn; loading then skips them (logged as an unusable manifest) and takes an older
  generation with the same bundles (`DataMatch.Older`), at worst the newest generation forced to disk, which pruning
  keeps. A lost rename after a power loss already gave that result before. The first save of a session and every save
  whose data changed force their pending manifest; since saves-io that is the one forced file of a save, the others are
  written through ("One write per save", below).
- **Retention.** Kiln keeps all dates for the newest 30 distinct confirmed revisions and the newest 30
  at or below the current revision after rollback. It also protects the last forced confirmation, live
  worlds, the game's rotating `backup/` copies, their usable fallback generations, displaced copies of
  retained revisions and pending saves ahead of the writer. Manifests are retired first. Only unreferenced
  blobs older than 10 minutes are eligible for cleanup. Named Kiln backups have their own copies.
- Instance data rides the same generation: at both stagings (`WorldSavingEvent` and the snapshot staging) the place and
  record fields of every item with data are read fresh from the game and written as bundles `instances/<mod>` and
  `character-instances/<character>/<mod>`, so a crash gives the old or the new generation of them too. Each staging uses
  one batched item read and one identity lookup per holder (including synchronous move notices from those reads).
  Player join/save inventories are not read while no instance key is declared and no holder has saved records; a key
  first declared mid-visit cannot rely on inventory states from before it was declared.
- Entities: attachments are stored with the entity's template and position at the save and given back to the loaded
  entity of that template there (props within 0.5 m; creatures and NPCs within 16 m, nearest unclaimed). This needs a
  known, saved template with `CurrentTransform`. DoNotSave templates (most enemies, loot pickups), inventory item
  entities, and unknown templates: session only. An inventory item's default position is not a persistent identity;
  old item attachments are never matched to a different sword after a restart.
- **An attachment without its entity waits** (since 0.2.0-dev.33.26; before, it was dropped after 3 sessions). The
  sessions it was not found in are counted; a session that had its entity, also after the first 10 minutes, sets the
  count back to 0. Kiln looks for it all session: every 5 s for the first 10 minutes after a load, after that for a
  few templates in turn (256 records a second on average), and at once when a mod reads or writes the entity. It goes only
  when its entity is destroyed (or replaced, below), when an admin discards it (`/instances discard`), or over the cap.
- **Area unload** (since 0.2.0-dev.33.26; before, the data went with the entity). An object of the world's own data (a
  world chest, a door, a world prop) leaves the game once its area unloads: its 256 m cell, when every corner is over
  258 m from every player. Its attachments go back to waiting and return with it, in the same session or a later one. In
  the same session Kiln knows the object by its id, so look-alikes beside it, a creature that wandered and an object a mod
  moved all get their own data back. Since 1.0 the save also says which world object a record is on, so after a restart
  too (below).
- **Destroyed or only unloaded** (since 1.0, on a build with the lifetime ledger, `world.entity_incarnation`). Kiln hears
  from the game why each world object left. Destroyed (a player broke it, a creature died, a command or the game's own
  step removed it): its attachments are no longer saved, matched or given to anything, and `EntityData.Waiting` does not
  count them. For about a second (until Kiln's next check) the old id, exactly as it was, still reads them, and
  `EntityData.Entities` still lists it, so a mod can hand back what a chest held: in an `EntityDestroyedEvent` handler or
  on its next tick. Kiln's own handler for that event runs last (`EventPriority.Lowest`) and ends it sooner. A write by
  the old id is read back in that second and never saved. What Kiln's own services keep on an object (a scale, a loot
  chest's policy) is not read by the old id at all once Kiln has heard of the destroy. The game brings a destroyed world
  object back only when it fills the area again (next point but one), and Kiln gives it nothing of the old one. Unloaded:
  they wait however long a player stays nearby, also for an object a mod had moved out of its area before attaching data.
  When Kiln cannot tell (the world shutting down, a scene data swap, a savegame load, the retirement buffer running over,
  a build without the ledger) the rule of 0.2.0-dev.33.26 decides, and nothing is ever taken for destroyed because Kiln
  did not hear of it.
- **The 0.2.0-dev.33.26 rule** (where the game did not say): a missing world object counts as destroyed once a player has
  kept its area loaded for two minutes and it is still missing. The two minutes are for an unload that had already begun
  when the player came back: the game finishes it, then loads the area again. Until then, and for as long as nobody is
  there, its attachments wait and nothing else gets them. What counts is where the game streams the world for a player,
  which in the building fly mode is the spark, not the body. Kiln's own removals (`Spawn.Destroy`, `CleanupTracked`) take
  the attachments after the mods' own destroyed handlers, as before. What was placed, built or spawned in play does not
  leave with its area, so when it goes it was destroyed and its attachments are dropped.
- **An area the game fills again keeps your marks.** The game resets an area about 30 minutes after the last player left
  it: by its code chests are full again and destroyed objects stand again. An object nobody destroyed is still the same
  object to Kiln, so it keeps its attachments: a "looted" mark a mod left on a chest is still on the full chest. A
  destroyed one starts without. (Read from the code; a refilled chest with a mark was not tried in a game.) Kiln has no
  event for this. A mod can compare its mark with what the game shows (a chest marked as looted that holds items again),
  or save a time with the mark and renew it while the object is in the game: when it was not renewed for 30 minutes, or
  the server was restarted since, the area may have been filled again.
- **Cap:** 10,000 waiting records per mod, a guard against endless growth. Over it the ones that waited longest go,
  with one warning in kiln.log per mod and world. An entity that is in the game never counts.
- **Admin:** `/instances entities [mod] [page]` lists the waiting records (mod, entity, place, keys, and since when it was
  not found, 20 to a page), `/instances discard <record>` deletes one (every mod's values on it) and
  `/instances discard entities <mod>` all of one mod, also those of objects whose area is only not loaded now. Permission
  and rules as for item records. Nothing is asked before a discard, and it cannot be undone except by going back to an
  earlier save.
- **After a restart** a record saved on a world object waits for that object: the one with its number, within reach of the
  saved place, or one that was loaded and stands exactly there: a game update may renumber objects, and the game appears
  to save the objects inside a player's base as ordinary entities, which come back without that number (read from the
  game's code, not seen in a game yet). Something else of the same template within 0.5 m (creatures: 16 m), built or
  spawned, does not take it while the object's area has not been loaded; once a player has kept the area loaded for two
  minutes without the object, the rules below apply to it like to any other record. The number alone never decides. A
  record saved by an earlier Kiln has none, and is matched by place as before.
- **What position cannot tell:** when an object was destroyed while Kiln was not running, another of the same template put
  on its spot (within 0.5 m) takes the data. So a mod that spawns its own prop at every start has its data back, also
  after one or two sessions without it. From the third missed session on a record never goes to an entity spawned or
  placed since: only to a world object, a creature loaded with the save, or a prop loaded at exactly its place. When one is
  made exactly there, the record goes, for the next start could not tell the two apart.
- **Going back to an earlier Kiln:** the file format is the same; 1.0 adds a `world` number to records of world objects,
  which 0.2.0-dev.33.25 and 33.26 ignore and drop when they save (the record then behaves as one of theirs). A Kiln before
  0.2.0-dev.33.26 drops a record that is not found in the first 10 minutes of a session when that makes three missed
  sessions, counting the ones already in the file; it drops a world object's data when its area unloads; it gives a waiting
  record to an entity spawned on its place whatever it has missed; and of two records of one mod on one spot it keeps one,
  the one in use.
- Kiln's own services keep values on saved entities the same way, under a scope of their own that no mod id can take
  (`kiln:<service>`, bundle `entity/kiln:<service>`): Kiln.World's transform scales (`entity/kiln:world`,
  [world.md](world.md#transform-scale)). A mod's `EntityData` never sees them. Their stricter matching is unchanged: with
  two look-alikes in reach they wait until the service or an admin decides.

## Instance data: values that stay with one item

```csharp
using Kiln;

public sealed class Kills { public int Count { get; set; } }

public sealed class Swords : Mod
{
    private static readonly InstanceKey<Kills> KillsKey = InstanceData.Key<Kills>("kills");

    // sword: an ItemInstanceRef (the item entity and its stamp) from Items.Held(player), an inventory read's
    // Slots[i].Ref, or a give, take or move result
    public void CountKill(ItemInstanceRef sword) => sword.Get(KillsKey).Count++;   // follows this sword, not the slot

    public int KillsOf(ItemInstanceRef sword) => sword.TryGet(KillsKey, out var k) ? k.Count : 0;

    [Subscribe]
    private void OnLost(InstanceDataLostEvent e) => Log.Info($"{e.Mod} {string.Join(",", e.Keys)} on {e.Item}: {e.Reason} ({e.Detail})");
}
```

**Evidence:** the store, the matching and the API are proven by unit tests against a fake of the game's
items (`managed/tests/Kiln.Saves.Tests`), and read the game through kiln.items' item instances (kiln.items v4:
stamps, locations, save-record fields, the tracker; `InstanceGame.cs`). On a server whose kiln.items has no v4, or has
the feature off, every call but `Key` throws `KilnUnavailableException("saves.instance_data")` naming `items.instances`
in its reason.

**What is proven where.** Items in chests and other world holders are proven on a lab server (a copy of a real world,
no player, server 26430253; `mods/tests/instances-test`, run twice, the second time on the final code): two identical
swords with different values, moved within a chest, swapped, moved between chests, by the game's move all and by a
move no hook sees, each had its own value after a stop, after `kill -9` between saves and right after one, and after
a restored backup (`Exact` every time); 1,000 tagged identical swords in 42 chests came back on their own items; a mod
not loaded for one boot found its values on its items; where a holder had changed in a way Kiln could not follow
(twins swapped in the first step after a load, an older generation, two chests of one template 0.3 m apart) the
records were set aside. No item got another item's value in any run. Items in a player's inventory are not proven: a
lab has no real player, so that half rests on unit tests against the fake and on the guided client checks
(`mods/tests/instances-test/ClientChecks.cs`, [modding/inventory.md](../modding/inventory.md)), which have not run.

| Capability | Means |
|---|---|
| `saves.instance_data` | `InstanceData` works: kiln.saves, kiln.items' item instances (`items.instances`), kiln.spawn's holder inspection/search/metadata, and the world's data open (`Saves.WorldDataReady`) |
| `saves.instance_data.carried` | `Persist.Carried` (since 1.0.0): values that travel with a character between worlds. Needs `saves.instance_data` and kiln.items' carried pairs at a save's captures (`items.storage.carried`) |
| `saves.instance_data.sync` (dev.27) | the channel `kiln:instance` can open in this process (kiln.net is there): a server sends the values of keys with `Sync`, a client receives them. Off: `InstanceData.Synced` throws `KilnUnavailableException`; a key with `Sync` still declares and works on the server, its values just stay there |

Both are rows of the [capability registry](caps.md), reported by Kiln.Saves; `Capabilities.Get` and
`kiln/state/capabilities.json` show them. `saves.instance_data` says what the calls enforce; it is decided again at
Kiln.Saves' start, in its pump (about once a second) and when the item source is set, a world closes or a world loads:

| State | Reason | Text | When |
|---|---|---|---|
| unavailable | the reason of the row `kiln.saves` | the text of that row | kiln.saves is not there |
| unavailable | the reason of the row of what is off (`items.instances` or `kiln.spawn`) when that row is unavailable; else `service-missing` (no item source at all), `service-older` (a `kiln.<service>` table without what is needed) or `faulted` | `needs <capability>: <why>` | the item source says no: kiln.items has no item instances (no v4, or the feature off), or kiln.spawn's entity inspection, template metadata or holder search is missing |
| pending | `session` | `the hosted world's data opens when the game loads it (Saves.WorldDataReady)` | the world's data is not open: a hosted world between its start and the game's load, and again after a hosted world closed |
| available | `none` | | otherwise |

`saves.instance_data.carried` is decided at the same times:

| State | Reason | Text | When |
|---|---|---|---|
| unavailable | the reason of `saves.instance_data` | `needs saves.instance_data: <its text>` | instance data is off |
| unavailable | `service-missing` | `needs kiln.items' player-storage persistence (items.storage.persist): ...` | kiln.items' player storage is not bound |
| unavailable | `service-older` | `kiln.items stages no save after the game's character captures on this build` | no captures-done staging |
| unavailable | the reason of `items.storage.carried` when it is unavailable, else `service-older` | `this kiln-items.dll has no carried pairs (older than 1.0.0)`, or `items.storage.carried is off: <why>` | kiln.items' table has no carried pairs row (its 128-byte v1 header), or the row is off |
| pending | `session` | as `saves.instance_data` | the world's data is not open |
| available | `none` | | otherwise |

**The row exists only once Kiln.Saves has started.** A managed service's row is registered at its first use, after the
manifests were checked, and `saves.instance_data` can be pending, so a manifest's `features` cannot require it. A mod
asks `Capabilities.Is("saves.instance_data")` (or `Capabilities.Why` for a log line) at run time, or catches the
`KilnUnavailableException` the calls throw.

**A mod made before 1.0.0 keeps the 0.x answer.** For a mod made for a mod API before 1.0.0 (`kilnBuild.api`, else
the lowest version its `apiVersion` admits; none counts as before), declaring a key with `Persist.Carried` throws
`KilnUnavailableException("saves.instance_data.carried")`: "Persist.Carried needs a mod made for mod API 1.0.0 or
later; for this mod, Persist.World keeps the value on this world's save, the item in a player's inventory included".
Such a mod could only have caught that and used `Persist.World`; it keeps doing so, and never meets the visit rule
below: its value stays on this world's save and nothing of it travels. A mod made for 1.0.0 or later declares a Carried
key whatever the row says; using one follows the row. The version is the one the host reads for every such check:
`kilnBuild.api` (the Kiln.Api the mod compiled against) wins over the floor of `apiVersion`, so a mod built with the 1.0
SDK whose `apiVersion` still admits older Kilns is made for 1.0, and a 1.0.0 pre-release counts as 1.0.0. **Opting in**
is building against 1.0 (or declaring `apiVersion` 1.0.0 or later). Values a build before stored with `Persist.World`
stay World: the new build's Carried key of the same name never reads those bytes (scope per value, below).

Errors follow [the contract](../modding/contract.md): a none ref, a ref without a stamp, a stale ref (the item is gone,
or its id belongs to another item now), an item type the key does not allow, a value over 64 KB as JSON at `Set`:
`ArgumentException`; `TryGet`, `Has` and `Remove` answer false for a stale ref. A stored value that does not read as
`T`: `InvalidDataException`, kept as stored. Not the tick thread or not mod code: `InvalidOperationException`; a key whose
mod instance unloaded: `InvalidOperationException` (declare it again).

### Where it is kept
| The item is in | Kept in | Scope |
|---|---|---|
| a chest, tombstone, station, NPC or animal | the world's generation | `instances/<mod>` |
| a player's inventory (`Persist.World`) | this world's record of the character | `character-instances/<character key>/<mod>` (not listed by `CharacterData.Keys`) |
| anywhere, `Persist.Session` | nowhere: this server session only | |

One record per item: an item that moves from a chest to a player is written in the character's scope at the next save
and is gone from the chest's; nothing is copied. A holder without a persistent identity (not saved with a position, or
a player whose character has no id on this build) keeps its items' data for the session only, logged once; so does an
item entity that sits in no holder's slot at the save.

**The Gate's marks (0.2.0-dev.32).** An item a saved Gate record names (an itemState hold or once write: "The Gate's
records" below) carries one value of Kiln's own owner `kiln:gate`, key `key` (`{}`; no mod id can contain `:`), so its
record is written as `instances/kiln:gate` or `character-instances/<character key>/kiln:gate` beside the mods' bundles,
never inside them, and is matched by the same rules. A mark goes at the first save after no Gate record names its item
(not staged now, not named by the load's `gate/` bundles, in whatever format they are). InstanceData's events never name `kiln:gate`; `/instances` lists it. A build
without the Gate (beta 2) reads it as one more owner's data: kept with its item and written back.

**Kiln's item ids (0.2.0-dev.32.35, kiln#247).** An item a mod asked the id of (`ItemUid`: `GetUid`, `TryGetUid`,
`InstanceData.FindUid`; [modding/inventory.md](../modding/inventory.md#an-items-own-id-itemuid-since-020-dev3235)) carries
one value of Kiln's own owner `kiln:uid`, key `id`: `{"id":"<guid>"}`, a random version 4 GUID drawn on the server at the
first request (never eagerly, never from a slot, an entity id or a fingerprint). Its record is written as
`instances/kiln:uid` or `character-instances/<character key>/kiln:uid`, beside the Gate's marks and the mods' bundles, in
the same generation (the crash rule above holds unchanged), and is kept, matched, set aside and dropped by the same rules.
Records are never copied, and the store keeps a session index from id to live item (`FindUid`). If a load (two records with
one id: an edited or damaged save), a claim or Build's undo would put an id a live item carries on a second item, the id
stays on the first: at a load the second copy is split off as a set-aside record of its own in that holder
(`ItemUidLostEvent`, `Ambiguous`; the record's other values still go on their item), a claim leaves it in its record, and an
undo is refused ("the item's id is already on another item"). A claim (a mod's `InstanceData.Claim` or `/instances claim`)
moves a record's id along when the item has none, no other live item carries it and no other record (or item being
decided) waits with it for its own item; an admin's claim of a record that holds only an id does just that. A mod that keys
its data only by the id has no `InstanceKey`, so `InstanceData.Parked` and `Claim` do not reach the id's records: for it
`InstanceData.ParkedUids()` lists every record that holds an id (`ParkedItemUid`, waiting or set aside; an item still being
decided is listed, not claimable), `InstanceData.ClaimUid` claims one onto an item (`ItemUidClaimResult`) and
`InstanceData.DiscardUid` drops one. They are the admin's `/instances claim` and `discard` of the same record: one code
(`ClaimRecord` and `DiscardRecord` of the store, for the owner `kiln:uid` alone), so the same refusals (the item has an id,
a live item carries it, another record or an item being decided waits with it) and the same events (`ItemUidRestoredEvent`
`Claimed`, `ItemUidLostEvent` `Discarded`). Only the record's id moves or goes; other owners' values stay parked. A discard
of a damaged save's copy of an id that a live item, an item being decided or another record still holds posts no
`ItemUidLostEvent` (logged only): the id is not lost.
InstanceData's events never name `kiln:uid`; its own are `ItemUidRestoredEvent`,
`ItemUidParkedEvent` and `ItemUidLostEvent`, posted at the same moments as InstanceData's (after the pass that raised them).
`/instances` lists the ids (`id=<guid>`). Nothing goes to players' games (no sync; a game client in another's world gets
`KilnUnavailableException` from the calls). A Kiln before 0.2.0-dev.32.35 reads the bundles as one more owner's data: kept
with the item and written back. Tested in `managed/tests/Kiln.Saves.Tests/ItemUidTests.cs`; not shown in a real game yet.

**Paid changes' intents (0.2.0-dev.32.35, kiln#248).** While a paid change's cost runs (`PaidChanges.Apply`:
[modding/item-costs.md](../modding/item-costs.md#pay-for-a-change-to-one-item)), its item carries one value of Kiln's own
owner `kiln:paid`, key = the request id (32 hex digits), JSON = what the change will do (`state` `pending`, the mod, the
cost's kind, item, amount and allowBreak, the changes as mod, key and JSON or null for a removal, a fingerprint). It is
written as `instances/kiln:paid` or `character-instances/<character key>/kiln:paid` and matched with the item's record. The
change closes it in the tick the cost settles; a load that rolls one forward ([Kiln's own bundles](#kilns-own-bundles))
leaves `state` `recovered` on the record until it attaches to its item. InstanceData's events never name `kiln:paid`.

**Slot numbers.** A record's `slot` is kiln.items' flat slot, kept as an opaque number unique in its holder. 0 to 255
are the numbers the game's own world and character saves use (Generic links only: 8 per Generic link before this one,
plus the index). 256 and up are slots the game's save does not number that way (equipment, currency, customization,
nested links: 256 + the link's position in the holder's link tree x 8 + index). Such a number means the same slot after
a rejoin only if the player's link tree comes back the same; that is not proven without a player.

### Bundle format (`format` 1)
```json
{ "format": 1, "scope": "instances/<mod>",
  "holders": [ {
    "holder": { "kind": "world", "template": "<guid>", "pos": [x, y, z], "mobile": false, "name": "<template name>" },
             // or { "kind": "character", "character": "<account hex>.<character id>" }
    "missed": 1,              // sessions the holder was not found (omitted: 0)
    "crowded": true,          // another entity of its template stood within the radius at the save (omitted: false)
    "aside": "<reason>",      // the holder itself was not certain: its records of then are set aside (each by its "state")
    "last": 3011,             // a player: the newest witness taken while in game
    "joins": 1,               // a player: joins counted (a join's witness id is 2147483648 + this count; when look-alikes
                              // sat in two of the character's links, in the loader's link order, it also carries
                              // 1073741824 + (16383 - count mod 16384) x 65536, which an earlier Kiln counting on cannot forge)
    "witness": { "3011": { "settled": true,   // nothing ran between this read and the game's (see rule 1 below)
                           "items": [ [flat slot, item, count, level, dur, durMax, fuel, fuelMax, dye, perksAvail, perksUnlocked, gem, gemLevel], ... ] } },
    "records": [ {
      "id": "<16 hex>",       // joins the parts of one item in several mods' bundles
      "slot": 3, "rec": [item, count, level, dur, durMax, fuel, fuelMax, dye, perksAvail, perksUnlocked, gem, gemLevel],
      "seen": 3011,           // the save whose fresh read placed it (the key of its witness)
      "state": "live",        // live (on its item at the save), waiting, aside
      "why": "<reason>", "since": 3011, "gone": true,
      "missed": 0,            // sessions it waited; above 0, a character's record has waited through a visit (see "Players")
      "alt": [ [2147483649, 10], [3010, 11] ],   // a player's: its slot at the other states the client may come back as (-1 not there, -3 not known, -4 neither it nor a look-alike in the player's own inventory, -2 the same as -3 from a Kiln before 0.2.0-dev.32.18; a state with no witness: its list was not read)
      "keys": { "<key>": <the value as JSON>, "kiln:carried:<key>": true },   // the second entry: a mark for a Kiln before 1.0.0, see "Scope per value"
      "carried": [ "<key>", ... ] } ] } ] }   // since 1.0.0: the keys whose value is Persist.Carried (omitted: all World)
```
A witness is the holder's whole list of item entities at that save (also those without data). Each mod's bundle carries
the holders and records of that mod; a reader joins records with the same id, slot, fields and `seen`. A witness written
as a bare list (an earlier writer of format 1) reads as not settled. When the snapshot staging replaces a witness,
an item not re-read as placed loses its observation for that generation; the new list never vouches for the first
staging's old slot. This also applies to a player's inventory read without fresh tagged items and to pending leave records.

### How the matching decides
The game keeps no id for an item. A saved record is a holder, a flat slot (see "Slot numbers" above), an
item id and the fingerprint of the save record: a stable part (item id, level, perks available and unlocked, gem item
and level, dye) and a volatile part (durability and fuel, compared as ratios within 0.002, because a load rebuilds them
from ratios). After a load or a join, per holder:

**The level** in the fingerprint is the base level (shown level minus unlocked perks), limited to the item's type range,
plus the unlocked perks. A save and a load can show different levels and still give the same fingerprint. Since
0.2.0-dev.33.41 Kiln asks the game's server registry when the type is missing from the item list. This includes the first
few seconds of a world, when Kiln matches chests. If neither source gives a usable range, Kiln keeps the level it reads.
A removed type or a changed range can still leave a record waiting.

The game also lowers newly loaded items to its item level cap (currently 55). A weapon upgraded from 55 to 57 comes
back at 55. Since 0.2.0-dev.33.41 Kiln compares the saved levels at the current world's cap. It keeps the original
fingerprints on disk so a higher cap can work too. If Kiln cannot read `itemLevelCap`, it warns and tries again on a
later match. Different levels stay distinct and a possible mix-up can leave data set aside. For a partly read player
inventory, an optional `blindCap` records which cap a check for look-alikes covered. Older readers ignore it.

Older versions could leave gear data waiting (`NoCandidate`) on every restart. An item that can still be identified
should get its data back at the next match. If several items could be the one that waited, the record is set aside for
`InstanceData.Claim`. Seen in chests on a dedicated server without players, not yet seen in a real game with players.

Every record needs its **witness**, the holder's list at the save that placed it. A record without one (saved before
any save could read its holder, for example an item a player got and left with before the next autosave) is set aside:
without it nobody knows whether a look-alike stood beside it. A player's other states may lack a list (see "Players"
below): a state whose list a save could not read, but in which it read the item, lets the record attach by rule 2 only;
one that read neither sets it aside (one saved so by a Kiln before 0.2.0-dev.32.18 gets one check first, see "Players").

1. **The holder is as it was saved, and as the loader made it.** Three things must hold, or rule 1 does not apply:
   - *between the save and the load:* the holder's list now equals the record's witness, every slot and every field;
     and for a world holder also the record was read at the save of the generation the world file vouches for (`Exact`
     or `Staged`). Both, because a world file edited offline with its header revision and time kept loads as `Exact`;
     its changed list shows. For a player the loaded data must also be `Exact`/`Staged` and the newest generation in the
     store (no newer committed or pending manifest). Otherwise the client's character file may be newer than Kiln's
     witnesses, so only rule 2 can attach. See "Players" below: every known state the character may come back as is compared;
   - *at the save:* that witness is **settled**: read at the snapshot staging, where no simulation step comes before the
     game's snapshot, or at a shutdown save. The first staging of a save is one step early, and a swap in that step is
     saved by the game but not by Kiln. One such read of a player's inventory becomes settled later: the game's own
     autosave or leave save reads it between two steps, and the shutdown save comes before the next step. Nothing ran in
     between, so that read is what the file holds. A save a mod asks for is read before its step runs and never counts;
   - *between the load and the match:* the holder's items are as the loader made them in this session. Entity ids come
     from one counter that only grows, and the loader makes a holder's items in one go, so the ids must ascend in
     flat-slot order (no two items changed places), form one run right after the holder's own id (nothing made later or
     brought in from elsewhere), and, when the generation's witness tells the loader's slots, fill exactly those slots
     (nothing moved or taken out). Measured in the lab (server 26430253, 17 holders with item entities: 14 storage
     chests and 3 stations, two restarts): every holder's item entities were one run of ids starting at the holder's own
     id + 1, ascending with the flat slot across links; items given in another order before the restart failed the
     check, as they should. Not measured: an NPC or animal that holds item entities, and a player's inventory (for a
     player the run has no anchor; a guided check logs the ids). Where the check fails, rule 1 does not apply.
     A player is checked link by link: the character loader makes the worn gear before the backpack (seen on a real
     client's join in dev.26), so the ids ascend within each link, the links' runs do not overlap, and together they
     form one run. Those checks alone would miss whole links that trade places, such as two links with one item each.
     The loader's order of the links shows that too: the worn links (0 and 1), then the backpack, then the links from 6
     up. Every join seen in player and lab logs has this order. It is not reverse engineered, and links 2 to 5 have not
     been seen with items. Where the ids of all the character's items rise in this order, no two of them traded places,
     and look-alikes in two links keep rule 1 like any others.

     Where the ids do not follow it (or an item sits in links 2 to 5), and for look-alikes of which one is in Kiln player
     storage, a look-alike that sits in two links turns rule 1 off for its own records; if look-alikes in two links of one
     zone differ in durability or fuel, for the whole join (a swap could make the inventory look like another saved
     state). The character's links are one zone; Kiln player storage is another, since every storage id is above every
     character id, and with the storage holders known each holder's links are one, their ids lying between that holder
     and the next. So two lamps with different fuel, one in the backpack and one in player storage, keep rule 1 for the
     rest of the inventory, twin rings included (0.2.0-dev.33.16; before, any differing durability or fuel failed the join).
     In the character's own zone the join fails only when one of the holder's saved states holds those look-alikes in
     another arrangement of the durability and fuel they have now (a swap could then make the inventory look like that
     state): a lit torch in a worn link and a spare in the backpack keep rule 1 for the rest too, unless a save had the
     spare worn and the lit one in the backpack. After a selective character reset the backpack and the links are also
     compared on their own. The log line of such a join names the look-alikes, their slots and which of these it was.

   Then a record goes to the item in its own slot if item id and stable fingerprint agree, twins included. Otherwise it
   waits.
2. **Otherwise** (an older generation, a character that comes back changed, a list that differs, an unsettled witness,
   items that changed since the load): a record goes to an item only if that item is the one item of the holder with
   its item id and stable fingerprint, no other record of the holder has that fingerprint, and its witness shows no
   look-alike of it at the save either. In its own slot that is `Exact`, elsewhere `Moved`.
3. **Not certain** (several candidates, several records, a look-alike gone since the save, no witness, an item that
   already has data of this session): every such record is set aside and reported (`InstanceDataLostEvent`,
   `Ambiguous`). It is kept, listed by `Parked` and `/instances`, and never attached automatically, also not in a later
   session (one exception: records an earlier Kiln set aside only for a state that was not read, see "Players" below).
   A mod that knows better puts it on an item with `InstanceData.Claim`, or drops it with `Discard` (an admin:
   `/instances claim` / `discard`). Both may be called from a handler of the item data events: Kiln delivers those
   when the matching or the save that raised them is finished, so a handler never meets a half-done match. A claim
   made from a handler of a save's own event (an item found gone while saving) is in the next save; in that one the
   record is still parked.
4. **No candidate:** the record waits (`InstanceDataParkedEvent`, `NoCandidate`). The sessions that left it waiting are
   counted (`SessionsMissed` of `InstanceData.Parked`, "missed" in `/instances`): its holder or its item was not found, or
   the holder's items could not be read. It keeps waiting until its item comes back, a mod claims or discards it, an admin
   does (`/instances claim` / `discard`), or the holder's cap pushes it out. Since 0.2.0-dev.33.16; before, it was dropped
   after 3 sessions (`Unmatched`).
5. **The holder:** a world holder is the one unclaimed entity of its template within 0.05 m (props) or 16 m (creatures,
   NPCs) of the saved position; two or more, or another one within the radius at the save: its records are set aside.
   That holder is then not looked for again, but it does not take later items with it (0.2.0-dev.33.16): an entity of
   its template that stands at its spot with items that carry data takes the entry over at the next save, and an item
   that leaves the game with it waits in it; either way the holder is looked for again, its new records attach by these
   rules, and the records set aside stay so. A save of an earlier Kiln that holds a second entry of the same spot beside
   the set-aside one loads as one entry whose set-aside records stay aside and whose others wait. A static holder
   re-evaluated for the old 0.5 m radius, or with records an earlier Kiln set aside checked once more, logs its outcome at
   Info.
   Holders not found yet are looked for during the whole session, 16 per tick (about a second) in turn, and at once when
   a mod touches an item in one. So a chest that streams in late is matched within a pass (200 waiting holders: about
   13 s), before players move its items about. A holder not found by the end of the first 10 minutes after a load (wall
   clock since 0.2.0-dev.33.16; before, 15000 steps, under 5 minutes on a server running faster than 25 steps a second)
   counts as missed for that session; found later, that is undone. kiln.log counts the holders not found apart from the
   ones set aside, which are not looked for. A player is found by `CharacterKey` once the inventory is
   initialized.

A record read at an older save but carried into a newer generation unread (its holder was away) is not vouched for by
that generation: it is matched by rules 2 to 4, or by its own witness.

**A build without snapshot staging** (`Saves.SnapshotStagingAvailable` false; kiln.log says so once at start): no
witness is settled except a shutdown save's, and a player's inventory that the game's own save read with no step before
the shutdown save. So identical items (twins) in the world cannot be told apart after a restart there. They are set aside;
an item without a look-alike still finds its record.

**What nobody can detect:** two items with equal fingerprints swapped while no Kiln was watching, with nothing else in
the holder changed; and an item removed while no Kiln was watching with a look-alike put in its place. Both look exactly
like nothing happened. There is one more, in the second between a character's load and the match: items moved to empty
slots without passing one another keep their ids in order. If the inventory then looks like another saved state, that
state's slots are used.

**Two identical items trade their data when they were swapped where Kiln did not see.** Two items with equal item id, level, perks, gem and dye, and the same durability and fuel, whose slots were swapped in another world, or anywhere Kiln did not see (a world file or a character file edited offline), come back by slot on the newest exact load, and the two items trade their data. Nothing reports it: no event, no log line, no `Parked` entry. It is the one case nobody can detect, because the holder looks exactly as it was saved.

### Gone items, players, mods
- **Destroyed** (trash, crafting, taken away) in a world holder that is still there: dropped at once (`Destroyed`).
- **Gone together with its world holder** (since 0.2.0-dev.32): a chest outside a base whose area unloads takes its items
  out of the game (the holder entity goes one step before its items), and so does a holder taken down with its items.
  Such an item is not destroyed: its record waits with the holder (`InstanceDataParkedEvent`, `HolderAway`), the
  all-session holder search finds the holder when its area loads again and the record attaches to its item there by the
  rules below (`InstanceDataRestoredEvent`). A holder not found keeps it waiting, sessions counted, until a mod or an
  admin claims or discards it (before 0.2.0-dev.33.16 a holder not found in 3 sessions dropped it, `Unmatched`). Before
  0.2.0-dev.32 these items were dropped as `Destroyed`. An item put in the holder after the last save read it, whose area
  unloads before the next save, has no witness: when the holder is back, its record is set aside, for `/instances claim`.
  That stays so: the holder entity goes one step before its items, so its list cannot be read any more when they go, and
  an older list, or one put together from the items Kiln follows (only those with data), cannot show a look-alike without
  data that stood beside the item then. (Chests in a base stay loaded on a dedicated server.)
- **Gone from a player's inventory:** not decided in that step. If the same visit of the character is still in game
  50 steps later, or its inventory was still there when the item went, it was destroyed. Both tests compare the
  character and its session stamp, not just the reusable player entity slot. Another character using the slot, or the
  same character rejoining it, is not evidence that the old visit stayed alive. If the player left, the record waits with the
  character (`PlayerLeft`) and comes back at the next join. A save in between keeps such a record, but it may only come
  back to an inventory that is as one of its saved states.
- **A read that places an item nowhere** (for one step at a leave the item entities outlive the player entity) changes
  nothing: the item keeps its last place, its holder and its newest observation. Staging keeps those items in their
  original character's scope, separate from any new visit using the same player entity slot; stale items never rebind it.
  The same holds, since 0.2.0-dev.32.18, for a player's item read in a holder without identity once the player entity
  has no inventory any more: an item in a bag the player wore then reads as in the bag's own inventory. Before, such an
  item's data was kept for the session only, so it was lost at that quit.
- **A leaving player** keeps its character: while an item stays in the same holder entity, a later lookup that finds no
  character (a record already reset) never replaces the one known.

### Players: which file comes back
A player leaves in one of three ways (`out/instances/t3/leave-order.md` of the dev.25 wave): from the menu (a leave save
while the player still counts as in game, its file sent and acknowledged, then the entities go), by a crash or a lost
connection (no leave save: the client keeps the file of the last save it received, up to 30 s old, or older if sends
failed), or with the server's shutdown. So a character may come back as any state the client got: the inventory it
joined with, or the inventory at a later save. Kiln reads every player's inventory at its join and at every save (with
data or not) and keeps, for the newest 5 of these states of the visit (the join and about two minutes of autosaves), where
each item was. A record carries its slot in each. At the next join the inventory is compared with all of them: the
states it equals must agree on the item's slot (then it attaches there, also from an older state), or all lack it (then
it waits). States that disagree, which happens when look-alikes were moved within those two minutes, set the record
aside.

**A record that waited through a visit** no longer trusts its slot when there is a look-alike. A character can come back
changed, for example from another world, so its records wait. While they wait nobody follows their items, and two
identical ones may trade places. A later inventory that looks like the old one then proves nothing. So such a record comes
back only if its item is the one item of its kind, no other record wants it, and no saved state shows a look-alike. A
visit in which Kiln could not read the inventory counts the same. Otherwise the record keeps waiting, or is set aside by
rule 3, for a mod's `Claim` or `/instances claim`.

**A save that could not read a player's inventory** is still a state the client may come back as, one whose list Kiln
does not know. Where that save read the item in the inventory (the item reads worked, the inventory's list did not), the
record keeps the item's slot in it with no witness: that file holds the item, so if the character came back with it the
one item of its kind is this one, and the record attaches by rule 2 (never by its slot, and twins are set aside). Where
the save read neither (`-3`), a look-alike may stand where the item was: set aside. Since 0.2.0-dev.32.18; before, every
record with such a state was set aside, and the state was written as `-2`.

**A save before the player's extra storage is restored** is such a state too: the storage comes back up to 15 seconds after
the join, and a new character's only after its first world save. Since 0.2.0-dev.33.29 that save still counts what is in the
player's own inventory: an item it read there keeps its slot, and for an item the player got later it notes that nothing
like it was there (`-4`), so the value stays on the item. Set aside are twins, a look-alike in that inventory (also one of
what the item became later, by a new level, gem or dye), and items in the extra storage. In 0.2.0-dev.33.26 to 33.28
every value on the player's items was set aside when they left within about five saves (returning players since
0.2.0-dev.33.11).

**A save after the player entity is gone is no state** (since 0.2.0-dev.32.18). Nothing is sent to a client whose player
entity was destroyed. kiln.players' list is a step old, so a save in the step of the teardown still finds the player
listed: Kiln now asks whether the entity still has an inventory, and adds no state when it has none. A world hosted
offline (single player) quit from its pause menu does not step any more: its leave save and its shutdown save run in the
same step, after the player entity went (a player's log, 2026-12-04: saves #225 "player left" and #227 "shutdown" both
at step 149740, `players: left` only after the world stopped). Before 0.2.0-dev.32.18 that shutdown save added a state
nobody read to every record of the character, and the next join set them all aside ("one of the states the character may
come back as was not read"): mod data on a single-player character's items was lost at every quit. A dedicated server
could do the same when a save fell between a crash leave and kiln.players' next scan.

**Records of such a state from before 0.2.0-dev.32.18** come back by themselves when that is certain. Two kinds get one
check by rule 2 at the character's next join: a player's record set aside with exactly that reason, and a player's record
saved by that Kiln with a state it did not read (`-2`) and matched for the first time (the data of the last session
before the update). It attaches when its item is the one item of the inventory with its item id and stable fingerprint,
no other record of the character wants it (for a record set aside: no other record of that fingerprint at all, waiting
or set aside; for one matched for the first time: none waiting, as in rule 2, so an old record set aside never costs a
newer one its item), no state Kiln read showed a look-alike of it (all of them count, since the state nobody read may be
the file), the record was not of an item gone at the save, and the item carries no data of this session yet
(`InstanceDataRestoredEvent`, `Exact` or `Moved`). Otherwise a record set aside stays aside without a new event, and one
matched for the first time is set aside (`InstanceDataLostEvent`, `Ambiguous`), each with a reason that tells the check
was made; neither is checked again: after that join the inventory can have changed in ways its old states cannot tell.
The trade-off, for a record set aside: its states are from before the quit that set it aside, so if the item was
destroyed or put away since and the character now holds exactly one look-alike without data, that one gets the value. A
mod or an admin can still `Claim` or `Discard` what stays aside.

When the inventory is as the loader made it and the loaded generation is the newest, the look-alike doubt looks only at
the states the client's file can be (those equal to the inventory now, and states read too early to settle); a
look-alike that left the inventory before the leave no longer sets the record aside.

**Identical items at a leave.** Where the snapshot staging reads the inventory again, that read is settled and identical
items come back by their slots. Where only the leave save reads it, it depends on the shutdown save. A world hosted
offline and quit from its pause menu does not step any more: its shutdown save follows with no step in between, so the
leave save's read is settled too. If a step ran in between, or no shutdown save came (a crash, a dropped connection), the
identical items are set aside, never swapped. A dedicated server's shutdown save is read last and is not affected.
What this rests on: the client's file is one of the newest 5 states (a connection dead for longer is timed out by the
server), and the client's file changes only when the server sends the character back, which it does at its world saves.
- **A mod that is not loaded:** its records are kept as JSON, unread, matched and moved with their item like any other,
  and dropped only with the item.
- **A mod's unload:** its live objects are written out as JSON and every reference to its types goes (keys included);
  a reload of the same mod id declares its keys again and reads the same data.
- **Hosted worlds:** the instance data closes and opens with the world, as the rest of the mod data.

### Carried values (`Persist.Carried`)
Since 1.0.0 a Carried value travels with the character from world to world: each world's save makes a snapshot of the
character's Carried values, the player's Kiln keeps it next to the character, and the next world takes it at the join.
`saves.instance_data.carried` says whether this process can (above). `InstanceData.CarriedStatus(player)` returns a
`CarriedItemStatus` (never-null `DisplayName` and `Reason`, `CanTravel`, `Pending`, `Revision`, `ParkedCount`): whether
the values on this player's items travel now, and why not (an older or vanilla client, imports off, a conflict kept
here, a server-held character, a snapshot over the connection's message limit, ...). It is per visit; the row is the
process's. A server-held visit reports zero personal revisions and kept offers. Its paid changes settle and
recover against the server's own items without marking the personal ledger.
- **Using.** While the row is unavailable, `Get`, `TryGet`, `Has`, `Set` and `Remove` of a Carried key throw
  `KilnUnavailableException("saves.instance_data.carried")` with its text (while the world's data is not open, every
  InstanceData call throws for `saves.instance_data`, as before). On an item in the inventory of a player
  whose visit is still being decided (the copy is on its way, up to 15 seconds after the join; after that the values here
  can be used, and a late copy can still replace them while nothing has changed them), they throw the same
  with a retry reason. `All` also waits for affected values, and live sync skips them until the decision.
  A player inventory needs a stable character key. On other holders and after the visit decision, a Carried value
  works as a World value does and stays on this world's save too.
- **A brand-new character** (never saved) has no join apply, so nothing records its join until the first world save
  that captures it. With no copy from the player, its visit sends nothing at first and takes part from that save on:
  that save already makes its snapshot, with the values set earlier in the session on items it picked up (a visit still
  being decided then: the next save). Until then `CarriedStatus` says `CanTravel` false, with that reason. kiln.items
  records such a join only for a login it watched from its start and whose join apply never ran; any other login without
  a join record sends nothing for the whole visit, with the same reason.
- **Scope per value.** Each value keeps its scope with it: a record's `"carried"` list names the keys whose value is
  Carried; a record without one (every record written before) is World. A Kiln before 1.0.0 leaves that list out when it
  saves the world but keeps every entry of `"keys"`, so each Carried value also has a mark there,
  `"kiln:carried:<key>": true`: with the list gone, the marks say which values are Carried. A mark is no value (no mod
  sees it), and no mod's key may start with `kiln:carried:`. The scope follows the value through saves,
  parking, claims, Build's journal and a mod's unload. A key declared again with the other kind (World against Carried)
  never reads the old bytes: `Get`, `TryGet` and `Set` throw `InvalidDataException`, the value stays as it was, and
  `Remove` is the mod's explicit choice. A paid change ([item-costs.md](item-costs.md)) sets or removes the calling
  mod's own Carried keys as Carried: its server-only journal keeps each change's scope through a crash and the load (a
  change journaled before 1.0.0 has none and stays World), and settles it once (never charged again after a replay).
  Nothing of the payment travels: no cost, receipt, intent, id or owner goes into a snapshot, and a change journaled in
  one world completes only in that world. Another mod's Carried key is refused (`ArgumentException`).
- **Pairing at both ends** (kiln.items, `items.storage.carried`, [player-storage RE](../../re/player-storage.md#carried-pairs)).
  At a capture: the saved record at each worn ordinal and main/extra position, the item entity it came from, and the
  record's hash. At a join: the item entity the game built from each record of the character it read. A pair is never
  inferred from a name, a slot or a look-alike; twins worn at two ordinals that the join cannot tell apart are marked
  ambiguous and get nothing. Kiln reads the player's physical inventory independently of extra storage and waits
  for it to initialize. It checks the stamped item and its holder again after import handlers return.
- **The snapshot** a world sends with the character: schema 1, the character, the world and save generation that
  made it, a revision, the ids it descends from, the inventory witness of the captured record, and the
  values sorted by place, each with the record's item id and hash. Its id is the SHA-256 of its canonical JSON. It is
  limited to 16 MiB (kiln.net's largest message) both on receipt and in the canonical form the world saves.
  Each value can take up to 64 KiB and names can have up to 200 characters. Kiln refuses the entire snapshot
  if it exceeds a limit, is damaged or unsorted, or belongs to another character. It preserves unknown schemas.
- **The ids it descends from** let a world recognise its own last snapshot behind a newer one. Kiln names up to 256,
  the most important first: the 160 that came with the copy this world took last (each move to another world puts one in
  front), then the last 64 of this world's own snapshots that a visit began with (the copy that came, and this world's
  last when that is another one), then its latest 32 saves. Playing on
  one world, however long or often, never pushes out the worlds before it. Kiln reads up to 4096 and carries the first
  ones on, so a later version can name more. What a full history no longer names is never taken for a descendant: the
  copy is kept as an offer instead. That can happen on a world left more than about 160 moves between worlds ago, on one
  that only took a copy and changed nothing more than 64 visits and moves ago (32 when every visit's last update was
  lost), and on one restored from a backup more than 32 changed saves old (fewer once the character has a long history
  and moved to another world since).
- **The visit rules.** No snapshot is never an empty snapshot. The same snapshot is nothing to do (the live values
  stay: they can be newer). A first visit takes one made with the inventory the join read. A world takes a newer
  snapshot only when it descends from the last one it took or made (A to B and back, or A to B to C and back). An
  older snapshot never rolls values back; the same revision with other contents, lost ancestry, or a character save
  that is not the snapshot's are kept for inspection and attach nothing. The ids decide before the revision does. A
  copy is a file on the player's machine, and any server they joined wrote it. So its revision can be the last number
  there is: the snapshot after that one has revision 1, and the worlds still take it as its descendant. The player's
  Kiln orders a world's updates of one visit the same way: one that names the other is the newer, so a late retry of
  the one before never replaces it. A complete
  empty snapshot removes the character's carried values. When the world accepts a complete snapshot, it sets aside any carried values
  still waiting for a missing item in that character's physical inventory. They remain available for inspection
  and cannot attach automatically to a later look-alike. World values and linked storage keep their usual matching.
- **Attaching.** An entry goes only to the item entity the join built at its own place, with the same item id and
  record hash, still in the player's inventory when the offer is decided; everything else is kept with its reason
  (`ParkedCount`). A failed capture never becomes an empty snapshot. Values of a mod that is not loaded are kept on the
  item unread and travel on with the next snapshot.

**Staging and publishing.** At each save, after the game captured its characters (kiln.items' captures-done staging),
each captured character's snapshot is made from the same settled values the save writes and staged into the
generation as the bundle `carried-items/<character key>` (mod `kiln-carried`). Unchanged values make no new snapshot.
A world with no bundle can accept a first visit. If the bundle exists but its record is missing or its ledger is
unreadable, Kiln preserves the bundle and skips imports and publication for that character. An empty bundle
keeps this protection across saves. The same protection covers a kept offer with a broken or duplicate id
or bytes that disagree with its stored hash. A valid snapshot with no entries still records an explicit removal.
A snapshot uses the exact serialized values in that staging. A failed or oversized value retains the prior snapshot.
Each staging of a save compares the values it writes with the prior snapshot, also on a visit or in a session without
carried pairs. When they differ, it marks the character's record, and only the new snapshot of the captures-done staging
clears the mark. So the mark is on disk whichever staging was the save's last: kiln.items turned its storage off, its
batch was refused, or the process ended in between. The next copy the player brings then is a dispute (see "First on disk"
below). kiln.log warns once, when the save's stagings end without a snapshot; after a process that ended in between, the
decision about the next copy names the mark. A save while the character's visit is not decided yet compares nothing for
it: no value of its items can change then. What the visit before changed, when the player was back before the save of
their leave, is found by the last check before a copy is taken (see "First on disk").
Publication requires both a durable staging and a successful world write for the same world session, generation and
save sequence, in either order. A replacement staging supersedes the previous capture. A save before a visit was
decided makes no snapshot for that character. A closed visit can receive its leave save for up to two minutes while
its connection lasts. A new visit never inherits the delivery. On hosted shutdown Kiln drains the final staging and
companion together within the writer's close deadline. The game's save format does not change.
The last update of a visit goes out when the leave save's world file is written, while the game closes the connection.
kiln.log says what happened to it: `snapshot <id> of the leave sent (try 1 of 6)`, then `snapshot <id> of the leave is
the player's copy now`. The second line needs the answer of the player's game before the connection is gone. Without it
the update may have arrived all the same: the player's own kiln.log names the snapshot it wrote. If it never arrives
(a crash, a lost connection), the player's copy is the one before, from the last save that reached them. This world
replaces it at the next visit.

**Delivery** (`kiln:carried-items` v1, the world and the player's Kiln over kiln.net):
1. At the join, the world sends a hello: the character, the visit's token, the format, its message limit and whether
   it takes carried data (the server's `importProgress` setting). It asks again every 3 seconds during the 15-second
   window until the answer is here: a message can get lost behind the traffic of a join. After the window it asks every
   30 seconds, at most 10 times ("A late answer" below).
2. The player's Kiln answers with its copy (`kiln/data/characters/items/<character>.json`), no copy (none yet:
   never an empty one), or why it keeps it back (another format, the world takes none, over the message limit, a newer
   schema). It never sends values to a world that takes none. Kiln hands the file read and validation to the
   save writer. A later tick replies only to the connection and visit that asked. The hello of another visit supersedes a
   pending reply; the same visit's hello again is answered again without turning updates off (once while a read is
   already waiting, and ignored once the world has answered, unless the hello says that it was sent after the window).
   A failed or withheld offer leaves updates disabled.
3. The world decides when its join pass matched the character and, where the visit has a progress offer to decide
   (imports on, the player's Kiln speaks the character channel), once that was decided. A visit is
   [character data](character-data.md)'s session of the player (one rule for a remote player and a hosted world's own),
   and its progress decision is the ordinary one (`CharacterImportingEvent`): a refused progress import refuses the
   visit's carried values too, in either order of the two offers, for the whole visit (an offer again, a retry or a mod's
   reload does not reopen it; the next visit decides again). A late progress offer newer than the world's copy takes
   nothing in and asks no mod, so with a handler it counts as none. Only an offer of the visit's own peer, character and token
   counts, once; one that does not read is refused whole and kept. The window is player storage's (`StorageOfferWindow`,
   15 seconds from the join): without an answer in it, or without the progress offer, nothing is taken or sent for now,
   and the values on the items here can be used. A client's copy is never proof of anything on the server: it is
   checked against this world's own ledger, the join's pairs and the live items.
   **A late answer** (a slow game, a lost message) is judged by the same rules as one in time, for the whole visit:
   - While nothing here has changed the character's carried values since this world's last snapshot, the copy is taken when it
     comes, with both import events. So the values on a player's items can appear up to about five minutes after the join: a
     mod that keeps its own copy of one reads it again at `CarriedItemsImportedEvent`.
   - When something here has changed them, both sides are kept: the copy as a kept offer here, and the player's own.
   - This world's own snapshot, or no copy at all, lets the visit take part from then on.
   - When the player's progress came late too and a mod has a `CharacterImportingEvent` handler, nothing is taken in this
     visit, since that mod was not asked. The next join decides.

   Until then a save makes no new snapshot of a character whose values are still the last snapshot's (or that carries
   nothing here): the player's copy would not descend from it. So a visit that never answered leaves nothing behind that
   stands in the way at the next join.
4. `CarriedItemsImportingEvent` (cancelable, server side; `Values` lists every value that would go on an item now, each a
   `CarriedItemValue`: `Item`, `Mod`, `Key`, `Json`, a never-null `DisplayName`; `Reason` says why) comes
   before anything is applied: a mod that cancels it refuses the whole offer, which is kept here, and the player's copy
   stays as it is. `CarriedItemsImportedEvent` lists what was applied and how many values were kept.
   Each listener sees the same read-only list of values. The visit is still being decided while `CarriedItemsImportingEvent`
   runs, for a late copy too: a Carried value of the player's items can't be read or written then (the same retry reason).
5. The world tells the player its verdict, and while the visit takes part sends every published snapshot as an
   update. The player's Kiln hands it to Kiln.Saves' writer, off the tick: the writer reads it and checks it (character,
   visit, id), and writes it atomically through to the disk the way character data's file is written (the copy before
   as `.prev`, an unreadable file moved aside, never lost; the newest of several waiting is written once). The tick
   acknowledges only a write that landed, and only to the visit it came for: one that failed, did not read, or landed
   after that visit ended is not acknowledged, and the file before stays. An update not acknowledged goes again, the
   same id and bytes, every 5 seconds up to 6 times, and again at the next publish.
   A delayed retry cannot displace a newer update waiting for the writer or roll back a newer write from the
   same visit. When two updates of that visit name the same revision, the first waiting one stays in the queue.
   A new visit checks any pending update and the file before offering it. The player uses a valid older copy if
   the current one is damaged. If neither copy is readable or the disk is temporarily inaccessible, the player
   withholds the offer and takes no updates. The save writer retries transient file errors during replacement,
   including at hosted shutdown. A newer format in either file stops replacement, even when the new format
   exceeds this reader's nesting limit. A file larger than the codec can inspect also stays in place.

A visit takes part only when this world's lineage replaces the player's copy: the copy was taken, was the same, was
older, was missing, or was made on another character save. A conflicting lineage, a mod's veto, imports off, a copy
kept back, a client without the channel (no Kiln, or one before 1.0.0: it is sent nothing) or no answer at all leaves the
player's copy untouched. A hosted world's own player uses the same writer without the channel. The visit
stays pending during its read, for the window at most. A read that ends after it is dropped, and the copy is read again as a
remote player is asked again. If the writer falls back to inline
operation, the calling thread also pays the file and validation cost.

A message is never larger than kiln.net carries on the channel: the smaller of the world's and the player's limit
(`maxMessageBytes` in each side's network settings, 256 KB by default, at most 16 MB). A copy over it stays with the
player (its offer says why); a snapshot over it stays on the world, and `CarriedStatus` says so until one fits.

**Kept offers.** An offer this world does not take (a conflicting lineage, an older copy, a mod's veto, values this
world changed after the character's last snapshot) is kept here, and the player's copy stays theirs:
- **Where.** Its values become set-aside records of that character (the parked records of instance data: one per item
  place, `Aside`, a reason naming the offer), so `/instances`, `InstanceData.Parked`, `Claim` and `Discard` show and
  resolve them. An offer that does not read as carried values is kept as its exact bytes under its id (16 hex
  characters), listed by `/instances`. A disputed empty snapshot is kept this way too. The same offer again is kept
  once. Identical offers retained separately in older saves have individual discard ids.
  Each new set-aside record posts `InstanceDataParkedEvent` for its affected mods after the decision.
- **First on disk.** While a kept offer is not yet in a generation on disk, nothing replaces the player's copy; a later
  arrival never resolves an older offer: only its claim or discard does. A value this world changed after the
  character's last snapshot while the character was away (a paid change settled or recovered then) marks the record, and
  so does every save that wrote newer values and made no snapshot of them, whatever the reason (carried pairs refused or
  off on this build, kiln.items' storage off, no capture of the character, a process that ended in mid-save, a value that
  cannot be written, values over the message limit, a kept offer whose records are damaged). The player's next copy is kept,
  not taken over them, until this world's next snapshot of the character. Without a change nothing is marked.
  Before a copy is taken, the values on the items it goes to are compared with the last snapshot once more. One that no
  snapshot of this world holds is never replaced, marked or not (a character that the account had no room for here has no
  record to mark). Nor is a value of the last snapshot that this world no longer has brought back: it was removed here.
  A value of the last snapshot counts as still here only on the item that snapshot was made of: the record keeps, for each
  place of its last snapshot, the Kiln record of that item (the items a snapshot made here read, or a taken copy's values
  went onto). That item can be one of the join's items, wherever it is now (the player can have dropped it since the
  join, or it was destroyed just before and waits 50 steps in case the player was leaving), or its record of the inventory
  that waits for it or was set aside. The same item type with the same value on any other item is another item and never
  hides a removal: in extra storage, picked up since the join, a record of an item that came after the snapshot, one set
  aside when an earlier copy was taken, or a value a mod moved onto another item of the same kind. An item keeps its Kiln
  record while it lives, also when a mod removes its last value and sets one again. The marks count the same way. A
  join's item destroyed earlier, after the join and before the decision, counts as gone: the copy is kept, as for a
  dispute. A record kept by a build before this rule knows no such items: its next copy is kept, once.
- **Claim.** A kept value goes only onto an item of the record's type in that character's inventory, under the rules
  of its visit: imports on, not a server-held character, a visit decided and not refused by the progress decision, the
  key still declared Carried by a loaded mod and allowed on that item, and `CarriedItemsImportingEvent` not
  canceled (a claim is an import). The declaration must remain active through the callback.
  Only the declaring mod can resolve its part through the mod API. Kiln stores the JSON without running a mod's converter. `InstanceData.Parked` reads a copy only for a matching
  declaration. Claiming or discarding one mod's part leaves the others parked. `/instances claim` and
  `/instances discard` of a kept offer's record need a reason after the command; an opaque offer is only discarded, by
  its id with a reason. A claimed value is Carried again and travels with the next snapshot.
- **What a claim or discard means in the other world.** Claim: the offered values win. Discard: this world's values
  win. Both also count in the world the offer came from. Once every record of the offer is claimed or discarded, this
  world's next snapshot of the character descends from the offered one too, and the player takes it along. A world
  whose last snapshot is still the offered one then takes these values at the character's next visit (none, when this
  world has none: a discard then removes the offered ones there too). A world that was played on since keeps its own
  and shows a new offer, so nothing made there is lost. While one record is open, another mod's included, nothing
  changes elsewhere. The player can bring the offered copy again (the decision was made while they were away): it is
  not kept a second time, and the next save replaces it. An offer that did not read never counts elsewhere, since
  nobody saw what it held. Worlds further back, which the offered snapshot itself descends from, are not told: their
  next visit can show an offer once more. The replies of `/instances claim` and `/instances discard` say which of these
  it is. The decision is in the same save as its record: a crash before that save leaves the offer open in both worlds.
  A save that makes no snapshot keeps the decision for the next one that does.
- **The two fields for it.** In the world's record of the character (`carried-items/`, format 1), a kept offer has
  `snapshot`, the id of the snapshot it is, and the ledger has `settled`, a list of `{ "id", "revision" }` of the
  offers claimed or discarded here, newest first, at most 64 (revision 0: the offered one was the last number there
  is). Both are optional. One that is missing or does not read
  leaves its offer and the rest of the record as they are, and joins nothing. When the list is full the oldest entry
  goes: that copy is an offer again if it ever comes back, and is never taken silently.
- **Storage bound.** Kiln retains up to four unresolved offers across an account's characters. At the channel
  ceiling they can represent 64 MiB of input before JSON and record overhead. Per holder and mod the archive can
  hold up to 256 separate item records. These are accounted separately from the ordinary 256 so a dispute cannot
  evict live data. If the next offer would exceed either bound, Kiln refuses the whole offer, logs why and leaves
  the player's copy and existing records intact. Resolving an offer makes room. Kept offers survive a restart.
  New character records follow the existing `maxCharactersPerAccount` setting. Lowering it leaves existing records usable.
- **This world's own snapshots.** A snapshot this world took or made itself can come back: the last update before the
  player left never arrived, or the character played on a world without Kiln. The values here are the same or later, so
  they stay and the next save updates the player's copy. Kiln keeps such a snapshot only while no other offer of the account
  waits, so it never takes the room of an offer from another world. A visit without carried pairs, which takes nothing,
  follows the same rule.

Privacy, before anyone relies on it: a Carried value has to leave the server. It is stored on the carrier's machine,
readable and editable there, whatever `Sync` says (Sync is the live view only), and the next world takes it from that
machine, subject to its own import rules. It is for progress a player may keep, never for secrets, ownership or
currency. Server-held characters keep carried values on their server, and Kiln never sends ordinary keys.

Not proven yet: no lab or game run has carried a value between two real worlds. The A to B to A round trip runs in unit
tests through the production save, staging, publishing, channel messages (encoded and decoded) and the companion file,
with kiln.items' carried pairs from the test kit's fake.

### Caps and cleanup
- At most 256 records per holder per mod (on an item, waiting and set aside together). Over that, the oldest waiting or
  set-aside records go first (`Capped`), never a kept carried offer's (since 1.0.0; [kept offers](#carried-values-persistcarried)).
- 64 KB per value as JSON, checked at `Set` (`ArgumentException`). A live object that grows past it is not written in
  that state: its last form that fit is saved, logged once per item and key, shown by `/instances`.
- A holder or an item never found: its records are kept, their missed sessions counted (`/instances` shows them), and
  never dropped for that (since 0.2.0-dev.33.16; before, after 3 sessions, `Unmatched`). `/instances discard <record>` or
  `InstanceData.Discard` drops one. A session without kiln.items' item instances does not count for a holder in the world,
  nor does a session in which holder search could not answer; its records ride into the next generation unchanged. For a
  character that was saved in such a session it does count (see "A record that waited through a visit").

### On players' games (dev.27)
A value stays on the server unless its key says who may see it. Then Kiln sends it to those players' games, where the
mod's client side reads it: a tooltip line, an icon, a glow on a sword that carries a rolled bonus.

```csharp
public sealed class Notches { public int Count { get; set; } }

public sealed class Swords : Mod   // kiln.mod.json: "side": "both"
{
    // the same line runs on the server and in the player's game
    private static readonly InstanceKey<Notches> NotchesKey =
        InstanceData.Key<Notches>("notches", new InstanceKeyOptions { Sync = InstanceSync.Holder });

    // server: as before
    public void Notch(ItemInstanceRef sword) => sword.Get(NotchesKey).Count++;

    // client: the server's copy, when it arrives or changes
    [Subscribe]
    private void OnSynced(InstanceDataSyncedEvent e)
    {
        if (e.Mod != Context.Info.Id || e.Change != InstanceSyncChange.Set) return;
        if (e.Item.TryGet(NotchesKey, out var n)) Hud.Toast($"{n.Count} notch(es) on the item in slot {e.Item.FlatSlot}");
    }

    // client: at any time, on any thread (a UI frame)
    private int NotchesOf(EntityId item) => InstanceData.Synced(item, NotchesKey)?.Count ?? 0;
}
```

| `Sync` | Who gets the value |
|---|---|
| `None` (default) | nobody: it stays on the server |
| `Holder` | the player whose inventory holds the item (backpack, action bar, worn). An item in a chest is nobody's |
| `Nearby` | the holder, and every player within `NearbyRadius` metres (1 to 256, default 32) of the item's holder: another player, a chest, a station, an NPC. "Of the holder" is where it stands now, read from the game at every pass (an NPC that walks takes its range with it); a holder whose position cannot be read is near nobody |

- **Who is never sent anything:** a player the key does not name; a player without Kiln; a player whose Kiln has no
  mod that reads synced values (the channel opens in a game when a mod there declares a key with `Sync` or calls
  `InstanceData.Synced`, and the server sends only to games that have it; so declare the key, or call `Synced()` once,
  when the mod loads). An older Kiln has no such channel. None of them sees a difference: the channel is not required,
  nothing else about the join changes, and nothing is ever written into the game's own item data.
- **Kept current.** About four times a second the server works out what each player may see now, compares it with what
  it sent that player, and sends the difference. One rule covers everything: `Set`, an edit of a live object without
  `Set`, `Remove`, a move to another slot, a gift to another player (gone for one, there for the other), a chest
  (gone, unless the key is `Nearby`), a destroyed item, a claimed record, a player walking into or out of range, a mod
  that unloads (its keys go, so its values go from players' games). A player who joins, or joins again, gets the whole
  set, starting with a reset of what the game held. Values of a mod that is not loaded on the server are sent to
  nobody: its key is what says who may see them. The passes run on the server's steps: while the server does not step
  (an autosave on a loaded machine has held it for nine seconds), nothing goes, and the difference goes at the first
  pass after.
- **Nothing lost on the way.** kiln.net can take an update and drop it later (a frame it cannot hand to the game within
  two seconds), so an update counts only once the player's game acknowledges it. Every update names the one before it;
  a game takes an update only right after the one it names, and otherwise tells the server it lost one. The server then
  starts that game over (a reset with the whole set); an update that is not acknowledged within ten seconds does the
  same. So a lost value, removal or reset is made good within about a second when another update follows it, and within
  ten seconds when none does.
- **A game cannot make the server send more.** The client is another machine and may be hostile. A game's first start
  over comes at once; each further one waits twice as long after the one before (2, 4, 8 ... seconds, at most 64), and
  each 30 seconds without trouble (every update acknowledged, no loss, no timeout) halve the wait again. One game is sent
  at most 256 KiB a second on average (one 96 KB update as the burst) and one update per pass, so a game that reports a
  loss every second gets the whole set at a falling rate, not every second. An acknowledgement of an update the server
  is not waiting for, and a loss before the game's last reset, change nothing.
- **Removals do not wait behind eight.** At most eight updates wait for their acknowledgement; while eight wait, the game
  gets no new value, but what it may no longer see (a gone item, a removed value) still goes, up to sixteen updates
  under way in all.
- **What the protocol leaves.** A game that acknowledges nothing at all (sixteen under way) gets nothing, a removal
  included, until the ten-second recovery starts it over (and then at its backed-off rate). A game whose connection id
  and player entity id are both reused within one pass (a quarter of a second) is not told apart from the one before:
  its first update does not follow what it holds, it reports the loss, and the ten-second recovery starts it over. Update
  numbers are compared as 32-bit sequence numbers: a game more than 2^31 updates behind would be misread (at four
  updates a second, after 17 years).
- **The client's copies** are read-only. `SyncedItem.Entity` is the item entity's id **on the server**, `Holder` the
  holder's, `FlatSlot` the slot as Kiln.Items numbers it there (0 to 255: backpack and action bar, 8 per page; 256 and
  up: worn gear and the other links), `Item` the item type, `Own` whether this game's player holds it. That the game's
  client uses the same id for the item entity is proven for the items of the local player and of the open container (a
  storage chest, the chest-style transfer screen, a factory station) and for nothing else: a joined client keeps every
  replicated id (`docs/re/network.md`, GitHub issue 121). For those items Kiln's UI gives the id as
  `VisibleSlot.ServerEntity` and, to a provider added with `Ui.Tooltip.AddInstanceLines`, `AddInstanceValues` or
  `Ui.Values.InstanceItemBar`, `UiItemView.ServerEntity` (`InstanceData.Synced(item.ServerEntity)`). For anything else (another player's gear, a vendor, loot, an item the UI did
  not draw) the design's open point O3 stays (a crash dump showed equal ids): find "the item in my slot" by `Own` and
  `FlatSlot`, never by an entity id read on the client and compared by number.
- **In a hosted game** the host's own game is a connection like any other: its copies arrive over the game's
  transport, and `InstanceDataSyncedEvent` is posted on the server thread (the tick thread there) a step later.
- **`Persist.Session` keys sync too**; they are still never saved.

**Limits, and what happens above them.**

| Limit | Value | Above it |
|---|---|---|
| one value | 64 KB as JSON, the store's cap | `Set` throws `ArgumentException`; a live object that grew past it is sent (and saved) in its last form that fit |
| one update to one player | 96 KB encoded (everything in it: values, removals, gone items, headers), 512 items, 256 values per item | the rest follows in the next updates, a quarter of a second apart: nothing is dropped, a long list of gone items or of removed keys included |
| bytes to one player's game | 256 KiB a second on average, one 96 KB update as the burst | what is over waits for the next passes. A player holding 1 MB of synced values has all of it after about 4 seconds |
| start overs of one game | the first at once, then 2, 4, 8 ... up to 64 seconds apart; 30 calm seconds halve the wait again | a reported loss waits for its turn; the game takes nothing but the reset meanwhile |
| a value against the server's `network.json` `maxMessageBytes` (default 256 KiB) | one update with that value alone (the value, its mod id and key name, and the update's headers) must fit in `maxMessageBytes` | a server whose operator lowered the limit below a value's size never sends that value (warned once per item and key in kiln.log), and takes an older copy of it off the game; the others go |
| a client's copies | 4,096 items | the server sends no more than that to one game, the player's own items first; an item that waits goes out as soon as one of the game's leaves. A client also leaves out what goes over it (warned once in its kiln.log), which a Kiln server never sends |
| updates waiting for a game's acknowledgement | 8, and up to 16 for removals | the game gets no new value until one is acknowledged, removals still go; ten seconds without, it starts over |
| what a client accepts in one update | version 1, 4,096 items, 65,536 gone ids, 256 values per item, 64 KB per value, mod id 128 bytes, key 800 bytes | the whole update is dropped as malformed (counted as a decode error of the channel) |

**Wire** (channel `kiln:instance` v1, not required; integers little-endian, strings and counts as in
[network.md](../network.md)): message 0, server to client: `u8 version = 1`, `bool reset`, `u32 seq` (the update's
number, unique on the server, never 0), `u32 prev` (the number of the update sent to this game before it; 0 on a reset),
`gone: [u32 item entity]`, `items: [u32 entity, u32 item type, u32 holder, varint flat slot, values: [str mod, str key,
bool has, str JSON if has]]` (a value without JSON is a removal). Message 1, client to server, taken from lab peers only
(`tools/nettest`): `u32 as, bool hasAt, 3 x f64 at`: the holder entity the peer stands for and where it stands.
Message 2, client to server: `u32 seq, bool lost`: the game took update `seq` (and so every one before it), or, with
`lost`, it took `seq` last and then got one that does not follow it. The server ignores an acknowledgement of an update
it is not waiting for, and a loss before the game's last reset. (`seq`, `prev` and message 2 were added before v1 shipped,
after the dev.27 review.)

**What is proven where.** The passes, the limits and the client's store are proven offline with the real store and a
fake game (`InstanceSyncTests`, 43 tests: every update goes through the real encoder and decoder into a real client
store per player, and the acknowledgements come back the same way; they include an NPC that walks away, updates the
network took and lost, 2,048 items gone and 59 long key names removed at once over an 8 KB channel, 4,097 items for a
game that keeps 4,096, a game that acknowledges nothing, acknowledgements a hostile game makes up, a game that reports a
loss every second for 130 seconds (started over 1, 2, 4 ... 64 s apart, and within a second for an honest loss after
calm minutes), the byte budget per game, and a removal behind eight unacknowledged updates). The channel is
proven on a lab server (a copy of a real world, no player, server 26430253) with fake clients on kiln.net's lab
transport (`mods/tests/instance-sync-test`, `syncnet.py`, 49 checks and 8 after a restart, all passing on 2026-11-12):
lab peers stand for the holders of two chests and for a player near them. The holder got a value
115 to 170 ms after `Set`, with the item's type, holder and flat slot as the server reads them; an edit without `Set`
arrived; the key without `Sync` never did; the other chest's holder and a player far away got nothing; a player 3 m from
the chest got the `Nearby` value and no `Holder` value, lost it when walking out of range and got it again when
walking back; `Items.Move` took the copy from one holder's game to the other's; a removal arrived as a removal, a
destroyed item as gone; three 40 KB values arrived whole in two updates (80,140 and 40,076 bytes); a later connection
got the whole set after a reset; a Kiln client without the channel and a client without Kiln got nothing. A stand-in
NPC (a player-template entity) carrying a sword was moved 60 m (`Teleport.To`) with the sword in the same slot: the game
3 m from its old place lost the `Nearby` copy 131 ms later and a game beside its new place got it. An update the peer
dropped on purpose was noticed by the next one, and the server started that game over with the whole set 269 ms later;
a peer that acknowledged nothing got 8 updates and then no new value, but a removal still reached it 84 ms later, and
the server started it over ten seconds after the oldest one; a peer that reported a loss every second for 16 seconds was
started over at 1.0, 3.0, 7.0 and 15.1 s, each time with the whole set. After a stop
and a start the two swords had their values again and the holder's game got them in its first updates, with nothing
set in that boot. A lab has no player with an inventory, so **a real player's inventory and a real game showing a value
wait for the guided checks** `instances.synced`, `instances.synced-moves`, `instances.synced-rejoin` and
`instances.synced-nearby` of the same mod ([modding/inventory.md](../modding/inventory.md)), which have not run.

### `/instances [player|entity]`
Admin only, owned by "kiln" (node `kiln.command.instances`). Per mod: what is attached (item, holder, slot, keys), what
waits and what is set aside (holder, slot, item, reason, sessions missed), and values that did not fit. A player name
or an entity id (a holder or an item) narrows it. A record's item shows its name next to its id when Kiln knows it
(`item 0x9f5a3ad0 (Iron Boots)`), else the id alone. A mistyped command answers with the whole usage
(`/instances [player|entity] | claim <record> <player|holder entity> <flat slot> [reason] | discard <record|kept offer> [reason]`);
a first argument of 16 hex characters (a record id with `claim` left out) adds `did you mean: /instances claim <record> ...?`,
and a record id that is no parked record's says that record ids are 16 hex characters and `/instances` lists them
(0.2.0-dev.33.16). Since 1.0.0 the listing of a character (no argument, or that player) ends with the carried offers
kept for it, and a claim or discard of a kept offer's record needs a reason after the command (the log records it, with
the admin; [kept offers](#carried-values-persistcarried)). An offer that does not read is discarded by its own id.
Without an argument, once a key with `Sync` was declared, a last line
says what goes to players' games (games served, updates, values and bytes sent, updates acknowledged, start-overs after a loss). Kiln.Saves registers it late-bound, by name, when Kiln.Chat is loaded
(the first key's declaration, or the first service tick); a mod that only stores data does not load the chat library.

## The Gate's records (0.2.0-dev.32)

The Gate's instance registries ([gate.md](gate.md): one creature's health, a player's level, the world's time) keep
what mods did to live values with the world: a hold (pin, min, max, range) and a once write whose revert is still possible.
Nothing else: a value no mod wrote or holds is the game's, and the game saves it. Definitions (registries of items,
recipes, ...) are not saved; mods author them again at every start.

- **Where:** one bundle per instance registry, scope `gate/<registry>`, in the same generations as every mod's data, so a
  world file of revision R always pairs with the Gate records of R (the crash rule above holds unchanged).
- **Format 1:**

```json
{ "format": 1, "registry": "creatureState", "schema": "0.1.0", "kiln": "0.2.0-dev.32",
  "records": [ {
    "key": "t:6a1f...@1024.5,88.0,-310.2",        // the persistent key (below)
    "field": 7, "name": "attributes.stamina",      // the field's ids.lock id and the name it had
    "owner": "my-mod", "generation": 1,
    "kind": "hold", "hold": "min", "lo": 50.0, "cadence": "step",
    "removal": "revert", "base": 120.0, "last": 120.0, "since": 3011,
    "game": { "count": 14, "last": 31.0, "step": 90122 },
    "missed": 1, "parked": "unmatched" } ] }      // only on a record that was not applied at its last load
```

  `"released": true` (only when true) marks a once record a hold left when it ended while its key was away
  ([gate.md](gate.md), removal): at a load it is removed as in 4 below, whatever its mod's state, never adopted.
  Values keep their type: `50` is an integer, `50.0` a float, `true` a bool, `{"time": s}` a time, a list field's value
  a JSON array. Members a newer Kiln of format 1 wrote and this one does not know are written back unchanged; a bundle of
  a newer format (or one that does not read) is kept as it is and written back, and this build's records of that registry
  go beside it (`gate/<registry>~1`).
- **Keys:** only identities kiln.saves already matches, never a guess. A creature or another world entity: its template
  and position at the save (`t:<template>@x,y,z`), carried by a Kiln service attachment of the strict EntityData scope
  `kiln:gate`, so it is matched after a restart exactly as Kiln.World's transform scales are (one candidate in the
  radius, else it waits; two candidates: never applied). A player's entity or a character: `c:<character key>`. The world:
  `world`. A pet: `pet:<id>`. An item: its instance record, `i:<record id>` (the item's instance data record, which
  carries Kiln's mark, above): found again with its item (holder, slot, fingerprint); a record that waits for its item
  waits (a player's while the player is not in game: never a miss), one set aside is never applied, none counts as a load
  without a match. Within a session the same holds: a player who leaves takes the item entities along, and while the
  item's record waits for the character (or its going is still being decided: destroyed, or the player leaving) Kiln.Saves
  tells the Gate the item's key is away, so its holds stay armed and every save keeps them under the record; when the
  record is matched to the item's new entity at the player's return, the Gate moves them there (the mods' hold handles
  keep working). An item in a chest whose area unloads is away the same way (its record waits with the chest, below), and
  its holds hold it again when the area loads. A destroyed item's holds are dropped once that is decided. Known limit: a
  hold set since the last save on an item no mod keeps instance data on is lost when its player's game crashes or loses
  its connection (a leave from the menu saves first). An inventory's holder: `h:` and a world entity's place (`h:t:<template>@x,y,z`, the same `kiln:gate`
  attachment) or a player's character (`h:c:<character key>`). A key this build cannot match is kept and never applied; a
  key kind a binder persists itself is matched by that binder.
- **Migration:** fields map by their ids.lock id (a renamed field comes back under its new name); a retired or unknown id,
  or a value whose type no longer fits, is parked, never applied.
- **At a world's load, per record:**
  1. its key matches nothing (the creature is gone or not streamed in yet, the match is uncertain): it waits and is asked
     again about once a second; one not found within 10 minutes counts as a load without a match (found later, that is
     undone). It is kept in the saves meanwhile; **after 3 loads without a match it is dropped** (reported). A character
     not in game is not a miss: its records wait for its next join;
  2. its mod is loaded (not for a `released` record: that one goes as in 4): a hold is re-armed under the mod's owner, a
     once record is the field's journal again (a later removal can still revert it). A value no game save holds (its
     binder keeps it: `KILN_GATE_F_RESTORE`, e.g. a taming refund) is also written back. A list field's record carries
     the list before the mod's first op and after its last;
  3. its mod is installed but did not load (failed, faulted, waiting, switched off by `mods.hosted`): **set aside for the
     session, never reverted** (owner answer Q2); re-armed if the mod loads later in the session; kept in the saves;
  4. its mod is not installed (or has a `.disabled` file): removed: revert (the value before the mod, compare-before-write
     against what Kiln last wrote; a list compared as JSON) or keep (the mod's flag), at the next Gate turn; the record
     goes and the report says what happened (`gate.removed[]`: reverted, kept, drifted). A key that names nothing now
     for the field's binder (a character not in game) waits for it, never a miss, and is reverted then. A `keep` record
     of a field whose value lives only in Kiln (`KILN_GATE_F_RESTORE`, no game save behind it, e.g. a held taming refund)
     is set aside instead (`owner_missing`, never a miss, written back unchanged in the saves, logged once at the start)
     and comes back when its mod returns; a `released` record is still removed.
  A hosted loader's package (`emf:<mod>`) or a Kiln service is never taken for uninstalled unless its host says so.
- **A server stop:** the mods unload before the game's final save. That unload ends the session for the Gate, it does not
  remove the mods: nothing is reverted, holds stay armed, and the final save keeps every record, which the next start
  re-arms (or removes, for a mod uninstalled in between).
- **Without the Gate core** (an older core, or a kiln.saves without `gate_table`): the bundles are kept as they were
  loaded and written back unchanged; nothing is lost.
- **Report:** `Kiln.Saves` logs each load (`gate: saved records of generation R: ...`); the core's report and
  `registry.json` list parked and removed records.
- **The native half** is the core's (native/core/src/services/gate_save.cpp, Kiln-internal table
  `kiln.internal.gate.records`), which kiln.saves hands Kiln.Saves through `gate_table` (below). Tested:
  `native/core/tests/test-gate-save.sh` (format, migration, the load rules over a fake core, the table, the adapter on
  the core's frozen seams) and `managed/tests/Kiln.Saves.Tests/GateRecordsTests.cs` (the bundles in the real store's
  generations, a restart, keys after a restart, mod states). Not shown in a real game yet.

## Kiln's own bundles

Kiln services keep a few documents of their own in the world's generations, under scopes no mod can name
(`service/<service>/...`), staged, committed and loaded with every mod's data, so a world file of revision R pairs with
them as it does with the mods' bundles.

**Item cost receipts: `service/kiln.item_costs/world`** (0.2.0-dev.32.35, kiln#248; [item-costs.md](item-costs.md#one-request-id-one-debit)).
Two keys:

```json
{ "format": 1, "scope": "service/kiln.item_costs/world",
  "keys": {
    "receipts": { "format": 1, "kiln": "0.2.0-dev.32.35", "settled": true,
                  "ids": "<base64: 32 bytes per request id: id lo, id hi, fingerprint (8 each), state, kind (4 each), little-endian>",
                  "receipts": [ { "request": "<guid>", "state": "committed", "kind": 1, "item": 43981, "requested": 2,
                                  "taken": 2, "disposition": 0, "refusal": 0, "reason": "", "ticket": 100, "world": 5,
                                  "step": 42, "cost": { "kind": 1, "holder": 2501, "slot": 0, "item": 43981, "expected": 30,
                                  "itemEntity": 0, "itemStamp": 0, "amount": 2, "allowBreak": 0, "session": 0, "world": 5 },
                                  "selection": { "owner": 2501, "ownerSerial": 0, "slot": 0, "item": 43981, "count": 30 },
                                  "paid": { "returned": 0, "closed": false, "noRefund": "<why, when a load could not prove it>" } } ] },
    "paid": { "format": 1, "results": [ { "request": "<guid>", "state": 1, "refusal": 0, "reason": null,
                                          "mod": "my-mod", "item": 1510801409, "keys": [ "my-mod:rune" ], "fp": "<hex>" } ] } } }
```

- `receipts`: ItemCosts' receipts of this world (the newest 4,096, restored ones included; a cost still waiting is
  `"state": "queued"`) and every request id kiln.item_costs keeps for the world. `settled`: the staging was the game's
  snapshot staging or a shutdown save's, after the simulation step: a cost still waiting there never ran in that world
  file. `paid` on a paid take or wear says what refunds gave back, and `noRefund` (written once a load could not prove
  the debit: a player paid it, or the data was older than its world file) keeps it from ever being refunded by Kiln.
- `paid`: the outcomes of `PaidChanges` (the newest 4,096): `state` is `PaidChangeState`, `refusal` `PaidChangeRefusal`.
- At a load whose data is the world file's own (`Exact`, `Staged`), a committed receipt paid from a holder that is no player
  proves its debit; a paid change left `pending` in an item's record is then rolled forward. Anything else is `Uncertain` or
  `Refused` ([modding/item-costs.md "Across a restart"](../modding/item-costs.md#across-a-restart)). An `Uncertain` one is
  the asking mod's to settle: Kiln neither makes its change nor refunds it, and lists it in `PaidChanges.Recovered()` and a
  `PaidChangeRecoveredEvent` ([An uncertain paid change](../modding/item-costs.md#an-uncertain-paid-change-your-mod-decides)).
  An unreadable document is logged and skipped (nothing restored from it); a newer `format` is not read.

## Saves

| Member | Notes |
|---|---|
| `Saves.Available`, `Status` (`SaveStatus`: state, last save, revision, autosave interval, counters, data generation) | any thread |
| `Saves.WorldId`, `WorldFile`, `SaveDirectory`, `DataDirectory`, `BackupDirectory` | the world's GUID text (from the world file header) and paths |
| `await Saves.Request()` → `SaveResult` | Asks the game to save. Callers can share a save. A failed write, a 60 s acceptance timeout or closing the hosted world ends the affected requests. |
| `await Saves.Backup(name)` → `BackupInfo` | Saves and copies the world, its matching manifest and blobs and any server character files on the tick thread. Waits up to 10 s for the writer. The task faults if the save fails or the copy cannot be verified. |
| `Saves.Backups` | Lists completed backups, oldest first. Interrupted copies in partial folders are excluded. |
| `Saves.RestoreOnNextStart(name)` | Checks the selected backup before replacing `kiln/backups/restore.json`. Returns the selected backup. Application waits for the next dedicated server start. |
| `Saves.CancelRestore()` / `Saves.PendingRestore` | Cancel a pending request or read its folder name. An active recovery journal is separate from this request. |

### Dedicated server restores

1. Before publishing a backup and again before staging a restore, Kiln checks `backup.json` against the
   complete file inventory. It verifies file sizes and SHA-256 hashes, world GUID, revision and file time,
   the selected manifest, every referenced blob and the server character filenames. A failed preflight
   leaves an earlier request in place. New requests record the index's SHA-256.
2. At startup, before the game opens the world, kiln.saves repeats the checks, including the index digest
   when present. It saves the existing world under `kiln/backups/_before-restore-<stamp>/savegame/` and
   copies the target sidecar tree under `worlds/<id>/` in the same safety folder. It also copies the old
   world's sidecar if the GUID differs. A damaged live header requires copying all world sidecars.
   Repeated restores get separate safety folders. Allow disk space for these copies and temporary files.
3. Once the safety copies are verified, Kiln publishes `restore.active.json` in `kiln/backups/`. It replaces
   sidecar files first, retires conflicting manifests and installs the world last. It only reuses local blobs
   whose SHA-256 matches. Unrelated generations and characters absent from the backup stay in place.
   After verifying the installed files Kiln moves the journal into the safety folder as `committed.json`.
4. A failed replacement rolls back. If the process stops with the journal active, the next dedicated start
   resumes rollback using the safety folder, even if the source backup is gone. If recovery cannot finish,
   startup stops before the game opens the world. Keep the journal and safety folder intact, correct the
   reported disk or folder problem and restart. Check `kiln.log` and `kiln/backups/restore.result-<stamp>.json`
   for the outcome.

A staged restore is not made while a restore by the launcher or `kilnctl` that was cut short waits to be put right
(`<server folder>/.kiln-restore.json` is there, and the server was started without either). The result file says so, and
the request is renamed to `restore.refused-<stamp>.json`, so that no later start makes it unasked (0.2.0-dev.33.31). Start
the server once with the launcher or `kilnctl`, then ask for the restore again.

`kilnctl backup <name>` archives the save folder and then `kiln/data` (sidecars of kiln.saves, kiln.build/transient,
and kiln.spawn, plus mods' data folders) in that order, so the archive always holds the mod data of the world file in it.
Restore with the server stopped through the launcher (which checks the tarball and exchanges the save and Kiln's world
records all together, keeping replaced files in `before-restore-<stamp>/`) or `tar -xzf <backup> -C <dir>`.

`Saves.Backup` and `Saves.RestoreOnNextStart` intentionally do **not** include `kiln/data/kiln.build/transient/`
(temporary blocks) or `kiln/data/spawn/` (entities spawned by Kiln): `Saves.Backup` runs while the server is live on the
tick thread, whereas `kiln.spawn` writes its tracker on a paced background thread and `kiln.build` compacts its transient
journal on the save thread, so copying them live without stopping the server could pair a mismatched journal with the
world—and keeping the single-world inventory strict lets older Kiln releases restore those backups cleanly. When a staged
`Saves.RestoreOnNextStart` succeeds, Kiln leaves existing `kiln.build/transient` and `spawn` files as they are, notes
that in `kiln.log`, and records `"worldFilesOmitted": true` in `restore.result-<stamp>.json`. Use a stopped-server
tarball backup (`kilnctl backup` or the launcher's server backup) when temporary blocks and spawned-entity lists must
travel with the world.

### What kiln.log says about a save

A staging and a confirmation each log one line, at Debug, or at Info when it took over 250 ms (Warn for a late
staging). Since 0.2.0-dev.29.3 the line says which thread spent what, and itemises every file operation, so the parts
add up to the whole:

```
Kiln.Saves: confirmed mod data generation 1777 (autosave), bundles as in generation 1776: not forced to disk in 4620.9 ms
  (tick thread 0.3 ms; 0.1 ms queued; writer 4620.5 ms: 1 file written (1 not forced to disk): 0.3 ms creating, 0.1 ms
  writing, 0.0 ms forcing to disk, 4210.0 ms closing, 0.4 ms renaming; 1 checked in 0.1 ms; 1 deleted in 409.4 ms;
  0.1 ms hashing and JSON; 0.1 ms else)
```

(numbers made up; one line in the log). `tick thread` is what the server's step spent (serializing the mod data at a
staging; handing the job over at a confirmation), `queued` the time the job waited behind other writes, `writer` the
writer's file work (its pool task `kiln.saves/SaveWriter`), item by item: creating, writing (to the system), forcing to disk, closing and renaming each
file written, then checks for existing files, reads (a pending manifest, a world file header), deletes, folder
listings and folders made, the CPU part (hashing and JSON), and `else`, what none of them covers. A confirmation that
prunes adds `; pruning N ms: ...` with the same items. Without the stage barrier, or when the pool cannot run the writer, the line says
`tick thread N ms, all of it (...)` (with the reason) and `files N ms` instead of `writer`: the tick thread wrote them.
Since 0.2.0-dev.31.5 a line whose slowest single file operation took over 250 ms names it after the items, in seconds
(`; slowest: renaming 0000000120.pending.json, 20.00 s`; a blob by the start of its hash), so a report says which file
waits. kiln.saves logs, from the Save2Thread, how
long a world write waited for the writer (`saves: the world write of revision R waited N ms for Kiln.Saves' writer`,
at Info over 250 ms), and says when it saw the shutdown begin (`saves: shutdown
begins (...)`, with how long before the line reached it the game logged it). A world write that went ahead without the
writer is a delay, not an error (since 0.2.0-dev.31.5, see "A slow writer"): the first of a world session is a warning
in full, the writer's first catch-up after it an info line (`saves: Kiln.Saves' writer caught up: staging N is on disk,
N s after the world write that waited for it went ahead`), and later ones are summed up at most every 5 minutes
(`saves: Kiln.Saves' writer is still slow: in the last N min ...`: how many went ahead, after waiting or without, the
longest wait, how often and at worst how late it caught up), and once more when the world stops; one cut short by the
shutdown is a warning each time. A load or a backup that cannot read the
folder within 10 s says so (`the writer still has N write(s) to do`); a deferred load says when it was read after all.

**A world that is getting too big.** The game has 64 MiB for one world save. Since 0.2.0-dev.33.35 `kiln.saves` says how
full it is from 70% (`saves: this world save takes N of the 64 MiB the game has for a save`), once for each further ten
percent, and from 90% the line is a warning. A save that does not fit fails, the world file keeps the save before it, and
the warning says so (`saves: this world does not fit the 64 MiB the game has for a save`). Both lines say what to do: back
the world up, and add or enlarge no more Flame Altars. Removing altars or making their areas smaller does make the save
smaller, but blocks outside the areas that are left are lost, because the game no longer saves them.

### A slow writer (0.2.0-dev.31.5)

One player's Windows PC took 6 to 25 s to rename the files of nearly every snapshot staging, for hours (a writer line
like `3 files written: 0.6 ms creating, 0.3 ms writing, 127.6 ms forcing to disk, 2.0 ms closing, 9152.5 ms renaming`).
Over two hours, 239 snapshot stagings: renames 20.1 s
median, and 138 of them between 20.0 and 22 s with none of those under 20.004 s, the shape of something that waits 20 s
and then gives up; creating, writing and forcing to disk took milliseconds, the writer's pool task used about 30 ms of
CPU in 40 s of wall time a minute, and the confirmations' renames (about 20 s later) took 0.5 ms. The save request's
staging, a few hundred ms before the snapshot staging and with the same kinds of files, renamed in 1.6 ms (median). The
writer caught up every time, one staging behind, never more; the world files were fine.

The writer at the time of those measurements used `File.Move(tmp, path, overwrite: true)`, which on Windows is
`MoveFileExW` with `MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED` (no `MOVEFILE_WRITE_THROUGH`), after the temp file
was forced to disk and closed. The saves-io review changed the durability ordering ("One write per save", below), not
in response to those timings. Measured on a Windows 11 PC with Windows
Defender on (real-time, cloud protection, defaults; NVMe), 40 stagings of two blobs and a manifest per variant: the
rename 0.26 ms median (0.9 ms the slowest), over an existing file 0.29 ms, with `MOVEFILE_WRITE_THROUGH` 0.36 ms,
renamed through the still-open handle (`SetFileInformationByHandle`, `FileRenameInfo` and `FileRenameInfoEx`) 0.21 ms,
and no rename at all saves those 0.26 ms; the same with 24 MB world-file writes and copies going on next to it. Forcing to
disk was the largest part (1.6 ms a file). So neither the flags nor replacing nor the rename itself explains 20 s:
something on that PC holds renames in the data folder (an antivirus or other file-system filter: backup or ransomware
protection, a sync or indexing tool); Kiln cannot tell which. Those timing measurements did not simulate power loss and
are not evidence of equivalent power-loss durability. None was measurably faster where renames are healthy, and which
one would avoid that PC's 20 s cannot be known without that PC.

What changed is what it means: a world write that goes ahead of a writer that is only slow is a delay, not an error
(above), and player storage says the same (`player-storage: world generation N was written before its storage reached
the disk ...` once per world session, at Warn, its first catch-up at Info, a summary at most every 5 minutes and when
the world closes). Durability
is unchanged: a crash in such a window loads the newest usable older generation, the pairs stay in memory and the next
save retries, and the carried copy waits for a save whose staging is on disk in time, as before; `saves.player_storage`
and `Saves.PlayerStoragePersistenceFailure` no longer report a fault for it. A staging that cannot be written is still
an error, and so is one still not on disk 2 minutes after its world write (however often the world saves meanwhile).

What a player can try (only on that kind of PC, and only if they want to: it lowers protection): find out which security,
backup or sync tool watches the game's folder, and as a test exclude only `<game>\kiln\data\worlds` (Kiln's mod data:
JSON, no programs) in it, then compare the `renaming` times of `staged mod data generation` in kiln.log. Doing nothing is
also safe: the writer catches up.

### One write per save (saves-io, the patch after 0.2.0-dev.32.11)

A player's slow disk (renames of 3 to 6 s, forced writes of seconds) showed what a save cost: each autosave wrote its
staging two or three times (the save request's staging, the snapshot staging that replaced it after the writer had
already started the first, and kiln.items.storage's staging when its captures were done), each with `FlushFileBuffers`
on every file, which empties the drive's whole write cache and held the game's own reads on that disk; then the
confirmation, forced again; and on a hosted world the host's character sidecar, read twice, copied and forced on the tick
thread at the request and again at the world-written event (the likeliest part of a 205 ms tick after an unpause, when
the saves made during the pause were pumped).

- **A save's staging is written once.** Kiln.Saves learns which stagings a save has (from the save before it: the
  snapshot staging where `Saves.SnapshotStagingAvailable`, not for the shutdown's; kiln.items.storage's captures-done
  staging where player storage stages there). An earlier staging of a save that a later one is known to follow waits in
  the writer's queue for it, at most 1 s (`SaveWriter.HoldLimit`), and is replaced by it; the world write waits for the
  last one, as before (well inside its 6 s). A staging nothing replaces in that second is written then, and the line
  says so (`written after waiting 1000 ms for a later staging of this save that did not come`); the next save does not
  wait for a staging the last one did not have. A load, a backup, a drain or a stop never waits for a held staging: it
  is written at once.
- **One explicit file flush per changed save.** Blobs, the confirmation and a hosted player's character sidecar are
  written through (`FILE_FLAG_WRITE_THROUGH`) and renamed on Windows with `MOVEFILE_REPLACE_EXISTING |
  MOVEFILE_WRITE_THROUGH`, without allowing a cross-volume copy. The pending manifest, written after its blobs, is
  renamed while its handle is still open and then forced through that handle (`FlushFileBuffers`), covering its own
  installed name as well as its data. A file flush is not a volume-wide durability barrier: each blob's data and name
  must precede the manifest independently, and a confirmation's name must precede deleting the pending manifest.
  This relies on the Windows filesystem/storage honoring those operations; it cannot protect against a drive that
  ignores persistence requests, and tests that copy the folder do not simulate power loss. Every load checks blobs by
  sha256: an unusable generation falls back to an older complete one. The log line counts explicit file flushes, not
  all hardware flush commands: `2 files written (1 forced to disk, 1 written through): ...`.
- **The character sidecar is written off the tick.** Kiln keeps what it last read or wrote of each sidecar in memory, so
  a merge reads nothing; the hosted player's file is written by the writer, after the save's own files (a staging goes
  first, and a held staging is not cut short for it). The writer always writes the newest contents, so a later save's
  changes are never overwritten by an earlier one still queued. A client's copy from its server is still written before
  its acknowledgement. Failed writes get bounded retries and are queued again at every save or world close, even when
  the character data did not change. A close forgets the clean cache even if its pending write finishes after the close,
  so an external restore between worlds is read next time. The shutdown event drains once, after queuing the final
  sidecar updates as well as the world confirmation. A permanent IO failure or an expired drain is logged; an abrupt
  exit before a queued update finishes still keeps the sidecar's earlier revision.
- **tick-stats.jsonl says it.** The server world's `tick-stats.jsonl` line has a `saves` section each minute that had a
  save or a pump call (none on an older core): per kind of job of the writer (`stagings`, `confirmations`, `sidecars`)
  how many (`n`), their files and of them `forced` and `through`, the writer's time (`ms`, `max_ms`), the longest wait in
  its queue (`queued_max_ms`, a held staging's hold included), how many ran on the calling thread (`inline`) and failed;
  the slowest single file operation of the minute (`worst`: `ms`, the kind `in`, and the operation `op`, such as
  `renaming 0000000120.pending.json`); the world writes (`world_writes`: `n`, how many `waited` for the writer, `wait_ms`,
  `wait_max_ms`, and how many `went_ahead` of it); and Kiln.Saves' work on the tick thread (`pump`: calls, `ms`,
  `max_ms`). A slow disk shows as large `max_ms` and `worst.ms` with a `world_writes.wait_max_ms` near them; a slow tick
  from Kiln.Saves as a large `pump.max_ms`.

```json
"saves":{"stagings":{"n":1,"files":3,"forced":1,"through":2,"ms":3212.4,"max_ms":3212.4,"queued_max_ms":1000.6,"inline":0,"failed":0},
         "confirmations":{"n":1,"files":1,"forced":0,"through":1,"ms":5.1,"max_ms":5.1,"queued_max_ms":0.1,"inline":0,"failed":0},
         "worst":{"ms":3010.2,"in":"stagings","op":"renaming 0000000120.pending.json"},
         "world_writes":{"n":1,"waited":1,"wait_ms":3205.0,"wait_max_ms":3205.0,"went_ahead":0},
         "pump":{"n":61,"ms":38.2,"max_ms":4.1}}
```

(numbers made up; one line in the file). Pumped save events are not spread over several ticks: a save's events must reach
the writer in order and before its world write, so after a long pause the first tick still handles them all; what each
one costs on the tick thread is now only serializing, in memory.

## Storage

```
kiln/data/worlds/<world id>/
  manifests/0000003010.pending.json        generation staged for revision 3010 (before the world write)
  manifests/0000003010-1793770110.json     ... confirmed after the write (file time 1793770110)
  blobs/9f/9f3c...e1.json                  one bundle: world/<mod>, player/<steam id>/<mod>, character/<key>/<mod>, carried/<key>/<mod>,
                                           entity/<mod>, instances/<mod> or character-instances/<key>/<mod>
kiln/backups/<stamp>-<name>/backup.json, savegame/world0.ksd, worlds/<id>/{manifests,blobs,server-characters}
kiln/backups/_before-restore-<stamp>/      safety copies and completed or rolled-back restore journal
```
`kiln/data/worlds` is reserved (a mod with id `worlds` would clash with it).

Files a mod writes itself, in its own `kiln/data/<mod id>/` or anywhere else, are not in a player's save backups, archives
or transfers, nor in the copies Kiln makes of a world; what a mod keeps in `WorldData`, `PlayerData`, `CharacterData`,
`EntityData` and `InstanceData` is. Only a dedicated server's whole backup (`kilnctl backup`) holds all of `kiln/data`.

## The contract (dev.27)

Kiln.Saves follows [the API contract](../modding/contract.md); InstanceData took it up in dev.26 (above).

- **Capabilities.** `kiln.saves` (the core's row) and its sigdb features (`saves.load`, `saves.reasons`,
  `saves.request`, `saves.write`), lowered when the table is missing; `saves.instance_data`, `.carried` and `.sync`
  (InstanceData's rows, now reported again after a registry reset, as the test kit's next harness has). Kiln.Saves
  still starts at its first use: its start subscribes to kiln.saves' pump, which a server whose mods do not use it
  does not pay for; the rows are reported then.
- **Errors.** Without kiln.saves the data stores (`WorldData`, `PlayerData`, `CharacterData` with `Carried`,
  `EntityData`), `Saves.Request` and `Saves.Backup` throw `KilnUnavailableException` naming `kiln.saves`; `EntityData`
  without kiln.spawn names `kiln.spawn` (both `NotSupportedException`s, as before, same sentences). **Not changed:** a
  restore staged on a game client keeps its plain `NotSupportedException` (it is the client's world storage, not a
  capability).
- **Results.** `SaveResult` implements `IKilnResult`: `Ok` (new) is `Success`; `IKilnResult.Reason` is `Error` when
  the save was not written. Its own `Reason` stays what asked for the save.
- **Threads.** The data stores' reads and writes are `[TickThreadOnly]` (they check it); `WorldId`, `Loaded`,
  `Available` and the other reads that do not are unmarked.
- **Events.** The data stores hold each mod's own keys, which no other mod reads: no change event. Saves keep
  `WorldSavingEvent` and `WorldSavedEvent`; InstanceData its own.
- Tested offline: `managed/tests/Kiln.Contract.Tests/SavesContractTests.cs` and the conformance rules.

## Furniture that holds items
Since 1.0. A mod can give storage to furniture the game already has ([modding/world-blocks.md](../modding/world-blocks.md#furniture-the-game-already-has)). The game
has no place in a save for what a cabinet holds, so kiln.saves writes such a piece as something the game does know:

- A placed piece that holds something, or that a player gave a name, is saved as one of the game's own storage boxes (16, 24, 32, 40, 56 or 72 slots, the smallest
  with room), with the item that placed the piece as its own. An empty piece is saved as the game always saved it.
- When a world is read and a mod gives the piece storage, such a box is the piece again, with everything in it. Without that mod, on an older Kiln and without
  Kiln it is the box, for the game too: every stack keeps its slot.
- A piece has one record. The one it had is taken out by the game's own function before the other kind is written, so nothing is there twice.

Kiln matches the item and template before the game reads a world. The first storage rule needs four hooks together.
`saves/WritePiece` chooses the writer, `saves/ChestReaderCreate` restores the piece, `gameplay/PickUpProp` guards undo
and `saves/FurnitureWriteResult` keeps an incomplete snapshot out of the world file. Without all four, existing boxes stay boxes and no piece gets new storage.
The hooks stay in place for the final save even when the mod unloads. Kiln checks for a usable box template in the
current world before it gives a piece an inventory. Without one, existing boxes stay boxes.

kiln.log says once a run that a piece was saved as a box, and that a box came back as a piece. `saves.furniture` ([caps.md](caps.md)) says whether it works on this
build. A failed conversion can leave an incomplete record in memory. Kiln stops world writes for that session, including retries and the final save.
**Stop playing and restart immediately.** The last successful world file remains on disk. Later changes anywhere in the world, including deposits,
will be lost. Character saves can advance separately. See [when world saving stops](#when-world-saving-stops).
The bytes are in `docs/re/saves.md`.

## C (native plugins)

```c
#include "services/kiln_saves.h"
static const KilnSavesApi* saves;
/* on_ready */ saves = (const KilnSavesApi*)api->service((KilnStr){KILN_SAVES_SERVICE, 10}, 1);
KilnSavesStatus st = {sizeof st}; saves->status(&st);          /* any thread */
saves->request(KILN_SAVE_REASON_REQUEST);                       /* any thread; at the next step */
KilnSaveEvent ev; uint64_t seq = 0;
while (saves->next_event(seq, &ev) == KILN_OK) { seq = ev.seq; /* SAVING / WRITTEN / FAILED / LOADED / LOADING / STOPPED */ }
```
The core's `kiln.log` service (`services/kiln_log.h`, since 0.2.0-dev.29.3) tells a log subscriber, inside its callback,
when the game logged the line being delivered; kiln.saves times the shutdown from it.

`KILN_SAVE_EVENT_LOADING` (since 1.0) is queued from the game's load step once the save to be read is known, before the game
makes its first placed thing: what must exist in the game for that save can still be added. `LOADED` follows when it is read.

`KILN_SAVE_EVENT_STOPPED` (since 1.0) keeps the first stop time in `unix_ms` and the reason in `result`.
It stays readable for the session even when newer events fill the ring.

The pump (`set_pump`) is taken by Kiln.Saves; native plugins poll `next_event` (a ring of 256). So is `stage_progress`
(appended in 0.2.0-dev.29.3, `KILN_SAVES_CAN_STAGE_BARRIER` in `status.features`): the pump reports each staging it hands
its writer, the writer each one it has on disk, and the world write waits for them (see "Off the tick thread"). So is
`gate_table` (appended in 0.2.0-dev.32): it hands Kiln's managed services the core's two Kiln-internal Gate tables by name
(`kiln.internal.gate.records` for Kiln.Saves, `kiln.internal.gate.net` for Kiln.Network), since the managed host's KilnApi
resolves no `kiln.internal.*` name; no other name, and no ABI promise behind the pointer.

## Limits
- One world per server (the dedicated server's `saveDirectory/world0.ksd`). A brand-new world has no id until its
  first save; data written before that is kept in memory and written with the first save.
- After a process exit, recovery depends on the world header and the last complete manifests on disk.
  A staging that failed or exceeded the world write's bounded wait can leave only an older generation.
  See [How consistency works](#how-consistency-works) for ambiguous dates and power loss.
- Moving creatures may be matched to the wrong entity of the same template if two stand within 16 m of the saved spot.
- System.Text.Json caches the metadata of every type it serialized process-wide, which would keep an unloaded mod's
  load context alive; Kiln.Saves resets those caches (the runtime's hot-reload hook) when a mod whose data it
  serialized unloads.

## In a game client (hosted worlds)
- A slot id is `(storage << 8) | (index + 1)`. Local slots (storage 0) use
  `<Saved Games>\keen games\Enshrouded\default\world<index>.ksd`. Steam slots (storage 1) use
  `<Steam>\userdata\<account id>\1203620\remote\world<index>.ksd`. Kiln finds Steam through
  `STEAM_COMPAT_CLIENT_INSTALL_PATH` under Proton or the `SteamPath` registry value on Windows.
  If several Steam accounts have save folders, exactly one folder must contain a file for that slot whose header
  matches both the loaded world's GUID and its revision. Without a unique match, the world file path and
  `SAVE_DIR` are unknown. Kiln uses a file's timestamp only when its header agrees with the loaded world.
- kiln.saves only **reads** these files. Staged restores are refused on a client (`KILN_SAVES_CLIENT_HOSTED` in
  `status.features`; `Saves.RestoreOnNextStart` throws NotSupportedException, a `restore.json` left there is renamed to
  `restore.refused-<time>.json`): never write into a client's Steam cloud or local save folders.
- Each hosted game is a session: after the game's shutdown save and the world's close, the state returns to NONE and the
  next world's load is reported again (`LOADED`, with its own GUID, slot and revision).
- **Mod data goes with the world.** A hosted world's data closes with it, and the next world's opens at the game's load (`WorldLoadedEvent`).
  The next world starts (`ServerStartedEvent`, server-side mods' `OnLoad`) about 10 s before that: in between `WorldData`, `PlayerData`,
  `CharacterData` and `EntityData` are empty, `Saves.WorldDataReady` is false, and what is written there goes (a new world, with no file yet, keeps it).
  Every world of a process starts as the first does. So decide nothing from "this key is not there" before `Saves.WorldDataReady`: `WorldLoadedEvent` is the moment. Before that fix the
  closed world's data stayed open: a later world read it in those 10 s (the Warden "was placed once in this world and is gone" while he stood there), and a new world filed its
  data under the old world's id. A late write can leave a pending manifest for the next load. Closing a world
  always detaches its data and ends outstanding requests. On a build without load events, wait for
  `Saves.WorldDataReady`. Kiln needs a save event that identifies the new world before opening its data.
  Lab: `mods/tests/world-switch-test` plays the order with `Saves.LabCloseWorld` and `Saves.LabWorldLoaded` (lab members:
  `[Experimental("KILNX001")]` and hidden; a lab mod puts `KILNX001` in its `NoWarn`).

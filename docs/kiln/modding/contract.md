# The API contract: errors, identity, threads

The rules that every Kiln API follows, or is moving to. The value types live in `Kiln.Api`
(`managed/Kiln.Api/Results.cs`, `Identity.cs`, `ThreadingAttributes.cs`) and can be used without referencing a service.
Capturing entity serials and resolving players require initialized supplying services; merely having the types does
not make those operations available. Services auto-started by the first service tick are available from the first
tick callback, not in `OnLoad`. Tests: `managed/tests/Kiln.Api.Tests/IdentityTests.cs`, `ContractTests.cs`,
`ItemIdForwardTests.cs`.

## 1. The error rule

A call can fail in three ways, and each way has one shape.

| What happened | What you get |
|---|---|
| The game refused (player left, slot full, already set) | a result with `Ok = false` and a `Reason` |
| Your argument is wrong (out of range, null, a malformed or unknown id) | `ArgumentException` (or a subclass) is thrown; an id that names nothing registered is a `KeyNotFoundException` in many services (`Skills.LevelOf` on an unknown tree) |
| The capability is off (service not loaded, this game build lacks it, wrong side) | `KilnUnavailableException` is thrown |

A refusal by the game is normal play, so it is a value you check, not an exception:

```csharp
var r = await Knowledge.Grant(player, name);
if (!r.Ok) Log.Info($"not granted: {r.Reason}");   // e.g. the player left before the step
```

A bad argument is a bug in the mod, so it throws:

```csharp
SlotId.Of(inventory, 9);   // ArgumentOutOfRangeException: an inventory has slots 0-7
```

A capability that is off throws `KilnUnavailableException`. It names the capability (`Capability`) and says why
(`Reason`, may be null). It derives from `NotSupportedException`, so code that already catches
`NotSupportedException` keeps working:

```csharp
try
{
    var me = EntityRef.Of(entity);
}
catch (KilnUnavailableException e) when (e.Capability == "identity.entities")
{
    Log.Warn(e.Message);   // "identity.entities is not available: …"
}
```

`Knowledge` already behaves this way: game reasons come back as `KnowledgeResult.Ok = false`, unknown ids and bad
arguments throw (`managed/services/Kiln.Quests/Knowledge.cs`, the remarks on `Knowledge`, lines 194-197).

What a capability row and a mark promise. A session row (`time.speed`, `combat.attributes`, `players.positions`, ...)
is refreshed every 25 steps, so around a world change (a world loading, a hosted world closing) it can be up to a
second behind; a call checks again when it runs, so trust the call's answer over a row read just before. A row folds in
what it waits for (`time.speed` stays pending while no server world's clock is there, which Kiln finds through
kiln.world), and a member's `[RequiresCapability]` mark names the row it checks, not every service behind that row. The mark says the member can
throw `KilnUnavailableException` for that row, not that every path does: an id parsed from text, a name already cached
or a player's own data can still work without it. The exception's message is for people, not code: a dev.26 catch
filtered on the old text (`e.Message == "kiln.saves is unavailable"`) no longer matches; filter on `e.Capability`.

`IKilnResult` (`bool Ok`, `string? Reason`) is the common shape of such results. From dev.27 the result records of the
services that took up the contract implement it (`SpawnResult`, `BuildResult`, `PasteResult`, `PlaceOnceResult`,
`TalentResult`, `CommandResult`, `QuestResult`, `ConversationResult`, `KnowledgeResult`, ...); through the interface
`Reason` is null when `Ok`. Services not adopted yet may still throw their own exception types for an unavailable
capability.

## 2. Identity: EntityRef, ItemInstanceRef, PlayerRef, ItemId

An `EntityId` is a number, and the same number can come to name another entity: a player slot (1..1023) goes to the
next player who joins, and every id is handed out again when a world is set up (a restart, a hosted game that loads
another world), so an id remembered from before a restart names whatever the save loaded there. Inside one running
world the game hands out every other id from a counter that only grows (kiln.items' evidence:
docs/kiln/services/items.md, "The stamp, and why it is enough"). A mod that keeps an id across steps (a dummy it
spawned, a chest it watches, an item) holds a number, not an entity. The ref types carry enough to notice that.

- **`EntityRef(EntityId Id, ulong Serial)`**: an id plus the spawn serial it had when it was captured.
  `EntityRef.Of(id)` captures it (tick thread). `default` / `EntityRef.None` is no entity. A ref converts
  implicitly to `EntityId`, so you pass it to every API that takes an id; there is no conversion the other way, as
  that would hide the capture.
- **`IsAlive`** (tick thread) is false for `None`, false when the id no longer exists, and false when the id now has
  another serial: the id was reused. With no entity source, a non-none ref throws
  `KilnUnavailableException("identity.entities")`, just as `EntityRef.Of` does; `None.IsAlive` still returns false.
  `ItemInstanceRef.IsAlive` and `PlayerRef.IsOnline` (when its entity has a serial) follow that rule too.
  When the ref has no serial
  (`HasSerial` false, `Serial` 0), `IsAlive` true means no more than "an entity with this id exists": a reused id
  still counts as alive. `HasSerial` is the way to tell which answer you have.
- Where serials come from: three sources, asked in a fixed order (Players, Items, Spawn); the first that knows the
  entity answers, and serials of different sources never compare equal. **Items** (Kiln.Items, capability
  `items.instances`): an item entity's stamp, a sequence number kiln.items gives every item entity it sees. **Spawn**
  (Kiln.Spawn): any other entity kiln.spawn can inspect: the game's `SpawnTime` when the entity has one (everything
  spawned at run time, by the game or by Kiln), else the kiln.spawn tracker serial of a record re-found after a
  restart, else 0. **Players** (Kiln.Players): player slots (ids 1 to 1023), stamped per session, so the next player
  in the same slot is another entity.
- **Since 1.0, kiln.world's incarnation** for an entity those sources leave at 0 (an ordinary chest, prop, station or NPC the save
  loaded: no `SpawnTime`; a prop placed while the world runs has one, so its spawn stamp): `EntityRef.Of` captures kiln.world's incarnation of the id with the server
  world's session (capability `world.entity_incarnation`, [docs/re/entity-lifetime.md](../../re/entity-lifetime.md)).
  kiln.world gives an id a new incarnation at every birth, so `IsAlive` turns false once the prop is dismantled and its
  id goes to the next thing placed, once another world (the next one a host loads) has the id, and once the game makes
  the entity again, even under the same id (an area that unloads and loads back makes its entities again: capture the
  ref again with `Of`; a dedicated server keeps its bases' areas loaded).
  Its serials never compare equal to the sources' (a place of its own) nor across two worlds. Entities that already had
  a serial keep exactly the one they had. `GateKey.Of(EntityRef)` keys such a ref by its id alone (`e:<id>`), as before
  1.0 ([services/gate.md](../services/gate.md)).
- **Chests and their pages.** A chest can link several eight-slot `DefaultInventory` entities. Each has its own
  life and can have its own `EntityRef.Of(pageId).Serial`. A slot identifies the page and index. Keep the **owner**
  for a [chest move](inventory.md#one-item-between-a-player-and-a-chest). `EventEntityKey.LifeSerial` is a separate
  number assigned to an event key in this process. A chest loaded without `SpawnTime` has no such root key from the
  decision broker. A linked page in a component watch gets a serial when it enters the watched trees. Neither number
  can stand in for `EntityRef.Serial`.
- **Where a ref still has no serial.** On a game build without `world.entity_incarnation` or while it is off, for an
  entity that was in the world before Kiln's hooks went in, for one whose incarnation kiln.world forgot (it forgets all of
  them when it cannot account for a birth or a retirement), in a client-only process, and when kiln.world's ledger stayed
  busy through every one of `Of`'s few bounded tries. Then `Of` gives serial 0, as before 1.0, and never throws for it.
  The same goes for `IsAlive` on a ref that has an incarnation: while kiln.world cannot say which incarnation the id has
  now (off, busy, forgotten), it answers as a ref without a serial does, true while an entity with this id exists, except
  that a ref of another world session is false. `Of` and `IsAlive` stay tick-thread only; neither waits.
- **`ItemInstanceRef(EntityRef Entity, ItemId Item)`**: one particular item in the world: its entity and its type.
  It is not an item type (that is `ItemId`) and not Kiln.Blocks' `ItemRef` (which names an item for a recipe).
  `IsAlive` says nothing more than its entity's `IsAlive` does.
  Where the item is comes from Kiln.Items (`item.Location()`, `Items.Held`, `Items.Equipped`); its data calls (`Get`,
  `Set`, `Has`, ...) are extension methods in Kiln.Saves.
- Test **`EntityRef.IsNone`** and **`ItemInstanceRef.IsNone`**, not `== None`: a none entity id can still carry a
  serial or item type, and record equality compares those fields too. For example, `new EntityRef(EntityId.None, 9)`
  and `new ItemInstanceRef(EntityRef.None, new ItemId(7))` both have `IsNone == true` but are not equal to `None`.
- **`PlayerRef(ulong SteamId, Guid CharacterId, EntityRef Entity)`**: a person: the Steam id, the character
  (`Guid.Empty` when unknown, see `HasCharacter`) and the session entity (none while offline). `PlayerRef.Of(entity)`
  finds the player of a session entity (`None` when it is not one); `Resolve()` gives the same person with their
  current session entity. `IsOnline` is true only when the held session entity has a serial and is alive; without a
  serial or for an earlier session it says false. Call `Resolve()` to find the current session. With no player service,
  `Of` and `Resolve` throw
  `KilnUnavailableException("identity.players")`. `==` also compares the session entity; use `IsSamePerson(other)`
  across sessions (compare Steam ids when both are non-zero, otherwise character ids when both are non-empty,
  otherwise false). This partial-id comparison is not transitive, so it is not a dictionary-key comparer;
  use a known `SteamId` or `CharacterId` as the key for persistent per-player records.
- **`ItemId`**: an item type (FNV-1a-32 of the item's GUID). It moved from Kiln.Items to Kiln.Api in dev.26.
  Kiln.Items forwards the type, so a mod built against the old Kiln.Items still loads and sees the same type.

Capabilities: `identity.entities` (entity serials), `identity.players` (players).

On a server, Kiln.Items and Kiln.Spawn supply entity serials (`identity.entities`). Their sources start at the first
service tick, so in `OnLoad` `EntityRef.Of` for a non-none id and `IsAlive` on a non-none ref still throw
`KilnUnavailableException("identity.entities")`, and they also throw while the server world is still loading its save
(before the game's Run state: kiln.spawn's source says "the server world is not running yet"). From the first tick in
which the world runs they answer (lab: step 272-274 after a start, the first tick callback a mod gets with
`Spawn.WorldRunning` true). Without Kiln.Spawn (or on a game build where kiln.spawn is off) every entity that is not an
item entity throws; without kiln.items v4 (`items.instances` off) item entities are answered by kiln.spawn's source with
weaker serials. The sources leave an entity the save loaded that has no `SpawnTime` at 0; before 1.0 its ref had no
serial (`HasSerial` false: `IsAlive` only says that the id exists), and since 1.0 it carries kiln.world's incarnation
where `world.entity_incarnation` is on (above). In the lab world (ids 1 to 2681 after a start) those were 232 of 1,518 entities, all of them
`Scatter_*` (83), `Prop_*` (78), `DefaultInventory` (48, the linked 8-slot inventories of chests and stations),
stations and factories (`T1_*`, `Craftingstation`, 12), NPCs (6) and a few more props; 1,219 had a `SpawnTime` (every
entity streamed in or spawned at run time, by the game or by Kiln) and 67 item entities had kiln.items' stamp. A record
kiln.spawn re-finds after a restart gives its tracker serial instead (none in that world).

Kiln.Players supplies players (`identity.players`) and the stamps of player slots, also from the first service tick:
`PlayerRef.Of`, `Resolve()` and `IsOnline` work from the first tick callback, not in `OnLoad`. A player who is joining
or leaving gives an offline ref. On a server where kiln.players is unavailable, `PlayerRef.Of` for a non-none id and
`PlayerRef.Resolve()` on a non-none ref throw `KilnUnavailableException("identity.players")`, and a player slot's
`EntityRef` throws `identity.entities`. `None.IsAlive` and `PlayerRef.None.IsOnline` return false in every case.
Services adopt these types as their packages land; until then they still use `EntityId` and their own player types.

## 3. Change events

Every write Kiln makes for a mod posts a bus event (`ContentChangedEvent`, `CreatureChangedEvent`, `SettingChangedEvent`,
`EntitySpawnedEvent`, ...), on the tick thread, right after the write took, and only when it changed something: a
data-pack document whose every section was refused, a reset of a layer the mod did not have or of a creature that is
gone posts nothing. A write made while an event of the same kind is being dispatched (a handler of it, or a catch-all
`Events.On<KilnEvent>` handler, writes again) is not posted inside that dispatch: its event waits, under the same rule.
So a handler that writes in answer to the event sees its own write once a step at most, never recursively, and a mod
written before the event existed keeps working (no `Events.MaxDepth` exception, no faulted handler). What a waiting
event is promised:

- **When.** At the start of the next step, before anything else of that step runs (Kiln's own service handlers, queued
  events, every mod's tick), one per changed value (the newest write wins). Every event that waited when the step
  began goes out in that step; a write made during that delivery waits for the step after, whichever kind of event
  it is and whichever kind went out first. The order in which services or mods subscribed does not change this.
- **Never an older value after a newer one.** A write posted inline (no dispatch of its kind running) replaces the
  event still waiting for the same value: the inline event says what the value is now, and the older one is not
  announced after it.
- **Nothing is dropped for want of room.** The waiting set holds one event per value written during a dispatch in one
  step, and is emptied at the next.
- **Identity, not only an id.** An event about an entity (`CreatureChangedEvent`, `CombatChangedEvent`) keeps the
  entity's spawn serial from the moment of the write and goes out only while that entity is still there: if it is gone,
  or its id now names another entity, the event is dropped instead of naming the wrong one (the entity's end is its own
  news). The same holds for an impact instance (`ImpactVariableChangedEvent`). Without an entity source to ask (no
  Kiln.Spawn on that side) Kiln cannot tell, and the event goes out as written.
- **At a stop.** When the server stops or a client's hosted world closes, the events that wait go out before the mods
  unload, as the step they were waiting for, and once more after they unloaded (what an unloading mod wrote, for the
  mods that stay). A write made by those last rounds' handlers is not announced (no step follows); Kiln logs how many.
  Nothing is left waiting for a step after the world closed.

The events added in dev.27 post through `managed/Kiln.Api/Services/ChangeNotices.cs` (tests:
`managed/tests/Kiln.Contract.Tests/ChangeEventTests.cs`, `managed/tests/Kiln.Host.Tests/ChangeNoticeStopTests.cs`); the
older ones (`SettingChangedEvent`, `EntitySpawnedEvent`, `EntityDestroyedEvent`, ...) keep the inline delivery they
always had, so nothing changes for a mod that handles them.

## 4. Additive in source

A mod built against an earlier release keeps loading (the binary gate, `tools/check.sh`), and its source keeps
compiling. A new overload in a method group that shipped can break the second without the first noticing:
`var destroy = Spawn.Destroy;` has no delegate type once `Destroy` has two overloads, and `Chat.Tell(default, "hi")`
turns ambiguous. So a new shape that takes an identity type gets a name of its own (`Spawn.DestroyIfAlive(EntityRef)`,
`Chat.TellIfOnline(PlayerRef, text)`, `Permissions.PersonHas(PlayerRef, node)`, `PermissionSubject.ForPerson(PlayerRef)`)
instead of an overload. `managed/tests/Kiln.Contract.Tests/OldCallShapesTests.cs` compiles call shapes of dev.26 against
the services as they are and refuses a new overload in a method group of the services' `PublicAPI.Shipped.txt`.

## 5. Every do has a get

Whenever Kiln lets a mod do something (set a value, register or add an entry, remove it, turn a switch on), the mod can
read it back: the same thing, in the same terms the do took (its unit, type and shape), by the same key (the id, node,
name, item or handle), from the same type or from a sibling the do's docs point to with `<seealso>`. A read follows its
area's naming (`Get`/`TryGet`/`Find`/`…Of`, a property's getter, `Is`/`Has`), works on the do's side and from any
thread unless the value lives on the tick, and answers null or false for "nothing set" rather than inventing a value;
per-mod values read as the do wrote them (the calling mod's own entry) unless the docs say the read is the effective
value of every mod. An event that reports each change (`Markers.Changed`, `Camera.Changed`) helps, but it is no read: a
mod that comes late must still be able to ask. New API ships its read in the same change. A do whose effect lives only
inside the game gets its read once Kiln can read the engine there; until then its docs say
there is none. Since 0.2.0-dev.33.23 (the do/get audit: `Permissions.PlayerNode`,
`Ui.GameHints.Get`, `Hud.Find`, `VfxParams.TryGet`, `GearState.BuffDuration`, `ActionSpeed.GetDefault` and more). The
dos that shipped before the rule and still have no read are listed in the 0.2.0-dev.33.23 release notes; Kiln 1.0 adds
their reads.

## 6. Typed game functions (`Kiln.Sigs`)

`Kiln.Sigs` is generated from sigdb descriptors, so its types are the game's signatures. **A released `Kiln.Sigs` type
never changes** (since 1.0): not its name, its members, their types, or where its values travel. When a game update
changes a function's shape:

- the released descriptor stays as it is, and the released type refuses on that build: `Detour` answers `Ok` false,
  `Invoke` throws `KilnUnavailableException` naming `sig/<symbol>`. The core's fingerprint check does this; where it
  cannot tell the two shapes apart (f32 against f64, say), the build's record holds `sig/<symbol>`
  ([sigport.md](../sigport.md#holds));
- the new shape gets a new symbol name (the released one with `2` behind it, `items/GetItemVolume2`), which becomes a new
  type beside the old one. A changed struct gets a new name in `"structs"` the same way, and so does every function that
  uses the new layout.

A mod that wants both builds asks each type's `Capability` and uses the one that is on. The released types and their
shapes are listed in `managed/services/Kiln.Sigs/Sigs.released.txt`; `Kiln.Sigs.Generator.Tests` compares every line
with the descriptors and says what to do when one differs, before `Sigs.g.cs` is written again. A release adds the types
it ships to the list (`KILN_SIGS_REGEN=1`); a line that is there is not edited.

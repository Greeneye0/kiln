# kiln.knowledge: the game's knowledge, the vanilla journal, dialogue events, the client veto

[Server character profiles](server-characters.md) can set or reset journal knowledge separately from other player knowledge.

| Layer | File |
|---|---|
| C table | `native/services/quests/kiln_knowledge.h` (`kiln.knowledge` v1, published by kiln-quests.dll) |
| Native | `native/services/quests/knowledge.cpp` (reads, changes, events, holds, settings), `catalog.cpp` (names, NPC roster, journal, query db) |
| Symbols | `sigdb/symbols/server.d/quests.json` (features `quests.knowledge`, `quests.changes`, `quests.journal`, `quests.npc`, `quests.dialogue`, `quests.client_input`, plus `quests.grant_no_xp`, `quests.objects`, `quests.quest_rewards` for [shared progression](#shared-progression-since-020-dev3213)), `sigdb/symbols/client.d/quests.json` (overlay) |
| Managed | `managed/services/Kiln.Quests/Knowledge*.cs` (`Kiln.Knowledge`, `Kiln.Journal`, events, `KnowledgeSettings`) |
| Admin | `mods/Kiln.Admin/Ops.Knowledge.cs` (ops + `/knowledge`, `/quests`) |
| Settings | `kiln/config/knowledge.json` (Kiln's config "knowledge"; security checks, both off) |
| Test mod | `mods/tests/quests-test/` |
| Evidence | `docs/re/quests.md` (Q§), `docs/re/creatures.md` §7 (dialogue) |

Typed, read-only answers built on it (spires, shrines, bosses, a character's quests in one list): [world-progress.md](world-progress.md).

This is the base of the quest engine (Q1): every vanilla quest step, NPC rescue, dialogue line "heard" and unlock is a
knowledge id, so a mod that can grant, read, revoke and watch knowledge can drive vanilla quests and NPCs with vanilla
clients, and its own quest engine can react to dialogue.

## What the game has, in short
- **Knowledge** is a map id -> value: one **world map** (shared progress) and one **player map** per player slot
  (personal), held by the server (`G38Knowledge` -> its registry), saved in the world save, replicated to every
  client. Values: Bool 0/1, Counter n, Flags bit mask. Only ids listed in `GameKnowledgeResource` exist (5,825 world
  objects, 10,744 player objects on 1287369); 1,690 world objects have a **player twin** with the same id.
- Programs grant knowledge by pushing `{id, type, value, player context}` into `KnowledgeTriggerQueue`;
  `update_knowledge_system_server` (a barrier program) applies it once per step: the world object if the id has one,
  then the player object of the context's player; XP for player objects with `experienceGainId`; query triggers;
  replication. The queue **only raises** values.
- The **journal** (188 quests, 406 steps) is a view over knowledge: a step shows while its visibility query holds and
  is done when its completion query holds; the game pays the quest's XP when the last step is done and sets the
  quest's own player Bool (`entryId`, "rewarded").
- **NPCs**: 28 of the 35 `NpcCollection` entries have an unlock requirement, a world Bool (18 workshop NPCs, 10 villagers;
  the 6 `test_*` and the deprecated one have none and always read unlocked); the NPC registry follows the knowledge
  (`npc_unlock_state_server`).
- **Dialogue**: the client builds and filters the menu; the server gets `{line id, NPC}` and runs that line's
  knowledge without checking anything (C§7.3). `TriggerKnowledgeAction` (player input) pushes any operation a client
  sends.

## How Kiln does it
- **Reads** (tick thread): the maps with the game's own lookup (`KnowledgeIndex`), the static objects with the game's
  `StaticWorldFind` / `StaticPlayerFind`, queries with the game's evaluator (`QueryEval`, as `trigger_quest_rewards`).
- **Changes**: a detour on the game's queue apply (`KnowledgeApplyQueue` 0x9a0830, called once per step inside
  `update_knowledge_system_server`). After the game's own queue, Kiln's requests run in submit order:
  - **grant** = the game's per-operation apply `KnowledgeApplyOp` (0x9a0670) on `{id, type, value, context}`, exactly
    what the queue does: XP, analytics, change list, version, query triggers and replication are the game's;
  - **revoke / set** = a direct write of the map entry, the change-list entry (`ChangeListAppend` 0x99fa50) and the
    version, the three things the apply writes (0x9a0670 / 0x9a4a80). A client erases an id it receives with value 0
    (Q§4); the save writes non-zero values only, so a revoked id is gone after a restart. New entries go through the
    game's store (`BlockStore` 0x9a08a0, the open hash map's find-or-insert).
  - Without the detour (feature `quests.changes` off) grants fall back to a queue push from Kiln's program and
    revoke / set answer unavailable.
- **Change events**: the change lists of the step are read in Post and diffed against Kiln's shadow of each map, so
  changes made after the queue apply in the same step (query triggers call `KnowledgeApplyOp` directly, 0xa2ed6e) count
  too. Loads are not events: the world's shadow is filled at the world's first knowledge update (the save is parsed
  by then), a player's when the block goes valid (empty) and again at the game's mark of a character's record. `0x9a1110`
  writes the record straight into the map (no change list, no version bump) and raises a flag at `block.valid + 1`. The
  game's knowledge update takes the flag down in its step (`0x9a48e0`): it clears the change list and leaves one entry,
  byte 12 = 2, with a version bump, so the whole map goes to the client. That entry is the baseline: the flag is already
  down when Kiln's Post runs (the first version of this read the flag, and every real join reported the record as gains:
  978 `changed` lines for one character).
- **While the world loads**: `update_knowledge_system_server` does not run until the world runs and the maps read empty.
  Changes submitted before that wait for its first run (up to ~10 minutes) instead of failing after 50 steps;
  `Status.Applying` tells. Read after `ServerStartedEvent`.
- **Program `kiln_knowledge`** (kiln.world, SYSTEM, host only, events_in `ServerSelectDialogOptionEvent`, singletons
  read `G38Knowledge`, write `KnowledgeTriggerQueue`): the dialogue select / stop events; the fallback grant push.
- **Holds** (security, listeners): two mid hooks, both only active when needed:
  - before the `KnowledgeQueuePush` of `handle_knowledge_trigger_input` (0x1bc216): the client's operation is
    recorded; with the veto it is neutralised in place (id 0: the game drops unknown ids and still consumes the input);
  - after `FindDialogLine` in `unlock_knowledge_from_dialog_option_input` (0x1fb478): the line's operations and its
    "heard" id are recorded and the game's push is skipped (rax = 0).
  A held entry is decided in Post: by a listener (`decide`) or its default; allowed operations are pushed into the
  game's queue (applied in the next step, with the player's context, as the game would have).
- **Names**: built from the game's data at the world's first steps: `NpcCollection` (via `NpcRegistry`),
  `JournalRegistryResource` (via `g38_journal::JournalRegistry`), `GameKnowledgeQueryResourceDb` (via kiln.assets: the
  game's own resource of that type, as the game finds it; since 0.2.0-dev.32.15 by type, not by a fixed GUID; a mod's
  new resource of that type is never taken for it; none or more than one of the game's gives no query names, with a
  warning), dialogue lines (via kiln.gamedata, on demand). Texts are loca tags
  (client data): the server has no quest names.
- **Fail soft**: six sigdb features; a missing part answers `KILN_ERR_UNAVAILABLE`; with `quests.knowledge` off the
  service is not published. Every call into the game and every read of game memory is SEH-guarded.
- **Layouts from the build** (since 0.2.0-dev.32.15): the boot build's resources (the knowledge maps and objects, the
  journal, the NPC collection, NPC templates and dialogue lines, `KnowledgeQueryData`) are read and written with the
  running build's own layout: every field offset, struct size, base class and enum number (`KnowledgeType`,
  `KnowledgeQueryDataType`, `CompareOperator`) by name through kiln.types, and where a `BlobArray` keeps its count from
  the game's own static-map lookups (sigdb `quests/blob.count`, probe `@quests/StaticFind.blob`; no feature's input:
  without it only the parts that read it are off, with its name, and `Knowledge.Objects` is empty (`ShareStatus.Objects`
  false, its `Reason` naming it), while knowledge itself stays on). The layout is read once every service is loaded
  (`ensure_layout`, at `on_ready` and before any build). A part that does not read (a name missing, a field of another
  size, a base class changed) is off with its reason, and only what needs it refuses with that reason ("the game's
  journal layout does not read on this build (keen::JournalEntryResource.voiceover is missing)"): nothing is built with
  an older layout. All seven supported builds give the same values as the literals they replace
  (`native/services/quests/tests/quest_layout_types_test.py --exe <static copy> ...` proves each name on each exe
  without running it).
  The same layout reads the game at run time: the catalog (NPC roster, journal, named queries), `info` (an object's
  experience and skill points), dialogue lines' requirements and unlock operations, the dialogue event records, the NPC
  roster's unlock spans (`npc`) and a query you pass to `query`, which is written into the game's `KnowledgeQueryData`
  with the game's numbers for its type and comparison, looked up by name (`KILN_KNOW_Q_*` and `KILN_KNOW_CMP_*` stay
  Kiln's own numbers). A part that does not read turns off only what reads it, with the reason in a warning line. The
  Mother Flame's level (`flame_status`, `flame_set`, `WorldProgress.SetFlameLevel`) reads the `Level` attribute's fields
  by name too, and where the game's `AttrFind` returns the attribute's info and the info's storage slot from the game's
  code (sigdb feature `quests.flame`); without them the flame is off with its reason.

## Names
| Name | Means |
|---|---|
| `0x1234abcd`, `305441741` | that knowledge id |
| `npc:<debugName>`, `npc:<debugName>.unlock` | the NPC's unlock requirement (`npc:NPC_Workshop_Bard01.unlock` = world Bool `0xff6000e2`) |
| `quest:0x<entryId>` | the quest's "rewarded" player Bool (`quest:0x8755c335`, "Alchemist Needs Shelter") |
| `quest:0x<entryId>.step<n>.visible` / `.done` | step n's visibility / completion requirement (knowledge if Simple*, else a query) |
| `query:<name>` | a named query of the query db (5,296; `query:NPC_Alchemist_Hint01_HAS_Shelter_Journal`) |
| `line:<template>/<option\|init\|transition\|farewell><k>` | dialogue line k of that list in the template's `NpcDialog` (its id is its "heard" knowledge) |
Names are case-insensitive. A query name resolves to a query (`IsQuery`): it can be evaluated, not granted.
`Journal.Quests()` and `Knowledge.Catalog(...)` list the catalog.

## C#
Reference Kiln.Quests (and Kiln.Players for `Player`) as other services:
`<ProjectReference Include=".../managed/services/Kiln.Quests/Kiln.Quests.csproj" Private="false" ExcludeAssets="runtime" />`.

```csharp
using Kiln;

// unlock a vanilla NPC for everyone (world knowledge), read it back, take it away again
var r = await Knowledge.World.Grant("npc:NPC_Workshop_Bard01.unlock");   // r.Before 0, r.After 1
bool unlocked = Knowledge.World.Has("npc:NPC_Workshop_Bard01");          // the NPC's unlock requirement
await Knowledge.World.Revoke("npc:NPC_Workshop_Bard01.unlock");

// a player's knowledge (while they are on the server)
await Knowledge.Grant(player, "quest:0x8755c335.step1.visible");          // shows the step in their journal
var s = Knowledge.For(player).Get(0x88b160c1);                            // KnowledgeState, null if not a player object
foreach (var q in Journal.States(player.Entity)) if (q.Started) Log.Info(q.ToString());

[Subscribe] void OnChanged(KnowledgeChangedEvent e) => Log.Info(e.ToString());     // "world 0xff6000e2 (npc:…): 0 -> 1"
[Subscribe] void OnLine(DialogueLineEvent e) { if (e.Action == DialogueAction.Start) Log.Info($"{e.Player?.Name} picked 0x{e.LineId:x8}"); }
[Subscribe] void OnLineKnowledge(DialogueKnowledgeEvent e) { if (e.LineId == 0x1234abcd) e.Cancel(); }  // keep a vanilla quest from starting
```

| Member | Threads | Notes |
|---|---|---|
| `Knowledge.Available`, `Status` | any | `KnowledgeStatus`: the six parts, the program, sizes, catalog counts, counters, `QueueMax`, `Reason`, `Applying` (the game's knowledge update has run in this world: the save's knowledge is in the maps) |
| `Knowledge.World`, `Knowledge.For(player)` | any | `KnowledgeScope` of the world map / a player's map |
| `scope.Get(id\|name)` | tick | `KnowledgeState {Target, Id, Value, Type, Present, NewMask, Step}`; null when the id is not an object of that kind of target; `NotSupportedException` when the player is not in game |
| `scope.Has(id\|name)` | tick | value != 0; a name with a requirement (NPC unlock, quest step, `query:`) is evaluated with the game's evaluator |
| `scope.List()` | tick | every set id of the map, as `KnowledgeState`s with each object's `Type` (Bool, Counter, Flags: the same per-build objects `Knowledge.Info` and `Knowledge.Objects` read) and `NewMask`. Since 0.2.0-dev.32.14 (before, every listed `Type` was `None`): an id whose type cannot be read (the map holds an id this build has no object of that target for, or the objects did not read) is `KnowledgeType.Unknown` with `TypeReason` saying why, never `None`; `NotSupportedException` when the player is not in game |
| `scope.Grant(id\|name, value = 1)` | any (names: tick) | the game's apply: Bool set, Counter + value, Flags flag number `value`. Player grant of a twin also sets the world object (game rule). XP: the game's |
| `scope.Revoke(id\|name, flag = -1)` | any (names: tick) | value 0 (Flags: one flag, -1 all). Direct write; clients erase it; not saved. That id only: what the game already did because of it stays (see "Lab") |
| `scope.Set(id\|name, value)` | any (names: tick) | exact value, direct write (no XP, no trigger event). The state keeps the save's mark, so the game's journal does not notify for it: docs/re/quests.md "Notifications" |
| `Knowledge.Grant/Revoke/Has/Get(player, name)` | as above | shortcuts |
| `Knowledge.Info(id)` | any | `KnowledgeInfo`: world / player / twin, types, expected flags, XP id, skill points |
| `Knowledge.Query(target, query, mode)`, `TryQuery` | tick | the game's evaluator; `target` 0 = world (player queries throw `ArgumentException`); `KnowledgeMode.Shared/Player/Personal`; a `Type` or `Compare` that is none of its enum's names (a cast number) throws `ArgumentException` since 0.2.0-dev.32.15 (`TryQuery`: null) |
| `Knowledge.Resolve(name)`, `TryResolve`, `NameOf(id, query)`, `TryParseId` | tick (raw ids: any) | names above; `KnowledgeName {Text, IsQuery, Id, Requirement}` |
| `Knowledge.Catalog(KnowledgeCatalog.Npcs\|Quests\|Queries)` | tick | the catalog's names (all 35 NPCs; the 7 without an unlock have `Id` 0 and do not resolve) |
| `Knowledge.Npcs`, `FindNpc(name)` | tick | `KnowledgeNpc {DebugName, NpcId, Unlock, Unlocked (NpcRegistry), Workshop, SummonItem}` |
| `Knowledge.Submit(op, target, id, value)` | any | the raw request |
| `Knowledge.Security.Current / Apply(settings, save) / Allow(ids)` | any (save: tick) | the checks below |
| `Journal.Quests()`, `Find(name\|id)` | tick | `JournalQuest {EntryId, NameTag, Source, Type, IsMain, IsTutorial, Steps, RewardExperience, RewardItems}`, `JournalStep {Visible, Done, MapMarkerTag, ...}` |
| `Journal.State(target, quest)`, `States(target)` | tick | `JournalQuestState {Steps (Visible?, Done?), Started, Completed?, Rewarded?}`; target 0 = world (player queries: null) |

Changes return `Task<KnowledgeResult>` (`Ok`, `Status`, `Before`, `After`, `Changed`, `Steps`, `Reason`, `Request`):
applied in the next server-world step inside the game's knowledge update, completed on the tick thread right after
(~40-80 ms; while the world loads, at its first knowledge update). Game reasons (player left, already set: `Changed` false) come back in the result; unknown ids, missing
flags, query names and bad arguments throw. Requests still queued when the world stops complete with an unavailable
result; new submissions after the stop are refused as unavailable rather than left waiting in the queue.
A request and a catch-up belong to the character that plays the entity when they are made: if it leaves first, they end with
"player left", also when another character gets the same entity right after.

### The journal on a joined client (since 0.2.0-dev.33.17)
Everything above reads the server world, so it works on a dedicated server or the host. A client that joined someone
else's server has no server world, but the game keeps its own copy of the knowledge its journal shows (the client
world's `G38Knowledge`, filled from what the server sends). `LocalJournal` reads that copy through the client's own
journal code, the same code the game's journal and quest pages call (kiln#329, asked for by sdfox945 for Embervale
Minimap). A client-only mod can show what the player has found without a server part. It is read-only. Nothing is sent
to the server, and the client only sees what the server has sent it.

```csharp
using Kiln;

// once (any thread): the requirements to follow, in the order the states come back
var lore = LocalJournal.Watch(pageIds.Select(KnowledgeQuery.IsSet), KnowledgeMode.Shared, "Embervale lore pages");

// every frame or on a timer: cheap until something changed
ulong seen = 0;
void Poll()
{
    if (lore.Revision == seen) return;
    var r = lore.Read();                  // one state per query, all from one read
    seen = r.Revision;
    if (r.Status != LocalJournalStatus.Ready) { Log.Info(r.Reason!); return; }
    Log.Info($"{r.MetCount} of {r.States.Count} lore pages found");
}

lore.Dispose();                           // or leave it: it ends when the mod unloads
```

| Member | Threads | Notes |
|---|---|---|
| `LocalJournal.Watch(queries, mode, displayName)` | any | Give at least one `KnowledgeQuery` with a nonzero id and a valid type and comparison. The journal pages use `Shared` and player quests use `Personal`. Bad queries throw `ArgumentException`. An unloading mod, a failed native allocation or unavailable mod unload tracking throws `InvalidOperationException`. A missing service (before 0.2.0-dev.33.17) or a previous evaluator fault throws `KilnUnavailableException`. Older hosts can still refuse more than 4096 queries per watch (`ArgumentException`), a mod's 65th watch or a query past 65536 across all mods (`InvalidOperationException`). |
| `LocalJournal.Available` | any | kiln.knowledge has these reads; whether this process can answer shows in a watch's `Status` |
| `watch.Revision`, `watch.Status` | any | cheap: no copy. `Revision` moves whenever a state changes and when the states go back to `Unknown` (the world stopped or changed) |
| `watch.Read()` | any | `LocalJournalReading {Status, Reason, Revision, KnowledgeVersion, States, Queries, MetCount, IsMet(i)}`; all states from one read, never half old and half new |
| `watch.Dispose()` | any | stops the reads |

`LocalJournalState`: `Met`, `Unmet`, or `Unknown` (not read yet, or the game could not answer that query: an id this build
does not know, a named query the client cannot evaluate). `LocalJournalStatus`:
- **Ready** means the states come from a complete read at the reported `KnowledgeVersion`.
- **Reading** means the first complete read is still pending. Every state is `Unknown`.
- **NoWorld**: main menu or loading. Every state is `Unknown`.
- **Off**: `Reason` says why. A dedicated server has no client journal (use `Knowledge.Query` there). The build's
  client may lack the journal code (capability `quests.local_journal`), or the game's journal code faulted once, which
  turns the reads off until the game restarts. A watch that was disposed or whose mod unloaded is Off too.

When the client world stops, each watch becomes `NoWorld`. Reads start over in the next world, even when the game
reuses the same memory.

**Cost and freshness.** Mods can create any number of watches and queries that fit in memory and the API's count
fields. Each watch keeps a copy of its queries until disposal or mod unload. Watches share a budget of 4096 journal
queries per client step across all mods. This is the former per-watch limit, still named `LocalJournal.MaxQueries`.
Watches take turns. A watch with up to 4096 queries runs in one step once it gets a turn. Larger watches keep a
second state buffer and take at least one step per 4096 queries, rounded up.

Kiln only publishes a complete read at one knowledge version. If the version changes during a read, Kiln discards
that work and starts the watch again. **A watch can stay stale indefinitely** if the version keeps changing before
the watch can finish its turns. In that case a new watch stays `Reading`. A watch with a previous result stays
`Ready` with that result and its older `KnowledgeVersion`. The revision changes on the first complete read or
when the states change. A new version with identical answers leaves the revision alone.

It works the same on a hosting client: there it reads the host's own client copy, not the server world. How the
client's code was found, and the static proof on every client build: [docs/re/quests.md](../../re/quests.md) "The
joined client's journal". The C side: `KilnKnowledgeApi.local_watch` / `local_read` / `local_unwatch` (appended at 336
in 0.2.0-dev.33.17; check `header.size` first). It
matches every client build's code. In the game (Maskinen's check, 0.2.0-dev.33.24, game build 1326332, kiln#329) all
10,910 knowledge ids matched the server in Shared and Personal watches when hosting, and so did every id the server's data
has when joined to a dedicated server. New grants arrived about 250 ms later. 12 ids are only in the client's data, not in
the dedicated server's: they read `Unmet`. Lore collected in ordinary play shows up live: a player joined to a dedicated
server saw a watch go from 167 to 169 of 474 requirements while playing (sdfox945's check, 0.2.0-dev.33.26, client build
27410447, kiln#329).

### Per-NPC dialogue snapshot on the client (since 1.0)
`LocalNpcDialogue` gives a client mod a read-only snapshot of what a loaded NPC currently has to say (kiln#435): its
overhead hint kind, its eligible dialogue options, whether each option has already been heard, and whether each option
is tied to a journal quest. Nothing is written to game memory, nothing is sent to the server, no dialogue menu is
opened, and no topic is marked as heard. It works in solo play, hosted worlds, joined worlds, and on a dedicated server
without any mod installed there.

```csharp
using Kiln;

// Subscribe once (or compare LocalNpcDialogue.Revision on your own timer):
LocalNpcDialogue.Changed += rev =>
{
    foreach (var npc in LocalNpcDialogue.LoadedNpcs())
    {
        var snap = LocalNpcDialogue.Read(npc);
        if (snap.IsReady && snap.HasUnheardQuestConversation)
            Log.Info($"{npc}: overhead={snap.OverheadHint}, options={snap.Options.Count}");
    }
};
```

| Member | Threads | Notes |
|---|---|---|
| `LocalNpcDialogue.Available` | any | True when `kiln.knowledge` exposes the 1.0 client NPC dialogue reads |
| `LocalNpcDialogue.Status` | any | Aggregate readiness: `Off`, `NoWorld`, `Unknown`, `Ready` |
| `LocalNpcDialogue.Revision` | any | Cheap monotonic revision; moves only when a loaded NPC's eligible options, overhead hint, heard state, or the client world/character changes |
| `LocalNpcDialogue.Changed` | client tick | Raised with the new revision when `Revision` moves; polling stops when no handlers remain, and mod handlers detach automatically on mod unload |
| `LocalNpcDialogue.LoadedNpcs()` | any | Client entity ids of all NPCs currently in the game's dialogue record map (bounded by loaded NPCs) |
| `LocalNpcDialogue.Read(EntityId npc)` | any | Complete `LocalNpcDialogueSnapshot` in one call: `Status`, `Reason`, `Revision`, `KnowledgeVersion`, `OverheadHint`, `StrongestOptionHint`, `EligibleHintMask`, `IsFlame`, `HasQuestConversation`, `HasUnheardQuestConversation`, `DataIndexed`, `Options` |

**How quest association is computed.** The game does not store a "quest" boolean on dialogue options (for example, a
quest-starting Barber option carries `LocalNpcDialogueHint.Hint` rather than `Attention` or `MainQuest`). Instead,
Kiln indexes `JournalRegistryResource`, `GameKnowledgeQueryResourceDb` (expanding nested named `Extern` queries with
cycle protection), and `TemplateResource`s with `NpcDialog` from `kiln.assets` on the client. An eligible option has
`IsQuestRelated == true` and lists the matching sorted `QuestIds` (`JournalQuestResource.entryId`) whenever its
requirement query, any of its `knowledgeUnlockOperations`, or its own `optionId` (heard mark) is referenced by any
journal quest step's `visible`, `done`, or `progressStepsRequirement` query. Because `QuestIds` are exposed on every
`LocalNpcDialogueOption`, a mod can inspect or filter the exact quest(s) linked to an option.

**Heard state.** Matching the game's `ui_dialog` program, an option counts as heard only when its `optionId` holds in
both Shared and Personal scopes on the client's `G38Knowledge` copy. For options with a nonzero static `uiHintType`,
the game clears the live hint to `None` when heard, so Kiln reads it in O(1) without calling the evaluator. For options
with static hint `None`, Kiln calls `quests/LocalQueryEval` in both scopes and caches the result per client
`KnowledgeVersion`.

**Bounds and cache lifetime.** Work is bounded by the NPCs currently loaded in the client's `G38UiPlayData` dialogue
record map and runs only after a mod calls `LocalNpcDialogue`. `LocalNpcDialogue.Read` and `LoadedNpcs` reuse cached
immutable snapshots while `Revision` is unchanged, so polling every frame allocates nothing when nothing changed. A map
resize or edit seen mid-read retries on the next client step instead of faulting. All cached NPC records and heard
answers are dropped immediately on client world stop/start, character switch, and entity despawn. On a dedicated server
or a build without capability `quests.local_npc_dialogue`, `Read` returns `LocalNpcDialogueStatus.Off` with a
plain-English `Reason`. The C ABI appends `local_npc_dialogue_summary` (368) and `local_npc_dialogue_read` (376) to
`KilnKnowledgeApi`. Static RE evidence across all 7 client builds (26404966 to 27410447):
[docs/re/quests.md](../../re/quests.md).

**Live-game status.** `LocalNpcDialogue` has been verified statically against all 7 client builds and in host/managed
unit tests; it has not yet been tried in a live game client.

### Which NPC runs which workshop
Already readable (confirmed for the GreeneyeDS ports in 0.2.0-dev.32.12; nothing new was needed). `KnowledgeNpc.Workshop` is
the workshop id the game's NPC resource names (0 for an NPC without one), the same id the recipe reads use:
`Gameplay.WorkshopRecipes(workshop)` lists what that workshop crafts and `Gameplay.Recipe(id).Workshop` gives it back
(0 there is hand crafting, not an NPC). `Stations.WorkshopName(workshop)` names it. From a villager in the world:
`Villagers.Of(entity).NpcId` matches `KnowledgeNpc.NpcId`. All tick thread. Test: `NpcWorkshopLinkTests` (Kiln.Contract.Tests).

```csharp
// the recipes the blacksmith's workshop runs, and the NPC behind a recipe
var smith = Knowledge.FindNpc("NPC_Workshop_Blacksmith01");
if (smith is { Workshop: not 0 })
    foreach (var id in Gameplay.WorkshopRecipes(smith.Workshop))
        Log.Info($"{Stations.WorkshopName(smith.Workshop)}: {Gameplay.Recipe(id)?.Outputs.FirstOrDefault()}");
KnowledgeNpc? CrafterOf(uint recipe) =>
    Gameplay.Recipe(recipe) is { Workshop: not 0 } r ? Knowledge.Npcs.FirstOrDefault(n => n.Workshop == r.Workshop) : null;
```

### Events (posted on the tick thread, one step after the game's step; built only with subscribers)
| Event | When | Cancel / result |
|---|---|---|
| `KnowledgeChangedEvent {Target, IsWorld, Player, Id, Name, OldValue, NewValue, Type, Request, ByKiln, Gained, Lost, Step}` | a value changed in the world map or a player map (game or Kiln; `Request` = the Kiln request) | not cancelable (revoke to undo) |
| `DialogueLineEvent {PlayerEntity, Player, Npc, LineId, Action Start\|Stop, IsFarewell (0), IsMissingRequirement (1), Step}` | the game's `ServerSelectDialogOptionEvent` (a line picked / stopped) | not cancelable |
| `DialogueKnowledgeEvent {PlayerEntity, Npc, LineId, Operations, RequirementFailed, TooFar, CheckError, Distance, ChecksOn, DefaultApplies}` | a line's knowledge is held: while someone subscribes (that is the opt-in; Kiln holds every line's knowledge for up to 8 steps, normally 1) or with `checkDialogue` | Cancel / `Deny()` drops it; `Allow()` runs it even if a check failed; default: runs unless `checkDialogue` and a check failed |
| `KnowledgeRequestEvent {PlayerEntity, Player, Id, Name, Type, Value, Held, Step}` | a client sent `TriggerKnowledgeAction` | only with `vetoClientKnowledge` (`Held`): `Allow()` applies it, Deny / Cancel / default drop it. Without the veto it already went through (report only) |
| `ExperienceWithheldEvent {PlayerEntity, Player, Kind Knowledge\|QuestReward, KnowledgeId, DisplayName, Category, ExperienceId, Amount, Source, AmountKnown, Entries, Step}` | since 0.2.0-dev.32.17: the experience guard kept XP from a player (`WithholdExperience`): one per knowledge id whose XP it cut, one per quest reward amount ([held XP per id](#what-the-guard-held-since-020-dev3217)) | not cancelable (already happened) |

## C
```c
#include "kiln_knowledge.h"   /* native/services/quests/ */
const KilnKnowledgeApi* K = api->service((KilnStr){KILN_KNOWLEDGE_SERVICE, 14}, 1);
KilnKnowledgeName n = {sizeof n};
if (K && K->resolve((KilnStr){"npc:NPC_Workshop_Bard01.unlock", 30}, &n) == KILN_OK) {   /* tick thread */
    uint64_t req; K->grant(owner, 0 /* world */, n.id, 1, &req);           /* or submit() with a callback */
}
KilnKnowledgeState s = {sizeof s};
K->get(0, 0xff6000e2, &s);                                                  /* s.value, s.type, s.present */
uint8_t holds; KilnKnowledgeQuery q = n.query; K->query(player, &q, KILN_KNOW_MODE_PLAYER, &holds);
```
| Function | Threads | Notes |
|---|---|---|
| `status` | any | `KilnKnowledgeStatus` (296 B) |
| `info(id)` | any | `KilnKnowledgeInfo`; NOT_FOUND: unknown id |
| `get(target, id)`, `list(target, out, cap, &count)` | tick | NOT_FOUND: not an object of that target; UNAVAILABLE: no world / player not loaded. `list` gives `KilnKnowledgeEntry {id, value}` only |
| `submit(owner, &request, &id)`, `grant`, `revoke`, `result(id)` | any | `KilnKnowledgeRequest {op GRANT/REVOKE/SET, target, id, value, callback}`; the callback runs on the tick thread (Post of the apply step); the last 256 results are kept |
| `query(target, &q, mode, &out)` | tick | the game's evaluator; INVALID_ARGUMENT: a player query for the world, or a `compare` or `type` outside `KILN_KNOW_CMP_*` / `KILN_KNOW_Q_*` (since 0.2.0-dev.32.15) |
| `resolve(name)`, `name_of(id, kind)`, `catalog_count/at`, `journal_quest/step`, `npc` | tick | catalog. `npc`'s `unlocked` is 0xff (unknown) for every entry of an unsupported roster (more entries than this side's maximum, 64 or 128: the game's value then holds two entries per bit), with an error line and `status.reason` "unsupported roster: …"; a collection that reads more than 4,096 entries is damaged: not listed (NOT_FOUND as for an empty roster), with an error line and `status.reason` "the NPC roster is damaged …" |
| `events(after, out, cap, &n)`, `last_seq` | any | ring of 4,096 `KilnKnowledgeEvent` (64 B): CHANGED, DIALOGUE, CLIENT, DIALOGUE_HELD, RESOLVED, ROSTER (since 0.2.0-dev.29: a roster entry's unlock state between two snapshots of one world; target = world kind, npc = generation, id = NpcId, old/new 0/1, extra = knowledge version, request = revision) |
| `held_ops(held)`, `decide(held, ALLOW/DENY/DEFAULT)`, `listen(kinds)` | any | holds (Kiln.Quests' pump uses them) |
| `settings`, `configure`, `allow(ids, n)` | any | security settings (configure lasts until the file changes) |
| `roster_world(kind, &gen, &readiness)` (+240), `roster_budget(kind, gen, &info)` (+248), `npc_unlock_at(kind, gen, id, &reply)` (+256) | any | appended in 0.2.0-dev.29 (table 264 B; check `header.size`): the roster's snapshots per world, kind 0 server / 2 client, a token = the core session's counter of that kind; `KilnCapacityInfo`, `KilnNpcUnlockReply` (40 B), readiness `KILN_NPC_UNKNOWN_ID` (7). See [npcs.md](npcs.md#the-rosters-size-since-020-dev29) |
| `share_status`, `object_count/at(kind, …)`, `catchup_start/status/cancel`, `experience_guard(owner, player, ids, n)` (+264 .. +312) | any (`experience_guard`: tick) | appended in 0.2.0-dev.32.13 (table 320 B): [shared progression](#shared-progression-since-020-dev3213); `KILN_KNOW_REQ_NO_EXPERIENCE` on a grant request; `KilnKnowledgeResult.experience`, `experience_dropped` |
| `list_states(target, out, cap, &count)` (+320) | tick | appended in 0.2.0-dev.32.14 (check `header.size`): `list` with each id's type and "new" markers, `KilnKnowledgeListState {id, value, type, type_reason, new_mask}` (12 B). `type` comes from the target's static object, as `info` reads it; `KILN_KNOW_NONE` with `type_reason` `KILN_KNOW_TYPE_NO_OBJECT` (no object of that target with that id in this build) or `KILN_KNOW_TYPE_UNREAD` (the objects did not read). Same count, BUFFER_TOO_SMALL and UNAVAILABLE as `list` |
| `experience_guard_ex(owner, player, ids, n, &refusal)` (+328) | tick | appended in 0.2.0-dev.32.14 (table 336 B; check `header.size`): `experience_guard`, and which refusal a `KILN_ERR_UNAVAILABLE` was: `KILN_KNOW_GUARD_NOT_READY` (quest rewards not guarded here and the journal not read yet: a wait, it passes once `KilnKnowledgeShareStatus.guard_ready` is 1), `NOT_IN_GAME`, `OFF` (the guard does not work here), `QUEST_REWARD` (a quest's entry id without `quest_guard`); `KILN_KNOW_GUARD_OK` for every other result. `refusal` may be null. `KilnKnowledgeShareStatus` is 232 B since then (`guard_ready` at 224) |
| `experience_guard_get(owner, player, out, cap, &count)` (+360) | any | appended in 1.0 (table 368 B; check `header.size`): the ids `owner` withholds the XP of for `player` as the guard holds them now (its last accepted `experience_guard`, sorted, each once); `count` 0 once released or dropped (the player left, the world stopped, a fault turned the guard off, the owner unloaded). `BUFFER_TOO_SMALL` with the first `cap` written; `out` may be null with `cap` 0. `KnowledgeScope.WithheldExperience` reads it |

## Security (opt-in; `kiln/config/knowledge.json`)
```jsonc
{
  "vetoClientKnowledge": false,   // hold and drop knowledge the clients send (TriggerKnowledgeAction) unless allowed
  "allowClientKnowledge": [],     // ids or names that pass the veto
  "checkDialogue": false,         // run a dialogue line's knowledge only if its requirement holds and the player is near
  "dialogueRange": 12.0,          // metres (0: no distance check)
  "logClientKnowledge": true      // log each distinct client-sent id once
}
```
The native service reads the file at boot and within ~4 s of a change (no managed mod needed); Kiln.Quests registers
it as Kiln's config "knowledge" (comments, launcher schema). `Knowledge.Security.Apply` changes it at run time.
- **The gap** (C§7.3, Q§2.5): a modified client can unlock any knowledge (quests, NPCs, recipes, achievements' inputs)
  by sending `TriggerKnowledgeAction`, and can run any dialogue line's knowledge of any NPC from anywhere by sending
  its id. The vanilla game trusts both.
- **vetoClientKnowledge risk**: the **vanilla client sends some knowledge itself** (tutorial and UI progress is the
  expected case; which ids is client checklist K4). With the veto on and those ids not allowed, that progress is
  dropped: tutorial hints may repeat or tutorial journal entries never complete. Turn on `logClientKnowledge`, play
  the normal paths once, put every logged id into `allowClientKnowledge`, then enable the veto.
- **checkDialogue risk**: a line whose requirement the server evaluates differently from the client (personal
  progression edge cases, runtime queries the server sees later) loses its knowledge; the knowledge arrives one step
  later than without the check. The NPC's answer (animation, texts) is the client's and is not affected.

## New knowledge ids for mods
Built: a mod declares them in `quests/*.json` (`"knowledge"`) and the boot build rebuilds `GameKnowledgeResource`; see
[npcs.md](npcs.md). Way 1 of the old design held: every lookup reads `*(*(registry + 8) + 0x10)`, which is the resource service's copy,
and a kiln.assets override registered right after the service starts reaches it. Names: `<mod>:<name>` (`Knowledge.Resolve`), ids:
`NativeIds.Knowledge(mod, name)`. A server-only mod can use them with vanilla clients, which store ids they do not know and use none of them (Q§4).

**Mods' recipes (since 0.2.0-dev.32.3).** Every recipe a mod registers gets the player object the game's own recipes have
(flag 0 seen, flag 1 crafted) from the next start, so the crafting menu's "new" mark clears on it and a `TrackCrafted`
recipe's "crafted once" works, with nothing in the mod. kiln.content records the ids
(`kiln/data/kiln-quests/native/<mod>.recipes.json`), and the boot build adds them as its last layer
(`bootpack:kiln-auto-knowledge`), after every mod's own knowledge. An id already there is skipped, and a failure of that
layer is a warning. **Mods' items (since 0.2.0-dev.33.4):** the same file lists every item a mod registers (`"items"`), and the
same layer gives each the player object the game's items have (Flags, every flag, one knowledge per flag, no XP) and the
ItemKnowledge row, so the backpack's "new" diamond clears on it even when no `KnowledgeBlock` tracks it (a tracked item had
both since 32.36; [content.md](content.md) "New marks"). The objects have no names (`Knowledge.Resolve` does not list them). They show as
`KnowledgeChangedEvent`s / `KnowledgeRequestEvent`s for the recipe's id when a player hovers or crafts it, and for the item's id
when a player picks it up, uses it or looks at it.
[content.md](content.md) "New marks", Q§2.7.

**Other mods' writes to the table (since 0.2.0-dev.32.14).** Once Kiln serves its own `GameKnowledgeResource`, the game
reads Kiln's copy. That happens with any mod knowledge, any recorded recipe, or a data pack's `knowledge.skillPoints` or
skill-point family edit. Another mod that writes the game's copy through the resource service's own index still writes
the old copy. Examples are a ShroudForge Lua mod under hosted ShroudForge (UTL's skill points per root and well) and a
native DLL. From 32.4 to 32.13, such a write reached nothing whenever any Kiln mod had a recipe record (the player report
of 32.11). The game counted 1 and 3 points while UTL said 10.

Since 0.2.0-dev.32.14 Kiln's layers put the table with `KILN_ASSET_PUT_GAME_LAYOUT`. kiln.assets then carries the other
mod's later writes into the served copy, every 250 ms. kiln.players' 32-bit KnowledgePoints sum also asks for the reward
table first, so the game's join check sees a value written just before it ([assets.md](assets.md), "Overrides that keep
the game's layout"). The precedence:
- an amount a Kiln layer set (a data pack's `knowledge.skillPoints` or family edit, at the registry stage) keeps Kiln's
  value; kiln.log says so once per amount ("keeps Kiln's value");
- every other amount follows the game's copy: the archive's value, then any later write of another mod;
- the layers' appended data (the rebuilt knowledge maps, with mod objects and `unlockedSkillPoints`) is Kiln's: a write
  to the old maps in the game's copy reaches nothing, as before. The game's skill-point total reads the reward table
  (`skillPoints`), not the maps. The current `knowledge` registry writes `skillPoints[].amount` and leaves
  `playerKnowledge.values[].unlockedSkillPoints` unchanged; the latter field's purpose remains unverified.

## Kiln.Admin
| Op | Args | Answer |
|---|---|---|
| `knowledge_status` | | parts, sizes, catalog counts, counters |
| `knowledge_get` | `target` ("world", a player entity 1 to 1023 or a name; 0 is refused, the world goes by its name), `id`/`name` | `{state {value, set, type, present}, info, holds (requirement)}` |
| `knowledge_list` | `target` | `{count, entries [{id, value, name}]}` |
| `knowledge_grant` / `knowledge_revoke` / `knowledge_set` | `target`, `id`/`name`, `value` / `flag` / `value` | result `{ok, status, before, after, changed, steps, reason}` |
| `knowledge_resolve` | `name` | `{id, query, requirement, catalogName}` |
| `knowledge_npcs` | | `[{name, npcId, unlock, unlocked, worldKnowledge}]` |
| `knowledge_security` / `knowledge_security_set` | `vetoClientKnowledge?`, `checkDialogue?`, `dialogueRange?`, `logClientKnowledge?`, `save?` | the settings |
| `quests_list` | | `[{name, entryId, source, type, main, steps}]` |
| `quest_state` | `target`, `quest` | `{started, completed, rewarded, steps [{visible, done, ...}]}` |

Chat (Admin): `/knowledge <world|player> get|grant|revoke|count [id or name] [value|flag]`, `/journal <world|player> [quest:0x…]`.

## Lab
Server 26430253 (`f0d824be…`), three runs from a clean copy of the lab save (`world0.ksd`
revision 3006), restarted with `lab.sh stop` / `start`; the shutdown save wrote revisions 3007, 3008, 3009. No player
connected: everything on a player's map is client checklist K1-K4.

Start-up and catalog:
```
knowledge: layout: knowledge on, in-step apply on (revoke/set, ordered grants, change events), journal on, NPC registry on, dialogue on, client input on
knowledge: program kiln_knowledge accepted (dialogue events slot 3, queue slot 2)
knowledge: GameKnowledgeResource 0000000064253AA0 (registry data 00000000897FFF70 + 0x10) is the resource service's GameKnowledgeResource (0000000064253AA0, 917240 bytes)
knowledge: catalog: 35 NPCs (28 with an unlock requirement; NpcRegistry: 0 unlocked, version 0), 188 quests (406 steps), 5296 named queries, 4477 names
knowledge: first knowledge update of this world at step 272: world map 566 entries (the save's knowledge, the change events' baseline)
quests-test: PASS the save's load fired no change events (0 game changes so far, 567 entries in the map)
quests-test: PASS a grant submitted while the world loads (step 41) waited 231 steps for the first knowledge update
```
Persistence (`NPC_Workshop_Bard01`, world Bool `0xff6000e2`):
```
run 1  quests-test: PASS run 1: NPC_Workshop_Bard01's unlock 0xff6000e2 is not set in this world
       quests-test: changed: world 0xff6000e2 (npc:NPC_Workshop_Bard01.unlock): 0 -> 1 (Kiln request 8)
       quests-test: PASS run 1: NpcRegistry reports NPC_Workshop_Bard01 unlocked (npc_unlock_state_server followed the knowledge)
       quests-test: done: 53 PASS, 0 FAIL
run 2  knowledge: first knowledge update of this world at step 272: world map 568 entries (the save's knowledge, the change events' baseline)
       quests-test: PASS run 2: 0xff6000e2 (NPC_Workshop_Bard01) is still set after the restart (the world save kept it)
       quests-test: PASS run 2: NpcRegistry reports NPC_Workshop_Bard01 unlocked after the restart
       quests-test: changed: world 0xff6000e2 (npc:NPC_Workshop_Bard01.unlock): 1 -> 0 (Kiln request 8)
       quests-test: PASS run 2: NpcRegistry reports NPC_Workshop_Bard01 locked again
       quests-test: done: 54 PASS, 0 FAIL
run 3  knowledge: first knowledge update of this world at step 272: world map 567 entries (the save's knowledge, the change events' baseline)
       quests-test: PASS run 3: 0xff6000e2 (NPC_Workshop_Bard01) is absent after the restart (the save left it out)
       quests-test: PASS run 3: NpcRegistry reports NPC_Workshop_Bard01 locked after the restart
       quests-test: done: 51 PASS, 0 FAIL
```
Also measured:
- **A revoke undoes that id only.** The game answers the Bard's unlock by setting world Bool `0x08055951` itself (53 ms
  and 558 ms later in two runs, `changed: world 0x08055951: 0 -> 1`, no Kiln request; it stayed unset for 30 s on a world
  without the grant). It
  stays set after the revoke and after the restart, which is why run 3's map has 567 entries, not 566. This is also
  the lab's evidence that the game's own changes reach `KnowledgeChangedEvent`.
- **Settings file**: after a run-time configure, editing `knowledge.json` applied within ~4 s (`knowledge: settings:
  vetoClientKnowledge ON, ... 2 allowed ids`, one a name, one an id); `knowledge_security_set` without `save` left the file
  alone, with `save` wrote it.
- **Kiln.Admin**: `tools/nettest/kaptest.py`: 37 PASS, 0 FAIL (144 of 145 ops equal over TCP and the file bridge,
  `admin_token_rotate` skipped by design). By hand: status, resolve, get, list (`knowledge_list` 568), `knowledge_npcs`
  35, `quests_list` 188, `quest_state`, grant and revoke by id and by name; an unknown id and an unknown player refuse.

Fixed because of these runs (the first boot ended 36 PASS, 13 FAIL):
- the test ran before the world did (11 FAILs); 28 NPCs have an unlock, not 29, an error in this document and the test (2);
- the save's load fired every entry as a change (`changesSeen: 568` then; 8 now: 7 Kiln changes and the game's one);
- changes submitted during the load failed after 50 steps (they now wait);
- a run-time configure stopped the file from being re-read for the rest of the session, which contradicted this document;
- from reading `0x9a1110`: a joining player's record did not reach the shadow (a later revoke of a loaded id would have
  read 0 -> 0 and fired nothing). **Not run yet: needs a client (K1, K2).**

Not verified here: all player maps, journal display, dialogue events and holds, the client veto, replication of revoked
ids to a client. The dedicated server is the only side run: the client overlay `client.d/quests.json` resolves
(`sigdb_check.py`) but has not run in a hosted world.

## Testing
```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/quests-test -c Release -o $KILN_OUT/mods/quests-test --artifacts-path $KILN_OUT/dotnet
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any; tools/lab/lab.sh start <lab>
grep quests-test ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log    # offline checks, then persistence run 1
tools/lab/lab.sh stop <lab>; tools/lab/lab.sh start <lab>            # run 2 (still set, then revoked); again: run 3
touch ~/srv/enshrouded/labs/<lab>/kiln/control/quests-test.reset    # start the persistence runs over
echo grant > ~/srv/enshrouded/labs/<lab>/kiln/control/quests-test.live   # with a player: K1 (revoke: K2)
```
The offline part plays a joining client's record on a free player block (`Knowledge.LabRecord`: the login's activation, then the map and the record flag; the game's own update does the rest): "a character's record is the baseline: no change events", then one real change for a revoke and one for a new id. Before the fix this run reported every entry of the record as gained. Without a player the live file logs `FAIL live: no player in game` (expected). The persistence runs change the lab's
world: copy the save back and touch the reset file to repeat them from clean.

## Manual test (K1-K4)
A lab `knowledge` (Admin password in its `enshrouded_server.json`), a LOCAL character copy. Setup:
`KILN_OUT=<build dir> tools/deploy-server.sh ~/srv/enshrouded/labs/knowledge --policy any --samples`, then
`tools/lab/lab.sh start knowledge`. On join the log has `knowledge: player N: knowledge map 0 set entries`, about 3.5 s later `knowledge: player N: knowledge map M set entries from the character's record`, and no flood of changes.
- **K1 grant:** `echo grant > ~/srv/enshrouded/labs/knowledge/kiln/control/quests-test.live`: a new quest in the journal's Quests
  tab within a second; log `PASS live: grant`, `PASS live: the server's journal state follows`. If the log passes and the journal
  shows nothing, try `echo "grant quest:0xc2fbdab1" > …/quests-test.live` (the first may be hidden).
- **K2 revoke:** `echo revoke > …/quests-test.live`: the quest disappears; `changed: … 1 -> 0`. Grant, leave, rejoin: no flood, still
  there. Revoke: `changed: … 1 -> 0` must fire (untested fix). Leave and rejoin: stays gone.
- **K3 dialogue:** talk to Balthazar, pick 2 options, leave: the NPC answers normally; log `quests-test: dialogue: player N Start line …`
  per pick, `dialogue knowledge: … default applies`.
- **K4 veto:** play normal UI paths, note `client knowledge from player N: 0x…` ids. Set `vetoClientKnowledge` true in
  `kiln/config/knowledge.json`, repeat, note anything that stops working. Set `checkDialogue` true, talk nearby: `default applies`,
  no `too far`. Set both back to false.

## The contract (dev.27)

`Knowledge`, `Journal` and `WorldProgress` follow [the API contract](../modding/contract.md).

- **Capabilities.** `kiln.knowledge` and its sigdb features `quests.knowledge`, `quests.journal`, `quests.dialogue`,
  `quests.npc`, `quests.changes`, `quests.client_input`, since 0.2.0-dev.32.13 `quests.grant_no_xp`, `quests.objects`,
  `quests.quest_rewards` and the service's rows `quests.catch_up`, `quests.experience_guard`, `quests.quest_reward_guard`
  (lowered by Kiln.Quests at its start, the first service tick,
  when the service is not loaded). The world's progress lists get no row: they are built on demand from kiln.assets'
  data (`WorldProgress.PlacesReady`, `BossesReady`, `WhenReady`), and nothing throws for them.
- **Errors.** Without the service a call throws `KilnUnavailableException` naming `kiln.knowledge` (a
  `NotSupportedException`, as before); the members that throw carry `[RequiresCapability("kiln.knowledge")]`; the
  ones that answer null or an empty list without it (`TryQuery`, `WorldProgress.Survivors`, the world-progress facts
  such as `Spire.Unlocked` or `Boss.KilledBy`) do not. **Not changed:** the native answer "unavailable" (no world, the
  player is not in game, or the part is off) keeps its plain `NotSupportedException`: it is a refusal about the call's
  target as often as a missing capability.
- **Results.** `KnowledgeResult` implements `IKilnResult`: through the interface `Reason` is null when `Ok`; the
  record's own `Reason` may still carry a note then, as before.
- **Threads.** `[TickThreadOnly]` on the reads and changes of knowledge, the journal and the world's progress.

## The Gate (since 0.2.0-dev.32)

A player's knowledge is the Gate's `playerState[c:..].knowledge` list (grant and revoke through kiln.knowledge, each mod's own
grants put back at its removal) and its actions grantKnowledge / revokeKnowledge. grant and revoke keep their behaviour and
tell the Gate a mod's change for a player once applied (a noted action).

## Shared progression (since 0.2.0-dev.32.13)

What a mod that shares progress between players needs (one player's quest steps, lore and map progress copied to the
others): grants without their XP, every knowledge object in one list, a catch-up that raises a player to a set of values
over several steps, and a guard that keeps chosen ids from paying XP to a player. The idea comes from StlnG's Enshrouded
Together (a closed-source mod; only how it behaves was studied, no code of it is used). Kiln gives the mechanism; what
is shared, with whom and when is the mod's choice. Server side; every grant goes through the game's own apply inside its
knowledge update, so its query triggers, the world twin and replication run as for any grant.

```csharp
using Kiln;

if (Knowledge.ShareStatus is not { GrantWithoutExperience: true, CatchUps: true } share) return;   // the parts on this build

// one id, without the XP the game pays for it (the triggers still run)
var r = await Knowledge.For(player).GrantWith(0x88b160c1, 1, new KnowledgeGrantOptions { SuppressExperience = true });
// r.ExperienceQueued: the XP entries the grant queued (0 or 1), r.ExperienceDropped: taken out again

// what another player has, as targets: every player object the leader has set
var targets = Knowledge.For(leader).List().Select(s => new KnowledgeValue(s.Id, s.Value)).ToList();   // tick thread
var c = Knowledge.CatchUp(joiner.Entity, targets, new KnowledgeCatchUpOptions { SuppressExperience = true });
Log.Info(c.Progress.ToString());                     // "Running: 120/1450 ids (30 raised, 2 skipped), 41 grants, 0 failed"
var done = await c.Completion;                        // Done, Cancelled, PlayerLeft or Failed (+ Reason)

// while the mod shares, ids set for this player pay no knowledge XP, whoever sets them (play, triggers, grants);
// a quest's entry id (JournalQuest.EntryId) among them also keeps that quest's reward XP (ShareStatus.QuestRewardGuard)
Knowledge.For(joiner).WithholdExperience(sharedIds);  // tick thread; again at each join
// or as a result: Held, NotReady (the journal is not read yet: a world's first steps), PlayerNotInGame, Unavailable,
// QuestRewardsUnavailable; NotReady is a wait, not the guard being off
var g = Knowledge.For(joiner).TryWithholdExperience(sharedIds);
if (g.Outcome == KnowledgeGuardOutcome.NotReady && await Knowledge.WhenGuardReady() is { GuardReady: true })
    g = Knowledge.For(joiner).TryWithholdExperience(sharedIds);   // the wait ends on the tick thread
Events.On<PlayerExperienceGainedEvent>(e => { if (e.Withheld) Log.Info($"quest 0x{e.QuestEntryId:x8}: {e.Amount} XP withheld"); });
// since 0.2.0-dev.32.17: what the guard kept, per id, for knowledge XP too (ShareStatus.WithheldEvents)
Events.On<ExperienceWithheldEvent>(e => Log.Info(e.ToString()));   // "... knowledge 0x1a2b3c4d (<name>), 75 (Exploration)"

// every static object, with its type and a name to show
foreach (var o in Knowledge.Objects(KnowledgeObjectKind.Player))
    if (o.PaysExperience) Log.Info($"{o.DisplayName}: {o.Type}, experience 0x{o.ExperienceId:x8}");
```

| Member | Threads | Notes |
|---|---|---|
| `Knowledge.ShareStatus` | any | `KnowledgeShareStatus`: `GrantWithoutExperience`, `Objects`, `CatchUps`, `ExperienceGuard` (which parts work), `WorldObjects`, `PlayerObjects`, `RunningCatchUps`, `QueueLimit` (2016 of the game's 2048), `GuardedIds`, counters, `Reason`; `QuestRewardGuard` (the guard covers quest rewards), `QuestExperienceWithheld` (the XP it kept from them); `GuardReady` (since 0.2.0-dev.32.14: the guard takes ids now, false while it waits for the journal; see quest rewards below); `WithheldEvents` (since 0.2.0-dev.32.17: `ExperienceWithheldEvent` comes, [below](#what-the-guard-held-since-020-dev3217)); null without kiln.knowledge 0.2.0-dev.32.13 |
| `scope.GrantWith(id, value, KnowledgeGrantOptions)` | any | `Grant(id, value)` with options. `SuppressExperience`: the XP entries the grant queued are taken out of the step's pending XP list right after the game's apply, before the game pays them (XP the player earns in the same step for anything else stays). `KilnUnavailableException` (`quests.grant_no_xp`) when that does not work here. `KnowledgeResult.ExperienceQueued` / `ExperienceDropped` say what happened (also filled for every other grant: `ExperienceQueued`) |
| `Knowledge.Objects(World\|Player)` | tick | `KnowledgeObjectInfo {Id, Kind, Type, Flags, ExpectedFlags, ExperienceId, SkillPoints, CatalogName, DisplayName, DisplayNameSource, PaysExperience}`: every static object of that map in the game's order (empty before a world loads). `DisplayName`: the journal quest's, step's or NPC's text when the id is one of theirs, else from the catalog name or the id (derived). `Category`, `CategoryViaQuery`, `CategoryReason`: what it is for ([below](#what-each-object-is-for-since-020-dev3213)) |
| `Knowledge.CatchUp(player, values, options?)` | any | raises the player to at least these values (`KnowledgeValue(Id, Value)`: Bool 1, a Counter's count, a Flags mask), 1 .. 65,536 ids. Returns a `KnowledgeCatchUp` (`Id`, `Player`, `Progress` any time, `Completion` on the tick thread, `Cancel()`) |
| `KnowledgeCatchUpOptions` | | `SuppressExperience`; `StartNow` (do not wait for the character record); `GrantsPerStep` (0 = 256); `KeepQueueBelow` (a lower limit than `QueueLimit` for this one) |
| `scope.WithholdExperience(ids)` | tick, a player scope | replaces this mod's guarded ids for the player (empty: none). The knowledge XP of those ids is taken out whenever they are set for that player. A quest's entry id among them also withholds that quest's reward (below). The ids end when the player leaves, the world stops or this mod unloads. `KilnUnavailableException` (`quests.experience_guard`) when the guard does not work here (never for an empty list); (`quests.quest_reward_guard`) when an id is a quest's entry id and quest rewards cannot be withheld on this build. `NotSupportedException` (not the capability) when the player is not in game. Not ready yet (quest rewards cannot be withheld here and the journal is not read yet) stays the `quests.quest_reward_guard` exception of 0.2.0-dev.32.13, its message saying "not ready yet": `TryWithholdExperience` tells it apart |
| `scope.TryWithholdExperience(ids)` | tick, a player scope | since 0.2.0-dev.32.14: `WithholdExperience` with a `KnowledgeGuardResult {Player, Outcome, Reason, Ok}` instead of those exceptions: `Held`, `NotReady` (a wait: try again once `ShareStatus.GuardReady`), `PlayerNotInGame`, `Unavailable` (`quests.experience_guard` off), `QuestRewardsUnavailable`. Nothing changes on a refusal. Against a kiln.knowledge before 0.2.0-dev.32.14 not ready cannot be told apart and comes back as `QuestRewardsUnavailable` with a reason that says so. `InvalidOperationException` for the world scope or off the tick thread |
| `scope.WithheldExperience` | tick, a player scope | since 1.0: the ids this mod withholds the XP of for the player, read back: what `WithholdExperience` / `TryWithholdExperience` last set and the guard still holds, sorted, each once. Empty when this mod set none, released them, or the guard dropped them (the player left, the world stopped, a fault turned the guard off). A refused call changes nothing, so it still answers the ids of before. Only this mod's ids (`ShareStatus.GuardedIds` counts every mod's); empty for the world scope, without kiln.knowledge and on a client. Kiln asks the guard itself (kiln.knowledge's `experience_guard_get`); against an older kiln.knowledge, which has no read of the guard, it keeps a copy of each accepted set per mod and player and drops it as the guard does. `InvalidOperationException` off the tick thread |
| `Knowledge.WhenGuardReady(timeout?)` | any | since 0.2.0-dev.32.14: completes with `ShareStatus` once `GuardReady`, or the guard does not work (`ExperienceGuard` false; null without kiln.knowledge 0.2.0-dev.32.13), or after the timeout (default 10 minutes; `TimeSpan.Zero`: now) with the status of then. Checked each service tick; completes on the tick thread (at once when settled) |

A catch-up start refused as unavailable throws `NotSupportedException`: the player's knowledge may not be loaded, or
catch-ups may have become unavailable (including their owner-liveness check). The message covers both because the native
result does not distinguish them; `Knowledge.ShareStatus` gives the current service status.

**How a catch-up runs.** It waits for the world's first knowledge update and for the player's character record (it
arrives ~3.5 s after a join and is written straight into the map, which would undo grants made before it; up to 600
steps, then it starts anyway; `StartNow` skips the wait, and a record that arrives later makes it check every id again).
Then, each step inside the game's knowledge update (after the game's own queue and Kiln's single requests), it reads
each id's value when its turn comes and grants what is missing: a Bool once, a Counter the missing amount in one grant, a
Flags object one grant per missing flag the object has. Ids the player gained meanwhile cost nothing and values above
the target stay, so running the same catch-up again is safe; there are no "add" batches that would count twice. A step's
grants stay below `QueueLimit` together with the game's operations and Kiln's requests (the limit the game's own queue
keeps, less a margin), at most `GrantsPerStep` per catch-up; up to 64 catch-ups run at once, in turns. A catch-up ends
`PlayerLeft` when the player's knowledge block is released and does not resume when they come back (start a new one: ids
already reached cost no grant); `Failed` when the world stops, the game's apply faults or requested XP suppression
fails; `Cancelled` when its calling mod unloads. Grants applied before a cancel stay. `Cancel()` stops grants at once,
but its completion task is settled by the next service tick, never by an off-tick caller. Only the last 64 final native
statuses are retained; if a handle's status was evicted before its pump read it, completion is `Failed` with that reason
instead of waiting forever.

**XP-list failures.** Kiln validates both counts against their capacities and verifies that the same pending list
survived the apply. A grant requesting no XP refuses before applying if its list cannot be marked. If the list changes,
is invalid or cannot be cut after the apply, the result is not successful: its reason explicitly says that knowledge
was already applied and XP may still be paid. Kiln never guesses a count or rolls back game progress; only XP suppression
and the experience guard turn off, with a `ShareStatus.Reason`. Ordinary grants and catch-ups without suppression remain
available. A guard failure during natural play likewise turns the guard off and leaves the game's own operation intact.
Once the guard is off, whatever turned it off, nothing is withheld any more (knowledge XP and quest rewards pay, every
mod's guarded ids are dropped), and `WithholdExperience` with an empty list (a release) is always accepted, so a mod can
always clear its guard; new ids are refused.

**Quest rewards under the guard** (`quests.quest_reward_guard`). A journal quest pays its reward XP outside the
knowledge apply: when its last step is done, `trigger_quest_rewards` pushes the quest's own player Bool (its entry id,
`JournalQuest.EntryId`, the "rewarded" mark) and, once that push went in, adds each reward's amount to the player's
experience and announces it. When the entry id is guarded for that player, Kiln lets the mark through and empties the
step's list of amounts before they are paid: the quest counts as rewarded, no XP is paid and the HUD shows no XP line.
`PlayerExperienceGainedEvent` still reports each amount the game would have paid, with `Withheld = true` and the
`QuestEntryId`; paid quest rewards carry their `QuestEntryId` too. This is what covers a catch-up that lands between a
quest's last step and its rewarded mark: guard the quest ids the mod shares and the game cannot pay them again.
`ShareStatus.QuestRewardGuard` says whether it works here (feature `quests.quest_rewards` resolved, its hooks in, no
fault since). When it does not, `WithholdExperience` refuses ids that are a quest's entry id, because their reward would
still be paid, and until the journal is read (a world's first steps; while no world runs) it cannot tell which ids those
are: every id is then refused as not ready (`KnowledgeGuardOutcome.NotReady`, `ShareStatus.GuardReady` false; since
0.2.0-dev.32.14 apart from the guard being off: await `Knowledge.WhenGuardReady()` and set them again); a reward list
that does not read turns the part off (row `faulted`) and the game pays as it would. That alone does not turn the guard
off (`ExperienceGuard` stays true): the ids already held stay and their knowledge XP is still withheld; only quest
rewards pay.

**What is not there, and why.**
- No callback that runs inside the game's step for every XP gain (`return false` to cancel): managed code in the game's
  knowledge update for every grant of every player is the kind of hook Kiln keeps out of the step. The guard is the same
  decision made natively from data the mod hands over (the ids). To see XP as it is paid, subscribe to
  `PlayerExperienceGainedEvent` ([progression.md](progression.md)): observe only, after the game paid it.
- No knowledge id on `PlayerExperienceGainedEvent`: the game's XP event carries only the player, the amount and the
  source, and the knowledge path pays from a list of `{player, experienceGainId}` entries. Quest rewards get their
  `QuestEntryId` because Kiln sees the quest when it is paid (above). What the guard keeps does carry its id, for
  knowledge XP too: `ExperienceWithheldEvent` (since 0.2.0-dev.32.17, [below](#what-the-guard-held-since-020-dev3217)).
- The game's objects carry no meaning of their own (no kind, no shipped names): what an id is for comes from the data
  that names it, [below](#what-each-object-is-for-since-020-dev3213).

### What the guard held (since 0.2.0-dev.32.17)

`ExperienceWithheldEvent` says what the experience guard kept from a player, for every kind of XP it withholds: one event
for each knowledge id whose XP it took out of the game's pending list (`Kind = WithheldExperienceKind.Knowledge`:
exploring, lore, quest steps, any guarded id that pays XP when set, whoever set it) and one for each amount of a guarded
quest's reward (`WithheldExperienceKind.QuestReward`). Nothing was paid or shown to the player. Posted on the tick thread
in the step after, only while someone subscribes. `PlayerExperienceGainedEvent` is unchanged: withheld quest reward
amounts still come there too (`Withheld = true`), so existing subscribers see the same as before. To pay a held amount
after all, `Progression.AddExperience`.

```csharp
using Kiln;

if (Knowledge.ShareStatus is { WithheldEvents: true })      // kiln.knowledge 0.2.0-dev.32.17 or later
    Events.On<ExperienceWithheldEvent>(e => Log.Info(
        $"{e.Player?.Name}: {e.Kind} 0x{e.KnowledgeId:x8} {e.DisplayName} ({e.Category}), " +
        (e.AmountKnown ? $"{e.Amount} XP ({e.Source})" : "amount unknown")));
```

| Member | Notes |
|---|---|
| `PlayerEntity`, `Player` | the player (`Player` null when they left in the meantime) |
| `Kind` | `WithheldExperienceKind.Knowledge` (1) or `QuestReward` (2) |
| `KnowledgeId` | the guarded id: the knowledge id that was set, or the quest's entry id (`JournalQuest.EntryId`) |
| `DisplayName` | never null or empty: the journal quest's name for a quest reward, else the catalog name, else one made from the id |
| `Category` | the id's `KnowledgeObjectInfo.Category` ([below](#what-each-object-is-for-since-020-dev3213), e.g. `Discovery`); `Unknown` while `Knowledge.Categories` is not read |
| `ExperienceId` | knowledge XP: the experience value the id's player object pays (`KnowledgeObjectInfo.ExperienceId`); 0 for a quest reward or when the object did not read |
| `Amount`, `Source`, `AmountKnown` | a quest reward: the amount and source the game resolved. Knowledge XP: what the game's balancing table gives `ExperienceId` (its `experienceValues`, read through the game data's view `balancingTable` once per registry generation, on the first event that needs it); when that does not read, the table cannot be identified uniquely, or the source is not recognized, `AmountKnown` is false, `Amount` 0 and `Source` `None`. Invalid entries are skipped, never rounded into a valid id or amount. Kiln never guesses an amount |
| `Entries` | all XP entries cut for the player and id in the step (normally 1; 1 for a quest reward amount); repeated gains of one knowledge id are combined in one event. `Amount` is one entry's |
| `Step` | the server-world step it happened in |

Against a kiln.knowledge before 0.2.0-dev.32.17 (`WithheldEvents` false) no event comes; quest rewards are still
reported through `PlayerExperienceGainedEvent`. A step keeps up to 4096 withholdings for the events (one per player and
knowledge id, one per quest reward amount); more are counted in a warning in kiln.log, not posted. These events share the
4096-event native ring with knowledge changes and dialogue events. If that ring overwrites unread events, the next
non-empty-capacity read logs how many events were lost (withheld XP events may be among them); loss is never silent.

### What each object is for (since 0.2.0-dev.32.13)

`KnowledgeObjectInfo.Category` says what the game's own data uses an id for, `Knowledge.ObjectsIn(kind, category)` lists
the objects of one list in some categories, and `Knowledge.Categories` reports the coverage. Flags: one id can be several
things (the Alchemist's "Shelter" option sets `88b160c1`, the visibility of "Alchemist Needs Shelter": `QuestStep |
DialogueOutcome`). Server side (the registry views open there); read once per process on a background thread, a few seconds
after the world loads. This is a process-wide snapshot of static source data, not saved world or player state. Switching
worlds does not re-read it; a Partial or Off result is retained too. Restart after a game update or changes to the source
registries/resources. `WhenCategorized`'s timeout ends only that caller's wait and returns the current report (which can
still be Reading); it does not cancel or restart the shared read. There is no cancellation token, and completion does not
marshal back to the tick thread. The worker gives up waiting for object lists after 30 minutes. A server that stops before
the read ended ends it, before the game closes its data: `WhenCategorized` completes then, still Reading, and a later ask
(another world of a player's own) reads again.

```csharp
using Kiln;

var report = await Knowledge.WhenCategorized();            // starts the read; Ready, Partial (a source did not read) or Off
Log.Info(report.ToString());                               // "Ready: world 5946 objects (QuestStep 496, ...), player ..."
// back on the tick thread (Context.Scheduler.NextTick()):
var lore = Knowledge.ObjectsIn(KnowledgeObjectKind.Player, KnowledgeCategory.Lore | KnowledgeCategory.JournalCollection);
var steps = Knowledge.ObjectsIn(KnowledgeObjectKind.Player, KnowledgeCategory.QuestStep);
foreach (var o in steps)
    if ((o.CategoryViaQuery & KnowledgeCategory.QuestStep) != 0) Log.Info($"{o}: {o.CategoryReason}");   // "... via query <name>"
var unknown = Knowledge.ObjectsIn(KnowledgeObjectKind.Player, KnowledgeCategory.Unknown);   // each with its reason
```

| Category | From (the game's data, read at load) |
|---|---|
| `QuestStep` | the journal (`journalRegistry` view): each quest step's visible, done and progress requirement: its knowledge id, or every id the named query reads (nested queries followed; runtime parts such as inventory or NPC state read no knowledge) |
| `QuestReward` | the journal: each quest's own "rewarded" Bool (its entry id) |
| `WorldQuestTwin` | a `QuestStep` or `QuestReward` id that is a world object with a player twin (`KnowledgeObjectFlags.Twin`) |
| `DialogueLine` | the NPC dialogues (the `template` view's `npcDialog` components): each line's id, its "heard" knowledge (init lines and options are objects; farewell and transition lines are not) |
| `DialogueOutcome` | the same lines' knowledge operations: the ids a line sets |
| `ShroudRoot`, `ElixirWell` | the `knowledge` registry's `kind` of each skill-point reward (from the game's named queries) |
| `Obelisk`, `Spire`, `FlameShrine` | the world progress index ([world-progress.md](world-progress.md)): the obelisk achievement queries, each spire's unlock, top and beacon, each shrine's discovery |
| `Lore` | the journal's lore documents: each page's visible, done and progress requirements (tutorial pages and other collections are not counted) |
| `JournalCollection` | the journal's collections (item sets): each entry's completion, its hints (their requirements lie deeper than a view reads, so Kiln reads them from the same resource through kiln.types' reflection, `ReflectedResources`, and checks their number against the view's), a set's unlock and completion, a set's reward |
| `Achievement` | `gameKnowledge`'s achievements |
| `Item`, `Recipe` | the object whose id is an item's (`itemInfo.itemId`) or a recipe's (`recipeRegistry`): the game makes one per item and per recipe |
| `Discovery` | since 0.2.0-dev.32.17: the world progress index's map discoveries: each Bool a placement of the world scene's global chunk sets when a player comes near (trigger context `Invalid` or `Range`), when the placement's template is a named map location (`ecs::Location` with a `KnowledgeTriggerRange`, the `template` view). Source "map discoveries" |

An id no source names is `Unknown`, and `CategoryReason` says so and which sources were read; a categorized id's reason
names the first source (`quest 0x8755c335 step 1 visible`, `dialogue NPC_Workshop_Alchemist01 dialogOptions[3] sets
it`, `... via query <name>`) and how many more there are. Nothing is guessed from an id's value or its type. A source that
does not fully read makes the report `Partial` and is named with its reason. Ids already read from that source keep
their categories; unread ids stay `Unknown` unless another source names them. If no source reads, the report is `Off`.

| Member | Threads | Notes |
|---|---|---|
| `Knowledge.Categories` | any | `KnowledgeCategoryReport {State (Reading, Ready, Partial, Off), Reason, WorldObjects, PlayerObjects, World, Player (count per category; Unknown: none), Sources (KnowledgeCategorySource {Name, Read, Entries, Detail}), Seconds}`; the first ask starts the read |
| `Knowledge.WhenCategorized(timeout?)` | any | completes when read or off (default timeout 10 minutes: a world can take that long to load) |
| `Knowledge.ObjectsIn(kind, category)` | tick | `Objects(kind)` filtered: any of the flags; `Unknown`: the ones in none. `InvalidOperationException` while reading, `KilnUnavailableException` (`quests.object_categories`) when off |
| `KnowledgeObjectInfo.Category`, `CategoryViaQuery`, `CategoryReason`, `Is(category)` | | on every object `Objects` lists (Unknown with the reason "not read yet" before the read) |

**Coverage** (dedicated-server labs 2026-12-03, `quests-test`'s categories part; an object in several categories counts in
each; every source read on both builds, 1.5 s each). An offline decode of the same builds' resources (journal, query db,
dialogues, knowledge, items, recipes) gives the same categories for every object (spires and flame shrines not compared):

| Category | 26430253 world | 26430253 player | 27054986 world | 27054986 player |
|---|---:|---:|---:|---:|
| objects | 5825 | 10744 | 5946 | 10895 |
| `QuestStep` | 496 | 667 | 496 | 667 |
| `QuestReward` | - | 188 | - | 188 |
| `WorldQuestTwin` | 378 | 378 | 378 | 378 |
| `DialogueLine` | 939 | 939 | 939 | 939 |
| `DialogueOutcome` | 191 | 326 | 191 | 326 |
| `ShroudRoot` | - | 60 | - | 60 |
| `ElixirWell` | - | 18 | - | 18 |
| `Obelisk` | - | 13 | - | 13 |
| `Spire` | 24 | 31 | 24 | 31 |
| `FlameShrine` | - | 68 | - | 68 |
| `Lore` | 27 | 522 | 27 | 522 |
| `JournalCollection` | 1045 | 1361 | 1055 | 1373 |
| `Achievement` | - | 58 | - | 58 |
| `Item` | 3976 | 4155 | 4094 | 4273 |
| `Recipe` | - | 2542 | - | 2570 |
| **Unknown** | 421 | 1371 | 424 | 1374 |

`QuestStep` through a named query only (`CategoryViaQuery`): 319 world and 409 player objects on both builds. Of the 1371
Unknown player objects on 26430253, 537 pay XP when set, 198 are read by named queries none of the sources above uses
(some are both) and 695 are neither; no game data Kiln reads here says what they are for, so they stay Unknown (27054986:
1374, 537, 198, 698).

**Discovery** (since 0.2.0-dev.32.17; an offline decode of the same reads over servers 27054986 and 27094742 and client
27093864, identical on all three; not yet a lab run of `quests-test`): the global chunk has 692 placements with knowledge
triggers, every template reads, 641 of them are map locations and set 718 ids, all player objects (568 by context
`Invalid`, 168 by `Range`; all Bool), 560 of which pay XP. 528 of the 718 were `Unknown` (464 of them pay XP); the others
already had a category and now have `Discovery` too (`FlameShrine` 68, `QuestStep` 74, `JournalCollection` 35, `Spire`
17, as the flags add up). So `Unknown` falls to 846 player objects, 73 of them paying XP. Those 73 are not map
discoveries by any data Kiln reads: 3 mini-story area hints (a map marker with a trigger range but no `ecs::Location`), 2
lore texts, 3 silver loot chests, 3 quest-model lore skeletons, 1 equipment pickup and 1 NPC soul statue (each set by its
own placement, not a map location), 7 read only by map-label unlock requirements, 4 read only by named marker queries,
and 49 whose id is in no resource of the server's data but the knowledge resource itself (a byte search of every
resource). The XP source does
not tell them apart either (463 of the 464 newly categorized pay Exploration XP, one Quest XP; of the 73, 38 pay
Exploration, 34 Quest and 1 a value of source None), so they stay `Unknown`. 26430253 was not decoded.

**Native.** Table members appended at +264 .. +312 (`share_status`, `object_count`, `object_at`, `catchup_start`,
`catchup_status`, `catchup_cancel`, `experience_guard`; check `header.size`), request flag `KILN_KNOW_REQ_NO_EXPERIENCE`,
`KilnKnowledgeResult.experience` / `experience_dropped`: `kiln_knowledge.h` "shared progression". The pending XP list is
the apply's third argument + `quests/xp.list` (`{data, count, capacity, ...}`, 8-byte entries `{player,
experienceGainId}`; the per-player apply `quests/KnowledgeApplyPlayer` appends one per player object with an XP id whose
value changed): Kiln reads the count before one apply and cuts it back after. The guard's detour on
`quests/KnowledgeApplyPlayer` is installed at the first non-empty `WithholdExperience` or a mod's first write to a
`playerState` knowledge list (which needs to know what the game itself granted meanwhile), so a server that uses neither
has no hook there. Quest rewards: a detour on `quests/QuestReward` (trigger_quest_rewards' payment helper, one call
site) and a mid hook at `quests/QuestRewardPaid` (right after its rewarded-mark push succeeded: `rax` = the resolved list's
length, `rsi` its start; entries `quests/qreward.stride` bytes, the source in the first byte, the amount at
`quests/qreward.amount`), installed at load; `KilnKnowledgeShareStatus.quest_guard` / `quest_experience_withheld` (224 B;
`guard_ready` since 0.2.0-dev.32.14, 232 B); kiln.progression gets each reward through its internal table
(`quest_reward`) and posts `KILN_PROG_EVENT_EXPERIENCE_WITHHELD`. Since 0.2.0-dev.32.17 every withholding (each
knowledge id's cut entries, each quest reward amount) is noted in the hook under a leaf lock and posted to this service's
event ring in the next Post as `KILN_KNOW_EVENT_XP_WITHHELD` (flags `KILN_KNOW_WITHHELD_KNOWLEDGE` /
`KILN_KNOW_WITHHELD_QUEST_REWARD`; `extra` = the id's experience value id, `old_value` / `new_value` = a reward's amount
and source), and `KilnKnowledgeShareStatus.withheld_events` is 1 (from the reserved bytes: still 232 B). The object lists are the static maps' key arrays
(`quests/static_map.keys`, from `StaticWorldFind` / `StaticPlayerFind`). Symbols:
`sigdb/symbols/server.d/quests.json` (with `players/UpdatePlayerLevelStats` in
`sigdb/symbols/server.d/progression.json`, and `world/GetComponentByHash`, `world/GetComponentByHashWrite` in
`sigdb/symbols/server.d/world.json`).

**Capabilities.** `quests.grant_no_xp` and `quests.objects` (sigdb features), `quests.catch_up` and
`quests.experience_guard` (kiln.knowledge's rows: off without the in-step apply, the guard also when its detour failed);
`quests.quest_rewards` (sigdb feature, `sigdb/symbols/server.d/quests.json`) and `quests.quest_reward_guard`
(kiln.knowledge's row: the guard covers quest rewards); `players.xp_gained` for the event. Tests: `native/services/quests/tests/share_test.sh` (the catch-up book, the step
budget, waits and turns), `KnowledgeShareTests` (Kiln.Quests.Tests: the layouts, the handle), `KnowledgeGuardTests`
(the guard's refusals, `GuardReady`, `WhenGuardReady`), `share_runtime_test.cpp` `guard_refusals` and `withheld_events`
(since 0.2.0-dev.32.17, with `KnowledgeShareTests`' `ExperienceWithheldEvent` cases); `Discovery`: `WorldViewsTests`,
`WorldProgressTests`, `KnowledgeCategoryTests`.

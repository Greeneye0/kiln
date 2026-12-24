# Friendly NPCs and quests in the game's own UI

A mod describes in JSON what the game itself then shows, and this is the default for every quest and dialogue: new knowledge ids, quests in
the game's journal with step counters and notifications, dialogue lines in the game's NPC menu with per-language text and voice-over,
quest markers on the map, and new NPCs with a place in the game's roster (one per world, unlock rule, summon tool, beds, vendor stock).
Evidence: [docs/re/quests.md](../../re/quests.md) sections 11 and 12 and
[docs/re/creatures.md](../../re/creatures.md) section 7.8. The quest logic itself (objectives, rewards) is the
engine's, [docs/kiln/modding/quests.md](../modding/quests.md).

| Layer | File |
|---|---|
| Boot build | `native/services/quests/native_pack.cpp` (finds the files, serves the result through kiln.assets) |
| Builders | `native/services/quests/questpack.cpp` (JSON to definitions), `questbuild.cpp` (the game's resources); portable, also compiled by the tests |
| Run time | `managed/services/Kiln.Quests/Native/` (`NativeQuests`: the mirror, computed conditions, dialogue options, NPCs, markers; `NativeIds`; `NativeExport`: quests from C#), `Places.cs` (where things go) |
| Villagers | `managed/services/Kiln.Creatures/Villagers.cs` + `kiln.creatures.npc_command` |
| Format | `schema/kiln-quests.schema.json`, lint rules KL210, KL312 |
| Samples | `mods/samples/quests-sample/` (the Warden's chain), `mods/samples/NpcSample/` (Tobin: voice-over, roster, a trade, a summon tool) |
| Tests | `tools/kfc/tests/test_questbuild.py` (offline, on the client's own data), `mods/tests/quest-native-test/` (lab), `native/services/quests/tests/run.sh` (host: the boot build's stops), `mods/tests/content-stop-test/` (lab: a whole build that fails) |

## Status

- **Lab and offline: verified on the dedicated server** (svn 1287369): see "Verification".
- **Seen in a real client** (joined to a lab): Tobin's topics in the game's NPC menu, his greeting's voice-over, his quest in the game's journal.
- **Not seen yet**: map markers, notifications, the tracked-quest HUD, step counters, the NPC directory, the summon tool and beds. See "Manual test".
- **A roster over 64 entries** (since 0.2.0-dev.29): lab-tested on the dedicated server without a player
  (`mods/tests/roster-cap-test/lab.sh`, nine boots on one save: 64, 65, 128 and a restart; 129, 65 with the hooks not
  installed, and 129 in a boot generation with the mod not required and required: all four stopped at the start through
  kiln.boot's stop with exit status 2, boot.json `boot.stop` and progress.json `failed`, the save byte for byte the
  same and the knowledge set before them still there after; a page dropped and computed again on a checked context (a dedicated server);
  `roster.no-pages` ignored without `roster.lab`; the negative control without the page, whose two page-2 assertions
  failed as they must). There the roster's programs ran on the world's thread, also with kiln.world's
  parallel switch on, so a run of the hooks on the game's workers (a server with players) is written for but not
  seen; a hosting game's two worlds and a game client's stopped start are not seen yet (guided checks
  `17-roster-client`, `17-roster.refused-start`). A lost page is computed again on a dedicated server only; a game
  client keeps such NPCs until the game's next evaluation. See [The roster's size](#the-rosters-size-since-020-dev29).
- **A whole build that fails stops the start** (since 0.2.0-dev.29): lab-tested on the dedicated server without a player
  (`mods/tests/content-stop-test/lab.sh`, twelve boots on one save): a normal start served the fixture's knowledge,
  quest and clone; each kind of whole failure forced by the lab switch (`read`, `compile`, `shared`, `assets`, `hook`,
  and `compile` and `hook` in a boot generation, the last inside the knowledge collector's prepare) stopped before any
  world with exit status 3, the stop line, `content-refused.json`, `boot.json` `boot.stop` and progress.json `failed`,
  the save byte for byte the same; a mod with its own error beside a good one was named and left out while the good one
  was served; `late` logged that the start could not be stopped and the server ran on; a mod with no native content
  and the switch on did not stop. One mod whose `kiln.mod.json` field has the wrong type (left out and named, the
  others served) is host-tested only. A game client's stop (its message box) is not seen yet. See
  [When the whole build fails](#when-the-whole-build-fails-since-020-dev29).

## What needs what

| You use | Vanilla clients | `clients` | `side` |
|---|---|---|---|
| A quest, a dialogue, `clone`, `roster`: the default | refused | **`mod`** | `both` |
| `"journal": "chat"`, `"native": false` | follow in chat, `/quests`, `/talk` | `none` | `server` is enough |
| New knowledge ids only (`knowledge`), read and granted by the server | join, and store ids they do not use | `none` | `server` is enough |
| A game NPC placed as a giver (`npcs.*.place`, nothing else) | see it | `none` | `server` is enough |

**`clients` must be `"mod"`, not `"kiln"`.** A client builds these resources from the mod's own
`quests/*.json` at boot, before any world or server connection exists, so a server cannot send them. `kiln lint` reports
KL210 as an error otherwise.

## Authored roster bodies

`NpcBlock.Motions` names an `NpcMotionsBlock`: Kiln-owned motion roles bound to states of the body's cooked graph.
The [authoring contract](../modding/npc-blocks.md#authored-roster-bodies-and-motions) covers the complete 27-binding
Fisher vector, shared skeleton/slot checks, explicit size, and the deferred `assets/cooked/npc-bodies.v1.json` bundle.
Native admission, body lowering, the NPC motion closure and the network clearance (Ready and the body's closure hash in
the join handshake) are built: a body in `blocks/*.json` is built at start. A player whose game did not build the same
bodies is refused at the join (except under `modSync: off`, where a player lacking a body may crash on that NPC). An unavailable dependency is a refusal, not a rendered
fallback. Not verified in a real game yet: the player side (admission, the same closure, the body drawn and animated).

| Capability | Needs | Current contract |
|---|---|---|
| `blocks.npc_body` | `kiln.knowledge`, `quests.boot_pack`, `quests.npc_body`, `quests.npc`, `assets.resources`, `assets.content` | Managed row; refuses authored-body definition with the missing dependency's reason. Ordinary game-body NPCs do not need it |
| `quests.boot_pack` | Private native content rollback helper and the resource initialization hook | Per-mod compile/preflight and owner-isolated rollback through the existing boot path; no public bootpack or epoch API |
| `quests.npc_body` | Native authored-body admission and lowering, the NPC motion closure, kiln.assets' private body registration, the network clearance | Available where kiln.assets' private body registration is there; a body mod is refused whole otherwise. A game update that changes the verified Fisher layout makes the row unavailable (`symbol-missing`) with the changed type named |

Native packs compile separately in dependency order against the surviving effective resources. A refused pack withdraws
only its `bootpack:<mod>` owner, restores its text-tag before-images without overwriting unrelated writers, and leaves
earlier successful packs intact. Failed required native dependencies are excluded before their dependants compile.
A missing template or a mod-specific build failure refuses only that pack; missing shared knowledge, journal or NPC
collection inputs still stop startup, as does a roster overflow.
An invariant failure stops startup through the existing named fault/notice path rather than continuing with a partial pack.
Aborting a boot generation always releases its plan, removes successful withdrawals from the pending list, and clears
its served-name metadata. A rollback failure remains a named restart-required fault, not a fresh build over partially
withdrawn owners.
Rollback records retain resource presence, length and a local 64-bit fingerprint, not full resource copies. The private
compile snapshots are released after each pack. Repeated Kiln knowledge-map tails are compacted to the original input
prefix plus the latest maps; a different effective blob from another writer starts a new prefix so its unknown data
is preserved. Text undo records are discarded at the first world start, when the helper can no longer abort a pack.
The assets store still retains published immutable layers: knowledge storage is one bounded blob per pack, not one
blob containing every earlier map copy. Journal/NPC builders retain their existing append-only layout.
Without the private helper, ordinary legacy packs retain their old path and whole body-dependent packs are excluded.
This is rollback behind the existing startup barrier, **not** an unpublished snapshot or an epoch: an independently
started native-plugin worker reading GameKnowledge during publication could see it before the pack's item definitions.
No such production reader has been measured; that hypothetical worker remains an open concurrency risk.

### Admission and lowering at the native boot build

An authored body is admitted once per mod, before the mod compiles, against **this machine's** cook
(`assets/cooked/npc-bodies.v1.json`, never shipped as identity). Admission refuses the whole mod, naming the NPC, when:
the cache is missing, malformed or from an older cook; an authored source (model, clips, glTF buffers and images, material
blocks and their textures) or a cooked output no longer hashes as recorded; the NPC's resolved body, animation or motions
blocks differ from what was cooked; the cook has no complete 27-row motion vector, no graph of its own or not exactly one
RenderModel row for the body; a game client finds a dedicated server's cook (skipped renderer output) or an incomplete
cook; a game client's material blocks are not built and served by kiln.vfx/kiln.assets (G2); or kiln.types no longer has
the verified Fisher layout. A dedicated server takes the model id from the cook's RenderModel row and publishes no
renderer output. Only NPC blocks (and NPCs Kiln.Blocks wrote for code at an earlier start) may carry a body; a mod's own
`quests/*.json` naming one refuses that mod.

The admitted pack compiles with the body lowered first: the Fisher template is copied into an owned buffer, its five
appearance producers removed, model, graph, cloth collider, slots, path/movement size, interaction box, steering sphere
and UI offsets set from the cooked ids and the authored Size, and then the ordinary quest edit (name, NpcId, loca,
dialogue) runs on those bytes. The vanilla Fisher key is never written; an authored body on a non-clone or another
chassis refuses the mod. The body's cooked resources and blobs are registered by kiln.assets' private body export for
the same `bootpack:<mod>` owner inside that mod's transaction (new keys only, checked absent first and absent again
after a rollback; never pinned), so a refusal or withdrawal takes them away with the rest of the pack and leaves earlier
and independent mods as they were.

### The NPC motion closure

The Fisher's template names 21 action sequences (sit, sleep, inspect, greetings, talk, reactions, refusal, idle gestures,
its object interaction, init/farewell/option lines, turns, jump and door; 27 animation events). For an authored body each
is cloned under an id of the mod (UUIDv5 of the mod, the NPC, the source sequence and the binding vector's hash; its
sub-sequence ids likewise), every `SetAnimationEvent` is bound in serialized order to the authored state of its role and
variant, and every whitelisted event's local times are retimed to the cooked clip durations (chapter 16f section 5.1:
zero stays zero, the lead-in is kept, each animation phase takes its longest bound clip, `lerpDuration` maps through the
same piecewise-linear time map, loop flags and all other fields are copied). Then every sequence reference of the
template's ActiveNpcState, NpcState, NpcActionSequences, NpcDialog and PathWalker is replaced by its clone. The build
refuses the mod, naming the sequence, for an event type outside the verified whitelist, a changed event size, a
different number of animation events than the manifest, a nonzero reference outside the 21, or a source id left anywhere
in the template afterwards (a reference path a game update added). The sequence, event and reference layouts are
checked against kiln.types together with the body's. The clones are new keys published with the template under
`bootpack:<mod>`; the game's own sequences are never changed.

### Body status

The boot build's manifest (kiln.knowledge `native_manifest`, read by Kiln.Quests/Kiln.Blocks) carries a `bodies` array,
one row per authored-body NPC: `mod`, `npc` (the block name), `key` (`was` or the name), `state` (`ready`, `failed`,
`removed`), `reason` (the refusal, empty when ready), `template` (the clone's GUID), `model`, `graph`, `closure` and
`generation`. `closure` is the body's network identity: a SHA-256 over its authored-source hash, its binding vector, its
cooked model and graph ids, its size and the verified chassis; never over machine-local cooked bytes or process handles.
A failed mod's rows carry its refusal. The native build keeps the last build's rows in
`<Kiln data>/kiln-quests/native/npc-bodies.ledger.json`; a body that was ready there and is not built at all at the next
start (its mod or NPC taken out) is reported once as `removed`. The ledger records statuses only, never game state.

Generated material-block/texture hashes describe dependencies only; they must not be mistaken for prepared material
resource bytes. No Ready status, hot body replacement, or safe missing-model fallback is promised by a cooked manifest.
Both sides need the mod. A vanilla peer must be refused or have the new NPC withheld by normal content admission;
never publish an authored body under a vanilla template key.

## The format

`quests/*.json`, read by two readers: this boot build and the quest engine. No key asks for the game's UI: only `"journal": "chat"`
and `"native": false` stay out of it. Field reference: [schemas/kiln-quests.md](../modding/schemas/kiln-quests.md).

```jsonc
{
  "format": 1,
  "knowledge": {
    "tobin_met": { "scope": "world" },               // world | player (default) | both; bool (default) | counter | flags
    "pages": { "type": "flags", "expectedFlags": 7 }
  },
  "npcs": {
    "tobin": {
      "template": "NPC_Workshop_Fisher_Trader",      // the base: its look, behaviour, workshop
      "clone": { "guid": "299d68c5-…", "name": "Kiln_NpcSample_Tobin" },   // fixed forever; true derives both
      "names": { "en": "Tobin the Wanderer", "de": "Tobin der Wanderer" },
      "description": { "en": "Tobin the Wanderer trades a little…" },  // a roster NPC's line on the game's Survivors page
      "dialogue": "tobin",
      "place": { "near": "player", "distance": [25, 45], "yaw": 90, "once": true, "unlock": true },   // or "at": [x, y, z]
      "roster": {                                    // an entry in the game's NPC roster; needs clone
        "unlock": "tobin_met",                       // a knowledge name, 0x…, or npc:<debugName>.unlock; none = always
        "roamingRange": 10,
        "workshop": "0xc4acc104",                    // optional: default the base's
        "summonItem": {                              // a GUID, or kiln.content's item definition
          "guid": "83ff4ce1-…", "name": "Kiln_NpcSample_TobinTool",
          "base": "NPC_Townsfolk_Male_Villager_08_fisher_Trader",   // its name and description are the NPC's: see "Recruiting and beds"
          "texts": { "en": { "caption": "Tobin's Whistle" } },      // what the tool is
          "refs": { "equipment.placedEntity": "299d68c5-…" }   // the clone's GUID: what the tool places
        }
      },
      "vendor": { "recipes": [ { "guid": "7797ab3a-…", "name": "…", "station": "0xc4acc104",
                                 "inputs": [ { "item": "Material_T1_Twigs", "count": 2 } ],
                                 "outputs": [ { "item": "Material_T1_Plant_Fibre", "count": 1 } ], "unlock": "always" } ] }
    }
  },
  "quests": {
    "tobin_kindling": {
      "name": { "en": "Kindling for Tobin" }, "giver": "tobin", "scope": "player",
      "source": "Fisher",                            // source: the journal's portrait (keen::QuestSourceType)
      "steps": [
        { "id": "gather", "title": { "en": "Gather 3 Twigs" },   // the short line: the journal's list, the tracked quest
          "text": { "en": "Tobin's fire is dying." },            // the journal's paragraph
          "objective": { "collect": { "item": "Material_T1_Twigs", "count": 3 } },   // the journal counts 0/3
          "site": { "near": "tobin", "distance": [30, 50] },     // a place on the ground, outside every base
          "marker": { "name": { "en": "Tobin's Kindling" } } }   // the marker comes by itself; this names it
      ],
      "rewards": [ { "xp": 100 } ]
    }
  },
  "dialogues": {
    "tobin": {
      "start": "hello",
      "greetings": [ { "if": { "quest": "tobin_kindling", "is": "active" }, "text": { "en": "Back so soon?" } } ],
      "nodes": {
        "hello": {
          "text": { "en": "Well met, Flameborn." }, "voice": "tobin_hello",  // a voiceover step of assets/cook.json, or a GUID
          "options": [
            { "text": { "en": "I can find kindling." }, "if": { "quest": "tobin_kindling", "is": "available" },
              "do": [ { "start": "tobin_kindling" } ], "reply": { "en": "Bless you." }, "voice": "tobin_thanks",
              "hint": "Attention", "goto": "end" },
            { "text": { "en": "Who are you?" }, "reply": { "en": "A wanderer." }, "once": true }
          ]
        }
      },
      "farewell": [ { "text": { "en": "Keep warm." } } ],
      "transition": [ { "text": { "en": "Anything else?" } } ]
    }
  }
}
```

A quest clone has its own template and NPC id. Kiln copies the base template **after** startup patches, so a
[combat body](villager-bodies.md) on the original carries over to the clone, even when another mod supplied it.
Orders still apply to each entity separately.

### From a graph to the game's menu

The game's dialogue is one flat list of topics, and each line has exactly one knowledge query. So:

- The **start node's text** is a greeting (an init line). `greetings` adds lines that win over it while their `if` holds.
- Every **option** of every node is one topic. Its reply is `reply`, else the target node's text, else its own text; its
  voice is `voice`, else the target node's. `do` runs on the server through the engine (`Dialogues.ApplyOption`), which
  checks `if` again there.
- A **later node's** options need a gate: Kiln adds a knowledge object that the option leading there sets. It is per
  player and stays set, so those topics stay listed afterwards.
- **`if`** can be anything the engine can evaluate, on any node. The game checks **one knowledge query per line**, so:
  `{quest, is: available | active | done | started}` of a quest of this mod, `{step, is: active | done}` and `{knowledge, is}` with a name the build knows
  are that one query, and the game evaluates them at once. Everything else (`all`, `any`, `not`, `level`, `item`, `predicate`, `available` on a quest with `requires`, a gate or
  `once` together with an `if`) gets a knowledge object of its own (`cond.…`, "computed" in the manifest) that the engine keeps true or false for each
  player, once a second. The menu is still the game's. The engine checks `if` again when the line is picked.
- **A hand-in** (an option whose `do` advances a step with a `deliver` objective, with `if` the step being active or no `if`) is on offer only while the player holds the items: its one query is
  `s.<quest>.<step>.ready`, which the engine keeps. With the items gone between the menu and the pick, `Advance` refuses, the step stays, and the player gets the reason in chat.
- **An NPC without a dialogue** that is a quest's `giver` or a `deliver`'s `to` gets a topic for each by itself: the quest's name, and the step's text.
- `once` hides a topic after it was heard; `hint` (`Hint`, `Attention`, `MainQuest`) is the marker over the NPC's head.
- **`close` ends the talk at the pick** (since 0.2.0-dev.32.3, Living Legends #49). The player's game closes the talk
  screen the way the player's own leave does (Esc: the game's farewell to the server, the normal screen, its sound), in
  the frame of the pick, and shows the `reply` as the NPC's speech bubble for 5 s. The server still runs the option's
  `do` from the game's pick event, **not delayed until the close or farewell**, on a dedicated server or in a hosted
  world; a `do` must not rely on the talk screen being open or closed. A talk-page `NpcTopic.OnPick` takes a different
  path: Kiln releases its pick only after the player's client observes the talk gone, locally for the host's own player
  or via `kiln:npcdialog` to a remote host. That is not an acknowledgement of the server's farewell processing.
  Before 0.2.0-dev.32.3 `close` wrote the game's PlayOutro end action, which the game only reads when the player
  dismisses the reply box (a UI state request of its story's ending, not a close), so the talk stayed open. Kiln still
  writes PlayOutro as its marker, and clears it at the close, so the game never sees it read. Needs Kiln
  0.2.0-dev.32.3 on the player's game, client build 26430625 (capability `npcspeech.close`); elsewhere the talk stays
  open after the reply, as before ([npc-speech.md](npc-speech.md#a-topic-that-closes-the-talk-since-020-dev323)).
- A dialogue on a **game NPC** adds topics, and its lines stay. Its start node needs no text then, unless `"greet": true` makes it one
  more greeting. Several mods can add to one NPC; they share one override, in load order. On a **clone** the dialogue replaces the base's
  greetings and topics; the base's `farewell` and `transition` lines stay, with the base's voice, unless you give your own.
- `kiln lint` reports what the build refuses as KL312. The build logs the same things; that mod then has no native data, and its quests run with chat lines.

### One dialogue for several NPCs (since 0.2.0-dev.31.33)

Several `npcs` entries may name the same dialogue, and one predicate or action then serves all of them: the condition
and action contexts say which NPC it is about (Living Legends #27, where a mod registered 28 × 3 predicates and actions
and one dialogue per villager):

| `QuestContext` / `QuestActionContext` | What it is |
|---|---|
| `Npc` | the NPC's entity: the one talked to when an option is picked; in the menu's own check, his entity nearest the player (the bound one first), or None when he is not in the world |
| `NpcTemplate` (since 0.2.0-dev.31.33) | his template's GUID (a clone's own); `Guid.Empty` when there is no NPC |
| `NpcId` (since 0.2.0-dev.31.33) | the game's NpcId of it, FNV-1a-32 of the GUID: the same value as `Villager.NpcId` and `SurvivorId`; 0 for none |

```jsonc
"npcs": {
  "bard":  { "template": "NPC_Workshop_Bard01", "dialogue": "sidekick" },
  "hugo":  { "template": "Townsfolk_Male_villager_06_HugoVanderhall", "dialogue": "sidekick" }
},
"dialogues": { "sidekick": { "start": "hello", "nodes": { "hello": { "options": [
  { "text": { "en": "Come with me." }, "if": { "predicate": "legends.sidekick.come" },
    "do": [ { "call": "legends.sidekick.come" } ], "reply": { "en": "Lead the way." }, "close": true }
] } } } }
```

```csharp
Quests.RegisterPredicate("legends.sidekick.come", c => CanCome(c.Holder.Key, VillagerKeys.KeyOf(c.NpcId)));
Quests.RegisterAction("legends.sidekick.come", c => { Come(c.Player!, VillagerKeys.KeyOf(c.NpcId)); return Task.CompletedTask; });
```

How: the game's menu works out every topic ahead, per NPC, from one knowledge query per line. For a dialogue that
several `npcs` entries open, the build keeps what the engine computes (`cond.<dialogue>.<node>.<option>@<npc>`) per NPC,
and the manifest's `computed` entries name their `npc` (`NativeComputed.Npc`); a dialogue one NPC opens keeps the ids
it always had. The lines themselves (their ids, a later node's gate, a `once` topic's "heard") stay the dialogue's: a
gate reached at one of the NPCs opens that node at the others too, and a `once` topic heard at one is gone at all of
them. The chat conversations (`"native": false`) and `Dialogues.ApplyOption` give the NPC talked to as well.

## Ids

Every id is FNV-1a-32 of a UUIDv5 of `<mod>:<kind>:<name>`, the same in C++ and in C# (`NativeIds`). Ids therefore do not
change between runs and saves keep them, but **renaming a mod, quest, step, dialogue, node or moving an option changes
ids**: what the save holds for the old ones is dropped at the next load. An option's id includes its index, so add
new options at the end of a node.

| Object | Knowledge name | Kind |
|---|---|---|
| your own | `<name>`, from elsewhere `<mod>:<name>` (`Knowledge.Resolve`) | as declared |
| a quest's "rewarded" Bool (its journal `entryId`) | `q.<quest>` | player |
| quest state | `q.<quest>.started`, `.active`, `.done` | player, or world for `"scope": "world"` |
| step state | `s.<quest>.<step>.visible`, `.active`, `.done` | as the quest |
| a step's counter, when its counted objectives add up to more than 1 | `s.<quest>.<step>.count` | counter, as the quest |
| a hand-in's "holds the items" | `s.<quest>.<step>.ready` | player |
| a line (its "heard" knowledge) | `line.<dialogue>.<node>.<option>` | player |
| a node's gate | `gate.<dialogue>.<node>` | player |
| a condition one query cannot say | `cond.<dialogue>.<node>.<option>`, `cond.<dialogue>.greeting<n>`, `cond.auto.<quest>.available` | player |
| the always-true requirement | `kiln.always` | world counter, never set |

## Running it

- **At boot** (kiln-quests.dll, before anything can read a resource): reads `quests/*.json`, `quests/generated/*.json`, what code defined at an earlier start
  (`kiln/data/kiln-quests/native/<mod>.json`), `assets/cooked/audio.json` and
  `assets/cook.json` of every enabled mod of the load order, compiles, and hands kiln.assets the rebuilt
  `GameKnowledgeResource`, `JournalRegistryResource` and `NpcCollection`, and the edited or new `TemplateResource`s. Definitions of
  summon tools and vendor recipes go to kiln.content. On a client, the texts go to kiln.content's loca hooks.
  ```
  knowledge: native: 2 mod(s): 48 new knowledge object(s), 3 quest(s), 2 NPC(s) in the roster, 6 template(s), 0 text(s); GameKnowledgeResource 1509084 bytes served by kiln.assets
  ```
  An error in one mod leaves out that mod's native data and logs why (`knowledge: native: <mod>: …`); the others build.
  When the whole build fails, so that nothing is served, the start stops instead ([below](#when-the-whole-build-fails-since-020-dev29)).
- **Changes need a restart**: resources are read once per process. `Quests.Reload()` reloads the engine's quests, not these.
- **At run time** (`NativeQuests`, started by the engine, server side):
  - mirrors the engine's state into the knowledge above: at every change, at a join, after a reset, and every 2 s whatever differs;
  - keeps the computed conditions and hand-ins for each player, once a second;
  - runs a native option's `do` on `DialogueLineEvent`, on the tick thread;
  - places NPCs with `place` once their world's data and entities are there. A dedicated server has both when it starts; a game client's hosted
    world starts about 10 s before the game loads it, and has its entities when its player arrives, so there it waits for the first player. A new
    hosted world starts with no NPC bound and nothing waiting from the last one;
  - moves a step's marker to the step's place when someone enters the step.
- **Removing a mod**: the next start has no objects for its ids, so the world's and players' records of them are dropped at
  load, and saved entities of its clones are gone (lab, below). Its quest sidecar stays in the world's data. Knowledge the game set on its
  own account stays: a game NPC's unlock granted for `place` is one of the game's ids.

### Placing NPCs

The game enforces two rules on any entity with an NPC template (`unique_npc_spawns`):
one entity per NpcId, and a **locked roster NPC is destroyed** (about a second after it spawns).

| `place` of | Unlock not set | Default of `"unlock"` |
|---|---|---|
| a game NPC | Kiln grants it for this world, waits for the roster to report it, then spawns | `true` |
| a clone with `roster.unlock` | Kiln waits for your knowledge, then spawns | `false` |
| a clone without `roster` | no such rule | – |

- **Where**: `"at": [x, y, z]`, or `"near": "player" | npc id | [x, y, z]` with `"distance": [min, max]`. On the voxel surface, outside every base zone (`"inBase": true` allows one, `"exact": true` takes `at` as it is). A wanted
  place in a base moves out, with a warning. Kept per world: one place from then on.
- **Checked**: 3 s after the spawn. Gone: a warning and another try, up to 5, then an error. `"once"` counts only an NPC that stayed.
- `"once": true` remembers the placement in the world's data: an NPC that later dies or is removed is not placed again. Either way, an
  entity already in the world is used and nothing spawns.
- Granting a game NPC's unlock is a real change to that world: it shows in the NPC directory and stays.
- The engine is told the entity (`Quests.BindNpc`), so `talk` and `deliver` objectives find it.

### Several persistent copies of one villager

The game accepts one villager per NPC ID. `Quests.DefineNpcCopies` reserves a non-roster quest clone
for each slot. Each gets its own template GUID and NPC ID, so dialogue and quest objectives can tell
the copies apart from the original. Copies inherit the source template at boot, including any installed
[combat body](villager-bodies.md). They use no roster slots and get no beds, unlocks or summon tools of
their own by default.

Declare the group once during mod setup, where the [SDK bake](../modding/baked.md) can see it.
For example, `NpcCopies fishers = Quests.DefineNpcCopies("dock", "NPC_Workshop_Fisher_Trader", 6);`
reserves six identities without placing any villagers. Keep the group ID and template stable. The names
`dock_copy_0` through `dock_copy_5` belong to this group. Each generated clone name must fit within
128 characters. To add slots, increase the count, rebuild and restart. Remove unwanted copies before
shrinking the group.

Set `<KilnSide>both</KilnSide>` and `<KilnClients>mod</KilnClients>` in the project, or declare
`"side": "both"` and `"clients": "mod"` in `kiln.mod.json`. Ship `quests/generated/<mod>.json` with
the same build on the server and every client. A server-only pack skips the client build. The default
[join policy](../network.md) needs the explicit client requirement to refuse a missing mod.
A server's local `kiln/data/kiln-quests/native/<mod>.json` cannot supply templates to joining clients.

Use the handle from the defining mod on the server tick after the save and entities have loaded.
Wait for `Spawn.WorldRunning`, `Saves.WorldDataReady` and, in a hosted world, the host to enter play.

| Call | Result |
| --- | --- |
| `fishers.Spawn(3, point, wanderRadius: 8, yawDegrees: 90)` | Requests three free slots at the supplied ground point with an eight-metre roaming range. For different homes, call once per point. |
| `fishers.List()` | A fresh snapshot in slot order. Each copy has its GUID, current entity, position, label and saved radius (`null` if unreadable or unset). |
| `fishers.Remove(slot)` | Removes the current occupant and clears its dialogue binding. An empty slot returns false. A later spawn can reuse the slot. |

Check `NpcCopyResult.Ok`, `Reason` and `Copies`. Too few free slots place nothing. A later game refusal
leaves earlier successes in `Copies`. A successful spawn means the game accepted creation. Use `List()`
to check which copies remain. Off-thread calls throw `InvalidOperationException`. If the shipped pack
or live clone identities are missing, stale or conflicting, placement fails and list and removal throw.
Keep the mod installed for the world. Save the slot number for later use because entity IDs can change
after a reload.

The radius controls ordinary roaming around the saved home. Zero requests no roaming distance.
Tasks, pathfinding and other commands still apply. A large value leaves the game's separate home leash
in place (about 51 m for stock villagers). Placement needs `spawn.components` and the reflected saved
layout. Listing and removal do not need component writes.

Kiln uses the game's save and client replication paths. On Hotfix 9 (client `27410447`, server
`27410843`), all 58 active villager templates have a zero-initialized 48-byte `ActiveNpcStateSaved`
and a `ClientActiveNpcState` with home and roaming range. The earlier pinned builds have the same
saved layout. Tests cover the quest compiler, SDK export and simulated placement, removal and restart.
Walking, persistence across a real reload and visibility to a joining client still need live verification.

### Vendors

A vendor's stock is the recipes of its workshop. A clone shares its base's workshop, so `vendor.recipes` appear at the base NPC
too (Tobin's trade also shows at the fisher trader). A workshop of its own would need a new id in `WorkshopRegistryResource` **and**
in the crafting menu's configuration (`cfg+0xf098`: 48 workshops, client UI data); this was not built. `roster.workshop` can only name an
existing workshop.

### Recruiting and beds

Unchanged game paths, driven by the roster entry:

- **the game's Survivors list draws a roster NPC from its tool**: the row's title is the tool's item name, the page's text is the
  tool's item description, and only the page's title is the roster entry's own name (client 26430625: the row `0xc046c0` reads
  `ItemInfo.name` of `NpcResource.itemId`, the page `0xc46f1f` reads `.description`). So every tool of the game is named after its NPC
  ("Captain Melville Fontane", "… is a fisher and entrepreneur who offers fishing gear."). The boot build does the same for a tool
  defined inline: the NPC's `names` and `description`, per language. A name or description of the tool's own is replaced, with a warning
  (lint KL313); say what the tool is in its `caption` or `lore`. Without `description` the page shows the NPC's name: the base tool's text
  would be about another NPC. The game shows one item either way, so the tool in the inventory carries the NPC's name too;
- the tool's `equipment.placedEntity` is the clone's GUID. Using it places the NPC, or, when the NPC is already in the world, moves it
  (`NpcCommandEvent` Reset);
- every vanilla tool has `placementConsume` set, so expect a clone of one to be used up by placing;
- the tool's Assign sequence (aiming at a bed) sets `NpcCommon.bedId` and `NpcBed.associatedNpc`, finding the NPC by the tool's item in the roster.

### Villagers: follow, stay, home and bed (since 0.2.0-dev.31.32)

`Villagers` (managed/services/Kiln.Creatures/Villagers.cs) commands the game's friendly NPCs. Every villager has a
**home** (the game's `ActiveNpcStateSaved.spawnPosition`, saved with the world) and keeps to it:
- **The leash.** While his routine runs (a player near), a villager farther than max(target radius, bed radius) + 1 m
  from home is teleported home by the game: 51 m for the game's villagers.
- **The bed.** The game's bed upkeep drops a bed farther than the bed radius (50 m) from the home, on both ends and for
  good: the bed reads "unoccupied", the villager is homeless and will not craft, and only a new assignment brings it
  back.

| Member | Home | Bed | Notes |
|---|---|---|---|
| `GoTo(pos)` | stays | stays | The game's GoToPosition. Ignored in state Start (no player near). A target beyond the leash: the game takes him home on the way. Ends a Follow or a Stay |
| `Teleport(pos, yaw)` | **moves there** | dropped when the new home is beyond the bed radius | The game's Reset (what its summon tool does). Use it to move a villager's home on purpose |
| `Follow(target, distance, catchUp)` | stays | stays | A GoTo when he is farther than `distance` + 2 m (since 0.2.0-dev.32 aimed again at the target while he walks, until he is within `distance`; `FollowWith` sets him off sooner: "Following" below), the engine's teleport (fast travel's, with a ground search, 1.5 m beside the target) beyond `catchUp` m. Since 0.2.0-dev.31.34 the catch-up waits while a player target is in the air (gliding, falling or flying, Kiln's character flight included: the ground search looks only about 10 m around the spot, so he would land in mid-air) and goes once the player has landed; he walks after the player meanwhile. Kiln widens his leash for him alone while he has to go farther, in a private copy of his template that is never saved |
| `Stay()` | stays | stays | Holds him where he stands: Kiln walks him back when he is more than 4 m off, and teleports him back from beyond 40 m. His own routine still runs in between (he may turn, sit or take a step). Calling it again at the same spot changes nothing |
| `StopFollowing()` | stays | stays | Ends a Follow **or a Stay**. A villager farther than his leash from home is then taken home by the game, with his bed |
| `SetHome(pos)` (since 0.2.0-dev.31.33) | **set to `pos`** | dropped when `pos` is beyond the bed radius | He stays where he stands: the game's home field alone, through its write tracking (saved). See "A villager's home" below |

Since 0.2.0-dev.31.33 a Follow also holds him (he stands at his decisions, stays awake, and a sleeper is woken), and
`HoldAt(spot, hold)` sends him to a spot and keeps him there with his routine off: see "Holding a villager" and
"Following" below. A Follow or Stay also ends with `GoTo`, `Teleport`, another `Follow` or `Stay`, `HoldAt`,
`Release`, his or the target's despawn, and the calling mod's unload (a mod that only calls `Stay` too). None of it is
saved: after a reload the villager's routine and leash are the game's again (a follower saved far from home goes home
when a player comes near), and his home and bed are what they were; a hosted world loaded again in the same game starts
without Kiln's wider leash too. Before
0.2.0-dev.31.32, Follow's catch-up and `Stay()` were a Reset, so they **moved the home**, and a bed more than 50 m
from it was lost (Living Legends, Marshall).

**A villager that already lost his bed** that way: Kiln cannot know his old home, and the game cleared both ends of
the relation. Put the bed back with [Survivors](survivors.md): keep `Survivors.Find(id).Bed` while he is away (or find
the bed again), `Teleport` him next to it (that moves the home back), then `Survivors.AssignBed(id, bed, options)`.

Lab (dedicated server 26430253): `mods/tests/villager-home-test` (no player: the old Reset's bed loss, Follow and
Stay keeping home and bed, a save and reload while following) and `mods/tests/villager-follow-bot-test` (a bot player:
the game's leash at run time, Follow 120 m and 400 m out, StopFollowing far away); results in
[docs/re/creatures.md](../../re/creatures.md), "Home, leash and bed". Not yet seen with a game client.

Related pages:
- **Beds:** [Survivors](survivors.md): `Survivors.Find(id).Bed`, `AssignBed`/`UnassignBed`, `SurvivorAssignmentChangedEvent`
  (also for the game's own changes, `ByKiln == false`). `SurvivorId` is `Villager.NpcId` (`new SurvivorId(v.NpcId)`).
- **Stations:** [Stations](stations.md#a-villager-at-a-station): `StationStateChangedEvent` (`After == StationState.Running`
  a cycle starting, `Before == Running` it stopping) instead of inferring it from interactions.
- **Quests:** a quest action `{ "call": "name" }` runs your C# (`Quests.RegisterAction`), [modding/quests.md](../modding/quests.md#actions).
- **Fighting** (since 0.2.0-dev.31.33): a villager whose template got a combat body ([villager-bodies.md](villager-bodies.md))
  fights on his mod's order, `VillagerCombat.Fight(v, new VillagerFightOrder.Escort(player))` instead of `Follow` for a
  Sidekick, `Watch(post)` or `Hold(post)` for a Vanguard, `Stand(v)` to send him home: [villager-combat.md](villager-combat.md).
  A Fight ends his `Follow`, `Stay` or `HoldAt`; while he fights his worker does not run, so `GoTo` and `Teleport` are not
  taken. His home and bed stay as they are.

## Limits

What the game's UI cannot do, or Kiln has no API for yet (the second column says which), and how a mod works within
it instead of around it:

| It cannot | Why | Do this |
|---|---|---|
| More than one knowledge check on a line | the data format | nothing to do: anything more becomes a computed object, about a second behind |
| Nested menus: a node's options replacing the list | one flat topic list | `goto` adds the node's topics to the list from then on. `once` removes a topic, `if` keeps it for its moment, `close` ends the talk on the player's screen at the pick (the reply as the NPC's speech bubble); server `do` still runs from the game's pick event, not delayed until the close or farewell |
| Open the NPC's talk menu (its topics) from a mod | no Kiln API yet, not a game limit: the client builds the talk window's record when the player talks to the NPC, and Kiln has not traced building it without the talk | a marker on the NPC, a `hint` over its head, a greeting that wins while a step is active. `{"talk": …}` stays a chat conversation |
| Open the NPC's crafting screen from the server | the game can (the client opens it without the talk; its open path tests no distance, not yet seen far away in a real game), but a server cannot draw a client's UI | since 0.2.0-dev.32.2: message that player's client, which calls `Ui.OpenEntityScreen(npc, EntityScreenKind.NpcCrafting)` ([ui.md](../ui.md#the-games-screens-about-an-entity-since-020-dev322)); every craft is still the server's decision |
| A free-text notification | its notifications come from journal knowledge | a step's text, an NPC's reply. `{"toast": …}` is a chat line now, and lint warns |
| A give-up button | the journal has none | a topic: `"if": {"quest": "q", "is": "active"}, "do": [{"reset": "q"}]` |
| Show rewards in the journal | filling `QuestRewardResource` makes the game pay them too, and its item claim path was not traced | the engine pays at completion: the game's XP path and item popup. Say it in the text |
| Different places per player | a marker is one entity with one place per step | a site per world: everyone goes to one place. A `reach` `offset` still counts per player, but the marker shows the last player's |
| A refusal in the menu | the game has its own rule (id 1, missing requirement) only for its own check | conditions hide what cannot be picked; a pick that still fails tells the player in chat |

The numbers:

| Limit | Why | What happens |
|---|---|---|
| 128 roster NPCs in all, 35 are the game's (64 where Kiln's second unlock page cannot be installed) | the game keeps the unlock states in one u64 per world and takes an entry's index modulo 64; Kiln keeps a second page beside it ([The roster's size](#the-rosters-size-since-020-dev29)) | the start stops before any world loads, with the reason (a world without the mods' data would drop their progress) |
| 32 texts per line | the client stops the game above it (`0x460b40`) | Kiln writes one per line |
| 8 knowledge operations per line | the server pushes at most 9, with "heard" | build error |
| 6,050 world and 11,000 player objects (5,825 and 10,744 are the game's) | what the game reserves its run-time maps for (`0x99ead0`) | build warning; beyond it is untested. Those numbers bound entries set at run time, so this is likely softer than it looks. A quest costs 4 player objects + 3 to 5 per step + 1 per line; 256 are left before the warning. quests-sample (4 quests, 11 lines) takes 50, NpcSample 17 |
| new Extern (named) queries | not built: step and line requirements are single objects | – |
| template table 13,000 (12,454 game templates on Patch #2 builds, 12,269 before); 16,384 when mods need more (since 0.2.0-dev.33.29, [template room](gamedata.md#template-room)) | inline in ecs storage (`docs/re/gamedata.md`) | shared with kiln.gamedata clones; one per step with a place |
| water | the voxel surface does not say where water is | a site can be a lake bed: name a place, or check the map |

## The roster's size (since 0.2.0-dev.29)

The game keeps every roster entry's unlock state in one 64-bit value per world (`NpcRegistry`): its evaluator sets bit
`index & 63` and its query reads it the same way, so a 65th entry would share the first entry's state. Kiln keeps a
**second page of 64** beside each world's registry: the game's own evaluator runs once per page of at most 64 entries,
page 0 goes into the game's value as before, page 1 into Kiln's page, attached in the setter of that registry on the
thread that evaluated it, and the game's query answers an entry at index 64 or more from that page. The audit of every
reader of the value, on the dedicated server and the client: [docs/re/npc-roster.md](../../re/npc-roster.md).

| Your mods' roster (the game's 35 included) | What runs | Capacity |
|---|---|---|
| no roster NPC, or 64 entries at most | nothing is hooked. Two callbacks before and two after each world's step return at once until a mod reads the roster (below); from then on each world reads its registry's value after its step | 64 |
| 65 to 128 entries | at the start, before any world, the three hooks go in (`quests/NpcEvalUnlocks`, `NpcRegistrySetUnlocks`, `NpcIsUnlocked`, through kiln.hooks' checked installation, which writes no byte while a thread cannot be shown to be outside them) | 128 |
| 129 or more | **the start stops** before any world loads: "the roster holds at most 128 NPCs (two 64-bit unlock pages): 35 of the game's + 94 new" | – |
| 65 or more where the second page is not available (feature `quests.npc_pages` did not resolve, a hook could not go in) | **the start stops** the same way, with the 64 text and the reason: "… (the second unlock page is not available here: …)" | – |

**A stopped start.** A roster the build cannot hold would leave the world without all of the mods' native quests,
knowledge and NPCs, and a world loaded so drops the mods' knowledge (unlocks, quest progress) at its next save. So the
process ends before any world or save is opened, always the same way: with a boot generation (mods with `"boot":
true` or `"boot": "required"`) or without one, for a required boot mod as for any other mod, at the game's resource
start or inside a boot generation's prepare (a game client whose resources were up before Kiln). In this order:

1. `kiln/state/roster-refused.json` (`why`, `mods`, `side`, `exitCode` 19202, `unixExitStatus` 2, `restart` false,
   `advice`, `bootStop`, `pid`, `utc`; the next start moves it to `roster-refused.last.json`; fields in
   [launcher/contracts.md](../launcher/contracts.md) section 5.9),
2. the error line in `kiln.log`: "roster: the start is stopped (pid …, exit code 0x4B02): <the reason>; mods: …. No
   world was loaded and no save was opened … Do not restart the game or the server: the next start stops the same way
   … Fix the mod list …",
3. kiln.boot's stop (`stop_start`): its line "boot: the start stops (exit code 0x4B02): kiln.knowledge: …",
   `progress.json` `failed` with the reason and `boot.json` `boot.stop` (`code`, `reason`, `by`, `mods`); it then
   waits, a second at most per file, until another reader could see that text in `progress.json`, `boot.json` and
   `kiln.log` (best effort, not a flush of every file to the disk; at a bound it goes on and logs which file it did not
   see),
4. on a game client a message box with the reason, owned by the game's window, which closes by itself after 60
   seconds (the steps above come first, so a player who ends the game meanwhile still has the file and the line),
5. the process ends with exit code 0x4B02 (`KILN_KNOW_ROSTER_EXIT_CODE`, 19202; a Linux parent under Wine sees 2). If
   writing the files or the message blocks, kiln.boot's 65-second bound ends the process anyway.

The launcher's Play page and Deck Home say ‘Kiln stopped the start’, name the mods, show the advice, and offer Review
these mods to open the filtered mods list.

Seen on the lab's dedicated server, with and without a boot generation (the 129 and 65-refused boots and the two
boot-mod boots): steps 1 to 3 and 5, the save byte for byte unchanged. Not seen on a game client yet: the message box,
a player who hosts, a player who joins (guided check `17-roster.refused-start`). The stop is a start-time act only:
kiln.boot refuses it once a world is present or has run in this process (ending the process then could lose play);
kiln.knowledge then logs that the start could not be stopped and goes on without the mods' native data.

Mixed versions: this kiln.knowledge beside an older kiln.boot without `stop_start` stops by itself (steps 1, 2, 4 and
5, no `boot.json` stop record and no `progress.json` "failed"). An older kiln.knowledge (0.2.0-dev.28 and before)
cannot be made to stop at all, whatever the core: it refuses the roster at 64 and loads the world without the mods'
native data. Run Kiln as one matched bundle (core and services of one release), on the server and in every game.
**Never restart on it**: the next start stops the same way. The release's systemd unit has
`RestartPreventExitStatus=1 2 3`; a hosting panel or a restart script must treat exit status 2 (19202 on Windows) as a
configuration error ([dedicated-servers.md](../dedicated-servers.md#when-kiln-stops-the-start-no-restart-loop)).

`npcs.expanded_roster` says which: available "installed" once the page is in, available "ready" while it could go in
and nothing needs it, unavailable with the reason otherwise.

**Which world a page belongs to.** Each world binds its own registry, on its own thread, at its start and before every
step (its `NpcRegistry` singleton, under its core session); a page is attached only for a registry a live world bound,
and only that world's stop removes it (a hosting game's two worlds keep their pages apart; a stop of one leaves the
other's alone). An evaluation that was running when its world stopped attaches nothing. Kiln never reads another
world's memory to find out who owns a registry.

**"Kept".** An entry at index 64 or more is never answered from the game's value. When its page cannot answer (no page
for the cache, a page that no longer matches it or a cache the loader reset to "not computed", a registry no live
world bound, a world that stopped or a value that changed while the answer was read, a busy lock, a missing page that
is not computed again for want of a checked context, and a registry whose fields cannot be read or that cannot place
the entry, which may then be at 64 or more),
the hook gives the game's own "cache invalid" answer, which its only caller (`unique_npc_spawns`, the one-per-world
rule) treats like an unlocked NPC: it is kept, not destroyed. Each cause is counted in the world's stop line in
`kiln.log` ("kept N: no page, stale, unowned, moved, busy, no checked context, unreadable"). The Survivors directory
never reads the value: it evaluates each entry's own requirement.

**A lost page.** A page that is missing for a computed cache (a setter that did not pair with its evaluation, a busy
lock, a registry bound late) would otherwise stay missing until the knowledge changes. **On a dedicated server** Kiln
computes it again before the world's next step: the game's evaluator on the knowledge context the game itself passed
when it last evaluated that world's registry, and only while that context is the world's `G38Knowledge` singleton read
at that moment (a temporary the game passed, or a knowledge object replaced since, would be a stale pointer: then
nothing is computed and the page's ids stay "kept", counted as "no checked context", until the game's own next
evaluation attaches a page). The result is kept only when it agrees with the game's cache (page 0 and the version);
twice per cache at most ("roster: the server world's second page was missing for its cache (version …): computed again
at the step's start"). On the lab's dedicated server the context the game passed was the world's `G38Knowledge` ("the
server world's evaluator context is its G38Knowledge singleton"). **In a game client nothing is computed again**, for
its own client world and for a world it hosts alike: the client executable's evaluator has not been walked or run
outside its program, so a missing page there stays "kept" until the game's own next evaluation of that world attaches
one (when the knowledge next changes). Guided check `17-roster-client` still records each world's context line (it
fails on "is NOT"), the evidence a later client recomputation would need.

What the reading of the code could not settle about the dedicated server's call: the game calls `NpcEvalUnlocks` only inside the update
of its `npc_unlock_state_server` / `npc_unlock_state_client` program (which reads `G38Knowledge` and writes
`NpcRegistry`); Kiln calls it from the world's Pre, outside any program, on the world's thread, when no program of
that world runs. Statically (server `0xa2ef90` and its query evaluators to depth 4, 23 functions) the evaluator writes
only its result and the version it is given, which are Kiln's own locals here, and its callees write only their own
result structs and stack; no locked instruction was found. Six indirect calls on that path (imports and a function
pointer, an error path among them) were not followed, and the client executable's evaluator was not walked the same
way. Kiln catches a fault in the call (SEH) and keeps nothing of it; what a fault in the middle of a game callee could
leave behind (a callee's own state the walk did not see) is not known: none has been seen (lab: "recovery failed 0").

**Saves and other versions.** Nothing of the pages is saved: the game saves knowledge (the mods' unlock objects among
it) and the NPC entities; the value and the pages are computed again from knowledge after every start.

While a world's page is missing, its locked NPCs at index 64 or more are "kept", and a save taken then holds them: the
game's save snapshots the world after its step ([docs/re/saves.md](../../re/saves.md)), and a shutdown can take its last snapshot without
another evaluation of the roster, so a world can be saved with a locked page-2 NPC present. After the next load, the
first cleanup once a page exists again removes it, as the game removes any locked unique NPC. "Kept" never removes
anything, and it unlocks nothing. On a game client a page can stay missing until the knowledge next changes (above),
so such an NPC can stay longer there. A world saved with 128 entries and loaded:

- with Kiln and the same mods: as before the restart (lab: an entry on page 2 unlocked before a restart is unlocked
  after it).
- with this Kiln where the page cannot be installed, or with more than 128 entries: the start stops before the world
  loads (above); the save is not touched (lab: the save byte for byte the same, and the knowledge set before two
  stopped starts still there after them).
- with an older Kiln (0.2.0-dev.28 and before: 64 at most): that Kiln refuses the roster at the start but does not
  stop, so none of the mods' native quests and NPCs are built, and their knowledge objects are unknown to that world:
  the game drops them as it loads the save, so the mods' unlock states and quest progress are gone once that world is
  saved again. Do not open such a world with an older Kiln.
- without Kiln, or without the mods: the game has only its own 35 entries, as for any mod NPC at any roster size; the
  mods' knowledge is dropped the same way (the game's load keeps only ids it knows). Not run without Kiln: what the
  vanilla game does with the mods' NPC entities in such a save.

A player joining with this Kiln on a client that cannot install the second page does not get past its own start (the
message box above; guided check `17-roster.refused-start`). A client with an older Kiln builds none of the mods' native
quests and NPCs and does not stop; whether the server admits it is up to the mods' requirement of their clients
(`clients: "mod"` asks for the mod, not for its roster): not run.

**Lab switches** (`kiln/control/`, read at the start, logged at every start while present; never needed to play):
`roster.fail-install` (the hooks are not installed, as if their installation failed: a roster past 64 stops the start),
`roster.no-pages` (NEGATIVE CONTROL: 128 entries taken without the second page; page-2 states are wrong and the game may
keep the wrong NPCs; honoured only together with `roster.lab`, otherwise ignored with a warning; never on a save you
keep), `roster.lab` (a log line per attached page, and `roster.drop-page`, polled, drops a world's page once so its
recomputation can be seen). The 0.2.0-dev.29 test builds' data-folder switch
`kiln/data/kiln.knowledge/roster-64` is gone.

**Reading the roster** (any thread, from snapshots each world publishes after its step; never a game call on your
thread; the snapshot of the world's last completed step, and NotReady after a step whose registry could not be read,
never an older answer):

```csharp
RosterWorldResult w = NativeQuests.GetServerRosterWorld();      // Ok with a token, or NoWorld / NotReady
if (w.Ok)
{
    NpcUnlockResult u = NativeQuests.GetUnlock(npcId, w.World!.Value);  // Ok: Unlocked, KnowledgeVersion; else WorldEnded, NotReady, UnknownNpc
    CapacityQueryResult b = NativeQuests.GetRosterBudget(w.World!.Value); // Capacity 64 or 128, GameUsed 35, KilnUsed the mods' entries
}
RosterWorldResult c = NativeQuests.GetClientRosterWorld();      // a game client: its own client world's registry
[Subscribe] void OnRoster(RosterUnlockChangedEvent e) { /* e.World, e.NpcId, e.Before, e.After, e.KnowledgeVersion */ }
```

A token is the world's kind and the core session's counter of that kind: a read with the token of a world that stopped
answers `WorldEnded`, never the next world's state; never save or send one. Rows: `npcs.roster_read` (server world),
`npcs.client_roster_read` (a game client), `npcs.roster_budget`, `npcs.expanded_roster`. C:
`kiln.knowledge.roster_world`, `roster_budget`, `npc_unlock_at` ([knowledge.md](knowledge.md#c)).

## The summoning menu (since 0.2.0-dev.33.4)

The Summoning Staff's screen lists villagers in lists of 16 that the game builds on its stack with no allocator, so it
stopped the game ("No allocator set in BaseDynamicArray") when a mod's roster NPCs with a `roster.summonItem` pushed
more than 16 villagers into one list (31 clones of the game's townsfolk did it; one clone did not). Kiln now lets
those lists grow: on a game client where your mods add roster NPCs it gives a list that is about to outgrow its 16
entries an allocator, and the game does the rest. **There is no limit on the count** beyond the roster's own ([the
roster's size](#the-rosters-size-since-020-dev29)). Nothing is hooked on a dedicated server, nor on a client where no mod adds a
roster NPC. It resolves on all six supported client builds; it was checked against the game's code, not yet in a running
game. The cause and the game's code: [docs/re/npc-roster.md](../../re/npc-roster.md#the-summoning-menus-lists-16-entries-no-allocator-b335-all-six-client-builds).
`kiln.log` says `summon room: installed` once at the start of a client where it is on; a future game build the feature
does not resolve on logs a warning there instead (more than 16 listed villagers can still stop that build's game).

## When the whole build fails (since 0.2.0-dev.29)

The boot build serves one shared pack for every mod: the game's knowledge, journal and NPC collection, rebuilt with all
of the mods' entries. When that whole build fails, nothing of any mod's native quests, knowledge or NPCs is served, and
a world loaded so drops all of that progress at its next save. So the start stops before any world loads, the same way
the roster's stop does (the steps above), with its own exit code and file:

| | The roster cannot be held | The whole build failed |
|---|---|---|
| Exit code | 0x4B02 (19202), Wine status 2 | 0x4B03 (19203, `KILN_KNOW_CONTENT_EXIT_CODE`), Wine status 3 |
| State file | `kiln/state/roster-refused.json` | `kiln/state/content-refused.json` (same fields; [launcher/contracts.md](../launcher/contracts.md)) |
| kiln.log | `roster: the start is stopped (pid …, exit code 0x4B02): …` | `native: the start is stopped (pid …, exit code 0x4B03): the mods' native quests, knowledge and NPCs could not be built at all (<what failed>); mods: …` |
| Message title (game client) | Kiln: the NPC roster is too long | Kiln: the mods' NPCs and quests could not be built |
| What to do | remove these mods, or update Kiln | remove or update the mods named; if it still stops, send `kiln/logs/kiln.log` to the mods' authors or to Kiln |

What counts as the whole build failing, and what does not:

| Case | Stops the start | Why |
|---|---|---|
| One mod's files throw when they are read (a `kiln.mod.json` field of the wrong type, such as `"side": 5`) | **no**: that mod is left out and named (`native: <mod>: reading its files failed (…)`), every other mod is read, built and served; a required boot mod is refused through kiln.boot by name (0x4B01) | one mod's error |
| The read throws in a way that is no one mod's (listing the profile's mods or the mods folder fails: an allocation failure, a path that does not convert) | yes, naming the mods read before it that ship such content | nothing is built. Inside a boot generation the knowledge collector's refusal names no mod, and kiln.boot stops with 0x4B01 |
| The build throws | yes, naming the mods that ship such content | nothing is built |
| The shared resources do not build (the manifest's `failed`: the game's knowledge, journal or NPC collection missing or damaged, two mods defining one clone, a template the game does not have) | yes, naming the mods the build was to serve | nothing is served |
| kiln.assets refuses the built knowledge, journal, NPC collection or a template, or kiln.assets is not there | yes, naming the mods the build was to serve | the shared pack is not served as it was built |
| The hook on the game's resource start (`assets/ResourceInit`) is not resolved or cannot be installed | yes, at Kiln's start (or in a boot generation's prepare), naming the mods that ship such content | nothing would ever build the pack (a game client whose resources were up before Kiln builds at once and does not stop) |
| One mod's own errors (its entry `ok: false`, its files skipped) | **no**: that mod loads without its native content, the log names it, the others are served | as before; a required boot mod is still refused by kiln.boot (0x4B01) |
| No enabled mod ships native quests, knowledge or NPCs (no files, or files with none) | **no** | nothing to lose |
| The roster cannot be held | as the roster (0x4B02), not as this stop | the more precise reason |

Chat quests (`"journal": "chat"`), chat conversations (`"native": false`) and ordinary placement of an existing game
NPC need no rebuilt resources. A missing native-resource hook does not stop a start containing only those inputs.

The stop is a start-time act only, as the roster's: once a world is present or has run in this process, kiln.log says
`native: the start could NOT be stopped: …` and the process goes on without the mods' native data. A required boot mod
whose content the failed build left out is also reported to kiln.boot (0x4B01) afterwards, but the stop above comes
first. Never restart on exit status 3 either: the next start stops the same way.

**Lab switch** `kiln/control/knowledge.fail-build` (read once at the start, a warning at every start while it is there;
never needed in play): its first word forces one kind of whole failure without a broken game: `read` (the read throws
after every mod was read, a failure that is no one mod's), `compile` (the build throws), `shared` (the build cannot read the game's
`GameKnowledgeResource`), `assets` (the built pack is not given to kiln.assets), `hook` (the hook on `ResourceInit` is
not installed), or `late` (the build serves as usual; 30 steps after the server world's first one the stop is asked
for, which must log that it could not be stopped and must not end the process). Each stops only when a mod ships such
content, as the real failure does. Another word is ignored with a warning.

Tested: host, `native/services/quests/tests/run.sh` (`native_pack_test.cpp`: native_pack.cpp with fake Kiln
services and a fake build: every case above by its real cause and by the switch, with and without a boot generation,
one mod with a wrong-typed `kiln.mod.json` field beside good ones (optional and required in a boot generation), and the
texts of both stops). Lab: `mods/tests/content-stop-test/lab.sh` (a dedicated server: a normal start, each
switch, one broken mod beside a good one, `late`, and no content with the switch on).

## API

```csharp
using Kiln;

// what the boot build made (any thread)
NativeModInfo? m = NativeQuests.Mod("npcsample");              // Ok, Errors, Knowledge, Quests, Lines, Npcs, Markers, Computed
uint? met = NativeQuests.KnowledgeId("npcsample", "tobin_met");
uint same = NativeIds.Knowledge("npcsample", "tobin_met");     // the rule itself, no build needed
await Knowledge.World.Grant(met!.Value);                       // or Knowledge.World.Grant("npcsample:tobin_met")
await Knowledge.GrantUnchecked(EntityId.None, 0x12345678);     // for tests of the game's own rule: an unknown id goes to the game's apply, which drops it

// the mirror (tick thread); needs no player, so a test can ask it
bool shown = NativeQuests.ShownByGame(def);                    // says native, and the boot build made it
IReadOnlyList<NativeWanted> w = NativeQuests.Wanted(fullId, holder);   // what the knowledge should hold now: ("done", id, 1), ("gather.count", id, 2), ...
bool holds = NativeQuests.Holds(m.Computed[0], holder);        // a computed condition or hand-in, as the engine sees it
NativeQuests.Resync(holder);                                   // write it again now; the engine does at every change, join and reset, and every 2 s

// villagers (tick thread)
Villager? v = Villagers.Find(templateGuid);   // or Villagers.Of(entity), Villagers.List()
v.GoTo(pos);                                  // the game's GoToPosition: walks there (path grid: a player nearby; ignored in state Start); home stays
v.Teleport(pos, yawDegrees: 90);              // the game's Reset: moves it, and that becomes its home (a bed beyond 50 m of it is dropped)
v.Stay();                                     // holds it where it stands; home and bed stay (since 0.2.0-dev.31.32)
v.Follow(player, distance: 4, catchUp: 40);   // repeated GoTo; the engine's teleport beyond catchUp; home and bed stay
v.FollowWith(player, new VillagerFollowOptions { StartDistance = 4.5 });  // since 0.2.0-dev.32: sets off sooner
v.StopFollowing();                            // ends a Follow or a Stay
// beds: Survivors.Find(new SurvivorId(v.NpcId))?.Bed, Survivors.AssignBed (survivors.md); see "Villagers: follow, stay, home and bed"
VillagerState s = v.State;                    // keen::active_npc::State
Villagers.Watch(v.Entity);                    // VillagerStateEvent about 4x a second (all villagers: 1x a second while subscribed)
[Subscribe] void OnState(VillagerStateEvent e) { /* e.Entity, e.NpcId, e.From, e.To */ }

// since 0.2.0-dev.31.33 (mod API 0.2.30)
v.HoldAt(stationSpot, TimeSpan.FromSeconds(90));        // walk there and wait there 90 s; home stays where it is
bool held = v.IsHeld;                                  // a HoldAt or a Follow runs
v.Release();                                           // the game decides for it again, where it stands
[Subscribe] void OnMoved(VillagerHoldMovedEvent e) { } // since 0.2.0-dev.32: the game teleported a held villager off his spot
[Subscribe] void OnUnreachable(VillagerHoldUnreachableEvent e) { } // since 0.2.0-dev.32.2: repeated walks ended without progress
VillagerRanges? r = v.Ranges;                          // its bed and work radius (50 m and 8 m for the vanilla villagers)
v.SetRanges(bed: 120, work: 30);                       // this villager's only; the calling mod's layer

// since 0.2.0-dev.31.34 (mod API 0.2.31)
Villagers.AppearedOrPresent += v => { /* those already there first, then each one that appears */ };
```

### A villager appears (since 0.2.0-dev.31.34)

`Villagers.AppearedOrPresent` (Living Legends #30) raises every villager in the server world once: first those already
there when you subscribe (at the start of the next step), then each one that appears, whether the world loads, a
villager streams in as a player comes near, a mod spawns an NPC template or a recruit arrives. It is the villagers' form
of `Players.JoinedOrPresent`: each handler gets its own pass, it is raised in your mod's tick on the tick thread, and it
goes when your mod unloads. The game raises nothing when a villager's entity comes into the world, so Kiln looks: one pass
over the entities with `DynamicActiveNpcState` about once a second while a handler is subscribed (and at once for a new
handler's first pass), so a villager is raised within about a second. A villager is its entity and `NpcId` in one server
world: one that goes (streamed out, destroyed) and comes back is raised again, and another world (a hosted world loaded
again) starts over. Nothing is raised on a joined client.

Why an event of its own and not `VillagerStateEvent` from `Invalid`: that event is posted once to every subscriber and
reports changes of villagers already known; giving it an arrival would send every existing subscriber a burst at each
world load, and it could not give a handler subscribed later the villagers already there.

Day plans are [routines.md](routines.md); beds, stations and quest calls: "Related pages" above.

### A villager's home (since 0.2.0-dev.31.33)

`Villager.Home` reads his home (`ActiveNpcStateSaved.spawnPosition`; null when he is gone or has none).
`Villager.SetHome(pos)` makes `pos` his home and **leaves him where he stands** (Living Legends #26: before, the only
way was `Teleport`, the game's Reset, which moves him there too). It is a tracked write of that one field, under
kiln.creatures' own declared name, so your kiln.mod.json lists nothing; the save keeps it like a home the game set. The
task answers after the next step (`WorldWriteResult.Ok`; `Unchanged` when it was that already).

From then on the game goes by the new home: with a player near he drifts back to its surroundings in his routine, his
leash (51 m for the game's villagers) pulls him there, and the bed upkeep drops a bed farther than his bed radius
(50 m, or `SetRanges(bed: …)`) from it, for good, within about a second; a running `Follow`, `Stay` or `HoldAt` widens
the bed radius with its leash layer, so then the bed goes when it ends. The drop raises `SurvivorAssignmentChangedEvent`
(`ByKiln` false). So keep his bed within that, or give him one near the new home (`Survivors.AssignBed`). A `Follow`,
`Stay` or `HoldAt` that runs goes on, measured from the new home.

`SetHome` refuses a place outside the world (`ArgumentException`: 0 to 10240 m east and south, 0 to 2560 m up, with
512 m to spare), as it refuses NaN and (0, 0, 0). It does not check that he can stand there: the game takes him to that
very place when it takes him home, so give a place on the ground, not in a wall or under the terrain.

```csharp
var home = v.Home;                                     // where he lives now
var r = await v.SetHome(nearHisBed);                   // he stays where he is; his home is back by his bed
if (!r.Ok) Log.Warn(r.Reason);
```

Capability `villagers.home` (kiln.creatures 0.2.0-dev.31.33 declared its writes, and `world.tracked_writes` is on):
off, `SetHome` throws `KilnUnavailableException`. Server side, like every villager command.

### Holding a villager (since 0.2.0-dev.31.33)

`Villager.HoldAt(spot, hold)` is the game's GoTo, then a **hold**: for `hold` (from the call; `Timeout.InfiniteTimeSpan`
until `Release`; longer than 1 day warns once, [limits](../modding/limits.md#known-to-work-and-above-it)) Kiln keeps the villager at the spot, and **its home stays where it was** (no Reset, no Teleport):

- At each of its decisions it stands (the game's own Idle), instead of the game's choice: no roaming around home, no
  seat, no workbench, no socializing it starts itself, no bed. Every sleep check answers no, at night too
  (kiln.routines' keep-awake prefix), also while it still walks there.
- When it is more than `Villagers.HoldRadius` (4 m) from the spot and not walking, Kiln sends the GoTo again, at most
  every 4 s: after a neighbour called it over, a player talked to it, or the game's walk ended short.
- It ends with the time, `Release`, `GoTo(target)`, `Teleport`, `Stay`, `Follow`, the villager's despawn, the world's
  stop or the calling mod's unload. Then the game decides for it again where it stands: send it back yourself.
- A routine on it (`Routines`) is suspended as by any manual command, and stays so until its owner's `Resume`
  (which also ends a hold).

What stays the game's: it arrives within about 2 to 3 m of the point (its walk's arrival radius, not Kiln's), on the
nearest place its path grid reaches (a point inside a wall or between floors can end on the floor above: aim at open
floor a step from the station). A spot with no walkable ground near it (in the air, inside rock) can end each walk at
once where he stands, so he stays put while Kiln sends the GoTo again every 4 s. Since 0.2.0-dev.32.2 this raises
`VillagerHoldUnreachableEvent` after repeated failures (below); no teleport is needed. Put the spot on open ground:
`Queries.GroundBelow` can help find it. Water, a player's building cursor and dialogue still interrupt him; a neighbour's
call to chat still takes him a moment (then Kiln sends him back). **The way home:** the game teleports a villager home and lets
it roam once it is farther from home than its template's larger radius + 1 m (`ActiveNpcStateSaved.spawnPosition`;
51 m for the vanilla villagers, static RE: the FSM wrapper, docs/re/creatures.md §18). For a spot out there `HoldAt`
widens that leash for this villager while the hold lasts, as `Follow` and `Stay` do: his bed radius, in a layer of
Kiln's own on his private template copy (never saved; `Ranges` shows it), put back on top when a mod's `SetRanges` is
written over it. When the hold ends there, the game takes him home, with his home and bed as they were. Kiln does not
send the GoTo again while he walks (the game's GoTo walks in state Roam).

**The game's unstuck step** (since 0.2.0-dev.32, mod API 0.2.33; Living Legends #44). Whatever holds him, a villager whose
walk makes no headway for about a second is teleported by the game itself: where he stands, then **home**, then **to his
bed** (`NpcCommon.unstuckTries`, static RE: docs/re/creatures.md §18 "The unstuck step"). A spot his walk cannot reach
(a cellar, behind a wall, another floor) does that within seconds, and every GoTo Kiln sends again continues it: this,
not the leash, is the "back home mid-hold" of a station spot 38 m from home (Kiln had widened the leash to 256 m there).
Since 0.2.0-dev.32 Kiln watches for it: at each look (once a second) a teleport (his `TeleportCount` changed; without
one, a jump of more than 12 m) that moved him at least 4 m and off the spot posts **`VillagerHoldMovedEvent`**
(`Villager`, `Spot`, `From`, `To`, `Reason`: `Home` within 4 m of his home, else `Elsewhere`; `Owner`, the hold's mod),
then Kiln takes him back to the spot with the engine's teleport (fast travel's: his home stays), at most once every
10 s. A handler sets `Return = false` to leave him there (the hold's GoTo then walks him back, at once), or may
`Release` him or give him another hold. The hold goes on either way: `IsHeld` stays true. Where Kiln's teleport lands
(the game's ground search: the nearest walkable floor within about 10 m) counts as the spot from then on, also for a
`HoldAt` at the same spot again, so no new walk of the unreachable spot starts the steps again. A teleport that leaves
him on the spot is no move; one that moves him less than 4 m (the step's first, where he stands) is none by itself, but
the second such since he last stood on the spot is (a spot near his home: its "home" teleport moves him a few metres or
centimetres, so before this he stood at home for the whole hold while every resent GoTo fed the steps; then `From` and
`To` are close together). Without kiln.world's
teleport (`Teleport.Available` false) the event comes and the GoTo walks him back. A spot beyond a leash Kiln could
not widen on this build (the warning in kiln.log) has `Return` false to start with: the game's way home would take him
straight back.

```csharp
[Subscribe]
void OnMoved(VillagerHoldMovedEvent e)
{
    if (e.Owner?.Id != Info.Id) return;                       // another mod's hold
    Log.Info($"{e.Villager}: moved {e.Reason} ({e.From} -> {e.To}); Kiln takes him back to {e.Spot}");
    // e.Return = false;                                      // or: let him walk back; e.Villager.Release() to let go
}
```

#### A spot he cannot reach (Since 0.2.0-dev.32.2)

**`VillagerHoldUnreachableEvent`** tells the holding mod that repeated walks to its spot ended where the villager stood.
It is a notification, not a command failure: **the hold stays active**, its GoTo retries continue, and Kiln does not
release or teleport him because of this event. Living Legends, for example, can mark that station unavailable and
release its worker, choose another spot with `HoldAt`, or leave the hold alone so a later terrain change can help.

| Property | Meaning |
|---|---|
| `Villager` | The held villager. |
| `Spot` | The requested hold spot. |
| `At` | Where he stands when Kiln posts the event. |
| `Owner` | The holding mod's `ModInfo`; null for a hold without a mod. All subscribers see the event, so filter this. |
| `Reason` | `VillagerHoldUnreachableReason`: `NoGround`, `InsideGround` or `NoPath`, classified by the ground ray below. |
| `Attempts` | Consecutive stalled attempts that triggered the event (currently 3), not every GoTo a renewing mod sent. |

An observation window starts with a GoTo Kiln sends while he is off the spot, unless he is in Start, Invalid, dialogue,
water or building-cursor avoidance. After at least 4 s, the attempt counts as stalled if he is Idle or DecideTask,
still more than `Villagers.HoldRadius` (4 m, full 3D distance) off the spot and less than 1 m from where the attempt
started. A walk still in Roam is left alone, however long it takes. Movement of at least 1 m resets the stall count.
Any other state seen at a once-a-second look drops that window unjudged, even before judgement (an interruption took
the GoTo); an observed teleport resets the stalls and window. With uninterrupted retries, three stalled attempts
normally take about 12 s. Frequent renewals
can add a look's delay between windows, but do not restart a window already open or prevent the event.

Only after three stalls does Kiln cast a voxel ray from **2 m above the spot down 6 m** (to 4 m below it):

- **`NoGround`**: the loaded ray was clear, with no surface in that segment (a spot in the air).
- **`InsideGround`**: the first hit was more than 0.5 m above the spot (inside rock, a wall, or insufficient headroom).
- **`NoPath`**: another hit, or no answer from the query (unavailable service, unloaded area, refusal or exception).
  This is the fallback after failed walks, **not** a separate path-search result or proof that no route can ever exist.

A spent ray budget (`BudgetExceeded` or `FrameBudget`) is retried at the next once-a-second look, at most three ray
attempts in total until arrival or a new spot, then falls back to `NoPath`. An off-spot teleport resets the failed walks,
not this ray budget. Otherwise there is just one ray, never a ray per tick or per resend.
Kiln does not call `FindPath` or spawn a helper. The ray sees terrain and building voxels, not props or creatures.
**The game's ray response when starting deep inside solid rock is not verified**: a deeply buried spot may be reported
as `NoGround` rather than `InsideGround`. The failed-walk event still comes; treat the reason as a diagnostic hint,
not a guarantee that the proposed replacement spot is safe.

The event is posted on the **server's tick thread**, only once for that spot until he reaches it or the spot changes.
Reaching means within 4 m of the spot (or of Kiln's accepted return-teleport landing), observed by Kiln's hold pump.
The once-a-second sampling can miss an arrival or interruption that starts and ends entirely between looks: this event
reports the observed failed walks, not proof that the spot is unreachable.
Renewing `HoldAt` at the same spot (less than 0.5 m away, the existing renewal tolerance) preserves the observation and
notification state. `Release` followed by a new `HoldAt` is a new hold. Expiry, despawn, world stop and mod unload discard
the observation with the hold. A villager who stays in Roam is not counted as stalled here; the game's unstuck teleports
use `VillagerHoldMovedEvent` above. That event's `Return` switch does not exist on `VillagerHoldUnreachableEvent`.

```csharp
[Subscribe]
void OnUnreachable(VillagerHoldUnreachableEvent e)
{
    if (e.Owner?.Id != Info.Id) return;  // never change another mod's hold
    Log.Warn($"{e.Villager}: cannot reach station at {e.Spot} from {e.At}: {e.Reason} after {e.Attempts} attempts");
    e.Villager.Release();               // this mod's policy; the event itself does not release him
    // Or give him another HoldAt at a different, open-ground spot, or take no action.
}
```

Capability `villagers.hold` (kiln.routines 0.2.0-dev.31.33 with `routines.decisions` on): off, `HoldAt(spot, hold)`
throws `KilnUnavailableException` and nothing is sent. Server side: a dedicated server, a co-op host and a solo world
the same; joined players (with Kiln or without) see the villager as the server moves it.

### Following (since 0.2.0-dev.31.33)

A `Follow` holds its villager the same way while it runs: it stands at its decisions (the morning routine no longer
takes it away from you), stays awake, and Follow's first look at it, when it is asleep, on its way to bed, seated, at
work or socializing, sends a GoTo toward the target at once whatever the distance: the game's GoTo takes a villager out
of any state but Start, so **Follow wakes a sleeper**. While following, a villager that falls asleep (a build without
`villagers.hold`) gets the GoTo again at each look. Ends as before; `Release` ends it too.

**A sleeper in his bed gets up the game's way** (since 0.2.0-dev.32.3; Living Legends #48, Marshall). The GoTo took a
villager out of his sleep where he lay, on the bed's sleep slot, and skipped the game's own way out of bed: he stood on
the bed and never followed (from the ground he followed fine). Now his Follow's hold has kiln.routines finish his sleep
the way the game does when he wakes in the morning: he plays the get-up, the game puts him back where he stood beside
the bed before he lay down, and then he stands in the hold until the Follow walks him after the target. Kiln sends him
nothing while he gets up (no GoTo and no catch-up: the game's step back to the bedside would undo a teleport), at most
8 s; a kiln.routines that cannot do it (older than 0.2.0-dev.32.3) or a villager still in bed after 8 s gets the GoTo as
before. A sleeper on the ground gets up the same way. `HoldAt` on a sleeper still sends its GoTo at once (unchanged).

**Walking after the target** (since 0.2.0-dev.32, mod API 0.2.33; Living Legends #45). A follower sets off once the
target is farther than `distance` + 2 m. While he walks, Kiln looks every half second and aims his GoTo again at where
the target is now, when it has gone 2 m on from his last aim, or when he has reached his aim (within 3 m, where the
game's walk ends) while the target is still farther than `distance` and has moved at least half a metre from that aim
(a target that stands, its position drifting a little, gets no new walk); at most every half second, until he is within
`distance`. Before, a GoTo went once a second and only while the target was beyond `distance` + 2 m: at a walking
pace he reached the old point, stood up to a second, and set off again (Roam and Idle every 2 to 5 s). Each GoTo is a
new path for the game, so a follower costs at most two path requests a second (one a second before, while far).
`Villager.FollowWith(target, options)` takes `VillagerFollowOptions`: `Distance` (4; below 1 m warns once and uses the requested distance), `CatchUp` (40), `StartDistance`
(null: `Distance` + 2 m; at least `Distance`: 4.5 with the default 4 sets him off 1.5 m sooner, about a second at a
walk) and `ReAim` (true; false: the follow of before, a GoTo once a second while the target is beyond
`StartDistance`). `VillagerFollowOptions.Default` is `Follow(target)` exactly. A name of its own, not a Follow overload
(a method group that shipped takes no new overload). Bad options throw `ArgumentOutOfRangeException` before anything
changes. A `Stay` is unchanged (a look a second, the GoTo beyond 4 m).

```csharp
v.FollowWith(player, new VillagerFollowOptions { Distance = 3, StartDistance = 3.5 });  // close behind, off at once
```

**When the target is out of his reach** (since 0.2.0-dev.32.3; Living Legends #50, Marshall). On a bridge, a ladder, a
spiral staircase or a platform the player jumped to, the game's walk to the target ends where the follower stands (it
has no path there), and the game's own roam then took over: it walks a villager to a random point around his home, so he
walked toward home and back while the gap stayed under the 40 m catch-up. Now a follower's hold keeps the game's roam
off him (kiln.routines' `KILN_ROUTINES_HOLD_NO_ROAM`): he stands where his walk ended, and when he has made no headway
(less than 1 m) for `NoPathCatchUp` (6 s, `Follow`'s too) while the target is farther than `StartDistance`, he is
teleported next to it as at `CatchUp`, whatever the distance (the same teleport, his home and bed kept). Mods keep their
`CatchUp`; `NoPathCatchUp = TimeSpan.Zero` turns the early catch-up off (he waits where he stands until the target comes
back within reach or goes beyond `CatchUp`). The time runs only while he could walk: not while a player talks to him
(the game keeps him facing the player then) and not while the target is in the air. **Standing near the target** he is
idle too: the game's roam after a player's talk or a seat no longer walks him off toward home and back (the pacing
Marshall saw while standing still).

```csharp
v.FollowWith(player, new VillagerFollowOptions { NoPathCatchUp = TimeSpan.FromSeconds(3) });  // over gaps sooner
```

**His home stays his in a player base** (since 0.2.0-dev.32.3; Living Legends #51, Marshall). The game makes a villager
who stands more than 150 m from his home inside a player base live there: at every update with a player near, his
position becomes his home. A villager of the game's own never gets that far (his 51 m leash takes him home first); one
Kiln holds with a wider leash does, whether he walked in or a catch-up put him there, and his bed was lost once the Follow
ended (the bed more than 50 m from the new home). A put-back did not hold (the game wrote the base again at the next
update). Now `Follow`, `HoldAt` (a Wait) and `Stay` keep his home: kiln.routines puts it back in the same update, before
the game's way home and its bed upkeep read it (`KILN_ROUTINES_HOLD_KEEP_HOME`; a Stay's hold is a passive one that
decides nothing), and keeps doing so for a moment after the Follow or hold ends, until the game has taken him home or he
has left the base. A home your mod sets while he is held (`SetHome`, or `Teleport`, the game's Reset) is the one kept from
then on. `VillagerFollowOptions.KeepHome` and `VillagerHoldOptions.KeepHome` (`Villager.HoldAtWith`; both default true)
let the game re-home him instead, for a mod that moves villagers to another base by walking them there. Needs
`routines.keep_home` on the game build (both exes today); off, the home is not kept and Follow, HoldAt and Stay hold as
before.

```csharp
v.FollowWith(player, new VillagerFollowOptions { KeepHome = false });            // let him move into the base you lead him to
v.HoldAtWith(spot, TimeSpan.FromMinutes(5), new VillagerHoldOptions { KeepHome = false });
```

**Follow right after `Release()`** (since 0.2.0-dev.32.3; Living Legends, Marshall). "Come with me" from a Wait far from
home is `Release()` then `Follow()`: the release takes the hold's wider leash off at once, and the Follow widened its own
only at its first look, so a game step in between saw the game's 51 m leash, took the villager home, and the Follow then
caught up at once (he appeared 1.5 m beside the player instead of walking over). A `Follow` and a `Stay` now widen the
leash for where he stands when they start.

### A villager's ranges (since 0.2.0-dev.31.33)

`Villager.Ranges` is its bed radius (how far from home its bed may be: the game's bed upkeep frees a bed farther away,
and `Survivors.AssignBed` refuses one, `BedOutOfHomeRange`) and its work radius (how far it looks for a place to work,
sit or look at): its ActiveNpcState's `searchTargetSetup.bedRadius` and `.targetRadius`. `SetRanges(bed, work)` (tested 1 to
256 m; any finite positive range is accepted with a warning outside that band, null keeps one, [limits](../modding/limits.md#known-to-work-and-above-it)) changes them for **that villager only**: it is the calling mod's layer on the villager's private
copy of that template component (kiln.creatures' `CreatureRef.Ai`; the engine reads template data through a slot per
entity, and the bed upkeep, Kiln's `AssignBed` check and the game's way home all read through it). The game reads it at
once; the way home (the larger radius + 1 m) moves with it. A Follow, a Stay or a HoldAt that takes a villager far from
home widens his bed radius in Kiln's own layer while it runs (0.2.0-dev.31.32; HoldAt since 0.2.0-dev.31.33). The layer
written last is the one the game reads, so Kiln puts its own back on top after your `SetRanges` (it is at least 256 m,
the most `SetRanges` takes) and reads the leash again after a `ResetRanges`: a long Follow is never cut short by a range
you set meanwhile, and your value shows again when Kiln's layer comes off.

It comes off when the mod unloads (`ResetRanges` sooner) and **is not saved**: the copy lives as long as the villager's
entity, and a world load makes a new one (a hosted world loaded again in the same game too: Kiln takes an older world's
ranges off at the next world's first update, or at your first `SetRanges` there). Set it again when the villager is in the world, for example from your world
data:

```csharp
sealed class Ranges { public Dictionary<uint, double> Bed { get; set; } = new(); }

[Subscribe] void OnWorld(WorldLoadedEvent e) => _ranges = WorldData.Get<Ranges>("ranges");
// when a villager is in the world (the game spawns it after the world loads):
if (_ranges.Bed.TryGetValue(v.NpcId, out var m) && v.Ranges?.Bed != m) v.SetRanges(bed: m);
```

C: `kiln.creatures.npc_command(const KilnNpcCommand*)` (appended; any thread), `kiln.knowledge.native_manifest(buffer, cap, &len)`
(appended), `KILN_KNOW_REQ_UNCHECKED` in `KilnKnowledgeRequest.flags`.

## Verification

### Offline (`python3 -m unittest discover -s tools/kfc/tests -p test_questbuild.py`, 16 tests)
The same C++ as kiln-quests.dll, compiled for Linux, on resources tools/kfc reads from the installed client. The result is decoded with the
game's reflection. Checked: every vanilla and every new knowledge id found by the game's bucket rule with the right type and
scope; the game's arrays unchanged in the rebuilt resources; moved quests and roster entries decode to the same values; the
journal's requirements name the manifest's objects; a clone's NpcId and lines; the lines' voice-over GUIDs against the cook's
UUIDv5; Balthazar's vanilla lines intact and nothing else in his template moved; a marker for every step with a place, its requirements, tag and type; the journal's counter in the shape the
game's own step uses (`SimpleCount GreaterThan n-1`); one query per line, with hand-ins and computed conditions; the Warden's chain with no keys and the C# quest from its shipped file; `"journal": "chat"` and `"native": false` building nothing; topics for a giver
without a dialogue; bad input reported and nothing built; every constant of the builders against the game's reflection.

### Lab (no player; `mods/tests/quest-native-test`)
The whole sequence on one build, from a clean save: 175 PASS, then 59 after a restart, 7 after a restart without the mod, 5 with the mod back; 0 FAIL, one `[E` line, the deliberate "gave up". Log
excerpts: [services/quests.md](quests.md) and [docs/re/quests.md](../../re/quests.md) section 11. In short:

| Row | Check | Result |
|---|---|---|
| Q3 | negative: a new id without the rebuilt map | Kiln refuses it; the game's own apply drops it |
| Q3 | with the map: world bool, counter, flags accepted | PASS |
| Q3 | the world save keeps them across a restart | PASS |
| Q3 | a restart without the mod drops them | PASS |
| Q3 | the mod back: its knowledge stays lost, the ids work again, a world quest's state returns from the engine's sidecar | PASS |
| Q3 | engine state mirrored, the game's evaluator sees the step visible, then done; survives a restart | PASS, world-scope quest |
| Default | a quest with no journal key is in the game's journal | PASS |
| Mirror | complete through a line of the menu, after an action that ended off the tick thread: the knowledge ids, the game's evaluator on the line's own query going false, a second pick refused, a reset clearing it, all of it twice | PASS, world-scope quest |
| Counter | the journal's counter object at 0, 2, 3 of 3, and back to 0 after a reset | PASS |
| A moment on screen | a step already fulfilled: its counter full at once, still open after 343 ms, passed at 3437 ms | PASS |
| Hand-in | not on offer without the items or with too few, on offer with them, refused and staying on the step without, what the mirror wants after it; a reset, then again | PASS, synthetic holder |
| Conditions | all/level/not/item, available with a requirement, a gate with an `if`: one object each, true and false at the right moments | PASS, synthetic holder |
| Places | an NPC and two Vukah asked for the middle of the base: on the voxel surface, at least 20 m from every base zone; the marker there, named by the journal's step | PASS |
| Creatures | verified after 8 s; one destroyed: logged, a new one elsewhere, the marker follows; destroyed again: gives up as an error; a reset ends it | PASS |
| N | a game NPC placed once, survives restart, a second spawn is destroyed | PASS |
| N | a clone in the roster: locked is destroyed; unlocked lives; one per world; registry follows | PASS |
| N | a clone without a roster entry | PASS |
| N | the entity's template slot reads the rebuilt data (override and clone) | PASS |
| N | `NpcCommandEvent` Reset moves it and sets its home | PASS |
| N | `GoTo`, `Follow`'s walking, `VillagerStateEvent` | **not seen in the lab**: the game ignores GoToPosition while an NPC is in state Start, and without a player NPCs stay in Start, so no state ever changed. Manual test |

A player's own knowledge cannot be written without a player, so the player-scope rows assert what the mirror wants (`NativeQuests.Wanted`, `Holds`) and the writing is shown by world quests, through the same code. Player maps, the client's reads and everything drawn are not covered without a player.

### To repeat
```sh
export KILN_OUT=<build dir>
mods/samples/NpcSample/build-assets.sh
for m in tests/quest-native-test/quest-native-test.csproj:quest-native-test samples/NpcSample/NpcSample.csproj:npcsample samples/quests-sample/QuestsSample.csproj:quests-sample; do
  dotnet build mods/${m%%:*} -c Release -o $KILN_OUT/mods/${m##*:} --artifacts-path $KILN_OUT/dotnet; done
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any
bash -c 'ulimit -e 1; exec nice -n 19 ionice -c 3 tools/lab/lab.sh start <lab>'; grep -a 'quest-native-test' ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log   # run 1
tools/lab/lab.sh stop <lab>; tools/lab/lab.sh start <lab>                                                     # run 2: the save kept it
# without the mod:
mv <lab>/kiln/mods/quest-native-test/quests{,.off}; rm <lab>/kiln/data/kiln-quests/native/quest-native-test.json   # what it defines in code
touch <lab>/kiln/mods/{npcsample,quests-sample}/.disabled                                                     # the negative test, and the drop
```
The test changes the lab's world: after the whole sequence it only says so. Copy the save back and delete `kiln/data/quest-native-test/state.txt`, `kiln/data/worlds` and `kiln/data/kiln-quests` to repeat it. Without quest-engine-test in the same lab: both use `QuestInput`.

## Manual test
```sh
export KILN_OUT=<build dir>
mods/samples/NpcSample/build-assets.sh
dotnet build mods/samples/NpcSample/NpcSample.csproj -c Release -o $KILN_OUT/mods/npcsample --artifacts-path $KILN_OUT/dotnet
tools/client/client.sh backup-saves
tools/client/client.sh deploy --real --policy any --mod $KILN_OUT/mods/npcsample
```
Launch; click Skip on "Processing Vulkan shaders". Play → **LOCAL** tab → slot 1 (a character copy), host offline. Never the STEAM tab.
`kiln.log` must show `saves: world loaded: slot 0x0002 (world1.ksd)`. Commands go through the console folder:
```sh
C=~/.local/share/Steam/steamapps/common/Enshrouded/kiln/control/console
echo 'npcsample here' > $C/here.cmd
```

| # | Do | See or hear | `kiln.log` |
|---|---|---|---|
| N1 | Boot | | `knowledge: native: 1 mod(s): 17 new knowledge object(s), 1 quest(s), 1 NPC(s) in the roster, 3 template(s), <more than 0> text(s)` |
| N2 | In game, `npcsample here` | Tobin, with the fisher trader's look, about 3 m east of you | `npcsample: Tobin is at (…)` |
| N3 | Talk to him | Title "Tobin the Wanderer"; greeting "Well met, Flameborn. The night is cold and my fire is dying."; two 523 Hz beeps (three 784 Hz with German voice) | |
| N4 | Read the topics | "I can find you some kindling." with an attention marker, "Who are you?". No "Here are your twigs." | |
| N5 | Pick "Who are you?" | "Just a wanderer. I trade a little…", no sound | `quests: native: … chose npcsample:tobin hello[2]` |
| N6 | Pick the kindling topic | "Three twigs would do. Bless you." and a 997 Hz chime, 0.5 s; the game's new-quest notification | `chose … hello[0]`, then the quest started |
| N7 | Open the journal | "Kindling for Tobin", fisher portrait, step "Gather 3 Twigs for Tobin" with a counter 0/3 (holding twigs: it shows them for about 3 s, then passes) | |
| N8 | Open the map | Marker "Tobin's Kindling" 30 to 50 m from Tobin, outside any base; the game's waypoint pin there too | `tobin_kindling step gather: at (…) (the voxel surface, …)` |
| N9 | Talk to him with no twigs at the return step: `echo 'questadmin step <character> npcsample:tobin_kindling return' > $C/x.cmd` | "Bring the Twigs to Tobin" is active and its marker is on him, but **no "Here are your twigs." topic** | |
| N10 | `npcsample twigs` or gather 3, wait 2 s, talk, pick "Here are your twigs." | Thanks line and chime; 3 twigs taken; quest complete in the journal; about 100 XP; his summon tool in your inventory, named "Tobin the Wanderer", with the line "Tobin's Whistle" under the name. Talk again: the hand-in and the kindling topic are gone | `chose … hello[1]`, quest complete; **no** `must run on the tick thread`, no `FAILED` |
| N11 | Open his crafting menu, then the fisher trader's | "Tobin's Trade": 2 Twigs → 1 Plant Fibre, at both | |
| N12 | Journal > Survivors, before and after you hold his tool | The row reads "Tobin the Wanderer" / Fisher, with his portrait. The page: title "Tobin the Wanderer", text "Tobin the Wanderer trades a little and keeps a fire going…" (German: "Tobin der Wanderer", "… handelt ein wenig…"). Nowhere "Tobin's Whistle" as his name or "Calls Tobin to where you point" as his text | no `native:` warning about `summonItem` |
| N13 | In a base, use the whistle on a spot. Run `npcsample whistle` if it was used up, then aim at a bed | He moves there, then takes the bed | `npcsample status` shows him |
| N14 | `npcsample follow`, walk off, then `npcsample stay` | He walks after you, then stays there | `npcsample status` shows the state |
| N15 | Talk to Balthazar, if he's in this world | His usual topics plus "Have you met Tobin?", with chime | `chose npcsample:balthazar_tobin topic[0]` |
| N16 | Set text and voice language to German, talk to Tobin again | German text; three 784 Hz beeps on the greeting | |
| N17 | Quit to menu, host the same slot again | Quest still complete; one Tobin; the hand-in stays gone; no notification for the done quest | he isn't placed by the service: `npcsample here` spawned him, so no `native: NPC npcsample:tobin` line. Never `was placed once in this world and is gone` while he stands there |
| N17b | `echo 'questadmin reset <character> npcsample:tobin_kindling' > $C/x.cmd`, talk to him | The journal entry is gone; "I can find you some kindling." is back; the quest can be done again the same way | `tobin_kindling: reset` |
| N18 | Remove the mod | Game starts without him; the journal entry is gone | |

A topic missing at N4, or no `chose` line at N5, points at the client's option path.

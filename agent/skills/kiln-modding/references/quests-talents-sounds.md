# Talents, progression, quests, NPCs, sounds

Wiki: [talents](https://frostdev.io/kiln/wiki/talents), [progression](https://frostdev.io/kiln/wiki/progression),
[quests](https://frostdev.io/kiln/wiki/quests), [NPCs](https://frostdev.io/kiln/wiki/npcs),
[sounds](https://frostdev.io/kiln/wiki/sounds). `kiln lint` checks every format here.

## Client evidence

The dated [status page](https://frostdev.io/kiln/wiki/status) is the source for what a player has seen. Do not infer a new
block form, party scope, joined-player behaviour, UI or sound check from a server pass. Report the specific unobserved
result as "needs a client check".

## Progression (`Player.Progression`, service Players; works, seen with vanilla clients)
`Read()`, `AddExperience(n, source)`, `SetLevel(n)` (cap 50), `GiveSkillPoints(n)` (up to 60), `Unlock(node, force)`,
`Lock(node, force)`, `Respec()`. They return `Task<ProgressionResult>`: refusals are `Ok = false`, only bad arguments throw.
`PlayerExperienceGainedEvent` (0.2.0-dev.32.13, server): every XP gain the game announces (`Amount`, `Source`,
`QuestEntryId` for a quest reward), after it was paid; a quest reward the experience guard kept back has `Withheld`; observe
only. Check `Progression.Status.ExperienceGains`.

## Talents (`skills/*.json`, service Skills)
Both ways need `"side": "both"`, `"clients": "mod"`. Comments allowed, trailing commas not. Template: `kiln new talents`. dev.28+: talents can be staged in `OnBoot`
([boot.md](boot.md)); dev.29+ a game-tree node's `Icon` must be a file inside the mod's folder.
```json
{ "format": 1,
  "gameTree": { "nodes": [
    { "guid": "<fixed>", "name": "mymod_ward", "class": "Mage", "like": "0xcfa5985b", "from": ["0xcfa5985b"],
      "offset": [170, -40], "cost": 1, "configs": { "0x0a0c87e7": 2 },
      "texts": { "en": { "name": "Ward", "description": "+2 Intelligence." } } } ] },
  "trees": [ {
    "id": "mymod:ember", "name": { "en": "Ember Arts" }, "points": { "start": 1, "perLevel": 1 },
    "menu": { "en": "Ember Arts" }, "key": "K", "respec": true,
    "nodes": [ { "id": "kindle", "name": { "en": "Kindle" }, "col": 1, "row": 0, "cost": 1, "maxLevel": 3,
                 "icon": "icons/kindle.png", "effects": [ { "attribute": "Intelligence", "amount": 1 } ] } ] } ] }
```
- `gameTree`: drawn by the game, paid with its points. Put nodes in the file: on a dedicated server `GameTree.Define` counts from the
  next start (dev.27+: Kiln.Sdk bakes them into the mod at build, so they count from the first). `maxLevel` 0 to 7. Nodes past the game's caps are kept by Kiln (up to 4096), outside the character save.
- **Edit the game's own nodes in place (dev.32.37, kiln#236).** `"gameTree": {"edits": [{"node": "0x81d8b64f", "position": [3047, 4256],
  "links": ["0xd9c5f716"], "maxLevel": 3, "cost": 2}, {"node": "0xbb3cba58", "hidden": true}]}`, or C#
  `GameTree.Edit(0x81d8b64f, n => { n.Position = (3047, 4256); n.Links = [0xd9c5f716]; n.MaxLevel = 3; n.Cost = 2; })`,
  `GameTree.Hide(0x…)`, `GameTree.Edits` (state, `Error`, `Notes`). Fields: `position`/`move`, `cost`, `maxLevel`, `type` (never Root),
  `class`, `like` (another node's effect), `program`, `configs`, `scales`, `refs` (GUID configs), `attribute` (Strength… or a GUID) +
  `amount`, texts, `icon`/`iconFile`, `unlocksAbility` (null: none), `links` (replace), `addLinks`, `removeLinks`, `hidden`. The game's
  SKILLS page draws the edited tree; saves stay valid both ways (a level above the maxLevel of the tree loaded now is cut, a node no
  root reaches any more is taken out at the join, points back; also after the mod is removed). Mods apply in id order, a later field
  wins; one mod's link operations don't depend on its call order. Edit a node in one place: a code edit of a node the mod's own
  `skills/*.json` edits is refused. Hidden or added native nodes make the server refuse clients without Kiln by itself, and a Kiln
  client whose tree differs from the server's is refused at the join (declare `clients: "mod"` anyway). A cost raise can still
  over-budget a save: the game's free full reset.
- **A mod section on the SKILLS page:** a node with `"entry": true` (and a `position`) needs no link and starts the mod's own region of
  the game's canvas; the whole section (every Kiln node linked to it through Kiln nodes, links to game nodes or not; dev.33.4)
  is shadow nodes (paid with skill points, unlearned and reset at the Flame Altar, saved
  with the character). `attribute`/`amount` make a node an attribute node without `like`. Not a separate tab (not available).
- **A mod section's own root (dev.33.19, kiln#355):** `"type": "Root"` (C# `GameNodeDefinition { Type = "Root" }`) with a
  `position` on the game roots' inner ring (about 645 from the centre 4000, 4000) is a start like the game's twelve: never taken,
  no `cost`/`maxLevel`/effect fields (refused with the reason), `like` for its icon and texts, `color` colours its section. Link the
  section to it (`"from": ["<root's name>"]`); the first nodes are learnable from the start. Nothing about it is saved, so removing
  the mod is safe. No Kiln limit; past 32 roots in all only clients with `skills.page_overflow` keep every root in the respec check.
- **The SKILLS page's labels and node colours (dev.33.4, kiln#283; client look only, rows `skills.labels`, `skills.node_colors`).**
  `"gameTree": {"labels": [{"label": "0x65c29ce6", "direction": 20, "distance": 2000}, {"label": "0xd29d208f", "hidden": true},
  {"name": "spellblade", "text": "Spellblade", "position": [7000, 4000], "class": "Mage"}]}`: move, recolour (`class`, `color`
  `#rrggbb[aa]`, `intensity`), retext or hide one of the game's twelve spec labels (by tag id or GUID), or add one the game draws in its
  own font, colour and zoom. A position becomes a whole degree and a distance from the ring, as the game stores it. From code:
  `GameTree.DefineJson("{\"labels\": [...]}")` (replaces the mod's code labels; never baked). `"color"` on a node or an edit
  (`GameNodeDefinition.Color`, `GameNodeEdit.Color`; `"#rrggbb"` or `{"idle", "activated", "key"}`) colours its glow and hover card. A
  coloured `entry` colours its section's Kiln nodes. Links keep the game's state colours. Class still drives the rules.
  `SkillTreeCanvas.Labels` reads what the page draws (`SkillTreeCanvasLabel`: `Position`, `Direction`, `Distance`, `Color`, `Source`,
  `Mod`, `DisplayName`). A vanilla client and the server see the game's. Page `docs/kiln/services/skills.md` ("The SKILLS page's
  labels and node colours"). Not yet tried in a real game.
- `trees`: Kiln's own screen. Points: `{"start", "perLevel"}`, `{"share": 0.5}`, `TalentPoints.Custom`. `col`/`row` 0 to 31, levels to
  99. `requires`, `requireAll`, `pointsSpent`, `level`.
- Effects: `{"attribute", "amount"}`, `{"gameNode": "0x…"}`, `{"program", "configs"}`, `{"buff", "refresh"}`, `{"ability"}`,
  `TalentEffect.Callback(apply, remove)`.
- C#: `Skills.Register(new TalentTree {...})`, `Skills.HolderOf(player)`, `Skills.Unlock/Lock/Respec/Grant/Points/State/Has`,
  `TalentUnlockingEvent` (cancel with a `Reason`), `TalentChangedEvent`. Chat: `/talents`.
- **A talent change from the player's own client (dev.32.9, mod API 0.2.37; client, hosted worlds only).**
  `ClientSkills.Unlock(node)`, `Unlearn(node)` and `ResetAll()` (Kiln.Skills) ask for the change through the player's own input,
  as the game's skill screens do, and the game pays the Runes. Ask `ClientSkills.CanRequest` (row `client.skill_input`,
  `ClientSkills.RequestCapability`) first: it is off on a joined client, with the reason from `Capabilities.Why`; calling anyway
  throws `KilnUnavailableException`. Each available call returns a `ClientSkillRequestResult`
  (`Ok`, `Reason`, `Refusal`: `Busy`, `Stale`, `ModUnloaded`, `Rejected`; `Request`). **One request at a time for the whole client:**
  wait until `Request.IsFinal`, then send the next. A final state is not "unlocked": the server checks the node, its links, the points
  and the Runes, and the client shows its tree a few steps late, so read the tree afterwards (`ClientSkills.Nodes`, `Unlocked`,
  `Find`). The server unlocks a node only next to one the player has: apply a saved loadout in passes. Sample `TalentLoadout`; page
  `docs/kiln/services/skills.md` ("From the local player's client"). Not yet tried in a real game. `GameTree.GameRequest` stays a
  clientless lab tool and refuses a player who has a client.
- **The game's own skill-tree page (dev.32.14, client only): search and guide mods.** `SkillTreeCanvas` (Kiln.Skills) reads the
  open page's nodes and where they show (`Nodes`: `Id`, `Type`, `Position`, `Screen`, `Visible`, `DisplayName`; `View`;
  `FindNodes(text)`), highlights nodes by id, ids or display name for the calling mod (`Highlight(..., SkillTreeHighlightStyle)`:
  colour, `Ring`/`Disc`/`Square`, pulse, `Duration`; `Unhighlight`, `ClearHighlights`), and glides the view with the game's
  own glide (`CenterOn(id | name | canvas point)`, `PanBy(pixels)`). Ask `SkillTreeCanvas.Available` (row `skills.canvas`,
  `SkillTreeCanvas.Capability`) first: on only for client builds 27054636, 27063612 and 27093864; `View` and `Nodes` throw
  `KilnUnavailableException` when it is off. Every call that acts returns `SkillTreeCanvasResult` (`Ok`, `Refusal`: `NotOpen`,
  `UnknownNode`, `Unavailable`, `NotOnClient`, `InvalidArgument`; `Reason`) and never throws for the game's state; a name matches a
  node's `DisplayName` exactly (case ignored) and can be many nodes. Highlights are drawn by Kiln over the page, end with their
  mod and when the world is left; nothing is sent. Page `docs/kiln/services/skills.md` ("The game's skill-tree page"). From
  GreeneyeDS' Find (MIT). Not yet tried in a real game.

## Quests (`quests/*.json`, service Quests)
Comments and trailing commas allowed.
```jsonc
{ "format": 1,
  "npcs": { "ilse": { "template": "NPC_Workshop_Blacksmith01", "dialogue": "ilse", "names": { "en": "Ilse" } } },
  "quests": { "crates": {
    "name": { "en": "The Lost Crates" }, "giver": "ilse", "requires": [ { "level": 8 } ],
    "steps": [ { "id": "hunt", "text": { "en": "Drive off the scavengers" },
                 "objective": { "kill": { "tag": "crates", "count": 6 } },
                 "spawn": { "template": "Enemy_Scavenger_Melee01", "count": 6, "tag": "crates", "near": "ilse", "distance": [60, 120] },
                 "marker": { "name": { "en": "The Old Road" } } } ],
    "rewards": [ { "xp": 1500 } ] } },
  "dialogues": { "ilse": { "start": "hello", "nodes": { "hello": {
    "text": { "en": "Scavengers took our crates." },
    "options": [ { "text": { "en": "I'll find them." }, "if": { "quest": "crates", "is": "available" },
                   "do": [ { "start": "crates" } ], "goto": "end" } ] } } } } }
```
- Scope: `player` (default), `party` (`partyRadius`), `world`.
- Objectives: `kill`, `collect`, `deliver`, `reach`, `talk`, `craft`, `build`, `knowledge`, `custom`.
- Conditions: `level`, `quest` + `is`, `step` + `is`, `item`, `knowledge`, `predicate`, `all`, `any`, `not`.
- Actions: `xp`, `item`, `take`, `start`, `complete`, `fail`, `reset`, `advance`, `spawn`, `despawn`, `teleport`, `chat`, `toast`, `waypoint`,
  `talk`, `knowledge`, `revoke`, `signal`, `call`.
- Clients: quests and dialogue are in the game's UI by default and need `mod` + `both`. For a mod vanilla clients join: `"journal": "chat"` and `"native": false`, with `none`.
- Places: step `site`, `spawn`, `reach.site`, `npcs.*.place` with `near` and `distance`: real ground, outside bases. Don't guess positions.
- C#: `Quests.Define`, `Quests.Start`, `Quests.Signal`, `Quests.Advance`, `Quests.BindNpc`, `Dialogues.Open`, `QuestHolder.Of(player)`.
  Events: `QuestStartedEvent`, `QuestStepEvent`, `QuestCompletedEvent`, `QuestFailedEvent` (cancelable), `QuestStateChangedEvent`.
- Test without a player: `QuestHolder.Synthetic("name")`; `/questadmin reload | state | start | step | advance`. `QuestInput` is a
  lab helper: dev.26+ marks it `[Experimental("KILNX001")]` and hides it (a lab-only project adds `KILNX001` to `NoWarn`).
- dev.33.7+: `Quests.DefineNpcCopies(id, template, count)` makes several copies of one villager:
  `copies.Spawn(count, at, wanderRadius)`, `List()`, `Remove(slot)` (keep the slot numbers to find one after a restart).
  Add `Quests` to `KilnServices`. On the tick thread, read the last binding by full NPC id (33.23+).
  The entity may have left since it was bound.
  ```csharp
  var npc = Quests.BoundNpc("mymod:ilse");
  if (npc.IsNone) return;
  ```
- `SurvivorSummoningEvent` /
  `SurvivorSummonAcceptedEvent` (33.7+): a player's Summoning Staff is about to place, move or assign a survivor (cancel
  the first to stop it; server job thread).

## Quest and dialogue blocks (dev.20+)
Use `QuestBlock` / `DialogueBlock` or `quests` / `dialogues` inside `blocks/*.json`; `kiln new quest MyQuest` scaffolds one.
`NpcBlock.Talk` names a dialogue block. Item, NPC, status and loot-table fields can name blocks of this mod. Typed pieces:
`StepBlock`, `Goal.Kill(...)`, `Req.Level(8)`, `Do.Start("errand")`, `RewardBlock`.

```jsonc
{ "format": 1,
  "quests": { "errand": { "name": "Wood for Ilse", "giver": "ilse",
    "steps": [ { "id": "wood", "text": "Bring three logs to Ilse",
      "objective": { "deliver": { "item": "Material_T1_Wood_Logs", "count": 3, "to": "ilse" } } } ],
    "rewards": { "xp": 100 } } },
  "dialogues": { "ilse-talk": { "start": "hello", "nodes": { "hello": { "options": [
    { "text": "Do you need wood?", "if": { "quest": "errand", "is": "available" },
      "do": [ { "start": "errand" } ], "reply": "Three logs, please." } ] } } } },
  "npcs": { "ilse": { "name": "Ilse", "body": "villager", "talk": "ilse-talk" } } }
```

- `Blocks.Define` returns `QuestHandle`; use `.FullId` with `Quests.Start` / `StatusOf`. Keep block names and step ids fixed.
- Rewards are one bundle: `xp`, `items`, `status`, `knowledge`, `lootTable`; step rewards run before `onDone`. Inventory
  overflow lands at the player's feet. A world quest pays every player present from one loot roll.
- Blocks use the game's UI: `side: both`, `clients: mod`. For vanilla clients, keep `quests/*.json` with chat/non-native flags.
- JSON blocks enter native journal data at the first start. C# definitions are written to the native sidecar for the next
  start; dev.27+ Kiln.Sdk bakes them into `quests/generated/<mod>.json` at build (`docs/kiln/modding/baked.md`), and that
  file wins at start until you rebuild. Restart server and clients after changes.
- The block form has no top-level `knowledge`, option `set`, `toast` or `waypoint` action. Unknown keys fail. Native appearance,
  party scope and dialogue interaction still need the client checks listed on the wiki; server lowering is not visual proof.

## Friendly NPCs and native quests (same files)
`clone`, `roster`, and quests and dialogue in the game's UI need `"clients": "mod"`, `"side": "both"` (not `kiln`: the client
builds them from the mod's files at boot, so changes need a restart).
- `npcs.<id>.place`: `{near, distance}` or `{at}`, with `yaw`, `once`, `unlock`. Real ground outside bases (`inBase`, `exact` opt out). A game NPC's unlock is granted for that world and stays.
- `clone`: `{guid, name}`, fixed. `roster`: `{unlock, roamingRange, summonItem}`. Roster limit: 128 entries, 35 of them
  the game's, so 93 for all mods together (dev.29+; 64 before). A roster this game cannot hold stops the start (exit code
  0x4B02). Past 64 entries is verified on dedicated servers only. Update Kiln on the server and every player's game before
  adding a mod with more than 29 roster NPCs: an older Kiln loses their progress when it saves. A mod's NPCs are ordered by
  key name. `NativeQuests.GetUnlock`, `GetRosterBudget` read unlock states and room (any thread).
- `vendor.recipes`: shared with the base's workshop.
- Dialogue: any `if` on any node (one knowledge check, the rest kept by the engine). `reply`, `once`, `close`, `hint`,
  `greetings`, `farewell`. Add options at the end of a node: positions feed the ids.
- `knowledge`: `{"name": {"scope": "world"}}`, resolved as `<mod>:<name>`.
- Villagers: `Villagers.Find/Of/List`, `.Teleport`, `.GoTo`, `.Stay`, `.Follow`, `VillagerStateEvent`.

Which NPC runs which workshop (tick thread): `Knowledge.Npcs` / `FindNpc(name)` give `KnowledgeNpc.Workshop` (0: none),
the id `Gameplay.WorkshopRecipes(workshop)` takes and `Gameplay.Recipe(id).Workshop` answers (0 there: hand crafting);
`Stations.WorkshopName(workshop)` names it; a villager's `NpcId` matches `KnowledgeNpc.NpcId`. Page
`docs/kiln/services/knowledge.md` "Which NPC runs which workshop".

Shared progression (0.2.0-dev.32.13, server; check `Knowledge.ShareStatus` first): `Knowledge.For(p).GrantWith(id, value,
new KnowledgeGrantOptions { SuppressExperience = true })` grants through the game's apply without that grant's XP;
`Knowledge.Objects(KnowledgeObjectKind.World|Player)` lists every static object (type, XP id, `DisplayName`);
`Knowledge.CatchUp(player, values, options)` raises a player to at least these values a bounded number of grants a step
(progress, `Cancel()`, `Completion`; ends when the player leaves; safe to run again); `WithholdExperience(ids)` (tick
thread) keeps those ids' knowledge XP from being paid to that player, and a quest's entry id its reward XP
(`ShareStatus.QuestRewardGuard`; refused when the build cannot); since 1.0 `Knowledge.For(p).WithheldExperience` reads this
mod's guarded ids back (sorted; empty once the player left, the world stopped or the guard went off). No in-step XP callback. Page `docs/kiln/services/knowledge.md` "Shared progression".
What an object is for: `o.Category` (flags `QuestStep`, `QuestReward`, `WorldQuestTwin`, `DialogueLine`, `DialogueOutcome`,
`ShroudRoot`, `ElixirWell`, `Obelisk`, `Spire`, `FlameShrine`, `Lore`, `JournalCollection`, `Achievement`, `Item`, `Recipe`;
`Unknown` with `CategoryReason`), from the game's data; `await Knowledge.WhenCategorized()` first, then
`Knowledge.ObjectsIn(kind, category)` on the tick thread. `CategoryViaQuery`: reached only through a named query (a quest
step whose requirement is a query). Page `docs/kiln/services/knowledge.md` "What each object is for".

## NPC speech bubbles (Kiln.Npcs, dev.31.16+, mod API 0.2.23)
The full guide to bubbles, picks, farewells, menu lines and talk pages is [api-npcs.md](api-npcs.md); this is the short form.
Your text in the game's own speech bubble over a villager, craftsperson or assistant; the host decides, Kiln clients
show it, vanilla clients keep the game's lines. `"side": "server"`, `"clients": "none"` is enough (players need Kiln, not the mod).
```csharp
Npcs.Say(npc, "I'm starving...", TimeSpan.FromSeconds(6));          // once, now, no voice; 0.5-60 s; UiText for languages
var s = Npcs.Speech(npc);                                           // this mod's override of that NPC
s.Replace("No food, no work.", "My stomach...");                    // greets with these (1-32 lines, <= 200 chars), no voice
s.Suppress();                                                       // or: no greeting bubble
s.Clear();                                                          // the game's lines again (also on unload / world end)
```
- Several mods: highest `Priority`, then the most recent. A Say shows over any override; a newer Say replaces it
  (`SayOptions(Interrupt: false)` waits for another mod's). `Npcs.SpeechOf`, `IsSaying`, `CanSpeak` (tick), `Available`.
- A mod on both sides decides on the host (`Lifecycle.IsServerRunning`); a joined client's own calls change only its screen.
- Never guard the calls with `Npcs.Available` / `Capabilities.Is("npcspeech.bubble")`: both are false on a dedicated
  server (no bubbles of its own), which still sends; guarded, no player sees anything. The calls never throw for it.
- Not changed: the talk gesture when a player presses E. Tests: `KilnHarness.NpcSpeech` (`ModeOf`, `LinesOf`,
  `Saying`). Sample `HungryCrafter`. `services/npc-speech.md`.

### NPC dialogue (dev.32: picks, farewells, the menu's line, talk pages)
```csharp
s.Pick = SpeechPick.InOrder;                                        // Random (default: new line each greeting), InOrder, Seeded(n), By(ctx => i)
Npcs.Farewells(npc).Replace("Come back with food.");                // the menu's farewell (no Suppress)
var m = Npcs.MenuLine(npc);                                         // the NPC's own line when its menu opens
m.Pick = SpeechPick.By(ctx => Fed(ctx.Player) ? -1 : 0);            // per player on the host, one open ahead; -1 = none
m.Replace("I can't work like this."); m.Refresh();                  // Refresh: ask again for every player now
Npcs.MenuSay(npc, player, "Thanks!");                               // one line in that player's menu
Npcs.Topics(npc).Set(new NpcTopic("feed", "Here, have some bread.") // rows after the NPC's own (Ramone gets a page)
    { Reply = "Bless you.", Hint = NpcTopicHint.Attention, OnPick = ctx => { Feed(ctx.Npc); ctx.Reply("..."); } });
```
- `By` and `OnPick` run on the host's tick thread as your mod; Random/InOrder/Seeded are picked by each player's game.
- Kiln 0.2.0-dev.32 on the player's game (channel `kiln:npcdialog`); 31.16-31.21 clients keep the v1 greetings only.
- 16 topics per NPC (all mods); a topic's `Close` needs a `Reply`. Tests: `PickOf`, `FarewellsOf`, `MenuLinesOf`,
  `TopicsOf`, `RepliesTo`, `PickTopic(npc, topicId, player)`.

## Sounds (`assets/cook.json`, service Audio)
`"side": "both"` or `"client"`, `"clients": "mod"`. Ship your audio and the recipe. Plain JSON: no comments. Template: `kiln new sound`.
```json
{ "format": 1, "tool": "soundcook", "out": "cooked", "guidNamespace": "<a uuid4, once>",
  "steps": [
    { "op": "sound", "name": "click", "src": "../audio/click.wav", "channels": "mono", "cue": { "scene": "Ui" } },
    { "op": "sound", "name": "boom_1", "src": "../audio/boom_1.ogg", "channels": "mono", "normalize": -23 },
    { "op": "cue", "name": "boom", "sounds": ["boom_1"], "positional": { "min": 3, "max": 60 } },
    { "op": "voiceover", "name": "hello", "fallback": "en", "languages": { "en": ["../audio/en/hello.wav"] },
      "subtitles": { "en": "Hello." } } ] }
```
- Sources: WAV, FLAC, Ogg, MP3, any rate. 3D sounds mono. 1 s or less starts at once.
- Overrides: `inputs` + `"guid": "@input"`, `"mode": "override"`. Voice slots: en, de, fr, es, zh; others use English; empty is silent.
- C#: `SoundId.Named(Context, "boom")`, `Sound.Play2D/PlayAt/PlayOn/PlayMusic/Stop/SetVolume/SetPosition`,
  `Voiceover.Play(VoiceoverId.Named(Context, "hello"), speaker)`, `Voiceover.Narrate`. Any thread. Server calls relay to Kiln clients.
- `Sound.VolumeOf(h)` (0.2.0-dev.33.28+) reads the volume Kiln last set, mid-fade too (server: the last value sent); null when the
  sound isn't live. Fades of `SetVolume` and `PlayMusic` are linear and stepped by Kiln (instant before 0.2.0-dev.33.24).
- `Sound.SetPitch(h, pitch, fade)` / `PitchOf(h)` (0.2.0-dev.33.28+): playback speed, 1 = as recorded (replaces the cue's
  own). `Sound.PlayLoopOn(cue, entity, volume, radius)` (same version, server code): a loop on a creature that clients who
  come near later hear too; it ends on `Stop`, when the entity is gone and with the mod.
- `Audio.OnGameSound(e => ...)` (0.2.0-dev.33.28+, client only): every sound the game is about to start, with `e.Entity`
  (whose), `e.Sound` (cue), `e.FromAnimation`; set `e.Volume` (0 silences). Decide at once, no game calls.
- `Sound.Replace` isn't any-thread: call it from `Client.Post` or mod code.
- dev.33.37+: turn the game's music down on the client until a scene ends (`scene` is its task):
  ```csharp
  IDisposable? hold = null;
  try { hold = Audio.HoldGameMusic(0.2f); }
  catch (KilnUnavailableException e) { Log.Warn(e.Message); }
  using (hold) { await scene; }
  ```
  On the server, `Audio.HoldGameMusicFor(player, ...)` asks one player's game to do this.
  `Audio.PlayGroup(layers)` starts several sounds in the same moment or none.
  `Audio.Preload(cue)` loads a sound before it is needed.
- The game's vibration sounds (dev.32.37+, mod API 0.2.56, client only): Enshrouded vibrates a pad by sending some sounds
  (412 of 7,019 containers) to a "gamepad vibration" output PC never creates. `Audio.OnGamepadVibration(e => PadRumble.Play(
  e.Controller, 0.5f * e.Intensity, 0.2f * e.Intensity, TimeSpan.FromMilliseconds(150), fade: true))` returns an
  `IDisposable` (ends at unload). `GamepadVibrationEvent`: `Sound` (Guid), `DisplayName` (clip name, else the GUID text),
  `Intensity` (1 for most, up to 10), `Duration` (Zero = unknown), `Positional`/`Position`/`MinDistance`/`MaxDistance`,
  `ExtraRumble`, `Controller` (= `PadRumble.ActiveController`), `Listener` (the local player's position at the last client
  step, null in the menu: distance = `Listener` to `Position`). No container GUID or emitter entity (not available there).
  Runs inside the game's sound call (expected: main thread): decide at once, no waiting (`PadRumble.Play` never waits). `Audio.GamepadVibrationAvailable`. The player's "Controller rumble" setting already maps these for
  everyone (off by default); while it is on, a mod's effects mix with Kiln's (each motor at the stronger; `PadRumble.GameRumble`).
  Docs: `docs/kiln/services/audio.md`.
